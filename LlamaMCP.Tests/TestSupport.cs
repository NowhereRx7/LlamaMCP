using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LlamaMCP.Tests;

/// <summary>
/// Shared helpers for the test project: a fully controllable <see cref="HttpMessageHandler"/>
/// stub (no real network access), a JSON-lines parser for captured stdout, a builder
/// for <c>tools/call</c> JSON-RPC request lines, and stub builders that stand in for
/// the llama-server backend (health, SSE completion streams, gated completions, /slots).
/// </summary>
internal static class TestSupport
{
    /// <summary>Parses each non-empty line written to <paramref name="writer"/> as a JSON object.</summary>
    internal static List<JsonObject> ParseLines(TextWriter writer) =>
        writer.ToString()!
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!.AsObject())
            .ToList();

    /// <summary>
    /// Builds a newline-ready JSON-RPC <c>tools/call</c> request. Defaults to the
    /// async-contract <c>start</c> tool; pass <c>toolName</c> to exercise
    /// <c>result</c>/<c>cancel</c> or an unknown tool name.
    /// </summary>
    internal static string MakeToolsCall(int id, JsonObject arguments, JsonObject? meta = null, string toolName = McpServer.StartToolName)
    {
        var parameters = new JsonObject
        {
            ["name"] = toolName,
            ["arguments"] = arguments
        };
        if (meta is not null)
        {
            parameters["_meta"] = meta;
        }

        return new JsonObject
        {
            ["jsonrpc"] = JsonRpc.Version,
            ["id"] = id,
            ["method"] = "tools/call",
            ["params"] = parameters
        }.ToJsonString();
    }

    internal static HttpResponseMessage Ok(string body = "") =>
        new(HttpStatusCode.OK) { Content = new StringContent(body) };

    /// <summary>
    /// The canned two-chunk SSE completion body ("42" + " is the answer." plus
    /// [DONE]); each content chunk carries the running usage.completion_tokens
    /// count, mirroring how llama-server reports incremental completion usage.
    /// </summary>
    internal static string DefaultSseCompletionBody =>
        "data: {\"choices\":[{\"delta\":{\"content\":\"42\"}}],\"usage\":{\"completion_tokens\":1}}\n"
        + "data: {\"choices\":[{\"delta\":{\"content\":\" is the answer.\"}}],\"usage\":{\"completion_tokens\":2}}\n"
        + "data: [DONE]\n\n";

    /// <summary>
    /// Stub that answers every completion POST with an SSE completion stream
    /// (two content chunks plus [DONE]) and every other path (health pre-check,
    /// /slots polls) with <paramref name="nonCompletionBody"/>.
    /// </summary>
    internal static StubHttpMessageHandler StreamingStub(string nonCompletionBody = "")
    {
        var sse = DefaultSseCompletionBody;
        return new StubHttpMessageHandler(request =>
            request.RequestUri?.AbsolutePath == "/v1/chat/completions"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(sse)))
                }
                : Ok(nonCompletionBody));
    }

    /// <summary>
    /// Stub whose completion POST blocks until <paramref name="gate"/> is signaled;
    /// every other path (health pre-check, /slots polls) answers 200 OK.
    /// </summary>
    internal static StubHttpMessageHandler GatedCompletionStub(TaskCompletionSource gate)
    {
        var sse = DefaultSseCompletionBody;
        return new StubHttpMessageHandler(request =>
            request.RequestUri?.AbsolutePath == "/v1/chat/completions"
                ? (gate.Task.Wait(TimeSpan.FromSeconds(10))
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(sse))) }
                    : throw new TimeoutException("completion was never released"))
                : Ok());
    }

    /// <summary>
    /// Builds an <see cref="McpServer"/> over <paramref name="handler"/> capturing
    /// stdout into the <paramref name="stdout"/> out-parameter.
    /// </summary>
    internal static McpServer NewServer(HttpMessageHandler handler, InMemoryProgressLogger progress, out StringWriter stdout)
    {
        stdout = new StringWriter();
        return new McpServer(TestConfig(), progress, handler, stdout);
    }

    internal static ServerConfig TestConfig(
        string baseUrl = "http://localhost:8080",
        string model = "test-model",
        string logPath = "test-status.log",
        int waitTimeoutSeconds = ServerConfig.DefaultWaitTimeoutSeconds,
        int maxJobs = ServerConfig.DefaultMaxJobs,
        long maxResponseBufferSizeBytes = ServerConfig.DefaultMaxResponseBufferSizeBytes,
        long maxRequestLineBytes = ServerConfig.DefaultMaxRequestLineBytes) =>
        new(baseUrl, model, logPath, waitTimeoutSeconds: waitTimeoutSeconds, maxJobs: maxJobs, maxResponseBufferSizeBytes: maxResponseBufferSizeBytes, maxRequestLineBytes: maxRequestLineBytes);

    /// <summary>Parses the JSON payload carried by a tool-call result content text.</summary>
    internal static JsonObject ResultPayload(JsonObject responseLine) =>
        JsonNode.Parse(responseLine["result"]!.AsObject()["content"]!.AsArray()[0]!.AsObject()["text"]!.GetValue<string>())!.AsObject();

    /// <summary>Drives a <c>start</c> call against <paramref name="server"/> and returns the started job id.</summary>
    internal static async Task<string> StartJobAsync(McpServer server, StringWriter stdout)
    {
        await server.HandleLineAsync(MakeToolsCall(1, new JsonObject { ["prompt"] = "why?" }, toolName: McpServer.StartToolName));
        var started = Assert.Single(ParseLines(stdout));
        return ResultPayload(started)["job_id"]!.GetValue<string>();
    }

    /// <summary>
    /// Spins until <paramref name="condition"/> holds or <paramref name="timeout"/>
    /// elapses. Used by stub responders that must let a concurrent background
    /// poller make progress before answering (telemetry E2E tests).
    /// </summary>
    internal static void WaitFor(Func<bool> condition, TimeSpan timeout)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > timeout)
            {
                throw new TimeoutException($"Condition not met within {timeout}.");
            }

            Thread.Sleep(5);
        }
    }
}

