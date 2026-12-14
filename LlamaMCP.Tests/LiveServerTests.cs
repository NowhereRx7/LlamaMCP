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
    public async Task ConsultDeepReasoner_ShortCall_ReturnsNonErrorContent()
    {
        var config = LoadLiveConfig();
        var progress = new InMemoryProgressLogger();
        var stdout = new StringWriter();
        using var server = new McpServer(config, progress, new SocketsHttpHandler(), stdout);
        server.SlotsPollInterval = TimeSpan.FromSeconds(5); // keep the background poller quiet

        // Minimal payload on purpose (see class constraint): short question, no context,
        // thinking off (default), max_tokens capped at 64 — the model only owes one word.
        var call = server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject
        {
            ["question"] = "Reply with a single word: what is 2 + 2?",
            ["max_tokens"] = 64
        }));

        // Bound the wait so a stalled/slow backend fails fast instead of hanging the
        // suite. In parallel, watch GET {BaseUrl}/slots — the same liveness signal
        // the app polls — so a failure message can say whether the backend was
        // actively decoding (slow) or dead (stalled).
        using var watcher = new SlotActivityWatcher(config.BaseUrl, TimeSpan.FromSeconds(5));
        var finished = await Task.WhenAny(call, Task.Delay(LiveGenerationTimeout));
        var diagnosis = watcher.StopAndSummarize();
        Assert.True(
            ReferenceEquals(call, finished),
            $"Generation did not complete within {LiveGenerationTimeout}. {diagnosis}");
        await call; // surface any transport exception

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.Null(response["error"]);
        var result = response["result"]!.AsObject();
        Assert.False(result["isError"]!.GetValue<bool>());
        var text = result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(text));
    }
}