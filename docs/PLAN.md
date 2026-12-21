# PLAN — LlamaMCP

Status: **Queue empty.** T1 complete: test-suite refactor split `E2EProtocolTests.cs` into `ProtocolSurfaceTests.cs` (protocol surface) + `JobLifecycleTests.cs` (start/result/cancel + telemetry); shared stub builders moved to `TestSupport.cs`. Last green: build + offline 86/86 (0.16.0). The Status line is a working snapshot, not a Process gate — update it when the queue state changes.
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
- Cleanup: working queue, not archive — keep ≤ ~150 lines. PLAN.md is an intermediate, temporary working space; the real documentation is code comments + README.md + docs/. When a group of related tasks is complete (all `[x]`, green): delete their Tasks lines and Details sections — never replace them with a History section; the durable record is git history + code comments + README, not PLAN.md. Cleanup is always its own standalone commit, made after the group's final commit+push — never bundled into a code or task commit. Never prune: both permanent sections above, the Status/test-commands preamble, Environment & conventions, open task specs, open follow-ups.
- Editing discipline: edit `PLAN.md` with the editor tool (never shell); stage changed files by explicit path (never `git add .`).

## Environment & conventions

- Environment facts have permanent homes — `docs/DEVELOPMENT.md` (platform + shell quirks, build, test stack, Live constraints, layout, protocol) and `docs/DESIGN.md` (rationale, conventions, documentation layout). This section keeps only working-queue-specific facts; per the Cleanup rule, items are pruned here once they gain a permanent home.
## Tasks

- [x] **[T1] Test-suite refactor: split E2EProtocolTests by concern**

## Details

### [T1] Test-suite refactor: split E2EProtocolTests by concern

`E2EProtocolTests.cs` (918 lines, 29 tests) has outgrown its name: it mixes JSON-RPC protocol-surface tests (9) with start/result/cancel job-lifecycle E2E tests (17) and /slots telemetry E2E tests (3). Split by concern into separate test classes (new files per convention); no test logic changes, no behavior changes — pure reorganization.

Audit decision — layout:
- `LlamaMCP.Tests\ProtocolSurfaceTests.cs` (9 tests): handshake (initialize, initialized notification), `tools/list` schema shape, unknown tool name → `-32602`, transport-level errors (unknown method, malformed JSON, non-object request, blank/BOM lines).
- `LlamaMCP.Tests\JobLifecycleTests.cs` (20 tests): start-tool contract (validation, 503 loading, offline, busy/MaxJobs admission, happy path, retention pruning), result-tool contract (validation, running/completed snapshots, wait blocking, timeout, early-unblock), cancel-tool contract (cancel-all, targeted, no-in-flight, unblocking waiters). Telemetry tests join this file: all three drive a real background job end-to-end and assert on progress output, so they are lifecycle tests, not protocol-surface tests.
- Shared stub builders (`StreamingStub`, `GatedCompletionStub`), SSE body, and the `NewServer`/`TestConfig`/`ResultPayload`/`StartJobAsync`/`TelemetryPattern` helpers move to `TestSupport.cs` (no duplication); `SlotsJson`/`IdleSlot`/`GeneratedLines` stay private to `JobLifecycleTests.cs` (telemetry-only fixtures).

- [x] Audit the current test groups in `E2EProtocolTests.cs` and decide the split boundaries (protocol surface vs job lifecycle vs telemetry); record the chosen file layout in `docs/DEVELOPMENT.md`'s layout table.
- [x] Extract the protocol-surface tests (initialize, initialized notification, tools/list, unknown method, malformed JSON, non-object request, blank/BOM lines, unknown tool name) into a dedicated class/file.
- [x] Extract the job-lifecycle E2E tests (start admission/busy/MaxJobs/health-gate/offline, result snapshot/wait/timeout, cancel targeted/all/unblock, retention pruning) into a dedicated class/file.
- [x] Extract the /slots telemetry E2E tests (single-slot progress lines, KV-cache prefill line, progress-notification echo) into a dedicated class/file — decided during the audit: they join `JobLifecycleTests.cs` (all drive a real background job end-to-end); recorded above.
- [x] Shared test fixtures/helpers (`TestConfig`, `NewServer`, stub handlers) move to `TestSupport.cs` or a new support file if they become cross-class; no duplication.
- [x] Offline suite green with the same test count (no tests lost, renamed, or skipped); `docs/DEVELOPMENT.md` layout table updated.

## Open follow-ups (not blocking)


