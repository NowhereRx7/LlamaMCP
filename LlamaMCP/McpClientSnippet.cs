using System.Text.Json;
using System.Text.Json.Nodes;

namespace LlamaMCP;

/// <summary>
/// Raised when a <c>--gen_mcp</c> request names an unsupported client. The message
/// lists the supported client names; <see cref="Program"/> surfaces it on stderr
/// and exits non-zero.
/// </summary>
public sealed class McpClientSnippetException : Exception
{
    public McpClientSnippetException(string message) : base(message)
    {
    }
}

/// <summary>
/// Generates the MCP client registration JSON snippet for <c>--gen_mcp <client></c>.
/// The snippet is the paste surface: pretty-printed to stdout, nothing else — no
/// banner, no progress lines (stdout purity is what makes the output pasteable).
/// </summary>
public static class McpClientSnippet
{
    /// <summary>
    /// Key under <c>mcpServers</c> that names this server in the client's config.
    /// Chosen once here so every client's snippet agrees.
    /// </summary>
    public const string ServerKey = "llama-deep-reasoner";

    /// <summary>The MCP tools this server exposes — the default <c>alwaysAllow</c>/<c>autoApprove</c> seed for Zoo/Cline.</summary>
    public static readonly string[] ToolNames = [McpServer.StartToolName, McpServer.ResultToolName, McpServer.CancelToolName];

    /// <summary>Supported client names, resolved case-insensitively by <see cref="Generate"/>.</summary>
    public static readonly string[] SupportedClients = ["zoo", "cline", "roo"];

    /// <summary>
    /// Builds the client registration snippet for <paramref name="client"/> (case-insensitive;
    /// unknown names throw <see cref="McpClientSnippetException"/> listing the supported
    /// names). The command is the running executable's path; args are empty because the
    /// server reads its own <c>appsettings.json</c> beside the exe.
    /// </summary>
    public static string Generate(string client)
    {
        var normalized = client.Trim().ToLowerInvariant();
        if (!SupportedClients.Contains(normalized))
        {
            throw new McpClientSnippetException(
                $"Unsupported MCP client '{client}'. Supported clients: {string.Join(", ", SupportedClients)}.");
        }

        var exePath = Environment.ProcessPath
            ?? throw new McpClientSnippetException("Cannot resolve the running executable path; run the published LlamaMCP.exe directly.");

        var server = new JsonObject
        {
            ["command"] = exePath,
            ["args"] = new JsonArray(),
            ["env"] = new JsonObject()
        };

        // Client-specific extras: emitted only for clients whose config schema supports
        // them (verified against the live config files): Zoo uses disabled/alwaysAllow,
        // Cline uses disabled/autoApprove. Roo's schema is unverified on this machine,
        // so it gets the base shape only — extra keys risk being rejected by the client.
        switch (normalized)
        {
            case "zoo":
                server["disabled"] = false;
                server["alwaysAllow"] = new JsonArray(ToolNames.Select(static name => (JsonNode)name).ToArray());
                break;
            case "cline":
                server["disabled"] = false;
                server["autoApprove"] = new JsonArray(ToolNames.Select(static name => (JsonNode)name).ToArray());
                break;
        }

        var snippet = new JsonObject
        {
            ["mcpServers"] = new JsonObject { [ServerKey] = server }
        };

        return snippet.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}