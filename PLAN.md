# PLAN — LlamaMCP

Status: **47/47 offline tests + 3/3 Live tests passing** (verified 2026-12-14 against `http://s-r815.otfs:11434`), clean build, zero warnings.
- Offline (default, no backend needed): `dotnet test E:\LlamaMCP\LlamaMCP.Tests\LlamaMCP.Tests.csproj --filter "Category!=Live"`
- Live (needs reachable llama-server): `dotnet test E:\LlamaMCP\LlamaMCP.Tests\LlamaMCP.Tests.csproj --filter "Category=Live"` — takes ~3.5 min; the backend is slow to answer, **not hung** when it looks idle.

## Notes

- 2026-12-14: Live generation test now runs a background `SlotActivityWatcher`
  (`LlamaMCP.Tests/TestSupport.cs`) polling GET `{BaseUrl}/slots` — the same liveness
  signal the app polls — while generation is in flight. If the bounded wait times out, the
  failure message includes a diagnosis (busy-slot decoded count / tok-s from the watch, or
  "no slot ever reported is_processing=true"), so slow-but-working is distinguishable from dead.
- 2026-12-14: `LlamaMCP/appsettings.json` is now **untracked from git** (`git rm --cached`, local
  copy retained on disk) and added to `.gitignore`. Reason: appsettings.json will now contain
  actual configuration for local network testing (secrets), so it must not be committed.
  If a fresh clone needs the file, recreate it locally from the sample in `README.md`.

## DONE: Unit/Live test-suite split + real config loading in tests

- `ServerConfig.Load` gained an optional `baseDirectory` parameter (default `AppContext.BaseDirectory`),
  so tests can load config from an arbitrary directory; the "no config file" test now points at a
  non-existent temp directory instead of relying on the output dir contents.
- `LlamaMCP.Tests.csproj` links the app's real `appsettings.json` into the test output
  (`None` + `Link` + `CopyToOutputDirectory`, guarded with `Condition="Exists(...)"` because the file
  is gitignored and may not exist on a fresh clone). `ProjectReference` does **not** flow content
  files across projects — the explicit link is required.
- Every test class carries `[Trait("Category", ...)]`: `Unit` (47 tests, offline/deterministic) or
  `Live` (3 tests in `LiveServerTests.cs`, require a reachable llama-server at the configured BaseUrl).
- `LiveFactAttribute.cs` (env-var gate) deleted — the trait filter supersedes it.
- Live tests exercise the real backend end-to-end: `/health`, `/slots`, and a full
  `consult_deep_reasoner` MCP `tools/call` round trip through `McpServer` over stdio.
- **Constraint: the s-r815 backend model is HUGE and slow.** Live payloads stay minimal —
  short question, no context, `max_tokens: 64`, thinking off — and the suite contains exactly
  one generation-triggering call (the other two Live tests are plain GETs). The generation
  test is additionally bounded by a 10-minute guard so a stalled backend fails instead of
  hanging. Keep any new Live test equally cheap.

## DONE: multi-slot `/slots` progress polling + live telemetry

Implemented via new `LlamaMCP/SlotsTracker.cs` (internal, BCL-only): T0 baseline diffing,
single-slot fast path, multi-slot latching by exact `id_task` (fallback to slot `id`),
prompt-distance tiebreak, thread-safe `DecodedCount`/`TokensPerSecond`, malformed-body
tolerance. `McpServer` grew a settable `SlotsPollInterval`, a stopwatch, and the centralized
`FormatGeneratedLine` → `generated: N tokens (mm:ss[, R.R tok/s])` used by both the poller
and the SSE chunk loop (token source: live /slots decoded count when > 0, else SSE usage
count — resolves the old "chunk-level lines show 0 without usage" quirk noted below).
Coverage: `LlamaMCP.Tests/SlotsTrackerTests.cs` (deterministic, sequential) + two E2E
telemetry tests in `E2EProtocolTests.cs`.

### Original plan (kept for reference)

Goal: the `/slots` polling in `E:\LlamaMCP\LlamaMCP\McpServer.cs` must support both single-slot
(`--parallel 1`) and multi-slot (`--parallel > 1`) `llama-server` instances and log live
generation speed and elapsed time. `ProgressLogger.cs` likely needs **no change**:
`IProgressLogger.LogAsync(string)` carries free-form text and `FileProgressLogger` already
stamps timestamps, so telemetry only changes the message strings built in `McpServer.cs`.

### 1. Before/after slot discovery with single-slot fast path
- Immediately before sending `POST {BaseUrl}/v1/chat/completions`, issue a quick
  `GET {BaseUrl}/slots` snapshot (**T0**).
- **Single-slot fast path:** if the T0 array `GetArrayLength() == 1`, bypass all diffing/latching
  and read slot `0` directly on every subsequent poll (matches current behavior).
