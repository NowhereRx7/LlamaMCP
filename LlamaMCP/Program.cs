using System.Text.Json.Nodes;
using LlamaMCP;

// MCP stdio server entry point: thin wiring only.
// Configuration comes from environment variables (see ServerConfig), progress
// lines are appended to LLAMA_LOG_PATH, and the protocol logic lives in McpServer
// so it stays unit-testable without a console.

var config = ServerConfig.FromEnvironment();
var progress = new FileProgressLogger(config.LogPath);
using var server = new McpServer(config, progress, new SocketsHttpHandler(), Console.Out);

Console.Error.WriteLine($"LlamaMCP {McpServer.ServerVersion} listening on stdio (model={config.Model}, base={config.BaseUrl})");

string? line;
while ((line = await Console.In.ReadLineAsync()) is not null)
{
    await server.HandleLineAsync(line);
}
