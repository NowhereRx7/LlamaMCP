namespace LlamaMCP;

/// <summary>
/// The job registry: the id→job map, the count-based concurrency admission check,
/// cancel targeting, and settled-job retention. <see cref="McpServer"/> delegates
/// all job-map state here; every mutation happens under the registry's lock, while
/// cancellation is fired outside it (registered callbacks may re-enter server state).
/// </summary>
internal sealed class JobRegistry
{
    /// <summary>
    /// How many settled (terminal) jobs stay lookup-able by id. Retention is a
    /// fixed cap, not a TTL: pruning happens lazily at admission — the only point
    /// the map grows — so no timer, clock, or background task is involved and
    /// memory stays bounded without any wall-clock dependence. Past the cap the
    /// oldest settled jobs (by start order) are pruned; a pruned id looks up as
    /// "Unknown job_id", exactly like a never-issued one. Rationale:
    /// docs/DESIGN.md § Cancellation &amp; job lifecycle.
    /// </summary>
    internal const int RetainedTerminalJobs = 64;

    private readonly object _gate = new();
    private readonly Dictionary<string, GenerationJob> _jobs = new();
    /// <summary>Job ids in start order; mirrors <see cref="_jobs"/> (same ids, start-order sequence).</summary>
    private readonly List<string> _startOrder = new();
    private readonly int _maxJobs;

    public JobRegistry(int maxJobs)
    {
        _maxJobs = maxJobs;
    }

    /// <summary>
    /// Atomically admits <paramref name="job"/> when fewer than
    /// <see cref="ServerConfig.MaxJobs"/> non-terminal jobs are in flight; otherwise
    /// registers nothing and returns the busy message naming the in-flight count,
    /// the configured max, and the in-flight job ids.
    /// </summary>
    public string? Register(GenerationJob job)
    {
        lock (_gate)
        {
            var inFlight = _jobs.Values.Where(job => !GenerationJob.IsTerminalStatus(job.Status)).ToList();
            if (inFlight.Count >= _maxJobs)
            {
                var ids = string.Join(", ", inFlight.Select(job => job.Id));
                return string.Format(McpServer.BusyMessageFormat, inFlight.Count, _maxJobs, ids);
            }

            _jobs[job.Id] = job;
            _startOrder.Add(job.Id);
            PruneTerminalLocked();
            return null;
        }
    }

    /// <summary>
    /// Rolls back an admission (e.g. the health pre-check failed after the job was
    /// admitted), freeing the capacity slot.
    /// </summary>
    public void Release(string jobId)
    {
        lock (_gate)
        {
            _jobs.Remove(jobId);
            _startOrder.Remove(jobId);
        }
    }

    /// <summary>
    /// Drops the oldest settled jobs (start order) until at most
    /// <see cref="RetainedTerminalJobs"/> terminal jobs remain. Caller holds
    /// <see cref="_gate"/>. Only terminal jobs are evicted — a running job is
    /// never pruned — and waiters hold a direct job reference, so pruning only
    /// affects future lookups, never an in-flight wait.
    /// </summary>
    private void PruneTerminalLocked()
    {
        var excess = _jobs.Values.Count(job => GenerationJob.IsTerminalStatus(job.Status)) - RetainedTerminalJobs;
        for (var i = 0; i < _startOrder.Count && excess > 0;)
        {
            var id = _startOrder[i];
            if (_jobs.TryGetValue(id, out var job) && GenerationJob.IsTerminalStatus(job.Status))
            {
                _jobs.Remove(id);
                _startOrder.RemoveAt(i);
                excess--;
            }
            else
            {
                i++;
            }
        }
    }

    /// <summary>The job with this id, or null when unknown/pruned.</summary>
    public GenerationJob? Find(string jobId)
    {
        lock (_gate)
        {
            return _jobs.TryGetValue(jobId, out var job) ? job : null;
        }
    }

    /// <summary>
    /// Cancels the job with this id: publishes the terminal "cancelled" state (plus
    /// the frozen elapsed time) before firing the job's cancellation token, so a
    /// waiting <c>result(wait=true)</c> unblocks immediately even when the transport
    /// ignores the token. Returns null when the id is unknown; a repeated cancel of
    /// a settled job is an idempotent success.
    /// </summary>
    public GenerationJob? TryCancel(string jobId)
    {
        GenerationJob? job;
        lock (_gate)
        {
            job = _jobs.TryGetValue(jobId, out var found) ? found : null;
            job?.PublishCancelledIfRunning();
        }

        if (job is null)
        {
            return null;
        }

        // Cancel outside the lock: registered callbacks may re-enter server state.
        job.CancelCts.Cancel();
        return job;
    }

    /// <summary>
    /// Cancels every non-terminal job (same publish-then-fire ordering as
    /// <see cref="TryCancel"/>). Returns the cancelled jobs; empty when nothing is
    /// in flight.
    /// </summary>
    public List<GenerationJob> CancelAllNonTerminal()
    {
        List<GenerationJob> targets;
        lock (_gate)
        {
            targets = _jobs.Values.Where(job => !GenerationJob.IsTerminalStatus(job.Status)).ToList();
            foreach (var job in targets)
            {
                job.PublishCancelledIfRunning();
            }
        }

        foreach (var job in targets)
        {
            job.CancelCts.Cancel();
        }

        return targets;
    }
}