using System.Text.Json.Nodes;
using LlamaMCP;

namespace LlamaMCP.Tests;

/// <summary>
/// Deterministic, sequential tests for <see cref="SlotsTracker"/>: T0 baseline
/// diffing, the single-slot fast path, multi-slot id_task latching, and the
/// tokens/sec telemetry. No timers or threads — every observation is driven
/// explicitly, so nothing here can flake on timing.
/// </summary>
public sealed class SlotsTrackerTests
{
    private static JsonObject Slot(
        int id,
        bool processing,
        int taskId,
        int promptTokens = 0,
        int processed = 0,
        int decoded = 0)
    {
        var slot = new JsonObject
        {
            ["id"] = id,
            ["is_processing"] = processing,
            ["id_task"] = taskId,
            ["n_prompt_tokens"] = promptTokens,
            ["next_token"] = new JsonArray(new JsonObject { ["n_decoded"] = decoded })
        };

        if (processed > 0)
        {
            slot["n_prompt_tokens_processed"] = processed;
        }

        return slot;
    }

    private static string SlotBody(params JsonObject[] slots) => new JsonArray(slots).ToJsonString();

    // ---------- Single-slot fast path ----------

    [Fact]
    [Trait("Category", "Unit")]
    public void SingleSlot_T0FastPath_TracksSoleSlotOnEveryPoll()
    {
        // T0 shows exactly one (idle) slot: no diffing needed — it is tracked directly.
        var tracker = new SlotsTracker(estimatedPromptTokens: 100, SlotBody(Slot(id: 0, processing: false, taskId: -1)));

        var first = tracker.Observe(SlotBody(Slot(0, true, 7, decoded: 10)), elapsedSeconds: 0.0);
        Assert.NotNull(first);
        Assert.Equal(0, first!.Value.SlotId);
        Assert.Equal(7, first.Value.TaskId);
        Assert.Equal(10, first.Value.Decoded);
        Assert.Null(first.Value.TokensPerSecond); // first sample: no rate yet

        var second = tracker.Observe(SlotBody(Slot(0, true, 7, decoded: 25)), elapsedSeconds: 1.0);
        Assert.Equal(25, second!.Value.Decoded);
        Assert.Equal(15.0, second.Value.TokensPerSecond); // 15 tokens in 1s

        // The fast path survives even when the slot briefly goes idle between polls.
        var idle = tracker.Observe(SlotBody(Slot(0, false, -1)), elapsedSeconds: 2.0);
        Assert.NotNull(idle);
        Assert.Equal(0, idle!.Value.SlotId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void NoBaseline_LatchesOntoFirstProcessingSlot()
    {
        // T0 fetch failed (null body): the tracker still latches once a slot shows activity.
        var tracker = new SlotsTracker(estimatedPromptTokens: 50, t0Body: null);

        Assert.Null(tracker.Observe(SlotBody(Slot(0, false, -1), Slot(1, false, -1)), 0.0));

        var lit = tracker.Observe(SlotBody(Slot(0, false, -1), Slot(1, true, 42, decoded: 3)), 1.0);
        Assert.NotNull(lit);
        Assert.Equal(1, lit!.Value.SlotId);
        Assert.Equal(42, lit.Value.TaskId);
        Assert.Equal(3, lit.Value.Decoded);

        // Subsequent polls keep matching the latched id_task.
        var more = tracker.Observe(SlotBody(Slot(0, false, -1), Slot(1, true, 42, decoded: 9)), 2.0);
        Assert.Equal(6.0, more!.Value.TokensPerSecond);
    }

    // ---------- Multi-slot diffing + latching ----------

    [Fact]
    [Trait("Category", "Unit")]
    public void MultiSlot_LatchesOntoSlotThatLightsUpAfterT0()
    {
        // Slot 0 is already busy at T0; our request lights up slot 1.
        var tracker = new SlotsTracker(100, SlotBody(
            Slot(id: 0, processing: true, taskId: 7),
            Slot(id: 1, processing: false, taskId: -1)));

        // Poll 1: nothing changed vs T0 → no telemetry yet.
        Assert.Null(tracker.Observe(SlotBody(Slot(0, true, 7), Slot(1, false, -1)), 0.0));

        // Poll 2: slot 1 flips to processing with a new id_task → latch.
        var lit = tracker.Observe(SlotBody(Slot(0, true, 7), Slot(1, true, 100, decoded: 5)), 1.0);
        Assert.NotNull(lit);
        Assert.Equal(1, lit!.Value.SlotId);
        Assert.Equal(100, lit.Value.TaskId);

        // Poll 3: only the latched slot's growth drives telemetry; slot 0 is ignored.
        var more = tracker.Observe(SlotBody(Slot(0, true, 7, decoded: 999), Slot(1, true, 100, decoded: 20)), 2.0);
        Assert.Equal(1, more!.Value.SlotId);
        Assert.Equal(20, more.Value.Decoded);
        Assert.Equal(15.0, more.Value.TokensPerSecond);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void MultiSlot_AllBusyAtT0_LatchesWhenASlotFlipsToANewIdTask()
    {
        // Every slot is busy at T0: diffing must fall back to id_task changes.
        var tracker = new SlotsTracker(50, SlotBody(
            Slot(id: 0, processing: true, taskId: 7),
            Slot(id: 1, processing: true, taskId: 8)));

        Assert.Null(tracker.Observe(SlotBody(Slot(0, true, 7), Slot(1, true, 8)), 0.0));

        // Slot 1 takes over a new task; slot 0 keeps its T0 task → latch slot 1.
        var lit = tracker.Observe(SlotBody(Slot(0, true, 7), Slot(1, true, 9, decoded: 2)), 1.0);
        Assert.NotNull(lit);
        Assert.Equal(1, lit!.Value.SlotId);
        Assert.Equal(9, lit.Value.TaskId);
    }
    [Fact]
    [Trait("Category", "Unit")]
    public void MultiSlot_MultipleLit_PicksClosestPromptTokens()
    {
        var tracker = new SlotsTracker(estimatedPromptTokens: 100, SlotBody(
            Slot(id: 0, processing: false, taskId: -1),
            Slot(id: 1, processing: false, taskId: -1)));

        // Both slots light up at once; slot 0's prompt size (10) is closer to the
        // estimate (100) than slot 1's (500) → slot 0 wins.
        var lit = tracker.Observe(SlotBody(
            Slot(0, true, 11, promptTokens: 10, decoded: 4),
            Slot(1, true, 12, promptTokens: 500, decoded: 4)), 0.0);

        Assert.NotNull(lit);
        Assert.Equal(0, lit!.Value.SlotId);
        Assert.Equal(11, lit.Value.TaskId);

        // After latching, slot 1's growth is ignored even though it outpaces slot 0.
        var more = tracker.Observe(SlotBody(
            Slot(0, true, 11, decoded: 14),
            Slot(1, true, 12, decoded: 500)), 1.0);
        Assert.Equal(0, more!.Value.SlotId);
        Assert.Equal(10.0, more.Value.TokensPerSecond);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void MultiSlot_NoChangeYet_ReportsNothing()
    {
        var tracker = new SlotsTracker(50, SlotBody(Slot(0, false, -1), Slot(1, false, -1)));

        Assert.Null(tracker.Observe(SlotBody(Slot(0, false, -1), Slot(1, false, -1)), 0.0));
        Assert.Null(tracker.Observe(SlotBody(Slot(0, false, -1), Slot(1, false, -1)), 1.0));
        Assert.Equal(0, tracker.DecodedCount);
        Assert.Null(tracker.TokensPerSecond);
    }

    // ---------- Robustness ----------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("[1,2,3]")]
    [Trait("Category", "Unit")]
    public void MalformedBodies_AreTolerated(string? body)
    {
        var tracker = new SlotsTracker(10, t0Body: body);

        Assert.Null(tracker.Observe(body, 0.0));
        Assert.Null(tracker.Observe("still not json", 1.0));
        Assert.Equal(0, tracker.DecodedCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void LatchedSlotDisappears_ReportsNothingGracefully()
    {
        var tracker = new SlotsTracker(10, SlotBody(Slot(0, false, -1), Slot(1, false, -1)));
        Assert.NotNull(tracker.Observe(SlotBody(Slot(0, false, -1), Slot(1, true, 3, decoded: 1)), 0.0));

        // The latched task vanished from /slots (e.g., backend restarted): skip reporting.
        Assert.Null(tracker.Observe(SlotBody(Slot(0, false, -1), Slot(1, false, -1)), 1.0));
        Assert.Null(tracker.Observe("garbage", 2.0));
    }

    // ---------- Telemetry properties + payload quirks ----------

    [Fact]
    [Trait("Category", "Unit")]
    public void TelemetryProperties_ReflectLatestObservation()
    {
        var tracker = new SlotsTracker(10, t0Body: null);
        Assert.Equal(0, tracker.DecodedCount);
        Assert.Null(tracker.TokensPerSecond);

        tracker.Observe(SlotBody(Slot(0, true, 1, decoded: 4)), 0.0);
        Assert.Equal(4, tracker.DecodedCount);
        Assert.Null(tracker.TokensPerSecond); // still the first sample

        tracker.Observe(SlotBody(Slot(0, true, 1, decoded: 9)), 0.5);
        Assert.Equal(9, tracker.DecodedCount);
        Assert.Equal(10.0, tracker.TokensPerSecond); // 5 tokens in 0.5s
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ExtractsDecodedCount_FromTopLevelFallback_AndExposesPrefillCounts()
    {
        var tracker = new SlotsTracker(10, t0Body: null);

        // Older llama-server builds report a top-level n_decoded instead of
        // next_token[0].n_decoded.
        var legacy = new JsonObject
        {
            ["id"] = 0,
            ["is_processing"] = true,
            ["id_task"] = 5,
            ["n_prompt_tokens"] = 20,
            ["n_prompt_tokens_processed"] = 20,
            ["n_decoded"] = 8
        };

        var telemetry = tracker.Observe(new JsonArray(legacy).ToJsonString(), 0.0);
        Assert.NotNull(telemetry);
        Assert.Equal(8, telemetry!.Value.Decoded);
        Assert.Equal(20, telemetry.Value.Processed);
        Assert.Equal(20, telemetry.Value.Total);
        Assert.Equal(0, telemetry.Value.SlotId);
        Assert.Equal(5, telemetry.Value.TaskId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ExtractDecodedCount_PrefersNestedOverTopLevel()
    {
        var slot = new JsonObject
        {
            ["n_decoded"] = 3,
            ["next_token"] = new JsonArray(new JsonObject { ["n_decoded"] = 42 })
        };

        Assert.Equal(42, SlotsTracker.ExtractDecodedCount(slot));
    }

    // ---------- cached (KV-cache reuse) token accounting ----------

    [Fact]
    [Trait("Category", "Unit")]
    public void CachedTokens_PrefersNestedNextTokenCache_OverRootSlot()
    {
        // next_token[0].n_prompt_tokens_cache (30) wins over the root slot value (10).
        var slot = new JsonObject
        {
            ["id"] = 0,
            ["is_processing"] = true,
            ["id_task"] = 5,
            ["n_prompt_tokens"] = 100,
            ["n_prompt_tokens_processed"] = 40,
            ["n_prompt_tokens_cache"] = 10,
            ["next_token"] = new JsonArray(new JsonObject
            {
                ["n_decoded"] = 0,
                ["n_prompt_tokens_cache"] = 30
            })
        };

        var body = SlotBody(slot);
        var tracker = new SlotsTracker(estimatedPromptTokens: 100, body);
        var telemetry = tracker.Observe(body, elapsedSeconds: 0.0);

        Assert.NotNull(telemetry);
        Assert.Equal(30, telemetry!.Value.Cached);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CachedTokens_FallsBackToRootSlotCacheField()
    {
        // No nested cache field: the root slot n_prompt_tokens_cache is used.
        var slot = new JsonObject
        {
            ["id"] = 0,
            ["is_processing"] = true,
            ["id_task"] = 5,
            ["n_prompt_tokens"] = 100,
            ["n_prompt_tokens_processed"] = 40,
            ["n_prompt_tokens_cache"] = 15,
            ["next_token"] = new JsonArray(new JsonObject { ["n_decoded"] = 0 })
        };

        var body = SlotBody(slot);
        var tracker = new SlotsTracker(estimatedPromptTokens: 100, body);
        var telemetry = tracker.Observe(body, elapsedSeconds: 0.0);

        Assert.Equal(15, telemetry!.Value.Cached);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CachedTokens_FallsBackToInitialNPast_WhenCacheFieldAbsent()
    {
        // No n_prompt_tokens_cache: cached is derived from the first-seen n_past,
        // i.e. max(0, initialNPast - n_prompt_tokens_processed) = 100 - 20 = 80.
        var slot = new JsonObject
        {
            ["id"] = 0,
            ["is_processing"] = true,
            ["id_task"] = 5,
            ["n_prompt_tokens"] = 100,
            ["n_prompt_tokens_processed"] = 20,
            ["n_past"] = 100,
            ["next_token"] = new JsonArray(new JsonObject { ["n_decoded"] = 0 })
        };

        var body = SlotBody(slot);
        var tracker = new SlotsTracker(estimatedPromptTokens: 100, body);
        var telemetry = tracker.Observe(body, elapsedSeconds: 0.0);

        Assert.Equal(80, telemetry!.Value.Cached);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CachedTokens_ZeroWhenBackendReportsNoCacheReuse()
    {
        // No cache field and no n_past: cached stays 0 (unchanged legacy behavior).
        var tracker = new SlotsTracker(estimatedPromptTokens: 100, SlotBody(Slot(0, true, 5, promptTokens: 100, processed: 40)));
        var telemetry = tracker.Observe(SlotBody(Slot(0, true, 5, promptTokens: 100, processed: 40)), elapsedSeconds: 0.0);

        Assert.Equal(0, telemetry!.Value.Cached);
    }
}