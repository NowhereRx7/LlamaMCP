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
    [Trait("Category", "Unit")]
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
    [Trait("Category", "Unit")]
    public async Task InitializedNotification_ProducesNoOutput()
    {
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

        await server.HandleLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");

        Assert.Empty(TestSupport.ParseLines(stdout));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ToolsList_ExposesThreeAsyncTools()
    {
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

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
        using var server = NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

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
        using var server = NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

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
        using var server = NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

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
        using var server = NewServer(new StubHttpMessageHandler(_ => TestSupport.Ok()), progress, out var stdout);

        await server.HandleLineAsync("");
        await server.HandleLineAsync("   ");
        await server.HandleLineAsync("\uFEFF{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}");

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.Equal(1, response["id"]!.GetValue<int>());
    }

    // ---------- tools/call happy path ----------

    /// <summary>
    /// Stub that answers every completion POST with an SSE completion stream
    /// (two content chunks plus [DONE]) and every other path (T0 snapshot,
    /// background /slots polls) with <paramref name="nonCompletionBody"/>.
    /// </summary>
    private static StubHttpMessageHandler StreamingStub(string nonCompletionBody = "")
    {
        // Each content chunk also carries the running usage.completion_tokens count,
        // mirroring how llama-server reports incremental completion usage.
        var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"42\"}}],\"usage\":{\"completion_tokens\":1}}\n"
            + "data: {\"choices\":[{\"delta\":{\"content\":\" is the answer.\"}}],\"usage\":{\"completion_tokens\":2}}\n"
            + "data: [DONE]\n\n";
        return new StubHttpMessageHandler(request =>
            request.RequestUri?.AbsolutePath == "/v1/chat/completions"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(sse)))
                }
                : TestSupport.Ok(nonCompletionBody));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_WhitespacePrompt_ReturnsIsErrorWithoutBackendCall()
    {
        var stub = new StubHttpMessageHandler(_ => TestSupport.Ok());
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "   " }, toolName: McpServer.StartToolName));

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Equal("Missing required argument 'prompt'.", result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());
        Assert.Empty(stub.Requests); // no health check, no completion request
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ToolsCall_UnknownToolName_ReturnsInvalidParams()
    {
        var stub = StreamingStub();
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);

        var line = TestSupport.MakeToolsCall(8, new JsonObject(), toolName: "no_such_tool");
        await server.HandleLineAsync(line);

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.NotNull(response["error"]);
        Assert.Equal(-32602, response["error"]!.AsObject()["code"]!.GetValue<int>());
        Assert.Empty(stub.Requests);
    }

    // ---------- tools/call error paths ----------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_BackendReturns503_ReturnsLoadingMessage()
    {
        var stub = new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("loading") });
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(6, new JsonObject { ["prompt"] = "still ok?" }, toolName: McpServer.StartToolName));

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Equal(McpServer.LoadingMessage, result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());
    }

    // ---------- generation telemetry ----------

    private static string SlotsJson(params JsonObject[] slots) =>
        new JsonArray(slots.Cast<JsonNode>().ToArray()).ToJsonString();

    private static JsonObject IdleSlot(int id) => new()
    {
        ["id"] = id,
        ["is_processing"] = false,
        ["id_task"] = -1,
        ["n_prompt_tokens"] = 12,
        ["n_prompt_tokens_processed"] = 12,
        ["next_token"] = new JsonArray(new JsonObject { ["n_decoded"] = 0 })
    };

    /// <summary>Progress lines matching "generated: N tokens (mm:ss[, rate])" as (tokens, mm:ss time portion).</summary>
    private static List<(int Tokens, string Time)> GeneratedLines(IReadOnlyList<string> lines) =>
        lines
            .Where(l => l.StartsWith("generated: ", StringComparison.Ordinal))
            .Select(l =>
            {
                var rest = l["generated: ".Length..];
                var open = rest.IndexOf('(');
                var close = rest.IndexOf(')');
                // Head looks like "0 tokens " — the count is its leading integer.
                var head = rest[..open].Trim();
                var space = head.IndexOf(' ');
                var tokens = int.Parse(space >= 0 ? head[..space] : head, System.Globalization.CultureInfo.InvariantCulture);
                var time = rest[(open + 1)..close].Split(',')[0]; // "mm:ss" — drop the optional ", R.R tok/s"
                return (tokens, time);
            })
            .ToList();

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_SingleSlotBackend_EmitsGeneratedProgressLines()
    {
        // T0 snapshot (single idle slot) is served to both the T0 fetch and the poller.
        var progress = new InMemoryProgressLogger();
        var stub = StreamingStub(SlotsJson(IdleSlot(0)));

        using var server = NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "why?" }, toolName: McpServer.StartToolName));

        var started = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.False(started["result"]!.AsObject()["isError"]!.GetValue<bool>());

        // Let the background job settle so every /slots poller line is recorded.
        var jobId = ResultPayload(started)["job_id"]!.GetValue<string>();
        TestSupport.WaitFor(() => server.GetJobStatus(jobId) == "completed", TimeSpan.FromSeconds(10));

        // Every "generated" line carries the elapsed-time portion; the tracker latches
        // onto the single slot as soon as it appears in a poll, so lines do arrive
        // even though the stub reports no generation activity (0 decoded).
        var generated = GeneratedLines(progress.Entries);
        Assert.All(generated, g => Assert.Matches(@"^\d{2}:\d{2}$", g.Time));

        // prefill lines (from /slots) accompany the progress lines whenever the
        // backend reports prompt-token counts.
        Assert.Contains(progress.Entries, l => l.StartsWith("prefill: ", StringComparison.Ordinal));

        // The background /slots poller queried the endpoint at least once.
        Assert.Contains(stub.Requests, r => r.Path == "/slots");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_KvCacheReuseBackend_ReportsCachedTokensInPrefillLine()
    {
        // The backend reports 60 cached prefix tokens; n_prompt_tokens_processed (40)
        // counts only the uncached tail, so the prefill line must fold in the cached
        // count: effective = min(total, cached + processed) = min(100, 60 + 40) = 100.
        var progress = new InMemoryProgressLogger();
        var slot = new JsonObject
        {
            ["id"] = 0,
            ["is_processing"] = false,
            ["id_task"] = -1,
            ["n_prompt_tokens"] = 100,
            ["n_prompt_tokens_processed"] = 40,
            ["n_prompt_tokens_cache"] = 60,
            ["next_token"] = new JsonArray(new JsonObject { ["n_decoded"] = 0 })
        };
        var stub = StreamingStub(SlotsJson(slot));

        using var server = NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "why?" }, toolName: McpServer.StartToolName));

        var started = Assert.Single(TestSupport.ParseLines(stdout));
        var jobId = ResultPayload(started)["job_id"]!.GetValue<string>();
        TestSupport.WaitFor(() => server.GetJobStatus(jobId) == "completed", TimeSpan.FromSeconds(10));

        Assert.Contains(progress.Entries, l => l == "prefill: 100/100 (cached: 60)");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_ProgressNotifications_EchoGeneratedMessage()
    {
        // No backend activity: the SSE usage count is the only token source, so the
        // notification's progress value must track the per-chunk usage counts (1, then 2).
        var progress = new InMemoryProgressLogger();
        var stub = StreamingStub();

        using var server = NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromSeconds(5); // keep the poller quiet during this test

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "why?" },
            meta: new JsonObject { ["progressToken"] = 1 }, toolName: McpServer.StartToolName));

        // The started payload is the first stdout line; the job's progress notifications
        // follow asynchronously — wait for the job to settle so both chunks are recorded.
        var jobId = ResultPayload(Assert.Single(TestSupport.ParseLines(stdout)))["job_id"]!.GetValue<string>();
        TestSupport.WaitFor(() => server.GetJobStatus(jobId) == "completed", TimeSpan.FromSeconds(10));

        // stdout carries the started payload plus one notifications/progress line per content chunk.
        var lines = TestSupport.ParseLines(stdout);
        var response = Assert.Single(lines, l => l.ContainsKey("result"));
        var result = response["result"]!.AsObject();
        Assert.False(result["isError"]!.GetValue<bool>());
        var notifications = lines.Where(l => l["method"]?.GetValue<string>() == "notifications/progress").ToList();
        Assert.Equal(2, notifications.Count);

        // Progress notifications mirror the same "generated: N tokens (mm:ss...)" lines.
        var generated = GeneratedLines(notifications
            .Select(n => n["params"]!.AsObject()["message"]!.GetValue<string>())
            .ToList());
        Assert.NotEmpty(generated);
        Assert.All(generated, g => Assert.Matches(@"^\d{2}:\d{2}$", g.Time));
        Assert.All(generated, g => Assert.Contains(g.Tokens, new[] { 1, 2 }));
    }

    // ---------- start tool (async execution contract) ----------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_MissingPrompt_ReturnsIsErrorWithoutBackendCall()
    {
        var stub = new StubHttpMessageHandler(_ => TestSupport.Ok());
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject(), toolName: McpServer.StartToolName));

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Equal("Missing required argument 'prompt'.", result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());
        Assert.Empty(stub.Requests); // no health check, no completion request
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_HappyPath_ReturnsStartedPayloadAndCompletesInBackground()
    {
        var stub = StreamingStub();
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(2, new JsonObject { ["prompt"] = "why?" }, toolName: McpServer.StartToolName));

        // The started payload is the only stdout line (no progress notifications: no _meta sent).
        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.False(result["isError"]!.GetValue<bool>());
        var payload = JsonNode.Parse(result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>())!.AsObject();
        Assert.Equal("started", payload["status"]!.GetValue<string>());
        var jobId = payload["job_id"]!.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(jobId));
        Assert.Contains(jobId, payload["next_action"]!.GetValue<string>());

        // The background job must complete on its own and record the completion text.
        TestSupport.WaitFor(() => server.GetJobStatus(jobId) == "completed", TimeSpan.FromSeconds(10));
        Assert.Equal("42 is the answer.", server.GetJobOutput(jobId));

        // The health pre-check ran, and the completion POST carried the prompt.
        Assert.Contains(stub.Requests, r => r.Path == "/health");
        var completionRequest = Assert.Single(stub.Requests, r => r.Path == "/v1/chat/completions");
        var completionPayload = JsonNode.Parse(completionRequest.Body!)!.AsObject();
        Assert.Equal("test-model", completionPayload["model"]!.GetValue<string>());
        Assert.True(completionPayload["stream"]!.GetValue<bool>());
        var messages = completionPayload["messages"]!.AsArray();
        Assert.Equal("user", messages[0]!.AsObject()["role"]!.GetValue<string>());
        Assert.Equal("why?", messages[0]!.AsObject()["content"]!.GetValue<string>());
        Assert.Equal("system", messages[1]!.AsObject()["role"]!.GetValue<string>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_WhileJobInFlight_RejectsDuplicateWithBusyMessage()
    {
        // Block the first job's completion POST until the test releases it, so the
        // in-flight guard is deterministically observable.
        var gate = new TaskCompletionSource();
        var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"42\"}}],\"usage\":{\"completion_tokens\":1}}\n"
            + "data: {\"choices\":[{\"delta\":{\"content\":\" is the answer.\"}}],\"usage\":{\"completion_tokens\":2}}\n"
            + "data: [DONE]\n\n";
        var stub = new StubHttpMessageHandler(request =>
            request.RequestUri?.AbsolutePath == "/v1/chat/completions"
                ? (gate.Task.Wait(TimeSpan.FromSeconds(10))
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(sse))) }
                    : throw new TimeoutException("completion was never released"))
                : TestSupport.Ok());
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "first?" }, toolName: McpServer.StartToolName));

        var started = Assert.Single(TestSupport.ParseLines(stdout));
        var startedPayload = JsonNode.Parse(started["result"]!.AsObject()["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>())!.AsObject();
        var jobId = startedPayload["job_id"]!.GetValue<string>();

        // A second start while the first is in flight must be rejected, naming the job.
        await server.HandleLineAsync(TestSupport.MakeToolsCall(2, new JsonObject { ["prompt"] = "second?" }, toolName: McpServer.StartToolName));

        var busy = Assert.Single(TestSupport.ParseLines(stdout).Skip(1));
        var busyResult = busy["result"]!.AsObject();
        Assert.True(busyResult["isError"]!.GetValue<bool>());
        Assert.Contains(jobId, busyResult["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());

        // Once released, the first job completes and its output is observable.
        gate.SetResult();
        TestSupport.WaitFor(() => server.GetJobStatus(jobId) == "completed", TimeSpan.FromSeconds(10));
        Assert.Equal("42 is the answer.", server.GetJobOutput(jobId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_MaxJobsTwo_AdmitsTwoConcurrentJobs_RejectsThirdWithCapacityMessage()
    {
        // MaxJobs=2: two gated generations stay in flight at once; the third start
        // must be rejected without touching the backend, naming both in-flight jobs.
        var gate = new TaskCompletionSource();
        var stub = GatedCompletionStub(gate);
        var progress = new InMemoryProgressLogger();
        var stdout = new StringWriter();
        using var server = new McpServer(
            new ServerConfig("http://localhost:8080", "test-model", "test-status.log", maxJobs: 2),
            progress, stub, stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "first?" }, toolName: McpServer.StartToolName));
        await server.HandleLineAsync(TestSupport.MakeToolsCall(2, new JsonObject { ["prompt"] = "second?" }, toolName: McpServer.StartToolName));

        // Both starts are accepted while under capacity (no _meta sent, so no progress lines).
        var accepted = TestSupport.ParseLines(stdout);
        Assert.Equal(2, accepted.Count);
        var jobIds = accepted.Select(line => ResultPayload(line)["job_id"]!.GetValue<string>()).ToList();
        Assert.Equal(2, jobIds.Distinct().Count());

        // The third start exceeds MaxJobs=2: rejected, naming both in-flight jobs.
        await server.HandleLineAsync(TestSupport.MakeToolsCall(3, new JsonObject { ["prompt"] = "third?" }, toolName: McpServer.StartToolName));
        var busy = Assert.Single(TestSupport.ParseLines(stdout).Skip(2));
        var busyResult = busy["result"]!.AsObject();
        Assert.True(busyResult["isError"]!.GetValue<bool>());
        var busyText = busyResult["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>();
        Assert.All(jobIds, id => Assert.Contains(id, busyText));

        // Once both jobs settle, capacity frees up: a new start is accepted again.
        gate.SetResult();
        TestSupport.WaitFor(() => jobIds.All(id => server.GetJobStatus(id) == "completed"), TimeSpan.FromSeconds(10));
        await server.HandleLineAsync(TestSupport.MakeToolsCall(4, new JsonObject { ["prompt"] = "fourth?" }, toolName: McpServer.StartToolName));
        var freed = Assert.Single(TestSupport.ParseLines(stdout).Skip(3));
        Assert.False(freed["result"]!.AsObject()["isError"]!.GetValue<bool>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_BackendUnreachable_ReturnsOfflineMessageAndNoJob()
    {
        var stub = new StubHttpMessageHandler(_ => throw new HttpRequestException("connection refused"));
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(3, new JsonObject { ["prompt"] = "boom?" }, toolName: McpServer.StartToolName));

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Equal(McpServer.OfflineMessage, result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());
        Assert.Equal("/health", Assert.Single(stub.Requests).Path); // pre-check only; no job, no completion
    }

    // ---------- result tool (async execution contract) ----------

    /// <summary>
    /// Stub whose completion POST blocks until <paramref name="gate"/> is signaled;
    /// every other path (health pre-check, T0 snapshot, /slots polls) answers 200 OK.
    /// </summary>
    private static StubHttpMessageHandler GatedCompletionStub(TaskCompletionSource gate)
    {
        // Same SSE body as StreamingStub: two content chunks plus [DONE].
        var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"42\"}}],\"usage\":{\"completion_tokens\":1}}\n"
            + "data: {\"choices\":[{\"delta\":{\"content\":\" is the answer.\"}}],\"usage\":{\"completion_tokens\":2}}\n"
            + "data: [DONE]\n\n";
        return new StubHttpMessageHandler(request =>
            request.RequestUri?.AbsolutePath == "/v1/chat/completions"
                ? (gate.Task.Wait(TimeSpan.FromSeconds(10))
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(sse))) }
                    : throw new TimeoutException("completion was never released"))
                : TestSupport.Ok());
    }

    /// <summary>Matches the <c>generated: N tokens (mm:ss[, R.R tok/s])</c> telemetry payload.</summary>
    private const string TelemetryPattern = @"^generated: \d+ tokens \(\d{2}:\d{2}(?:, \d+\.\d tok/s)?\)$";

    /// <summary>Parses the JSON payload carried by a result-tool response line.</summary>
    private static JsonObject ResultPayload(JsonObject responseLine) =>
        JsonNode.Parse(responseLine["result"]!.AsObject()["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>())!.AsObject();

    /// <summary>Drives a <c>start</c> call against <paramref name="server"/> and returns the started job id.</summary>
    private static async Task<string> StartJobAsync(McpServer server, StringWriter stdout)
    {
        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "why?" }, toolName: McpServer.StartToolName));
        var started = Assert.Single(TestSupport.ParseLines(stdout));
        return ResultPayload(started)["job_id"]!.GetValue<string>();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Result_MissingJobId_ReturnsIsErrorWithoutBackendCall()
    {
        var stub = new StubHttpMessageHandler(_ => TestSupport.Ok());
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject(), toolName: McpServer.ResultToolName));

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Equal("Missing required argument 'job_id'.", result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());
        Assert.Empty(stub.Requests); // validation never touches the backend
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Result_UnknownJobId_ReturnsIsErrorWithoutBackendCall()
    {
        var stub = new StubHttpMessageHandler(_ => TestSupport.Ok());
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["job_id"] = "no-such-job" }, toolName: McpServer.ResultToolName));

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Equal("Unknown job_id: no-such-job", result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());
        Assert.Empty(stub.Requests);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Result_GatedJob_ReportsRunningThenCompleted()
    {
        var gate = new TaskCompletionSource();
        var stub = GatedCompletionStub(gate);
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        var jobId = await StartJobAsync(server, stdout);

        // wait=false while the completion POST is gated: deterministic "running" snapshot.
        await server.HandleLineAsync(TestSupport.MakeToolsCall(2, new JsonObject { ["job_id"] = jobId }, toolName: McpServer.ResultToolName));
        var running = ResultPayload(Assert.Single(TestSupport.ParseLines(stdout).Skip(1)));
        Assert.Equal("running", running["status"]!.GetValue<string>());
        Assert.Equal(jobId, running["job_id"]!.GetValue<string>());
        Assert.Matches(TelemetryPattern, running["telemetry"]!.GetValue<string>());
        Assert.False(running.ContainsKey("output")); // no output while unsettled

        // Once released, the settled outcome is readable with wait=false.
        gate.SetResult();
        TestSupport.WaitFor(() => server.GetJobStatus(jobId) == "completed", TimeSpan.FromSeconds(10));
        await server.HandleLineAsync(TestSupport.MakeToolsCall(3, new JsonObject { ["job_id"] = jobId }, toolName: McpServer.ResultToolName));
        var completed = ResultPayload(Assert.Single(TestSupport.ParseLines(stdout).Skip(2)));
        Assert.Equal("completed", completed["status"]!.GetValue<string>());
        Assert.Equal("42 is the answer.", completed["output"]!.GetValue<string>());
        Assert.Matches(TelemetryPattern, completed["telemetry"]!.GetValue<string>());
        Assert.False(completed.ContainsKey("error"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Result_GatedJob_WaitTrueBlocksUntilGenerationFinishes()
    {
        var gate = new TaskCompletionSource();
        var stub = GatedCompletionStub(gate);
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        var jobId = await StartJobAsync(server, stdout);

        var call = server.HandleLineAsync(TestSupport.MakeToolsCall(2,
            new JsonObject { ["job_id"] = jobId, ["wait"] = true }, toolName: McpServer.ResultToolName));

        // The blocking call must not respond while the completion POST is gated.
        await Task.Delay(250);
        Assert.False(call.IsCompleted, "wait=true responded before the generation finished.");

        gate.SetResult();
        await call;

        var payload = ResultPayload(Assert.Single(TestSupport.ParseLines(stdout).Skip(1)));
        Assert.Equal("completed", payload["status"]!.GetValue<string>());
        Assert.Equal("42 is the answer.", payload["output"]!.GetValue<string>());
        Assert.Matches(TelemetryPattern, payload["telemetry"]!.GetValue<string>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Result_WaitTimesOut_ReportsTimeoutStatus()
    {
        // waitTimeoutSeconds: 1 → the blocking result call gives up after ~1s.
        var gate = new TaskCompletionSource();
        var stub = GatedCompletionStub(gate);
        var progress = new InMemoryProgressLogger();
        var stdout = new StringWriter();
        using var server = new McpServer(
            new ServerConfig("http://localhost:8080", "test-model", "test-status.log", waitTimeoutSeconds: 1),
            progress, stub, stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        var jobId = await StartJobAsync(server, stdout);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(2,
            new JsonObject { ["job_id"] = jobId, ["wait"] = true }, toolName: McpServer.ResultToolName));
        var response = Assert.Single(TestSupport.ParseLines(stdout).Skip(1));
        Assert.True(response["result"]!.AsObject()["isError"]!.GetValue<bool>());
        var payload = ResultPayload(response);
        Assert.Equal("timeout", payload["status"]!.GetValue<string>());
        Assert.Contains(jobId, payload["next_action"]!.GetValue<string>());
        Assert.Matches(TelemetryPattern, payload["telemetry"]!.GetValue<string>());

        // Clean teardown: release the gate so the background job completes on its own.
        gate.SetResult();
        TestSupport.WaitFor(() => server.GetJobStatus(jobId) == "completed", TimeSpan.FromSeconds(10));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Result_EarlyUnblockFlow_WaitFalseSnapshotsThenWaitTrueBlocks()
    {
        // The documented early-unblock flow: start -> result(wait=false) -> result(wait=true).
        var gate = new TaskCompletionSource();
        var stub = GatedCompletionStub(gate);
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        var jobId = await StartJobAsync(server, stdout);

        // wait=false answers immediately with a running snapshot while the POST is gated.
        await server.HandleLineAsync(TestSupport.MakeToolsCall(2, new JsonObject { ["job_id"] = jobId }, toolName: McpServer.ResultToolName));
        var running = ResultPayload(Assert.Single(TestSupport.ParseLines(stdout).Skip(1)));
        Assert.Equal("running", running["status"]!.GetValue<string>());
        Assert.Equal(jobId, running["job_id"]!.GetValue<string>());
        Assert.Matches(TelemetryPattern, running["telemetry"]!.GetValue<string>());
        Assert.False(running.ContainsKey("output")); // no output while unsettled

        // wait=true blocks until the generation finishes — it must not respond while gated.
        var waitCall = server.HandleLineAsync(TestSupport.MakeToolsCall(3,
            new JsonObject { ["job_id"] = jobId, ["wait"] = true }, toolName: McpServer.ResultToolName));
        await Task.Delay(250);
        Assert.False(waitCall.IsCompleted, "wait=true responded before the generation finished.");

        gate.SetResult();
        await waitCall;

        var completed = ResultPayload(Assert.Single(TestSupport.ParseLines(stdout).Skip(2)));
        Assert.Equal("completed", completed["status"]!.GetValue<string>());
        Assert.Equal("42 is the answer.", completed["output"]!.GetValue<string>());
        Assert.Matches(TelemetryPattern, completed["telemetry"]!.GetValue<string>());
    }

    // ---------- cancel tool (async execution contract) ----------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Cancel_UnblocksWaitingResult_ReportsCancelled()
    {
        // The gated completion is never released during the assertions: the background
        // generation stays parked, so the cancel-driven unblock is deterministic.
        var gate = new TaskCompletionSource();
        var stub = GatedCompletionStub(gate);
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        var jobId = await StartJobAsync(server, stdout);

        // A blocking result call stays pending while the generation is gated.
        var waitCall = server.HandleLineAsync(TestSupport.MakeToolsCall(2,
            new JsonObject { ["job_id"] = jobId, ["wait"] = true }, toolName: McpServer.ResultToolName));
        await Task.Delay(250);
        Assert.False(waitCall.IsCompleted, "result(wait=true) responded before cancel().");

        // cancel() answers with the cancelled job ids and unblocks the waiting result.
        await server.HandleLineAsync(TestSupport.MakeToolsCall(3, new JsonObject(), toolName: McpServer.CancelToolName));
        await waitCall; // the cancel signal unblocks the waiting result

        // Responses are identified by their JSON-RPC request id, not write order:
        // the cancel-driven unblock races the cancel response write.
        var lines = TestSupport.ParseLines(stdout);
        var cancelLine = Assert.Single(lines, l => l["id"]?.GetValue<int>() == 3);
        Assert.False(cancelLine["result"]!.AsObject()["isError"]!.GetValue<bool>());
        var cancelPayload = ResultPayload(cancelLine);
        Assert.Equal("cancelled", cancelPayload["status"]!.GetValue<string>());
        Assert.Equal(new[] { jobId }, cancelPayload["job_ids"]!.AsArray().Select(n => n!.GetValue<string>()));

        // The waiting result call completed promptly thanks to the cancel signal.
        var settledPayload = ResultPayload(Assert.Single(lines, l => l["id"]?.GetValue<int>() == 2));
        Assert.Equal("cancelled", settledPayload["status"]!.GetValue<string>());
        Assert.Matches(TelemetryPattern, settledPayload["telemetry"]!.GetValue<string>());

        // A second cancel() with nothing non-terminal left reports NoInFlightMessage;
        // a targeted cancel(job_id) of the settled job stays an idempotent success.
        await server.HandleLineAsync(TestSupport.MakeToolsCall(4, new JsonObject(), toolName: McpServer.CancelToolName));
        await server.HandleLineAsync(TestSupport.MakeToolsCall(5, new JsonObject { ["job_id"] = jobId }, toolName: McpServer.CancelToolName));
        var allLines = TestSupport.ParseLines(stdout);
        var secondCancel = Assert.Single(allLines, l => l["id"]?.GetValue<int>() == 4);
        Assert.True(secondCancel["result"]!.AsObject()["isError"]!.GetValue<bool>());
        Assert.Equal(McpServer.NoInFlightMessage, secondCancel["result"]!.AsObject()["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());

        var idempotentPayload = ResultPayload(Assert.Single(allLines, l => l["id"]?.GetValue<int>() == 5));
        Assert.Equal("cancelled", idempotentPayload["status"]!.GetValue<string>());
        Assert.Equal(new[] { jobId }, idempotentPayload["job_ids"]!.AsArray().Select(n => n!.GetValue<string>()));

        // Clean teardown: release the gate so the background job settles on its own.
        gate.SetResult();
        TestSupport.WaitFor(() => server.GetJobStatus(jobId) is "completed" or "cancelled" or "failed", TimeSpan.FromSeconds(10));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Cancel_WithNoInFlightJob_ReturnsIsErrorWithoutBackendCall()
    {
        var stub = new StubHttpMessageHandler(_ => TestSupport.Ok());
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject(), toolName: McpServer.CancelToolName));

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Equal(McpServer.NoInFlightMessage, result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());
        Assert.Empty(stub.Requests); // cancel never touches the backend
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Cancel_WithJobId_CancelsOnlyThatJob()
    {
        // MaxJobs=2 keeps both gated generations in flight: a targeted cancel(job_id)
        // must cancel that job only — the other stays running, its waiter stays blocked.
        var gate = new TaskCompletionSource();
        var stub = GatedCompletionStub(gate);
        var progress = new InMemoryProgressLogger();
        var stdout = new StringWriter();
        using var server = new McpServer(
            new ServerConfig("http://localhost:8080", "test-model", "test-status.log", maxJobs: 2),
            progress, stub, stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "first?" }, toolName: McpServer.StartToolName));
        await server.HandleLineAsync(TestSupport.MakeToolsCall(2, new JsonObject { ["prompt"] = "second?" }, toolName: McpServer.StartToolName));
        var started = TestSupport.ParseLines(stdout);
        var jobIdA = ResultPayload(started[0])["job_id"]!.GetValue<string>();
        var jobIdB = ResultPayload(started[1])["job_id"]!.GetValue<string>();
        Assert.NotEqual(jobIdA, jobIdB);

        // A waiter on job B stays blocked while job A is cancelled.
        var waitCallB = server.HandleLineAsync(TestSupport.MakeToolsCall(3,
            new JsonObject { ["job_id"] = jobIdB, ["wait"] = true }, toolName: McpServer.ResultToolName));
        await Task.Delay(250);
        Assert.False(waitCallB.IsCompleted, "result(wait=true) responded before cancel().");

        // cancel(job_id=A) cancels A only.
        await server.HandleLineAsync(TestSupport.MakeToolsCall(4,
            new JsonObject { ["job_id"] = jobIdA }, toolName: McpServer.CancelToolName));
        var cancelPayload = ResultPayload(Assert.Single(TestSupport.ParseLines(stdout), l => l["id"]?.GetValue<int>() == 4));
        Assert.Equal("cancelled", cancelPayload["status"]!.GetValue<string>());
        Assert.Equal(new[] { jobIdA }, cancelPayload["job_ids"]!.AsArray().Select(n => n!.GetValue<string>()));

        // A is terminal; B is still running and its waiter is still blocked.
        TestSupport.WaitFor(() => server.GetJobStatus(jobIdA) == "cancelled", TimeSpan.FromSeconds(10));
        Assert.Equal("running", server.GetJobStatus(jobIdB));
        Assert.False(waitCallB.IsCompleted, "targeted cancel(A) unblocked B's waiter.");

        // Clean teardown: release the gate; B completes on its own, unblocking its waiter.
        gate.SetResult();
        await waitCallB;
        var settled = ResultPayload(Assert.Single(TestSupport.ParseLines(stdout), l => l["id"]?.GetValue<int>() == 3));
        Assert.Equal("completed", settled["status"]!.GetValue<string>());
        TestSupport.WaitFor(() => server.GetJobStatus(jobIdA) is "completed" or "cancelled" or "failed", TimeSpan.FromSeconds(10));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Cancel_All_CancelsEveryInFlightJob()
    {
        // MaxJobs=2: both gated generations are in flight; a cancel() with no job_id
        // cancels every non-terminal job and names them all in the payload.
        var gate = new TaskCompletionSource();
        var stub = GatedCompletionStub(gate);
        var progress = new InMemoryProgressLogger();
        var stdout = new StringWriter();
        using var server = new McpServer(
            new ServerConfig("http://localhost:8080", "test-model", "test-status.log", maxJobs: 2),
            progress, stub, stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "first?" }, toolName: McpServer.StartToolName));
        await server.HandleLineAsync(TestSupport.MakeToolsCall(2, new JsonObject { ["prompt"] = "second?" }, toolName: McpServer.StartToolName));
        var started = TestSupport.ParseLines(stdout);
        var jobIds = new[]
        {
            ResultPayload(started[0])["job_id"]!.GetValue<string>(),
            ResultPayload(started[1])["job_id"]!.GetValue<string>()
        };

        // cancel() cancels both; the payload names both ids (order-independent).
        await server.HandleLineAsync(TestSupport.MakeToolsCall(3, new JsonObject(), toolName: McpServer.CancelToolName));
        var cancelPayload = ResultPayload(Assert.Single(TestSupport.ParseLines(stdout), l => l["id"]?.GetValue<int>() == 3));
        Assert.Equal("cancelled", cancelPayload["status"]!.GetValue<string>());
        var cancelledIds = cancelPayload["job_ids"]!.AsArray().Select(n => n!.GetValue<string>()).OrderBy(id => id, StringComparer.Ordinal).ToList();
        Assert.Equal(jobIds.OrderBy(id => id, StringComparer.Ordinal), cancelledIds);

        // Both jobs are terminal; a second cancel() finds nothing non-terminal.
        TestSupport.WaitFor(() => jobIds.All(id => server.GetJobStatus(id) == "cancelled"), TimeSpan.FromSeconds(10));
        await server.HandleLineAsync(TestSupport.MakeToolsCall(4, new JsonObject(), toolName: McpServer.CancelToolName));
        var second = Assert.Single(TestSupport.ParseLines(stdout), l => l["id"]?.GetValue<int>() == 4);
        Assert.True(second["result"]!.AsObject()["isError"]!.GetValue<bool>());
        Assert.Equal(McpServer.NoInFlightMessage, second["result"]!.AsObject()["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());

        // Clean teardown: release the gate so both background tasks settle on their own.
        gate.SetResult();
        TestSupport.WaitFor(() => jobIds.All(id => server.GetJobStatus(id) is "completed" or "cancelled" or "failed"), TimeSpan.FromSeconds(10));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_BeyondRetentionCap_PrunesOldestSettledJobs()
    {
        // Retention (docs/DESIGN.md § Cancellation & job lifecycle): the registry
        // keeps at most JobRegistry.RetainedTerminalJobs settled jobs lookup-able;
        // admission prunes the oldest by start order. Default MaxJobs=1 forces
        // sequential start→settle, so each job settles before the next starts and
        // the (cap+2)-th admission is the first to find the terminal count over cap.
        var stub = StreamingStub();
        var progress = new InMemoryProgressLogger();
        using var server = NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        var total = JobRegistry.RetainedTerminalJobs + 2;
        var jobIds = new List<string>(total);
        for (var i = 0; i < total; i++)
        {
            await server.HandleLineAsync(TestSupport.MakeToolsCall(i + 1, new JsonObject { ["prompt"] = "why?" }, toolName: McpServer.StartToolName));
            var jobId = ResultPayload(Assert.Single(TestSupport.ParseLines(stdout).Skip(jobIds.Count)))["job_id"]!.GetValue<string>();
            jobIds.Add(jobId);
            TestSupport.WaitFor(() => server.GetJobStatus(jobId) == "completed", TimeSpan.FromSeconds(10));
        }

        // The oldest settled job was pruned: its id now looks up as unknown —
        // exactly like a never-issued one — for both result and cancel.
        await server.HandleLineAsync(TestSupport.MakeToolsCall(100, new JsonObject { ["job_id"] = jobIds[0] }, toolName: McpServer.ResultToolName));
        await server.HandleLineAsync(TestSupport.MakeToolsCall(101, new JsonObject { ["job_id"] = jobIds[0] }, toolName: McpServer.CancelToolName));
        foreach (var probe in TestSupport.ParseLines(stdout).Skip(total))
        {
            var result = probe["result"]!.AsObject();
            Assert.True(result["isError"]!.GetValue<bool>());
            Assert.Equal($"Unknown job_id: {jobIds[0]}", result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());
        }

        // The newest settled job is still lookup-able with its output.
        await server.HandleLineAsync(TestSupport.MakeToolsCall(102, new JsonObject { ["job_id"] = jobIds[^1] }, toolName: McpServer.ResultToolName));
        var recent = ResultPayload(Assert.Single(TestSupport.ParseLines(stdout).Skip(total + 2)));
        Assert.Equal("completed", recent["status"]!.GetValue<string>());
        Assert.Equal("42 is the answer.", recent["output"]!.GetValue<string>());
    }
}