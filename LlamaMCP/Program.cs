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
}

// stdin closed (EOF): drain the in-flight handlers before exiting — the old
// sequential loop finished the current call before seeing EOF, too.
await Task.WhenAll(pending);

return 0;
