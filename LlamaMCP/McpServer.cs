using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LlamaMCP;

/// <summary>
/// MCP stdio JSON-RPC 2.0 protocol handler.
///
/// Kept deliberately separate from Program.cs and driven through an injected
/// HttpMessageHandler so unit tests can mock every HTTP interaction (health
/// pre-check, /slots polling, SSE completion stream) without real network
/// access. All writes to stdout pass through a SemaphoreSlim so concurrent
/// progress notifications can never interleave with JSON-RPC responses.
/// </summary>
public sealed class McpServer : IDisposable
{
    public const string ServerName = "LlamaMCP";
    // Single source of truth: <Version> in LlamaMCP.csproj. Derived from assembly
    // metadata so one bump flows to serverInfo, the startup banner, deps.json, and the published exe.
    public static readonly string ServerVersion = typeof(McpServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    public const string ProtocolVersion = "2024-11-05";
    public const string ToolName = "consult_deep_reasoner";
    public const string StartToolName = "start";
    public const string ResultToolName = "result";
    public const string CancelToolName = "cancel";
    public const string JsonRpcVersion = "2.0";

    /// <summary>Tool error text when the health pre-check cannot reach the llama-server.</summary>
    public const string OfflineMessage = "llama-server deep reasoner is currently offline. Proceed locally without waiting for it.";

    /// <summary>Tool error text when the health pre-check receives HTTP 503.</summary>
    public const string LoadingMessage = "llama-server is currently loading the model into RAM. Try again shortly or proceed locally.";

    /// <summary>
    /// Tool error text ({0} = the in-flight job id) when <c>start</c> is called
    /// while a generation is already in flight.
    /// </summary>
    public const string BusyMessageFormat = "A generation is already in flight (job_id={0}); wait for it to finish or cancel it before starting another.";

    /// <summary>Tool error text when <c>cancel</c> is called while no generation is in flight.</summary>
    public const string NoInFlightMessage = "No generation is currently in flight to cancel.";

    private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan DefaultSlotsPollInterval = TimeSpan.FromSeconds(3);
    private const int DefaultMaxTokens = 2048;

    private readonly ServerConfig _config;
    private readonly IProgressLogger _progress;
    private readonly HttpClient _http;
    private readonly TextWriter _stdout;
    private readonly SemaphoreSlim _stdoutGate = new(1, 1);
    private bool _disposed;

    // --- start-tool job state --------------------------------------------------
    // Only one generation may be in flight at a time. Finished jobs stay in _jobs so
    // the result/cancel tools can look them up (pruning is a follow-up concern).
    private readonly object _jobsGate = new();
    private readonly Dictionary<string, JobState> _jobs = new();
    private JobState? _runningJob;

    /// <summary>
    /// Interval between background GET /slots polls. Tests may shorten it; values
    /// less than or equal to zero fall back to the 3-second default.
    /// </summary>
    public TimeSpan SlotsPollInterval
    {
        get => _slotsPollInterval;
        set => _slotsPollInterval = value > TimeSpan.Zero ? value : DefaultSlotsPollInterval;
    }

    private TimeSpan _slotsPollInterval = TimeSpan.FromSeconds(3);

    public McpServer(ServerConfig config, IProgressLogger progress, HttpMessageHandler httpHandler, TextWriter? stdout = null)
    {
        _config = config;
        _progress = progress;
        _http = new HttpClient(httpHandler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan // per-request timeouts are handled via CancellationToken
        };
        _stdout = stdout ?? Console.Out;
    }

    /// <summary>Processes one newline-delimited JSON-RPC request/notification from the client.</summary>
    public async Task HandleLineAsync(string line)
    {
        // Tolerate a leading UTF-8 BOM (some stdio clients emit one on the first line).
        line = line.TrimStart('\uFEFF');
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        JsonNode? request;
        try
        {
            request = JsonNode.Parse(line);
        }
        catch (JsonException)
        {
            await WriteAsync(ErrorResponse(null, -32700, "Parse error")).ConfigureAwait(false);
            return;
        }

        if (request is not JsonObject body)
        {
            await WriteAsync(ErrorResponse(null, -32600, "Invalid Request")).ConfigureAwait(false);
            return;
        }

        var method = body["method"]?.GetValue<string>();
        var id = body["id"] as JsonNode;

        switch (method)
        {
            case "initialize":
                await WriteAsync(Response(id, InitializeResult())).ConfigureAwait(false);
                break;
            case "notifications/initialized":
                break; // notifications never receive a response
            case "tools/list":
                await WriteAsync(Response(id, ToolsListResult())).ConfigureAwait(false);
                break;
            case "tools/call":
                await ExecuteToolCallAsync(id, body["params"] as JsonObject).ConfigureAwait(false);
                break;
            default:
                if (id is not null)
                {
                    await WriteAsync(ErrorResponse(id, -32601, $"Method not found: {method}")).ConfigureAwait(false);
                }
                break;
        }
    }

    private static JsonNode Response(JsonNode? id, JsonNode result) => new JsonObject
    {
        ["jsonrpc"] = JsonRpcVersion,
        ["id"] = CloneId(id) ?? JsonValue.Create(0),
        ["result"] = result
    };

    private static JsonNode ErrorResponse(JsonNode? id, int code, string message) => new JsonObject
    {
        ["jsonrpc"] = JsonRpcVersion,
        ["id"] = CloneId(id) ?? JsonValue.Create(0),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    private static JsonNode? CloneId(JsonNode? id) => id is null ? null : JsonNode.Parse(id.ToJsonString());

    private static JsonNode InitializeResult() => new JsonObject
    {
        ["protocolVersion"] = ProtocolVersion,
        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
        ["serverInfo"] = new JsonObject { ["name"] = ServerName, ["version"] = ServerVersion }
    };

    /// <summary>
    /// The three async tools advertised by <c>tools/list</c>: <c>start</c> (kick off a
    /// background generation), <c>result</c> (poll or block for a job's outcome), and
    /// <c>cancel</c> (abort the in-flight generation). The <c>start</c> tool's description
    /// comes from configuration (<see cref="ServerConfig.ToolDescription"/>).
    /// </summary>
    private JsonNode ToolsListResult() => new JsonObject
    {
        ["tools"] = new JsonArray(StartTool(), ResultTool(), CancelTool())
    };

    private JsonObject StartTool() => new()
    {
        ["name"] = StartToolName,
        ["description"] = _config.ToolDescription,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["prompt"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "The prompt to delegate to the remote reasoning model."
                },
                ["context"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Optional self-contained context: relevant code snippets, diffs, error logs, and constraints. The remote server has no filesystem access."
                },
                ["enable_thinking"] = new JsonObject
                {
                    ["type"] = "boolean",
                    ["description"] = "Enable extended step-by-step reasoning (significantly slower; use only for hard logic/architecture problems). Default: false.",
                    ["default"] = false
                },
                ["max_tokens"] = new JsonObject
                {
                    ["type"] = "integer",
                    ["description"] = "Maximum output tokens (keep <= 2048 for fast turnarounds unless requesting a large design). Default: 2048.",
                    ["default"] = 2048
                }
            },
            ["required"] = new JsonArray("prompt")
        }
    };

