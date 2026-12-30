# Pow for VS Code

Open a `.ps1`, `.psm1`, or `.psd1` file to start the language server. Opening other languages does not start it. Pow needs PowerShell 7.4 or newer. If the official PowerShell extension is enabled, disable one extension in the workspace so only one language server runs.

Run **Pow: Install PowerShell**, or open the PowerShell language status menu (`{}` in the status bar) and choose **Select or Install PowerShell**. **GitHub Latest** appears first and highlights the release [GitHub marks as latest](https://github.com/PowerShell/PowerShell/releases/latest) when it is compatible. **Stable**, **LTS**, and **Preview** follow and use the versions in [PowerShell's official release metadata](https://raw.githubusercontent.com/PowerShell/PowerShell/refs/heads/master/tools/metadata.json). You can also pick a specific stable version. Pow requires PowerShell 7.4+ and a matching archive for the extension host's OS and architecture. It verifies the download and extracts the official ZIP (Windows) or tarball (macOS and Linux) into extension storage without changing `PATH` or requiring administrator privileges. Extraction uses the host's built-in `tar`.

Use **Pow: Select PowerShell** or the same language status menu to switch between downloaded versions, PowerShell executables found on `PATH` or in standard install directories, and the default (`POW_PWSH`, if set, otherwise `pwsh` on `PATH`). Select local PowerShell 7.4 or newer. Selecting or installing a runtime restarts Pow's language server without reloading VS Code. Pow remembers the selection and uses it for new debug launches. An open Pow shared terminal is replaced, so its variables, running commands, and attached debug session do not carry over. In a remote window, these actions use the remote extension host.

The extension provides syntax diagnostics, function outlines, folding, expand selection, semantic highlighting (including statement labels, when supported by the theme), and navigation and completion for simple calls to functions in the same unsaved or saved document.

Semantic highlighting arrives in two passes: a fast [tree-sitter](https://github.com/airbus-cert/tree-sitter-powershell) result first, then the PowerShell parser's result. To highlight with tree-sitter only, set `"pow.semanticHighlighting.usePowerShellParser": false`. The change applies immediately.

Use the folding controls to collapse a multiline `<# ... #>` comment, including comment-based help. The opening and closing lines must not contain code next to the comment.

The Problems view shows syntax errors and [Specter](https://github.com/rjmholt/Specter) lint findings for open buffers and, by default, for unopened `.ps1`, `.psm1`, and `.psd1` workspace files. After you open a PowerShell buffer, VS Code requests a bounded workspace scan and refreshes results as files change. Unsaved buffers take precedence over disk. To analyze only open files, set `"pow.workspaceDiagnostics": false` and run **Developer: Reload Window**. The scan does not run scripts or import referenced modules.

Run **Pow: New Specter Configuration** to create and open `specter.json` with schema-backed IntelliSense. Existing files are never overwritten. Pow discovers `specter.json` (preferred) or `specter.psd1` in each workspace root, or uses `pow.specter.configurationPath` (relative paths resolve against each root). Settings refresh on each analysis or formatting request, even without a script edit; a workspace diagnostic scan reads them once for the whole scan. PSD1 settings must be a static hashtable, not executable code.

Use `Rules` to configure rules, for example `"PS/AvoidUsingCmdletAliases": { "Enable": false }` or `"PS/UseConsistentIndentation": { "IndentationSize": 2, "UseTabs": false }`. `.editorconfig` inheritance and PowerShell filename sections support `indent_style`, `indent_size`, `tab_width`, and `trim_trailing_whitespace` for `.ps1`, `.psm1`, and `.psd1`. Corresponding `powershell_` keys take precedence over generic keys; Specter rule properties take precedence over EditorConfig, then the editor's indentation options. Encoding, line-ending conversion, and final-newline insertion are not changed.

Specter rules that need no PowerShell runspace run in the language server's static analysis worker, without a runspace. To also run rules that need a runspace, including PowerShell custom rule modules, enable `"pow.analysis.enableRunspaceRules": true` in a trusted workspace and list module or assembly paths in `"pow.analysis.customRulePaths"`. Relative paths resolve against the first workspace folder. These rules, and every rule loaded from a custom path, run in a separate PowerShell worker; PowerShell rule functions run there with restricted commands. After editing a custom rule, change either setting (or turn runspace rules off and on) to restart the worker and reload it. Turning runspace rules off stops the worker.

Use Ctrl+click (Cmd+click on macOS) to open a linked dependency from a saved script. Links cover `. "$PSScriptRoot/file.ps1"` and `& "$PSScriptRoot/file.ps1"`. The server does not load the target or evaluate computed paths.

When you rename or move one `.ps1` file inside the workspace from VS Code, matching simple `$PSScriptRoot` links in other open files can update automatically. Save the edited callers. Closed files, links inside the moved script, symlinks, computed paths, and folder or batch renames are not updated.

If a buffer may contain `using module`, `using assembly`, or a DSC `configuration`, the Problems view explains why parsing was skipped. Static features, indexing, formatting, and live completion are unavailable for that buffer. Matching words in comments or strings can also trigger the check. It applies even in trusted workspaces.

For a call to a uniquely named function declared at script level in the same file, place the cursor on a named argument such as `-Name` and run **Trigger Parameter Hints**. It shows the declared parameters and highlights the one you selected. An unmatched named argument can show the signature without highlighting a parameter. The same command works inside simple positional literals such as `'apple'` and `42` in `Show-Pair 'apple' 42`. It does not guess bindings for positional expressions, advanced signatures, aliases, or abbreviations.

Hover over a full named argument such as `-Name` to see the local function and parameter names, or use **Go to Definition** to jump to `$Name` in the declaration. Matching is case-insensitive and excludes the colon and value. Both features work in Restricted Mode.

**Go to Definition** also jumps from a plain `$Name` use to its explicit parameter declaration, either in the same function body or at the top level of the same script. Nested scopes, scoped variable names, and splats are not resolved.

Use **Find All References** on `$Name` in the parameter declaration or on `-Name` at a call site. References and editor highlights show the declaration and matching exact named arguments in the current buffer, including unsaved edits. They do not include variable reads inside the function body, aliases, abbreviations, or calls the server cannot resolve statically.

Use **Go to Symbol in Workspace** and start typing a function, class, or enum name to find declarations across open documents and local workspace PowerShell files. Unsaved buffers take precedence. The index is built on demand without executing scripts.

On a PowerShell class name or an explicit type reference such as `[Child]`, use **Go to Implementation** to find its direct subclasses in the same buffer. **Find References** and document highlighting find explicit uses of local classes and enums. These features do not search for imported or .NET types.

Use **Rename Symbol** on a function declaration or its bare call in a script or untitled buffer to update the same document. Choose a verb-noun name. The server declines renames when it finds a conflict, another unresolved mention, or a dynamic invocation it cannot account for. It does not rename exports or callers in other files.

Use **Format Document** or **Format Selection** to apply Specter's runspace-free formatting rules, including indentation, whitespace, brace placement, casing, and trailing-whitespace cleanup. Indentation follows Specter settings, EditorConfig, or the editor's tab settings, in that order. Set `pow.formatting.preset` to `OTBS`, `Allman`, or `Stroustrup` for a brace style like the PowerShell extension's `powershell.codeFormatting.preset`. A top-level `"Preset"` in the Specter configuration takes precedence over the setting, and explicit rule properties override either preset. Colliding rule corrections are applied in sequential, syntax-checked passes. Formatting uses static analysis and does not execute scripts or load modules; rules that require a PowerShell runspace are skipped.

Use **Quick Fix** on a Specter diagnostic to apply a correction when the rule provides one. On a lone missing delimiter diagnostic, **Quick Fix** can also insert a closing brace, parenthesis, or index bracket at the end of the file. The server checks that the delimiter edit clears the error; review the placement before keeping it.

On the declaration name of a unique script-level function, choose **Refactor → Add comment-based help**. The help block includes `.SYNOPSIS`, `.DESCRIPTION`, a `.PARAMETER` entry for each declared parameter, an `.EXAMPLE` prefilled with the function name, and `.NOTES`. Fill in each field, pressing **Tab** to move to the next one. The refactoring also offers a link to the PowerShell comment-based help guide. The action is not offered when existing comments or the declaration's placement make the edit uncertain.

Type a snippet prefix such as `function-advanced`, `param-block`, `parameter`, `class`, `enum`, `trycf`, `switch`, `foreach`, `foreach-object`, `splat`, `region`, `here-string`, `pscustomobject`, `describe`, `it`, `manifest`, `shouldprocess`, or `using-namespace`, or run **Snippets: Insert Snippet**. Region, try, here-string, `foreach`, and advanced function snippets wrap the selected text. Snippets work in Restricted Mode and do not need the language server.

With inline suggestions enabled, type a unique prefix of a function defined in the current script at a command position. Accept the inline text with **Tab**. These suggestions use the current buffer, not the live PowerShell session.

## Live completion

When a client advertises `completionList.itemDefaults` with `editRange`, a completion result with multiple suggestions shares one replacement range if all the edits use it. Other results keep their per-item edits.

In a trusted workspace, the first completion request starts a separate PowerShell process without profiles. That request allows extra time for the process to start and discover commands. PowerShell's completion API uses the current buffer, including unsaved edits, to suggest variables, members after `.`, commands and properties in pipelines, parameters, and paths relative to the file. Set `pow.enableIsolatedCompletion` to `false` to disable this background process.

Run **Pow: Open Shared Terminal** to complete from the terminal instead. Define a function or variable at its prompt, then trigger suggestions in a PowerShell editor. The terminal caches the names of its global variables and loaded functions, aliases, and cmdlets, and answers those requests from the cache, even while it is busy. It also offers argument values from `ValidateSet`, enum parameters, compiled argument completers, and `ArgumentCompletions` without running anything in the session; script-block completers, including `Register-ArgumentCompleter`, still run there. Applications, `PATH` scripts, and commands from unloaded modules appear only when no cached name matches. Other requests, such as parameters, members, and paths, run PowerShell's completion in the session and are reported with their purpose in the **Pow** output log. A busy terminal never falls through to a different runspace. Closing the terminal restores the background mode if enabled.

Variable suggestions distinguish **Variable in this document** from **PowerShell session**. A document declaration visible from the cursor takes precedence over a session variable with the same name. Literal dot-sourced blocks (`. { ... }`) share the enclosing scope for this lookup.

Suggestions and hover show the description of a session variable, function, or alias when it has one (for example `Set-Alias -Description`). This works with the shared terminal or the background mode; hover can start the background process.

Hover over a cmdlet, function, or alias that is not declared in the file to see its syntax for each parameter set, its synopsis, its module, and a link to its online help. Synopses come from comment-based help or locally installed help; Pow never runs `Update-Help` or downloads help. Selecting a suggested command shows the same synopsis and syntax. In a call to such a command, **Trigger Parameter Hints** shows one signature per parameter set and highlights the parameter at the cursor. Run **Pow: Show Help** (`Ctrl+F1`) to open the online help of the command at the cursor. In the shared terminal, hover answers only from the cache; parameter hints and **Show Help** can look up an unloaded command in the session, which may import its module, and give no result while the terminal is busy.

After 500 ms of waiting, VS Code shows window progress. Static suggestions arrive within about 850 ms while the session request continues in the background. A late result can serve the next completion request if the buffer still matches, including more characters typed in the same word. `pow.sharedTerminal.timeout` sets the overall wait (default 5 seconds, range 1 to 60). On timeout, pending work is cancelled and a brief status-bar message suggests checking whether the terminal is busy; repeated typing does not repeatedly notify during the same busy period. Already-running completers are not forcibly stopped, to avoid interrupting your script. Specter runspace rules run in a separate worker and never wait for this terminal.

Press **F8** in a PowerShell editor, or choose **Run Selection** from its context menu, to run the selected text in the shared terminal. With no selection, the current line runs. Multiple selections run together in document order. If the shared terminal is not open, Pow opens it first and keeps focus in the editor. Multiline code runs as one unit, through VS Code shell integration when the terminal reports it or otherwise as a single dot-sourced script block, so definitions stay available at the prompt and for completion. Run Selection requires a trusted workspace.

The shared terminal loads the normal PowerShell console profiles by default. Set `pow.loadTerminalProfiles` to `false` before opening it to skip them. PowerShell can load modules and run custom completers in either live mode. A slow completer can delay the terminal prompt even after the editor falls back to static suggestions. Restricted Mode never uses live completion.

The shared terminal defines `$psEditor` with the same shape as the PowerShell extension's object. For example, `$psEditor.Workspace.OpenFile('./example.ps1')` opens an existing local file, `$psEditor.GetEditorContext().CurrentFile.InsertText('text')` replaces the selection in the active editor, and `$psEditor.Window.ShowInformationMessage('done')` shows a notification. `Workspace` also has `NewFile`, `CloseFile`, `SaveFile`, `Path`, and `Paths`; `Window` has warning, error, and status bar messages; the editor context has `SelectedRange`, `CursorPosition`, `SetSelection`, `GetText`, `Save`, and `SaveAs`. Positions are 1-based. A context is a snapshot, so get a new one after each edit; edits to a buffer that changed since then fail. Paths are literal and relative to the terminal's current directory. `Register-EditorCommand`, network paths, and non-filesystem providers are not supported.

## Debug a saved script

In a trusted workspace, select **Debug PowerShell Script** in Run and Debug. Set a line breakpoint before launching. Use the call stack and Variables view to inspect a stopped frame, or add a simple variable such as `$word` to Watch. Watches do not run commands or evaluate arbitrary expressions.

Set **Editor: Inline Values** to **On** to see plain variables such as `$word` on the stopped line. VS Code looks up their current values in the selected stack frame; expressions, scoped names, and splats are not evaluated. For deep call stacks, VS Code loads more frames as needed in **Call Stack**.

In a standalone debug launch, expand a one-dimensional, zero-based array in **Variables** or **Watch**. VS Code groups large arrays into expandable index ranges. The debugger returns at most 256 elements per request and supports up to 256 distinct arrays per stop. Clients without paging see only the first 256 elements. The debugger does not evaluate object properties or expand arbitrary collections.

While stopped in the top stack frame, use the Debug Console to evaluate expressions such as `$word + ' suffix'`, `$count + 1`, or `$items[0]`. This works in standalone and shared-terminal sessions. Commands, assignments, and explicit method calls are not supported in the Debug Console. Evaluation is not sandboxed: operations on objects from the script may still run code. To enter commands in the shared terminal, first resume to its prompt.

Standalone launch uses a separate PowerShell process without profiles. To pass script parameters, add an `args` array to your launch configuration, such as `"args": ["my folder", ""]`. Each entry is a literal positional string; PowerShell does not parse the entries as commands or named parameters.

To run the same saved script without debugging, select **Debug PowerShell Script** and choose **Run > Run Without Debugging** (`Ctrl+F5` by default on Windows and Linux). The script runs once with the same literal arguments and sends its output to the Debug Console. Breakpoints and logpoints are ignored, and the session ends when the script finishes. This applies only to standalone launches, not shared-terminal attach.

Use **Pause** while a script is running to stop at the next executable PowerShell statement. This does not interrupt a blocking command, so the stop can be delayed. In a standalone launch, you can add, edit, or remove line breakpoints while the script is running or paused. Running updates apply without pausing at the next engine checkpoint. A blocking command can make the request time out after about 1.5 seconds, leaving existing breakpoints unchanged. Restricted workspaces can use static language features but cannot start the debugger.

Standalone breakpoints past the end of the saved script are unverified and do not prevent other valid breakpoints in the same file from working. The debugger does not move breakpoints to a different line.

Use **Add Conditional Breakpoint** with an expression such as `$count -eq 3` in either mode. A false condition skips the stop; a condition that throws emits a warning and stops. Conditions use the Debug Console's expression subset, but run inline with the script without a timeout. For **Hit Count**, enter a positive whole number: `3` stops on the third encounter only. Editing or removing the breakpoint resets its count.

Choose **Add Function Breakpoint** in the Breakpoints view and enter a name such as `Get-DebugExample`. A standalone debug launch stops at the caller before PowerShell invokes the named command. Names are case-insensitive and must be unqualified, with no wildcards. Function breakpoints support conditions and hit counts. Set them before launching or while stopped; shared-terminal attach does not support them, and Run Without Debugging ignores them.

Use **Add Logpoint** with a message such as `count={$count + 1}` to write to the Debug Console without stopping. Placeholders use the same expression subset and cannot contain braces. Use `{{` and `}}` for literal braces. Logpoint expression errors are reported without stopping the script.

## Debug in the shared terminal

1. Run **Pow: Open Shared Terminal** in a trusted workspace and wait for its prompt.
2. Set line breakpoints in a saved script. Start **Attach to PowerShell Shared Terminal** in Run and Debug. If needed, add `{ "type": "pow", "request": "attach", "name": "Attach to PowerShell Shared Terminal" }` to your launch configurations.
3. Run the script from the shared terminal. The debugger stops in that terminal's runspace, so the script can use functions and variables defined there.
4. Choose **Disconnect** to resume a paused script and detach without closing the terminal. The adapter removes its own breakpoints and leaves any you set from PowerShell.

Attach only targets the extension-owned terminal, not arbitrary terminal processes. Shared debugging supports line breakpoints, pause, stepping, and inspection of variables and supported expressions in the top frame. Script output goes to the terminal. Set initial breakpoints before attaching. During an attached session, pause the script before editing breakpoints.
