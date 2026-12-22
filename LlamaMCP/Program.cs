using LlamaMCP;

// MCP stdio server entry point: thin wiring only.
// Configuration comes from appsettings.json (see ServerConfig), progress lines
// are appended to the configured LogPath, and the protocol logic lives in
// McpServer so it stays unit-testable without a console.

ServerConfig config;
try
{
    config = ServerConfig.Load(args);
}
catch (ServerConfigException ex)
{
    await Console.Error.WriteLineAsync($"LlamaMCP: {ex.Message}");
    return 1;
}

var progress = new FileProgressLogger(config.LogPath);
using var server = new McpServer(config, progress, new SocketsHttpHandler(), Console.Out);

await Console.Error.WriteLineAsync($"LlamaMCP {McpServer.ServerVersion} listening on stdio (model={config.Model}, base={config.BaseUrl})");

// Shutdown contract (docs/DESIGN.md § Cancellation & job lifecycle): drain, not
// cancel. A shutdown signal (Ctrl+C / SIGINT via Console.CancelKeyPress, or
// process termination via AppDomain.ProcessExit) starts a bounded drain:
// in-flight handlers and background generations keep running (each job owns
// its own cancellation token — the server does not cancel them), and the
// process exits once they settle or WaitTimeoutSeconds elapses, whichever
// first. Exit code is 0 on both paths: the shutdown itself succeeded; any
// abandoned work was abandoned by operator choice, not failed.
var shutdownTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
Console.CancelKeyPress += (_, e) =>
{
    // Suppress the default kill behavior and start the bounded drain instead.
    e.Cancel = true;
    shutdownTcs.TrySetResult();
};
AppDomain.CurrentDomain.ProcessExit += (_, _) => shutdownTcs.TrySetResult();

string? line;
// Concurrent dispatch: each request line is handled on its own task, so a
// blocking result(wait=true) call never stalls cancel/start (or any other
// request) behind it. JSON-RPC responses correlate by id and stdout writes
// are gated inside McpServer, so response order is intentionally not
// guaranteed. Completed tasks are pruned as new lines arrive to keep the
// list bounded.
var pending = new List<Task>();
while ((line = await Console.In.ReadLineAsync()) is not null)
{
    var current = line; // per-iteration copy: the loop variable is shared
    pending.Add(server.HandleLineAsync(current));
    pending.RemoveAll(static task => task.IsCompleted);

    // A shutdown signal arrived while reading: stop accepting new lines and
    // fall through to the bounded drain.
    if (shutdownTcs.Task.IsCompleted)
    {
        break;
    }
}

// Drain: wait for the in-flight handlers, bounded by WaitTimeoutSeconds so a
// hung backend cannot wedge shutdown forever (docs/DESIGN.md). On EOF the
// same bounded drain applies — the old sequential loop finished the current
// call before seeing EOF, too.
if (pending.Count > 0)
{
    var drainTask = Task.WhenAll(pending);
    var timeoutTask = Task.Delay(TimeSpan.FromSeconds(config.WaitTimeoutSeconds));
    var completed = await Task.WhenAny(drainTask, timeoutTask).ConfigureAwait(false);
    if (completed == timeoutTask)
    {
        await Console.Error.WriteLineAsync($"LlamaMCP: drain exceeded {config.WaitTimeoutSeconds}s; exiting with work possibly in flight.");
    }
}

return 0;
