# PLAN — LlamaMCP

Status: **1 open task (T7); T6 complete.** T6: `--gen_mcp` client-config snippet generation shipped in 0.22.0 (zoo/cline/roo registry, stdout-pure snippet); offline 133/133. The Status line is a working snapshot, not a Process gate — update it when the queue state changes.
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
- [x] **[T2] Robustness: SSE parser hardening + slot attribution under concurrency**
- [x] **[T3] Developer experience: graceful shutdown + config validation**
- [x] **[T4] Observability: structured logging and request tracing**
- [x] **[T5] Security: input sanitization and resource limits**
- [x] **[T6] MCP client config generation (`gen_mcp`)**
- [ ] **[T7] MCP client config editing (`add_mcp` / `remove_mcp`)** — unscoped placeholder; design decisions live in the task
- [x] **[T8] Spec conformance: progress notifications + protocol version negotiation**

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

### [T2] Robustness: SSE parser hardening + slot attribution under concurrency

Verified against current code: `LlamaClient.StreamChatCompletionAsync` already decodes via `StreamReader` + `ReadLineAsync(token)`, so split UTF-8 and partial lines are handled by the BCL — the original "parser hardening" premise is wrong. What is genuinely missing: no `MaxResponseContentBufferSize` on the shared `HttpClient` (unbounded memory on a hostile/runaway backend stream), and `EnsureSuccessStatusCode` throws a raw exception instead of surfacing the backend's error body. Slot attribution under `MaxJobs > 1` is a documented accepted baseline (DESIGN.md § Telemetry) — revisit only when concurrent jobs become a supported workflow, not speculatively.

- [x] Decide in DESIGN.md whether a response-size bound belongs here or with the input-limits work; record the decision in place. Working value under discussion: 64 MiB cap on the backend response stream. Reasoning: the SSE wire format multiplies token content by ~5-10x (JSON envelope per chunk), so 64 MiB covers a ~5-10M token generation — far beyond any realistic max_tokens; it bounds memory without ever firing in normal use. Configurable via appsettings if the decision lands here.
- [x] Cap the backend response stream in `LlamaClient` (buffer bound + explicit abort past the cap, surfaced as a failed job with clear error text).
- [x] Surface backend error bodies (non-success status) in the job's failure text instead of a bare status code.
- [x] Unit tests: oversized backend stream aborts; error body propagation.

### [T3] Developer experience: graceful shutdown + config validation

Verified against current code: `Program.cs` drains in-flight handlers on EOF, but there is no operator-facing shutdown path (no SIGINT/SIGTERM handling beyond process exit), and `ServerConfig`'s constructor silently clamps `WaitTimeoutSeconds`/`MaxJobs` below 1 (DESIGN.md records clamping as the convention — a spec change, so record the rationale in DESIGN.md, not by improvising).

- [x] Decide the shutdown contract (drain vs cancel in-flight jobs on signal; timeout behavior) and record it in DESIGN.md.
- [x] Implement the chosen shutdown path in `Program.cs` (signal handling, bounded drain, clean exit code).
- [x] Decide clamp-vs-reject for invalid config values; if the contract changes, update DESIGN.md and `ServerConfig`.
- [x] Tests: shutdown behavior; config edge cases.
- [x] Docs: README (shutdown behavior, config constraints).

### [T4] Observability: structured logging and request tracing

Current feedback surface is deliberate (DESIGN.md § Progress & feedback reporting): `status.log` progress lines + stderr banner only. JSON-RPC request ids are not correlated with job ids anywhere in the log surface. Note the zero-dependency constraint (DESIGN.md § Dependencies) — any structured logger must stay BCL-only.

- [x] Decide whether request-id↔job-id correlation earns its complexity for the stdio client model; record in DESIGN.md.
- [x] If adopted: add correlation at the `McpServer` dispatch seam (BCL-only logging), keeping the stdio-hygiene rule (stderr only).
- [x] Docs: log format in DEVELOPMENT.md; rationale in DESIGN.md.

### [T5] Security: input sanitization and resource limits

Threat model reality check: the client is a trusted local coding agent over stdio; the untrusted edge is the *backend* response (T2 covers it). `McpServer.HandleLineAsync` parses each line unbounded, and `start` accepts unbounded `prompt`/`context` strings — a bound is cheap and total, but rate limiting a single local client earns little.

- [x] Decide the actual threat model in DESIGN.md (trusted local client vs hostile input); scope the task accordingly.
- [x] If bounds are adopted: cap request line size and `prompt`/`context` length with standard JSON-RPC error codes; tests for rejection.
- [x] Docs: security model in DESIGN.md.

### [T6] MCP client config generation (`gen_mcp`)

