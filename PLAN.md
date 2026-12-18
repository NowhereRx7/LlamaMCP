# PLAN — LlamaMCP

Status: **IDLE — no open tasks.** Async 3-tool MCP contract (`start`/`result`/`cancel`) complete (T1–T10); KV-cache-aware prefill reporting complete; last green: build + offline 76/76 (Live not re-run).
- Offline (default, no backend needed): `dotnet test E:\LlamaMCP\LlamaMCP.Tests\LlamaMCP.Tests.csproj --filter "Category!=Live"`
- Live (needs reachable llama-server): `dotnet test E:\LlamaMCP\LlamaMCP.Tests\LlamaMCP.Tests.csproj --filter "Category=Live"` — takes ~3.5 min; the backend is slow to answer, **not hung** when it looks idle.

## How to maintain this file — never prune this section

- Layout: `## Tasks` — one line per task: `- [ ] **[T#] title** -> Ref: ### [T#]`; `## Details` — matching `### [T#] title` spec sections (IDs sequential; titles match across both). Specs reference symbol names, not line numbers — line refs rot as code changes.
- Markers: `[ ]` todo -> `[-]` in progress -> `[x]` done, on both Tasks lines and sub-tasks; at most one `[-]` at a time. More bite-size sub-tasks = less context overflow. A task is done only when all its sub-tasks are `[x]` and build+test pass.
- Workflow: read this file at the start of every task (not casual chat). New work: add its Tasks line + Details spec, then commit and push `PLAN.md` before any code change. One item at a time (resume an existing `[-]` first; else mark the next one `[-]` before editing). Follow its spec strictly; if the spec is wrong/incomplete, update that Details section (commit the doc change) instead of improvising.
- Commits: on `dotnet build` + `dotnet test` passing, mark `[x]` in the same commit that stages the changed files; never commit failing code (the item stays `[-]`). Edit `PLAN.md` with the editor tool (never shell); stage changed files by explicit path (never `git add .`); brief imperative message; push via git MCP tools. Single-run meta tasks need no item — the commit message is the record.
- Cleanup: working queue, not archive — keep ≤ ~150 lines. PLAN.md is an intermediate, temporary working space; the real documentation is code comments + README.md. When a group of related tasks is complete (all `[x]`, green): delete their Tasks lines and Details sections, replacing them with a one-line `## History` entry (what was built + key files/symbols), in the same commit as the group's final `[x]`. Prune the Fixed requirements section once its contract is fully carried by README + code comments. Never prune: this section, the Status/test-commands preamble, Environment & conventions, open task specs, open follow-ups. The durable record is git history + code comments + README.

## Environment & conventions

- Windows, .NET 10 SDK; solution at `E:\LlamaMCP\LlamaMCP.slnx`; repo layout is nested (`LlamaMCP\` app, `LlamaMCP.Tests\` tests).
- Shell is **Windows PowerShell 5.1 (Desktop edition)**, not PowerShell 7: chain commands with `;` (`&&`/`||` throw `ParserError`); `$LASTEXITCODE` is set only by native exes (`dotnet`), not cmdlets, and the harness exit-code field is unreliable; only the final screen of a batch is visible.
- Test stack: xUnit 2.9.3 + Microsoft.NET.Test.Sdk 17.14.1 (test-only); the app keeps **zero third-party runtime NuGet dependencies** (BCL only). Tests split by `[Trait("Category", ...)]`: `Unit` (offline/deterministic) vs `Live` (needs a reachable llama-server; see `LiveServerTests.cs`).
- The Live backend's model is **HUGE and slow**: keep Live payloads minimal (short question, no context, `max_tokens: 64`, thinking off), with exactly one generation-triggering call bounded by a 10-minute guard. Keep any new Live test equally cheap.
- **Always ask before running Live tests** (`ask_question` tool) — they are slow and hit the shared backend; offline tests may run without asking.
- `LlamaMCP/appsettings.json` is **optional** (built-in generic defaults when absent) and **untracked/gitignored** here because it may hold local-network secrets; recreate it from the README sample only for a non-default backend. `ProjectReference` does **not** flow content files, so the test csproj links it explicitly (`Condition="Exists(...)"`).
- Config parsing is plain `System.Text.Json`: `JsonSerializer.Deserialize<ConfigFile>` in `ServerConfig.ReadFile` (case-insensitive; nullable DTO props + `Pick`/constructor clamping supply defaults).
- `README.md` + code comments are the real documentation — keep them in sync with actual behavior. Verbatim requirement prompts are not stored in the repo (no `PROMPT.md` was created).

## Tasks

_None open._

## Details

_None open._

## Open follow-ups (not blocking)

- Re-publish so `E:\LlamaMCP\publish\` matches HEAD (`dotnet publish E:\LlamaMCP\LlamaMCP\LlamaMCP.csproj -c Release -o E:\LlamaMCP\publish --no-self-contained`, per README). Current output is from 12/13 and its `appsettings.json` still lacks `ToolDescription`/`WaitTimeoutSeconds`.
- `E2EProtocolTests.cs` `UnknownMethod_WithId_ReturnsMethodNotFound` indexes `response["error"]!` on a response that may lack the key — harmless today, worth a guard later.
- If a formal design doc (`DESIGN.md`) is ever wanted, rebuild it from git commit messages + previous `PLAN.md` versions. Weigh what it adds over README (which carries many design choices, not always the reasoning) — and there are no GitHub issues/PRs to cite yet.

## History

- **KV-cache-aware prefill progress reporting (DONE)** — `SlotsTracker.cs` extracts `n_prompt_tokens_cache` (`next_token[0]` → root slot, else latched initial `n_past` per `id_task`) into `SlotTelemetry.Cached` via `TryGetCachedCount`/`ResolveCachedTokens`; `McpServer.LogSlotsTelemetryAsync` folds it into the prefill line (`effective = min(total, cached + processed)`, appending `(cached: N)`); coverage in `SlotsTrackerTests.cs` + one E2E test. Offline 76/76.
- **Async 3-tool MCP contract (T1–T10, DONE)** — `tools/list` serves exactly `start`/`result`/`cancel`; `ServerConfig` gained `ToolDescription`/`WaitTimeoutSeconds`; per-job `CancellationTokenSource` on `JobState` plus a cancel signal in the `result` `WhenAny`; README documents the flow. Offline 71/71, Live 3/3 green.
- **Multi-slot `/slots` polling + live telemetry (DONE)** — `SlotsTracker.cs` (T0 baseline diffing, single-slot fast path, `id_task` latching, prompt-distance tiebreak) drives `McpServer.FormatGeneratedLine` → `generated: N tokens (mm:ss[, R.R tok/s])`; coverage in `SlotsTrackerTests.cs` + two E2E telemetry tests.
- **Unit/Live test-suite split + real config loading in tests (DONE)** — `ServerConfig.Load` gained an optional `baseDirectory`; every test class carries `[Trait("Category", ...)]`; Live tests drive the real backend over stdio.
- **Live generation-test stall diagnosis (DONE)** — a background `SlotActivityWatcher` (`TestSupport.cs`) polls `/slots` during generation so a bounded-wait timeout distinguishes slow-but-working from a dead backend.

