using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LlamaMCP;

namespace LlamaMCP.Tests;

/// <summary>
/// Job-lifecycle end-to-end tests: the start/result/cancel async execution
/// contract plus the /slots generation-telemetry lines. Drive the real
/// <see cref="McpServer"/> through <see cref="McpServer.HandleLineAsync(string)"/>
/// with a stubbed HTTP transport, exactly as the stdio entry point would.
/// JSON-RPC/MCP protocol surface lives in <see cref="ProtocolSurfaceTests"/>.
/// </summary>
public sealed class JobLifecycleTests
{
    /// <summary>Matches the <c>generated: N tokens (mm:ss[, R.R tok/s])</c> telemetry payload.</summary>
    private const string TelemetryPattern = @"^generated: \d+ tokens \(\d{2}:\d{2}(?:, \d+\.\d tok/s)?\)$";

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

    // ---------- start tool (async execution contract) ----------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_WhitespacePrompt_ReturnsIsErrorWithoutBackendCall()
    {
        var stub = new StubHttpMessageHandler(_ => TestSupport.Ok());
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(stub, progress, out var stdout);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "   " }, toolName: McpServer.StartToolName));

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Equal("Missing required argument 'prompt'.", result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());
        Assert.Empty(stub.Requests); // no health check, no completion request
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_BackendReturns503_ReturnsLoadingMessage()
    {
        var stub = new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("loading") });
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(stub, progress, out var stdout);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(6, new JsonObject { ["prompt"] = "still ok?" }, toolName: McpServer.StartToolName));

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Equal(McpServer.LoadingMessage, result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_MissingPrompt_ReturnsIsErrorWithoutBackendCall()
    {
        var stub = new StubHttpMessageHandler(_ => TestSupport.Ok());
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(stub, progress, out var stdout);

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
        var stub = TestSupport.StreamingStub();
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(stub, progress, out var stdout);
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
        var stub = TestSupport.GatedCompletionStub(gate);
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(stub, progress, out var stdout);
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
        var stub = TestSupport.GatedCompletionStub(gate);
        var progress = new InMemoryProgressLogger();
        var stdout = new StringWriter();
        using var server = new McpServer(
            TestSupport.TestConfig(maxJobs: 2),
            progress, stub, stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "first?" }, toolName: McpServer.StartToolName));
        await server.HandleLineAsync(TestSupport.MakeToolsCall(2, new JsonObject { ["prompt"] = "second?" }, toolName: McpServer.StartToolName));

        // Both starts are accepted while under capacity (no _meta sent, so no progress lines).
        var accepted = TestSupport.ParseLines(stdout);
        Assert.Equal(2, accepted.Count);
        var jobIds = accepted.Select(line => TestSupport.ResultPayload(line)["job_id"]!.GetValue<string>()).ToList();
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
        using var server = TestSupport.NewServer(stub, progress, out var stdout);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(3, new JsonObject { ["prompt"] = "boom?" }, toolName: McpServer.StartToolName));

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        var result = response["result"]!.AsObject();
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Equal(McpServer.OfflineMessage, result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>());
        Assert.Equal("/health", Assert.Single(stub.Requests).Path); // pre-check only; no job, no completion
    }

    // ---------- generation telemetry ----------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_SingleSlotBackend_EmitsGeneratedProgressLines()
    {
        // T0 snapshot (single idle slot) is served to both the T0 fetch and the poller.
        var progress = new InMemoryProgressLogger();
        var stub = TestSupport.StreamingStub(SlotsJson(IdleSlot(0)));

        using var server = TestSupport.NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "why?" }, toolName: McpServer.StartToolName));

        var started = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.False(started["result"]!.AsObject()["isError"]!.GetValue<bool>());

        // Let the background job settle so every /slots poller line is recorded.
        var jobId = TestSupport.ResultPayload(started)["job_id"]!.GetValue<string>();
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
        var stub = TestSupport.StreamingStub(SlotsJson(slot));

        using var server = TestSupport.NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "why?" }, toolName: McpServer.StartToolName));

        var started = Assert.Single(TestSupport.ParseLines(stdout));
        var jobId = TestSupport.ResultPayload(started)["job_id"]!.GetValue<string>();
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
        var stub = TestSupport.StreamingStub();

        using var server = TestSupport.NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromSeconds(5); // keep the poller quiet during this test

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "why?" },
            meta: new JsonObject { ["progressToken"] = 1 }, toolName: McpServer.StartToolName));

        // The started payload is the first stdout line; the job's progress notifications
        // follow asynchronously — wait for the job to settle so both chunks are recorded.
        var jobId = TestSupport.ResultPayload(Assert.Single(TestSupport.ParseLines(stdout)))["job_id"]!.GetValue<string>();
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

        // MCP spec conformance: progress increases with each notification; the total
        // key is omitted when the true completion bound is unknown (no max_tokens sent).
        var progressValues = notifications
            .Select(n => n["params"]!.AsObject()["progress"]!.GetValue<int>())
            .ToList();
        Assert.Equal(new[] { 1, 2 }, progressValues);
        Assert.All(notifications, n => Assert.False(n["params"]!.AsObject().ContainsKey("total")));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_ProgressNotifications_OmitTotalWhenMaxTokensUnknown()
    {
        // Same flow as the echo test, focused on the params shape: with no explicit
        // max_tokens argument the total is unknowable and must be absent — never 0.
        var progress = new InMemoryProgressLogger();
        var stub = TestSupport.StreamingStub();

        using var server = TestSupport.NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromSeconds(5);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "why?" },
            meta: new JsonObject { ["progressToken"] = "tok-1" }, toolName: McpServer.StartToolName));

        var jobId = TestSupport.ResultPayload(Assert.Single(TestSupport.ParseLines(stdout)))["job_id"]!.GetValue<string>();
        TestSupport.WaitFor(() => server.GetJobStatus(jobId) == "completed", TimeSpan.FromSeconds(10));

        var notifications = TestSupport.ParseLines(stdout)
            .Where(l => l["method"]?.GetValue<string>() == "notifications/progress")
            .ToList();
        Assert.Equal(2, notifications.Count);
        Assert.All(notifications, n =>
        {
            var p = n["params"]!.AsObject();
            Assert.Equal("tok-1", p["progressToken"]!.GetValue<string>());
            Assert.False(p.ContainsKey("total"));
            Assert.True(p["progress"]!.GetValue<int>() >= 1);
        });
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_ProgressNotifications_CarryTotalWhenMaxTokensProvided()
    {
        // When the client supplies max_tokens the true completion bound is knowable,
        // so the spec-required total key is carried on every notification.
        var progress = new InMemoryProgressLogger();
        var stub = TestSupport.StreamingStub();

        using var server = TestSupport.NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromSeconds(5);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "why?", ["max_tokens"] = 512 },
            meta: new JsonObject { ["progressToken"] = 1 }, toolName: McpServer.StartToolName));

        var jobId = TestSupport.ResultPayload(Assert.Single(TestSupport.ParseLines(stdout)))["job_id"]!.GetValue<string>();
        TestSupport.WaitFor(() => server.GetJobStatus(jobId) == "completed", TimeSpan.FromSeconds(10));

        var notifications = TestSupport.ParseLines(stdout)
            .Where(l => l["method"]?.GetValue<string>() == "notifications/progress")
            .ToList();
        Assert.Equal(2, notifications.Count);
        Assert.All(notifications, n => Assert.Equal(512, n["params"]!.AsObject()["total"]!.GetValue<int>()));
    }

    // ---------- result tool (async execution contract) ----------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Result_MissingJobId_ReturnsIsErrorWithoutBackendCall()
    {
        var stub = new StubHttpMessageHandler(_ => TestSupport.Ok());
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(stub, progress, out var stdout);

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
        using var server = TestSupport.NewServer(stub, progress, out var stdout);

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
        var stub = TestSupport.GatedCompletionStub(gate);
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        var jobId = await TestSupport.StartJobAsync(server, stdout);

        // wait=false while the completion POST is gated: deterministic "running" snapshot.
        await server.HandleLineAsync(TestSupport.MakeToolsCall(2, new JsonObject { ["job_id"] = jobId }, toolName: McpServer.ResultToolName));
        var running = TestSupport.ResultPayload(Assert.Single(TestSupport.ParseLines(stdout).Skip(1)));
        Assert.Equal("running", running["status"]!.GetValue<string>());
        Assert.Equal(jobId, running["job_id"]!.GetValue<string>());
        Assert.Matches(TelemetryPattern, running["telemetry"]!.GetValue<string>());
        Assert.False(running.ContainsKey("output")); // no output while unsettled

        // Once released, the settled outcome is readable with wait=false.
        gate.SetResult();
        TestSupport.WaitFor(() => server.GetJobStatus(jobId) == "completed", TimeSpan.FromSeconds(10));
        await server.HandleLineAsync(TestSupport.MakeToolsCall(3, new JsonObject { ["job_id"] = jobId }, toolName: McpServer.ResultToolName));
        var completed = TestSupport.ResultPayload(Assert.Single(TestSupport.ParseLines(stdout).Skip(2)));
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
        var stub = TestSupport.GatedCompletionStub(gate);
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        var jobId = await TestSupport.StartJobAsync(server, stdout);

        var call = server.HandleLineAsync(TestSupport.MakeToolsCall(2,
            new JsonObject { ["job_id"] = jobId, ["wait"] = true }, toolName: McpServer.ResultToolName));

        // The blocking call must not respond while the completion POST is gated.
        await Task.Delay(250);
        Assert.False(call.IsCompleted, "wait=true responded before the generation finished.");

        gate.SetResult();
        await call;

        var payload = TestSupport.ResultPayload(Assert.Single(TestSupport.ParseLines(stdout).Skip(1)));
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
        var stub = TestSupport.GatedCompletionStub(gate);
        var progress = new InMemoryProgressLogger();
        var stdout = new StringWriter();
        using var server = new McpServer(
            TestSupport.TestConfig(waitTimeoutSeconds: 1),
            progress, stub, stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        var jobId = await TestSupport.StartJobAsync(server, stdout);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(2,
            new JsonObject { ["job_id"] = jobId, ["wait"] = true }, toolName: McpServer.ResultToolName));
        var response = Assert.Single(TestSupport.ParseLines(stdout).Skip(1));
        Assert.True(response["result"]!.AsObject()["isError"]!.GetValue<bool>());
        var payload = TestSupport.ResultPayload(response);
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
        var stub = TestSupport.GatedCompletionStub(gate);
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        var jobId = await TestSupport.StartJobAsync(server, stdout);

        // wait=false answers immediately with a running snapshot while the POST is gated.
        await server.HandleLineAsync(TestSupport.MakeToolsCall(2, new JsonObject { ["job_id"] = jobId }, toolName: McpServer.ResultToolName));
        var running = TestSupport.ResultPayload(Assert.Single(TestSupport.ParseLines(stdout).Skip(1)));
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

        var completed = TestSupport.ResultPayload(Assert.Single(TestSupport.ParseLines(stdout).Skip(2)));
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
        var stub = TestSupport.GatedCompletionStub(gate);
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        var jobId = await TestSupport.StartJobAsync(server, stdout);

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
        var cancelPayload = TestSupport.ResultPayload(cancelLine);
        Assert.Equal("cancelled", cancelPayload["status"]!.GetValue<string>());
        Assert.Equal(new[] { jobId }, cancelPayload["job_ids"]!.AsArray().Select(n => n!.GetValue<string>()));

        // The waiting result call completed promptly thanks to the cancel signal.
        var settledPayload = TestSupport.ResultPayload(Assert.Single(lines, l => l["id"]?.GetValue<int>() == 2));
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

        var idempotentPayload = TestSupport.ResultPayload(Assert.Single(allLines, l => l["id"]?.GetValue<int>() == 5));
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
        using var server = TestSupport.NewServer(stub, progress, out var stdout);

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
        var stub = TestSupport.GatedCompletionStub(gate);
        var progress = new InMemoryProgressLogger();
        var stdout = new StringWriter();
        using var server = new McpServer(
            TestSupport.TestConfig(maxJobs: 2),
            progress, stub, stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "first?" }, toolName: McpServer.StartToolName));
        await server.HandleLineAsync(TestSupport.MakeToolsCall(2, new JsonObject { ["prompt"] = "second?" }, toolName: McpServer.StartToolName));
        var started = TestSupport.ParseLines(stdout);
        var jobIdA = TestSupport.ResultPayload(started[0])["job_id"]!.GetValue<string>();
        var jobIdB = TestSupport.ResultPayload(started[1])["job_id"]!.GetValue<string>();
        Assert.NotEqual(jobIdA, jobIdB);

        // A waiter on job B stays blocked while job A is cancelled.
        var waitCallB = server.HandleLineAsync(TestSupport.MakeToolsCall(3,
            new JsonObject { ["job_id"] = jobIdB, ["wait"] = true }, toolName: McpServer.ResultToolName));
        await Task.Delay(250);
        Assert.False(waitCallB.IsCompleted, "result(wait=true) responded before cancel().");

        // cancel(job_id=A) cancels A only.
        await server.HandleLineAsync(TestSupport.MakeToolsCall(4,
            new JsonObject { ["job_id"] = jobIdA }, toolName: McpServer.CancelToolName));
        var cancelPayload = TestSupport.ResultPayload(Assert.Single(TestSupport.ParseLines(stdout), l => l["id"]?.GetValue<int>() == 4));
        Assert.Equal("cancelled", cancelPayload["status"]!.GetValue<string>());
        Assert.Equal(new[] { jobIdA }, cancelPayload["job_ids"]!.AsArray().Select(n => n!.GetValue<string>()));

        // A is terminal; B is still running and its waiter is still blocked.
        TestSupport.WaitFor(() => server.GetJobStatus(jobIdA) == "cancelled", TimeSpan.FromSeconds(10));
        Assert.Equal("running", server.GetJobStatus(jobIdB));
        Assert.False(waitCallB.IsCompleted, "targeted cancel(A) unblocked B's waiter.");

        // Clean teardown: release the gate; B completes on its own, unblocking its waiter.
        gate.SetResult();
        await waitCallB;
        var settled = TestSupport.ResultPayload(Assert.Single(TestSupport.ParseLines(stdout), l => l["id"]?.GetValue<int>() == 3));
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
        var stub = TestSupport.GatedCompletionStub(gate);
        var progress = new InMemoryProgressLogger();
        var stdout = new StringWriter();
        using var server = new McpServer(
            TestSupport.TestConfig(maxJobs: 2),
            progress, stub, stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject { ["prompt"] = "first?" }, toolName: McpServer.StartToolName));
        await server.HandleLineAsync(TestSupport.MakeToolsCall(2, new JsonObject { ["prompt"] = "second?" }, toolName: McpServer.StartToolName));
        var started = TestSupport.ParseLines(stdout);
        var jobIds = new[]
        {
            TestSupport.ResultPayload(started[0])["job_id"]!.GetValue<string>(),
            TestSupport.ResultPayload(started[1])["job_id"]!.GetValue<string>()
        };

        // cancel() cancels both; the payload names both ids (order-independent).
        await server.HandleLineAsync(TestSupport.MakeToolsCall(3, new JsonObject(), toolName: McpServer.CancelToolName));
        var cancelPayload = TestSupport.ResultPayload(Assert.Single(TestSupport.ParseLines(stdout), l => l["id"]?.GetValue<int>() == 3));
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
        var stub = TestSupport.StreamingStub();
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        var total = JobRegistry.RetainedTerminalJobs + 2;
        var jobIds = new List<string>(total);
        for (var i = 0; i < total; i++)
        {
            await server.HandleLineAsync(TestSupport.MakeToolsCall(i + 1, new JsonObject { ["prompt"] = "why?" }, toolName: McpServer.StartToolName));
            var jobId = TestSupport.ResultPayload(Assert.Single(TestSupport.ParseLines(stdout).Skip(jobIds.Count)))["job_id"]!.GetValue<string>();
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
        var recent = TestSupport.ResultPayload(Assert.Single(TestSupport.ParseLines(stdout).Skip(total + 2)));
        Assert.Equal("completed", recent["status"]!.GetValue<string>());
        Assert.Equal("42 is the answer.", recent["output"]!.GetValue<string>());
    }

    // ---------- T2: backend response hardening (LlamaClient) ----------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_OversizedCompletionStream_FailsWithLimitNamedInError()
    {
        // docs/DESIGN.md § Response-buffer bound: the client caps the backend
        // completion response stream at MaxResponseBufferSizeBytes. The stub
        // streams far more bytes than the configured limit; the job must settle
        // "failed" with the configured bound named in the error payload.
        var limit = 1024L; // bytes — far below the oversized stream below
        var oversized = new string('x', 256 * 1024); // 256 KiB of filler bytes
        var stub = new StubHttpMessageHandler(request =>
            request.RequestUri?.AbsolutePath == "/v1/chat/completions"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(oversized)))
                }
                : TestSupport.Ok());
        var progress = new InMemoryProgressLogger();
        var stdout = new StringWriter();
        using var server = new McpServer(
            TestSupport.TestConfig(maxResponseBufferSizeBytes: limit),
            progress, stub, stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        var jobId = await TestSupport.StartJobAsync(server, stdout);

        TestSupport.WaitFor(() => server.GetJobStatus(jobId) == "failed", TimeSpan.FromSeconds(10));
        await server.HandleLineAsync(TestSupport.MakeToolsCall(2, new JsonObject { ["job_id"] = jobId }, toolName: McpServer.ResultToolName));
        var failed = TestSupport.ResultPayload(Assert.Single(TestSupport.ParseLines(stdout).Skip(1)));
        Assert.Equal("failed", failed["status"]!.GetValue<string>());
        Assert.Contains(limit.ToString("N0"), failed["error"]!.GetValue<string>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_BackendErrorBody_IsPropagatedToJobError()
    {
        // docs/DESIGN.md § Error-body propagation: a non-success completion status
        // carries the backend's error body into the job's failure text, so the
        // caller sees what the backend actually said, not a bare status code.
        var stub = new StubHttpMessageHandler(request =>
            request.RequestUri?.AbsolutePath == "/v1/chat/completions"
                ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"context length exceeded\"}}")
                }
                : TestSupport.Ok());
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        var jobId = await TestSupport.StartJobAsync(server, stdout);

        TestSupport.WaitFor(() => server.GetJobStatus(jobId) == "failed", TimeSpan.FromSeconds(10));
        await server.HandleLineAsync(TestSupport.MakeToolsCall(2, new JsonObject { ["job_id"] = jobId }, toolName: McpServer.ResultToolName));
        var failed = TestSupport.ResultPayload(Assert.Single(TestSupport.ParseLines(stdout).Skip(1)));
        Assert.Equal("failed", failed["status"]!.GetValue<string>());
        var error = failed["error"]!.GetValue<string>();
        Assert.Contains("400", error); // the status code is still named
        Assert.Contains("context length exceeded", error); // and the backend's own message
    }
}