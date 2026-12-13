# PLAN — LlamaMCP

Status: **28/28 tests passing**, clean build, zero warnings.
Full run: `dotnet test E:\LlamaMCP\LlamaMCP.Tests\LlamaMCP.Tests.csproj -c Debug --no-restore`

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
  third-party runtime NuGet dependencies** (BCL only). 28 tests total; `LiveFactAttribute.cs` gates tests that
  need a live llama-server backend.
- `README.md` (`E:\LlamaMCP\README.md`) is the spec source of truth for config behavior; keep it in sync.
- The original prompt/spec text is not saved in the repo — consider adding it (e.g. `PROMPT.md`).