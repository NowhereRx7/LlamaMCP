# PLAN — LlamaMCP

Status: **7 open tasks (T11–T17):** `DESIGN.md` seed, async-runtime audit + legacy-path cleanup, multiple concurrent jobs (`MaxJobs` end-to-end), self-contained jobs + job registry, `McpServer.cs` decomposition, README sync + final validation. Last green: build + offline 76/76 (Live not re-run).
- Offline (default, no backend needed): `dotnet test E:\LlamaMCP\LlamaMCP.Tests\LlamaMCP.Tests.csproj --filter "Category!=Live"`
- Live (needs reachable llama-server): `dotnet test E:\LlamaMCP\LlamaMCP.Tests\LlamaMCP.Tests.csproj --filter "Category=Live"` — takes ~3.5 min; the backend is slow to answer, **not hung** when it looks idle.

## How to maintain this file — never prune this section

- Layout: `## Tasks` — one line per task: `- [ ] **[T#] title**`; `## Details` — matching `### [T#] title` spec sections, each a list of `- [ ]` sub-task checkboxes (unmarked prose lines carry requirement/context). Every task ALWAYS has a Details section; the ID is the sole link between a Tasks line and its spec (no `###`/anchor syntax on Tasks lines — titles can be renamed, IDs are stable). IDs sequential; titles match across both. Tasks name end-to-end capabilities (observable behavior), not layers — a task owns its config + enforcement + tests; sub-tasks are the individual implementation items. Specs reference symbol names, not line numbers — line refs rot as code changes.
- Markers: `[ ]` todo -> `[-]` in progress -> `[x]` done, on both Tasks lines and sub-tasks; at most one `[-]` at a time. More bite-size sub-tasks = less context overflow. A task is done only when all its sub-tasks are `[x]` and build+test pass.
- Workflow: read this file at the start of every task (not casual chat). New work: add its Tasks line + Details spec, then commit and push `PLAN.md` before any code change. One item at a time (resume an existing `[-]` first; else mark the next one `[-]` before editing). Follow its spec strictly; if the spec is wrong/incomplete, update that Details section (commit the doc change) instead of improvising.
- Commits: on `dotnet build` + `dotnet test` passing, mark `[x]` in the same commit that stages the changed files; never commit failing code (the item stays `[-]`). Edit `PLAN.md` with the editor tool (never shell); stage changed files by explicit path (never `git add .`); brief imperative message; push via git MCP tools. Single-run meta tasks need no item — the commit message is the record.
- Documentation: each task should update `README.md` (user-facing: behavior, config, tool contract) and `DESIGN.md` (design considerations, decisions, rationale) as appropriate — a process step like build/test/commit, not per-task checklist items: record decisions in the relevant section when the task makes them, not in a final batch pass; a task is `[x]` only when its docs are updated as appropriate. `DESIGN.md` is seeded as T11; T17 is a consistency-verification pass, not a writing pass.
- Cleanup: working queue, not archive — keep ≤ ~150 lines. PLAN.md is an intermediate, temporary working space; the real documentation is code comments + README.md + DESIGN.md. When a group of related tasks is complete (all `[x]`, green): delete their Tasks lines and Details sections, replacing them with a one-line `## History` entry (what was built + key files/symbols), in the same commit as the group's final `[x]`. Prune the Fixed requirements section once its contract is fully carried by README + code comments. Never prune: this section, the Status/test-commands preamble, Environment & conventions, open task specs, open follow-ups. The durable record is git history + code comments + README.

## Environment & conventions

