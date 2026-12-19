# PLAN — LlamaMCP

Status: **7 open tasks (T11–T17):** `DESIGN.md` seed, async-runtime audit + legacy-path cleanup, multiple concurrent jobs (`MaxJobs` end-to-end), self-contained jobs + job registry, `McpServer.cs` decomposition, README sync + final validation. Last green: build + offline 76/76 (Live not re-run).
- Offline (default, no backend needed): `dotnet test LlamaMCP.Tests\LlamaMCP.Tests.csproj --filter "Category!=Live"`
- Live (needs reachable llama-server): `dotnet test LlamaMCP.Tests\LlamaMCP.Tests.csproj --filter "Category=Live"` — takes ~3.5 min; the backend is slow to answer, **not hung** when it looks idle.

## Process — task flow — never prune

Ordered lifecycle, one task at a time — each step gates the next:

1. **Pick** — resume the existing `[-]` task, or mark the next todo `[-]`. New work first gets its Tasks line + Details spec, committed and pushed before any code change.
2. **Version** — bump only when starting a new task (not resuming): `<Version>` in `LlamaMCP.csproj` Y+1 with Z→0; the bump rides on that task's first commit (the spec commit for new work). Unplanned work (no PLAN.md task line) bumps Z+1 on that fix's commit. Resuming an existing `[-]` task bumps nothing — its version started at its pick. The version is a unique monotonic label per task start — the number does not encode the task ID (IDs may restart after a fold); task identity lives in git history. Never bump at completion. No git tags for now; x stays 0 while pre-release.
3. **Work** — implement the Details spec sub-task by sub-task, checking off each `- [ ]` as it lands. Follow the spec strictly; if it is wrong or incomplete, update that Details section (commit the doc change) instead of improvising.
4. **Build** — `dotnet build` green.
5. **Test** — offline suite green (commands in the preamble above); offline tests may run without asking, but **always ask first** (`ask_question`) before running Live tests — slow and hits the shared backend. Never commit failing code — the item stays `[-]`.
6. **Document** — update `README.md` (user-facing: behavior, config, tool contract) and `DESIGN.md` (design considerations, decisions, rationale) as appropriate; record a decision in its DESIGN.md section when the task makes it, not in a final batch pass. A task is `[x]` only when its docs are updated as appropriate.
7. **Commit** — mark `[x]` on the Tasks line and all its sub-tasks in the same commit that stages the changed files; brief imperative message; push. Single-run meta tasks need no item — the commit message is the record.
8. **Publish?** — after commit+push: ask (`ask_question`, like the Live-test gate) whether to refresh `publish\` (`dotnet publish` per README) so it matches HEAD. All publish-adjacent outputs (`publish/`, `bin/`, `obj/`, `appsettings.json`) are gitignored — publishing never affects tracked files.

Re-read checkpoints for this section live in `.cline\rules\plan.md` (task start, post-compaction, before `[x]`, group folding).

## PLAN.md rules — never prune

- Layout: `## Tasks` — one line per task: `- [ ] **[T#] title**`; `## Details` — matching `### [T#] title` spec sections, each a list of `- [ ]` sub-task checkboxes (unmarked prose lines carry requirement/context). Every task ALWAYS has a Details section; the ID is the sole link between a Tasks line and its spec (no `###`/anchor syntax on Tasks lines — titles can be renamed, IDs are stable). IDs sequential; titles match across both. Tasks name end-to-end capabilities (observable behavior), not layers — a task owns its config + enforcement + tests; sub-tasks are the individual implementation items. Specs reference symbol names, not line numbers — line refs rot as code changes.
- Markers: `[ ]` todo -> `[-]` in progress -> `[x]` done, on both Tasks lines and sub-tasks; at most one `[-]` at a time. More bite-size sub-tasks = less context overflow. A task is done only when all its sub-tasks are `[x]` and build+test pass.
- Cleanup: working queue, not archive — keep ≤ ~150 lines. PLAN.md is an intermediate, temporary working space; the real documentation is code comments + README.md + DESIGN.md. When a group of related tasks is complete (all `[x]`, green): delete their Tasks lines and Details sections, replacing them with a one-line `## History` entry (what was built + key files/symbols), in the same commit as the group's final `[x]`. Prune the Fixed requirements section once its contract is fully carried by README + code comments. Never prune: both permanent sections above, the Status/test-commands preamble, Environment & conventions, open task specs, open follow-ups. The durable record is git history + code comments + README.
- Editing discipline: edit `PLAN.md` with the editor tool (never shell); stage changed files by explicit path (never `git add .`).