- **Multi-slot path (`slots.GetArrayLength() > 1`):**
  - Record each T0 slot's `id`, `is_processing` (bool, or `state != 0`), and `id_task` (int).
  - During the 3s poll loop, until a slot is latched, find slots that lit up vs T0
    (`is_processing` false→true, OR `id_task` changed to a value not seen in T0):
    - **1 lit** → latch its `id_task` (and slot `id`).
    - **Multiple lit** → pick the newly active slot whose `n_prompt_tokens` is closest to
      `((question?.Length ?? 0) + (context?.Length ?? 0)) / 4`; latch its `id_task`.
    - **0 changed yet** (e.g., all slots busy at T0) → keep checking against T0 on subsequent
      polls until one flips to a new `id_task`.
  - Once latched, match the slot with that exact `id_task` on every poll until completion.
    If `/slots` fails or no slot matches, skip progress reporting gracefully — never fail the
    completion request.

### 2. Elapsed time & live tokens/sec telemetry
- Start a `System.Diagnostics.Stopwatch` when the completion request begins.
- Generated tokens: keep `next_token[0].n_decoded` first, falling back to top-level `n_decoded`
  (existing `McpServer.ExtractDecodedCount`).
- Live speed: `tokens/sec` = delta in `n_decoded` / elapsed seconds since the previous poll
  (or since active generation start).
- Include elapsed `mm:ss` and `tok/s` in both `status.log` (via `IProgressLogger`) and MCP
  `notifications/progress` messages (`McpServer.EmitProgressAsync`).

### 3. Constraints & verification
- App project stays `net10.0` with **zero third-party NuGet packages** (BCL only — `Stopwatch`
  is BCL, fine).
- Update/add `LlamaMCP.Tests` coverage: single-slot (`slots.Length == 1`) fast path; multi-slot
  Before/After diffing + `id_task` latching when slot 0 is already busy at T0 and slot 1 lights up.
- `dotnet build` + `dotnet test` must pass cleanly before finishing (baseline today: 28/28).
- Keep `README.md` in sync with any progress-message/protocol changes (spec source of truth).

### Implementation notes / decision points (grounded in current code)
- `ExecuteToolCallAsync` starts `PollSlotsAsync` *before* `CompleteStreamingAsync` sends the POST.
  T0 must be taken immediately before the POST — either in `ExecuteToolCallAsync` between the
  health check and poller start, or inside `CompleteStreamingAsync` right before `_http.SendAsync`.
- `PollSlotsAsync(CancellationToken)` must grow to receive the prompt-size heuristic
  (`question`/`context` lengths) for the multi-slot tiebreak.
- Latch state (`id_task` + slot `id`) persists across poll iterations — loop-local state in
  `PollSlotsAsync`, or a small extracted tracker type.
- **Test determinism:** the poller runs concurrently with the SSE completion, so timing-based
  assertions can flake (existing `ToolsCall_HappyPath...` already notes interleaving). Consider
  extracting the diff/latch logic into an internal, sequentially testable helper (e.g.,
  `SlotsTracker`) and/or making `SlotsPollInterval` injectable for tests.
- Existing quirk (out of scope unless wanted): `CompleteStreamingAsync` logs
  `generated: {totalTokens} tokens` where `totalTokens` only updates from `usage.completion_tokens`
  — chunk-level lines show 0 without usage; telemetry work should pick one consistent token source.
- tok/s guards: skip or zero when the inter-poll delta is 0; format elapsed as `mm:ss`.

## Open follow-ups (not blocking)

- Confirm `E:\LlamaMCP\publish\` reflects the final build
  (`dotnet publish E:\LlamaMCP\LlamaMCP\LlamaMCP.csproj -c Release -o E:\LlamaMCP\publish --no-self-contained`
  per README) and that `publish\appsettings.json` exists next to the exe.
- `E2EProtocolTests.cs` `UnknownMethod_WithId_ReturnsMethodNotFound` has a latent null-deref pattern
  (`response["error"]!` on a response that may lack the key) — harmless today, but worth a guard if the suite grows.

## Environment & conventions

- Windows, .NET 10 SDK; solution at `E:\LlamaMCP\LlamaMCP.slnx`.
- Shell is **Windows PowerShell 5.1 (Desktop edition)**, not PowerShell 7: chain commands with `;`
  (`&&`/`||` throw `ParserError: The token '&&' is not a valid statement separator in this version`).
  `$LASTEXITCODE` is only set by native exes (`git`/`dotnet`), not cmdlets — verify native-command success by
  echoing `$LASTEXITCODE`; the harness exit-code field is unreliable. When batching commands, only the final
  terminal screen is visible.
- Test stack: xUnit 2.9.3 + Microsoft.NET.Test.Sdk 17.14.1 (test-only). The app project must keep **zero
  third-party runtime NuGet dependencies** (BCL only). Tests are split by `[Trait("Category", ...)]`:
  47 `Unit` (offline) + 3 `Live` (require a reachable llama-server; see `LiveServerTests.cs`).
- `README.md` (`E:\LlamaMCP\README.md`) is the spec source of truth for config behavior; keep it in sync.
- The original prompt/spec text is not saved in the repo — consider adding it (e.g. `PROMPT.md`).