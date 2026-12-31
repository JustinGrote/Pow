# PowerShell LSP

An early PowerShell 7.4+ language server with a C# Native AOT host and a lazily started PowerShell module. It supports incremental synchronization, pull diagnostics with push fallback, function outlines, folding, semantic highlighting, document-local function navigation, and standalone script debugging. In trusted VS Code workspaces, an extension-owned terminal also supports live completion and debugger attach.

## Build and test

Use the .NET SDK selected by `global.json`, PowerShell 7.4+, Pester 6.3.0, Bun 1.5.0, and the [.NET Native AOT prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites) for your platform. Bun installs dependencies from `bun.lock` and runs TypeScript, extension bundles, Astro, VSIX packaging, and the VS Code Test CLI; no separate Node.js installation is needed for these commands. The extension and its Mocha tests still run in VS Code's own Node.js extension host. On Linux, the obsolete-request flow test uses Python 3; run the VS Code test command under `xvfb-run` if there is no display.

The [development container](.devcontainer/devcontainer.json) installs the core Linux toolchain and runs the same dependency setup used by CI and GitHub Copilot's Actions environment. Rebuild the container after changing its tool versions; keep them aligned with `global.json` and `package.json`. Neovim integration and Zed builds and smoke tests require additional editor-specific tools.

```sh
dotnet publish src/PowerShellLsp -c Release -o artifacts/server '-p:ErrorLog=build-errors.sarif%2Cversion=2.1'
dotnet publish src/Pow -c Release -o artifacts/server/module/lib '-p:ErrorLog=build-errors.sarif%2Cversion=2.1'
export POW_TEST_SERVER="$PWD/artifacts/server/pow"
dotnet test tests/PowerShellLsp.Tests '-p:ErrorLog=build-errors.sarif%2Cversion=2.1'
pwsh -NoProfile -Command 'Invoke-Pester -Configuration @{ Run = @{ Path = "./tests/PowerShellLsp.Module.Tests.ps1"; Exit = $true } }'

bun install --frozen-lockfile --ignore-scripts
bun run --cwd editors/vscode build
export POW_SERVER="$POW_TEST_SERVER"
bun run --cwd editors/vscode test:acceptance
bun run --cwd docs build
```

CI and `Test-Worktree.ps1` run the `trusted`, `restricted`, and `workspace-diagnostics`
VS Code suites as separate jobs. Use `-Label trusted`, `-Label restricted`, or
`-Label workspace-diagnostics` when reproducing one suite locally.

On Windows, use the `.exe` path and set environment variables with `$env:`. Keep `module/` next to the executable. `POW_PWSH` optionally sets the path to the PowerShell executable.

Building the host downloads pinned, prebuilt tree-sitter libraries and places them next to the executable; keep them there too. See [TreeSitter.targets](src/PowerShellLsp/TreeSitter.targets).