## Environment & conventions

- Windows, .NET 10 SDK; solution `LlamaMCP.slnx` at the repo root; layout is nested (`LlamaMCP\` app, `LlamaMCP.Tests\` tests). All doc paths/commands are repo-root-relative — run them from the clone root.
- App version is single-sourced in `<Version>` (`LlamaMCP.csproj`); `McpServer.ServerVersion` derives it from assembly metadata — never hardcode a version string in code or docs.
- Shell is **Windows PowerShell 5.1 (Desktop edition)**, not PowerShell 7: chain commands with `;` (`&&`/`||` throw `ParserError`); `$LASTEXITCODE` is set only by native exes (`dotnet`), not cmdlets, and the harness exit-code field is unreliable; only the final screen of a batch is visible.
- Test stack: xUnit 2.9.3 + Microsoft.NET.Test.Sdk 17.14.1 (test-only); the app keeps **zero third-party runtime NuGet dependencies** (BCL only). Tests split by `[Trait("Category", ...)]`: `Unit` (offline/deterministic) vs `Live` (needs a reachable llama-server; see `LiveServerTests.cs`).
- The Live backend's model is **HUGE and slow**: keep Live payloads minimal (short question, no context, `max_tokens: 64`, thinking off), with exactly one generation-triggering call bounded by a 10-minute guard. Keep any new Live test equally cheap.
- `LlamaMCP/appsettings.json` is **optional** (built-in generic defaults when absent) and **untracked/gitignored** here because it may hold local-network secrets; recreate it from the README sample only for a non-default backend. `ProjectReference` does **not** flow content files, so the test csproj links it explicitly (`Condition="Exists(...)"`).
- Config parsing is plain `System.Text.Json`: `JsonSerializer.Deserialize<ConfigFile>` in `ServerConfig.ReadFile` (case-insensitive; nullable DTO props + `Pick`/constructor clamping supply defaults).
- `README.md` + `DESIGN.md` + code comments are the real documentation — keep them in sync with actual behavior. Verbatim requirement prompts are not stored in the repo (no `PROMPT.md` was created).

## Tasks

- [ ] **[T11] `DESIGN.md` seed**
- [ ] **[T12] Async-feedback audit + legacy tool path**
- [ ] **[T13] Multiple concurrent jobs (`MaxJobs`)**
- [ ] **[T14] Self-contained `GenerationJob` + `LlamaClient`**
- [ ] **[T15] Job registry: cancel semantics, concurrent dispatch, retention**
- [ ] **[T16] `McpServer.cs` decomposition**
- [ ] **[T17] README sync + final validation**

## Details

### [T11] `DESIGN.md` seed
Requirement 5 (design documentation): design considerations that fit neither README (user/developer audience) nor PLAN.md (temporary). Created first so later tasks append decisions as they go — no backtracking reconstruction at the end.
- [ ] Create `DESIGN.md` at the repo root: initial design considerations rebuilt from git commit messages + folded History entries (async 3-tool contract, multi-slot `/slots` telemetry, KV-cache-aware prefill, unit/Live split, per-job cancel via `WhenAny`, etc.).
- [ ] Give it sections for the decisions T12–T16 will record: feedback-path audit + legacy tool removal (T12), admission/`MaxJobs` semantics (T13), job/HTTP layering (T14), cancel contract + retention (T15), `McpServer.cs` decomposition (T16); note telemetry attribution under concurrency (T12/T15). Each task fills its section when it decides.
- [ ] Add a brief README pointer to `DESIGN.md` (per-task documentation rule; T17 verifies consistency).

### [T12] Async-feedback audit + legacy tool path
Requirement 3: jobs are async — each begins with `start` and ends with `result` or `cancel` — so continuous feedback may be unnecessary; verify the runtime was fully refactored for that job model. Sequenced before the implementation tasks: removal decisions feed the registry (T15), extraction (T14), and `MaxJobs` (T13) work.
- [ ] Audit each continuous-feedback path, decide remove vs keep (record decisions in DESIGN.md): MCP `notifications/progress` (`EmitProgressAsync` + `_meta.progressToken` plumbing), per-chunk `status.log` lines in the SSE loop, /slots poller log lines.
- [ ] Legacy sync `consult_deep_reasoner` path (`ToolName` const, branch in `ExecuteToolCallAsync`): remove, or keep as an alias routed through the registry? `TestSupport.MakeToolsCall` defaults to it — if removed, flip the default to `start`.
- [ ] Check for leftover single-job assumptions: README's "Only one generation is in flight at a time"; `SlotsTracker` slot attribution when N concurrent jobs share a multi-slot backend (cross-attribution risk → DESIGN.md note). Concurrency-dependent items can only be fully verified once concurrent jobs exist (T15) — decide the baseline here, re-verify then.

### [T13] Multiple concurrent jobs (`MaxJobs`)
Requirement 2: configurable concurrent-job limit — end-to-end: config knob, enforcement, tests. Default 1 preserves today's behavior.
- [ ] `ServerConfig`: add `public const int DefaultMaxJobs = 1`; ctor gains `int maxJobs = DefaultMaxJobs` clamped to ≥ 1 (same pattern as `WaitTimeoutSeconds`); expose `MaxJobs`.
- [ ] `ConfigFile` DTO gains `int? MaxJobs` (JSON key `max_jobs`, case-insensitive matching already in place); `Load` wires `file.MaxJobs ?? DefaultMaxJobs`.
- [ ] `McpServer` enforcement: replace the single-in-flight guard with count-based admission — reject `start` when existing non-terminal jobs ≥ `MaxJobs`; update `BusyMessageFormat` to mention the max. No "queued" status exists yet; count whatever is non-terminal. (T15 moves this check into `JobRegistry` on extraction.)
- [ ] `ServerConfigTests`: absent → 1; explicit honored; 0/negative → clamped to 1.
- [ ] E2E test: MaxJobs=2 accepts two concurrent starts, rejects the third.

### [T14] Self-contained `GenerationJob` + `LlamaClient`
Requirement: one job owns ALL of its llama-server communications, monitoring, status, and result.
- [ ] New file `LlamaClient.cs`: every HTTP interaction — health pre-check, /slots T0 snapshot + polling GET, /v1/chat/completions SSE streaming. Shared instance (HttpClient is thread-safe); per-request timeouts via CancellationToken as today.
- [ ] New file `GenerationJob.cs`: one job = id, status ("running" → "completed"/"failed"/"cancelled"), output/error, per-job `CancelCts`, its `SlotsTracker` + T0, its /slots poll loop, its stopwatch/elapsed, its SSE completion call, and the result-snapshot payload logic (from `TakeResultSnapshot`).
- [ ] Moves out of `McpServer.cs`: `JobState`, `RunGenerationJobAsync`, `CreateSlotsTrackerAsync`, `PollSlotsAsync`, `CompleteStreamingAsync`, `ExtractChunkContent`, `EmitProgressAsync`. `McpServer` keeps protocol dispatch + the stdout gate.
- [ ] No behavior change at default config; existing offline tests stay green.

### [T15] Job registry: cancel semantics, concurrent dispatch, retention
- [ ] New file `JobRegistry.cs`: id→job map; move job lifecycle + T13's admission check into it so `McpServer` delegates (no behavior change).
- [ ] `cancel` gains an optional `job_id` argument (schema + `HandleCancelAsync`): present → cancel that job (unknown id → error, mirroring `result`); omitted → cancel ALL non-terminal jobs (user decision); `NoInFlightMessage` only when nothing is non-terminal. `result` unchanged (already per-id).
- [ ] Concurrent dispatch: `Program.cs`'s sequential `HandleLineAsync` loop blocks everything during `result(wait=true)` — cancel/start can't be served while a client blocks. Dispatch each `tools/call` as its own task (stdout already gated by `_stdoutGate`). This is the "runtime not fully refactored for async" item.
- [ ] Completed-job retention: `_jobs` grows unbounded; add simple pruning of terminal jobs (cap or TTL — record the choice in DESIGN.md).
- [ ] E2E tests: `cancel(job_id)` hits one job; `cancel()` cancels all; `wait=true` unblocks when cancel arrives via a concurrent request. (MaxJobs admission E2E lives in T13.)

### [T16] `McpServer.cs` decomposition
- [ ] After T11–T15, `McpServer.cs` (~960 lines) still mixes protocol plumbing, tool schemas, and dispatch. Extract: JSON-RPC envelopes (`Response`/`ErrorResponse`/`CloneId`/`ToolResult`, `WriteAsync` gate) and tool inputSchema builders (`StartTool`/`ResultTool`/`CancelTool`) into new files (e.g., `JsonRpc.cs`, `ToolSchemas.cs`).
- [ ] New classes go in new files per convention; `McpServer` keeps thin dispatch (method routing + tool name → handler).
- [ ] No protocol/behavior change; offline suite green.

### [T17] README sync + final validation
- [ ] Documentation consistency pass: verify README covers `max_jobs`, cancel's optional `job_id`, multi-job behavior replacing "Only one generation is in flight", feedback-path changes; verify DESIGN.md sections are filled (each task updates both as it goes — fill any gaps).
- [ ] Final validation: `dotnet build` + offline tests; ask before Live tests.

## Open follow-ups (not blocking)

- Re-publish so `publish\` matches HEAD (`dotnet publish LlamaMCP\LlamaMCP.csproj -c Release -o publish --no-self-contained`, per README). Current output is from 12/13 and its `appsettings.json` still lacks `ToolDescription`/`WaitTimeoutSeconds`.
- `E2EProtocolTests.cs` `UnknownMethod_WithId_ReturnsMethodNotFound` indexes `response["error"]!` on a response that may lack the key — harmless today, worth a guard later.

## History

- **KV-cache-aware prefill progress reporting (DONE)** — `SlotsTracker.cs` extracts `n_prompt_tokens_cache` (`next_token[0]` → root slot, else latched initial `n_past` per `id_task`) into `SlotTelemetry.Cached` via `TryGetCachedCount`/`ResolveCachedTokens`; `McpServer.LogSlotsTelemetryAsync` folds it into the prefill line (`effective = min(total, cached + processed)`, appending `(cached: N)`); coverage in `SlotsTrackerTests.cs` + one E2E test. Offline 76/76.
- **Async 3-tool MCP contract (T1–T10, DONE)** — `tools/list` serves exactly `start`/`result`/`cancel`; `ServerConfig` gained `ToolDescription`/`WaitTimeoutSeconds`; per-job `CancellationTokenSource` on `JobState` plus a cancel signal in the `result` `WhenAny`; README documents the flow. Offline 71/71, Live 3/3 green.
- **Multi-slot `/slots` polling + live telemetry (DONE)** — `SlotsTracker.cs` (T0 baseline diffing, single-slot fast path, `id_task` latching, prompt-distance tiebreak) drives `McpServer.FormatGeneratedLine` → `generated: N tokens (mm:ss[, R.R tok/s])`; coverage in `SlotsTrackerTests.cs` + two E2E telemetry tests.
- **Unit/Live test-suite split + real config loading in tests (DONE)** — `ServerConfig.Load` gained an optional `baseDirectory`; every test class carries `[Trait("Category", ...)]`; Live tests drive the real backend over stdio.
- **Live generation-test stall diagnosis (DONE)** — a background `SlotActivityWatcher` (`TestSupport.cs`) polls `/slots` during generation so a bounded-wait timeout distinguishes slow-but-working from a dead backend.

