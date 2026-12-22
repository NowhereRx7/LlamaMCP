namespace LlamaMCP;

/// <summary>
/// BCL-only structured request tracer for the MCP dispatch seam. Every incoming
/// JSON-RPC request produces exactly one timestamped trace line on <b>stderr</b>
/// (never stdout — stdio hygiene), correlating the request id with the tool and
/// job it touched:
/// <c>[2026-12-21T20:10:30.123+00:00] request: method=tools/call req_id=1 tool=start job_id=abc123 result=ok</c>
///
/// Rationale (docs/DESIGN.md § Observability): request ids and job ids are
/// otherwise uncorrelated anywhere in the log surface — the stdio client model
/// has no other debugging handle. The tracer is deliberately one line per
/// request (no per-chunk lines: that surface was removed in 0.11.0), so it
/// costs nothing on the hot path and stays greppable.
/// </summary>
internal sealed class RequestTracer
{
    private readonly TextWriter _stderr;
    private readonly object _gate = new();

    public RequestTracer(TextWriter stderr) => _stderr = stderr;

    /// <summary>
    /// Emits one trace line. Non-tool methods get the short shape
    /// <c>request: method=... req_id=...</c>; tool calls get the full shape
    /// <c>request: method=tools/call req_id=... tool=... job_id=... result=ok|error</c>.
    /// Absent values render as <c>-</c> so the line shape stays fixed for log parsing.
    /// </summary>
    public void Trace(string method, string? requestId, string? tool = null, string? jobId = null, bool? isError = null)
    {
        var line = tool is null
            ? $"[{DateTimeOffset.Now:O}] request: method={method} req_id={(requestId ?? "-")}"
            : $"[{DateTimeOffset.Now:O}] request: method={method} req_id={(requestId ?? "-")} tool={tool} job_id={(jobId ?? "-")} result={(isError == true ? "error" : "ok")}";
        lock (_gate)
        {
            _stderr.WriteLine(line);
            _stderr.Flush();
        }
    }
}