# PLAN — LlamaMCP

Status: **0 open tasks.** Queue empty — next work item is a new task line (or the T11–T16 group fold). Last green: build + offline 86/86 + Live 3/3 (0.15.0). The Status line is a working snapshot, not a Process gate — update it when the queue state changes.
- Offline (default, no backend needed): `dotnet test LlamaMCP.Tests\LlamaMCP.Tests.csproj --filter "Category!=Live"`
- Live (needs reachable llama-server): `dotnet test LlamaMCP.Tests\LlamaMCP.Tests.csproj --filter "Category=Live"` — takes ~3.5 min; the backend is slow to answer, **not hung** when it looks idle.

## Process — task flow — never prune

Ordered lifecycle, one task at a time — each step gates the next:

1. **Pick** — resume the existing `[-]` task, or mark the next todo `[-]`. Marking is the task's **first edit**: commit and push PLAN.md alone as a standalone marker commit (nothing else in it — no version bump, no code) before any code change, so upstream sees the task started. Never write code while the task line still reads `[ ]`.
2. **Version** — bump only when starting a new task (not resuming): `<Version>` in `LlamaMCP.csproj` Y+1 with Z→0; the bump rides on that task's first **code** commit (never the pick marker commit). Unplanned work (no PLAN.md task line) bumps Z+1 on that fix's commit. Resuming an existing `[-]` task bumps nothing — its version started at its pick. The version is a unique monotonic label per task start — the number does not encode the task ID (IDs may restart after a fold); task identity lives in git history. Never bump at completion. No git tags for now; x stays 0 while pre-release.
3. **Work** — implement the Details spec sub-task by sub-task: mark each `- [ ]` sub-task `[-]` when you start it and `[x]` when it lands — the at-most-one-`[-]` discipline applies to sub-tasks too, so never batch-mark them at the end. Sub-task marks are working state, not history: each transition is made in the working tree the moment it happens (that working tree is the state post-compaction reads), and check-offs reach git only via the task's step-7 commit. Follow the spec strictly; if it is wrong or incomplete, update that Details section (commit the doc change) instead of improvising.
4. **Build** — `dotnet build` green.
5. **Test** — offline suite green (commands in the preamble above); offline tests may run without asking, but **always ask first** (`ask_question`) before running Live tests — slow and hits the shared backend. Never commit failing code — the item stays `[-]`.
6. **Document** — update `README.md` (user-facing: behavior, config, tool contract) and the docs (`docs/DESIGN.md` — design rationale; `docs/DEVELOPMENT.md` — contributor docs) as appropriate; record a decision under its theme in `docs/DESIGN.md` when the task makes it, not in a final batch pass. A task is `[x]` only when its docs are updated as appropriate.
7. **Commit** — mark `[x]` on the Tasks line and all its sub-tasks in the same commit that stages the changed files; brief imperative message; push. Single-run meta tasks need no item — the commit message is the record.
8. **Publish?** — after commit+push: ask (`ask_question`, like the Live-test gate) whether to refresh `publish\` (`dotnet publish` per README) so it matches HEAD. All publish-adjacent outputs (`publish/`, `bin/`, `obj/`, `appsettings.json`) are gitignored — publishing never affects tracked files.

Re-read checkpoints for this section live in `.roo\rules\plan.md` (task start, post-compaction, sub-task start/completion, before `[x]`, before announcing completion, group folding).

## PLAN.md rules — never prune

- Layout: `## Tasks` — one line per task: `- [ ] **[T#] title**`; `## Details` — matching `### [T#] title` spec sections, each a list of `- [ ]` sub-task checkboxes (unmarked prose lines carry requirement/context). Every task ALWAYS has a Details section; the ID is the sole link between a Tasks line and its spec (no `###`/anchor syntax on Tasks lines — titles can be renamed, IDs are stable). IDs sequential, but don't have to continue from previous commits once Tasks is empty; titles match across both. Tasks name end-to-end capabilities (observable behavior), not layers — a task owns its config + enforcement + tests; sub-tasks are the individual implementation items. Specs reference symbol names, not line numbers — line refs rot as code changes. Task IDs are ephemeral working-queue state: never use them in durable documentation (README, docs/, code comments) or commit messages — cite versions, symbols, or behavior instead.
- Markers: `[ ]` todo -> `[-]` in progress -> `[x]` done, on both Tasks lines and sub-tasks; at most one `[-]` at a time — sub-tasks are worked one at a time, in order. Markers are a durable record, not a final-pass annotation: the task line's `[-]` is committed at pick (step 1) and sub-task check-offs land with the commit that stages their work, so history and post-compaction state always show the true status. More bite-size sub-tasks = less context overflow. A task is done only when all its sub-tasks are `[x]` and build+test pass.
- Cleanup: working queue, not archive — keep ≤ ~150 lines. PLAN.md is an intermediate, temporary working space; the real documentation is code comments + README.md + docs/. When a group of related tasks is complete (all `[x]`, green): delete their Tasks lines and Details sections, replacing them with a one-line `## History` entry (what was built + key files/symbols), in the same commit as the group's final `[x]`. Prune the Fixed requirements section once its contract is fully carried by README + code comments. Never prune: both permanent sections above, the Status/test-commands preamble, Environment & conventions, open task specs, open follow-ups. The durable record is git history + code comments + README.
- Editing discipline: edit `PLAN.md` with the editor tool (never shell); stage changed files by explicit path (never `git add .`).

