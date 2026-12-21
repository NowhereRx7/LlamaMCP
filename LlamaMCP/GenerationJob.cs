using System.Diagnostics;
using System.Text.Json.Nodes;

namespace LlamaMCP;

/// <summary>
/// One generation started via the <c>start</c> tool — a self-contained unit:
/// it owns its id, status ("running" → "completed"/"failed"/"cancelled"),
/// output/error, per-job <see cref="CancelCts"/>, its own <see cref="SlotsTracker"/>
/// + T0 snapshot, its /slots poll loop, its stopwatch/elapsed seconds, its SSE
/// completion call, and its result-snapshot payload. <see cref="McpServer"/>
/// keeps only protocol dispatch, the job map, and the stdout gate.
/// </summary>
internal sealed class GenerationJob
{
    private readonly object _gate = new();
    private readonly LlamaClient _client;
    private readonly IProgressLogger _progress;
    private readonly Func<JsonNode, Task> _emitNotification;
    private readonly Func<TimeSpan> _pollInterval;
    private string _status = "running";
    private string? _output;
    private string? _error;
    private double _elapsedSeconds;
    private SlotsTracker? _tracker;
    private Stopwatch? _stopwatch;

    public GenerationJob(string id, LlamaClient client, IProgressLogger progress, Func<JsonNode, Task> emitNotification, Func<TimeSpan> pollInterval)
    {
        Id = id;
        _client = client;
        _progress = progress;
        _emitNotification = emitNotification;
        _pollInterval = pollInterval;
    }

    public string Id { get; }

    /// <summary>"running" until the background task finishes, then "completed"/"failed"/"cancelled".</summary>
    public string Status { get { lock (_gate) { return _status; } } }

    /// <summary>Assembled completion text; null unless the job completed.</summary>
    public string? Output { get { lock (_gate) { return _output; } } }

    /// <summary>Failure reason; null unless the job failed.</summary>
    public string? Error { get { lock (_gate) { return _error; } } }

    /// <summary>
    /// The background generation task. Assigned before the job is registered in
    /// McpServer's job map, so a result lookup can never observe a job without
    /// its task.
    /// </summary>
    public Task? GenerationTask { get; set; }

    /// <summary>
    /// Per-job cancellation source fired by the <c>cancel</c> tool; its token is
    /// threaded through the streaming completion. Intentionally never disposed:
    /// job entries live for the server's lifetime, and disposing would turn a
    /// late <c>cancel()</c> into an <see cref="ObjectDisposedException"/>.
    /// </summary>
    public CancellationTokenSource CancelCts { get; } = new();

    /// <summary>A status counts as terminal once the generation can no longer change it.</summary>
    internal static bool IsTerminalStatus(string status) =>
        status is "completed" or "failed" or "cancelled";

    /// <summary>
    /// Runs this job's generation: takes the T0 slot snapshot, starts the
    /// background /slots poller and stopwatch, streams the completion, and
    /// records the terminal state (plus any error text). Retiring the job from
    /// the server's in-flight slot is the caller's responsibility (McpServer's
    /// job wrapper), because the job map is server state.
    /// </summary>
    internal async Task RunAsync(string prompt, string context, bool enableThinking, int maxTokens, JsonNode? progressToken)
    {
        var tracker = await CreateSlotsTrackerAsync((prompt.Length + context.Length) / 4).ConfigureAwait(false);
        using var pollCts = new CancellationTokenSource();
        var stopwatch = Stopwatch.StartNew();
        lock (_gate)
        {
            // Publish telemetry handles so result(wait=true/false) can report live
            // progress; the poller and the job outcome only ever read them, never mutate.
            _tracker = tracker;
            _stopwatch = stopwatch;
        }

        var pollerTask = PollSlotsAsync(pollCts.Token, tracker, stopwatch);

        var status = "failed";
        string? output = null;
        string? error = null;
        try
        {
            output = await _client.StreamChatCompletionAsync(
                prompt, context, enableThinking, maxTokens,
                (content, totalTokens) => OnContentChunkAsync(progressToken, totalTokens, tracker, stopwatch),
                CancelCts.Token).ConfigureAwait(false);
            status = "completed";
        }
        catch (OperationCanceledException)
        {
            status = "cancelled";
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            pollCts.Cancel();
            try
            {
                await pollerTask;
            }
            catch
            {
                // Best-effort poller; its failure must not affect the job outcome.
            }
        }

        lock (_gate)
        {
            _status = status;
            _output = output;
            _error = error;
            _elapsedSeconds = stopwatch.Elapsed.TotalSeconds;
        }
    }

