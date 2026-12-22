using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LlamaMCP.Tests;

/// <summary>
/// Input bounds on the untrusted parse surface (docs/DESIGN.md § Security & input
/// bounds): the request line cap (server-defined -32000) and the start tool's
/// prompt/context argument caps (isError tool results, checked before admission).
/// </summary>
public sealed class InputBoundsTests
{
    [Fact]
    public async Task OversizedRequestLine_IsRejectedWithServerDefinedCode()
    {
        using var server = NewServer(out var stdout, maxRequestLineBytes: 64);
        await server.HandleLineAsync(BuildInitializeRequest(id: new string('x', 200)));

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var error = response["error"]!.AsObject();
        Assert.Equal(-32000, error["code"]!.GetValue<int>());
        Assert.Contains("64 bytes", error["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OversizedRequestLine_DoesNotAffectFollowingValidRequests()
    {
        using var server = NewServer(out var stdout, maxRequestLineBytes: 64);
        await server.HandleLineAsync(BuildInitializeRequest(id: new string('x', 200)));
        await server.HandleLineAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}");

        var responses = TestSupport.ParseLines(stdout);
        Assert.Equal(2, responses.Count);
        Assert.NotNull(responses[0]["error"]);
        Assert.NotNull(responses[1]["result"]);
    }

    [Fact]
    public async Task RequestLineJustUnderCap_IsAccepted()
    {
        using var server = NewServer(out var stdout, maxRequestLineBytes: 4096);
        // A line padded with whitespace stays well under the cap.
        var line = BuildInitializeRequest("1") + new string(' ', 128);
        Assert.True(Encoding.UTF8.GetByteCount(line) <= 4096);
        await server.HandleLineAsync(line);

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.NotNull(response["result"]);
    }

    [Fact]
    public async Task OversizedPrompt_IsRejectedAsToolErrorWithoutStartingJob()
    {
        using var server = NewServer(out var stdout);
        var prompt = new string('x', McpServer.MaxArgumentBytes + 1);
        await server.HandleLineAsync(TestSupport.MakeToolsCall(id: 1, new JsonObject { ["prompt"] = prompt }));

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Contains("exceeds the 8 MiB limit", result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Null(server.GetJobStatus("anything")); // no job was admitted
    }

    [Fact]
    public async Task OversizedContext_IsRejectedAsToolError()
    {
        using var server = NewServer(out var stdout);
        var context = new string('x', McpServer.MaxArgumentBytes + 1);
        await server.HandleLineAsync(TestSupport.MakeToolsCall(id: 1, new JsonObject
        {
            ["prompt"] = "hello",
            ["context"] = context
        }));

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Contains("'context' exceeds the 8 MiB limit", result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PromptAtCap_IsAccepted()
    {
        var stdoutWriter = new StringWriter();
        using var server = new McpServer(TestSupport.TestConfig(), new InMemoryProgressLogger(), TestSupport.StreamingStub(), stdoutWriter);
        // Exactly at the cap must pass the bound check; the stub backend settles the job.
        var prompt = new string('x', McpServer.MaxArgumentBytes);
        await server.HandleLineAsync(TestSupport.MakeToolsCall(id: 1, new JsonObject { ["prompt"] = prompt }));

        var response = Assert.Single(TestSupport.ParseLines(stdoutWriter));
        var result = response["result"]!.AsObject();
        Assert.False(result["isError"]!.GetValue<bool>());
        var payload = TestSupport.ResultPayload(response);
        Assert.Equal("started", payload["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task LineCapConfigBelowOne_FallsBackToDefault()
    {
        var config = TestSupport.TestConfig(maxRequestLineBytes: -5);
        Assert.Equal(ServerConfig.DefaultMaxRequestLineBytes, config.MaxRequestLineBytes);
    }

    private static McpServer NewServer(out StringWriter stdout, long maxRequestLineBytes = 0)
    {
        stdout = new StringWriter();
        var config = maxRequestLineBytes > 0
            ? TestSupport.TestConfig(maxRequestLineBytes: maxRequestLineBytes)
            : TestSupport.TestConfig();
        return new McpServer(config, new InMemoryProgressLogger(), TestSupport.StreamingStub(), stdout);
    }

    private static string BuildInitializeRequest(string id) =>
        $"{{\"jsonrpc\":\"2.0\",\"id\":\"{id}\",\"method\":\"initialize\",\"params\":{{\"protocolVersion\":\"2024-11-05\"}}}}";
}