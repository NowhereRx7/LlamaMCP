using System.Text.Json.Nodes;

namespace LlamaMCP;

/// <summary>
/// The JSON Schema definitions for the three async MCP tools served by
/// <c>tools/list</c>: <c>start</c> (kick off a background generation),
/// <c>result</c> (poll or block for a job's outcome), and <c>cancel</c>
/// (abort in-flight generations). Pure shape-building — no dispatch logic;
/// <see cref="McpServer"/> routes calls to the matching handlers.
/// </summary>
internal static class ToolSchemas
{
    /// <summary>
    /// The <c>start</c> tool definition. The description comes from
    /// configuration (<see cref="ServerConfig.ToolDescription"/>); everything
    /// else is a fixed shape: required <c>prompt</c>, optional <c>context</c>,
    /// <c>enable_thinking</c>, and <c>max_tokens</c>.
    /// </summary>
    public static JsonObject Start(string description) => new()
    {
        ["name"] = McpServer.StartToolName,
        ["description"] = description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["prompt"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "The prompt to delegate to the remote reasoning model."
                },
                ["context"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Optional self-contained context: relevant code snippets, diffs, error logs, and constraints. The remote server has no filesystem access."
                },
                ["enable_thinking"] = new JsonObject
                {
                    ["type"] = "boolean",
                    ["description"] = "Enable extended step-by-step reasoning (significantly slower; use only for hard logic/architecture problems). Default: false.",
                    ["default"] = false
                },
                ["max_tokens"] = new JsonObject
                {
                    ["type"] = "integer",
                    ["description"] = "Maximum output tokens (keep <= 2048 for fast turnarounds unless requesting a large design). Default: 2048.",
                    ["default"] = 2048
                }
            },
            ["required"] = new JsonArray("prompt")
        }
    };

    /// <summary>The <c>result</c> tool definition: required <c>job_id</c>, optional blocking <c>wait</c>.</summary>
    public static JsonObject Result() => new()
    {
        ["name"] = McpServer.ResultToolName,
        ["description"] = "Check the status of a job started with start, or block until it finishes.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["job_id"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "The job id returned by start."
                },
                ["wait"] = new JsonObject
                {
                    ["type"] = "boolean",
                    ["description"] = "When true, block until the job completes, is cancelled, or the configured wait timeout elapses. Default: false.",
                    ["default"] = false
                }
            },
            ["required"] = new JsonArray("job_id")
        }
    };

    /// <summary>
    /// The <c>cancel</c> tool definition: <c>job_id</c> is optional — present
    /// cancels that job, omitted cancels every in-flight job.
    /// </summary>
    public static JsonObject Cancel() => new()
    {
        ["name"] = McpServer.CancelToolName,
        ["description"] = "Cancel a running generation, or every in-flight generation when job_id is omitted. A waiting result(wait=true) call unblocks immediately.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["job_id"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "The job id to cancel; omit to cancel every in-flight job."
                }
            }
        }
    };
}