    /// <summary>
    /// Handles one SSE content delta from this job's completion stream. One
    /// consistent token source for progress notifications: the live /slots
    /// decoded count when available, otherwise the SSE usage count. (Per-chunk
    /// status.log lines were removed in T12: the /slots poller is the
    /// operator-facing channel, with a bounded cadence.)
    /// </summary>
    private async Task OnContentChunkAsync(JsonNode? progressToken, int totalTokens, SlotsTracker tracker, Stopwatch stopwatch)
    {
        var reported = tracker.DecodedCount > 0 ? tracker.DecodedCount : totalTokens;
        await EmitProgressAsync(progressToken, reported, stopwatch.Elapsed.TotalSeconds, tracker.TokensPerSecond).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes the T0 snapshot of GET {BaseUrl}/slots immediately before the completion
    /// POST. Best-effort: on failure returns a tracker with an empty baseline, which
    /// still latches onto the first slot that shows processing activity.
    /// </summary>
    private async Task<SlotsTracker> CreateSlotsTrackerAsync(int estimatedPromptTokens)
    {
        string? t0 = null;
        try
        {
            using var cts = new CancellationTokenSource(LlamaClient.RequestTimeout);
            t0 = await _client.GetSlotsAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            // Best-effort; the tracker degrades gracefully without a baseline.
        }

        return new SlotsTracker(estimatedPromptTokens, t0);
    }

    /// <summary>Polls GET {BaseUrl}/slots every <see cref="McpServer.SlotsPollInterval"/> until the completion finishes.</summary>
    private async Task PollSlotsAsync(CancellationToken cancellationToken, SlotsTracker tracker, Stopwatch stopwatch)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var body = await _client.GetSlotsAsync(cancellationToken).ConfigureAwait(false);
                if (body is not null)
                {
                    var telemetry = tracker.Observe(body, stopwatch.Elapsed.TotalSeconds);
                    if (telemetry.HasValue)
                    {
                        await LogSlotsTelemetryAsync(telemetry.Value, stopwatch).ConfigureAwait(false);
                    }
                }
            }
            catch when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // Transient poll failures must not abort the ongoing completion.
            }

            try
            {
                await Task.Delay(_pollInterval(), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task LogSlotsTelemetryAsync(SlotTelemetry telemetry, Stopwatch stopwatch)
    {
        if (telemetry.Processed is { } processed && telemetry.Total is { } total)
        {
            // On KV-cache-reuse runs n_prompt_tokens_processed counts only the newly
            // evaluated (uncached) tail, so raw processed/total appears to stall before
            // decode. Add the cached prefix tokens to reach the true prefill total,
            // clamped to the full prompt size, and surface the cached count when present.
            var effective = Math.Min(total, telemetry.Cached + processed);
            var prefill = telemetry.Cached > 0
                ? $"prefill: {effective}/{total} (cached: {telemetry.Cached})"
                : $"prefill: {effective}/{total}";
            await _progress.LogAsync(prefill).ConfigureAwait(false);
        }

        await _progress.LogAsync(FormatGeneratedLine(telemetry.Decoded, stopwatch.Elapsed.TotalSeconds, telemetry.TokensPerSecond)).ConfigureAwait(false);
    }

    /// <summary>
    /// Formats the generation-progress line shared by the /slots poller and the SSE
    /// chunk loop: <c>generated: N tokens (mm:ss[, R.R tok/s])</c>. The rate is
    /// omitted when it can't be computed (first sample, or zero inter-poll delta).
    /// </summary>
    private static string FormatGeneratedLine(int tokens, double elapsedSeconds, double? tokensPerSecond)
    {
        var elapsed = TimeSpan.FromSeconds(Math.Max(0, elapsedSeconds));
        var mmss = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
        var speed = tokensPerSecond is { } rate && rate > 0 ? $", {rate:F1} tok/s" : string.Empty;
        return $"generated: {tokens} tokens ({mmss}{speed})";
    }

    private async Task EmitProgressAsync(JsonNode? progressToken, int tokens, double elapsedSeconds, double? tokensPerSecond)
    {
        if (progressToken is null)
        {
            return;
        }

        await _emitNotification(new JsonObject
        {
            ["jsonrpc"] = McpServer.JsonRpcVersion,
            ["method"] = "notifications/progress",
            ["params"] = new JsonObject
            {
                ["progressToken"] = McpServer.CloneId(progressToken) ?? JsonValue.Create(0),
                ["progress"] = tokens,
                ["total"] = JsonValue.Create(0),
                ["message"] = FormatGeneratedLine(tokens, elapsedSeconds, tokensPerSecond)
            }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Publishes the terminal "cancelled" state (plus the frozen elapsed time)
    /// while the job is still running, so a concurrent result(wait=true/…)
    /// snapshot observes "cancelled" even if the transport ignores the token and
    /// the generation task lags. Called before <see cref="CancelCts"/> is fired;
    /// a no-op once the job has settled.
    /// </summary>
    internal void PublishCancelledIfRunning()
    {
        lock (_gate)
        {
            if (_status == "running")
            {
                _status = "cancelled";
                if (_stopwatch is { } stopwatch)
                {
                    _elapsedSeconds = stopwatch.Elapsed.TotalSeconds;
                }
            }
        }
    }

    /// <summary>
    /// Builds the <c>result</c> payload for a job lookup. While running (or timed
    /// out) the telemetry elapsed time is read live from the job's stopwatch; once
    /// settled it uses the frozen elapsed seconds.
    /// </summary>
    internal JsonObject TakeResultSnapshot(bool timedOut)
    {
        string status;
        string? output;
        string? error;
        SlotsTracker? tracker;
        double elapsed;
        lock (_gate)
        {
            status = timedOut ? "timeout" : _status;
            tracker = _tracker;
            elapsed = _stopwatch is { } stopwatch && !IsTerminalStatus(_status)
                ? stopwatch.Elapsed.TotalSeconds
                : _elapsedSeconds;
            output = _output;
            error = _error;
        }

        var payload = new JsonObject
        {
            ["status"] = status,
            ["job_id"] = Id,
            ["telemetry"] = FormatGeneratedLine(tracker?.DecodedCount ?? 0, elapsed, tracker?.TokensPerSecond)
        };

        if (timedOut)
        {
            payload["next_action"] = $"Call result again with job_id {Id} (wait=true blocks until the generation finishes).";
            return payload;
        }

        if (status == "completed")
        {
            payload["output"] = output;
        }
        else if (status == "failed")
        {
            payload["error"] = error;
        }

        return payload;
    }
}