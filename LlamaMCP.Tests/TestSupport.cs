using System.Net;
using System.Text.Json.Nodes;

namespace LlamaMCP.Tests;

/// <summary>
/// Shared helpers for the test project: a fully controllable <see cref="HttpMessageHandler"/>
/// stub (no real network access), a JSON-lines parser for captured stdout, and a builder
/// for <c>tools/call</c> JSON-RPC request lines.
/// </summary>
internal static class TestSupport
{
    /// <summary>Parses each non-empty line written to <paramref name="writer"/> as a JSON object.</summary>
    internal static List<JsonObject> ParseLines(TextWriter writer) =>
        writer.ToString()!
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!.AsObject())
            .ToList();

    /// <summary>Builds a newline-ready JSON-RPC <c>tools/call</c> request.</summary>
    internal static string MakeToolsCall(int id, JsonObject arguments, JsonObject? meta = null)
    {
        var parameters = new JsonObject
        {
            ["name"] = McpServer.ToolName,
            ["arguments"] = arguments
        };
        if (meta is not null)
        {
            parameters["_meta"] = meta;
        }

        return new JsonObject
        {
            ["jsonrpc"] = McpServer.JsonRpcVersion,
            ["id"] = id,
            ["method"] = "tools/call",
            ["params"] = parameters
        }.ToJsonString();
    }

    internal static HttpResponseMessage Ok(string body = "") =>
        new(HttpStatusCode.OK) { Content = new StringContent(body) };

    /// <summary>
    /// Spins until <paramref name="condition"/> holds or <paramref name="timeout"/>
    /// elapses. Used by stub responders that must let a concurrent background
    /// poller make progress before answering (telemetry E2E tests).
    /// </summary>
    internal static void WaitFor(Func<bool> condition, TimeSpan timeout)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > timeout)
            {
                throw new TimeoutException($"Condition not met within {timeout}.");
            }

            Thread.Sleep(5);
        }
    }
}

/// <summary>
/// HttpMessageHandler stub that records every request (path + body) and routes
/// responses through a caller-supplied delegate. Throwing from the delegate
/// simulates transport failures such as connection-refused.
/// </summary>
internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
    private readonly object _lock = new();
    private readonly List<(string Path, string? Body)> _requests = new();

    public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

    /// <summary>All requests seen so far, as (absolute path, request body or null).</summary>
    internal IReadOnlyList<(string Path, string? Body)> Requests
    {
        get
        {
            lock (_lock)
            {
                return _requests.ToList();
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string? body = null;
        if (request.Content is not null)
        {
            body = await request.Content.ReadAsStringAsync(cancellationToken);
        }

        lock (_lock)
        {
            _requests.Add((request.RequestUri?.AbsolutePath ?? string.Empty, body));
        }

        return _responder(request);
    }
}