/// <summary>
/// Polls GET {BaseUrl}/slots in the background while a Live test drives a real
/// completion, the same liveness signal the application itself uses. Tracks the
/// busy slot's generated-token count over time so test output shows whether the
/// backend is slow-but-working (counter climbing) or genuinely stalled (counter
/// flat), and folds that diagnosis into the failure message when a wait times out.
/// BCL-only and thread-safe; every failure mode degrades to a short summary line.
/// </summary>
internal sealed class SlotActivityWatcher : IProgressLogger, IDisposable
{
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lock = new();
    private readonly List<string> _samples = new();
    private readonly TimeSpan _interval;
    private Task? _loop;

    private int _busySlotId = -1;
    private int _lastDecoded;
    private int _lastProgressReported;
    private double _lastProgressSeconds;
    private double _lastSampleSeconds;
    private bool _hasLastSample;

    public SlotActivityWatcher(string baseUrl, TimeSpan interval)
    {
        _interval = interval;
        _http = new HttpClient(new SocketsHttpHandler())
        {
            BaseAddress = new Uri(baseUrl),
            Timeout = TimeSpan.FromSeconds(10)
        };

        _loop = Task.Run(PollLoopAsync);
    }

    public Task LogAsync(string message)
    {
        lock (_lock)
        {
            _samples.Add(message);
        }

        return Task.CompletedTask;
    }

    private async Task PollLoopAsync()
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var body = await _http.GetStringAsync($"{_http.BaseAddress}/slots").ConfigureAwait(false);
                Report(body, stopwatch.Elapsed.TotalSeconds);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // Backend unreachable mid-shutdown or briefly busy — keep polling.
            }

            try
            {
                await Task.Delay(_interval, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Extracts the busy slot's decoded count (same field logic as <c>SlotsTracker</c>) and logs progress.</summary>
    private void Report(string body, double elapsedSeconds)
    {
        JsonArray slots;
        try
        {
            slots = JsonNode.Parse(body) as JsonArray ?? new JsonArray();
        }
        catch (JsonException)
        {
            return;
        }

        JsonObject? busy = null;
        foreach (var node in slots)
        {
            if (node is not JsonObject slot)
            {
                continue;
            }

            if (slot["is_processing"] is JsonValue flag && flag.TryGetValue(out bool processing) && processing)
            {
                busy = slot;
                break;
            }
        }

        if (busy is null)
        {
            return; // nothing generating right now; nothing to report
        }

        var decoded = SlotsTracker.ExtractDecodedCount(busy);
        lock (_lock)
        {
            _busySlotId = GetInt(busy, "id", _busySlotId);

            var delta = decoded - _lastDecoded;
            var deltaSeconds = elapsedSeconds - _lastSampleSeconds;
            if (!_hasLastSample || delta <= 0)
            {
                _lastDecoded = decoded;
                _lastSampleSeconds = elapsedSeconds;
                _hasLastSample = true;
                return;
            }

            // Emit a heartbeat every 5 decoded tokens or every 5 seconds, whichever first.
            if (decoded - _lastProgressReported >= 5 || elapsedSeconds - _lastProgressSeconds >= 5)
            {
                _samples.Add($"slots watched: +{delta} decoded in {deltaSeconds:F1}s ({decoded / Math.Max(deltaSeconds, 0.001):F2} tok/s total)");
                _lastProgressReported = decoded;
                _lastProgressSeconds = elapsedSeconds;
            }

            _lastDecoded = decoded;
            _lastSampleSeconds = elapsedSeconds;
        }
    }

    private static int GetInt(JsonNode? node, string name, int fallback) =>
        node is JsonObject o && o[name] is JsonValue v && v.TryGetValue(out int i) ? i : fallback;

    /// <summary>Stops polling and returns a one-paragraph diagnosis for a timed-out wait.</summary>
    public string StopAndSummarize()
    {
        _cts.Cancel();
        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // Loop observes cancellation; exceptions are irrelevant here.
        }

        lock (_lock)
        {
            return _samples.Count == 0
                ? "SlotActivityWatcher: no slot ever reported is_processing=true during the wait."
                : $"SlotActivityWatcher: {_samples.Count} sample(s); {_samples[^1]}";
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
        _http.Dispose();
    }
}

/// <summary>
/// HttpMessageHandler stub that records every request (path + body) and routes
/// responses through a caller-supplied delegate. Throwing from the delegate
/// simulates transport failures such as connection-refused.
/// </summary>
internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
    private readonly object _lock = new();
    private readonly List<(string Path, string? Body)> _requests = new();

    public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

    /// <summary>All requests seen so far, as (absolute path, request body or null).</summary>
    internal IReadOnlyList<(string Path, string? Body)> Requests
    {
        get
        {
            lock (_lock)
            {
                return _requests.ToList();
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string? body = null;
        if (request.Content is not null)
        {
            body = await request.Content.ReadAsStringAsync(cancellationToken);
        }

        lock (_lock)
        {
            _requests.Add((request.RequestUri?.AbsolutePath ?? string.Empty, body));
        }

        return _responder(request);
    }
}