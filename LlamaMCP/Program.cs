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
while ((line = await Console.In.ReadLineAsync()) is not null)
{
    await server.HandleLineAsync(line);
}

return 0;
