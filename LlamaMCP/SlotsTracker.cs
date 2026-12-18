using System.Text.Json;
using System.Text.Json.Nodes;

namespace LlamaMCP;

/// <summary>
/// Telemetry for the single /slots entry that is serving the current completion
/// request, as produced by <see cref="SlotsTracker.Observe"/>.
/// </summary>
/// <param name="SlotId">The /slots entry's <c>id</c>.</param>
/// <param name="TaskId">The entry's <c>id_task</c>, when reported.</param>
/// <param name="Processed">Newly evaluated prompt tokens so far (<c>n_prompt_tokens_processed</c>), when reported. Counts only the uncached tail, so it under-reports prefill progress on KV-cache-reuse runs.</param>
/// <param name="Total">Total prompt tokens (<c>n_prompt_tokens</c>), when reported.</param>
/// <param name="Cached">Cached (prefix) tokens reused via the KV cache: <c>n_prompt_tokens_cache</c> (next_token[0] first, then the root slot), else derived from the initial <c>n_past</c>. Zero when the backend reports no cache reuse.</param>
/// <param name="Decoded">Generated tokens so far (<c>next_token[0].n_decoded</c>, falling back to top-level <c>n_decoded</c>, else 0).</param>
/// <param name="TokensPerSecond">Generation speed over the inter-observation interval; null when it can't be computed (first sample, or zero/negative token delta).</param>
internal readonly record struct SlotTelemetry(
    int SlotId,
    int? TaskId,
    int? Processed,
    int? Total,
    int Cached,
    int Decoded,
    double? TokensPerSecond);

/// <summary>
/// Works out which llama-server /slots entry is serving the current completion
/// request and extracts live generation telemetry from /slots snapshots.
///
/// Supports both single-slot (<c>--parallel 1</c>) and multi-slot
/// (<c>--parallel &gt; 1</c>) backends:
/// <list type="bullet">
/// <item><description><b>Single-slot fast path:</b> when the T0 snapshot contains
/// exactly one slot, bypass all diffing and track that slot directly on every
/// observation (matches the pre-telemetry behavior).</description></item>
/// <item><description><b>Multi-slot:</b> diff every observation against the T0
/// baseline to find slots that lit up (<c>is_processing</c> false→true, or an
/// <c>id_task</c> that differs from the baseline) and latch onto one. When several
/// light up at once, pick the one whose <c>n_prompt_tokens</c> is closest to the
/// estimated prompt size. Once latched, match the entry with the exact
/// <c>id_task</c> on every observation.</description></item>
/// </list>
///
/// All diffing state is instance-local and <see cref="Observe"/> is synchronous,
/// so the logic is deterministically testable without timers or threads. The
/// <see cref="DecodedCount"/>/<see cref="TokensPerSecond"/> properties are
/// thread-safe: the /slots poller writes them, the SSE chunk loop reads them.
/// </summary>
internal sealed class SlotsTracker
{
    private readonly int _estimatedPromptTokens;

    /// <summary>T0 baseline per slot id: (is_processing, id_task). Empty when the T0 fetch failed.</summary>
    private readonly Dictionary<int, (bool Processing, int TaskId)> _baseline = new();

    /// <summary>
    /// First-seen <c>n_past</c> per <c>id_task</c>, used to derive the cached-token
    /// count when the backend omits <c>n_prompt_tokens_cache</c>. Populated on the
    /// first observation of each task; guarded by the same <c>_baseline</c> lock.
    /// </summary>
    private readonly Dictionary<int, int> _initialNPastByTask = new();

    private bool _latched;
    private bool _latchByTaskId;
    private int _latchedTaskId = -1;
    private int _latchedSlotId = -1;

    private int _decodedCount;
    private double? _tokensPerSecond;
    private int _processed;
    private int _total;
    private bool _hasProcessed;
    private bool _hasTotal;
    private int _lastDecodedSample;
    private double _lastElapsedSeconds;
    private bool _hasLastSample;

    /// <summary>
    /// <param name="estimatedPromptTokens">
    /// Rough prompt size in tokens ((question + context).Length / 4), used to pick
    /// between several slots that lit up at once.
    /// </param>
    /// <param name="t0Body">Raw body of the T0 GET /slots snapshot, or null when unavailable.</param>
    public SlotsTracker(int estimatedPromptTokens, string? t0Body)
    {
        _estimatedPromptTokens = estimatedPromptTokens;

        if (!TryParseSlots(t0Body, out var t0) || t0.Count == 0)
        {
            return;
        }

        if (t0.Count == 1)
        {
            // Single-slot fast path: nothing to diff — track the only slot directly.
            _latched = true;
            _latchByTaskId = false;
            _latchedSlotId = GetIntOr(t0[0], "id", -1);
            return;
        }

        foreach (var node in t0)
        {
            if (node is JsonObject slot)
            {
                _baseline[GetIntOr(slot, "id", -1)] =
                    (IsProcessing(slot), TryGetInt(slot["id_task"], out var taskId) ? taskId : -1);
            }
        }
    }

