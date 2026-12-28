# PowerShell LSP contributor instructions

## Architecture and invariants

- Keep editor-facing LSP and DAP handling in the [C# Native AOT host](src/PowerShellLsp/). Keep PowerShell engine calls and AST projection in the [PowerShell module](module/) and its [managed worker](src/DebugWorker/), which runs inside PowerShell 7.4+. Do not load the PowerShell engine in the native host.
- Keep editor traffic standard JSON over stdio. Register new LSP serialization types in the source-generated `LspJson` context in [LspTypes.cs](src/PowerShellLsp/LspTypes.cs); do not rely on reflection serialization. MessagePack is only for the [private worker protocol](src/WorkerProtocol/). Update and validate both ends of a worker schema change and update its version when changing the wire contract.
- Route static parsing through [StaticPowerShellParser](src/DebugWorker/StaticPowerShellParser.cs). Defer potentially dependency-resolving `using module`, `using assembly`, and DSC `configuration` syntax before calling the PowerShell parser, even in trusted workspaces. Do not execute scripts or load their dependencies for static analysis.
- Keep editor activation PowerShell-specific and `initialize` free of worker startup and workspace scans. Reuse snapshot analysis for document requests and keep disk scans bounded and on demand. Live completion and shared-terminal features require editor trust and stay separate from static analysis.
- Use [TextSnapshot](src/PowerShellLsp/TextSnapshot.cs) and [PositionEncoding](src/PowerShellLsp/PositionEncoding.cs) to convert PowerShell's UTF-16 AST offsets to negotiated LSP positions. Prefer open buffers over disk and reject results or edits tied to obsolete snapshots. Keep cancellation of one request separate from invalidation of shared analysis. Advertise only supported capabilities and preserve fallback responses for older clients.

## Build, test, and document changes

- Use `bun install --frozen-lockfile --ignore-scripts` and the Bun version pinned in [package.json](package.json). Run `bun run --cwd editors/vscode build` for TypeScript checking and Vite bundles; run `bun run --cwd docs build` for Astro. Use `bun.lock` as the JavaScript dependency lockfile.
- Publish the native host and managed worker together when testing server changes, with the managed output in `module/lib/` beside the published host. See the [build guide](README.md#build-and-test) for the publish commands. Pass `'-p:ErrorLog=build-errors.sarif%2Cversion=2.1'` to `dotnet build`, `dotnet publish`, and `dotnet test`.
- Add focused flow tests for changed behavior. Reuse the `NativeServer` fixture in [NativeServerTests.cs](tests/PowerShellLsp.Tests/NativeServerTests.cs) to exercise LSP over the published executable. Set `POWERSHELL_LSP_TEST_SERVER` to that executable, then run `dotnet test tests/PowerShellLsp.Tests '-p:ErrorLog=build-errors.sarif%2Cversion=2.1'` with a focused filter where appropriate. Use [Pester](tests/PowerShellLsp.Module.Tests.ps1) for the module and [Busted](editors/neovim/test/) for Neovim Lua.
- Verify editor-visible changes in VS Code first. Use `bun run --cwd editors/vscode test:acceptance` to run Mocha through Microsoft's VS Code Test CLI; do not replace it with `bun test`. For an installed run, package with [Build-VSCodeExtension.ps1](scripts/Build-VSCodeExtension.ps1), set `POWERSHELL_LSP_TEST_VSIX` to the absolute package path, and unset `POWERSHELL_LSP_SERVER`. Use the platform and runtime pins in [CI](.github/workflows/ci.yml) and the [editor smoke commands](README.md#neovim) when relevant.
- Put per-run test scratch under `artifacts/temp`, including temporary paths and `NUGET_SCRATCH` when overriding them. Remove scratch on exit; do not leave root-level test reports or use verbose Electron logs that can reveal credentials.

### Test in parallel worktrees

Give each Fleet agent or subagent its own Git worktree. Run [Test-Worktree.ps1](scripts/Test-Worktree.ps1) from that worktree, not the main checkout:

```sh
pwsh -NoProfile -File scripts/Test-Worktree.ps1
# For a focused .NET run (skips Pester):
pwsh -NoProfile -File scripts/Test-Worktree.ps1 -Filter 'FullyQualifiedName~NativeServerTests'

bun install --frozen-lockfile --ignore-scripts
pwsh -NoProfile -File scripts/Test-Worktree.ps1 -Suite VSCode -CodeVersion 1.151.1
```

The server run publishes the host and worker together before testing. The VS Code run builds the extension and uses that worktree's published server. Leave `POWERSHELL_LSP_TEST_VSIX` unset for development-mode acceptance; setting it tests the given package instead, as CI does. On headless Linux the runner starts a private Xvfb display and uses a short, per-run runtime path for Unix sockets. It cleans up its scratch under `artifacts/temp`.

Build outputs, dependencies, and VS Code Test CLI profiles are local to each worktree. Keep shared NuGet and Bun download caches at their defaults, and don't run overlapping builds or acceptance runs in the **same** worktree.
- Update the relevant [Astro feature and protocol docs](docs/src/pages/index.astro) and editor guides for user-visible changes. For startup or indexing changes, use [Measure-Initialization.ps1](scripts/Measure-Initialization.ps1) on an idle host with the [documented benchmark fixture and budgets](README.md#measure-initialization).
- Use pwsh instead of bash to prepare and run scripts where possible
- 
