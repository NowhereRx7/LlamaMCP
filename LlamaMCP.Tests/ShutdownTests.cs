using System.Text.Json.Nodes;

namespace LlamaMCP.Tests;

/// <summary>
/// Shutdown-contract tests (docs/DESIGN.md § Cancellation & job lifecycle):
/// the server drains, it does not cancel. The signal-handling path itself lives in
/// <c>Program.cs</c> (process-level glue: Ctrl+C / SIGINT / process termination →
/// bounded drain → exit 0) and is deliberately not unit-tested — spawning the
/// process and delivering a real console signal adds fragility without exercising
/// any logic the server seam doesn't already cover. What IS observable here is the
/// semantic contract the signal path relies on: the server never force-cancels
/// in-flight jobs — cancellation only happens via the explicit <c>cancel</c> tool —
/// so a job in flight when the stdio loop ends (EOF) settles on its own terms.
/// </summary>
public sealed class ShutdownTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task JobInFlight_SettlesOnItsOwnTerms_WithoutAnyCancelCall()
    {
        // The gated completion is never released during the assertions: the background
        // generation stays parked, so the drain-vs-cancel contract is deterministic.
        var gate = new TaskCompletionSource();
        var stub = TestSupport.GatedCompletionStub(gate);
        var progress = new InMemoryProgressLogger();
        using var server = TestSupport.NewServer(stub, progress, out var stdout);
        server.SlotsPollInterval = TimeSpan.FromMilliseconds(25);

        var jobId = await TestSupport.StartJobAsync(server, stdout);

        // The job is running; nothing in the server cancels it on its own — the
        // shutdown contract is drain, not cancel (docs/DESIGN.md).
        Assert.Equal("running", server.GetJobStatus(jobId));

        // Release the gate: the job settles "completed" on its own, never "cancelled".
        // This mirrors the EOF drain in Program.cs: the process waits for in-flight
        // handlers (bounded by WaitTimeoutSeconds) and exits; the job settles because
        // its own generation task completes, not because anything cancelled it.
        gate.SetResult();
        TestSupport.WaitFor(() => server.GetJobStatus(jobId) is "completed" or "cancelled" or "failed", TimeSpan.FromSeconds(10));
        Assert.Equal("completed", server.GetJobStatus(jobId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task BlockingResultWait_UnblocksOnJobSettlement_NotOnShutdown()
    {
        // The shutdown contract: a blocking result(wait=true) is drained, not cancelled.
        // It unblocks when the job settles on its own terms — the EOF drain in
        // Program.cs waits for in-flight handlers bounded by WaitTimeoutSeconds.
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
        Assert.False(waitCall.IsCompleted, "result(wait=true) responded before the job settled.");

        // Release the gate: the job settles and the waiter unblocks with "completed".
        gate.SetResult();
        await waitCall;
        var settledPayload = TestSupport.ResultPayload(Assert.Single(TestSupport.ParseLines(stdout), l => l["id"]?.GetValue<int>() == 2));
        Assert.Equal("completed", settledPayload["status"]!.GetValue<string>());
    }
}