# DEVELOPMENT — LlamaMCP

Contributor documentation: build, test, project layout, protocol details. User-facing documentation (configuration, tools, MCP registration) is [`README.md`](../README.md) at the repo root; design rationale and open design questions live in [`DESIGN.md`](DESIGN.md). All documented paths are repo-root-relative — run commands from your clone.

## Environment

- Platform: Windows, .NET 10 SDK; solution `LlamaMCP.slnx` at the repo root; nested layout (`LlamaMCP\` app, `LlamaMCP.Tests\` tests). All documented paths/commands are repo-root-relative — run them from the clone root.
- Shell is **Windows PowerShell 5.1 (Desktop edition)**, not PowerShell 7: chain commands with `;` (`&&`/`||` throw `ParserError`); `$LASTEXITCODE` is set only by native exes (`dotnet`), not cmdlets, and the harness exit-code field is unreliable; only the final screen of a batch is visible.

## Build & publish

```powershell
# Build
dotnet build LlamaMCP\LlamaMCP.csproj -c Release

# Publish (framework-dependent, single location)
dotnet publish LlamaMCP\LlamaMCP.csproj -c Release -o publish --no-self-contained
```

The published executable is `publish\LlamaMCP.exe`. Publish-adjacent outputs (`publish/`, `bin/`, `obj/`, `appsettings.json`) are gitignored — publishing never affects tracked files.

## Test suite

xUnit 2.9.3 + Microsoft.NET.Test.Sdk 17.14.1 (test-only); the app itself keeps zero third-party runtime dependencies (BCL only — see `DESIGN.md`). Tests split by concern: `ProtocolSurfaceTests.cs` (JSON-RPC/MCP protocol surface), `JobLifecycleTests.cs` (start/result/cancel async contract + /slots telemetry), `ObservabilityTests.cs` (request tracer: stderr trace lines, stdout purity), `InputBoundsTests.cs` (request-line and argument bounds), `LiveServerTests.cs` (against a real backend). Tests split by `[Trait("Category", ...)]`:

- **Unit** (offline, deterministic — no backend needed):

  ```powershell
  dotnet test LlamaMCP.Tests\LlamaMCP.Tests.csproj --filter "Category!=Live"
  ```

- **Live** (needs a reachable llama-server; ~3.5 min — the backend is slow to answer, **not hung** when it looks idle):

  ```powershell
  dotnet test LlamaMCP.Tests\LlamaMCP.Tests.csproj --filter "Category=Live"
  ```

Live-backend constraints (see `DESIGN.md` § Testing strategy): keep Live payloads minimal (short question, no context, `max_tokens: 64`, thinking off), with exactly one generation-triggering call bounded by a 10-minute guard — and keep any new Live test equally cheap. `TestSupport.cs`'s `SlotActivityWatcher` polls `/slots` during generation so a bounded-wait timeout distinguishes slow-but-working from a dead backend.

## Project layout

| File | Role |
|---|---|
| `Program.cs` | Entry point: wires config, logger, HTTP, concurrent stdio loop (each request line is dispatched as its own task). Shutdown is drain-not-cancel: Ctrl+C (`Console.CancelKeyPress`) or process termination (`AppDomain.ProcessExit`) starts a bounded drain of in-flight handlers, bounded by `WaitTimeoutSeconds`; exit 0 either way. |
| `ServerConfig.cs` | JSON-file configuration (`appsettings.json` + CLI override) with generic llama-server defaults. |
| `McpClientSnippet.cs` | `--gen_mcp <client>` snippet generator: pretty-printed `mcpServers` registration JSON per client (Zoo/Cline/Roo), case-insensitive client resolution, unknown-client error. Pure string shaping — no writers, so stdout stays pure. |
| `appsettings.json` | Shipped default settings; copied next to the published exe. |
| `LlamaClient.cs` | Every HTTP interaction with the backend: health pre-check (`GET /health`), `/slots` snapshot + polling `GET`, and the streaming SSE `POST /v1/chat/completions`. One shared instance serves all jobs (HttpClient is thread-safe); the injected handler makes it mockable in tests. |
| `McpServer.cs` | Thin protocol dispatch: MCP method routing, tool name → handler, tool argument handling, and the stdout write gate. Delegates envelope construction to `JsonRpc.cs`, tool schemas to `ToolSchemas.cs`, job state to `GenerationJob`/`JobRegistry`. |
| `JsonRpc.cs` | JSON-RPC 2.0 envelope construction: success/error responses, tool-call result wrappers, request-id cloning. Pure node shaping — no dispatch. |
| `ToolSchemas.cs` | The `start`/`result`/`cancel` tool definitions served by `tools/list` (names, descriptions, input schemas). Pure shapes — no dispatch. |
| `GenerationJob.cs` | One background generation: owns its cancellation token, stopwatch, and `/slots` poller; streams the completion and records its terminal status. |
| `JobRegistry.cs` | The id→job map: count-based admission (`MaxJobs`), cancel targeting, and settled-job retention (fixed cap, pruned at admission — see `DESIGN.md`). |
| `SlotsTracker.cs` | Works out which `/slots` entry serves the current completion (single-slot fast path; multi-slot T0 diffing + `id_task` latching) and computes elapsed time / tokens-per-second telemetry. |
| `ProgressLogger.cs` | Appends timestamped progress lines to the configured `LogPath`. |
| `RequestTracer.cs` | Structured request tracer: one timestamped `key=value` line per dispatched request on stderr, correlating the JSON-RPC request id with the tool and job it touched (see `DESIGN.md` § Observability). |
| `LlamaMCP.Tests\` | xUnit suite; `[Trait("Category", "Unit")]` offline vs `[Trait("Category", "Live")]` against a real backend. |
| `LlamaMCP.Tests\ProtocolSurfaceTests.cs` | Offline JSON-RPC/MCP protocol-surface tests: handshake, `tools/list` shapes, transport-level error codes. |
| `LlamaMCP.Tests\JobLifecycleTests.cs` | Offline start/result/cancel job-lifecycle E2E tests, including /slots progress telemetry, driving the real `McpServer` over a mocked transport. |
| `LlamaMCP.Tests\TestSupport.cs` | Shared test helpers: protocol line parsing, wait-for-poll, backend stub builders (streaming/gated SSE, test config), `SlotActivityWatcher`. |
| `LlamaMCP.Tests\LiveServerTests.cs` | Live tests against a real reachable backend. |
| `LlamaMCP.Tests\ServerConfigTests.cs` | Config loading/override tests. |
| `LlamaMCP.Tests\McpClientSnippetTests.cs` | Offline tests for the `--gen_mcp` snippet generator: per-client shape, case-insensitivity, unknown-client error, stdout purity. |
| `LlamaMCP.Tests\ShutdownTests.cs` | Offline tests pinning the drain-not-cancel shutdown contract: an in-flight job settles on its own terms (no force-cancel) and a blocking result wait unblocks on job settlement. |
| `LlamaMCP.Tests\SlotsTrackerTests.cs` | Slot attribution/telemetry tests. |
| `LlamaMCP.Tests\ObservabilityTests.cs` | Offline tests for the structured request tracer: request-id↔job-id correlation lines on stderr, stdout purity. |
| `LlamaMCP.Tests\InputBoundsTests.cs` | Offline tests for the input bounds: over-cap request line → `-32000`, over-cap `prompt`/`context` → `isError` tool result without admitting a job. |

## Protocol details

- JSON-RPC 2.0 over stdio, newline-delimited; MCP `serverInfo: { name: "LlamaMCP", version: <app version> }` — the app version is single-sourced from `<Version>` in `LlamaMCP.csproj` (`McpServer.ServerVersion` derives it at runtime; never hardcode a version string).
- Protocol version negotiation: `initialize` echoes the client's requested `protocolVersion` when it is one of `McpServer.SupportedProtocolVersions` (`2024-11-05`, `2025-06-18`), otherwise responds with ours (`McpServer.ProtocolVersion`). The tools subset served here is shape-identical across those eras, so nothing else keys off the negotiated version.
- `notifications/progress` follow the MCP spec shape: `progress` increases per notification; `total` is included only when the client supplied an explicit `max_tokens` (the only true completion bound), otherwise the key is omitted — never a hardcoded 0.
- Request tracing (stderr, one line per request): `[ISO-8601 timestamp] request: method=... req_id=...` for non-tool methods; tool calls append `tool=... job_id=... result=ok|error`. Absent values render as `-`; the request id uses its wire shape so log lines and response envelopes never diverge. Trace lines never touch stdout.
- Supports `initialize`, `notifications/initialized`, `tools/list`, `tools/call`; unknown methods get `-32601`.
- Input bounds (resource protection, `DESIGN.md` § Security & input bounds): request lines are capped at `MaxRequestLineBytes` (config, default 16 MiB) — an over-cap line gets server-defined code `-32000`; `start`'s `prompt`/`context` are capped at `McpServer.MaxArgumentBytes` (8 MiB, const) — an over-cap argument is an `isError` tool result, checked before admission.
- A startup banner is written to stderr (never pollutes the stdio JSON channel).
- LLM-friendly MCP spec index: `https://modelcontextprotocol.io/llms.txt` — fetch it (e.g. via curl) to discover protocol/extension pages before exploring; extensions (e.g. MCP Tasks) are opt-in and client-support-dependent — see `DESIGN.md` § Async job model for why LlamaMCP implements its own start/result/cancel job trio instead.