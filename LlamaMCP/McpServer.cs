using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LlamaMCP;

/// <summary>
/// MCP stdio JSON-RPC 2.0 protocol handler.
///
/// Kept deliberately separate from Program.cs and driven through an injected
/// HttpMessageHandler so unit tests can mock every HTTP interaction (health
/// pre-check, /slots polling, SSE completion stream) without real network
/// access. All writes to stdout pass through a SemaphoreSlim so concurrent
/// progress notifications can never interleave with JSON-RPC responses.
/// </summary>
public sealed class McpServer : IDisposable
{
    public const string ServerName = "LlamaMCP";
    public const string ServerVersion = "1.0.0";
    public const string ProtocolVersion = "2024-11-05";
    public const string ToolName = "consult_deep_reasoner";
    public const string JsonRpcVersion = "2.0";

    /// <summary>Tool error text when the health pre-check cannot reach the llama-server.</summary>
    public const string OfflineMessage = "llama-server deep reasoner is currently offline. Proceed locally without waiting for it.";

    /// <summary>Tool error text when the health pre-check receives HTTP 503.</summary>
    public const string LoadingMessage = "llama-server is currently loading the model into RAM. Try again shortly or proceed locally.";

    private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SlotsPollInterval = TimeSpan.FromSeconds(3);
    private const int DefaultMaxTokens = 2048;

    private readonly ServerConfig _config;
    private readonly IProgressLogger _progress;
    private readonly HttpClient _http;
    private readonly TextWriter _stdout;
    private readonly SemaphoreSlim _stdoutGate = new(1, 1);
    private bool _disposed;

    public McpServer(ServerConfig config, IProgressLogger progress, HttpMessageHandler httpHandler, TextWriter? stdout = null)
    {
        _config = config;
        _progress = progress;
        _http = new HttpClient(httpHandler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan // per-request timeouts are handled via CancellationToken
        };
        _stdout = stdout ?? Console.Out;
    }

    /// <summary>Processes one newline-delimited JSON-RPC request/notification from the client.</summary>
    public async Task HandleLineAsync(string line)
    {
        // Tolerate a leading UTF-8 BOM (some stdio clients emit one on the first line).
        line = line.TrimStart('\uFEFF');
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        JsonNode? request;
        try
        {
            request = JsonNode.Parse(line);
        }
        catch (JsonException)
        {
            await WriteAsync(ErrorResponse(null, -32700, "Parse error")).ConfigureAwait(false);
            return;
        }

        if (request is not JsonObject body)
        {
            await WriteAsync(ErrorResponse(null, -32600, "Invalid Request")).ConfigureAwait(false);
            return;
        }

        var method = body["method"]?.GetValue<string>();
        var id = body["id"] as JsonNode;

        switch (method)
        {
            case "initialize":
                await WriteAsync(Response(id, InitializeResult())).ConfigureAwait(false);
                break;
            case "notifications/initialized":
                break; // notifications never receive a response
            case "tools/list":
                await WriteAsync(Response(id, ToolsListResult())).ConfigureAwait(false);
                break;
            case "tools/call":
                await ExecuteToolCallAsync(id, body["params"] as JsonObject).ConfigureAwait(false);
                break;
            default:
                if (id is not null)
                {
                    await WriteAsync(ErrorResponse(id, -32601, $"Method not found: {method}")).ConfigureAwait(false);
                }
                break;
        }
    }

    private static JsonNode Response(JsonNode? id, JsonNode result) => new JsonObject
    {
        ["jsonrpc"] = JsonRpcVersion,
        ["id"] = CloneId(id) ?? JsonValue.Create(0),
        ["result"] = result
    };

    private static JsonNode ErrorResponse(JsonNode? id, int code, string message) => new JsonObject
    {
        ["jsonrpc"] = JsonRpcVersion,
        ["id"] = CloneId(id) ?? JsonValue.Create(0),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    private static JsonNode? CloneId(JsonNode? id) => id is null ? null : JsonNode.Parse(id.ToJsonString());

    private static JsonNode InitializeResult() => new JsonObject
    {
        ["protocolVersion"] = ProtocolVersion,
        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
        ["serverInfo"] = new JsonObject { ["name"] = ServerName, ["version"] = ServerVersion }
    };

    private static JsonNode ToolsListResult() => new JsonObject
    {
        ["tools"] = new JsonArray(new JsonObject
        {
            ["name"] = ToolName,
            ["description"] = "Escalate a complex architectural design, tricky root-cause bug, or deep multi-file code review to the slower high-capacity frontier reasoning model on s-r815 (takes 1-5+ minutes; do NOT use for routine edits, syntax fixes, or simple lookups). Pass all relevant code snippets, diffs, logs, and constraints in context because the remote server has no filesystem access.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["question"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Specific architectural problem, debugging question, or review goal."
                    },
                    ["context"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Self-contained relevant code snippets, diffs, error logs, and constraints."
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
                ["required"] = new JsonArray("question")
            }
        })

    };

