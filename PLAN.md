# PLAN — LlamaMCP

Status: **IN PROGRESS — async 3-tool MCP contract (`start`/`result`/`cancel`)** (config groundwork done; McpServer/tests/README remaining). Last verified green state: **47/47 offline tests + 3/3 Live tests passing** (2026-12-14 against the configured Live backend — URL lives in the gitignored `appsettings.json`). **Do NOT trust the green state until the Active TODO below is finished and build+test pass again.**
- Offline (default, no backend needed): `dotnet test E:\LlamaMCP\LlamaMCP.Tests\LlamaMCP.Tests.csproj --filter "Category!=Live"`
- Live (needs reachable llama-server): `dotnet test E:\LlamaMCP\LlamaMCP.Tests\LlamaMCP.Tests.csproj --filter "Category=Live"` — takes ~3.5 min; the backend is slow to answer, **not hung** when it looks idle.

## Environment & conventions

- Windows, .NET 10 SDK; solution at `E:\LlamaMCP\LlamaMCP.slnx`. Repo layout is nested
  (`E:\LlamaMCP\LlamaMCP\`, `E:\LlamaMCP\LlamaMCP.Tests\`) — older checklist paths naming a flat
  root are stale.
- Shell is **Windows PowerShell 5.1 (Desktop edition)**, not PowerShell 7: chain commands with `;`
  (`&&`/`||` throw `ParserError`). `$LASTEXITCODE` is only set by native exes (`git`/`dotnet`), not
  cmdlets; the harness exit-code field is unreliable. Only the final terminal screen of a batch is visible.
- Test stack: xUnit 2.9.3 + Microsoft.NET.Test.Sdk 17.14.1 (test-only). The app project keeps **zero
  third-party runtime NuGet dependencies** (BCL only). Tests are split by `[Trait("Category", ...)]`:
  `Unit` (offline/deterministic) vs `Live` (needs reachable llama-server; see `LiveServerTests.cs`).
- The configured Live backend's model is **HUGE and slow**. Live payloads stay minimal — short question, no context,
  `max_tokens: 64`, thinking off — and the suite contains exactly one generation-triggering call; the
  generation test is bounded by a 10-minute guard. Keep any new Live test equally cheap.
- `LlamaMCP/appsettings.json` is **untracked from git / gitignored** (it will hold local-network
  secrets); recreate from the README sample on a fresh clone. `ProjectReference` does **not** flow
  content files across projects — the test csproj links it explicitly (`Condition="Exists(...)"`).
- `README.md` (`E:\LlamaMCP\README.md`) is the spec source of truth for config behavior; keep in sync.
- **Git pager blocks the command harness**: paged subcommands (`git log`, `git diff`, `git show`, …)
  invoke `less` when output exceeds the terminal window (short output may slip through unpaged — do
  not rely on that). Always pass `--no-pager` or `-c core.pager=cat` for paged subcommands.
  `git status`/`add`/`commit` are fine bare.
- The original prompt/spec text is not saved in the repo — consider adding it (e.g. `PROMPT.md`).

## Fixed requirements — async 3-tool MCP contract (`start` / `result` / `cancel`)

Requirements are fixed: `tools/list` exposes **exactly three tools** — `start(prompt, context?,
enable_thinking?, max_tokens?)`, `result(job_id, wait?)`, `cancel()` — plus config settings
`ToolDescription` (advertised in `tools/list`) and `WaitTimeoutSeconds` (default 900, clamped ≥ 1).
Do NOT collapse into a single tool with an `action` param.

## Tasks

- [ ] **[T7] `cancel()` tool** -> Ref: ### [T7]
- [ ] **[T8] Tests for the new tools and config** -> Ref: ### [T8]
- [ ] **[T9] `README.md`: document the 3-tool flow** -> Ref: ### [T9]
- [ ] **[T10] Build, test, and commit validation** -> Ref: ### [T10]

## Details

> Convention: each `### [T#]` section can and should contain multiple `- [ ]` sub-tasks — the more
> bite-size the better, to avoid context overflows. A task is done only when all its sub-tasks are `[x]`.

### [T7] `cancel()` tool
- [ ] Add a per-job `CancellationTokenSource` to `JobState`; thread a token through
      `CompleteStreamingAsync` (currently takes none).
- [ ] `cancel()` tool: zero args; cancels the in-flight generation through its
      `CancellationTokenSource`; a waiting `result(wait=true)` unblocks immediately.
- [ ] Dispatch the `cancel` tool name in `ExecuteToolCallAsync`; the result `WhenAny`
      gains the cancel signal.

### [T8] Tests for the new tools and config
- [ ] E2E: overlap-rejection test (busy `isError` while a generation is in flight).
- [ ] E2E: early-unblock flow (`start` → `result(wait=false)` → `result(wait=true)`).
- [ ] E2E: cancel test (`cancel()` unblocks a waiting `result(wait=true)`).
- [ ] `ServerConfigTests` for the two new settings (defaults, JSON parsing, clamp).
- [ ] Keep Live tests working (the Live generation test drives
      `HandleLineAsync` — check what params it must now send; keep the "one generation-triggering
      call" constraint).

### [T9] `README.md`: document the 3-tool flow
- [ ] Document the 3-tool flow (`start`/`result`/`cancel`).
- [ ] Document `ToolDescription`/`WaitTimeoutSeconds` config settings.
- [ ] Update the client config sample's `alwaysAllow` from `["consult_deep_reasoner"]` to the new tool names.

### [T10] Build, test, and commit validation
- [ ] `dotnet build` + `dotnet test --filter "Category!=Live"` clean.
- [ ] Re-run the Live suite (`Category=Live`).
- [ ] Commit with a brief imperative message (stage specific files; appsettings.json is gitignored).

### Notes — resolved non-issues (don't re-investigate)

Resolved non-issues (don't re-investigate): no `TryGetBoolean`/`TryGetInt` helpers exist anywhere in
the repo (an earlier note claiming McpServer.cs:426-427 used them was wrong — those lines are the
poller await). Tooling quirk: unbounded `read_files` truncates this 747-line file at ~490 lines for
display; ranged reads (`start_line`/`end_line`) return true content — use ranges for big files.

## Open follow-ups (not blocking)
- Confirm `E:\LlamaMCP\publish\` reflects the final build
  (`dotnet publish E:\LlamaMCP\LlamaMCP\LlamaMCP.csproj -c Release -o E:\LlamaMCP\publish --no-self-contained`
  per README) and that `publish\appsettings.json` exists next to the exe.
- `E2EProtocolTests.cs` `UnknownMethod_WithId_ReturnsMethodNotFound` has a latent null-deref pattern
  (`response["error"]!` on a response that may lack the key) — harmless today, worth a guard later.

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

