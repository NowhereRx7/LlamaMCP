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

xUnit 2.9.3 + Microsoft.NET.Test.Sdk 17.14.1 (test-only); the app itself keeps zero third-party runtime dependencies (BCL only — see `DESIGN.md`). Live tests live in `LiveServerTests.cs`. Tests split by `[Trait("Category", ...)]`:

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
| `Program.cs` | Entry point: wires config, logger, HTTP, stdio loop. |
| `ServerConfig.cs` | JSON-file configuration (`appsettings.json` + CLI override) with generic llama-server defaults. |
| `appsettings.json` | Shipped default settings; copied next to the published exe. |
| `McpServer.cs` | JSON-RPC/MCP protocol handler and all HTTP interaction. |
| `SlotsTracker.cs` | Works out which `/slots` entry serves the current completion (single-slot fast path; multi-slot T0 diffing + `id_task` latching) and computes elapsed time / tokens-per-second telemetry. |
| `ProgressLogger.cs` | Appends timestamped progress lines to the configured `LogPath`. |
| `LlamaMCP.Tests\` | xUnit suite; `[Trait("Category", "Unit")]` offline vs `[Trait("Category", "Live")]` against a real backend. |

## Protocol details

- JSON-RPC 2.0 over stdio, newline-delimited; MCP `protocolVersion: "2024-11-05"`, `serverInfo: { name: "LlamaMCP", version: <app version> }` — the app version is single-sourced from `<Version>` in `LlamaMCP.csproj` (`McpServer.ServerVersion` derives it at runtime; never hardcode a version string).
- Supports `initialize`, `notifications/initialized`, `tools/list`, `tools/call`; unknown methods get `-32601`.
- A startup banner is written to stderr (never pollutes the stdio JSON channel).