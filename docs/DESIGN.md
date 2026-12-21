# DESIGN — LlamaMCP

Design considerations, decisions, and rationale for LlamaMCP's shapes — the *why* behind the architecture, organized by design theme as a whole (not by task). Open questions live under their theme until decided; decisions are recorded in place.

Documentation map:

- `README.md` (root) — user-facing: what it does, configuration, tool contract.
- `docs/DEVELOPMENT.md` — contributor-facing: build, test, project layout, protocol details.
- `docs/DESIGN.md` — this file: design rationale and open design questions.
- `docs/PLAN.md` — temporary working queue (task specs), folded into History and pruned; not documentation.

## Async job model

- **Jobs, not tools, are the async unit.** The three MCP tools (`start` / `result` / `cancel`) form one flow around a single unit: the job. A job begins at `start` and ends at `result`-observable `completed` / `failed` / `cancelled`; the tools are stateless views onto job state, not long-running operations. That is what keeps the stdio loop responsive: `start` returns immediately with a `job_id`.
- **Why not the official MCP Tasks extension:** the spec defines a long-running-operation extension (capability `io.modelcontextprotocol/tasks`, `tasks/get`/`tasks/update`/`tasks/cancel`, status lifecycle working/input_required/completed/failed/cancelled), but it is opt-in and requires client support — the community-maintained client matrix (modelcontextprotocol.io/extensions/client-matrix.md) lists no Cline, Roo, or Zoo rows, i.e. none of our target clients implement it. LlamaMCP's own start/result/cancel job trio predates it, is transport-native (plain tools over the same JSON-RPC stdio channel), and works with any client that speaks `tools/call`. If the Tasks extension ever becomes client-supported it would be an additive capability, not a replacement — revisit when that changes.
- **Bounded blocking wait.** `result(wait=true)` blocks until the job settles or `WaitTimeoutSeconds` elapses (clamped ≥ 1); a timed-out wait returns `isError` while the job keeps running — the client is told to call again rather than lose the job.
- **Per-job cancellation.** Each job owns a `CancellationTokenSource` threaded through its HTTP calls (`SendAsync` + `ReadLineAsync`). `cancel` publishes the terminal `cancelled` status (and freezes elapsed time) *before* firing the token, so a waiting `result` unblocks immediately; repeat cancels are idempotent successes; cancel with nothing in flight is an `isError` no-op.
- **`Task.WhenAny` cancel signal.** A blocking wait races job completion against a TCS registered on the job's cancellation token (disposed after the await), guaranteeing cancellation unblocks a waiter even if the transport ignores the token.
- The legacy synchronous `consult_deep_reasoner` path (`question` parameter, `CancellationToken.None`) was **removed in 0.11.0**: pre-release with no compatibility guarantees, never advertised by `tools/list`, and its shape (uncancellable, blocks the line-sequential stdio loop) contradicts the async job model. Unknown tool names now receive the standard `-32602` error.

## Admission control & concurrency

- **Configurable concurrent-job ceiling — implemented (0.12.0):** `MaxJobs` (config setting, default 1 preserving the original single-in-flight behavior) caps how many generations may be in flight at once. Admission counts non-terminal jobs in the job map; at capacity, `start` is rejected with an `isError` busy message (naming the in-flight count, the configured max, and the in-flight `job_id`(s)) rather than queued — no "queued" status exists, and rejection keeps the contract total (every `start` either begins a job or explains why not).
- Default 1 = the original behavior; raising it lets N concurrent generations share a multi-slot (`--parallel`) backend. Telemetry slot attribution across concurrent jobs is a known telemetry-only limitation (§ Telemetry), re-verified when concurrent jobs become a supported workflow.
- Open question: whether a queue would ever earn its complexity (ordering, fairness, starvation) versus simple rejection.

## Cancellation & job lifecycle

