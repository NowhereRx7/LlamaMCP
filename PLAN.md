# PLAN — LlamaMCP

Status: **IN PROGRESS — async 3-tool MCP contract (`start`/`result`/`cancel`)**. Do NOT trust any green state until the open tasks below pass build+test.
- Offline (default, no backend needed): `dotnet test E:\LlamaMCP\LlamaMCP.Tests\LlamaMCP.Tests.csproj --filter "Category!=Live"`
- Live (needs reachable llama-server): `dotnet test E:\LlamaMCP\LlamaMCP.Tests\LlamaMCP.Tests.csproj --filter "Category=Live"` — takes ~3.5 min; the backend is slow to answer, **not hung** when it looks idle.

## How to maintain this file — never prune this section

- Layout: `## Tasks` — one line per task: `- [ ] **[T#] title** -> Ref: ### [T#]`; `## Details` — matching `### [T#] title` spec sections (IDs sequential; titles match across both). Specs reference symbol names, not line numbers — line refs rot as code changes.
- Markers: `[ ]` todo -> `[-]` in progress -> `[x]` done, on both Tasks lines and sub-tasks; at most one `[-]` at a time. More bite-size sub-tasks = less context overflow. A task is done only when all its sub-tasks are `[x]` and build+test pass.
- Workflow: read this file at the start of every task (not casual chat). New work: add its Tasks line + Details spec, then commit and push `PLAN.md` before any code change. One item at a time (resume an existing `[-]` first; else mark the next one `[-]` before editing). Follow its spec strictly; if the spec is wrong/incomplete, update that Details section (commit the doc change) instead of improvising.
- Commits: on `dotnet build` + `dotnet test` passing, mark `[x]` in the same commit that stages the changed files; never commit failing code (the item stays `[-]`). Edit `PLAN.md` with the editor tool (never shell); stage changed files by explicit path (never `git add .`); brief imperative message; push via git MCP tools. Single-run meta tasks need no item — the commit message is the record.
- Cleanup: working queue, not archive — keep ≤ ~150 lines. PLAN.md is an intermediate, temporary working space; the real documentation is code comments + README.md. When a group of related tasks is complete (all `[x]`, green): delete their Tasks lines and Details sections, replacing them with a one-line `## History` entry (what was built + key files/symbols), in the same commit as the group's final `[x]`. Prune the Fixed requirements section once its contract is fully carried by README + code comments. Never prune: this section, the Status/test-commands preamble, Environment & conventions, open task specs, open follow-ups. The durable record is git history + code comments + README.

## Environment & conventions