    private static JsonObject ResultTool() => new()
    {
        ["name"] = ResultToolName,
        ["description"] = "Check the status of a job started with start, or block until it finishes.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["job_id"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "The job id returned by start."
                },
                ["wait"] = new JsonObject
                {
                    ["type"] = "boolean",
                    ["description"] = "When true, block until the job completes, is cancelled, or the configured wait timeout elapses. Default: false.",
                    ["default"] = false
                }
            },
            ["required"] = new JsonArray("job_id")
        }
    };

    private static JsonObject CancelTool() => new()
    {
        ["name"] = CancelToolName,
        ["description"] = "Cancel the currently running generation. A waiting result(wait=true) call unblocks immediately.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject()
        }
    };

    private static JsonNode ToolResult(JsonNode? id, string text, bool isError) => new JsonObject
    {
        ["jsonrpc"] = JsonRpcVersion,
        ["id"] = CloneId(id) ?? JsonValue.Create(0),
        ["result"] = new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = text
            }),
            ["isError"] = isError
        }
    };

    private async Task ExecuteToolCallAsync(JsonNode? id, JsonNode? paramsNode)
    {
        var p = paramsNode as JsonObject;
        var name = p?["name"]?.GetValue<string>();

        if (string.Equals(name, StartToolName, StringComparison.Ordinal))
        {
            await HandleStartAsync(id, p).ConfigureAwait(false);
            return;
        }

        if (string.Equals(name, ResultToolName, StringComparison.Ordinal))
        {
            await HandleResultAsync(id, p).ConfigureAwait(false);
            return;
        }

        if (string.Equals(name, CancelToolName, StringComparison.Ordinal))
        {
            await HandleCancelAsync(id).ConfigureAwait(false);
            return;
        }

        if (!string.Equals(name, ToolName, StringComparison.Ordinal))
        {
            await WriteAsync(ErrorResponse(id, -32602, $"Unknown tool: {name}")).ConfigureAwait(false);
            return;
        }

        var question = p?["arguments"]?["question"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(question))
        {
            await WriteAsync(ToolResult(id, "Missing required argument 'question'.", isError: true)).ConfigureAwait(false);
            return;
        }

        var context = p?["arguments"]?["context"]?.GetValue<string>() ?? string.Empty;
        var enableThinking = p?["arguments"]?["enable_thinking"]?.GetValue<bool>() ?? false;
        var maxTokens = p?["arguments"]?["max_tokens"]?.GetValue<int>() ?? DefaultMaxTokens;

        // MCP puts _meta on params; tolerate it also inside arguments for robustness.
        var progressToken = (p?["_meta"] as JsonObject)?["progressToken"]
            ?? (p?["arguments"] as JsonObject)?["_meta"]?["progressToken"];

        // 1. Fast health pre-check (~3s timeout).
        var healthError = await CheckHealthAsync().ConfigureAwait(false);
        if (healthError is not null)
        {
            await WriteAsync(ToolResult(id, healthError, isError: true)).ConfigureAwait(false);
            return;
        }

        // 2. T0 slot snapshot (immediately before the completion POST), elapsed-time
        //    stopwatch, background /slots progress poller, then the streaming completion.
        var tracker = await CreateSlotsTrackerAsync((question.Length + context.Length) / 4).ConfigureAwait(false);
        using var pollCts = new CancellationTokenSource();
        var stopwatch = Stopwatch.StartNew();
        var pollerTask = PollSlotsAsync(pollCts.Token, tracker, stopwatch);
        try
        {
            // Legacy synchronous path: stdio is processed line-by-line, so cancel()
            // can never interleave with it — no cancellation token applies here.
            var reply = await CompleteStreamingAsync(
                question, context, enableThinking, maxTokens, progressToken, tracker, stopwatch,
                CancellationToken.None).ConfigureAwait(false);
            await WriteAsync(ToolResult(id, reply, isError: false)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            await WriteAsync(ToolResult(id, $"llama-server completion failed: {ex.Message}", isError: true)).ConfigureAwait(false);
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
                // Best-effort poller; cancellation must not fail the call.
            }
        }
    }

    /// <summary>
    /// Handles a <c>start</c> tool call: validates the prompt, enforces the single
    /// in-flight-job guard, runs the health pre-check, then answers immediately with
    /// <c>{status: "started", job_id, next_action}</c> while the generation runs as a
    /// background task. The outcome is recorded on the job and read back through the
    /// <c>result</c> tool (the <see cref="GetJobStatus"/>/<see cref="GetJobOutput"/>
    /// seams remain for tests).
    /// </summary>
    private async Task HandleStartAsync(JsonNode? id, JsonObject? p)
    {
        var prompt = p?["arguments"]?["prompt"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(prompt))
        {
            await WriteAsync(ToolResult(id, "Missing required argument 'prompt'.", isError: true)).ConfigureAwait(false);
            return;
        }

        // Single in-flight-job guard: reject overlap without touching the backend.
        string? busyMessage = null;
        lock (_jobsGate)
        {
            if (_runningJob is not null)
            {
                busyMessage = string.Format(BusyMessageFormat, _runningJob.Id);
            }
        }

        if (busyMessage is not null)
        {
            await WriteAsync(ToolResult(id, busyMessage, isError: true)).ConfigureAwait(false);
            return;
        }

        // Fast health pre-check (~3s timeout); no job is created when the backend is down.
        var healthError = await CheckHealthAsync().ConfigureAwait(false);
        if (healthError is not null)
        {
            await WriteAsync(ToolResult(id, healthError, isError: true)).ConfigureAwait(false);
            return;
        }

        var context = p?["arguments"]?["context"]?.GetValue<string>() ?? string.Empty;
        var enableThinking = p?["arguments"]?["enable_thinking"]?.GetValue<bool>() ?? false;
        var maxTokens = p?["arguments"]?["max_tokens"]?.GetValue<int>() ?? DefaultMaxTokens;

        // MCP puts _meta on params; tolerate it also inside arguments for robustness.
        var progressToken = (p?["_meta"] as JsonObject)?["progressToken"]
            ?? (p?["arguments"] as JsonObject)?["_meta"]?["progressToken"];

        var job = new JobState(Guid.NewGuid().ToString("N"));
        // Build the generation task *before* registering the job and assign it inside
        // the same lock, so a result lookup can never observe a registered job
        // without its task.
        var generationTask = Task.Run(() => RunGenerationJobAsync(job, prompt!, context, enableThinking, maxTokens, progressToken));
        lock (_jobsGate)
        {
            job.GenerationTask = generationTask;
            _jobs[job.Id] = job;
            _runningJob = job;
        }

        var payload = new JsonObject
        {
            ["status"] = "started",
            ["job_id"] = job.Id,
            ["next_action"] = $"Call result with job_id {job.Id} (wait=true blocks until the generation finishes)."
        };
        await WriteAsync(ToolResult(id, payload.ToJsonString(), isError: false)).ConfigureAwait(false);
    }

    /// <summary>
    /// Handles a <c>result</c> tool call: validates the job id (never touching the
    /// backend for validation failures), then snapshots the job's settled outcome
    /// (<c>wait=false</c>) or blocks until the generation task finishes, the
    /// <c>cancel</c> tool fires the job's cancellation signal, or
    /// <see cref="ServerConfig.WaitTimeoutSeconds"/> elapses (<c>wait=true</c>).
    /// Payloads carry live telemetry via <see cref="FormatGeneratedLine"/>.
    /// </summary>
    private async Task HandleResultAsync(JsonNode? id, JsonObject? p)
    {
        var jobId = p?["arguments"]?["job_id"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(jobId))
        {
            await WriteAsync(ToolResult(id, "Missing required argument 'job_id'.", isError: true)).ConfigureAwait(false);
            return;
        }

        JobState? job;
        lock (_jobsGate)
        {
            if (!_jobs.TryGetValue(jobId, out job))
            {
                job = null;
            }
        }

        if (job is null)
        {
            await WriteAsync(ToolResult(id, $"Unknown job_id: {jobId}", isError: true)).ConfigureAwait(false);
            return;
        }

        // Same convention as enable_thinking: absent/null wait defaults to false.
        var wait = p?["arguments"]?["wait"]?.GetValue<bool>() ?? false;

        var timedOut = false;
        if (wait)
        {
            var generationTask = job.GenerationTask ?? Task.CompletedTask;
            var timeoutTask = Task.Delay(TimeSpan.FromSeconds(_config.WaitTimeoutSeconds));
            // Cancel signal: completes the moment the cancel tool fires the job's
            // CancellationTokenSource, so a blocking wait unblocks immediately even
            // when the transport ignores cancellation and the generation task lags.
            var cancelTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancelRegistration = job.CancelCts.Token.Register(() => cancelTcs.TrySetResult(true));
            var completed = await Task.WhenAny(generationTask, timeoutTask, cancelTcs.Task).ConfigureAwait(false);
            timedOut = completed == timeoutTask;
            if (!timedOut && ReferenceEquals(completed, generationTask))
            {
                try
                {
                    await generationTask.ConfigureAwait(false);
                }
                catch
                {
                    // The job task records its own failure; never propagate it here.
                }
            }
        }

        var snapshot = TakeResultSnapshot(job, timedOut);
        await WriteAsync(ToolResult(id, snapshot.ToJsonString(), isError: timedOut)).ConfigureAwait(false);
    }

    /// <summary>
    /// Handles a <c>cancel</c> tool call (zero arguments): fires the in-flight job's
    /// per-job <see cref="CancellationTokenSource"/>, publishes the terminal
    /// "cancelled" state (plus the frozen elapsed time) so a waiting
    /// <c>result(wait=true)</c> unblocks immediately, and echoes the cancelled job
    /// id. With no generation in flight, responds with
    /// <see cref="NoInFlightMessage"/>. A second cancel while the cancellation is
    /// still settling is an idempotent success.
    /// </summary>
    private async Task HandleCancelAsync(JsonNode? id)
    {
        JobState? job;
        lock (_jobsGate)
        {
            job = _runningJob;
            if (job is not null && job.Status == "running")
            {
                // Publish the terminal state before signalling cancellation, so a
                // concurrent result(wait=true/…) snapshot observes "cancelled" even
                // if the transport ignores the token and the generation task lags.
                job.Status = "cancelled";
                if (job.Stopwatch is { } stopwatch)
                {
                    job.ElapsedSeconds = stopwatch.Elapsed.TotalSeconds;
                }
            }
        }

        if (job is null)
        {
            await WriteAsync(ToolResult(id, NoInFlightMessage, isError: true)).ConfigureAwait(false);
            return;
        }

        // Cancel outside the lock: registered callbacks may re-enter server state.
        job.CancelCts.Cancel();

        var payload = new JsonObject
        {
            ["status"] = "cancelled",
            ["job_id"] = job.Id
        };
        await WriteAsync(ToolResult(id, payload.ToJsonString(), isError: false)).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds the <c>result</c> payload for a job lookup. While running (or timed
    /// out) the telemetry elapsed time is read live from the job's stopwatch; once
    /// settled it uses the frozen <see cref="JobState.ElapsedSeconds"/>.
    /// </summary>
    private JsonObject TakeResultSnapshot(JobState job, bool timedOut)
    {
        var status = timedOut ? "timeout" : job.Status;
        var elapsed = job.Stopwatch is { } stopwatch && !IsTerminalStatus(job.Status)
            ? stopwatch.Elapsed.TotalSeconds
            : job.ElapsedSeconds;

        var payload = new JsonObject
        {
            ["status"] = status,
            ["job_id"] = job.Id,
            ["telemetry"] = FormatGeneratedLine(job.Tracker?.DecodedCount ?? 0, elapsed, job.Tracker?.TokensPerSecond)
        };

        if (timedOut)
        {
            payload["next_action"] = $"Call result again with job_id {job.Id} (wait=true blocks until the generation finishes).";
            return payload;
        }

        if (job.Status == "completed")
        {
            payload["output"] = job.Output;
        }
        else if (job.Status == "failed")
        {
            payload["error"] = job.Error;
        }

        return payload;
    }

    private static bool IsTerminalStatus(string status) =>
        status is "completed" or "failed" or "cancelled";

    /// <summary>
    /// Runs a started job's generation in the background, reusing the same T0 slot
    /// snapshot, /slots poller, and streaming completion as the synchronous tool path.
    /// The terminal state (plus any error text) is recorded on the job, and the
    /// in-flight guard is released in the same lock acquisition, so a follow-up start
    /// is immediately possible once the job finishes.
    /// </summary>
    private async Task RunGenerationJobAsync(JobState job, string prompt, string context, bool enableThinking, int maxTokens, JsonNode? progressToken)
    {
        var tracker = await CreateSlotsTrackerAsync((prompt.Length + context.Length) / 4).ConfigureAwait(false);
        using var pollCts = new CancellationTokenSource();
        var stopwatch = Stopwatch.StartNew();
        lock (_jobsGate)
        {
            // Publish telemetry handles so result(wait=true/false) can report live
            // progress; the poller and the job outcome only ever read them, never mutate.
            job.Tracker = tracker;
            job.Stopwatch = stopwatch;
        }

        var pollerTask = PollSlotsAsync(pollCts.Token, tracker, stopwatch);

        var status = "failed";
        string? output = null;
        string? error = null;
        try
        {
            output = await CompleteStreamingAsync(
                prompt, context, enableThinking, maxTokens, progressToken, tracker, stopwatch,
                job.CancelCts.Token).ConfigureAwait(false);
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

        lock (_jobsGate)
        {
            job.Status = status;
            job.Output = output;
            job.Error = error;
            job.ElapsedSeconds = stopwatch.Elapsed.TotalSeconds;
            if (ReferenceEquals(_runningJob, job))
            {
                _runningJob = null;
            }
        }
    }

    /// <summary>
    /// Test seam: the current status of a job started via <c>start</c> — "running",
    /// "completed", "failed", or "cancelled" — or null when the id is unknown.
    /// </summary>
    internal string? GetJobStatus(string jobId)
    {
        lock (_jobsGate)
        {
            return _jobs.TryGetValue(jobId, out var job) ? job.Status : null;
        }
    }

    /// <summary>
    /// Test seam: the completion text of a finished job, or null while
    /// running/unknown/failed.
    /// </summary>
    internal string? GetJobOutput(string jobId)
    {
        lock (_jobsGate)
        {
            return _jobs.TryGetValue(jobId, out var job) ? job.Output : null;
        }
    }

    /// <summary>State record for one generation started via the <c>start</c> tool.</summary>
    private sealed class JobState
    {
        public JobState(string id) => Id = id;

        public string Id { get; }

        /// <summary>"running" until the background task finishes, then "completed"/"failed"/"cancelled".</summary>
        public string Status { get; set; } = "running";

        /// <summary>Assembled completion text; null unless the job completed.</summary>
        public string? Output { get; set; }

        /// <summary>Failure reason; null unless the job failed.</summary>
        public string? Error { get; set; }

        /// <summary>
        /// The background generation task. Assigned before the job is registered in
        /// <c>_jobs</c>, so a result lookup can never observe a job without its task.
        /// </summary>
        public Task? GenerationTask { get; set; }

        /// <summary>Live /slots telemetry tracker; published once the generation starts.</summary>
        public SlotsTracker? Tracker { get; set; }

        /// <summary>Generation stopwatch; published once the generation starts.</summary>
        public Stopwatch? Stopwatch { get; set; }

        /// <summary>Total elapsed generation seconds, frozen when the job settles (0 while running).</summary>
        public double ElapsedSeconds { get; set; }

        /// <summary>
        /// Per-job cancellation source fired by the <c>cancel</c> tool; its token is
        /// threaded through the streaming completion. Intentionally never disposed:
        /// job entries live for the server's lifetime, and disposing would turn a
        /// late <c>cancel()</c> into an <see cref="ObjectDisposedException"/>.
        /// </summary>
        public CancellationTokenSource CancelCts { get; } = new();
    }

    /// <summary>
    /// GET {BaseUrl}/health with a ~3s timeout.
    /// Returns the MCP error text to surface, or null when healthy.
    /// </summary>
    private async Task<string?> CheckHealthAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(HealthTimeout);
            using var response = await _http.GetAsync($"{_config.BaseUrl}/health", cts.Token).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                return LoadingMessage;
            }

            return response.IsSuccessStatusCode ? null : OfflineMessage;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return OfflineMessage;
        }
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
            using var cts = new CancellationTokenSource(HealthTimeout);
            using var response = await _http.GetAsync($"{_config.BaseUrl}/slots", cts.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                t0 = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            // Best-effort; the tracker degrades gracefully without a baseline.
        }

        return new SlotsTracker(estimatedPromptTokens, t0);
    }

    /// <summary>Polls GET {BaseUrl}/slots every <see cref="SlotsPollInterval"/> until the completion finishes.</summary>
    private async Task PollSlotsAsync(CancellationToken cancellationToken, SlotsTracker tracker, Stopwatch stopwatch)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var response = await _http.GetAsync($"{_config.BaseUrl}/slots", cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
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
                await Task.Delay(SlotsPollInterval, cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// Streams POST {BaseUrl}/v1/chat/completions (stream: true SSE) and
    /// assembles the reply, emitting MCP notifications/progress when requested.
    /// <paramref name="cancellationToken"/> aborts the request and the read loop
    /// when the job's <c>cancel</c> tool fires; the legacy synchronous path passes
    /// <see cref="CancellationToken.None"/>.
    /// </summary>
    private async Task<string> CompleteStreamingAsync(
        string question, string context, bool enableThinking, int maxTokens, JsonNode? progressToken,
        SlotsTracker tracker, Stopwatch stopwatch, CancellationToken cancellationToken)
    {
        var payload = new JsonObject
        {
            ["model"] = _config.Model,
            ["stream"] = true,
            ["max_tokens"] = maxTokens,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "user", ["content"] = question },
                new JsonObject { ["role"] = "system", ["content"] = context })
        };

        if (enableThinking)
        {
            payload["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = true };
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_config.BaseUrl}/v1/chat/completions")
        {
            Content = new StringContent(payload.ToString(), Encoding.UTF8, "application/json")
        };

        var totalTokens = 0;
        var reply = new StringBuilder();
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var reader = new StreamReader(stream);

        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var data = line.Substring(5).Trim();
            if (data == "[DONE]")
            {
                break;
            }

            var content = ExtractChunkContent(data, ref totalTokens);
            if (!string.IsNullOrEmpty(content))
            {
                reply.Append(content);

                // One consistent token source for progress telemetry: the live /slots
                // decoded count when available, otherwise the SSE usage count.
                var reported = tracker.DecodedCount > 0 ? tracker.DecodedCount : totalTokens;
                var elapsed = stopwatch.Elapsed.TotalSeconds;
                await _progress.LogAsync(FormatGeneratedLine(reported, elapsed, tracker.TokensPerSecond)).ConfigureAwait(false);
                await EmitProgressAsync(progressToken, reported, elapsed, tracker.TokensPerSecond).ConfigureAwait(false);
            }
        }

        return reply.ToString().Trim();
    }

    private static string ExtractChunkContent(string data, ref int totalTokens)
    {
        try
        {
            if (JsonNode.Parse(data) is not JsonObject o)
            {
                return string.Empty;
            }

            var usage = o["usage"] as JsonObject;
            if (usage?["completion_tokens"] is JsonNode completionTokens)
            {
                totalTokens = completionTokens.GetValue<int>();
            }

            if (o["choices"] is not JsonArray choices || choices.Count == 0)
            {
                return string.Empty;
            }

            var delta = (choices[0] as JsonObject)?["delta"] as JsonObject;
            return delta?["content"]?.GetValue<string>() ?? string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    private async Task EmitProgressAsync(JsonNode? progressToken, int tokens, double elapsedSeconds, double? tokensPerSecond)
    {
        if (progressToken is null)
        {
            return;
        }

        await WriteAsync(new JsonObject
        {
            ["jsonrpc"] = JsonRpcVersion,
            ["method"] = "notifications/progress",
            ["params"] = new JsonObject
            {
                ["progressToken"] = CloneId(progressToken) ?? JsonValue.Create(0),
                ["progress"] = tokens,
                ["total"] = JsonValue.Create(0),
                ["message"] = FormatGeneratedLine(tokens, elapsedSeconds, tokensPerSecond)
            }
        }).ConfigureAwait(false);
    }

    private async Task WriteAsync(JsonNode message) => await WriteAsync(message.ToJsonString()).ConfigureAwait(false);

    private async Task WriteAsync(string message)
    {
        await _stdoutGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _stdout.WriteLineAsync(message).ConfigureAwait(false);
            await _stdout.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _stdoutGate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _http.Dispose();
        _stdoutGate.Dispose();
    }
}