## Environment & conventions

- Environment facts have permanent homes — `docs/DEVELOPMENT.md` (platform + shell quirks, build, test stack, Live constraints, layout, protocol) and `docs/DESIGN.md` (rationale, conventions, documentation layout). This section keeps only working-queue-specific facts; per the Cleanup rule, items are pruned here once they gain a permanent home.

## Tasks

- [x] **[T11] Docs restructure (DESIGN + DEVELOPMENT)**
- [x] **[T12] Async-feedback audit + legacy tool path**
- [x] **[T13] Multiple concurrent jobs (`MaxJobs`)**
- [x] **[T14] Self-contained `GenerationJob` + `LlamaClient`**
- [x] **[T15] Job registry: cancel semantics, concurrent dispatch, retention**
- [x] **[T16] `McpServer.cs` decomposition**
- [x] **[T17] Docs sync + final validation**

## Details

### [T11] Docs restructure (DESIGN + DEVELOPMENT)
Requirement 5 (design documentation): design rationale lives in `docs/DESIGN.md` organized by theme (never by task); contributor specs live in `docs/DEVELOPMENT.md`; README keeps only user-facing content. Created first so later tasks record decisions as they go — no backtracking reconstruction at the end.
- [x] Create `docs/DESIGN.md`: initial design considerations rebuilt from git commit messages + folded History entries, organized by theme as a whole (async job model, admission control, cancellation lifecycle, feedback reporting, /slots telemetry, KV-cache prefill, testing strategy, dependencies/config/versioning, project structure). Open questions tracked under their theme; each is decided and recorded in place when the corresponding work lands.
- [x] Create `docs/DEVELOPMENT.md`: build & publish, test-suite commands + Live constraints, project layout, protocol details — moved out of README.
- [x] Slim README to user-facing content (intro, how it works, features, requirements, configuration, MCP registration, tools) + a short Development pointer section to the docs.

### [T12] Async-feedback audit + legacy tool path
Audit the runtime against the async job model (jobs begin with `start` and end with `result`/`cancel`; rationale in `docs/DESIGN.md` § Progress & feedback reporting). Sequenced before the implementation tasks: removal decisions feed the registry (T15), extraction (T14), and `MaxJobs` (T13) work.
- [x] Audit each continuous-feedback path, decide remove vs keep (record decisions in `docs/DESIGN.md`): MCP `notifications/progress` (`EmitProgressAsync` + `_meta.progressToken` plumbing), per-chunk `status.log` lines in the SSE loop, /slots poller log lines. — Decided: progress notifications keep, per-chunk SSE status.log lines removed, /slots poller lines keep (DESIGN.md § Progress & feedback reporting).
- [x] Legacy sync `consult_deep_reasoner` path (`ToolName` const, branch in `ExecuteToolCallAsync`): remove, or keep as an alias routed through the registry? `TestSupport.MakeToolsCall` defaults to it — if removed, flip the default to `start`. — Removed; `ToolName` const deleted, unknown tool names get `-32602`, `MakeToolsCall` default flipped to `start`.
- [x] Check for leftover single-job assumptions: README's "Only one generation is in flight at a time"; `SlotsTracker` slot attribution when N concurrent jobs share a multi-slot backend (cross-attribution risk → `docs/DESIGN.md` note). Concurrency-dependent items can only be fully verified once concurrent jobs exist (T15) — decide the baseline here, re-verify then. — Baseline recorded in DESIGN.md § Telemetry (telemetry-only risk, re-verify in T15); README wording stays accurate while the limit is 1 (T13 rewords).

