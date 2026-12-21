using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LlamaMCP;

/// <summary>
/// Every HTTP interaction with the llama-server backend: the health pre-check
/// (GET /health), the /slots snapshot + polling GET, and the streaming
/// POST /v1/chat/completions (SSE).
///
/// One shared instance serves all jobs (HttpClient is thread-safe). The injected
/// HttpMessageHandler flows straight through, so unit tests can mock every
/// interaction without real network access. Per-request timeouts are handled via
/// CancellationToken as before (HttpClient.Timeout is infinite).
/// </summary>
internal sealed class LlamaClient : IDisposable
{
    /// <summary>Timeout for the short best-effort requests: the health pre-check and the T0 /slots snapshot.</summary>
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(3);

    private readonly ServerConfig _config;
    private readonly HttpClient _http;

    public LlamaClient(ServerConfig config, HttpMessageHandler httpHandler)
    {
        _config = config;
        _http = new HttpClient(httpHandler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan // per-request timeouts are handled via CancellationToken
        };
    }

    /// <summary>
    /// GET {BaseUrl}/health with a ~3s timeout.
    /// Returns the MCP error text to surface, or null when healthy.
    /// </summary>
    public async Task<string?> CheckHealthAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(RequestTimeout);
            using var response = await _http.GetAsync($"{_config.BaseUrl}/health", cts.Token).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                return McpServer.LoadingMessage;
            }

            return response.IsSuccessStatusCode ? null : McpServer.OfflineMessage;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return McpServer.OfflineMessage;
        }
    }

    /// <summary>
    /// GET {BaseUrl}/slots once, bounded by <paramref name="cancellationToken"/>
    /// (the T0 snapshot and the background /slots polling). Returns the response
    /// body on success, null on a non-success status; transport exceptions
    /// propagate to the caller, which applies its own best-effort policy.
    /// </summary>
    public async Task<string?> GetSlotsAsync(CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync($"{_config.BaseUrl}/slots", cancellationToken).ConfigureAwait(false);
        return response.IsSuccessStatusCode
            ? await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
            : null;
    }

    /// <summary>
    /// Streams POST {BaseUrl}/v1/chat/completions (stream: true SSE) and
    /// assembles the reply. Invokes <paramref name="onContentChunk"/> for every
    /// non-empty content delta with the cumulative usage completion_tokens count
    /// seen so far, so the calling job can apply its own progress policy.
    /// <paramref name="cancellationToken"/> aborts the request and the read loop.
    /// </summary>
    public async Task<string> StreamChatCompletionAsync(
        string question, string context, bool enableThinking, int maxTokens,
        Func<string, int, Task> onContentChunk, CancellationToken cancellationToken)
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
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var reader = new StreamReader(stream);

        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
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
                await onContentChunk(content, totalTokens).ConfigureAwait(false);
            }
        }

        return reply.ToString().Trim();
    }

    /// <summary>
    /// Extracts one SSE data chunk's delta content, updating the cumulative usage
    /// completion_tokens count when the chunk carries usage. Tolerates schema
    /// drift and malformed JSON by returning empty rather than throwing.
    /// </summary>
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

    public void Dispose() => _http.Dispose();
}