# PLAN — LlamaMCP

Status: **0 open tasks.** Queue empty; T11–T17 folded into History. Last green: build + offline 86/86 + Live 3/3 (0.16.0). The Status line is a working snapshot, not a Process gate — update it when the queue state changes.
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

## Open follow-ups (not blocking)

## History

- **Async job model + concurrency (0.12.0–0.16.0)** — docs restructure (`docs/DESIGN.md` theme-organized rationale, `docs/DEVELOPMENT.md` contributor docs, slim README); async feedback audit (progress notifications kept, per-chunk SSE status.log lines removed, legacy `consult_deep_reasoner` path deleted); `MaxJobs` concurrent-job admission (`ServerConfig`/`ConfigFile`, count-based rejection); self-contained `GenerationJob` + `LlamaClient`; `JobRegistry` (optional `cancel` job_id, concurrent per-line dispatch, fixed 64-job settled retention); `McpServer.cs` decomposition into thin dispatch + `JsonRpc.cs` + `ToolSchemas.cs`; docs sync + final validation (build, offline 86/86, Live 3/3).
- **KV-cache-aware prefill progress reporting (DONE)** — `SlotsTracker.cs` extracts `n_prompt_tokens_cache` (`next_token[0]` → root slot, else latched initial `n_past` per `id_task`) into `SlotTelemetry.Cached` via `TryGetCachedCount`/`ResolveCachedTokens`; `McpServer.LogSlotsTelemetryAsync` folds it into the prefill line (`effective = min(total, cached + processed)`, appending `(cached: N)`); coverage in `SlotsTrackerTests.cs` + one E2E test. Offline 76/76.
- **Async 3-tool MCP contract (T1–T10, DONE)** — `tools/list` serves exactly `start`/`result`/`cancel`; `ServerConfig` gained `ToolDescription`/`WaitTimeoutSeconds`; per-job `CancellationTokenSource` on `JobState` plus a cancel signal in the `result` `WhenAny`; README documents the flow. Offline 71/71, Live 3/3 green.
- **Multi-slot `/slots` polling + live telemetry (DONE)** — `SlotsTracker.cs` (T0 baseline diffing, single-slot fast path, `id_task` latching, prompt-distance tiebreak) drives `McpServer.FormatGeneratedLine` → `generated: N tokens (mm:ss[, R.R tok/s])`; coverage in `SlotsTrackerTests.cs` + two E2E telemetry tests.
- **Unit/Live test-suite split + real config loading in tests (DONE)** — `ServerConfig.Load` gained an optional `baseDirectory`; every test class carries `[Trait("Category", ...)]`; Live tests drive the real backend over stdio.
- **Live generation-test stall diagnosis (DONE)** — a background `SlotActivityWatcher` (`TestSupport.cs`) polls `/slots` during generation so a bounded-wait timeout distinguishes slow-but-working from a dead backend.

