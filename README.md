# LlamaMCP

A lightweight, zero-dependency .NET 10 (`net10.0`) **stdio Model Context Protocol (MCP)** bridge.

LlamaMCP lets a fast primary coding agent (such as Cline on a workstation) keep all local file and terminal operations quick, while delegating heavy work — complex architectural analysis, root-cause debugging, and code reviews — to a remote `llama-server` instance via an **async three-tool MCP contract**: `start`, `result`, and `cancel`.

It uses **no third-party NuGet packages** — just the BCL (`System.Text.Json`, `HttpClient`, `SocketsHttpHandler`).

## How it works

1. **Health pre-check** — every `start` call first issues `GET {BaseUrl}/health` with a 3-second timeout.
   - Unreachable or non-success status → returns `isError: true` immediately with: *"llama-server deep reasoner is currently offline. Proceed locally without waiting for it."*
   - HTTP `503` (model still loading) → returns `isError: true` with: *"llama-server is currently loading the model into RAM. Try again shortly or proceed locally."*
2. **Progress polling** — immediately before the completion POST, a T0 `GET {BaseUrl}/slots` snapshot is taken, then `/slots` is polled every 3 seconds in the background while the completion runs. The tracker identifies which slot is serving this request (single-slot fast path; multi-slot: T0 baseline diffing + `id_task` latching with a prompt-distance tiebreak) and logs `prefill: X/Y` and `generated: N tokens (mm:ss[, R.R tok/s])` lines to `status.log`. MCP `notifications/progress` are emitted when the client supplies a `_meta.progressToken` (acts as a timeout keepalive for long generations); their `message` carries the same generated-progress line.
3. **Streaming completion** — `POST {BaseUrl}/v1/chat/completions` with `stream: true`; SSE `delta.content` chunks are assembled into the final tool result text.

## Key features

- **Zero external dependencies** — single-file `net10.0` exe, trivial to deploy.
- **Async job model** — `start` returns immediately with a `job_id` while the generation runs in the background; poll or block via `result`, abort via `cancel`. Only one generation is in flight at a time.
- **Graceful degradation** — offline/503 health gate means the local agent is never blocked waiting on a dead remote.
- **Progress visibility** — `status.log` + MCP progress notifications during long generations, including elapsed time (`mm:ss`) and live generation speed (`R.R tok/s`), correct under multi-slot `--parallel` backends.
- **SSE streaming** — token-by-token assembly of the remote reply.

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- A reachable `llama-server` (or any OpenAI-compatible `/v1/chat/completions` + `/health` + `/slots` backend)

## Build & publish

All paths in these docs are relative to the repo root — run commands from your clone:

```powershell
# Build
dotnet build LlamaMCP\LlamaMCP.csproj -c Release

# Publish (framework-dependent, single location)
dotnet publish LlamaMCP\LlamaMCP.csproj -c Release -o publish --no-self-contained
```

The published executable is `publish\LlamaMCP.exe`.

## Configuration

Settings load from a JSON file — **no environment variables**. By default `LlamaMCP.exe` reads `appsettings.json` from its own directory (`AppContext.BaseDirectory`). If that file is missing, built-in generic `llama-server` defaults are used, so the server still starts.

Sample `appsettings.json` (shipped in `LlamaMCP\appsettings.json` and copied next to the published exe):

```json
{
  "BaseUrl": "http://localhost:8080",
  "Model": "default",
  "LogPath": "status.log",
  "ToolDescription": "Delegate a complex or time-consuming prompt to a secondary LLM server. Runs asynchronously in the background.",
  "WaitTimeoutSeconds": 900
}
```

| Setting | Default | Purpose |
|---|---|---|
| `BaseUrl` | `http://localhost:8080` | Root URL of the llama-server / OpenAI-compatible API (trailing slash tolerated) |
| `Model` | `default` | Model name sent with every completion request |
| `LogPath` | `status.log` (next to the exe) | File where timestamped prefill/generation progress lines are appended. Relative paths resolve against `AppContext.BaseDirectory`. |
| `ToolDescription` | Generic built-in text (see sample above) | Description advertised for the async `start` tool in `tools/list`. Blank or omitted falls back to the built-in default; values are trimmed. |
| `WaitTimeoutSeconds` | `900` | Maximum seconds `result(wait=true)` blocks waiting for the in-flight job. Clamped to a minimum of `1`. |

To point at a remote host, just edit `BaseUrl`/`Model` — e.g. `"BaseUrl": "http://my-server:8080"`, `"Model": "deepseek-v4.1-flash"`.

### Custom config path

Pass a config file on the command line instead of using the default:

```powershell
LlamaMCP.exe --config D:\custom\config.json
LlamaMCP.exe -c D:\custom\config.json
LlamaMCP.exe --config=D:\custom\config.json
LlamaMCP.exe D:\custom\config.json   # positional also works
```

If an explicitly requested config file is missing or unparseable, `LlamaMCP` writes a clear error to stderr and exits with a non-zero code. Unknown CLI arguments are ignored so the stdio channel is never polluted.