The VS Code tests use Mocha through `@vscode/test-cli`. To run or debug them from the [Extension Test Runner](https://marketplace.visualstudio.com/items?itemName=ms-vscode.extension-test-runner), build the extension and open [editors/vscode](editors/vscode) in VS Code with `POW_SERVER` set. Select the trusted, restricted, or workspace-diagnostics profile in the Testing view, or use **Test: Run Test at Cursor** or **Test: Debug Test at Cursor** from the TypeScript test file. The CLI runs all profiles by default and fails if a selected profile runs no tests. If the test bundles are missing, build the extension before running acceptance.

The test host clears the standard GitHub CLI token variables. Avoid verbose VS Code launch logs in a shell with other credentials; Electron can log its startup environment.

For Fleet or subagent runs, see [parallel worktree testing](AGENTS.md#test-in-parallel-worktrees).

### Install and verify the VS Code extension

After publishing the native host and binary PowerShell module, run `pwsh -NoProfile -File scripts/Build-VSCodeExtension.ps1` on the target platform. Install the resulting VSIX from `artifacts/vscode` with **Extensions: Install from VSIX**. The VSIX includes the native server and module; only `pwsh` must already be on the extension host's `PATH`.

To run the same Mocha suite against the installed package, unset `POW_SERVER` and set `POW_TEST_VSIX` to the absolute VSIX path before running `bun run --cwd editors/vscode test:acceptance`. The runner installs the VSIX into its test profile rather than loading the workspace copy of the extension.

The GitHub Actions workflow builds the native host and VSIX on Linux, macOS, and Windows. Each runner tests PowerShell 7.4.22 and 7.7.1 with VS Code 1.151.1. Only the PowerShell 7.7.1 runs upload the VSIX, named by runner and runtime version. It verifies the official PowerShell archive before using it. The workflow can also be started manually with **Run workflow**.

The [CI workflow](.github/workflows/ci.yml) builds and tests the installed package on Linux, macOS, and Windows runners and uploads the VSIX after the tests pass. It can also be started manually from the Actions tab.

### GitHub release deployment

Each push to `main` builds Linux, macOS, and Windows VSIX packages for x64 and arm64, runs CI, and creates a prerelease draft GitHub release with all six VSIX artifacts. Draft tags use CalVer and beta numbering, such as `v2026.12.1-beta1` and `v2026.12.1-beta2`. The patch increments for later releases in the same month; a month change resets the patch to `1`, such as `v2026.12.1` to `v2027.1.1`.

Change a beta draft's prerelease checkbox from enabled to disabled to promote it. The promote-draft workflow retags it as the matching stable CalVer tag, rebuilds and tests all six platform packages, regenerates notes, and replaces the draft assets.

Publishing the draft release triggers [.github/workflows/deploy.yml](.github/workflows/deploy.yml). The workflow downloads the attached VSIX packages and publishes them to the Visual Studio Marketplace and Open VSX. GitHub Actions deployment environments named `Visual Studio Marketplace - pow.pow` and `Open VSX - pow.pow` record the separate target results and link to their registry pages.

One-time setup:

1. In the repository, open **Settings > Environments** and create `Visual Studio Marketplace - pow.pow` and `Open VSX - pow.pow`. Set the environment display URLs to `https://marketplace.visualstudio.com/items?itemName=pow.pow` and `https://open-vsx.org/extension/pow/pow`.
2. For a protected deployment, add the required reviewers to each environment. This approval step is optional but recommended.
3. Sign in to the [Visual Studio Marketplace publisher management page](https://marketplace.visualstudio.com/manage), open the `pow` publisher, and select **Trusted Publishing**.
4. Create a Marketplace policy named `Pow release`, with repository owner `justingrote`, repository `pow`, workflow filename `deploy.yml`, and environment `Visual Studio Marketplace - pow.pow`.
5. Own the `pow` namespace on Open VSX and register a trusted publisher for repository `justingrote/pow`, workflow `.github/workflows/deploy.yml`, and environment `Open VSX - pow.pow`.
6. Before publishing a draft for the first time, run the workflow once within the trusted-publisher activation window required by the registry.
7. Review a draft release in **Releases**, optionally edit the generated notes, assign or confirm the tag, and select **Publish release**.

The workflows do not store Marketplace or Open VSX credentials. The publishing jobs request GitHub OIDC tokens and require the Trusted Publishing policies above. If either policy is missing or the repository/workflow/environment names differ, publishing fails and that GitHub environment records the failure.

In a trusted workspace, run **Pow: Open Shared Terminal** to opt into live completion or attach the debugger to the same runspace. See the [VS Code extension guide](editors/vscode/README.md) for setup, profile settings, and limits.

### Workspace diagnostics and Specter rules

Diagnostics include syntax errors and findings from the vendored [Specter](src/Specter/README.md) analyzer. By default, the server offers workspace pull diagnostics, so the Problems view also covers unopened PowerShell files. To analyze only open files, set `"pow.workspaceDiagnostics": false` in VS Code and reload the window. Other LSP clients can send `"initializationOptions": { "workspaceDiagnostics": false }` on `initialize`. Workspace diagnostics require a client that advertises `textDocument.diagnostic` and `workspace.diagnostics` and sends `workspace/diagnostic` requests.

The server scans only in response to that request. It uses unsaved workspace buffers in preference to disk, skips symlinks for disk analysis, and shares the workspace search scan limits (up to 512 files, 256 KiB per file, 8 MiB total). It does not import referenced modules or run scripts.

Run **Pow: New Specter Configuration** in VS Code to create `specter.json` with a `$schema` pointing to the [repository schema](schemas/specter.schema.json). Pow discovers `specter.json` (preferred) or `specter.psd1` in each workspace root. Set `pow.specter.configurationPath` to use a different file; relative paths resolve against each workspace root. Other clients can send `specterConfigurationPath` in initialization options or `workspace/didChangeConfiguration` settings. Without a workspace, discovery searches the saved script's directory and its parents.

Configurations are read afresh for each analysis or formatting operation, including when the script has not changed. A workspace diagnostic scan captures settings once for all its files; multi-range formatting also uses one snapshot. PSD1 configurations must contain a static hashtable and are never executed. `Rules` accepts fully qualified names such as `"PS/AvoidUsingCmdletAliases": { "Enable": false }` and `"PS/UseConsistentIndentation": { "IndentationSize": 2, "UseTabs": false }`. Custom `RulePaths` in the configuration run only when runspace rules are explicitly enabled in a trusted client.

For `.ps1`, `.psm1`, and `.psd1` files, [EditorConfig Core .NET](https://github.com/editorconfig/editorconfig-core-net) resolves `.editorconfig` inheritance, matching sections, and `root = true`. Formatting honors `indent_style`, `indent_size`, `tab_width`, and `trim_trailing_whitespace`. The corresponding `powershell_` properties override the generic properties, and explicit Specter rule settings override EditorConfig. Otherwise formatting uses the editor's indentation options. These indentation and trailing-whitespace settings also configure analysis rules. Formatting resolves colliding corrections in sequential, syntax-checked passes rather than rejecting valid scripts with overlapping-edits errors. Encoding, line-ending conversion, and final-newline insertion are not performed.

Specter rules that do not need a PowerShell runspace run in the existing static analysis worker (`Start-StaticWorker`) on a static parse, without creating a runspace; the native host does not load PowerShell or Specter. Built-in rules that read files from disk instead of the buffer (`UseBOMForUnicodeEncodedFile`, `UseUTF8EncodingForHelpFile`, `UseToExportFieldsInManifest`, `DscTestsPresent`, `DscExamplesPresent`, and `UseIdenticalMandatoryParametersForDSC`) are skipped. Rules that need a runspace run only after the client sends `powershell/setRunspaceRules` with `{ "enabled": true, "rulePaths": [...] }`; VS Code does this from `pow.analysis.enableRunspaceRules` and `pow.analysis.customRulePaths` in trusted workspaces. Those rules run in a separate `Start-RuleWorker` PowerShell process. Rule paths must be absolute. Every rule from a custom path runs in the rule worker, so the static worker never loads user code. Specter's `[RequiresRunspace]` attribute marks compiled rules that need a runspace; PowerShell rule modules always count as needing one.

### Neovim

Add `editors/neovim` to your runtime path and use a Neovim version with `vim.lsp.enable`. The server starts only for PowerShell buffers. For standalone script debugging, call `require('powershell_lsp').setup_dap()` after loading `nvim-dap`.

On Neovim 0.13 or newer, open a saved PowerShell script in a local LSP workspace (the default root marker is `.git`). Once the server attaches, run `:PowerShellLspTerminal` and approve Neovim's directory trust prompt if needed. This opens a terminal split in the workspace with `-NoProfile`. Press `i` to enter terminal mode. Functions and variables you define there are available to LSP completion; their names are cached, so they complete even while the terminal is busy. Opening a script or trusting a directory alone never starts the terminal.

To debug in that same runspace, load `nvim-dap`, set a breakpoint in a saved script, and run `:PowerShellLspAttach` from a PowerShell buffer in the same workspace. Then execute the script in the terminal. Use `require('dap').disconnect({ terminateDebuggee = false })` to detach without closing the terminal. This is separate from the standalone launcher and doesn't require `setup_dap()`.

Run `:PowerShellLspTerminal` again from the workspace to show the existing terminal. Type `exit` in the terminal, wipe its buffer, or run `:trust ++remove /path/to/workspace` to close it. Changes to Neovim's trust database or LSP detach from the buffer that opted in also close the terminal and restore static completion; the editor does not re-prompt or restart it automatically.

While waiting for shared-terminal completion, static suggestions arrive within about 850 ms and LSP work-done progress reports the delay. Neovim warns when the wait times out. Set `vim.g.pow_shared_terminal_timeout` before opening the terminal to change the wait in seconds (default 5, range 1 to 60). Late results are reused only for matching buffers; already-running completers are not forcibly stopped.

With `POW_SERVER` set as above and `NVIM_DAP_PATH` pointing to your `nvim-dap` checkout, run the headless tests from the repository root. The shared terminal test uses isolated Neovim state and is verified with Neovim 0.13 and `nvim-dap` 0.10.0 on Linux.

```sh
nvim --headless -u NONE -l editors/neovim/test/static.lua
nvim --headless -u NONE -l editors/neovim/test/debug.lua
bash editors/neovim/test/terminal.sh
```

Run the unit tests with [Busted](https://lunarmodules.github.io/busted/), without Neovim or `nvim-dap`:

```sh
busted --lpath='./editors/neovim/lua/?.lua;./editors/neovim/lua/?/init.lua' editors/neovim/test
```

### Zed

Build the extension package on Linux x64 with `pwsh -NoProfile -File scripts/Build-ZedExtension.ps1`. It compiles the C# Native AOT WASI component for Zed's stable 0.6.0 extension ABI and builds a pinned PowerShell grammar. The package is separate from the native host and module built above.

Copy the contents of `artifacts/zed-extension` into `extensions/installed/pow` under your Zed data directory, or under a fresh directory passed to `zed --user-data-dir`. Start Zed 1.33 with the native executable's directory on its `PATH`; retain the adjacent `module/` and keep `pwsh` on `PATH`. Trust the workspace if you want Zed to start the language server and debugger. Do not install the community PowerShell extension alongside this one, since both register the same language.

For standalone debugging, add a scenario to `.zed/debug.json`:

```json
[
  {
    "label": "Debug PowerShell script",
    "adapter": "pow",
    "request": "launch",
    "script": "$ZED_WORKTREE_ROOT/example.ps1"
  }
]
```

Set a line breakpoint in the saved script, then select the scenario with **debugger: start**. The extension runs the same native binary as a DAP adapter. The generic new-process dialog and attach are not supported. The Linux smoke driver is `bash editors/zed/test/smoke.sh artifacts/zed-extension artifacts/server/pow`; it requires Zed, `xvfb-run`, `xdotool`, and a Vulkan driver. This flow is verified with Zed 1.33.0 on Linux.

## Measure initialization

Download and unpack a pinned [PSES release](https://github.com/PowerShell/PowerShellEditorServices/releases), then run:

```sh
pwsh -NoProfile -File scripts/Measure-Initialization.ps1 \
  -ServerPath artifacts/server/pow \
  -PsesStartScript /path/to/PowerShellEditorServices/Start-EditorServices.ps1 \
  -OutlineFixture tests/fixtures/benchmark.ps1
```

The script reports p50/p95 launch-to-initialize latency with a fresh process, a warm filesystem, no workspace, and one uncounted warm-up per server. With `-OutlineFixture`, it also measures time to the first nonempty outline both from opening the script and from process launch, including deferred worker startup. Add `-WorkspaceFiles 64` to separately measure the first and repeated workspace-symbol query with 64 generated scripts. Both queries must return the expected symbol from an unopened file. Add `-EditBurstSize 32` to measure time from the first and last of 32 incremental edits until the native server returns an outline for the final buffer, after warming the worker on a generated 128-function script. Add `-StandaloneDebug` to measure the native adapter's initialization, first verified breakpoint stop, and first stopped-frame expression. The script validates shutdown or disconnect on each sample. It does not measure editor activation or shared-terminal debugging.

On a controlled runner comparable to the documented Linux benchmark, add `-WorkspaceFiles 64 -Iterations 20 -AssertBudget` to enforce native p95 budgets: 25 ms to initialize, 900 ms to the first outline from process launch, and 900 ms / 2 ms for cold / warm workspace search. Shared hosted CI does not enforce these wall-clock budgets.

Use `-WorkspaceFiles 512` without `-AssertBudget` to measure search at the file-count limit. For unopened files, the static worker extracts function symbols in compiled code after the same parser preflight. Initialization still starts neither the worker nor the index, and the scan limits and results are unchanged.

For a standalone debugger comparison, combine `-StandaloneDebug`, `-PsesStartScript`, and `-Iterations 20`. The benchmark alternates the native adapter and the PSES debug-only stdio host, verifies that both stop at the same breakpoint and return the same top-frame variable through Watch, and checks that both acknowledge disconnect. The harness stops PSES after disconnect because it leaves its host running. This does not measure editor activation or the shared terminal.

For an editor-independent shared-terminal comparison on Linux with `tmux`, use `-SharedTerminal -PsesStartScript /path/to/PowerShellEditorServices/Start-EditorServices.ps1 -Iterations 20` as a separate scenario. Both targets must accept a real terminal command, complete the variable defined by it, hit the same saved-script breakpoint when run from the terminal, and return the same value through Watch. Use the same `-PowerShellPath` for both. The harness uses fresh private sessions without profiles and does not measure editor activation, resume, or detach.

On Linux with Python 3, run `pwsh -NoProfile -File scripts/Measure-Initialization.ps1 -ServerPath artifacts/server/pow -ObsoleteWork -Iterations 20` as a separate scenario. It holds a warmed worker's real outline reply and measures how quickly cancellation with numeric and string request IDs returns `RequestCancelled`, without losing that analysis for another request. It also measures recovery after 16 incremental edits, verifying that the obsolete outline and workspace search report `ContentModified`. The recovery timing includes the controlled release of the obsolete reply; it is not ordinary typing latency.

On Linux with readable `/proc` process statistics, run `pwsh -NoProfile -File scripts/Measure-Initialization.ps1 -ServerPath artifacts/server/pow -LinuxResources -Iterations 5 -ResourceRounds 60` for a JSON report. It measures CPU time and proportional set size (PSS) for the server and its descendants while idle and during paced edits to a 128-function buffer. The reported peak is the highest sampled PSS, not a memory high-water mark. The client and editor are not counted.

Add `-CgroupPeak` on Linux with a systemd user manager and the cgroup v2 memory controller to also report `CgroupMemoryPeakBytes`. Each run puts only the server and its descendants in a fresh user scope, and measures the kernel-accounted high-water mark from launch through the measured workload, before shutdown. It includes memory charged to the scope, such as file cache and kernel memory; shared pages charged elsewhere are not counted. This is not a PSS peak. If a launcher such as Snap moves the worker to another scope, pass the actual PowerShell binary with `-PowerShellPath`.

To measure the user-visible first diagnostic in VS Code, run the lazy-open acceptance test against the installed package in a fresh Extension Development Host for each sample. On Linux, after building the VSIX:

```sh
unset POW_SERVER
export POW_TEST_VSIX="$PWD/artifacts/vscode/pow-0.1.0-linux-x64.vsix"
export POW_TEST_TIMINGS=1
xvfb-run -a bun run --cwd editors/vscode test:acceptance --label trusted --fgrep "opens lazily"
```

The `open-to-diagnostic-ms` sample includes extension activation, server launch, worker startup, and delivery of a diagnostic for an untitled buffer. It does not include VS Code's window startup or VSIX installation. Keep the VS Code and PowerShell versions fixed, exclude a warm-up run, and run samples without other builds or tests.

With the same environment variables, use the following command once per fresh Extension Development Host to measure the shared terminal and debugger:

```sh
xvfb-run -a bun run --cwd editors/vscode test:acceptance \
  --code-version 1.151.1 --label trusted \
  --grep 'uses isolated completion|attaches to the owned terminal'
```

This measures opening a new shared terminal until a real command writes a marker (including readiness polling), one live completion from that terminal, debugger attach through configuration, and dispatch-to-first-stop after attach. The language server is already warm, terminal profiles are disabled, and only successful flows produce samples. Report failed runs separately.
