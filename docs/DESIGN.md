# DESIGN — LlamaMCP

Design considerations, decisions, and rationale for LlamaMCP's shapes — the *why* behind the architecture, organized by design theme as a whole (not by task). Open questions live under their theme until decided; decisions are recorded in place.

Documentation map:

- `README.md` (root) — user-facing: what it does, configuration, tool contract.
- `docs/DEVELOPMENT.md` — contributor-facing: build, test, project layout, protocol details.
- `docs/DESIGN.md` — this file: design rationale and open design questions.
- `docs/PLAN.md` — temporary working queue (task specs), folded into History and pruned; not documentation.

## Async job model

- **Jobs, not tools, are the async unit.** The three MCP tools (`start` / `result` / `cancel`) form one flow around a single unit: the job. A job begins at `start` and ends at `result`-observable `completed` / `failed` / `cancelled`; the tools are stateless views onto job state, not long-running operations. That is what keeps the stdio loop responsive: `start` returns immediately with a `job_id`.
- **Bounded blocking wait.** `result(wait=true)` blocks until the job settles or `WaitTimeoutSeconds` elapses (clamped ≥ 1); a timed-out wait returns `isError` while the job keeps running — the client is told to call again rather than lose the job.
- **Per-job cancellation.** Each job owns a `CancellationTokenSource` threaded through its HTTP calls (`SendAsync` + `ReadLineAsync`). `cancel` publishes the terminal `cancelled` status (and freezes elapsed time) *before* firing the token, so a waiting `result` unblocks immediately; repeat cancels are idempotent successes; cancel with nothing in flight is an `isError` no-op.
- **`Task.WhenAny` cancel signal.** A blocking wait races job completion against a TCS registered on the job's cancellation token (disposed after the await), guaranteeing cancellation unblocks a waiter even if the transport ignores the token.
- The legacy synchronous `consult_deep_reasoner` path (`question` parameter, `CancellationToken.None`) was **removed in 0.11.0** (T12 audit): pre-release with no compatibility guarantees, never advertised by `tools/list`, and its shape (uncancellable, blocks the line-sequential stdio loop) contradicts the async job model. Unknown tool names now receive the standard `-32602` error.

## Admission control & concurrency

- **Configurable concurrent-job ceiling — implemented (T13, 0.12.0):** `MaxJobs` (config setting, default 1 preserving the original single-in-flight behavior) caps how many generations may be in flight at once. Admission counts non-terminal jobs in the job map; at capacity, `start` is rejected with an `isError` busy message (naming the in-flight count, the configured max, and the in-flight `job_id`(s)) rather than queued — no "queued" status exists, and rejection keeps the contract total (every `start` either begins a job or explains why not).
- Default 1 = the original behavior; raising it lets N concurrent generations share a multi-slot (`--parallel`) backend. Telemetry slot attribution across concurrent jobs is a known telemetry-only limitation (§ Telemetry), re-verified when concurrent jobs become a supported workflow (T15).
- Open question: whether a queue would ever earn its complexity (ordering, fairness, starvation) versus simple rejection.

## Cancellation & job lifecycle

Open questions, each recorded here when decided:

- **Cancel scoping:** by `job_id` vs cancel-all-non-terminal vs both (optional argument) — undecided.
- **Retention:** completed jobs stay lookup-able forever today, so the job map grows unbounded; cap vs TTL — undecided.
- **Dispatch model:** the stdio loop is sequential, so a blocking `result(wait=true)` stalls `cancel`/`start` behind it; each `tools/call` should be dispatched as its own task (stdout writes are already gated).

## Progress & feedback reporting

- **Feedback-path audit (T12, 0.11.0):** three continuous-feedback paths existed; each was decided as follows:
  - **MCP `notifications/progress` — keep.** Emitted only when the client supplies a `_meta.progressToken`; it is the sole client-facing push channel and doubles as a client-timeout keepalive during long generations. In a job model where `start` → `result`/`cancel` brackets the work, polling `result` covers clients that opt out of notifications — so the push path stays opt-in, never mandatory.
  - **Per-chunk `status.log` lines from the SSE loop — removed.** They duplicated the `/slots` poller's `generated:` lines at unbounded frequency (one line per SSE content chunk). The poller is the operator-facing channel: bounded cadence, plus prefill reporting the SSE stream cannot provide.
  - **`/slots` poller log lines — keep.** Primary operator feedback: `prefill:` and `generated:` lines, tok/s once measurable.

## Telemetry: /slots polling & attribution

- Progress comes from polling `GET /slots` (every 3 s, from a T0 snapshot taken immediately before the completion POST), not from the SSE stream — the backend reports slot state there; the completion stream carries only tokens.
- **Attribution problem:** which slot is serving *this* request? Single-slot backends get a fast path (that slot is it). Multi-slot (`--parallel`) uses T0 baseline diffing plus `id_task` latching, with a prompt-distance tiebreak when latching is ambiguous (`SlotsTracker.cs`).
- **Schema-drift tolerance:** newer llama-server builds nest the generated-token count in `next_token[0].n_decoded` rather than top-level `n_decoded`; the extractor prefers the nested value, falls back to top-level, defaults to 0 — telemetry degrades to zero rather than breaking.
- Telemetry line format: `generated: N tokens (mm:ss[, R.R tok/s])` — elapsed time always, tok/s once measurable.
- **Attribution under concurrency — baseline decided (T12):** each job owns its own `SlotsTracker`, so with N concurrent jobs (post-`MaxJobs`, T13) the trackers latch independently and a job can be attributed another's slot. Accepted baseline: attribution affects telemetry lines only, never job correctness or cancellation. Re-verify in T15, when concurrent jobs actually exist.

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
- **Pre-release (0.Y.x) = breaking changes allowed, no compat shims:** tool contracts, config keys, and payload shapes may change between versions with no deprecation cycle or alias paths — old surfaces are removed outright (precedent: T12 removed the legacy `consult_deep_reasoner` path on exactly these grounds). This covers *our* API surface only; tolerance of *external* variance (llama-server schema drift, client `_meta` placement, trailing-slash BaseUrl, ignored CLI args) is robustness, not versioning compat, and stays.
- **stdio hygiene:** the startup banner goes to stderr only; unknown CLI arguments are ignored rather than echoed, so the stdout JSON channel is never polluted.

## Project structure & documentation layout

- Nested solution layout (`LlamaMCP\` app, `LlamaMCP.Tests\` tests); new classes go in new files per convention. Protocol plumbing, tool schemas, and dispatch are separable concerns — `McpServer.cs` currently mixes them and is a known decomposition candidate.
- Documentation layout: `README.md` stays at the repo root (git hosts render it; it is the user entry point); contributor and design docs live in `docs/` (including the temporary `docs/PLAN.md` working queue — folded into History and pruned, never an archive).