## MCP client registration

Add to your Cline MCP settings (`cline_mcp_settings.json`):

```json
{
  "mcpServers": {
    "llama-deep-reasoner": {
      "command": "C:\\path\\to\\LlamaMCP\\publish\\LlamaMCP.exe",
      "args": [],
      "timeout": 900,
      "disabled": false,
      "alwaysAllow": ["start", "result", "cancel"]
    }
  }
}
```

Point `command` at the absolute path to your clone's exe — the MCP client launches it directly, so this is the one machine-specific value in these docs (every other path is repo-root-relative). With a custom config file, set `"args": ["--config", "D:\\custom\\config.json"]`. With the default registration above, `LlamaMCP.exe` reads the `appsettings.json` shipped next to it (by `dotnet publish`).

`timeout: 900` (seconds) accommodates long deep-reasoning generations; progress notifications keep the client alive meanwhile.

## Tools

`tools/list` exposes exactly three tools that form one async flow: **`start`** kicks off a background generation, **`result`** checks on it (or blocks until it settles), and **`cancel`** aborts the in-flight generation.

### Flow

1. Call `start` with your prompt. It returns immediately with `{"status": "started", "job_id": "...", "next_action": "..."}` while the generation runs as a background job.
2. Call `result` with that `job_id`:
   - `wait: false` (default) returns an instant snapshot of the current state.
   - `wait: true` blocks until the job completes, is cancelled, or `WaitTimeoutSeconds` elapses.
3. Call `cancel` (no arguments) to abort the in-flight generation; any waiting `result(wait=true)` unblocks immediately.

Only **one generation may be in flight at a time**; a second `start` while one is running is rejected with an `isError` busy message naming the in-flight `job_id`. Finished jobs stay lookup-able for the server's lifetime, so `result` can be re-checked after completion.

### `start`

Kicks off a background generation and returns immediately with the job id. Its description in `tools/list` is configurable via the `ToolDescription` setting.

| Parameter | Type | Required | Default | Description |
|---|---|---|---|---|
| `prompt` | string | **yes** | — | The prompt to delegate to the remote reasoning model. |
| `context` | string | no | `""` | Relevant code, logs, diffs, or constraints. Sent as the system message. |
| `enable_thinking` | boolean | no | `false` | When `true`, sends `chat_template_kwargs: { enable_thinking: true }` to enable the model's reasoning mode. |
| `max_tokens` | integer | no | `2048` | Maximum completion tokens. |

> **Important:** the remote server has **no filesystem access**. Always pass full relevant file snippets, diffs, and constraints explicitly in `context` — the remote model cannot read your workspace.

### `result`

Reports on a job started with `start`. Every payload is JSON text carrying `status` (`running` / `completed` / `failed` / `cancelled` / `timeout`), `job_id`, and a `telemetry` line (`generated: N tokens (mm:ss[, R.R tok/s])`). Completed jobs add `output`; failed jobs add `error`; a timed-out wait adds `next_action` and sets `isError: true` (the job keeps running — call again).

| Parameter | Type | Required | Default | Description |
|---|---|---|---|---|
| `job_id` | string | **yes** | — | The job id returned by `start`. |
| `wait` | boolean | no | `false` | When `true`, block until the job completes, is cancelled, or `WaitTimeoutSeconds` elapses. |

### `cancel`

Takes **no arguments**. Cancels the in-flight generation through its cancellation token and returns `{"status": "cancelled", "job_id": "..."}`; a waiting `result(wait=true)` unblocks immediately. With no generation in flight, responds with an `isError` message (*"No generation is currently in flight to cancel."*).

> **Backward compatibility:** the legacy single-tool name `consult_deep_reasoner` (parameter `question` in place of `prompt`) is still dispatched synchronously, but it is no longer advertised by `tools/list`.

## Protocol details

- JSON-RPC 2.0 over stdio, newline-delimited; MCP `protocolVersion: "2024-11-05"`, `serverInfo: { name: "LlamaMCP", version: <app version> }` — the app version is single-sourced from `<Version>` in `LlamaMCP.csproj` (`McpServer.ServerVersion` derives it at runtime).
- Supports `initialize`, `notifications/initialized`, `tools/list`, `tools/call`; unknown methods get `-32601`.
- A startup banner is written to stderr (never pollutes the stdio JSON channel).

## Project layout

| File | Role |
|---|---|
| `Program.cs` | Entry point: wires config, logger, HTTP, stdio loop. |
| `ServerConfig.cs` | JSON-file configuration (`appsettings.json` + CLI override) with generic llama-server defaults. |
| `appsettings.json` | Shipped default settings; copied next to the published exe. |
| `McpServer.cs` | JSON-RPC/MCP protocol handler and all HTTP interaction. |
| `SlotsTracker.cs` | Works out which `/slots` entry serves the current completion (single-slot fast path; multi-slot T0 diffing + `id_task` latching) and computes elapsed time / tokens-per-second telemetry. |
| `ProgressLogger.cs` | Appends timestamped progress lines to the configured `LogPath`. |