### [T13] Multiple concurrent jobs (`MaxJobs`)
Configurable concurrent-job limit — end-to-end: config knob, enforcement, tests; default 1 preserves today's behavior (rationale: `docs/DESIGN.md` § Admission control & concurrency).
- [x] `ServerConfig`: add `public const int DefaultMaxJobs = 1`; ctor gains `int maxJobs = DefaultMaxJobs` clamped to ≥ 1 (same pattern as `WaitTimeoutSeconds`); expose `MaxJobs`.
- [x] `ConfigFile` DTO gains `int? MaxJobs` (JSON key `MaxJobs` — PascalCase like every other key; spec originally said `max_jobs`, but `PropertyNameCaseInsensitive` bridges case, not underscores, so that key would never bind); `Load` wires `file.MaxJobs ?? DefaultMaxJobs`.
- [x] `McpServer` enforcement: replace the single-in-flight guard with count-based admission — reject `start` when existing non-terminal jobs ≥ `MaxJobs`; update `BusyMessageFormat` to mention the max. No "queued" status exists yet; count whatever is non-terminal. (T15 moves this check into `JobRegistry` on extraction.)
- [x] `ServerConfigTests`: absent → 1; explicit honored; 0/negative → clamped to 1.
- [x] E2E test: MaxJobs=2 accepts two concurrent starts, rejects the third.

### [T14] Self-contained `GenerationJob` + `LlamaClient`
Requirement: one job owns ALL of its llama-server communications, monitoring, status, and result.
- [x] New file `LlamaClient.cs`: every HTTP interaction — health pre-check, /slots T0 snapshot + polling GET, /v1/chat/completions SSE streaming. Shared instance (HttpClient is thread-safe); per-request timeouts via CancellationToken as today.
- [x] New file `GenerationJob.cs`: one job = id, status ("running" → "completed"/"failed"/"cancelled"), output/error, per-job `CancelCts`, its `SlotsTracker` + T0, its /slots poll loop, its stopwatch/elapsed, its SSE completion call, and the result-snapshot payload logic (from `TakeResultSnapshot`).
- [x] Moves out of `McpServer.cs`: `JobState`, `RunGenerationJobAsync`, `CreateSlotsTrackerAsync`, `PollSlotsAsync`, `CompleteStreamingAsync`, `ExtractChunkContent`, `EmitProgressAsync`. `McpServer` keeps protocol dispatch + the stdout gate. — Done: `GenerationJob` owns status/output/error, `CancelCts`, tracker + T0, poll loop, stopwatch, SSE call, result snapshot; `LlamaClient` owns all HTTP (health, /slots, chat SSE). `McpServer` retains only a thin `RunJobAsync` wrapper that retires `_runningJob` under `_jobsGate` (job map stays server state). `McpServer.CloneId` widened to `internal` for the job's progress notifications.
- [x] No behavior change at default config; existing offline tests stay green. — Build clean; offline 83/83, no test edits.

### [T15] Job registry: cancel semantics, concurrent dispatch, retention
- [x] New file `JobRegistry.cs`: id→job map; move job lifecycle + T13's admission check into it so `McpServer` delegates (no behavior change).
- [x] `cancel` gains an optional `job_id` argument (schema + `HandleCancelAsync`): present → cancel that job (unknown id → error, mirroring `result`); omitted → cancel ALL non-terminal jobs (user decision); `NoInFlightMessage` only when nothing is non-terminal. `result` unchanged (already per-id).
- [x] Concurrent dispatch: `Program.cs`'s sequential `HandleLineAsync` loop blocks everything during `result(wait=true)` — cancel/start can't be served while a client blocks. Dispatch each `tools/call` as its own task (stdout already gated by `_stdoutGate`). This is the "runtime not fully refactored for async" item.
- [x] Completed-job retention: `_jobs` grows unbounded; add simple pruning of terminal jobs (cap or TTL — record the choice in `docs/DESIGN.md` § Cancellation & job lifecycle). — Done: fixed cap (64, `JobRegistry.RetainedTerminalJobs`), pruned lazily at admission in start order; rationale recorded in `docs/DESIGN.md`.
- [x] E2E tests: `cancel(job_id)` hits one job; `cancel()` cancels all; `wait=true` unblocks when cancel arrives via a concurrent request; retention prunes the oldest settled jobs past the cap. (MaxJobs admission E2E lives in T13.)

