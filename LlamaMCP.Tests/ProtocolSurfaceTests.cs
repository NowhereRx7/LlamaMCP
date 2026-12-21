using System.Text.Json.Nodes;
using LlamaMCP;

namespace LlamaMCP.Tests;

/// <summary>
/// JSON-RPC / MCP protocol-surface tests: the handshake, <c>tools/list</c>
/// shapes, and transport-level error handling. Drive the real <see cref="McpServer"/>
/// through <see cref="McpServer.HandleLineAsync(string)"/> with a stubbed HTTP
/// transport, exactly as the stdio entry point would. Job lifecycle behavior
/// (start/result/cancel) lives in <see cref="JobLifecycleTests"/>.
/// </summary>
public sealed class ProtocolSurfaceTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task Initialize_ReturnsServerInfoAndProtocolVersion()
    {
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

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
    [Trait("Category", "Unit")]
    public async Task InitializedNotification_ProducesNoOutput()
    {
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

        await server.HandleLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");

        Assert.Empty(TestSupport.ParseLines(stdout));
    }

    [Theory]
    [InlineData("2024-11-05")]
    [InlineData("2025-06-18")]
    [Trait("Category", "Unit")]
    public async Task Initialize_EchoesRequestedProtocolVersion(string requestedVersion)
    {
        // The MCP spec requires the server to reply with a version the client can
        // understand; for supported eras we echo the client's request verbatim.
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

        await server.HandleLineAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"" + requestedVersion + "\"}}");

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.Equal(requestedVersion, result["protocolVersion"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("")] // no params at all
    [InlineData("1999-01-01")] // unsupported era
    [Trait("Category", "Unit")]
    public async Task Initialize_UnsupportedProtocolVersion_FallsBackToServerVersion(string? requestedVersion)
    {
        // Unsupported (or absent) requested version: the server responds with its
        // own supported version; the client decides whether to proceed or disconnect.
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

        var line = string.IsNullOrEmpty(requestedVersion)
            ? """{"jsonrpc":"2.0","id":1,"method":"initialize"}"""
            : "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"" + requestedVersion + "\"}}";
        await server.HandleLineAsync(line);

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.Equal(McpServer.ProtocolVersion, result["protocolVersion"]!.GetValue<string>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ToolsList_ExposesThreeAsyncTools()
    {
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

        await server.HandleLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var tools = response["result"]!.AsObject()["tools"]!.AsArray();
        Assert.Equal(3, tools.Count);
        Assert.Equal(
            new[] { McpServer.StartToolName, McpServer.ResultToolName, McpServer.CancelToolName },
            tools.Select(t => t!.AsObject()["name"]!.GetValue<string>()));

        // start: prompt is required; context/enable_thinking/max_tokens optional;
        // the description is sourced from configuration.
        var start = tools.Select(t => t!.AsObject()).Single(t => t["name"]!.GetValue<string>() == McpServer.StartToolName);
        Assert.Equal(ServerConfig.DefaultToolDescription, start["description"]!.GetValue<string>());
        var startSchema = start["inputSchema"]!.AsObject();
        Assert.Equal("prompt", Assert.Single(startSchema["required"]!.AsArray())!.GetValue<string>());
        foreach (var property in new[] { "prompt", "context", "enable_thinking", "max_tokens" })
            Assert.True(startSchema["properties"]!.AsObject().ContainsKey(property), $"start schema is missing '{property}'.");

        // result: job_id is required; wait optional.
        var result = tools.Select(t => t!.AsObject()).Single(t => t["name"]!.GetValue<string>() == McpServer.ResultToolName);
        var resultSchema = result["inputSchema"]!.AsObject();
        Assert.Equal("job_id", Assert.Single(resultSchema["required"]!.AsArray())!.GetValue<string>());
        Assert.True(resultSchema["properties"]!.AsObject().ContainsKey("wait"));

        // cancel: job_id is optional (omitted → cancel every in-flight job).
        var cancel = tools.Select(t => t!.AsObject()).Single(t => t["name"]!.GetValue<string>() == McpServer.CancelToolName);
        var cancelSchema = cancel["inputSchema"]!.AsObject();
        Assert.True(!cancelSchema.ContainsKey("required") || cancelSchema["required"]!.AsArray().Count == 0);
        Assert.True(cancelSchema["properties"]!.AsObject().ContainsKey("job_id"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UnknownMethod_WithId_ReturnsMethodNotFound()
    {
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

        await server.HandleLineAsync("""{"jsonrpc":"2.0","id":7,"method":"bogus/method"}""");

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.NotNull(response["error"]);
        Assert.Equal(-32601, response["error"]!.AsObject()["code"]!.GetValue<int>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MalformedJson_ReturnsParseError()
    {
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

        await server.HandleLineAsync("{not json");

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.NotNull(response["error"]);
        Assert.Equal(-32700, response["error"]!.AsObject()["code"]!.GetValue<int>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task NonObjectRequest_ReturnsInvalidRequest()
    {
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

        await server.HandleLineAsync("[1,2,3]");

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.NotNull(response["error"]);
        Assert.Equal(-32600, response["error"]!.AsObject()["code"]!.GetValue<int>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task BlankAndBomLines_AreTolerated()
    {
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

        await server.HandleLineAsync("");
        await server.HandleLineAsync("   ");
        await server.HandleLineAsync("\uFEFF{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}");

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.Equal(1, response["id"]!.GetValue<int>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ToolsCall_UnknownToolName_ReturnsInvalidParams()
    {
        var stub = TestSupport.StreamingStub();
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(stub, progress, out var stdout);

        var line = TestSupport.MakeToolsCall(8, new JsonObject(), toolName: "no_such_tool");
        await server.HandleLineAsync(line);

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.NotNull(response["error"]);
        Assert.Equal(-32602, response["error"]!.AsObject()["code"]!.GetValue<int>());
        Assert.Empty(stub.Requests);
    }
}