- **Cancel scoping — both, via an optional argument (0.14.0):** `cancel` accepts an optional `job_id`: present → cancels that job (unknown id → `isError`, mirroring `result`); omitted → cancels every non-terminal job. `NoInFlightMessage` (`isError`) only when nothing was non-terminal; a repeated `cancel(job_id)` of a settled job is an idempotent success. Targeted cancel became necessary once concurrent jobs (`MaxJobs` > 1) made "the in-flight job" ambiguous; cancel-all remains the one-call escape hatch. The cancel response carries a `job_ids` array (the cancelled ids), not a singular `job_id`.
- **Retention — fixed cap, pruned lazily at admission (0.14.0):** the job map keeps at most `JobRegistry.RetainedTerminalJobs` (64) settled jobs lookup-able; when an admission finds the terminal count past the cap, the oldest by start order are pruned — a pruned id looks up as `Unknown job_id`, exactly like a never-issued one. Cap over TTL: a deterministic memory bound with no timer, clock, or background task, and pruning hooks the only point the map grows (`Register`). Start-order eviction approximates settle order (the difference is bounded by in-flight concurrency) — immaterial for a retention window whose purpose is keeping recent jobs queryable. Waiters hold direct job references, so pruning never affects an in-flight `result(wait=true)`.
- **Dispatch model — concurrent (0.14.0):** the stdio loop (`Program.cs`) dispatches each request line as its own task, so a blocking `result(wait=true)` never stalls `cancel`/`start` behind it. JSON-RPC responses correlate by id and stdout writes are gated inside `McpServer`, so response order is intentionally not guaranteed. On EOF the loop drains the in-flight handlers before exiting.

## Progress & feedback reporting

- **Feedback-path audit (0.11.0):** three continuous-feedback paths existed; each was decided as follows:
  - **MCP `notifications/progress` — keep.** Emitted only when the client supplies a `_meta.progressToken`; it is the sole client-facing push channel and doubles as a client-timeout keepalive during long generations. In a job model where `start` → `result`/`cancel` brackets the work, polling `result` covers clients that opt out of notifications — so the push path stays opt-in, never mandatory.
  - **Per-chunk `status.log` lines from the SSE loop — removed.** They duplicated the `/slots` poller's `generated:` lines at unbounded frequency (one line per SSE content chunk). The poller is the operator-facing channel: bounded cadence, plus prefill reporting the SSE stream cannot provide.
  - **`/slots` poller log lines — keep.** Primary operator feedback: `prefill:` and `generated:` lines, tok/s once measurable.