### [T16] `McpServer.cs` decomposition
- [x] After T11–T15, `McpServer.cs` (~960 lines) still mixes protocol plumbing, tool schemas, and dispatch. Extract: JSON-RPC envelopes (`Response`/`ErrorResponse`/`CloneId`/`ToolResult`, `WriteAsync` gate) and tool inputSchema builders (`StartTool`/`ResultTool`/`CancelTool`) into new files (e.g., `JsonRpc.cs`, `ToolSchemas.cs`). — Done: `JsonRpc.cs` (internal static: `Version`/`Response`/`ErrorResponse`/`ToolResult`/`CloneId`; the stdout gate stays in `McpServer` as the single writer), `ToolSchemas.cs` (`Start`/`Result`/`Cancel` builders). `McpServer.JsonRpcVersion`/`CloneId` removed; callers (`GenerationJob`, `TestSupport`) updated.
- [x] New classes go in new files per convention; `McpServer` keeps thin dispatch (method routing + tool name → handler). — Done: `JsonRpc.cs` + `ToolSchemas.cs`; `McpServer` now only routes methods/tool names and handles arguments.
- [x] No protocol/behavior change; offline suite green. — Build clean; offline 86/86.

### [T17] Docs sync + final validation
- [x] Documentation consistency pass: verified README (MaxJobs, cancel job_id, retention 64), DESIGN.md (open questions tracked), DEVELOPMENT.md (layout table matches code); all gaps filled or confirmed absent.
- [x] Final validation: `dotnet build` green; offline 86/86; Live 3/3 (first two attempts hit transient backend state — an orphaned slot task stuck at zero progress — cleared on retry).

## Open follow-ups (not blocking)

## History

- **Docs sync + final validation (0.16.0)** — documentation consistency pass: README verified to cover `MaxJobs` (admission, busy rejection, retention cap of 64), cancel's optional `job_id` (targeted vs cancel-all), and the async feedback paths; `docs/DESIGN.md` open questions confirmed tracked in place; `docs/DEVELOPMENT.md` layout table matches the post-decomposition file set (`JsonRpc.cs`, `ToolSchemas.cs`). Final validation green: build clean, offline 86/86, Live 3/3 (two transient backend stalls — an orphaned slot task stuck at zero progress — cleared on retry; no code change involved).
- **KV-cache-aware prefill progress reporting (DONE)** — `SlotsTracker.cs` extracts `n_prompt_tokens_cache` (`next_token[0]` → root slot, else latched initial `n_past` per `id_task`) into `SlotTelemetry.Cached` via `TryGetCachedCount`/`ResolveCachedTokens`; `McpServer.LogSlotsTelemetryAsync` folds it into the prefill line (`effective = min(total, cached + processed)`, appending `(cached: N)`); coverage in `SlotsTrackerTests.cs` + one E2E test. Offline 76/76.
- **Async 3-tool MCP contract (T1–T10, DONE)** — `tools/list` serves exactly `start`/`result`/`cancel`; `ServerConfig` gained `ToolDescription`/`WaitTimeoutSeconds`; per-job `CancellationTokenSource` on `JobState` plus a cancel signal in the `result` `WhenAny`; README documents the flow. Offline 71/71, Live 3/3 green.
- **Multi-slot `/slots` polling + live telemetry (DONE)** — `SlotsTracker.cs` (T0 baseline diffing, single-slot fast path, `id_task` latching, prompt-distance tiebreak) drives `McpServer.FormatGeneratedLine` → `generated: N tokens (mm:ss[, R.R tok/s])`; coverage in `SlotsTrackerTests.cs` + two E2E telemetry tests.
- **Unit/Live test-suite split + real config loading in tests (DONE)** — `ServerConfig.Load` gained an optional `baseDirectory`; every test class carries `[Trait("Category", ...)]`; Live tests drive the real backend over stdio.
- **Live generation-test stall diagnosis (DONE)** — a background `SlotActivityWatcher` (`TestSupport.cs`) polls `/slots` during generation so a bounded-wait timeout distinguishes slow-but-working from a dead backend.

