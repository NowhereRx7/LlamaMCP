# PLAN — remaining work to complete the original prompt items

Status snapshot (verified 2026-12-12): **28 of 28 tests passing**, 0 failing, 0 skipped, clean build with zero
warnings. Both previously-failing tests are resolved — see "Resolved" below.
Full run: `dotnet test E:\LlamaMCP\LlamaMCP.Tests\LlamaMCP.Tests.csproj -c Debug --no-restore`

## Done (verified working)

- `ServerConfig.cs`: JSON config (`appsettings.json` beside exe), CLI override (`--config <path>`, `-c <path>`,
  `--config=<path>`, positional path), trailing-slash trimming, blank-value fallback to defaults,
  explicit-missing-config throws `ServerConfigException`, unknown CLI args ignored, relative `LogPath`
  resolved against `AppContext.BaseDirectory`.
- Test suite scaffolding: `ServerConfigTests.cs` (22 tests), `E2EProtocolTests.cs` (JSON-RPC/MCP protocol
  tests), `TestSupport.cs`, `LiveFactAttribute.cs`. Test stack: xUnit 2.9.3 + Microsoft.NET.Test.Sdk 17.14.1.
- `LlamaMCP.Tests.csproj` contains a post-build target `LlamaMcpRemoveAppsettingsFromTestOutput`
  (`AfterTargets="Build"`) that deletes `$(OutDir)appsettings.json` / `appsettings.*.json` from the test output
  dir — **this works** (see Resolved #1). The app's own output keeps its `appsettings.json` by design.
- README.md documents build/publish, configuration, MCP client registration, tool contract, protocol details.

## Resolved — the 2 previously-failing tests (26/28 → 28/28)

### 1. `ServerConfigTests.Load_NoArgs_UsesDefaults_WhenNoConfigFileBesideExecutable` — FIXED

`Assert.False(File.Exists(ServerConfig.DefaultConfigPath))` failed because the app project's
`<None Update="appsettings.json" CopyToOutputDirectory="PreserveNewest" />` (`LlamaMCP.csproj` line 11) pushed
`appsettings.json` into the test output via the ProjectReference copy pipeline. The earlier in-test-project item
removals (`None Remove` / `Content Remove` / `CopyToBuildDirectory Remove`) could not intercept it — verified
empirically: none of those item lists ever contained the file.

**Fix (user-chosen):** post-build `<Delete>` target in `LlamaMCP.Tests.csproj`:

```xml
<Target Name="LlamaMcpRemoveAppsettingsFromTestOutput" AfterTargets="Build">
  <Delete Files="$(OutDir)appsettings.json" />
  <Delete Files="$(OutDir)appsettings.*.json" />
</Target>
```

Deterministic and verified: after clean and incremental builds, `appsettings.json` is absent from the test output
while the app output still has it (the app needs it at runtime — "keep it, always" per the user's choice).

### 2. `ServerConfigTests.Load_RelativeLogPath_ResolvesAgainstExecutableDirectory` — FIXED

The test asserted `Path.GetDirectoryName(AppContext.BaseDirectory)` (one level up: `...\bin\Debug`) against
`Path.GetDirectoryName(cfg.LogPath)` (`...\net10.0\relative`) — a genuine mismatch. The assertion now reads
`Assert.Equal(Path.Combine(AppContext.BaseDirectory, "relative", "status.log"), cfg.LogPath)` (aligned with the
README contract: relative `logPath` resolves against the executable's directory).

A second, subtler issue surfaced once the assertion was corrected: the JSON value `"relative/status.log"` uses
forward slashes, and `Path.Combine` preserves them verbatim, so production produced mixed-separator paths
(`...\net10.0\relative/status.log`) while the expectation used all backslashes. **Fix (production, user-chosen):**
`ServerConfig.ResolveLogPath` now normalizes `/` to `Path.DirectorySeparatorChar` before combining, so resolved
`LogPath` values are separator-consistent on every platform. Absolute paths are still returned verbatim.

### Follow-up cleanup — DONE

- The three CS8602 warnings (`TestSupport.cs(15,9)`, `E2EProtocolTests.cs(65,20)`, `(68,34)`) are silenced with
  null-forgiving (`!`) on the `Assert.Single`/`ToString` results; the clean build now emits **zero warnings**.
- No scratch/diagnostic files remain in the repo root (all diagnostics were written to `%TEMP%`).

## Optional follow-ups (not blocking)

- Confirm `E:\LlamaMCP\publish\` reflects the final build
  (`dotnet publish E:\LlamaMCP\LlamaMCP\LlamaMCP.csproj -c Release -o E:\LlamaMCP\publish --no-self-contained`
  per README) and that `publish\appsettings.json` exists next to the exe.
- `E2EProtocolTests.cs(80)` has a latent null-deref pattern (`response["error"]!` on a response that may lack the
  key) — harmless today because the assertion would fail loudly, but worth a guard if the suite grows.

## Notes for continuing later

- Environment: Windows, .NET 10 SDK, solution at `E:\LlamaMCP\LlamaMCP.slnx`.
- Terminal output capture (re-evaluated 2026-12-12; the old "can't be captured reliably" note was
  transient): direct capture now works for single-command calls — stdout appears in the tool result's
  terminal-content section, so the dump-to-`diag*.txt` workaround is no longer needed for simple commands.
  Two caveats remain: (1) the harness exit-code field is unreliable (reports "exited with code 1" even
  for `exit 0`) — verify command success by echoing `$LASTEXITCODE` instead of trusting the error field;
  (2) when multiple commands are batched in one call, only the final terminal screen is visible — run
  commands one-per-call, or redirect batched output to a file and read it.
- Command separator (verified 2026-12-12): this shell is **Windows PowerShell 5.1 (Desktop edition)**,
  NOT PowerShell 7. `&&`/`||` are invalid statement separators here — they throw
  `ParserError: The token '&&' is not a valid statement separator in this version`, and those parse
  failures are what spawned the extra terminal sessions. Use `;` to sequence commands; for conditional
  chaining use `A; if ($?) { B }`. (`$LASTEXITCODE` is only set by native exes such as `git`/`dotnet`,
  not by cmdlets like `Write-Output`.) `&&` chaining requires PowerShell 7+.
- The failing test at `ServerConfigTests.cs` line 73 asserts the test output dir has **no** `appsettings.json`;
  the app project's `<None Update="appsettings.json" CopyToOutputDirectory="PreserveNewest" />`
  (`E:\LlamaMCP\LlamaMCP\LlamaMCP.csproj` line 11) is what causes it to appear there despite the removal target
  in the test csproj. Deleting `LlamaMCP.Tests\bin` alone does NOT fix it — the build recreates it.
- Test count: 28 total across `ServerConfigTests.cs` + `E2EProtocolTests.cs`; `LiveFactAttribute.cs` gates tests
  that need a live llama-server backend (none skipped currently).
- No third-party runtime dependencies allowed in the app project (xUnit etc. are test-only — that's fine).
- README (E:\LlamaMCP\README.md) is the spec source of truth for config behavior; keep it in sync if the
  relative-LogPath semantics change.
- The original prompt/spec text is not saved anywhere in the repo — consider adding it (e.g. `PROMPT.md`) so the
  remaining-work items can be checked off against the original requirements.