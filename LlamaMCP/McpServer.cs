using System.Text.Json;
using System.Text.Json.Nodes;

namespace LlamaMCP;

/// <summary>
/// MCP stdio JSON-RPC 2.0 protocol handler: method/tool dispatch, the job
/// map, and the stdout gate.
///
/// Kept deliberately separate from Program.cs and driven through an injected
/// HttpMessageHandler (flowing into <see cref="LlamaClient"/>) so unit tests
/// can mock every HTTP interaction (health pre-check, /slots polling, SSE
/// completion stream) without real network access. Each generation is a
/// self-contained <see cref="GenerationJob"/>. All writes to stdout pass
/// through a SemaphoreSlim so concurrent progress notifications can never
/// interleave with JSON-RPC responses.
/// </summary>
public sealed class McpServer : IDisposable
{
    public const string ServerName = "LlamaMCP";
    // Single source of truth: <Version> in LlamaMCP.csproj. Derived from assembly
    // metadata so one bump flows to serverInfo, the startup banner, deps.json, and the published exe.
    public static readonly string ServerVersion = typeof(McpServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    public const string ProtocolVersion = "2024-11-05";
    public const string StartToolName = "start";
    public const string ResultToolName = "result";
    public const string CancelToolName = "cancel";
    public const string JsonRpcVersion = "2.0";

    /// <summary>Tool error text when the health pre-check cannot reach the llama-server.</summary>
    public const string OfflineMessage = "llama-server deep reasoner is currently offline. Proceed locally without waiting for it.";

    /// <summary>Tool error text when the health pre-check receives HTTP 503.</summary>
    public const string LoadingMessage = "llama-server is currently loading the model into RAM. Try again shortly or proceed locally.";

    /// <summary>
    /// Tool error text ({0} = number of in-flight jobs, {1} = configured
    /// <see cref="ServerConfig.MaxJobs"/>, {2} = comma-separated in-flight job ids)
    /// when <c>start</c> is called at the concurrency capacity.
    /// </summary>
    public const string BusyMessageFormat = "At capacity: {0} generation(s) already in flight (max {1}); in-flight job_id(s): {2}. Wait for one to finish or cancel it before starting another.";

    /// <summary>Tool error text when <c>cancel</c> is called while no generation is in flight.</summary>
    public const string NoInFlightMessage = "No generation is currently in flight to cancel.";

    private static readonly TimeSpan DefaultSlotsPollInterval = TimeSpan.FromSeconds(3);
    private const int DefaultMaxTokens = 2048;

    private readonly ServerConfig _config;
    private readonly IProgressLogger _progress;
    private readonly LlamaClient _client;
    private readonly TextWriter _stdout;
    private readonly SemaphoreSlim _stdoutGate = new(1, 1);
    private bool _disposed;

    // --- start-tool job state --------------------------------------------------
    // Admission is count-based: at most ServerConfig.MaxJobs non-terminal jobs at
    // once (default 1 preserves the original single-in-flight behavior). Finished
    // jobs stay in _jobs so the result/cancel tools can look them up (pruning is T15).
    private readonly object _jobsGate = new();
    private readonly Dictionary<string, GenerationJob> _jobs = new();
    // Tracks the most recently started job for the cancel tool; with MaxJobs > 1 this
    // is not a complete in-flight set (T15 gives cancel proper multi-job semantics).
    private GenerationJob? _runningJob;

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
        _client = new LlamaClient(config, httpHandler);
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

    internal static JsonNode? CloneId(JsonNode? id) => id is null ? null : JsonNode.Parse(id.ToJsonString());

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

        // The async trio (start/result/cancel) is the only tool surface; anything
        // else — including the removed legacy consult_deep_reasoner path — is unknown.
        await WriteAsync(ErrorResponse(id, -32602, $"Unknown tool: {name}")).ConfigureAwait(false);
    }

    /// <summary>
    /// Handles a <c>start</c> tool call: validates the prompt, enforces the capacity
    /// guard (<see cref="ServerConfig.MaxJobs"/> non-terminal jobs), runs the health
    /// pre-check, then answers immediately with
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

        // Capacity guard: reject new starts when the configured number of jobs is
        // already in flight, without touching the backend. Counts non-terminal jobs
        // (T15 moves this check into JobRegistry on extraction).
        string? busyMessage = null;
        lock (_jobsGate)
        {
            var inFlight = _jobs.Values.Where(job => !GenerationJob.IsTerminalStatus(job.Status)).ToList();
            if (inFlight.Count >= _config.MaxJobs)
            {
                var ids = string.Join(", ", inFlight.Select(job => job.Id));
                busyMessage = string.Format(BusyMessageFormat, inFlight.Count, _config.MaxJobs, ids);
            }
        }

        if (busyMessage is not null)
        {
            await WriteAsync(ToolResult(id, busyMessage, isError: true)).ConfigureAwait(false);
            return;
        }

        // Fast health pre-check (~3s timeout); no job is created when the backend is down.
        var healthError = await _client.CheckHealthAsync().ConfigureAwait(false);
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

        var job = new GenerationJob(Guid.NewGuid().ToString("N"), _client, _progress, node => WriteAsync(node), () => SlotsPollInterval);
        // Build the generation task *before* registering the job and assign it inside
        // the same lock, so a result lookup can never observe a registered job
        // without its task.
        var generationTask = Task.Run(() => RunJobAsync(job, prompt!, context, enableThinking, maxTokens, progressToken));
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
    /// Payloads carry live telemetry via the job's result snapshot.
    /// </summary>
    private async Task HandleResultAsync(JsonNode? id, JsonObject? p)
    {
        var jobId = p?["arguments"]?["job_id"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(jobId))
        {
            await WriteAsync(ToolResult(id, "Missing required argument 'job_id'.", isError: true)).ConfigureAwait(false);
            return;
        }

        GenerationJob? job;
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

        var snapshot = job.TakeResultSnapshot(timedOut);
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
        GenerationJob? job;
        lock (_jobsGate)
        {
            job = _runningJob;
            // Publish the terminal state before signalling cancellation, so a
            // concurrent result(wait=true/…) snapshot observes "cancelled" even
            // if the transport ignores the token and the generation task lags.
            job?.PublishCancelledIfRunning();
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
    /// Runs a started job's generation in the background and retires it from the
    /// cancel-tool slot once it settles, so a follow-up start is immediately
    /// possible. The terminal state (plus any error text) is recorded on the job
    /// itself; clearing <c>_runningJob</c> stays here because the job map is
    /// server state.
    /// </summary>
    private async Task RunJobAsync(GenerationJob job, string prompt, string context, bool enableThinking, int maxTokens, JsonNode? progressToken)
    {
        await job.RunAsync(prompt, context, enableThinking, maxTokens, progressToken).ConfigureAwait(false);
        lock (_jobsGate)
        {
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
        _client.Dispose();
        _stdoutGate.Dispose();
    }
}