    /// <summary>Generated-token count from the most recent observation that found the tracked slot; 0 until then.</summary>
    public int DecodedCount
    {
        get
        {
            lock (_baseline)
            {
                return _decodedCount;
            }
        }
    }

    /// <summary>Generation speed (tokens/sec) from the most recent observation; null when it can't be computed.</summary>
    public double? TokensPerSecond
    {
        get
        {
            lock (_baseline)
            {
                return _tokensPerSecond;
            }
        }
    }

    /// <summary>Prompt tokens processed so far from the most recent observation; null when not reported.</summary>
    public int? PrefillProcessed
    {
        get
        {
            lock (_baseline)
            {
                return _hasProcessed ? _processed : null;
            }
        }
    }

    /// <summary>Total prompt tokens from the most recent observation; null when not reported.</summary>
    public int? PrefillTotal
    {
        get
        {
            lock (_baseline)
            {
                return _hasTotal ? _total : null;
            }
        }
    }
    /// <summary>
    /// Processes one /slots snapshot. Returns telemetry for the tracked slot, or
    /// null when the body is unparseable/empty or the tracked slot isn't present
    /// (e.g. it hasn't lit up yet, or the latched task vanished). Never throws.
    /// </summary>
    /// <param name="body">Raw GET /slots response body.</param>
    /// <param name="elapsedSeconds">Stopwatch elapsed seconds at this observation; used for the tok/s rate.</param>
    public SlotTelemetry? Observe(string? body, double elapsedSeconds)
    {
        if (!TryParseSlots(body, out var slots) || slots.Count == 0)
        {
            return null;
        }

        var tracked = FindTrackedSlot(slots);
        if (tracked is null)
        {
            return null;
        }

        var decoded = ExtractDecodedCount(tracked);
        double? rate;
        int cached;
        lock (_baseline)
        {
            _decodedCount = decoded;
            _processed = TryGetInt(tracked["n_prompt_tokens_processed"], out var processedValue) ? processedValue : 0;
            _hasProcessed = tracked.ContainsKey("n_prompt_tokens_processed");
            _total = TryGetInt(tracked["n_prompt_tokens"], out var totalValue) ? totalValue : 0;
            _hasTotal = tracked.ContainsKey("n_prompt_tokens");

            // Cached (prefix) tokens reused via the KV cache. The explicit
            // n_prompt_tokens_cache field wins; otherwise derive it from the
            // initial n_past seen for this id_task (see ResolveCachedTokens).
            cached = ResolveCachedTokens(tracked, _processed);

            if (_hasLastSample)
            {
                var deltaTokens = decoded - _lastDecodedSample;
                var deltaSeconds = elapsedSeconds - _lastElapsedSeconds;
                _tokensPerSecond = deltaTokens > 0 && deltaSeconds > 0 ? deltaTokens / deltaSeconds : null;
            }
            else
            {
                _tokensPerSecond = null; // first sample: no rate yet
            }

            _lastDecodedSample = decoded;
            _lastElapsedSeconds = elapsedSeconds;
            _hasLastSample = true;
            rate = _tokensPerSecond;
        }

        return new SlotTelemetry(
            SlotId: GetIntOr(tracked, "id", -1),
            TaskId: TryGetInt(tracked["id_task"], out var taskId) ? taskId : null,
            Processed: TryGetInt(tracked["n_prompt_tokens_processed"], out var processed) ? processed : null,
            Total: TryGetInt(tracked["n_prompt_tokens"], out var total) ? total : null,
            Cached: cached,
            Decoded: decoded,
            TokensPerSecond: rate);
    }

    /// <summary>Finds the slot this tracker is responsible for: the latched one, or the first that lit up vs T0.</summary>
    private JsonObject? FindTrackedSlot(JsonArray slots)
    {
        if (_latched)
        {
            foreach (var node in slots)
            {
                if (node is not JsonObject slot)
                {
                    continue;
                }

                if (_latchByTaskId
                    ? TryGetInt(slot["id_task"], out var id) && id == _latchedTaskId
                    : GetIntOr(slot, "id", -1) == _latchedSlotId)
                {
                    return slot;
                }
            }

            return null;
        }

        JsonObject? chosen = null;
        var bestDistance = int.MaxValue;
        foreach (var node in slots)
        {
            if (node is not JsonObject slot || !IsLitUp(slot))
            {
                continue;
            }

            if (chosen is null)
            {
                chosen = slot;
                bestDistance = PromptDistance(slot);
                continue;
            }

            var distance = PromptDistance(slot);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                chosen = slot;
            }
        }

        if (chosen is not null)
        {
            Latch(chosen);
        }

