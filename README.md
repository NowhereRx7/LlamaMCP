# LlamaMCP

A lightweight, zero-dependency .NET 10 (`net10.0`) **stdio Model Context Protocol (MCP)** bridge.

LlamaMCP lets a fast primary coding agent (such as Cline on a workstation) keep all local file and terminal operations quick, while delegating heavy work — complex architectural analysis, root-cause debugging, and code reviews — to a remote `llama-server` instance via an **async three-tool MCP contract**: `start`, `result`, and `cancel`.

It uses **no third-party NuGet packages** — just the BCL (`System.Text.Json`, `HttpClient`, `SocketsHttpHandler`).

## How it works

1. **Health pre-check** — every `start` call first issues `GET {BaseUrl}/health` with a 3-second timeout.
   - Unreachable or non-success status → returns `isError: true` immediately with: *"llama-server deep reasoner is currently offline. Proceed locally without waiting for it."*
   - HTTP `503` (model still loading) → returns `isError: true` with: *"llama-server is currently loading the model into RAM. Try again shortly or proceed locally."*
2. **Progress polling** — immediately before the completion POST, a T0 `GET {BaseUrl}/slots` snapshot is taken, then `/slots` is polled every 3 seconds in the background while the completion runs. The tracker identifies which slot is serving this request (single-slot fast path; multi-slot: T0 baseline diffing + `id_task` latching with a prompt-distance tiebreak) and logs `prefill: X/Y` and `generated: N tokens (mm:ss[, R.R tok/s])` lines to `status.log`. MCP `notifications/progress` are emitted when the client supplies a `_meta.progressToken` (acts as a timeout keepalive for long generations); their `message` carries the same generated-progress line. Per the MCP spec, `progress` increases with each notification and `total` is included only when the client supplied an explicit `max_tokens` (the true completion bound) — otherwise the key is omitted so percentage-bar clients never render 0/0.
3. **Streaming completion** — `POST {BaseUrl}/v1/chat/completions` with `stream: true`; SSE `delta.content` chunks are assembled into the final tool result text.

## Key features

- **Zero external dependencies** — single-file `net10.0` exe, trivial to deploy.
- **Async job model** — `start` returns immediately with a `job_id` while the generation runs in the background; poll or block via `result`, abort via `cancel`. Up to `MaxJobs` generations run concurrently (default 1).
- **Graceful degradation** — offline/503 health gate means the local agent is never blocked waiting on a dead remote.
- **Progress visibility** — `status.log` + MCP progress notifications during long generations, including elapsed time (`mm:ss`) and live generation speed (`R.R tok/s`), correct under multi-slot `--parallel` backends.
- **Request tracing** — every JSON-RPC request produces one timestamped `key=value` line on stderr correlating the request id with the tool and job it touched (`req_id`/`tool`/`job_id`/`result`), so a stuck call is traceable back to its job. Trace lines never touch stdout.
- **Input bounds** — request lines are capped (`MaxRequestLineBytes`, default 16 MiB; an over-cap line is rejected with server-defined code `-32000`) and `start`'s `prompt`/`context` arguments are capped at 8 MiB each (an over-cap argument is an `isError` result, checked before admission) — cheap resource protection for the parse surface, never firing in normal use.
- **SSE streaming** — token-by-token assembly of the remote reply.

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- A reachable `llama-server` (or any OpenAI-compatible `/v1/chat/completions` + `/health` + `/slots` backend)

## Configuration

Settings load from a JSON file — **no environment variables**. By default `LlamaMCP.exe` reads `appsettings.json` from its own directory (`AppContext.BaseDirectory`). If that file is missing, built-in generic `llama-server` defaults are used, so the server still starts.

Sample `appsettings.json` (shipped in `LlamaMCP\appsettings.json` and copied next to the published exe):

```json
{
  "BaseUrl": "http://localhost:8080",
  "Model": "default",
  "LogPath": "status.log",
  "ToolDescription": "Delegate a complex or time-consuming prompt to a secondary LLM server. Runs asynchronously in the background.",
  "WaitTimeoutSeconds": 900,
  "MaxJobs": 1,
  "MaxResponseBufferSizeBytes": 67108864,
  "MaxRequestLineBytes": 16777216
}
```

| Setting | Default | Purpose |
|---|---|---|
| `BaseUrl` | `http://localhost:8080` | Root URL of the llama-server / OpenAI-compatible API (trailing slash tolerated) |
| `Model` | `default` | Model name sent with every completion request |
| `LogPath` | `status.log` (next to the exe) | File where timestamped prefill/generation progress lines are appended. Relative paths resolve against `AppContext.BaseDirectory`. |
| `ToolDescription` | Generic built-in text (see sample above) | Description advertised for the async `start` tool in `tools/list`. Blank or omitted falls back to the built-in default; values are trimmed. |
| `WaitTimeoutSeconds` | `900` | Maximum seconds `result(wait=true)` blocks waiting for the in-flight job. Clamped to a minimum of `1`. |
| `MaxJobs` | `1` | Maximum number of concurrent (non-terminal) generations admitted at once. A `start` at capacity is rejected (never queued). Clamped to a minimum of `1`. |
| `MaxResponseBufferSizeBytes` | `67108864` (64 MiB) | Byte bound on the backend completion response stream. A stream exceeding the bound aborts the generation (the job settles `failed` with the bound named in the error). Clamped: values below 1 fall back to the 64 MiB default. |
| `MaxRequestLineBytes` | `16777216` (16 MiB) | Byte bound on a single inbound request line. An over-cap line is rejected with JSON-RPC code `-32000` before parsing. Clamped: values below 1 fall back to the 16 MiB default. |

