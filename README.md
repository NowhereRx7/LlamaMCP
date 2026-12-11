# LlamaMCP

A lightweight, zero-dependency .NET 10 (`net10.0`) **stdio Model Context Protocol (MCP)** bridge.

LlamaMCP lets a fast primary coding agent (such as Cline on a workstation) keep all local file and terminal operations quick, while delegating heavy work — complex architectural analysis, root-cause debugging, and code reviews — to a remote `llama-server` instance via a single MCP tool: `consult_deep_reasoner`.

It uses **no third-party NuGet packages** — just the BCL (`System.Text.Json`, `HttpClient`, `SocketsHttpHandler`).

## How it works

1. **Health pre-check** — every `tools/call` first issues `GET {LLAMA_BASE_URL}/health` with a 3-second timeout.
   - Unreachable or non-success status → returns `isError: true` immediately with: *"s-r815 deep reasoner is currently offline. Proceed locally without waiting for it."*
   - HTTP `503` (model still loading) → returns `isError: true` with: *"s-r815 is currently loading the model into RAM. Try again shortly or proceed locally."*
2. **Progress polling** — while the completion runs, `GET {LLAMA_BASE_URL}/slots` is polled every 3 seconds in the background; prefill/generation counts (`prefill: X/Y`, `generated: N tokens`) are appended to `status.log`, and MCP `notifications/progress` are emitted when the client supplies a `_meta.progressToken` (acts as a timeout keepalive for long generations).
3. **Streaming completion** — `POST {LLAMA_BASE_URL}/v1/chat/completions` with `stream: true`; SSE `delta.content` chunks are assembled into the final tool result text.

## Key features

- **Zero external dependencies** — single-file `net10.0` exe, trivial to deploy.
- **Graceful degradation** — offline/503 health gate means the local agent is never blocked waiting on a dead remote.
- **Progress visibility** — `status.log` + MCP progress notifications during long generations.
- **SSE streaming** — token-by-token assembly of the remote reply.

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- A reachable `llama-server` (or any OpenAI-compatible `/v1/chat/completions` + `/health` + `/slots` backend)

## Build & publish

```powershell
# Build
dotnet build E:\LlamaMCP\LlamaMCP\LlamaMCP.csproj -c Release

# Publish (framework-dependent, single location)
dotnet publish E:\LlamaMCP\LlamaMCP\LlamaMCP.csproj -c Release -o E:\LlamaMCP\publish --no-self-contained
```

The published executable is `E:\LlamaMCP\publish\LlamaMCP.exe`.

## Configuration (environment variables)

All settings come from environment variables (see `ServerConfig.cs`). Blank values fall back to the defaults:

| Variable | Default | Purpose |
|---|---|---|
| `LLAMA_BASE_URL` | `http://s-r815.otfs:11434` | Root URL of the llama-server / OpenAI-compatible API (trailing slash tolerated) |
| `LLAMA_MODEL` | `deepseek-v4.1-flash` | Model name sent with every completion request |
| `LLAMA_LOG_PATH` | `E:\LlamaMCP\publish\status.log` | File where timestamped prefill/generation progress lines are appended |

## MCP client registration

Add to your Cline MCP settings (`cline_mcp_settings.json`):

```json
{
  "mcpServers": {
    "llama-deep-reasoner": {
      "command": "E:\\LlamaMCP\\publish\\LlamaMCP.exe",
      "args": [],
      "timeout": 900,
      "disabled": false,
      "alwaysAllow": ["consult_deep_reasoner"]
    }
  }
}
```

`timeout: 900` (seconds) accommodates long deep-reasoning generations; progress notifications keep the client alive meanwhile.

## Tool: `consult_deep_reasoner`

Delegates a complex architectural question, root-cause analysis, or code review to the remote model.

| Parameter | Type | Required | Default | Description |
|---|---|---|---|---|
| `question` | string | **yes** | — | The specific problem or design question to solve. |
| `context` | string | no | `""` | Relevant code, logs, diffs, or constraints. Sent as the system message. |
| `enable_thinking` | boolean | no | `false` | When `true`, sends `chat_template_kwargs: { enable_thinking: true }` to enable the model's reasoning mode. |
| `max_tokens` | integer | no | `2048` | Maximum completion tokens. |

> **Important:** the remote server has **no filesystem access**. Always pass full relevant file snippets, diffs, and constraints explicitly in `context` — the remote model cannot read your workspace.

## Protocol details

- JSON-RPC 2.0 over stdio, newline-delimited; MCP `protocolVersion: "2024-11-05"`, `serverInfo: { name: "LlamaMCP", version: "1.0.0" }`.
- Supports `initialize`, `notifications/initialized`, `tools/list`, `tools/call`; unknown methods get `-32601`.
- A startup banner is written to stderr (never pollutes the stdio JSON channel).

## Project layout

| File | Role |
|---|---|
| `Program.cs` | Entry point: wires config, logger, HTTP, stdio loop. |
| `ServerConfig.cs` | Env-var configuration with defaults. |
| `McpServer.cs` | JSON-RPC/MCP protocol handler and all HTTP interaction. |
| `ProgressLogger.cs` | Appends timestamped progress lines to `LLAMA_LOG_PATH`. |