        return chosen;
    }
    /// <summary>Latches onto a slot: by exact id_task when reported, else by slot id.</summary>
    private void Latch(JsonObject slot)
    {
        _latched = true;
        _latchedSlotId = GetIntOr(slot, "id", -1);

        if (TryGetInt(slot["id_task"], out var taskId))
        {
            _latchByTaskId = true;
            _latchedTaskId = taskId;
        }
    }

    /// <summary>
    /// A slot "lit up" when it reports processing and wasn't processing at T0, or
    /// when its id_task differs from the T0 value. Slots absent from the baseline
    /// (or an empty baseline) count as lit only while they report processing.
    /// </summary>
    private bool IsLitUp(JsonObject slot)
    {
        var processing = IsProcessing(slot);
        if (!_baseline.TryGetValue(GetIntOr(slot, "id", -1), out var t0))
        {
            return processing;
        }

        var taskId = TryGetInt(slot["id_task"], out var id) ? id : -1;
        return (processing && !t0.Processing) || taskId != t0.TaskId;
    }

    /// <summary>How far a slot's reported prompt size is from the estimated prompt size (the multi-slot tiebreak).</summary>
    private int PromptDistance(JsonObject slot) =>
        TryGetInt(slot["n_prompt_tokens"], out var n) ? Math.Abs(n - _estimatedPromptTokens) : int.MaxValue;

    private static bool IsProcessing(JsonObject slot)
    {
        if (slot["is_processing"] is JsonValue processing && processing.TryGetValue(out bool flag))
        {
            return flag;
        }

        // Older/alternative builds expose a numeric state instead of a bool flag.
        return slot["state"] is JsonValue state && state.TryGetValue(out int stateValue) && stateValue != 0;
    }

    private static bool TryParseSlots(string? body, out JsonArray slots)
    {
        slots = new JsonArray();
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            if (JsonNode.Parse(body) is JsonArray array)
            {
                slots = array;
                return true;
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static int GetIntOr(JsonNode? node, string name, int fallback) =>
        node is JsonObject o && TryGetInt(o[name], out var value) ? value : fallback;

    /// <summary>
    /// Extracts the generated-token count for a slot. Newer llama-server builds report it
    /// inside the <c>next_token</c> array (<c>next_token[0].n_decoded</c>); older builds
    /// expose a top-level <c>n_decoded</c>. Returns 0 when neither is present or numeric.
    /// </summary>
    internal static int ExtractDecodedCount(JsonObject slot)
    {
        if (slot["next_token"] is JsonArray nextTokens
            && nextTokens.Count > 0
            && nextTokens[0] is JsonObject first
            && TryGetInt(first["n_decoded"], out var nested))
        {
            return nested;
        }

        return TryGetInt(slot["n_decoded"], out var top) ? top : 0;
    }

    /// <summary>
    /// Extracts <c>n_prompt_tokens_cache</c> for a slot: <c>next_token[0]</c> first,
    /// then the root slot object (mirroring <see cref="ExtractDecodedCount"/>).
    /// Returns false when neither location reports a numeric value, so the caller can
    /// fall back to the initial <c>n_past</c>.
    /// </summary>
    private static bool TryGetCachedCount(JsonObject slot, out int cached)
    {
        if (slot["next_token"] is JsonArray nextTokens
            && nextTokens.Count > 0
            && nextTokens[0] is JsonObject first
            && TryGetInt(first["n_prompt_tokens_cache"], out var nested))
        {
            cached = nested;
            return true;
        }

        if (TryGetInt(slot["n_prompt_tokens_cache"], out var top))
        {
            cached = top;
            return true;
        }

        cached = 0;
        return false;
    }

    /// <summary>
    /// Resolves the cached (prefix) token count for the tracked slot. Prefers the
    /// explicit <c>n_prompt_tokens_cache</c> field (via <see cref="TryGetCachedCount"/>);
    /// when it is absent/null, falls back to the initial <c>n_past</c> observed for this
    /// task: cached = max(0, initialNPast - n_prompt_tokens_processed), with the initial
    /// <c>n_past</c> latched the first time the <c>id_task</c> is seen. Must be called
    /// while holding the <c>_baseline</c> lock (it mutates <c>_initialNPastByTask</c>).
    /// </summary>
    private int ResolveCachedTokens(JsonObject slot, int newProcessed)
    {
        if (TryGetCachedCount(slot, out var explicitCached))
        {
            return explicitCached;
        }

        var taskId = TryGetInt(slot["id_task"], out var id) ? id : -1;
        if (TryGetInt(slot["n_past"], out var nPast) && !_initialNPastByTask.ContainsKey(taskId))
        {
            _initialNPastByTask[taskId] = nPast;
        }

        return _initialNPastByTask.TryGetValue(taskId, out var initialNPast)
            ? Math.Max(0, initialNPast - newProcessed)
            : 0;
    }

    private static bool TryGetInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is JsonValue v && v.TryGetValue(out int i))
        {
            value = i;
            return true;
        }

        return false;
    }
}