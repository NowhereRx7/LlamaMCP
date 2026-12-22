using System.Text.Json;
using System.Text.Json.Nodes;

namespace LlamaMCP;

/// <summary>
/// JSON-RPC 2.0 envelope construction for the MCP stdio transport: success
/// and error responses, tool-call results, and the request-id cloning helper.
/// Kept free of protocol dispatch so <see cref="McpServer"/> stays thin —
/// this file only shapes envelope nodes; writing them (gated through the
/// stdout semaphore so concurrent notifications never interleave) lives on
/// <see cref="McpServer"/>.
/// </summary>
internal static class JsonRpc
{
    /// <summary>The JSON-RPC protocol version echoed in every envelope.</summary>
    public const string Version = "2.0";

    /// <summary>A successful JSON-RPC response envelope.</summary>
    public static JsonNode Response(JsonNode? id, JsonNode result) => new JsonObject
    {
        ["jsonrpc"] = Version,
        ["id"] = CloneId(id) ?? JsonValue.Create(0),
        ["result"] = result
    };

    /// <summary>A JSON-RPC error envelope (protocol-level failure).</summary>
    public static JsonNode ErrorResponse(JsonNode? id, int code, string message) => new JsonObject
    {
        ["jsonrpc"] = Version,
        ["id"] = CloneId(id) ?? JsonValue.Create(0),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    /// <summary>
    /// A tool-call result envelope: the text payload wrapped in the MCP
    /// content array shape (<c>content[0].text</c>) with the <c>isError</c> flag.
    /// </summary>
    public static JsonNode ToolResult(JsonNode? id, string text, bool isError) => new JsonObject
    {
        ["jsonrpc"] = Version,
        ["id"] = CloneId(id) ?? JsonValue.Create(0),
        ["result"] = new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = text
            }),
            ["isError"] = isError
        }
    };

    /// <summary>
    /// Deep-copies a request id node so the same instance is never shared
    /// between the incoming request and the outgoing envelope. Null passes
    /// through (notifications).
    /// </summary>
    public static JsonNode? CloneId(JsonNode? id) => id is null ? null : JsonNode.Parse(id.ToJsonString());

    /// <summary>
    /// Renders a request id node for log/trace lines: null for notifications,
    /// the raw JSON text otherwise (e.g. <c>1</c>, <c>"abc"</c>). Kept here
    /// so the id's wire shape and its log shape never diverge.
    /// </summary>
    public static string? IdToString(JsonNode? id) => id?.ToJsonString();
}