To point at a remote host, just edit `BaseUrl`/`Model` — e.g. `"BaseUrl": "http://my-server:8080"`, `"Model": "deepseek-v4.1-flash"`.

**Config validation is clamp, never reject.** Numeric settings below their floor (`WaitTimeoutSeconds`/`MaxJobs` < 1, or a sub-1 `MaxResponseBufferSizeBytes`) are silently clamped to a sane value rather than failing startup — a stdio bridge's config surface must not hard-fail on a typo'd integer. The clamping is total: every numeric setting has a documented floor/fallback, so no value can wedge the server.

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

`LlamaMCP.exe --gen_mcp <client>` prints a ready-made registration snippet for a supported MCP client (`zoo`, `cline`, `roo` — case-insensitive) and exits. The snippet is pretty-printed JSON on **stdout** (nothing else — no banner, no progress lines), with a one-line confirmation on stderr; an unsupported client name is a clear stderr error listing the supported names and exits non-zero. No config file is read or required for this mode.

```powershell
LlamaMCP.exe --gen_mcp cline
```

Paste the stdout JSON into the client's MCP settings (merge it into the existing `mcpServers` object):

| Client | Config file |
|---|---|
| Zoo (`zoocodeorganization.zoo-code`) | `%APPDATA%\Code\User\globalStorage\ZooCodeOrganization.zoo-code\settings\mcp_settings.json` |
| Cline | `%USERPROFILE%\.cline\data\settings\cline_mcp_settings.json` (CLI) or `%APPDATA%\Code\User\globalStorage\saoudrizwan.claude-dev\settings\cline_mcp_settings.json` (VS Code extension) |
| Roo (`rooveterinaryinc.roo-cline`) | `%APPDATA%\Code\User\globalStorage\rooveterinaryinc.roo-cline\settings\mcp_settings.json` |

The snippet's `command` is the running exe's own path, so generate it from the exe you intend to register (`publish\LlamaMCP.exe` for a published install). The snippet seeds `disabled: false` and an allow-list of the three tools (`start`/`result`/`cancel`) where the client's schema supports it (Zoo: `alwaysAllow`, Cline: `autoApprove`); Roo gets the base `command`/`args`/`env` shape only. Add `"args": ["--config", "D:\\custom\\config.json"]` if you want the server to read a config file elsewhere.

<details>
<summary>Manual registration (or for clients not covered by <code>--gen_mcp</code>)</summary>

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

</details>

## Tools

`tools/list` exposes exactly three tools that form one async flow: **`start`** kicks off a background generation, **`result`** checks on it (or blocks until it settles), and **`cancel`** aborts the in-flight generation.

### Flow

1. Call `start` with your prompt. It returns immediately with `{"status": "started", "job_id": "...", "next_action": "..."}` while the generation runs as a background job.
2. Call `result` with that `job_id`:
   - `wait: false` (default) returns an instant snapshot of the current state.
   - `wait: true` blocks until the job completes, is cancelled, or `WaitTimeoutSeconds` elapses.
3. Call `cancel` to abort: with `job_id` cancels that one job; with no arguments cancels every in-flight job (the one-call escape hatch). Any waiting `result(wait=true)` unblocks immediately; repeat cancels are idempotent successes.

Admission is count-based: at most **`MaxJobs`** generations (config setting, default 1) may be in flight at once; a `start` at capacity is rejected with an `isError` busy message naming the configured max and the in-flight `job_id`(s). Settled jobs stay lookup-able for the **64 most recent** — older ones are pruned as new jobs are admitted, and a pruned `job_id` then looks up as unknown exactly like a never-issued one.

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

Cancels through each job's cancellation token: with `job_id` cancels that one job (unknown id → `isError`, mirroring `result`); with no arguments cancels every in-flight job. Returns `{"status": "cancelled", "job_ids": [...]}`; any waiting `result(wait=true)` unblocks immediately, and a repeat cancel of an already-settled job is an idempotent success. With nothing in flight, responds with an `isError` message (*"No generation is currently in flight to cancel."*).

## Shutdown

LlamaMCP shuts down gracefully: when its stdin closes (the MCP client disconnects) or the operator signals it (Ctrl+C / SIGINT, or process termination), the process **drains** in-flight work rather than cancelling it. In-flight request handlers and background generations keep running and the process exits once they settle, bounded by `WaitTimeoutSeconds` so a hung backend cannot wedge shutdown forever. The exit code is `0` on both a clean drain and a bound expiry — the shutdown itself succeeded; any abandoned work was abandoned by operator choice, not failed.

This is the deliberate contract: cancelling a job is the *client's* job (via the `cancel` tool or by closing stdin), not the server's. The server never force-cancels jobs behind the operator's back — see [docs/DESIGN.md](docs/DESIGN.md) for the full rationale.

## Development

- **Contributor documentation** — build & publish, test suite (Unit/Live split), project layout, protocol details: [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md)
- **Design rationale** — why the architecture looks the way it does, open design questions: [docs/DESIGN.md](docs/DESIGN.md)
