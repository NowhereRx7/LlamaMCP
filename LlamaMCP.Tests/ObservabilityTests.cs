using System.Text.Json.Nodes;
using Xunit;

namespace LlamaMCP.Tests;

/// <summary>
/// Offline tests for the structured request tracer (observability): every
/// dispatched request produces exactly one stderr trace line correlating the
/// JSON-RPC request id with the tool and job it touched. The tracer writes to
/// stderr only — stdout purity is asserted alongside, since a polluted stdout
/// would break the stdio JSON channel.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ObservabilityTests
{
    private static McpServer NewServer(HttpMessageHandler handler, InMemoryProgressLogger progress, out StringWriter stdout, out StringWriter stderr)
    {
        stdout = new StringWriter();
        stderr = new StringWriter();
        return new McpServer(TestSupport.TestConfig(), progress, handler, stdout, stderr);
    }

    /// <summary>Parses the trace lines from a captured stderr writer into key/value dictionaries.</summary>
    private static List<Dictionary<string, string>> ParseTraceLines(StringWriter stderr) =>
        stderr.ToString()
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line =>
            {
                // Each line: "[timestamp] request: method=... req_id=... [tool=... job_id=... result=...]"
                var marker = "request: ";
                var payload = line[(line.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..];
                return payload.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Select(part => part.Split('=', 2))
                    .Where(kv => kv.Length == 2)
                    .ToDictionary(kv => kv[0], kv => kv[1]);
            })
            .ToList();

    [Fact]
    public async Task StartCall_TracesRequestWithJobIdCorrelation()
    {
        var server = NewServer(TestSupport.StreamingStub(), new InMemoryProgressLogger(), out var stdout, out var stderr);
        await server.HandleLineAsync(TestSupport.MakeToolsCall(7, new JsonObject { ["prompt"] = "why?" }));
        server.Dispose();

        var line = Assert.Single(ParseTraceLines(stderr));
        Assert.Equal("tools/call", line["method"]);
        Assert.Equal("7", line["req_id"]);
        Assert.Equal(McpServer.StartToolName, line["tool"]);
        Assert.NotEmpty(line["job_id"]); // the admitted job id is correlated with the request id
        Assert.Equal("ok", line["result"]);
    }

    [Fact]
    public async Task StartCall_RejectedAtCapacity_TracesErrorWithInFlightJobId()
    {
        // MaxJobs=1: the second start is rejected at the admission gate; the trace
        // line must still carry the request id and mark the outcome as error.
        var server = NewServer(TestSupport.StreamingStub(), new InMemoryProgressLogger(), out var stdout, out var stderr);
        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "first" }));
        var firstStarted = TestSupport.ResultPayload(Assert.Single(TestSupport.ParseLines(stdout)));
        Assert.Equal("started", firstStarted["status"]?.GetValue<string>());

        await server.HandleLineAsync(TestSupport.MakeToolsCall(2, new JsonObject { ["prompt"] = "second" }));
        server.Dispose();

        var lines = ParseTraceLines(stderr);
        Assert.Equal(2, lines.Count);
        var rejected = lines[1];
        Assert.Equal("2", rejected["req_id"]);
        Assert.Equal(McpServer.StartToolName, rejected["tool"]);
        Assert.Equal("error", rejected["result"]);
    }

    [Fact]
    public async Task ResultCall_TracesJobIdCorrelation()
    {
        var server = NewServer(TestSupport.StreamingStub(), new InMemoryProgressLogger(), out var stdout, out var stderr);
        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "why?" }));
        var jobId = TestSupport.ResultPayload(Assert.Single(TestSupport.ParseLines(stdout)))["job_id"]!.GetValue<string>();

        await server.HandleLineAsync(TestSupport.MakeToolsCall(3, new JsonObject { ["job_id"] = jobId }, toolName: McpServer.ResultToolName));
        server.Dispose();

        var lines = ParseTraceLines(stderr);
        Assert.Equal(2, lines.Count);
        var resultLine = lines[1];
        Assert.Equal("3", resultLine["req_id"]);
        Assert.Equal(McpServer.ResultToolName, resultLine["tool"]);
        Assert.Equal(jobId, resultLine["job_id"]);
        Assert.Equal("ok", resultLine["result"]);
    }

    [Fact]
    public async Task UnknownMethod_TracesShortShapeWithoutToolFields()
    {
        var server = NewServer(TestSupport.StreamingStub(), new InMemoryProgressLogger(), out var stdout, out var stderr);
        var line = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 5,
            ["method"] = "no/such/method"
        }.ToJsonString();
        await server.HandleLineAsync(line);
        server.Dispose();

        var trace = Assert.Single(ParseTraceLines(stderr));
        Assert.Equal("no/such/method", trace["method"]);
        Assert.Equal("5", trace["req_id"]);
        Assert.False(trace.ContainsKey("tool"));
        Assert.False(trace.ContainsKey("job_id"));
    }

    [Fact]
    public async Task Notification_TracesWithDashRequestId()
    {
        var server = NewServer(TestSupport.StreamingStub(), new InMemoryProgressLogger(), out var stdout, out var stderr);
        var line = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "notifications/initialized"
        }.ToJsonString();
        await server.HandleLineAsync(line);
        server.Dispose();

        var trace = Assert.Single(ParseTraceLines(stderr));
        Assert.Equal("notifications/initialized", trace["method"]);
        Assert.Equal("-", trace["req_id"]);
    }

    [Fact]
    public async Task TracesNeverPolluteStdout()
    {
        var server = NewServer(TestSupport.StreamingStub(), new InMemoryProgressLogger(), out var stdout, out var stderr);
        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "why?" }));
        await server.HandleLineAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "no/such/method"
        }.ToJsonString());
        server.Dispose();

        // stdout carries only the JSON-RPC envelopes — never a trace line.
        Assert.All(TestSupport.ParseLines(stdout), envelope => Assert.NotNull(envelope["id"]));
        Assert.Equal(2, ParseTraceLines(stderr).Count);
    }
}