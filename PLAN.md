# PLAN — remaining work to complete the original prompt items

Status snapshot (verified 2026-12-11): **26 of 28 tests passing**, 2 failing, 0 skipped.
Full run: `dotnet test E:\LlamaMCP\LlamaMCP.Tests\LlamaMCP.Tests.csproj -c Debug --no-restore`

## Done (verified working)

- `ServerConfig.cs`: JSON config (`appsettings.json` beside exe), CLI override (`--config <path>`, `-c <path>`,
  `--config=<path>`, positional path), trailing-slash trimming, blank-value fallback to defaults,
  explicit-missing-config throws `ServerConfigException`, unknown CLI args ignored, relative `LogPath`
  resolved against `AppContext.BaseDirectory`.
- Test suite scaffolding: `ServerConfigTests.cs` (22 tests), `E2EProtocolTests.cs` (JSON-RPC/MCP protocol
  tests), `TestSupport.cs`, `LiveFactAttribute.cs`. Test stack: xUnit 2.9.3 + Microsoft.NET.Test.Sdk 17.14.1.
- `LlamaMCP.Tests.csproj` contains a mitigation target `LlamaMcpNoTestAppsettings` intended to stop the app's
  `appsettings.json` from being copied into the test output dir — **but it does not currently work** (see below).
- README.md documents build/publish, configuration, MCP client registration, tool contract, protocol details.

## Remaining work — 2 failing tests (both root-caused)

### 1. `ServerConfigTests.Load_NoArgs_UsesDefaults_WhenNoConfigFileBesideExecutable` (line 73)

`Assert.False(File.Exists(ServerConfig.DefaultConfigPath))` fails because an `appsettings.json` **does** land in
`LlamaMCP.Tests\bin\Debug\net10.0\` (confirmed via `Test-Path ... = True`, even after deleting the whole
`LlamaMCP.Tests\bin` folder and rebuilding — the MSBuild target in the test csproj does not prevent the copy).

The existing `<None Remove>` / `<Content Remove>` / `<CopyToBuildDirectory Remove>` items in
`E:\LlamaMCP\LlamaMCP.Tests\LlamaMCP.Tests.csproj` target `LlamaMcpNoTestAppsettings` don't catch whatever
item type actually carries the file through the reference copy pipeline.

**Fix options (pick one, then verify with a clean rebuild: delete `LlamaMCP.Tests\bin` + `obj`, re-run tests):**
- Inspect the real item type with `dotnet msbuild E:\LlamaMCP\LlamaMCP.Tests\LlamaMCP.Tests.csproj -getItem:None;Content;CopyToBuildDirectory`
  filtered for `appsettings.json`, then remove that item type after `ResolveProjectReferences`
  (the app project copies it because of `<None Update="appsettings.json" CopyToOutputDirectory="PreserveNewest">`
  in `E:\LlamaMCP\LlamaMCP\LlamaMCP.csproj` line 11).
- Alternative: in the app csproj, only copy `appsettings.json` to output for publish builds
  (e.g. gate the `<None Update>` item behind a condition) and let tests rely on absence-of-file.
- Alternative: change the test premise — instead of asserting the file is absent, point the config lookup at a
  guaranteed-empty directory (requires making `DefaultConfigPath`/base dir injectable or a test hook).

### 2. `ServerConfigTests.Load_RelativeLogPath_ResolvesAgainstExecutableDirectory` (line 183)

Expected: `...\bin\Debug` (one level up) — Actual: `...\bin\Debug\net10.0\relative`.

`ServerConfig.ResolveLogPath` (`E:\LlamaMCP\LlamaMCP\ServerConfig.cs` lines 130–131) does
`Path.Combine(AppContext.BaseDirectory, logPath)` yielding `...\net10.0\relative\status.log` — correct per README.
The **test's first assertion (line 183) is wrong**: it compares `Path.GetDirectoryName(AppContext.BaseDirectory)`
(strips the trailing separator, losing one level: `...\bin\Debug`) against `Path.GetDirectoryName(cfg.LogPath)`
(= `...\net10.0\relative`). Fix: replace line 183 with
`Assert.Equal(Path.Combine(AppContext.BaseDirectory, "relative", "status.log"), cfg.LogPath)`
(or drop it; line 184 already pins the combined value modulo the separator quirk).

Also audit the same trailing-separator pattern in `Load_ExplicitConfigFile_AppliesValues`
(`ServerConfigTests.cs` line ~53 uses `Path.GetDirectoryName(AppContext.BaseDirectory)` too — it passes today
only coincidentally; align both tests to the same rule).

### 3. Follow-up cleanup after tests go green

- Three CS8602 "Dereference of a possibly null reference" warnings:
  `E:\LlamaMCP\LlamaMCP.Tests\TestSupport.cs(15,9)` and `E2EProtocolTests.cs(65,20)` and `(68,34)` —
  silence with null-forgiving/`Assert.NotNull` guards or enable clean warnings.
- Delete the scratch diagnostic files at the repo root before committing:
  `diag.txt`, `diag2.txt`–`diag10.txt`, `test-output.txt`, `build.log` (add `diag*.txt`/`test-output.txt`
  to `.gitignore` or just remove them).
- Confirm `E:\LlamaMCP\publish\` contents reflect the final build
  (`dotnet publish E:\LlamaMCP\LlamaMCP\LlamaMCP.csproj -c Release -o E:\LlamaMCP\publish --no-self-contained`
  per README) and that `publish\appsettings.json` exists next to the exe.

## Notes for continuing later

- Environment: Windows, .NET 10 SDK, solution at `E:\LlamaMCP\LlamaMCP.slnx`. Terminal output can't be captured
  reliably via shell integration — dump command output to a file and read it (that's what the `diag*.txt` files are).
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