- Windows, .NET 10 SDK; solution at `E:\LlamaMCP\LlamaMCP.slnx`. Repo layout is nested
  (`E:\LlamaMCP\LlamaMCP\`, `E:\LlamaMCP\LlamaMCP.Tests\`) — older checklist paths naming a flat
  root are stale.
- Shell is **Windows PowerShell 5.1 (Desktop edition)**, not PowerShell 7: chain commands with `;`
  (`&&`/`||` throw `ParserError`). `$LASTEXITCODE` is only set by native exes (`dotnet`), not
  cmdlets; the harness exit-code field is unreliable. Only the final terminal screen of a batch is visible.
- Unbounded `read_files` is capped (~2000 lines / ~47k chars per read); use ranged reads
  (`start_line`/`end_line`) for larger files.
- Test stack: xUnit 2.9.3 + Microsoft.NET.Test.Sdk 17.14.1 (test-only). The app project keeps **zero
  third-party runtime NuGet dependencies** (BCL only). Tests are split by `[Trait("Category", ...)]`:
  `Unit` (offline/deterministic) vs `Live` (needs reachable llama-server; see `LiveServerTests.cs`).
- The configured Live backend's model is **HUGE and slow**. Live payloads stay minimal — short question, no context,
  `max_tokens: 64`, thinking off — and the suite contains exactly one generation-triggering call; the
  generation test is bounded by a 10-minute guard. Keep any new Live test equally cheap.
- **Always ask before running Live tests** (use the `ask_question` tool) — they are slow and hit the
  shared backend; offline tests may run without asking.
- `LlamaMCP/appsettings.json` is **optional** — the app starts on built-in generic defaults when the
  file is absent — and is **untracked/gitignored** here because it may hold local-network secrets;
  recreate from the README sample only when a non-default backend is needed. `ProjectReference` does **not** flow
  content files across projects — the test csproj links it explicitly (`Condition="Exists(...)"`).
- Config JSON parsing is plain `System.Text.Json`: `JsonSerializer.Deserialize<ConfigFile>` in `ServerConfig.ReadFile` (case-insensitive; nullable DTO props + `Pick`/constructor clamping supply defaults). There are **no `TryGetBoolean`/`TryGetInt` helpers** anywhere in the repo — resolved non-issue, don't go looking for them.
- `README.md` (`E:\LlamaMCP\README.md`) together with code comments is the real documentation; PLAN.md is an intermediate, temporary working space until everything is in sync. Keep it in sync with actual behavior (synced to the async 3-tool contract as of T9).
- Requirements take shape in PLAN.md while work is in progress (Fixed requirements + open task Details sections), then get pruned away once README + code comments carry them — PLAN.md stays a lean tasks & details checklist, not an archive. Its git history preserves the evolution across the project's several requirements prompts; verbatim prompt text is not saved in the repo, and a separate PROMPT.md/requirements doc was deliberately declined.

## Fixed requirements — async 3-tool MCP contract (`start` / `result` / `cancel`)

Requirements are fixed: `tools/list` exposes **exactly three tools** — `start(prompt, context?,
enable_thinking?, max_tokens?)`, `result(job_id, wait?)`, `cancel()` — plus config settings
`ToolDescription` (advertised in `tools/list`) and `WaitTimeoutSeconds` (default 900, clamped ≥ 1).
Do NOT collapse into a single tool with an `action` param.

## Tasks

- [x] **[T7] `cancel()` tool** -> Ref: ### [T7]
- [x] **[T8] Tests for the new tools and config** -> Ref: ### [T8]
- [x] **[T9] `README.md`: document the 3-tool flow** -> Ref: ### [T9]
- [x] **[T10] Build, test, and commit validation** -> Ref: ### [T10]

## Details

> Convention: each `### [T#]` section can and should contain multiple `- [ ]` sub-tasks — the more
> bite-size the better, to avoid context overflows. A task is done only when all its sub-tasks are `[x]`.

### [T7] `cancel()` tool
- [x] Add a per-job `CancellationTokenSource` to `JobState`; thread a token through
      `CompleteStreamingAsync` (currently takes none).
- [x] `cancel()` tool: zero args; cancels the in-flight generation through its
      `CancellationTokenSource`; a waiting `result(wait=true)` unblocks immediately.
- [x] Dispatch the `cancel` tool name in `ExecuteToolCallAsync`; the result `WhenAny`
      gains the cancel signal.

### [T8] Tests for the new tools and config
- [x] E2E: overlap-rejection test (busy `isError` while a generation is in flight) — covered by the pre-existing `Start_WhileJobInFlight_RejectsDuplicateWithBusyMessage`.
- [x] E2E: early-unblock flow (`start` → `result(wait=false)` → `result(wait=true)`) — `Result_EarlyUnblockFlow_WaitFalseSnapshotsThenWaitTrueBlocks`.
- [x] E2E: cancel test (`cancel()` unblocks a waiting `result(wait=true)`) — `Cancel_UnblocksWaitingResult_ReportsCancelled` + `Cancel_WithNoInFlightJob_ReturnsIsErrorWithoutBackendCall`.
- [x] `ServerConfigTests` for the two new settings (defaults, JSON parsing, clamp, trim/blank fallback).
- [x] Keep Live tests working (the Live generation test drives
      `HandleLineAsync` — check what params it must now send; keep the "one generation-triggering
      call" constraint). — rewritten to the `start` → `result(wait=true)` contract; offline green,
      Live run deferred to T10 (user decision).

### [T9] `README.md`: document the 3-tool flow
- [x] Document the 3-tool flow (`start`/`result`/`cancel`).
- [x] Document `ToolDescription`/`WaitTimeoutSeconds` config settings.
- [x] Update the client config sample's `alwaysAllow` from `["consult_deep_reasoner"]` to the new tool names.

### [T10] Build, test, and commit validation
- [x] `dotnet build` + `dotnet test --filter "Category!=Live"` clean — build succeeded; offline suite 71/71 green.
- [x] Re-run the Live suite (`Category=Live`) — 3/3 green (~62s).
- [x] Commit with a brief imperative message (stage specific files; appsettings.json is gitignored).

## Open follow-ups (not blocking)
- Confirm `E:\LlamaMCP\publish\` reflects the final build
  (`dotnet publish E:\LlamaMCP\LlamaMCP\LlamaMCP.csproj -c Release -o E:\LlamaMCP\publish --no-self-contained`
  per README) and that `publish\appsettings.json` exists next to the exe.
- `E2EProtocolTests.cs` `UnknownMethod_WithId_ReturnsMethodNotFound` has a latent null-deref pattern
  (`response["error"]!` on a response that may lack the key) — harmless today, worth a guard later.
- If a formal design document (e.g. `DESIGN.md`) is ever wanted: recreate from git commit messages +
  previous `PLAN.md` versions. Notes for the necessity discussion: there are no GitHub issues/PRs to
  cite in commits yet — that only changes with easy agent-side issue/PR access and/or the project going
  public, at which point issues/PRs may partly supplant a design doc; and README already carries many
  design choices, though not always the decisions behind them (some were just choices) — weigh what a
  design doc would add on top of that before writing one.

## History (completed work — pruned 2026-12-15)

### Async 3-tool MCP contract — config, tool shape, `start`, `result` (T1–T6, DONE)
`ServerConfig` gained `ToolDescription`/`WaitTimeoutSeconds` (+ `appsettings.json` entries);
`SlotsTracker` exposes prefill progress (`PrefillProcessed`/`PrefillTotal`); `McpServer` serves
exactly three tools with async `start` (3s health pre-check, single in-flight-job guard) and
`result(job_id, wait)` (`Task.WhenAny` timeout, live→frozen telemetry via `FormatGeneratedLine`).
Offline suite green at completion (56/56). Detailed design notes pruned — read `McpServer.cs` and git history.

### Multi-slot `/slots` progress polling + live telemetry (DONE)
Implemented via new `LlamaMCP/SlotsTracker.cs` (internal, BCL-only): T0 baseline diffing,
single-slot fast path, multi-slot latching by exact `id_task` (fallback to slot `id`),
prompt-distance tiebreak, thread-safe `DecodedCount`/`TokensPerSecond`, malformed-body
tolerance. `McpServer` grew a settable `SlotsPollInterval`, a stopwatch, and the centralized
`FormatGeneratedLine` → `generated: N tokens (mm:ss[, R.R tok/s])` used by both the poller
and the SSE chunk loop. Coverage: `LlamaMCP.Tests/SlotsTrackerTests.cs` + two E2E telemetry
tests in `E2EProtocolTests.cs`. The detailed original design doc was pruned — the
implementation is complete; read `SlotsTracker.cs` and git history.

### Unit/Live test-suite split + real config loading in tests (DONE)
`ServerConfig.Load` gained an optional `baseDirectory` parameter; the test csproj links the app's
gitignored `appsettings.json` into test output (`ProjectReference` does not flow content files
across projects); every test class carries `[Trait("Category", ...)]`; `LiveFactAttribute.cs`
deleted. Live tests exercise the real backend end-to-end over stdio.

### Live generation-test stall diagnosis (DONE)
A background `SlotActivityWatcher` (`LlamaMCP.Tests/TestSupport.cs`) polls GET `{BaseUrl}/slots`
during generation; a bounded-wait timeout failure includes a diagnosis, so slow-but-working is
distinguishable from a dead backend.