- **Progress notification shape — spec conformance (0.17.0):** `notifications/progress` params follow the MCP spec — `progress` increases with each notification, and `total` is included only when the true completion bound is knowable (the client's explicit `max_tokens` argument on `start`). The historical hardcoded `"total": 0` was dropped: when the total is unknown the key is omitted entirely, so percentage-bar clients never render 0/0. The server default `max_tokens` is deliberately not treated as a bound (it is a floor, not a ceiling).
- **Protocol version negotiation — echo, don't reject (0.17.0):** `initialize` echoes the client's requested `protocolVersion` when it is one of `McpServer.SupportedProtocolVersions` (`2024-11-05`, `2025-06-18`); otherwise it responds with ours. The tools subset served here (initialize / tools/list / tools/call) is shape-identical across those eras, so nothing else keys off the negotiated version — an unsupported requested version is answered with ours and the client decides whether to proceed or disconnect. Rejecting with `-32602 "Unsupported protocol version"` (the shape shown in the spec example) was rejected: it would hard-fail clients that merely report a newer version string while still speaking a compatible tools subset.
- **Minor divergences kept (0.17.0 audit):** unknown *methods without an id* are silently dropped (JSON-RPC permits dropping notifications; the MCP spec example uses `-32601`, but an id-less request has no response channel by definition); no `ping` support (pre-initialize pings get `-32601`, which the spec tolerates). Both are defensible as-is; revisit only if a target client misbehaves.

## Telemetry: /slots polling & attribution

- Progress comes from polling `GET /slots` (every 3 s, from a T0 snapshot taken immediately before the completion POST), not from the SSE stream — the backend reports slot state there; the completion stream carries only tokens.
- **Attribution problem:** which slot is serving *this* request? Single-slot backends get a fast path (that slot is it). Multi-slot (`--parallel`) uses T0 baseline diffing plus `id_task` latching, with a prompt-distance tiebreak when latching is ambiguous (`SlotsTracker.cs`).
- **Schema-drift tolerance:** newer llama-server builds nest the generated-token count in `next_token[0].n_decoded` rather than top-level `n_decoded`; the extractor prefers the nested value, falls back to top-level, defaults to 0 — telemetry degrades to zero rather than breaking.
- Telemetry line format: `generated: N tokens (mm:ss[, R.R tok/s])` — elapsed time always, tok/s once measurable.
- **Attribution under concurrency — baseline decided:** each job owns its own `SlotsTracker`, so with N concurrent jobs (post-`MaxJobs`) the trackers latch independently and a job can be attributed another's slot. Accepted baseline: attribution affects telemetry lines only, never job correctness or cancellation.

## KV-cache-aware prefill reporting

- llama-server reports `n_prompt_tokens_cache` for KV-cache reuse; a warm cache makes raw "processed" counts misleading (cached prompt tokens were not recomputed). `SlotsTracker` extracts the cached count (`next_token[0]` → root slot, else latched initial `n_past` per `id_task`) into `SlotTelemetry.Cached` via `TryGetCachedCount` / `ResolveCachedTokens`.
- The prefill line folds it in: `effective = min(total, cached + processed)`, appending `(cached: N)` when cached > 0 — reported prefill progress reflects real work done, capped at the true total.

## Testing strategy

- Tests split by `[Trait("Category", ...)]`: **Unit** (offline, deterministic, in-process stdio E2E against the server itself) vs **Live** (drives a real reachable llama-server). Live is slow and hits a shared backend, so it is gated behind explicit approval.
- Live-backend constraints are honored by design: the model is huge and slow, so Live payloads stay minimal (short question, no context, `max_tokens: 64`, thinking off) with exactly one generation-triggering call bounded by a 10-minute guard. A background `SlotActivityWatcher` polls `/slots` during Live generation so a bounded-wait timeout distinguishes slow-but-working from a dead backend.
- Tests load the **real** config path: `ServerConfig.Load` takes an optional `baseDirectory`, and the test csproj links `LlamaMCP/appsettings.json` conditionally (`ProjectReference` does not flow content files). The file is optional at runtime (built-in generic defaults when absent) and untracked/gitignored because it may hold local-network secrets.

## Dependencies, configuration & versioning

- **Zero third-party runtime dependencies** — BCL only (`System.Text.Json`, `HttpClient`/`SocketsHttpHandler`, the stdio loop). Rationale: single-file `net10.0` deploy, trivial auditability, no supply-chain surface for a bridge between a coding agent and a reasoning server. Tests may use xUnit + Microsoft.NET.Test.Sdk (test-only).
- **JSON config file, no environment variables** (`appsettings.json` next to the exe, overridable via `--config` / `-c` / `--config=` / positional). Parsing is plain `System.Text.Json` (`JsonSerializer.Deserialize<ConfigFile>` in `ServerConfig.ReadFile`): case-insensitive, nullable DTO props + constructor clamping supply defaults — no validation library.
- **Graceful degradation:** a 3 s `GET /health` gate turns an offline/503 backend into an immediate `isError` ("proceed locally") instead of a hang; a missing *explicit* config errors to stderr with non-zero exit, a missing *default* config falls back to built-in generic defaults so the server still starts.
- **Version single-sourced** in `<Version>` (`LlamaMCP.csproj`); `McpServer.ServerVersion` derives it from assembly metadata — one bump flows to `serverInfo`, the startup banner, `deps.json`, and the published exe. Never hardcode a version string in code or docs.
- **Pre-release (0.Y.x) = breaking changes allowed, no compat shims:** tool contracts, config keys, and payload shapes may change between versions with no deprecation cycle or alias paths — old surfaces are removed outright (precedent: the legacy `consult_deep_reasoner` path was removed on exactly these grounds). This covers *our* API surface only; tolerance of *external* variance (llama-server schema drift, client `_meta` placement, trailing-slash BaseUrl, ignored CLI args) is robustness, not versioning compat, and stays.
- **stdio hygiene:** the startup banner goes to stderr only; unknown CLI arguments are ignored rather than echoed, so the stdout JSON channel is never polluted.

## Project structure & documentation layout

- **Project structure & documentation layout:** nested solution layout (`LlamaMCP\` app, `LlamaMCP.Tests\` tests); new classes go in new files per convention. The HTTP concern was split out of `McpServer.cs` in 0.13.0 and the job lifecycle in 0.14.0; in 0.15.0 the envelope construction (`JsonRpc.cs`) and tool schemas (`ToolSchemas.cs`) followed, leaving `McpServer.cs` as thin dispatch (method routing + tool name → handler + the stdout gate). Decomposition is incremental — keep new classes in new files.
- Documentation layout: `README.md` stays at the repo root (git hosts render it; it is the user entry point); contributor and design docs live in `docs/` (including the temporary `docs/PLAN.md` working queue — folded into History and pruned, never an archive).