using System.Text.Json.Nodes;
using LlamaMCP;

namespace LlamaMCP.Tests;

/// <summary>
/// Live integration tests that require a real llama-server backend. Each test loads
/// the single appsettings.json copied next to the test executable (the app project's
/// file) via <see cref="ServerConfig.Load(string[], string?)"/> with no arguments and
/// drives real HTTP against its <see cref="ServerConfig.BaseUrl"/>/<see cref="ServerConfig.Model"/>.
/// Excluded from offline runs with <c>--filter "Category!=Live"</c>.
///
/// CONSTRAINT — the s-r815 backend model is HUGE and slow. Keep every live payload
/// minimal: short question, empty/tiny context, small max_tokens, thinking off, and
/// as few generation-triggering calls as possible (exactly one in this class; the
/// other tests are plain GETs that never touch the model). Any new Live test must
/// follow the same rule or the whole suite becomes unbearably slow.
///
/// The generation test additionally runs a background <see cref="SlotActivityWatcher"/>
/// that polls GET {BaseUrl}/slots — the same liveness signal the application itself
/// polls — so test output (and any timeout failure message) shows whether the backend
/// slot was actively decoding: slow-but-working vs. dead.
/// </summary>
public sealed class LiveServerTests
{
    private static readonly TimeSpan LiveTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Upper bound for the single generation-triggering test. The backend is slow by
    /// design, but a stalled stream must fail the test, not hang the suite forever.
    /// </summary>
    private static readonly TimeSpan LiveGenerationTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Loads the single real configuration: appsettings.json beside the test executable.</summary>
    private static ServerConfig LoadLiveConfig() => ServerConfig.Load([]);

    [Fact]
    [Trait("Category", "Live")]
    public async Task HealthEndpoint_ReturnsSuccess()
    {
        var config = LoadLiveConfig();
        using var http = new HttpClient(new SocketsHttpHandler()) { Timeout = LiveTimeout };

        var response = await http.GetAsync($"{config.BaseUrl}/health");

        response.EnsureSuccessStatusCode();
    }

    [Fact]
    [Trait("Category", "Live")]
    public async Task SlotsEndpoint_ReturnsJsonArray()
    {
        var config = LoadLiveConfig();
        using var http = new HttpClient(new SocketsHttpHandler()) { Timeout = LiveTimeout };

        var body = await http.GetStringAsync($"{config.BaseUrl}/slots");

        Assert.IsType<JsonArray>(JsonNode.Parse(body));
    }

    [Fact]
    [Trait("Category", "Live")]
    public async Task StartResultFlow_ShortGeneration_CompletesWithOutput()
    {
        var config = LoadLiveConfig();
        var progress = new InMemoryProgressLogger();
        var stdout = new StringWriter();
        using var server = new McpServer(config, progress, new SocketsHttpHandler(), stdout);
        server.SlotsPollInterval = TimeSpan.FromSeconds(5); // keep the background poller quiet

        // Minimal payload on purpose (see class constraint): short prompt, no context,
        // thinking off (default), max_tokens capped at 64 — the model only owes one word.
        // 1. start: answers immediately with the started payload (health pre-check ~3s)
        //    while the generation runs in the background. This is the suite's single
        //    generation-triggering call.
        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject
        {
            ["prompt"] = "Reply with a single word: what is 2 + 2?",
            ["max_tokens"] = 64
        }, toolName: McpServer.StartToolName));

        var started = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.Null(started["error"]);
        var startedResult = started["result"]!.AsObject();
        Assert.False(startedResult["isError"]!.GetValue<bool>());
        var startedPayload = JsonNode.Parse(startedResult["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>())!.AsObject();
        Assert.Equal("started", startedPayload["status"]!.GetValue<string>());
        var jobId = startedPayload["job_id"]!.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(jobId));

        // 2. result(wait=true): blocks until the generation settles. Bound the wait so
        //    a stalled/slow backend fails fast instead of hanging the suite. In parallel,
        //    watch GET {BaseUrl}/slots — the same liveness signal the app polls — so a
        //    failure message can say whether the backend was actively decoding (slow)
        //    or dead (stalled).
        var resultCall = server.HandleLineAsync(TestSupport.MakeToolsCall(2, new JsonObject
        {
            ["job_id"] = jobId,
            ["wait"] = true
        }, toolName: McpServer.ResultToolName));

        using var watcher = new SlotActivityWatcher(config.BaseUrl, TimeSpan.FromSeconds(5));
        var finished = await Task.WhenAny(resultCall, Task.Delay(LiveGenerationTimeout));
        var diagnosis = watcher.StopAndSummarize();
        Assert.True(
            ReferenceEquals(resultCall, finished),
            $"Generation did not complete within {LiveGenerationTimeout}. {diagnosis}");
        await resultCall; // surface any transport exception

        // 3. The settled payload carries the completion text.
        var response = Assert.Single(TestSupport.ParseLines(stdout).Skip(1));
        Assert.Null(response["error"]);
        var result = response["result"]!.AsObject();
        Assert.False(result["isError"]!.GetValue<bool>());
        var payload = JsonNode.Parse(result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>())!.AsObject();
        Assert.Equal("completed", payload["status"]!.GetValue<string>());
        var output = payload["output"]?.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(output));
    }
}