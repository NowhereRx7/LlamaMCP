using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LlamaMCP;

namespace LlamaMCP.Tests;

/// <summary>
/// End-to-end protocol tests: drive the real <see cref="McpServer"/> through
/// <see cref="McpServer.HandleLineAsync(string)"/> with a stubbed HTTP transport,
/// exactly as the stdio entry point would, and assert on the JSON-RPC lines it writes.
/// </summary>
public sealed class E2EProtocolTests
{
    private static ServerConfig TestConfig() =>
        new ServerConfig("http://localhost:8080", "test-model", "test-status.log");

    private static McpServer NewServer(HttpMessageHandler handler, InMemoryProgressLogger progress, out StringWriter stdout)
    {
        stdout = new StringWriter();
        return new McpServer(TestConfig(), progress, handler, stdout);
    }

    // ---------- Handshake ----------

    [Fact]
    public async Task Initialize_ReturnsServerInfoAndProtocolVersion()
    {
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

        await server.HandleLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize"}""");

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.Equal("2.0", response["jsonrpc"]!.GetValue<string>());
        Assert.Equal(1, response["id"]!.GetValue<int>());
        var result = response["result"]!.AsObject();
        Assert.Equal("2024-11-05", result["protocolVersion"]!.GetValue<string>());
        Assert.Equal("LlamaMCP", result["serverInfo"]!.AsObject()["name"]!.GetValue<string>());
        Assert.NotNull(result["capabilities"]!.AsObject()["tools"]);
    }

    [Fact]
    public async Task InitializedNotification_ProducesNoOutput()
    {
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

        await server.HandleLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");

        Assert.Empty(TestSupport.ParseLines(stdout));
    }

    [Fact]
    public async Task ToolsList_ExposesSingleConsultTool()
    {
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

        await server.HandleLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var tools = response["result"]!.AsObject()["tools"]!.AsArray();
        var tool = Assert.Single(tools)!.AsObject();
        Assert.Equal("consult_deep_reasoner", tool["name"]!.GetValue<string>());
        var schema = tool["inputSchema"]!.AsObject();
        Assert.Equal("question", Assert.Single(schema["required"]!.AsArray())!.GetValue<string>());
        Assert.True(schema["properties"]!.AsObject().ContainsKey("question"));
    }

    [Fact]
    public async Task UnknownMethod_WithId_ReturnsMethodNotFound()
    {
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

        await server.HandleLineAsync("""{"jsonrpc":"2.0","id":7,"method":"bogus/method"}""");

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.Equal(-32601, response["error"]!.AsObject()["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task MalformedJson_ReturnsParseError()
    {
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

        await server.HandleLineAsync("{not json");

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.Equal(-32700, response["error"]!.AsObject()["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task NonObjectRequest_ReturnsInvalidRequest()
    {
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

        await server.HandleLineAsync("[1,2,3]");

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.Equal(-32600, response["error"]!.AsObject()["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task BlankAndBomLines_AreTolerated()
    {
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

        await server.HandleLineAsync("");
        await server.HandleLineAsync("   ");
        await server.HandleLineAsync("\uFEFF{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}");

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.Equal(1, response["id"]!.GetValue<int>());
    }

    // ---------- tools/call happy path ----------

    /// <summary>Stub that answers every request with an SSE completion stream: two content chunks plus [DONE].</summary>
    private static StubHttpMessageHandler StreamingStub()
    {
        var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"42\"}}]}\n"
            + "data: {\"choices\":[{\"delta\":{\"content\":\" is the answer.\"}}]}\n"
            + "data: [DONE]\n\n";
        return new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(sse)))
        });
    }

    [Fact]
    public async Task ToolsCall_EmptyQuestion_ReturnsIsErrorWithoutBackendCall()
    {
        var stub = new StubHttpMessageHandler(_ => TestSupport.Ok());
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["question"] = "   " }));

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Equal("Missing required argument 'question'.", result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());
        Assert.Empty(stub.Requests); // no health check, no completion request
    }

    [Fact]
    public async Task ToolsCall_HappyPath_ForwardsQuestionAndReturnsContent()
    {
        var stub = StreamingStub();
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(3, new JsonObject { ["question"] = "why?" }));

        // First the /health pre-check, then the streaming completion POST.
        // The background /slots poller runs concurrently and its requests may
        // interleave, so match on presence rather than exact ordering.
        var requests = stub.Requests;
        Assert.Contains(requests, r => r.Path == "/health");
        var completionRequest = Assert.Single(requests, r => r.Path == "/v1/chat/completions");
        var payload = JsonNode.Parse(completionRequest.Body!)!.AsObject();
        Assert.Equal("test-model", payload["model"]!.GetValue<string>());
        Assert.True(payload["stream"]!.GetValue<bool>());
        var messages = payload["messages"]!.AsArray();
        Assert.Equal("user", messages[0]!.AsObject()["role"]!.GetValue<string>());
        Assert.Equal("why?", messages[0]!.AsObject()["content"]!.GetValue<string>());
        Assert.Equal("system", messages[1]!.AsObject()["role"]!.GetValue<string>());

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.Equal(3, response["id"]!.GetValue<int>());
        var result = response["result"]!.AsObject();
        Assert.False(result["isError"]!.GetValue<bool>());
        Assert.Equal("42 is the answer.", result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task ToolsCall_UnknownToolName_ReturnsInvalidParams()
    {
        var stub = StreamingStub();
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);

        var line = TestSupport.MakeToolsCall(8, new JsonObject(), meta: null).Replace(McpServer.ToolName, "no_such_tool");
        await server.HandleLineAsync(line);

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.Equal(-32602, response["error"]!.AsObject()["code"]!.GetValue<int>());
        Assert.Empty(stub.Requests);
    }

    // ---------- tools/call error paths ----------

    [Fact]
    public async Task ToolsCall_MissingQuestion_ReturnsIsError()
    {
        var stub = new StubHttpMessageHandler(_ => TestSupport.Ok());
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(4, new JsonObject()));

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Equal("Missing required argument 'question'.", result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());
        Assert.Empty(stub.Requests);
    }

    [Fact]
    public async Task ToolsCall_BackendUnreachable_ReturnsOfflineMessage()
    {
        var stub = new StubHttpMessageHandler(_ => throw new HttpRequestException("connection refused"));
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(5, new JsonObject { ["question"] = "boom?" }));

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Equal(McpServer.OfflineMessage, result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task ToolsCall_BackendReturns503_ReturnsLoadingMessage()
    {
        var stub = new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("loading") });
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(6, new JsonObject { ["question"] = "still ok?" }));

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Equal(McpServer.LoadingMessage, result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());
    }
}