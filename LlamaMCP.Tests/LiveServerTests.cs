using System.Text.Json.Nodes;
using LlamaMCP;

namespace LlamaMCP.Tests;

/// <summary>
/// Live integration tests that require a real llama-server backend. Each test loads
/// the single appsettings.json copied next to the test executable (the app project's
/// file) via <see cref="ServerConfig.Load(string[], string?)"/> with no arguments and
/// drives real HTTP against its <see cref="ServerConfig.BaseUrl"/>/<see cref="ServerConfig.Model"/>.
/// Excluded from offline runs with <c>--filter "Category!=Live"</c>.
/// </summary>
public sealed class LiveServerTests
{
    private static readonly TimeSpan LiveTimeout = TimeSpan.FromSeconds(60);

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

        await server.HandleLineAsync(TestSupport.MakeToolsCall(1, new JsonObject
        {
            ["question"] = "Reply with a single word: what is 2 + 2?",
            ["max_tokens"] = 64
        }));

        var response = Assert.Single(TestSupport.ParseLines(stdout));
        Assert.Null(response["error"]);
        var result = response["result"]!.AsObject();
        Assert.False(result["isError"]!.GetValue<bool>());
        var text = result["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(text));
    }
}