    private static JsonNode ToolResult(JsonNode? id, string text, bool isError) => new JsonObject
    {
        ["jsonrpc"] = JsonRpcVersion,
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

    private async Task ExecuteToolCallAsync(JsonNode? id, JsonNode? paramsNode)
    {
        var p = paramsNode as JsonObject;
        var name = p?["name"]?.GetValue<string>();

        if (!string.Equals(name, ToolName, StringComparison.Ordinal))
        {
            await WriteAsync(ErrorResponse(id, -32602, $"Unknown tool: {name}")).ConfigureAwait(false);
            return;
        }

        var question = p?["arguments"]?["question"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(question))
        {
            await WriteAsync(ToolResult(id, "Missing required argument 'question'.", isError: true)).ConfigureAwait(false);
            return;
        }

        var context = p?["arguments"]?["context"]?.GetValue<string>() ?? string.Empty;
        var enableThinking = p?["arguments"]?["enable_thinking"]?.GetValue<bool>() ?? false;
        var maxTokens = p?["arguments"]?["max_tokens"]?.GetValue<int>() ?? DefaultMaxTokens;

        // MCP puts _meta on params; tolerate it also inside arguments for robustness.
        var progressToken = (p?["_meta"] as JsonObject)?["progressToken"]
            ?? (p?["arguments"] as JsonObject)?["_meta"]?["progressToken"];

        // 1. Fast health pre-check (~3s timeout).
        var healthError = await CheckHealthAsync().ConfigureAwait(false);
        if (healthError is not null)
        {
            await WriteAsync(ToolResult(id, healthError, isError: true)).ConfigureAwait(false);
            return;
        }

        // 2. Background /slots progress poller + streaming completion.
        using var pollCts = new CancellationTokenSource();
        var pollerTask = PollSlotsAsync(pollCts.Token);
        try
        {
            var reply = await CompleteStreamingAsync(question, context, enableThinking, maxTokens, progressToken).ConfigureAwait(false);
            await WriteAsync(ToolResult(id, reply, isError: false)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            await WriteAsync(ToolResult(id, $"llama-server completion failed: {ex.Message}", isError: true)).ConfigureAwait(false);
        }
        finally
        {
            pollCts.Cancel();
            try
            {
                await pollerTask;
            }
            catch
            {
                // Best-effort poller; cancellation must not fail the call.
            }
        }
    }

    /// <summary>
    /// GET {BaseUrl}/health with a ~3s timeout.
    /// Returns the MCP error text to surface, or null when healthy.
    /// </summary>
    private async Task<string?> CheckHealthAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(HealthTimeout);
            using var response = await _http.GetAsync($"{_config.BaseUrl}/health", cts.Token).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                return LoadingMessage;
            }

            return response.IsSuccessStatusCode ? null : OfflineMessage;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return OfflineMessage;
        }
    }

    /// <summary>Polls GET {BaseUrl}/slots every 3 seconds until the completion finishes.</summary>
    private async Task PollSlotsAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var response = await _http.GetAsync($"{_config.BaseUrl}/slots", cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    await LogSlotsProgressAsync(body).ConfigureAwait(false);
                }
            }
            catch when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // Transient poll failures must not abort the ongoing completion.
            }

            try
            {
                await Task.Delay(SlotsPollInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task LogSlotsProgressAsync(string body)
    {
        try
        {
            if (JsonNode.Parse(body) is not JsonArray slots)
            {
                return;
            }

            foreach (var slot in slots)
            {
                if (slot is not JsonObject o)
                {
                    continue;
                }

                var processed = o["n_prompt_tokens_processed"]?.GetValue<int>();
                var total = o["n_prompt_tokens"]?.GetValue<int>();
                var decoded = ExtractDecodedCount(o);

                if (processed.HasValue && total.HasValue)
                {
                    await _progress.LogAsync($"prefill: {processed}/{total}").ConfigureAwait(false);
                }

                await _progress.LogAsync($"generated: {decoded} tokens").ConfigureAwait(false);
            }
        }
        catch (JsonException)
        {
            // Ignore unparseable slot payloads.
        }
    }

    /// <summary>
    /// Extracts the generated-token count for a slot. Newer llama-server builds report it
    /// inside the <c>next_token</c> array (<c>next_token[0].n_decoded</c>); older builds
    /// expose a top-level <c>n_decoded</c>. Returns 0 when neither is present or numeric.
    /// </summary>
    private static int ExtractDecodedCount(JsonObject slot)
    {
        if (slot["next_token"] is JsonArray nextTokens
            && nextTokens.Count > 0
            && nextTokens[0] is JsonObject first
            && TryGetInt(first["n_decoded"], out var nested))
        {
            return nested;
        }

        return TryGetInt(slot["n_decoded"], out var top) ? top : 0;
    }

    private static bool TryGetInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is JsonValue v && v.TryGetValue(out int i))
        {
            value = i;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Streams POST {BaseUrl}/v1/chat/completions (stream: true SSE) and
    /// assembles the reply, emitting MCP notifications/progress when requested.
    /// </summary>
    private async Task<string> CompleteStreamingAsync(
        string question, string context, bool enableThinking, int maxTokens, JsonNode? progressToken)
    {
        var payload = new JsonObject
        {
            ["model"] = _config.Model,
            ["stream"] = true,
            ["max_tokens"] = maxTokens,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "user", ["content"] = question },
                new JsonObject { ["role"] = "system", ["content"] = context })
        };

        if (enableThinking)
        {
            payload["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = true };
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_config.BaseUrl}/v1/chat/completions")
        {
            Content = new StringContent(payload.ToString(), Encoding.UTF8, "application/json")
        };

        var totalTokens = 0;
        var reply = new StringBuilder();
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var reader = new StreamReader(stream);

        while (true)
        {
            var line = await reader.ReadLineAsync().ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var data = line.Substring(5).Trim();
            if (data == "[DONE]")
            {
                break;
            }

            var content = ExtractChunkContent(data, ref totalTokens);
            if (!string.IsNullOrEmpty(content))
            {
                reply.Append(content);
                await _progress.LogAsync($"generated: {totalTokens} tokens").ConfigureAwait(false);
                await EmitProgressAsync(progressToken, totalTokens).ConfigureAwait(false);
            }
        }

        return reply.ToString().Trim();
    }

    private static string ExtractChunkContent(string data, ref int totalTokens)
    {
        try
        {
            if (JsonNode.Parse(data) is not JsonObject o)
            {
                return string.Empty;
            }

            var usage = o["usage"] as JsonObject;
            if (usage?["completion_tokens"] is JsonNode completionTokens)
            {
                totalTokens = completionTokens.GetValue<int>();
            }

            if (o["choices"] is not JsonArray choices || choices.Count == 0)
            {
                return string.Empty;
            }

            var delta = (choices[0] as JsonObject)?["delta"] as JsonObject;
            return delta?["content"]?.GetValue<string>() ?? string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    private async Task EmitProgressAsync(JsonNode? progressToken, int tokens)
    {
        if (progressToken is null)
        {
            return;
        }

        await WriteAsync(new JsonObject
        {
            ["jsonrpc"] = JsonRpcVersion,
            ["method"] = "notifications/progress",
            ["params"] = new JsonObject
            {
                ["progressToken"] = CloneId(progressToken) ?? JsonValue.Create(0),
                ["progress"] = tokens,
                ["total"] = JsonValue.Create(0),
                ["message"] = $"generated: {tokens} tokens"
            }
        }).ConfigureAwait(false);
    }

    private async Task WriteAsync(JsonNode message) => await WriteAsync(message.ToJsonString()).ConfigureAwait(false);

    private async Task WriteAsync(string message)
    {
        await _stdoutGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _stdout.WriteLineAsync(message).ConfigureAwait(false);
            await _stdout.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _stdoutGate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _http.Dispose();
        _stdoutGate.Dispose();
    }
}