- Windows, .NET 10 SDK; solution at `E:\LlamaMCP\LlamaMCP.slnx`; repo layout is nested (`LlamaMCP\` app, `LlamaMCP.Tests\` tests).
- Shell is **Windows PowerShell 5.1 (Desktop edition)**, not PowerShell 7: chain commands with `;` (`&&`/`||` throw `ParserError`); `$LASTEXITCODE` is set only by native exes (`dotnet`), not cmdlets, and the harness exit-code field is unreliable; only the final screen of a batch is visible.
- Test stack: xUnit 2.9.3 + Microsoft.NET.Test.Sdk 17.14.1 (test-only); the app keeps **zero third-party runtime NuGet dependencies** (BCL only). Tests split by `[Trait("Category", ...)]`: `Unit` (offline/deterministic) vs `Live` (needs a reachable llama-server; see `LiveServerTests.cs`).
- The Live backend's model is **HUGE and slow**: keep Live payloads minimal (short question, no context, `max_tokens: 64`, thinking off), with exactly one generation-triggering call bounded by a 10-minute guard. Keep any new Live test equally cheap.
- **Always ask before running Live tests** (`ask_question` tool) — they are slow and hit the shared backend; offline tests may run without asking.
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

- Re-publish so `E:\LlamaMCP\publish\` matches HEAD (`dotnet publish E:\LlamaMCP\LlamaMCP\LlamaMCP.csproj -c Release -o E:\LlamaMCP\publish --no-self-contained`, per README). Current output is from 12/13 and its `appsettings.json` still lacks `ToolDescription`/`WaitTimeoutSeconds`.
- `E2EProtocolTests.cs` `UnknownMethod_WithId_ReturnsMethodNotFound` indexes `response["error"]!` on a response that may lack the key — harmless today, worth a guard later.
- Revisit process rules as a chained task flow (user idea, 12/18): pick task → code (sub-tasks) → build → test → document → commit(+push) as one ordered lifecycle, with explicit re-read checkpoints (task start, post-compaction/long gap, before marking `[x]`). Current bullets are concern-organized, not ordered; consider one "Task flow" bullet subsuming the sequence + checkpoints and referencing Markers/Workflow/Commits/Documentation for detail, keeping structural rules (Layout, Cleanup) separate. Also: embed the "re-read PLAN.md after compaction" rule in the file itself (currently only in session instructions, so it doesn't persist across sessions). Related note (user, 12/18): the maintenance section conflates instructions for maintaining PLAN.md (Layout, Cleanup, marker semantics, file-editing discipline) with project process steps (build/test/commit gates, README/DESIGN documentation, task-completion criteria) — the section title undersells its scope. When revisiting: separate "document rules" from "the process" and decide where process rules live durably, given PLAN.md is a temporary working space (keep both in the never-prune section vs. a separate PROCESS.md vs. fold into README/DESIGN; both halves would need never-prune protection). Caveat: the Workflow rule ("read this file at the start of every task") is what guarantees the process steps get seen — moving them elsewhere requires a matching durable read-instruction.

## History

- **KV-cache-aware prefill progress reporting (DONE)** — `SlotsTracker.cs` extracts `n_prompt_tokens_cache` (`next_token[0]` → root slot, else latched initial `n_past` per `id_task`) into `SlotTelemetry.Cached` via `TryGetCachedCount`/`ResolveCachedTokens`; `McpServer.LogSlotsTelemetryAsync` folds it into the prefill line (`effective = min(total, cached + processed)`, appending `(cached: N)`); coverage in `SlotsTrackerTests.cs` + one E2E test. Offline 76/76.
- **Async 3-tool MCP contract (T1–T10, DONE)** — `tools/list` serves exactly `start`/`result`/`cancel`; `ServerConfig` gained `ToolDescription`/`WaitTimeoutSeconds`; per-job `CancellationTokenSource` on `JobState` plus a cancel signal in the `result` `WhenAny`; README documents the flow. Offline 71/71, Live 3/3 green.
- **Multi-slot `/slots` polling + live telemetry (DONE)** — `SlotsTracker.cs` (T0 baseline diffing, single-slot fast path, `id_task` latching, prompt-distance tiebreak) drives `McpServer.FormatGeneratedLine` → `generated: N tokens (mm:ss[, R.R tok/s])`; coverage in `SlotsTrackerTests.cs` + two E2E telemetry tests.
- **Unit/Live test-suite split + real config loading in tests (DONE)** — `ServerConfig.Load` gained an optional `baseDirectory`; every test class carries `[Trait("Category", ...)]`; Live tests drive the real backend over stdio.
- **Live generation-test stall diagnosis (DONE)** — a background `SlotActivityWatcher` (`TestSupport.cs`) polls `/slots` during generation so a bounded-wait timeout distinguishes slow-but-working from a dead backend.

