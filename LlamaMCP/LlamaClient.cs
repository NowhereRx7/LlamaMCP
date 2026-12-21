using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LlamaMCP;

/// <summary>
/// Raised when the backend completion response stream exceeds the configured
/// byte bound (<see cref="ServerConfig.MaxResponseBufferSizeBytes"/>). Carries
/// the limit so the job's failure text can name it.
/// </summary>
internal sealed class BackendResponseTooLargeException : Exception
{
    public long LimitBytes { get; }

    public BackendResponseTooLargeException(long limitBytes)
        : base($"Backend response stream exceeded the configured limit of {limitBytes:N0} bytes; the generation was aborted.")
    {
        LimitBytes = limitBytes;
    }
}

/// <summary>
/// Raised when the backend completion POST returns a non-success status. Carries
/// the status code and the backend's (truncated) error body so the job's failure
/// text surfaces what the backend actually said, not just a bare status code.
/// </summary>
internal sealed class BackendErrorException : Exception
{
    public HttpStatusCode StatusCode { get; }

    /// <summary>The backend's error body text, or null when the body was blank/unreadable.</summary>
    public string? ErrorBody { get; }

    public BackendErrorException(HttpStatusCode statusCode, string? errorBody)
        : base(FormatMessage(statusCode, errorBody))
    {
        StatusCode = statusCode;
        ErrorBody = errorBody;
    }

    /// <summary>
    /// Formats the failure text recorded on the job: <c>Backend error {code}: {body}</c>
    /// (docs/DESIGN.md § Dependencies, configuration & versioning), falling back to
    /// the bare reason phrase when the body is blank or unreadable.
    /// </summary>
    private static string FormatMessage(HttpStatusCode statusCode, string? errorBody) =>
        string.IsNullOrWhiteSpace(errorBody)
            ? $"Backend error {statusCode}."
            : $"Backend error {(int)statusCode}: {errorBody}";
}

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
    /// Throws <see cref="BackendResponseTooLargeException"/> when the response
    /// stream exceeds <see cref="ServerConfig.MaxResponseBufferSizeBytes"/>;
    /// throws <see cref="BackendErrorException"/> carrying the backend's status
    /// code and (truncated) error body on a non-success status.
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
        if (!response.IsSuccessStatusCode)
        {
            throw new BackendErrorException(response.StatusCode, await ReadErrorBodyAsync(response, cancellationToken).ConfigureAwait(false));
        }

        // Bound the response stream ourselves rather than via
        // HttpClient.MaxResponseContentBufferSize: the BCL's bound throws an
        // opaque exception mid-read, while an explicit counting wrapper yields a
        // deterministic abort message that names the configured limit. The count
        // must be byte-accurate, so the raw stream is wrapped before decoding.
        var limit = _config.MaxResponseBufferSizeBytes;
        var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var bounded = new BoundedReadCountingStream(stream, limit);
        using var reader = new StreamReader(bounded);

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
    /// Reads a non-success response's error body (bounded to 4 KiB of text) for
    /// propagation into the job's failure text. Returns null when the body is
    /// empty or unreadable — a blank body leaves the bare status code as the text.
    /// Cancellation is deliberately NOT swallowed: a cancelled job must surface as
    /// "cancelled", not "failed".
    /// </summary>
    private static async Task<string?> ReadErrorBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        const int MaxErrorBodyChars = 4096;
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body))
            {
                return null;
            }

            body = body.Trim();
            return body.Length > MaxErrorBodyChars ? body[..MaxErrorBodyChars] : body;
        }
        catch (Exception ex) when (ex is HttpRequestException or ObjectDisposedException)
        {
            return null;
        }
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

/// <summary>
/// Wraps the backend completion response stream and counts every byte read,
/// throwing <see cref="BackendResponseTooLargeException"/> once more than
/// <see cref="LimitBytes"/> bytes have been consumed. Counting happens at the
/// byte level (before SSE decoding), so the bound is exact even when the raw
/// stream is forward-only (network streams generally do not support Seek).
/// </summary>
internal sealed class BoundedReadCountingStream : Stream
{
    private readonly Stream _inner;
    private readonly long _limitBytes;
    private long _bytesRead;

    public BoundedReadCountingStream(Stream inner, long limitBytes)
    {
        _inner = inner;
        _limitBytes = limitBytes;
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;

    public override long Position
    {
        get => _inner.Position;
        set => _inner.Position = value;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = _inner.Read(buffer, offset, count);
        Count(read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Count(read);
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>Records <paramref name="read"/> bytes and aborts once the limit is exceeded.</summary>
    private void Count(int read)
    {
        if (read <= 0)
        {
            return;
        }

        _bytesRead += read;
        if (_bytesRead > _limitBytes)
        {
            throw new BackendResponseTooLargeException(_limitBytes);
        }
    }
}