Generate the MCP client config JSON snippet for pasting into a client's config file, removing guess-work. Startup argument, processed **before** `McpServer` starts (no stdio loop, no server construction). Argument naming follows the existing convention in `ServerConfig.Load` (kebab-case `--flag` + ignored unknowns): `--gen_mcp <client>` — client name case-insensitive (`cline`, `roo`, `zoo`). The snake_case name avoids ambiguity with `--config` (appsettings.json) and sets up the future `add_mcp`/`remove_mcp` family (T7). No config file is read or required for this mode; defaults are built-in.

Shape (Zoo/Cline/Roo share the stdio shape; verify each client's exact schema during implementation — Zoo adds non-standard extras like `disabled`/`alwaysAllow`). Outer wrapper is `mcpServers`, keyed by server name; decide the key name during implementation (spec tentatively uses `llamacp`):

- Zoo/Cline: `{ "mcpServers": { "<key>": { "command": "<exe>", "args": [], "env": {} } } }` — env carries config overrides (e.g. `LLAMAMCP_BASE_URL`) only if/when env-var support exists; today config is file-only, so env is `{}`. Zoo extras (`disabled`, `alwaysAllow`) are client-specific — include only if the client's schema supports them; do not emit for Cline/Roo unless verified.
- Command: the published exe path (`publish\LlamaMCP.exe` or the running exe's path); args: none (server reads its own appsettings.json beside the exe).
- Output: pretty-printed JSON to **stdout** (the paste surface), nothing else on stdout; a one-line confirmation to stderr. Exit 0.

Sub-tasks:
- [x] Implement argument parsing in `Program.cs` (or a small new class per convention): detect `--gen_mcp`, resolve client name case-insensitively, print snippet, exit before `ServerConfig.Load`/`McpServer` wiring.
- [x] Client registry: Cline, Roo, Zoo (shape per client; Roo's global MCP location is recorded in T7 — verify its JSON schema/shape matches; decide the `mcpServers` key name). Unknown client → clear error listing supported names, non-zero exit. Verified during implementation: Zoo extras are `disabled`/`alwaysAllow`, Cline's are `disabled`/`autoApprove` (confirmed against live config files); Roo's schema is unverified on this machine, so it gets the base shape only. Key name: `llama-deep-reasoner` (matches the README's manual registration example).
- [x] Unit tests: snippet shape per client, case-insensitivity, unknown client error, stdout purity (no banner/progress lines).
- [x] Docs: README (usage + per-client paste location), DEVELOPMENT.md if protocol/layout notes apply.

### [T7] MCP client config editing (`add_mcp` / `remove_mcp`)

Unscoped placeholder — actual runtime config modification of MCP client config files (the "first step to injecting config" endgame). Deliberately not spec'd yet: the design decisions (in-place edit vs merge, backup/rollback, per-client file locations and JSON quirks, idempotency) belong inside this task once T6's generator and client registry exist. Prerequisites: T6 (generator + client registry + verified per-client schemas).

Open design questions:
- Cline has two global config locations (VS Code extension globalStorage vs CLI `~/.cline`); decide which T7 targets (or both, with `CLINE_MCP_SETTINGS_PATH` honored).
- Per-project config injection: Zoo supports `<project-root>/.roo/mcp.json` (precedence over global); Cline does not; Roo unknown (project appears inactive but may still have users). Proposal under consideration: an explicit `=<config path>` suffix on `add_mcp`/`remove_mcp` arguments lets the user target any config file (global or per-project) without the tool guessing — decide during T7 scoping.

Known config locations (user-profile-relative, not hardcoded; verify JSON shape per client during implementation):
- Zoo (extension `ZooCodeOrganization.zoo-code`): global MCPs at `%APPDATA%\Code\User\globalStorage\ZooCodeOrganization.zoo-code\settings\mcp_settings.json`; project-level overrides at `<project-root>/.roo/mcp.json` (Zoo Code is a community continuation of Roo Code, retaining the `.roo` convention). Precedence: project-level servers override same-named global servers. Non-standard editors (VSCodium/Cursor) swap `Code` for that editor's user-data folder name.
- Cline: two global locations depending on install — VS Code extension: `%APPDATA%\Code\User\globalStorage\saoudrizwan.claude-dev\settings\cline_mcp_settings.json` (unverified by user); CLI/standalone: `%USERPROFILE%\.cline\data\settings\cline_mcp_settings.json` (confirmed by user; `CLINE_MCP_SETTINGS_PATH` env var overrides). T7 must decide which (or both) to target.
- Roo (extension `rooveterinaryinc.roo-cline`): global MCPs at `%APPDATA%\Code\User\globalStorage\rooveterinaryinc.roo-cline\settings\mcp_settings.json` (provided by user; older versions used `cline_mcp_settings.json`). Roo also splits config across `~/.roo` (global rules/skills) and project-root files (workspace overrides) — per-project scope undecided (see open design questions). Project appears inactive but may still have users.

**Research findings (2024):**
- **Cline CLI config**: `~/.cline/data/settings/cline_mcp_settings.json` is the CLI location (confirmed). `CLINE_MCP_SETTINGS_PATH` env var override exists per Cline docs.
- **Cline extension config**: VS Code globalStorage path is confirmed for extension installs.
- **Zoo Code**: Uses `.roo/mcp.json` at project level (same as Roo Code). Global config at `mcp_settings.json` in globalStorage.
- **Roo Code**: Uses `.roo/mcp.json` at project level. Global config at `mcp_settings.json` in globalStorage. Project appears inactive but may still have users.
- **All three clients**: Use the same JSON shape with `mcpServers` object containing named server configurations.

**Decision points to resolve during T7 scoping:**
1. **Cline target scope**: Target only CLI path (simpler), or support both via detection + `CLINE_MCP_SETTINGS_PATH` env var?
2. **Project-level config**: Should `add_mcp` support project-level injection for Zoo/Roo (`.roo/mcp.json`) and Cline's project config? Proposal: explicit `=<config path>` suffix lets user target any file.
3. **Idempotency**: Should `add_mcp` fail on existing server, or merge/update? Should `remove_mcp` be idempotent (succeed on non-existent)?
4. **Backup/rollback**: Create backup before modifying? What's the rollback strategy?

Sub-tasks:
- [ ] Audit Cline configuration and MCP file locations with user confirmation on the two scopes (globalStorage vs CLI), then decide which target(s) for T7.
- [ ] Implement argument parsing in `Program.cs` to handle `--add_mcp` / `--remove_mcp` flags, resolve client names case-insensitively, and wire to the add/remove logic.
- [ ] Build and verify argument handling works as expected.
- [ ] Implement config file path resolution for each client (Zoo, Cline, Roo) with OS-specific paths (Windows `%APPDATA%`, macOS `~/Library/Application Support`).
- [ ] Implement JSON config file reading/writing with backup before modification.
- [ ] Implement `add_mcp` logic: create/update server entry in target config file.
- [ ] Implement `remove_mcp` logic: delete server entry from target config file.
- [ ] Add unit tests for config file manipulation (add, remove, backup, idempotency).
- [ ] Add integration tests with real MCP client config files.
- [ ] Update README with usage examples for `add_mcp`/`remove_mcp`.
- [ ] Update `docs/DESIGN.md` with design decisions (backup strategy, idempotency, per-project config support).

### [T8] Spec conformance: progress notifications + protocol version negotiation

Verified against the official spec (modelcontextprotocol.io, 2025-06-18 era) during the design-soundness audit. The core design is sound — stdio transport rules (newline-delimited, no embedded newlines, stderr for logs, stdout purity), the two error mechanisms (protocol errors as JSON-RPC errors; tool-execution errors as `isError` tool results), and the shutdown sequence (client closes stdin → server exits; our EOF drain matches) all conform. Findings:

1. **Progress notification shape is non-conformant.** The spec requires `progress` to increase with each notification and `total` to be omitted when unknown; `GenerationJob.EmitProgressAsync` hardcodes `"total": 0` — clients rendering a percentage bar see 0/0 or divide-by-zero. Fix: omit `total` when the true max_tokens is not knowable (or pass the real `max_tokens` when it is).
2. **No protocol version negotiation.** The spec requires the server to echo the client's requested version or respond with its own supported version; `McpServer` hardcodes `"2024-11-05"` in `InitializeResult` regardless of what the client requested. Clients that require a newer version (2025-03-26/2025-06-18) may disconnect or misbehave. Fix: echo the client's `protocolVersion` when supported, else respond with ours; consider supporting both 2024-11-05 and 2025-06-18 shapes (they are compatible for the tools subset we serve).
3. **Minor divergences (decide at pick):** unknown *methods* without an id are silently dropped (JSON-RPC permits this; MCP spec example uses -32601 — our behavior is defensible); `initialize` does not validate the requested version (spec example shows -32602 "Unsupported protocol version" with a `data` payload); no `ping` support (spec says clients SHOULD NOT send non-ping requests before initialize — clients that ping us get -32601, which is acceptable).

- [x] Fix the progress notification shape: omit `total` when unknown (or carry the real max_tokens); unit test the notification params.
- [x] Implement protocol version echo/negotiation in `McpServer.InitializeResult`; unit test both eras.
- [x] Decide the unknown-method-without-id and version-validation divergences; record in DESIGN.md if the contract changes.
- [x] Docs: DEVELOPMENT.md protocol section if behavior changes.

