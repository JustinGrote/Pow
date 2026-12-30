import { strict as assert } from "node:assert";
import { execFile } from "node:child_process";
import { createHash, randomUUID } from "node:crypto";
import { existsSync } from "node:fs";
import { mkdtemp, readFile, readdir, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { promisify } from "node:util";
import { CodeActionKind, commands, debug, DiagnosticSeverity, DocumentHighlightKind, env, extensions, FoldingRangeKind, FunctionBreakpoint, Location, Position, ProgressLocation, Range, Selection, SourceBreakpoint, SymbolKind, Uri, window, workspace, WorkspaceEdit } from "vscode";
import type { CallHierarchyIncomingCall, Hover, MarkdownString, CallHierarchyItem, CallHierarchyOutgoingCall, CancellationToken, CodeAction, CodeLens, CompletionList, DebugSession, DocumentHighlight, DocumentLink, DocumentSymbol, FoldingRange, InlineValue, InlayHint, Progress, ProgressOptions, QuickPickItem, SemanticTokens, SemanticTokensLegend, SignatureHelp, SymbolInformation, Terminal, TextEdit, TypeHierarchyItem } from "vscode";
import { matchesOpenDocumentVersions } from "../src/fileRename.js";
import { downloadedPowerShell, installPowerShellRelease, listPowerShellReleases } from "../src/powerShellReleases.js";
import { diagnosticsWhen, serverDiagnostics, specterDiagnostics, useRunspaceRules, writeGetDateRule } from "./diagnostics.js";
import { eventually } from "./eventually.js";

async function retryCanceled<T>(action: () => Thenable<T>): Promise<T> {
  const end = performance.now() + 5000;
  while (true) {
    try {
      return await action();
    } catch (error) {
      if (performance.now() >= end || !(error instanceof Error) || error.message !== "Canceled") {
        throw error;
      }
      await delay(50);
    }
  }
}

suite("PowerShell in VS Code", () => {
  test("opens lazily, fixes a syntax error, and updates symbols, folding, navigation, and completion", async () => {
    assert.ok(
      !process.env.GITHUB_TOKEN && !process.env.GH_TOKEN &&
        !process.env.GITHUB_ENTERPRISE_TOKEN && !process.env.GH_ENTERPRISE_TOKEN,
      "The test host must not inherit GitHub credentials",
    );
    const extension = extensions.getExtension("pow.pow");
    assert.ok(extension);
    if (process.env.POW_TEST_VSIX) {
      assert.equal(process.env.POW_SERVER, undefined);
      assert.ok(extension.extensionPath.includes(".vscode-test"), `Expected installed extension: ${extension.extensionPath}`);
    }
    assert.equal(extension.isActive, false);

    const opening = performance.now();
    const document = await workspace.openTextDocument({ language: "powershell", content: "function Before {\n" });
    const initialDiagnostics = diagnosticsWhen(document.uri, count => count > 0);
    const editor = await window.showTextDocument(document);
    await initialDiagnostics;
    const firstDiagnosticMs = performance.now() - opening;
    assert.equal(extension.isActive, true);
    if (process.env.POW_TEST_TIMINGS === "1") {
      console.log(`[pow-benchmark] open-to-diagnostic-ms=${firstDiagnosticMs.toFixed(2)}`);
    }

    const [diagnostic] = serverDiagnostics(document.uri);
    const actions = await commands.executeCommand<CodeAction[]>("vscode.executeCodeActionProvider",
      document.uri, diagnostic.range, CodeActionKind.QuickFix.value);
    const fix = actions.find(action => action.title === "Insert closing brace at end of file");
    assert.ok(fix?.edit);
    const cleared = diagnosticsWhen(document.uri, count => count === 0);
    assert.ok(await workspace.applyEdit(fix.edit));
    await cleared;
    assert.ok(await editor.edit(edit => {
      edit.replace(new Range(0, 9, 0, 15), "After");
      edit.insert(new Position(2, 0), "after\nAfOld\n");
    }));
    const symbols = await retryCanceled(() => commands.executeCommand<(DocumentSymbol | SymbolInformation)[]>(
      "vscode.executeDocumentSymbolProvider", document.uri,
    ));
    const folds = await retryCanceled(() => commands.executeCommand<FoldingRange[]>(
      "vscode.executeFoldingRangeProvider", document.uri,
    ));
    assert.deepEqual(symbols.map(symbol => symbol.name), ["After"]);
    assert.ok(folds.some(fold => fold.start === 0 && fold.end === 1));
    const definitions = await retryCanceled(() => commands.executeCommand<Location[]>(
      "vscode.executeDefinitionProvider", document.uri, new Position(2, 1),
    ));
    assert.equal(definitions.length, 1);
    assert.equal(definitions[0].uri.toString(), document.uri.toString());
    assert.ok(definitions[0].range.isEqual(new Range(0, 9, 0, 14)));
    const completion = await retryCanceled(() => commands.executeCommand<CompletionList>(
      "vscode.executeCompletionItemProvider", document.uri, new Position(3, 2),
    ));
    const localFunction = completion.items.find(item => item.detail === "Function in this document");
    assert.equal(localFunction?.label, "After");
    assert.ok(localFunction.range instanceof Range && localFunction.range.isEqual(new Range(3, 0, 3, 5)));
    const registered = await commands.getCommands();
    assert.ok(registered.includes("pow.installPowerShell"));
    assert.ok(registered.includes("pow.selectPowerShell"));
    await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
  });

  test("puts GitHub Latest first, ahead of the official channels and compatible stable versions", async () => {
    const fetch = globalThis.fetch;
    const release = (version: string, platform = "win-arm64.zip", prerelease = false) => ({
      tag_name: `v${version}`, prerelease, draft: false,
      assets: [{ name: `PowerShell-${version}-${platform}`, state: "uploaded" }],
    });
    const old = release("7.3.12");
    const pages = [
      [release("7.4.9"), release("7.7.0-preview.1", "win-arm64.zip", true),
        release("7.7.0-preview.2", "win-arm64.zip", true), release("7.7.0", "win-x64.zip"),
        ...Array.from({ length: 96 }, () => old)],
      [release("7.4.22"), release("7.4.10"), { ...release("7.8.0"), draft: true }],
    ];
    const requested: string[] = [];
    globalThis.fetch = async input => {
      const url = new URL(String(input));
      if (url.href === "https://raw.githubusercontent.com/PowerShell/PowerShell/refs/heads/master/tools/metadata.json") {
        return Response.json({
          StableReleaseTag: "v7.4.9", LTSReleaseTag: ["v7.3.12", "v7.4.22"], PreviewReleaseTag: "v7.7.0-preview.1",
        });
      }
      if (url.href === "https://api.github.com/repos/PowerShell/PowerShell/releases/latest") {
        return Response.json(release("7.4.10"));
      }
      assert.equal(url.origin + url.pathname, "https://api.github.com/repos/PowerShell/PowerShell/releases");
      const page = url.searchParams.get("page") ?? "";
      requested.push(page);
      return Response.json(pages[Number(page) - 1]);
    };
    try {
      const { channels, releases } = await listPowerShellReleases("win32", "arm64");
      assert.deepEqual(requested, ["1", "2"]);
      assert.deepEqual(channels.map(({ label, release }) => [label, release?.version]), [
        ["$(star) GitHub Latest", "7.4.10"], ["Stable", "7.4.9"], ["LTS", "7.4.22"], ["Preview", "7.7.0-preview.1"],
      ]);
      assert.equal(channels[3].release?.archive, "PowerShell-7.7.0-preview.1-win-arm64.zip");
      assert.deepEqual(releases.map(({ version, archive }) => [version, archive]), [
        ["7.4.22", "PowerShell-7.4.22-win-arm64.zip"], ["7.4.10", "PowerShell-7.4.10-win-arm64.zip"],
        ["7.4.9", "PowerShell-7.4.9-win-arm64.zip"],
      ]);
    } finally {
      globalThis.fetch = fetch;
    }
  });

  test("publishes only checksum-verified PowerShell installs and rediscovers them from storage", async () => {
    const scratch = await mkdtemp(join(tmpdir(), "pow-release-"));
    const fetch = globalThis.fetch;
    try {
      const windows = process.platform === "win32";
      const executableName = windows ? "pwsh.exe" : "pwsh";
      const preview = "7.7.0-preview.1";
      const archive = windows ? `PowerShell-${preview}-win-x64.zip` : `powershell-${preview}-${process.platform === "darwin" ? "osx" : "linux"}-x64.tar.gz`;
      const storage = join(scratch, "downloads");
      await writeFile(join(scratch, executableName), "test payload", { mode: 0o755 });
      await promisify(execFile)("tar", ["-acf", archive, executableName], { cwd: scratch });
      const bytes = await readFile(join(scratch, archive));
      const digest = createHash("sha256").update(bytes).digest("hex");
      const requested: string[] = [];
      globalThis.fetch = async input => {
        const url = new URL(String(input));
        assert.equal(url.origin, "https://github.com");
        assert.match(url.pathname, /^\/PowerShell\/PowerShell\/releases\/download\/(?:v7\.7\.0-preview\.1|v7\.4\.1)\//);
        requested.push(url.pathname);
        return url.pathname.endsWith("/hashes.sha256")
          ? new Response(`${"0".repeat(64)} *unrelated.zip\r\n${digest} *${archive}\r\n`)
          : new Response(new Uint8Array(bytes));
      };

      const installed = await installPowerShellRelease(storage, { version: preview, archive });
      assert.equal(await readFile(installed, "utf8"), "test payload");
      assert.deepEqual(await downloadedPowerShell(storage), [{ version: preview, executable: installed }]);
      assert.equal(await installPowerShellRelease(storage, { version: preview, archive }), installed);
      assert.equal(requested.length, 2, "Existing installs should not be downloaded again");

      await assert.rejects(installPowerShellRelease(storage, {
        version: "7.4.1", archive: archive.replace(preview, "7.4.1"), digest: `sha256:${"0".repeat(64)}`,
      }), /checksum did not match/);
      assert.deepEqual(await readdir(storage), [preview]);
    } finally {
      globalThis.fetch = fetch;
      await rm(scratch, { recursive: true, force: true });
    }
  });

  test("installs and switches runtimes without reloading open PowerShell editors", async function () {
    // The test wraps pwsh with a POSIX script and stubs the development extension's picker.
    if (process.platform === "win32" || process.env.POW_TEST_VSIX) this.skip();
    const scratch = await mkdtemp(join(tmpdir(), "pow-switch-"));
    const fetch = globalThis.fetch;
    const showQuickPick = window.showQuickPick;
    const configuration = workspace.getConfiguration("pow");
    const profiles = configuration.inspect<boolean>("loadTerminalProfiles")?.globalValue;
    const version = `7.99.${Date.now()}`;
    const archive = `powershell-${version}-${process.platform === "darwin" ? "osx" : "linux"}-${process.arch}.tar.gz`;
    const launches = join(scratch, "launches");
    const shellLiteral = (value: string) => `'${value.replaceAll("'", "'\\''")}'`;
    let choice = "$(star) GitHub Latest";
    let installedDirectory: string | undefined;
    let original: Terminal | undefined;
    let replacement: Terminal | undefined;
    let restored: Terminal | undefined;
    try {
      await configuration.update("loadTerminalProfiles", false, true);
      const { stdout } = await promisify(execFile)(process.env.POW_PWSH ?? "pwsh", [
        "-NoProfile", "-Command", "[Environment]::ProcessPath",
      ]);
      await writeFile(join(scratch, "pwsh"), "#!/bin/sh\n" +
        `printf '%s\\n' "$@" >> ${shellLiteral(launches)}\nexec ${shellLiteral(stdout.trim())} "$@"\n`, { mode: 0o755 });
      await promisify(execFile)("tar", ["-acf", archive, "pwsh"], { cwd: scratch });
      const bytes = await readFile(join(scratch, archive));
      const digest = createHash("sha256").update(bytes).digest("hex");
      globalThis.fetch = async input => {
        const url = new URL(String(input));
        if (url.hostname === "raw.githubusercontent.com") return Response.json({ StableReleaseTag: `v${version}` });
        if (url.hostname === "api.github.com") {
          const release = {
            tag_name: `v${version}`, draft: false, prerelease: false,
            assets: [{ name: archive, state: "uploaded", digest: `sha256:${digest}` }],
          };
          return Response.json(url.pathname.endsWith("/latest") ? release : [release]);
        }
        assert.equal(url.href, `https://github.com/PowerShell/PowerShell/releases/download/v${version}/${archive}`);
        return new Response(new Uint8Array(bytes));
      };
      Object.defineProperty(window, "showQuickPick", {
        value: async (items: readonly QuickPickItem[]) => {
          if (choice === "$(star) GitHub Latest") {
            assert.equal(items[0].label, choice);
            assert.equal(items[0].description, version);
          }
          const item = items.find(item => item.label === choice);
          assert.ok(item, `Missing runtime picker item: ${choice}`);
          const installed = items.find(item => item.label === `PowerShell ${version}` && item.detail);
          if (installed?.detail) installedDirectory = dirname(installed.detail);
          return item;
        },
      });

      const document = await workspace.openTextDocument({
        language: "powershell", content: "function BeforeSwitch {}\nWrite-Outp\n",
      });
      const editor = await window.showTextDocument(document);
      original = await commands.executeCommand<Terminal>("pow.openSession");
      assert.ok(original);
      const terminalsBeforeInstall = new Set(window.terminals);
      await commands.executeCommand("pow.installPowerShell");
      await eventually(() => {
        replacement = window.terminals.find(terminal => terminal.name === "Pow" && !terminalsBeforeInstall.has(terminal));
        return replacement !== undefined && !window.terminals.includes(original!);
      }, "Installing PowerShell did not automatically replace the shared terminal");

      assert.ok(await editor.edit(edit => edit.replace(new Range(0, 9, 0, 21), "AfterSwitch")));
      await eventually(async () => {
        const symbols = await commands.executeCommand<DocumentSymbol[]>(
          "vscode.executeDocumentSymbolProvider", document.uri,
        );
        return symbols?.some(symbol => symbol.name === "AfterSwitch") ?? false;
      }, "The restarted language client did not analyze the existing unsaved editor");
      await eventually(async () => {
        const completion = await commands.executeCommand<CompletionList>(
          "vscode.executeCompletionItemProvider", document.uri, new Position(1, 10),
        );
        return completion?.items.some(item => item.label === "Write-Output" && item.detail === "PowerShell session") ?? false;
      }, "The replacement terminal was not registered for live completion");
      assert.match(await readFile(launches, "utf8"), /Start-StaticWorker/);
      assert.match(await readFile(launches, "utf8"), /Start-TerminalSession/);

      choice = "PowerShell (Default)";
      const terminalsBeforeSelect = new Set(window.terminals);
      await commands.executeCommand("pow.selectPowerShell");
      await eventually(() => {
        restored = window.terminals.find(terminal => terminal.name === "Pow" && !terminalsBeforeSelect.has(terminal));
        return restored !== undefined && !window.terminals.includes(replacement!);
      }, "Selecting PowerShell (Default) did not restart the shared terminal");
      assert.ok(restored);
      assert.ok("shellPath" in restored.creationOptions);
      assert.equal(restored.creationOptions.shellPath, process.env.POW_PWSH ?? "pwsh");
    } finally {
      original?.dispose();
      replacement?.dispose();
      restored?.dispose();
      choice = "PowerShell (Default)";
      await commands.executeCommand("pow.selectPowerShell");
      Object.defineProperty(window, "showQuickPick", { value: showQuickPick });
      globalThis.fetch = fetch;
      await configuration.update("loadTerminalProfiles", profiles, true);
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
      if (installedDirectory) await rm(installedDirectory, { recursive: true, force: true });
      await rm(scratch, { recursive: true, force: true });
    }
  });

  test("resolves local completion documentation and replaces only the command head", async () => {
    const head = "Get-LspAcceptanceAlOld";
    const args = " -Name 'unchanged'";
    const document = await workspace.openTextDocument({
      language: "powershell",
      content: `function Get-LspAcceptanceAlpha { param($Name, $Count) }\nfunction Get-LspAcceptanceAlpine { param($Path) }\n${head}${args}\n`,
    });
    const editor = await window.showTextDocument(document);
    try {
      const position = new Position(2, "Get-LspAcceptanceAl".length);
      editor.selection = new Selection(position, position);
      await eventually(async () => {
        const completion = await commands.executeCommand<CompletionList | undefined>(
          "vscode.executeCompletionItemProvider", document.uri, position,
        );
        const items = completion?.items.filter(item => item.detail === "Function in this document");
        return items?.length === 2 &&
          items.every(item => item.documentation === undefined &&
            item.range instanceof Range && item.range.isEqual(new Range(2, 0, 2, head.length)));
      }, "VS Code did not get both local suggestions with the command-head range");

      const resolved = await commands.executeCommand<CompletionList>(
        "vscode.executeCompletionItemProvider", document.uri, position, undefined, 2,
      );
      const alpha = resolved.items.find(item => item.label === "Get-LspAcceptanceAlpha");
      assert.equal(alpha?.documentation, "Parameters: -Name -Count");
      assert.ok(alpha.range instanceof Range && alpha.range.isEqual(new Range(2, 0, 2, head.length)));
      const alpine = resolved.items.find(item => item.label === "Get-LspAcceptanceAlpine");
      assert.equal(alpine?.documentation, "Parameters: -Path");
      assert.ok(alpine.range instanceof Range && alpine.range.isEqual(new Range(2, 0, 2, head.length)));

      const version = document.version;
      await commands.executeCommand("editor.action.triggerSuggest");
      await eventually(async () => {
        await commands.executeCommand("acceptSelectedSuggestion");
        return document.version !== version;
      }, "VS Code did not accept a local suggestion");
      assert.match(document.lineAt(2).text, /^Get-LspAcceptance(?:Alpha|Alpine) -Name 'unchanged'$/);
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("reports Specter lint findings without a runspace", async () => {
    const document = await workspace.openTextDocument({ language: "powershell", content: "gci\n" });
    const reported = diagnosticsWhen(document.uri, count => count > 0, specterDiagnostics);
    await window.showTextDocument(document);
    try {
      await reported;
      const finding = specterDiagnostics(document.uri).find(diagnostic => diagnostic.code === "AvoidUsingCmdletAliases");
      assert.ok(finding, "Missing AvoidUsingCmdletAliases finding");
      assert.deepEqual([finding.range.start.line, finding.range.start.character, finding.range.end.character], [0, 0, 3]);
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("runs custom runspace rules from a workspace-relative path when enabled", async function () {
    this.timeout(60_000);
    const root = workspace.workspaceFolders?.[0]?.uri.fsPath;
    assert.ok(root);
    const directory = await mkdtemp(join(root, ".pow-rules-"));
    await writeGetDateRule(directory);
    const restore = await useRunspaceRules(true, [join(directory.slice(root.length + 1), "GetDateRule.psm1")]);
    const document = await workspace.openTextDocument({ language: "powershell", content: "Get-Date\n" });
    await window.showTextDocument(document);
    try {
      // Rule settings changes do not refresh pulled diagnostics, so edits trigger new pulls.
      const end = performance.now() + 45_000;
      while (!specterDiagnostics(document.uri).some(diagnostic => diagnostic.code === "NoGetDate")) {
        assert.ok(performance.now() < end, "The custom runspace rule did not report a finding");
        const edit = new WorkspaceEdit();
        edit.insert(document.uri, new Position(1, 0), " ");
        await workspace.applyEdit(edit);
        await delay(1000);
      }
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
      await restore();
      await rm(directory, { recursive: true, force: true });
    }
  });

  test("explains deferred parsing and suppresses live completion until the buffer is safe to parse", async () => {
    const document = await workspace.openTextDocument({
      language: "powershell", content: "# using module example\nfunction Get-Sample {}\nWrite-Outp\n",
    });
    const reported = diagnosticsWhen(document.uri, count => count === 1);
    const editor = await window.showTextDocument(document);
    try {
      await reported;
      const [diagnostic] = serverDiagnostics(document.uri);
      assert.equal(diagnostic.source, "Pow");
      assert.equal(diagnostic.severity, DiagnosticSeverity.Information);
      assert.match(diagnostic.message, /Static analysis was skipped/);
      assert.deepEqual(await commands.executeCommand<DocumentSymbol[]>(
        "vscode.executeDocumentSymbolProvider", document.uri,
      ) ?? [], []);
      const completion = (line: number) => commands.executeCommand<CompletionList | undefined>(
        "vscode.executeCompletionItemProvider", document.uri, new Position(line, 10),
      );
      assert.ok(!(await completion(2))?.items.some(item => item.detail === "Isolated PowerShell"));

      const cleared = diagnosticsWhen(document.uri, count => count === 0);
      assert.ok(await editor.edit(edit => edit.delete(new Range(0, 0, 1, 0))));
      await cleared;
      const symbols = await commands.executeCommand<DocumentSymbol[]>("vscode.executeDocumentSymbolProvider", document.uri);
      assert.deepEqual(symbols.map(symbol => symbol.name), ["Get-Sample"]);
      assert.ok((await completion(1))?.items.some(item => item.label === "Write-Output" && item.detail === "Isolated PowerShell"));
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("applies the semantic highlighting parser setting without a reload", async () => {
    // Tree-sitter does not know the null-coalescing operator, so the two sources differ.
    const document = await workspace.openTextDocument({ language: "powershell", content: "$a ?? $b\n" });
    await window.showTextDocument(document);
    const configuration = workspace.getConfiguration("pow");
    const tokens = async () => (await commands.executeCommand<SemanticTokens | undefined>(
      "vscode.provideDocumentSemanticTokens", document.uri,
    ))?.data.join() ?? "";
    try {
      await configuration.update("semanticHighlighting.usePowerShellParser", false, true);
      let treeSitter = "";
      await eventually(async () => (treeSitter = await tokens()) !== "", "No tree-sitter tokens arrived", 30_000);
      await configuration.update("semanticHighlighting.usePowerShellParser", true, true);
      await eventually(async () => await tokens() !== treeSitter, "The parser pass did not turn on", 30_000);
      await configuration.update("semanticHighlighting.usePowerShellParser", false, true);
      await eventually(async () => await tokens() === treeSitter, "The parser pass did not turn off", 30_000);
    } finally {
      await configuration.update("semanticHighlighting.usePowerShellParser", undefined, true);
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("provides semantic highlighting for PowerShell statement labels", async () => {
    const document = await workspace.openTextDocument({
      language: "powershell", content: ":outer while ($true) { break outer }\n",
    });
    await window.showTextDocument(document);
    try {
      const legend = await commands.executeCommand<SemanticTokensLegend | undefined>(
        "vscode.provideDocumentSemanticTokensLegend", document.uri,
      );
      const label = legend?.tokenTypes.indexOf("label") ?? -1;
      assert.ok(label >= 0, "The semantic token legend did not include label");
      const tokens = await commands.executeCommand<SemanticTokens | undefined>(
        "vscode.provideDocumentSemanticTokens", document.uri,
      );
      assert.ok(tokens?.data.some((value, index) => index % 5 === 3 && value === label),
        "The editor did not receive any label tokens");
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("outlines PowerShell class and enum members, regions, and variables from the unsaved buffer", async () => {
    const document = await workspace.openTextDocument({
      language: "powershell",
      content: [
        "function Outer {",
        "    function Inner {}",
        "}",
        "class Counter {",
        "    [int] $Value",
        "    Counter([int] $initial) { $this.Value = $initial }",
        "    [int] Read() { return $this.Value }",
        "}",
        "enum CounterState {",
        "    Ready = 1",
        "}",
        "#region Setup",
        "$settings = 1",
        "#endregion",
      ].join("\n"),
    });
    const editor = await window.showTextDocument(document);
    const outline = () => commands.executeCommand<DocumentSymbol[] | undefined>("vscode.executeDocumentSymbolProvider", document.uri);
    const describe = ({ name, kind }: DocumentSymbol) => [name, kind];
    try {
      let symbols: DocumentSymbol[] | undefined;
      await eventually(async () => {
        symbols = await outline();
        return !!symbols?.length;
      }, "VS Code did not receive a PowerShell Outline");
      assert.ok(symbols);
      assert.deepEqual(symbols.map(describe), [
        ["Outer", SymbolKind.Function], ["Counter", SymbolKind.Class], ["CounterState", SymbolKind.Enum],
        ["Setup", SymbolKind.Namespace],
      ]);
      const [outer, counter, state, setup] = symbols;
      assert.deepEqual(setup.children?.map(describe) ?? [], [["$settings", SymbolKind.Variable]]);
      assert.deepEqual(outer.children?.map(describe) ?? [], [["Inner", SymbolKind.Function]]);
      assert.deepEqual(counter.children?.map(describe) ?? [], [
        ["Value", SymbolKind.Property], ["Counter", SymbolKind.Constructor], ["Read", SymbolKind.Method],
      ]);
      assert.deepEqual(state.children?.map(describe) ?? [], [["Ready", SymbolKind.EnumMember]]);
      for (const member of [...counter.children, ...state.children]) {
        assert.equal(document.getText(member.selectionRange).replace(/^\$/, ""), member.name);
      }

      assert.ok(await editor.edit(edit => edit.replace(counter.children[2].selectionRange, "GetValue")));
      await eventually(async () => (await outline())?.find(symbol => symbol.name === "Counter")?.children?.[2]?.name === "GetValue",
        "The Outline did not update after editing the method name");
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("folds PowerShell help comments and nested regions in the unsaved buffer", async () => {
    const document = await workspace.openTextDocument({
      language: "powershell",
      content: "#region Outer\n#region Inner\n<#\n.SYNOPSIS\nA help comment.\n#>\nWrite-Output 1\n#endregion\n",
    });
    const editor = await window.showTextDocument(document);
    try {
      const ranges = () => commands.executeCommand<FoldingRange[]>("vscode.executeFoldingRangeProvider", document.uri);
      assert.deepEqual((await ranges()).map(({ start, end, kind }) => [start, end, kind]),
        [[1, 7, FoldingRangeKind.Region], [2, 5, FoldingRangeKind.Comment]]);
      assert.ok(await editor.edit(edit => edit.insert(new Position(8, 0), "#endregion\n")));
      assert.deepEqual((await ranges()).map(({ start, end, kind }) => [start, end, kind]),
        [[0, 8, FoldingRangeKind.Region], [1, 7, FoldingRangeKind.Region], [2, 5, FoldingRangeKind.Comment]]);
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("accepts an inline suggestion for a unique local function", async () => {
    const document = await workspace.openTextDocument({
      language: "powershell", content: "function Get-InlineTarget {}\nget-Inl\n",
    });
    await window.showTextDocument(document, { selection: new Range(1, 7, 1, 7) });
    try {
      await eventually(async () => {
        await commands.executeCommand("editor.action.inlineSuggest.trigger");
        await commands.executeCommand("editor.action.inlineSuggest.commit");
        return document.lineAt(1).text === "get-InlineTarget";
      }, "VS Code did not insert the PowerShell inline suggestion");
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  for (const [kind, text, delimiter] of [
    ["parenthesis", "$answer = (6 * 7 # keep this comment", ")"],
    ["bracket", "$value = $items[0 # keep this comment", "]"],
  ] as const) {
    test(`fixes a missing closing ${kind} without changing the original line`, async () => {
      const document = await workspace.openTextDocument({ language: "powershell", content: text });
      const initial = diagnosticsWhen(document.uri, count => count === 1);
      await window.showTextDocument(document);
      try {
        await initial;
        const [diagnostic] = serverDiagnostics(document.uri);
        const actions = await commands.executeCommand<CodeAction[]>("vscode.executeCodeActionProvider",
          document.uri, diagnostic.range, CodeActionKind.QuickFix.value);
        const fix = actions.find(action => action.title === `Insert closing ${kind} at end of file`);
        assert.ok(fix?.edit, `Missing closing ${kind} quick fix`);
        const cleared = diagnosticsWhen(document.uri, count => count === 0);
        assert.ok(await workspace.applyEdit(fix.edit));
        await cleared;
        assert.equal(document.getText().replaceAll("\r\n", "\n"), `${text}\n${delimiter}`);
      } finally {
        await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
      }
    });
  }

  test("applies a Specter trailing whitespace quick fix", async () => {
    const document = await workspace.openTextDocument({ language: "powershell", content: "# tidy me  \n" });
    const reported = diagnosticsWhen(document.uri, count => count > 0, specterDiagnostics);
    await window.showTextDocument(document);
    try {
      await reported;
      const finding = specterDiagnostics(document.uri).find(diagnostic => diagnostic.code === "AvoidTrailingWhitespace");
      assert.ok(finding);
      const actions = await commands.executeCommand<CodeAction[]>("vscode.executeCodeActionProvider",
        document.uri, finding.range, CodeActionKind.QuickFix.value);
      const fix = actions.find(action => action.edit);
      assert.ok(fix?.edit);
      const cleared = diagnosticsWhen(document.uri, count => count === 0, specterDiagnostics);
      assert.ok(await workspace.applyEdit(fix.edit));
      await cleared;
      assert.equal(document.getText(), "# tidy me\n");
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("adds editable comment-based help to the selected function", async () => {
    const source = "function Get-HelpTarget {\n  param([Parameter(Mandatory)][string]$Name)\n}\n";
    const document = await workspace.openTextDocument({ language: "powershell", content: source });
    const name = new Range(0, 9, 0, 23);
    const editor = await window.showTextDocument(document, { selection: name });
    const findHelp = async (range: Range) => (await commands.executeCommand<CodeAction[]>("vscode.executeCodeActionProvider",
      document.uri, range, CodeActionKind.Refactor.value)).find(action => action.title === "Add comment-based help");
    try {
      let action: CodeAction | undefined;
      await eventually(async () => {
        action = await findHelp(name);
        return action?.edit !== undefined;
      }, "The editor did not register the comment-based help code action");
      assert.ok(action?.edit);
      assert.ok(await workspace.applyEdit(action.edit));
      const fields: [string, string][] = [
        ["Briefly describe what this function does.", "Summarizes the target."],
        ["Describe how to use this function.", "Run it with a name."],
        ["Describe the Name parameter.", "The name to use."],
        ["Get-HelpTarget", "Get-HelpTarget -Name Example"],
        ["Add any additional notes.", "None."],
      ];
      for (const [placeholder, value] of fields) {
        assert.equal(document.getText(editor.selection), placeholder);
        await commands.executeCommand("type", { text: value });
        await commands.executeCommand("jumpToNextSnippetPlaceholder");
      }
      assert.equal(document.getText(), "<#\n.SYNOPSIS\nSummarizes the target.\n\n" +
        ".DESCRIPTION\nRun it with a name.\n\n.PARAMETER Name\nThe name to use.\n\n" +
        ".EXAMPLE\nGet-HelpTarget -Name Example\n\n.NOTES\nNone.\n#>\n" + source);
      assert.equal(await findHelp(new Range(16, 9, 16, 23)), undefined);
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("wraps the selection in a contributed try/catch/finally snippet", async () => {
    const document = await workspace.openTextDocument({ language: "powershell", content: "Remove-Item $path\n" });
    const editor = await window.showTextDocument(document, { selection: new Range(0, 0, 0, 17) });
    editor.options = { insertSpaces: false };
    try {
      await commands.executeCommand("editor.action.insertSnippet", { langId: "powershell", name: "Try catch finally" });
      assert.equal(document.getText(editor.selection), "Remove-Item $path");
      await commands.executeCommand("jumpToNextSnippetPlaceholder");
      assert.equal(document.getText(editor.selection), "[System.Exception]");
      await commands.executeCommand("jumpToNextSnippetPlaceholder");
      assert.equal(document.getText(editor.selection), "Write-Error -ErrorRecord $_");
      assert.equal(document.getText(), "try {\n\tRemove-Item $path\n}\ncatch [System.Exception] {\n" +
        "\tWrite-Error -ErrorRecord $_\n}\nfinally {\n\t\n}\n");
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("expands every contributed PowerShell snippet", async () => {
    const extension = extensions.getExtension("pow.pow");
    assert.ok(extension);
    const snippets = JSON.parse(await readFile(join(extension.extensionPath, "snippets", "powershell.json"), "utf8")) as Record<string, unknown>;
    const document = await workspace.openTextDocument({ language: "powershell", content: "" });
    const editor = await window.showTextDocument(document);
    try {
      for (const name of Object.keys(snippets)) {
        await editor.edit(edit => edit.delete(new Range(0, 0, document.lineCount, 0)));
        await commands.executeCommand("editor.action.insertSnippet", { langId: "powershell", name });
        const text = document.getText();
        assert.ok(text.trim().length > 0 && !text.includes("${") && !/\$\d/.test(text), `${name} expanded to ${JSON.stringify(text)}`);
      }
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("counts PowerShell function references in a code lens and opens the references peek", async () => {
    const document = await workspace.openTextDocument({
      language: "powershell",
      content: "function Get-LensValue {}\nfunction Invoke-Wrapper { GET-LENSVALUE }\nget-lensvalue\n",
    });
    await window.showTextDocument(document);
    try {
      let lens: CodeLens | undefined;
      await eventually(async () => {
        const lenses = await commands.executeCommand<CodeLens[]>("vscode.executeCodeLensProvider", document.uri, 10);
        lens = lenses.find(item => item.range.start.line === 0 && item.command?.title === "2 references");
        return lens !== undefined;
      }, "The editor did not resolve the PowerShell reference code lens");
      const command = lens?.command;
      assert.equal(command?.command, "editor.action.showReferences");
      const [uri, position, locations] = command.arguments as [Uri, Position, Location[]];
      assert.equal(uri.toString(), document.uri.toString());
      assert.ok(position instanceof Position);
      assert.deepEqual(locations.map(location => location.range.start.line).sort(), [1, 2]);
      await commands.executeCommand(command.command, ...(command.arguments ?? []));
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
      await commands.executeCommand("workbench.action.closeAllEditors");
    }
  });

  test("opens a function declared in another workspace file and counts its callers", async () => {
    const root = workspace.workspaceFolders?.[0]?.uri;
    assert.ok(root);
    const directory = Uri.joinPath(root, `cross-file-${randomUUID()}`);
    const library = Uri.joinPath(directory, "library.psm1");
    const caller = Uri.joinPath(directory, "caller.ps1");
    try {
      await workspace.fs.createDirectory(directory);
      await writeFile(library.fsPath, "function Get-CrossFileValue { 'from library' }\n");
      await writeFile(caller.fsPath, "Get-CrossFileValue\n");
      await window.showTextDocument(await workspace.openTextDocument(caller));
      let definitions: Location[] = [];
      await eventually(async () => {
        definitions = await commands.executeCommand<Location[]>("vscode.executeDefinitionProvider", caller, new Position(0, 3));
        return definitions.length === 1;
      }, "The editor did not find the workspace PowerShell function");
      assert.equal(definitions[0].uri.toString(), library.toString());
      assert.ok(definitions[0].range.isEqual(new Range(0, 9, 0, 27)));
      await commands.executeCommand("vscode.open", definitions[0].uri, { selection: definitions[0].range });
      assert.equal(window.activeTextEditor?.document.uri.toString(), library.toString());

      let lens: CodeLens | undefined;
      await eventually(async () => {
        const lenses = await commands.executeCommand<CodeLens[]>("vscode.executeCodeLensProvider", library, 10);
        lens = lenses.find(item => item.command?.title === "1 reference");
        return lens !== undefined;
      }, "The editor did not count the workspace PowerShell caller");
      assert.equal(lens?.command?.command, "editor.action.showReferences");
      const [, , locations] = lens.command.arguments as [Uri, Position, Location[]];
      assert.equal(locations.length, 1);
      assert.equal(locations[0].uri.toString(), caller.toString());
      assert.ok(locations[0].range.isEqual(new Range(0, 0, 0, 18)));
    } finally {
      await commands.executeCommand("workbench.action.closeAllEditors");
      await rm(directory.fsPath, { recursive: true, force: true });
    }
  });

  test("opens a linked PowerShell dependency from a saved script", async () => {
    const directory = await mkdtemp(join(tmpdir(), "pow-links-"));
    const script = Uri.file(join(directory, "consumer.ps1"));
    const dependency = Uri.file(join(directory, "other script.ps1"));
    try {
      await writeFile(script.fsPath, '. "$PSScriptRoot/other script.ps1"\n');
      await writeFile(dependency.fsPath, "'not executed'\n");
      const document = await workspace.openTextDocument(script);
      await window.showTextDocument(document);
      const links = await commands.executeCommand<DocumentLink[]>("vscode.executeLinkProvider", script);
      const link = links.find(candidate => candidate.target?.scheme === "file");
      assert.ok(link);
      assert.equal(link.target?.toString(), dependency.toString());
      assert.equal(document.getText(link.range), '"$PSScriptRoot/other script.ps1"');
      await commands.executeCommand("vscode.open", link.target);
      assert.equal(window.activeTextEditor?.document.uri.toString(), dependency.toString());
    } finally {
      await commands.executeCommand("workbench.action.closeAllEditors");
      await rm(directory, { recursive: true, force: true });
    }
  });

  test("opens a function from an explicit dot-source and finds the calling script", async () => {
    const directory = await mkdtemp(join(tmpdir(), "pow-import-"));
    const caller = Uri.file(join(directory, "caller.ps1"));
    const dependency = Uri.file(join(directory, "library.ps1"));
    try {
      await writeFile(caller.fsPath, '. "$PSScriptRoot/library.ps1"\nGet-ImportedValue\n');
      await writeFile(dependency.fsPath, "function Get-ImportedValue { 'from library' }\n");
      await window.showTextDocument(await workspace.openTextDocument(caller));
      const definitions = await commands.executeCommand<Location[]>(
        "vscode.executeDefinitionProvider", caller, new Position(1, 5),
      );
      assert.equal(definitions.length, 1);
      assert.equal(definitions[0].uri.toString(), dependency.toString());
      assert.ok(definitions[0].range.isEqual(new Range(0, 9, 0, 26)));
      await commands.executeCommand("vscode.open", definitions[0].uri, { selection: definitions[0].range });
      assert.equal(window.activeTextEditor?.document.uri.toString(), dependency.toString());
      const references = await commands.executeCommand<Location[]>(
        "vscode.executeReferenceProvider", dependency, new Position(0, 13),
      );
      assert.ok(references.some(reference =>
        reference.uri.toString() === caller.toString() && reference.range.isEqual(new Range(1, 0, 1, 17))));
    } finally {
      await commands.executeCommand("workbench.action.closeAllEditors");
      await rm(directory, { recursive: true, force: true });
    }
  });

  test("shows signature help for named and simple positional arguments", async () => {
    const text = "function Get-Example($Name, $Mode) {}\nGet-Example -Mode\nGet-Example 'first' 42\nGet-Example $value 42\nGet-Example -Unknown";
    const document = await workspace.openTextDocument({ language: "powershell", content: text });
    await window.showTextDocument(document);
    try {
      const signatureAt = (line: number, character: number) => commands.executeCommand<SignatureHelp | undefined>(
        "vscode.executeSignatureHelpProvider", document.uri, new Position(line, character),
      );
      for (const [line, character, active] of [[1, 17, 1], [2, 15, 0], [2, 21, 1]]) {
        const help = await signatureAt(line, character);
        assert.equal(help?.signatures[0].label, "Get-Example -Name -Mode", `No signature on line ${line + 1}`);
        assert.equal(help.activeParameter, active);
      }
      assert.ok(!(await signatureAt(3, 19)));
      const unmatched = await signatureAt(4, 20);
      assert.equal(unmatched?.signatures[0].label, "Get-Example -Name -Mode");
      assert.equal(unmatched.activeParameter, -1);
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("opens type definitions and direct implementations and shows a PowerShell class hierarchy", async () => {
    const document = await workspace.openTextDocument({
      language: "powershell", content: "class Parent {}\nclass Child : Parent {}\nclass Leaf : Child {}\n[Child]::new()\n",
    });
    const editor = await window.showTextDocument(document);
    try {
      const position = new Position(3, 2);
      const definitions = await commands.executeCommand<Location[]>(
        "vscode.executeTypeDefinitionProvider", document.uri, position,
      );
      assert.equal(definitions.length, 1);
      assert.equal(definitions[0].uri.toString(), document.uri.toString());
      assert.ok(definitions[0].range.isEqual(new Range(1, 6, 1, 11)));

      const items = await commands.executeCommand<TypeHierarchyItem[]>("vscode.prepareTypeHierarchy", document.uri, position);
      assert.deepEqual(items.map(item => item.name), ["Child"]);
      const parents = await commands.executeCommand<TypeHierarchyItem[]>("vscode.provideSupertypes", items[0]);
      assert.deepEqual(parents.map(item => item.name), ["Parent"]);
      const children = await commands.executeCommand<TypeHierarchyItem[]>("vscode.provideSubtypes", items[0]);
      assert.deepEqual(children.map(item => item.name), ["Leaf"]);

      editor.selection = new Selection(position, position);
      await commands.executeCommand("editor.action.goToImplementation");
      await eventually(() => editor.selection.start.isEqual(new Position(2, 6)),
        "Go to Implementation did not open the direct subclass");
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("finds local class references and highlights enum references in the unsaved buffer", async () => {
    const document = await workspace.openTextDocument({
      language: "powershell",
      content: "class Widget {}\nenum Shade { Red }\n[widget]::new()\n[Shade]::Red\n'[Widget] [Shade]'\n",
    });
    await window.showTextDocument(document);
    try {
      const references = await commands.executeCommand<Location[]>(
        "vscode.executeReferenceProvider", document.uri, new Position(2, 2),
      );
      assert.equal(references.length, 2);
      assert.ok(references.every(location => location.uri.toString() === document.uri.toString()));
      assert.ok(references[0].range.isEqual(new Range(0, 6, 0, 12)));
      assert.ok(references[1].range.isEqual(new Range(2, 1, 2, 7)));

      const highlights = await commands.executeCommand<DocumentHighlight[]>(
        "vscode.executeDocumentHighlights", document.uri, new Position(3, 2),
      );
      assert.deepEqual(highlights.map(highlight => highlight.kind), [DocumentHighlightKind.Write, DocumentHighlightKind.Read]);
      assert.ok(highlights[0].range.isEqual(new Range(1, 5, 1, 10)));
      assert.ok(highlights[1].range.isEqual(new Range(3, 1, 3, 6)));
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("shows incoming and outgoing calls between script-local functions", async () => {
    const document = await workspace.openTextDocument({
      language: "powershell", content: "function Get-Child {}\nfunction Get-Parent {\n  Get-Child\n}\n",
    });
    await window.showTextDocument(document);
    try {
      const position = new Position(2, 4);
      const items = await commands.executeCommand<CallHierarchyItem[]>(
        "vscode.prepareCallHierarchy", document.uri, position,
      );
      assert.deepEqual(items.map(item => item.name), ["Get-Child"]);
      const incoming = await commands.executeCommand<CallHierarchyIncomingCall[]>("vscode.provideIncomingCalls", items[0]);
      assert.deepEqual(incoming.map(call => call.from.name), ["Get-Parent"]);
      assert.ok(incoming[0].fromRanges[0].isEqual(new Range(2, 2, 2, 11)));
      const outgoing = await commands.executeCommand<CallHierarchyOutgoingCall[]>("vscode.provideOutgoingCalls", incoming[0].from);
      assert.deepEqual(outgoing.map(call => call.to.name), ["Get-Child"]);
      const declarations = await commands.executeCommand<Location[]>("vscode.executeDeclarationProvider", document.uri, position);
      assert.ok(declarations[0].range.isEqual(new Range(0, 9, 0, 18)));
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("shows inlay hints for positional literals in a local function call", async () => {
    const document = await workspace.openTextDocument({
      language: "powershell", content: "function Show-Pair($First, $Second) {}\nShow-Pair 'some text' 42\nShow-Pair -First value\n",
    });
    await window.showTextDocument(document);
    try {
      const hints = await commands.executeCommand<InlayHint[]>(
        "vscode.executeInlayHintProvider", document.uri, new Range(0, 0, 3, 0),
      );
      assert.deepEqual(hints.map(hint => hint.label), ["-First:", "-Second:"]);
      assert.ok(hints[0].position.isEqual(new Position(1, 10)));
      assert.ok(hints[1].position.isEqual(new Position(1, 22)));
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("finds functions, classes and enums in an unopened workspace file and opens their declarations", async () => {
    const root = workspace.workspaceFolders?.[0]?.uri;
    assert.ok(root);
    const target = Uri.joinPath(root, "workspace-symbol.psm1");
    const document = await workspace.openTextDocument(Uri.joinPath(root, "debug.ps1"));
    await window.showTextDocument(document);
    try {
      assert.ok(!workspace.textDocuments.some(open => open.uri.toString() === target.toString()));
      const extension = extensions.getExtension("pow.pow");
      assert.ok(extension);
      await extension.activate();
      const symbols = await commands.executeCommand<SymbolInformation[]>(
        "vscode.executeWorkspaceSymbolProvider", "WorkspaceSymbolFixture",
      );
      for (const [name, kind, line] of [
        ["Get-WorkspaceSymbolFixture", SymbolKind.Function, 2],
        ["WorkspaceSymbolFixtureClass", SymbolKind.Class, 3],
        ["WorkspaceSymbolFixtureEnum", SymbolKind.Enum, 4],
      ] as const) {
        const symbol = symbols.find(item => item.name === name);
        assert.ok(symbol, `Workspace search did not return ${name}`);
        assert.equal(symbol.kind, kind);
        assert.equal(symbol.location.uri.toString(), target.toString());
        await commands.executeCommand("vscode.open", symbol.location.uri, { selection: symbol.location.range });
        assert.equal(window.activeTextEditor?.selection.start.line, line);
      }
    } finally {
      await commands.executeCommand("workbench.action.closeAllEditors");
    }
  });

  test("renames a function declaration and its call as one editor edit", async () => {
    const document = await workspace.openTextDocument({
      language: "powershell", content: "function Get-Before {}\nget-before\n",
    });
    await window.showTextDocument(document);
    try {
      const edit = await commands.executeCommand<WorkspaceEdit>(
        "vscode.executeDocumentRenameProvider", document.uri, new Position(1, 5), "Get-After",
      );
      assert.ok(edit && await workspace.applyEdit(edit));
      assert.equal(document.getText(), "function Get-After {}\nGet-After\n");
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("highlights and renames a scoped variable in the unsaved buffer", async () => {
    const document = await workspace.openTextDocument({
      language: "powershell",
      content: "$count = 1\nfunction Show { $other = 2; $other }\n\"total $count\"\n$script:count++\n",
    });
    await window.showTextDocument(document);
    try {
      const highlights = await commands.executeCommand<DocumentHighlight[]>(
        "vscode.executeDocumentHighlights", document.uri, new Position(2, 9),
      );
      assert.deepEqual(highlights.map(highlight => highlight.kind),
        [DocumentHighlightKind.Write, DocumentHighlightKind.Read, DocumentHighlightKind.Write]);
      assert.ok(highlights[1].range.isEqual(new Range(2, 7, 2, 13)));
      const edit = await commands.executeCommand<WorkspaceEdit>(
        "vscode.executeDocumentRenameProvider", document.uri, new Position(0, 2), "$total",
      );
      assert.ok(edit && await workspace.applyEdit(edit));
      assert.equal(document.getText(),
        "$total = 1\nfunction Show { $other = 2; $other }\n\"total $total\"\n$script:total++\n");
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("moves a PowerShell script using workspace.applyEdit and updates only its open caller", async () => {
    const root = workspace.workspaceFolders?.[0]?.uri;
    assert.ok(root);
    const folder = Uri.joinPath(root, `.file-rename-${randomUUID()}`);
    const destination = Uri.joinPath(folder, "moved scripts");
    const caller = Uri.joinPath(folder, "open #caller.ps1");
    const closed = Uri.joinPath(folder, "closed.ps1");
    const before = Uri.joinPath(folder, "old script.ps1");
    const after = Uri.joinPath(destination, "new script.ps1");
    const original = '. "$PSScriptRoot/old script.ps1"\n';
    const dependency = "# dependency contents\n";
    try {
      await workspace.fs.createDirectory(destination);
      await writeFile(caller.fsPath, original);
      await writeFile(closed.fsPath, original);
      await writeFile(before.fsPath, dependency);
      const document = await workspace.openTextDocument(caller);
      await window.showTextDocument(document);
      await eventually(async () => (await commands.executeCommand<DocumentLink[]>("vscode.executeLinkProvider", caller))
        .some(link => link.target?.toString() === before.toString()), "The open caller did not resolve its PowerShell dependency");

      const previousEdit = { documentChanges: [{ textDocument: { uri: caller.toString(), version: document.version }, edits: [] }] };
      assert.ok(matchesOpenDocumentVersions(previousEdit, workspace.textDocuments));
      const edit = new WorkspaceEdit();
      edit.renameFile(before, after);
      assert.ok(await workspace.applyEdit(edit));
      assert.equal(document.getText(), '. "$PSScriptRoot/moved scripts/new script.ps1"\n');
      assert.ok(!matchesOpenDocumentVersions(previousEdit, workspace.textDocuments), "A stale version survived the editor handoff");
      assert.equal(await readFile(after.fsPath, "utf8"), dependency);
      assert.equal(await readFile(closed.fsPath, "utf8"), original);
      assert.equal(existsSync(before.fsPath), false);
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
      await rm(folder.fsPath, { recursive: true, force: true });
    }
  });

  test("formats nested PowerShell indentation with the editor's spacing options", async () => {
    const extension = extensions.getExtension("pow.pow");
    assert.ok(extension);
    await extension.activate();
    const document = await workspace.openTextDocument({
      language: "powershell", content: "function Get-Example {\nif ($true) {\n$value = 1\n}\n}\n",
    });
    const editor = await window.showTextDocument(document);
    try {
      const edits = await commands.executeCommand<TextEdit[]>(
        "vscode.executeFormatDocumentProvider", document.uri, { insertSpaces: true, tabSize: 2 },
      );
      assert.ok(await editor.edit(builder => {
        for (const edit of edits) {
          builder.replace(edit.range, edit.newText);
        }
      }));
      assert.equal(document.getText(), "function Get-Example {\n  if ($true) {\n    $value = 1\n  }\n}\n");
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("formats a PowerShell file with overlapping Specter corrections", async () => {
    const extension = extensions.getExtension("pow.pow");
    assert.ok(extension);
    await extension.activate();
    const directory = await mkdtemp(join(tmpdir(), "pow-format-"));
    const uri = Uri.file(join(directory, "example.ps1"));
    await writeFile(uri.fsPath, "foreach($x in 1,2){\n$x|%{$_}\n}\n");
    try {
      const document = await workspace.openTextDocument(uri);
      assert.equal(document.languageId, "powershell");
      const editor = await window.showTextDocument(document);
      const edits = await commands.executeCommand<TextEdit[]>(
        "vscode.executeFormatDocumentProvider", uri, { insertSpaces: true, tabSize: 4 },
      );
      assert.ok(edits.length > 0);
      assert.ok(await editor.edit(builder => {
        for (const edit of edits) builder.replace(edit.range, edit.newText);
      }));
      assert.equal(document.getText(), "foreach ($x in 1, 2) {\n    $x | % { $_ }\n}\n");
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
      await rm(directory, { recursive: true, force: true });
    }
  });

  test("creates a schema-linked Specter configuration without overwriting it", async () => {
    const root = workspace.workspaceFolders?.[0];
    assert.ok(root);
    const uri = Uri.joinPath(root.uri, "specter.json");
    assert.equal(existsSync(uri.fsPath), false);
    try {
      await commands.executeCommand("pow.newSpecterConfiguration");
      const configuration = JSON.parse(await readFile(uri.fsPath, "utf8"));
      assert.equal(configuration.$schema, "https://raw.githubusercontent.com/justingrote/pow/main/schemas/specter.schema.json");
      assert.deepEqual(configuration.Rules, {});
      await writeFile(uri.fsPath, '{"Rules":{"PS/AvoidUsingCmdletAliases":{"Enable":false}}}\n');
      await commands.executeCommand("pow.newSpecterConfiguration");
      assert.equal(await readFile(uri.fsPath, "utf8"), '{"Rules":{"PS/AvoidUsingCmdletAliases":{"Enable":false}}}\n');
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
      await rm(uri.fsPath, { force: true });
    }
  });

  test("reindents only the closing brace line while typing", async () => {
    const opening = "function Get-Example {\n  if ($true) {\nWrite-Output 'leave this line alone'\n";
    const document = await workspace.openTextDocument({ language: "powershell", content: `${opening}      \n}\n` });
    const configuration = workspace.getConfiguration("editor", { uri: document.uri, languageId: document.languageId });
    const previous = configuration.inspect<boolean>("formatOnType")?.globalLanguageValue;
    const editor = await window.showTextDocument(document);
    try {
      await configuration.update("formatOnType", true, true, true);
      const extension = extensions.getExtension("pow.pow");
      assert.ok(extension);
      await extension.activate();
      editor.options = { insertSpaces: true, tabSize: 2 };
      editor.selection = new Selection(3, 6, 3, 6);
      await commands.executeCommand("type", { text: "}" });
      await eventually(() => document.getText() === `${opening}  }\n}\n`,
        "Typing the closing brace did not reindent just its own line");
    } finally {
      await configuration.update("formatOnType", previous, true, true);
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("shows inline values and pages local arrays at a saved-script breakpoint", async () => {
    const fixture = workspace.workspaceFolders?.[0];
    assert.ok(fixture);
    const script = Uri.joinPath(fixture.uri, "debug.ps1");
    const document = await workspace.openTextDocument(script);
    await window.showTextDocument(document);
    const breakpoint = new SourceBreakpoint(new Location(script, new Position(3, 0)));
    debug.addBreakpoints([breakpoint]);

    let tracker: ReturnType<typeof debug.registerDebugAdapterTrackerFactory> | undefined;
    const messages: string[] = [];
    let stops = 0;
    let terminated = false;
    let timeout: ReturnType<typeof setTimeout>;
    const stopped = new Promise<DebugSession>((resolve, reject) => {
      timeout = setTimeout(() => reject(new Error(`No PowerShell breakpoint stop: ${messages.join(", ")}`)), 10_000);
      tracker = debug.registerDebugAdapterTrackerFactory("pow", {
        createDebugAdapterTracker(session) {
          return {
            onWillReceiveMessage(message) {
              messages.push(`request ${String(message.command)}`);
            },
            onDidSendMessage(message) {
              messages.push(message.type === "event" ? `event ${String(message.event)}` :
                `response ${String(message.command)} ${String(message.success)}`);
              if (message.type === "event" && message.event === "stopped" && message.body.reason === "breakpoint") {
                stops++;
                resolve(session);
              } else if (message.type === "event" && message.event === "terminated") {
                terminated = true;
              }
            },
          };
        },
      });
    });
    let session: DebugSession | undefined;
    try {
      const [, stoppedSession] = await Promise.all([
        debug.startDebugging(workspace.workspaceFolders?.[0], {
          type: "pow", request: "launch", name: "Test PowerShell", script: script.fsPath,
        }).then(started => assert.ok(started)),
        stopped,
      ]);
      session = stoppedSession;
      const { stackFrames } = await session.customRequest("stackTrace", { threadId: 1 });
      assert.equal(stackFrames[0].line, 4);
      const { scopes } = await session.customRequest("scopes", { frameId: stackFrames[0].id });
      const { variables } = await session.customRequest("variables", { variablesReference: scopes[0].variablesReference });
      assert.ok(variables.some(({ name, value }: { name: string; value: string }) => name === "word" && value === "hello"));
      const inlineValues = await commands.executeCommand<InlineValue[]>(
        "vscode.executeInlineValueProvider", script, new Range(0, 0, 4, document.lineAt(4).text.length),
        { frameId: stackFrames[0].id, stoppedLocation: document.lineAt(3).range },
      );
      const lookup = (inlineValues ?? []).find(value => "variableName" in value && value.variableName === "word");
      assert.ok(lookup && "caseSensitiveLookup" in lookup, "The stopped line must offer a lookup for $word");
      assert.equal(lookup.caseSensitiveLookup, false);
      assert.equal(document.getText(lookup.range), "$word");
      assert.ok(inlineValues.every(value => value.range.start.line === 3));
      const items = variables.find(({ name }: { name: string }) => name === "items");
      assert.ok(items?.variablesReference > 0, "The stopped PowerShell array must be expandable");
      const { variables: elements } = await session.customRequest("variables", { variablesReference: items.variablesReference });
      assert.deepEqual(elements, [
        { name: "[0]", value: "first", variablesReference: 0 },
        { name: "[1]", value: "42", variablesReference: 0 },
      ]);
      const many = variables.find(({ name }: { name: string }) => name === "many");
      assert.ok(many?.variablesReference > 0);
      const { variables: page } = await session.customRequest("variables", {
        variablesReference: many.variablesReference, filter: "indexed", start: 298, count: 10,
      });
      assert.deepEqual(page, [
        { name: "[298]", value: "298", variablesReference: 0 },
        { name: "[299]", value: "299", variablesReference: 0 },
      ]);
      assert.equal(many.indexedVariables, 300);
      assert.deepEqual(await session.customRequest("evaluate", {
        expression: "$many", frameId: stackFrames[0].id, context: "watch",
      }), { result: many.value, variablesReference: many.variablesReference, indexedVariables: 300 });
      const evaluated = await session.customRequest("evaluate", {
        expression: "$WORD", frameId: stackFrames[0].id, context: "watch",
      });
      assert.deepEqual(evaluated, { result: "hello", variablesReference: 0 });
      await assert.rejects(Promise.resolve(session.customRequest("evaluate", {
        expression: "$word = 'changed'", frameId: stackFrames[0].id, context: "watch",
      })), /only supports plain PowerShell variables/);
      const repl = (expression: string) => Promise.resolve(stoppedSession.customRequest("evaluate", {
        expression, frameId: stackFrames[0].id, context: "repl",
      }));
      assert.deepEqual(await repl("($word + ' world')"), { result: "hello world", variablesReference: 0 });
      await assert.rejects(repl("Get-Variable word"), /not commands/);
      await assert.rejects(repl("$word = 'changed'"), /not commands, assignments/);
      await assert.rejects(repl("($word"), /missing closing/i);
      await assert.rejects(repl("1 / 0"), /divide by zero/i);
      assert.deepEqual(await repl("$word"), { result: "hello", variablesReference: 0 });
      const { breakpoints } = await session.customRequest("setBreakpoints", {
        source: { path: script.fsPath }, breakpoints: [{ line: 500 }, { line: 5 }],
      });
      assert.equal(breakpoints.length, 2);
      assert.equal(breakpoints[0].verified, false, "A line past the end of the saved script must be unverified");
      assert.match(breakpoints[0].message, /end of/i);
      assert.equal(breakpoints[1].verified, true);
      assert.equal(breakpoints[1].line, 5);
      await session.customRequest("continue", { threadId: 1 });
      await eventually(() => stops === 2 || terminated, "The valid mixed breakpoint did not stop the script");
      assert.equal(stops, 2);
      const afterUpdate = await session.customRequest("stackTrace", { threadId: 1 });
      assert.equal(afterUpdate.stackFrames[0].line, 5);
      await session.customRequest("continue", { threadId: 1 });
      await eventually(() => terminated, "The script did not finish after resuming");
    } finally {
      clearTimeout(timeout!);
      tracker?.dispose();
      if (session && !terminated) {
        await debug.stopDebugging(session);
      }
      debug.removeBreakpoints([breakpoint]);
    }
  });

  test("runs a saved PowerShell script without debugging", async () => {
    const fixture = workspace.workspaceFolders?.[0];
    assert.ok(fixture);
    const script = Uri.joinPath(fixture.uri, "run-without-debugging.ps1");
    const breakpoint = new SourceBreakpoint(new Location(script, new Position(1, 0)));
    const events: string[] = [];
    const output: string[] = [];
    let noDebug: unknown;
    let session: DebugSession | undefined;
    const tracker = debug.registerDebugAdapterTrackerFactory("pow", {
      createDebugAdapterTracker(started) {
        session = started;
        return {
          onWillReceiveMessage(message) {
            if (message.command === "launch") {
              noDebug = message.arguments?.noDebug;
            }
          },
          onDidSendMessage(message) {
            if (message.type === "event") {
              events.push(message.event);
              if (message.event === "output") {
                output.push(message.body.output);
              }
            }
          },
        };
      },
    });

    debug.addBreakpoints([breakpoint]);
    try {
      assert.ok(await debug.startDebugging(fixture, {
        type: "pow", request: "launch", name: "Run Saved PowerShell Script", script: script.fsPath,
        args: ["-Name; Write-Output unexpected", ""],
      }, { noDebug: true }));
      await eventually(() => events.includes("terminated") || events.includes("stopped"),
        "The script did not finish running without debugging");
      assert.equal(noDebug, true);
      assert.ok(!events.includes("stopped"), "A configured breakpoint stopped Run Without Debugging");
      assert.ok(events.includes("terminated"));
      assert.deepEqual(output, ["Ran <-Name; Write-Output unexpected> and <>\n"]);
    } finally {
      if (session && debug.activeDebugSession === session) {
        await debug.stopDebugging(session);
      }
      tracker.dispose();
      debug.removeBreakpoints([breakpoint]);
    }
  });

  test("stops at a function breakpoint and pages its call stack", async () => {
    const directory = await mkdtemp(join(tmpdir(), "pow-function-breakpoint-"));
    const path = join(directory, "function-breakpoint.ps1");
    const breakpoint = new FunctionBreakpoint("get-debugexample");
    const name = "PowerShell function breakpoint";
    let session: DebugSession | undefined;
    let verified = false;
    let stopped = false;
    let terminated = false;
    const tracker = debug.registerDebugAdapterTrackerFactory("pow", {
      createDebugAdapterTracker(candidate) {
        if (candidate.name !== name) {
          return undefined;
        }
        session = candidate;
        return {
          onDidSendMessage(message) {
            if (message.type === "response" && message.command === "setFunctionBreakpoints") {
              verified = message.success === true && message.body?.breakpoints?.[0]?.verified === true;
            } else if (message.type === "event" && message.event === "stopped") {
              stopped = message.body.reason === "function breakpoint";
            } else if (message.type === "event" && message.event === "terminated") {
              terminated = true;
            }
          },
        };
      },
    });
    try {
      await writeFile(path, "function Get-DebugExample { 'called' }\n$marker = 'before call'\nGet-DebugExample\n");
      debug.addBreakpoints([breakpoint]);
      assert.ok(await debug.startDebugging(workspace.workspaceFolders?.[0], {
        type: "pow", request: "launch", name, script: path,
      }));
      await eventually(() => stopped || terminated, "The function breakpoint did not stop the PowerShell script");
      assert.ok(verified && stopped && session, "The requested function breakpoint was not verified and hit");
      const { stackFrames } = await session.customRequest("stackTrace", { threadId: 1 });
      assert.equal(Uri.file(stackFrames[0].source.path).toString(), Uri.file(path).toString());
      assert.equal(stackFrames[0].line, 3);
      assert.ok(stackFrames.length >= 2, "The function call must have a caller frame");
      assert.deepEqual(await session.customRequest("stackTrace", { threadId: 1, startFrame: 1, levels: 1 }), {
        stackFrames: [stackFrames[1]], totalFrames: stackFrames.length,
      });
      assert.deepEqual(await session.customRequest("evaluate", {
        expression: "$marker", frameId: stackFrames[0].id, context: "watch",
      }), { result: "before call", variablesReference: 0 });
      await session.customRequest("continue", { threadId: 1 });
      await eventually(() => terminated, "The script did not finish after continuing from the function breakpoint");
    } finally {
      tracker.dispose();
      if (session && !terminated) {
        await debug.stopDebugging(session);
      }
      debug.removeBreakpoints([breakpoint]);
      await rm(directory, { recursive: true, force: true });
    }
  });

  test("interpolates a PowerShell logpoint without stopping the script", async () => {
    const directory = await mkdtemp(join(tmpdir(), "pow-logpoint-"));
    const script = Uri.file(join(directory, "logpoint.ps1"));
    const point = new SourceBreakpoint(new Location(script, new Position(1, 0)), true,
      undefined, undefined, "count={$count + 1}");
    const messages: string[] = [];
    const output: string[] = [];
    let session: DebugSession | undefined;
    const tracker = debug.registerDebugAdapterTrackerFactory("pow", {
      createDebugAdapterTracker(started) {
        session = started;
        return {
          onDidSendMessage(message) {
            messages.push(message.type === "event" ? String(message.event) :
              `${message.command}: ${message.success ? "ok" : message.message}`);
            if (message.event === "output" && typeof message.body?.output === "string") {
              output.push(message.body.output);
            }
          },
        };
      },
    });
    try {
      await writeFile(script.fsPath, "foreach ($count in 1..2) {\n  $copy = $count\n}\n");
      debug.addBreakpoints([point]);
      assert.ok(await debug.startDebugging(workspace.workspaceFolders?.[0], {
        type: "pow", request: "launch", name: "Test PowerShell Logpoint", script: script.fsPath,
      }));
      await eventually(() => messages.includes("terminated") || messages.includes("stopped"),
        `PowerShell did not complete the logpoint script: ${messages}`);
      assert.ok(messages.includes("setBreakpoints: ok"), messages.join(", "));
      assert.ok(!messages.includes("stopped"), "A logpoint must not pause the script");
      assert.deepEqual(output.map(line => line.trim()), ["count=2", "count=3"]);
    } finally {
      if (session && debug.activeDebugSession === session) {
        await debug.stopDebugging(session);
      }
      tracker.dispose();
      debug.removeBreakpoints([point]);
      await rm(directory, { recursive: true, force: true });
    }
  });

  test("passes literal arguments and edits standalone breakpoints while running and paused", async () => {
    const directory = await mkdtemp(join(tmpdir(), "pow-pause-"));
    const script = Uri.file(join(directory, "pause.ps1"));
    const ready = join(directory, "ready");
    const release = join(directory, "release");
    const finished = join(directory, "finished");
    const original = new SourceBreakpoint(new Location(script, new Position(3, 0)));
    const events: string[] = [];
    let session: DebugSession | undefined;
    const tracker = debug.registerDebugAdapterTrackerFactory("pow", {
      createDebugAdapterTracker(started) {
        session = started;
        return {
          onDidSendMessage(message) {
            if (message.type === "event") {
              events.push(message.event === "stopped" ? message.body.reason : message.event);
            }
          },
        };
      },
    });
    try {
      await writeFile(script.fsPath, "param([string]$Word, [string]$Empty, [string]$SwitchLike)\n" +
        `[IO.File]::WriteAllText(${quote(ready)}, "$Word|$Empty|$SwitchLike")\n` +
        `while (-not [IO.File]::Exists(${quote(release)})) { Start-Sleep -Milliseconds 50 }\n` +
        "$afterLoop = 'done'\n" +
        "$beforeFinish = $afterLoop\n" +
        `[IO.File]::WriteAllText(${quote(finished)}, "$($afterLoop):$(@(Get-PSBreakpoint).Count)")\n`);
      debug.addBreakpoints([original]);
      assert.ok(await debug.startDebugging(workspace.workspaceFolders?.[0], {
        type: "pow", request: "launch", name: "Pause Running PowerShell", script: script.fsPath,
        args: ["name with spaces; literal", "", "-NotAParameter"],
      }));
      await eventually(() => existsSync(ready), `PowerShell did not reach the running loop: ${events}`);
      assert.equal(await readFile(ready, "utf8"), "name with spaces; literal||-NotAParameter");
      assert.ok(session);
      await assert.rejects(Promise.resolve(session.customRequest("evaluate", {
        expression: "1 + 1", context: "repl",
      })), /Stop in the top PowerShell stack frame/);
      assert.deepEqual(await session.customRequest("setBreakpoints", {
        source: { path: script.fsPath }, breakpoints: [{ line: 5 }],
      }), { breakpoints: [{ verified: true, line: 5 }] });
      assert.ok(!events.some(event => ["breakpoint", "pause", "step"].includes(event)),
        `Updating a running breakpoint unexpectedly stopped the script: ${events}`);
      await session.customRequest("pause", { threadId: 1 });
      await eventually(() => events.includes("pause"), `PowerShell did not report a pause stop: ${events}`);
      const { stackFrames } = await session.customRequest("stackTrace", { threadId: 1 });
      assert.equal(stackFrames[0].source.path, script.fsPath);
      assert.equal(stackFrames[0].line, 3);
      await writeFile(release, "");
      assert.ok(!existsSync(finished), "The paused script ran before Continue");
      await session.customRequest("continue", { threadId: 1 });
      await eventually(() => events.includes("breakpoint"), "The replacement breakpoint was not hit");
      const replacement = await session.customRequest("stackTrace", { threadId: 1 });
      assert.equal(replacement.stackFrames[0].line, 5);
      assert.deepEqual(await session.customRequest("setBreakpoints", {
        source: { path: script.fsPath }, breakpoints: [{ line: 6 }, { line: 6 }],
      }), { breakpoints: [{ verified: true, line: 6 }, { verified: true, line: 6 }] });
      await session.customRequest("continue", { threadId: 1 });
      await eventually(() => events.filter(event => event === "breakpoint").length === 2, "The paused update was not hit");
      const pausedReplacement = await session.customRequest("stackTrace", { threadId: 1 });
      assert.equal(pausedReplacement.stackFrames[0].line, 6);
      assert.deepEqual(await session.customRequest("setBreakpoints", {
        source: { path: script.fsPath }, breakpoints: [],
      }), { breakpoints: [] });
      await session.customRequest("continue", { threadId: 1 });
      await eventually(() => events.includes("terminated"), "The script did not terminate after Continue");
      assert.equal(await readFile(finished, "utf8"), "done:0");
    } finally {
      if (session && debug.activeDebugSession === session) {
        await debug.stopDebugging(session);
      }
      tracker.dispose();
      debug.removeBreakpoints([original]);
      await commands.executeCommand("workbench.action.closeActiveEditor");
      await rm(directory, { recursive: true, force: true });
    }
  });

  test("uses isolated completion for document variables and pipeline properties, and triggers on a member dot", async () => {
    const document = await workspace.openTextDocument({
      language: "powershell",
      content: "[string]$PowDocumentVariable = ''\n$PowDocumentV\nGet-Process | Select-Object -Property ProcessN\n$PowDocumentVariable",
    });
    const editor = await window.showTextDocument(document);
    try {
      for (const [line, label, detail, filterText] of [
        [1, "PowDocumentVariable", "Variable in this document", "$PowDocumentVariable"],
        [2, "ProcessName", "Isolated PowerShell", undefined],
      ] as const) {
        await eventually(async () => {
          const completion = await commands.executeCommand<CompletionList>(
            "vscode.executeCompletionItemProvider", document.uri, document.lineAt(line).range.end,
          );
          const item = completion.items.find(item => item.label === label && item.detail === detail);
          if (!item) return false;
          assert.equal(item.filterText, filterText);
          return true;
        }, `Missing ${detail} completion for ${label}`);
      }

      const end = document.lineAt(3).range.end;
      editor.selection = new Selection(end, end);
      await commands.executeCommand("type", { text: "." });
      assert.equal(document.lineAt(3).text, "$PowDocumentVariable.");
      await eventually(async () => {
        await commands.executeCommand("acceptSelectedSuggestion");
        return /^\$PowDocumentVariable\.\w/.test(document.lineAt(3).text);
      }, "Typing a member dot did not offer a PowerShell suggestion");
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("shows cmdlet syntax on hover and opens its online help", async function () {
    this.timeout(30_000);
    const document = await workspace.openTextDocument({ language: "powershell", content: "Get-ChildItem -Path ." });
    const editor = await window.showTextDocument(document);
    const openExternal = env.openExternal;
    const opened: Uri[] = [];
    try {
      let hover = "";
      await eventually(async () => {
        const hovers = await commands.executeCommand<Hover[]>("vscode.executeHoverProvider", document.uri, new Position(0, 4));
        hover = hovers.flatMap(item => item.contents)
          .map(content => typeof content === "string" ? content : (content as MarkdownString).value)
          .find(value => value.includes("-LiteralPath")) ?? "";
        return hover !== "";
      }, "No PowerShell cmdlet hover", 15_000);
      assert.match(hover, /^```powershell\nGet-ChildItem \[\[-Path\] <string\[\]>\]/);
      assert.match(hover, /\[Online help\]\(https:\/\/go\.microsoft\.com\/fwlink\//);

      editor.selection = new Selection(0, 16, 0, 16);
      Object.assign(env, { openExternal: async (target: Uri) => { opened.push(target); return true; } });
      const shown = await commands.executeCommand<string | undefined>("pow.showHelp");
      assert.match(shown ?? "", /^https:\/\/go\.microsoft\.com\/fwlink\//);
      assert.deepEqual(opened.map(uri => uri.toString(true)), [shown]);
    } finally {
      Object.assign(env, { openExternal });
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("uses isolated completion, prioritizes the shared terminal, and falls back while busy", async function () {
    this.timeout(60_000);
    const configuration = workspace.getConfiguration("pow");
    const previous = configuration.inspect<boolean>("loadTerminalProfiles")?.globalValue;
    const previousTimeout = configuration.inspect<number>("sharedTerminal.timeout")?.globalValue;
    const withProgress = window.withProgress;
    const setStatusBarMessage = window.setStatusBarMessage;
    const progressLocations: ProgressOptions["location"][] = [];
    const timeoutMessages: string[] = [];
    await configuration.update("loadTerminalProfiles", false, true);
    const directory = await mkdtemp(join(tmpdir(), "pow-test-"));
    const document = await workspace.openTextDocument({
      language: "powershell",
      content: "function Get-LspExampleStatic {}\nGet-LspEx\n$xDocument = 1\nWrite-Outp\nWrite-Output -InputObj\n",
    });
    const editor = await window.showTextDocument(document);
    const complete = async (position: Position) => (await commands.executeCommand<CompletionList | undefined>(
      "vscode.executeCompletionItemProvider", document.uri, position,
    ))?.items.filter(item => item.detail === "PowerShell session" || item.detail === "Isolated PowerShell" ||
      item.detail === "Function in this document" || item.detail === "Variable in this document") ?? [];
    const commandPosition = new Position(1, 9);
    const builtinPosition = new Position(3, 10);
    const parameterPosition = new Position(4, 22);
    let terminal: Terminal | undefined;
    try {
      await eventually(async () => (await complete(commandPosition)).some(item => item.label === "Get-LspExampleStatic"),
        "No completion for the function defined in the document");
      assert.ok((await complete(builtinPosition)).some(
        item => item.label === "Write-Output" && item.detail === "Isolated PowerShell",
      ));
      const opening = performance.now();
      terminal = await commands.executeCommand<Terminal>("pow.openSession");
      assert.ok(terminal);
      assert.ok(await terminal.processId, `No PowerShell terminal process: ${JSON.stringify(terminal.exitStatus)}`);
      await eventually(async () => (await complete(builtinPosition)).some(
        item => item.label === "Write-Output" && item.detail === "PowerShell session",
      ), "The PowerShell shared terminal did not become ready");
      const ready = join(directory, "ready");
      terminal.sendText(
        "function global:Get-LspExampleLive {}; " +
        `function global:prompt { if ($global:xt -eq 5) { [IO.File]::WriteAllText(${quote(ready)}, '') }; 'PS> ' }`,
      );
      terminal.sendText("$xt = 5");
      await eventually(() => existsSync(ready), "PowerShell did not return to its prompt after setup", 15_000);
      const promptMs = performance.now() - opening;
      await window.showTextDocument(document);
      editor.selection = new Selection(5, 0, 5, 0);
      await commands.executeCommand("type", { text: "$x" });
      const variablePosition = new Position(5, 2);
      assert.equal(document.lineAt(5).text, "$x");
      let liveCompletionMs = 0;
      await eventually(async () => {
        const completing = performance.now();
        const variables = await complete(variablePosition);
        liveCompletionMs = performance.now() - completing;
        return variables.some(item => item.detail === "PowerShell session" &&
          (item.insertText ?? item.label) === "$xt");
      }, "No completion for the variable defined in the terminal", 15_000);
      const variables = await complete(variablePosition);
      assert.equal(variables.find(item => item.insertText === "$xDocument")?.detail, "Variable in this document");
      await eventually(async () => {
        const items = await complete(commandPosition);
        const live = items.find(item => item.label === "Get-LspExampleLive" && item.detail === "PowerShell session");
        if (!live) {
          return false;
        }
        assert.ok(live.range instanceof Range && live.range.isEqual(new Range(1, 0, 1, 9)));
        assert.ok(items.some(item => item.label === "Get-LspExampleStatic"));
        return true;
      }, "No completion for the function defined in the terminal", 15_000);
      assert.equal(await commands.executeCommand<Terminal>("pow.openSession"), terminal);

      await configuration.update("sharedTerminal.timeout", 2, true);
      // Development extensions share the test's VS Code API object; installed extensions do not.
      if (!process.env.POW_TEST_VSIX) {
        Object.defineProperty(window, "withProgress", {
          value: <T>(options: ProgressOptions,
            task: (progress: Progress<{ message?: string; increment?: number }>, token: CancellationToken) => Thenable<T>) => {
            if (options.title === "Waiting for PowerShell session") {
              progressLocations.push(options.location);
            }
            return withProgress(options, task);
          },
        });
        Object.defineProperty(window, "setStatusBarMessage", {
          value: (message: string, timeout: number) => {
            if (message.includes("PowerShell completion timed out")) timeoutMessages.push(message);
            return setStatusBarMessage(message, timeout);
          },
        });
      }
      const busy = join(directory, "busy");
      terminal.sendText(`[IO.File]::WriteAllText(${quote(busy)}, ''); Start-Sleep -Seconds 15`);
      await eventually(() => existsSync(busy), "The shared terminal did not start its long-running command");
      // The marker is written immediately before the blocking command; let the engine enter that command.
      await delay(500);
      const started = performance.now();
      assert.deepEqual((await complete(commandPosition)).map(item => item.label).sort(),
        ["Get-LspExampleLive", "Get-LspExampleStatic"], "A busy terminal must still complete cached commands");
      assert.deepEqual(await complete(parameterPosition), [], "A busy terminal must not fall through to the isolated session");
      assert.ok(performance.now() - started < 1500, "Busy shared terminal held up completion");
      if (!process.env.POW_TEST_VSIX) {
        await eventually(() => timeoutMessages.length > 0, "No shared-terminal timeout status message");
        assert.deepEqual(progressLocations, [ProgressLocation.Window]);
        assert.match(timeoutMessages[0], /Check whether your terminal is busy/);
        assert.equal(timeoutMessages.length, 1);
      }

      const closed = new Promise<void>(resolve => {
        const subscription = window.onDidCloseTerminal(closedTerminal => {
          if (closedTerminal === terminal) {
            subscription.dispose();
            resolve();
          }
        });
      });
      terminal.dispose();
      await closed;
      assert.deepEqual((await complete(commandPosition)).map(item => item.label), ["Get-LspExampleStatic"]);
      assert.ok((await complete(builtinPosition)).some(
        item => item.label === "Write-Output" && item.detail === "Isolated PowerShell",
      ));
      logSharedTiming("shared-terminal-open-to-prompt-ms", promptMs);
      logSharedTiming("shared-terminal-idle-completion-ms", liveCompletionMs);
    } finally {
      terminal?.dispose();
      Object.defineProperty(window, "withProgress", { value: withProgress });
      Object.defineProperty(window, "setStatusBarMessage", { value: setStatusBarMessage });
      await configuration.update("sharedTerminal.timeout", previousTimeout, true);
      await configuration.update("loadTerminalProfiles", previous, true);
      await rm(directory, { recursive: true, force: true });
      await commands.executeCommand("workbench.action.closeActiveEditor");
    }
  });

  test("opens files, edits the active editor, and shows messages from the shared terminal with psEditor", async () => {
    const showInformationMessage = window.showInformationMessage;
    const configuration = workspace.getConfiguration("pow");
    const previous = configuration.inspect<boolean>("loadTerminalProfiles")?.globalValue;
    const directory = await mkdtemp(join(tmpdir(), "pow-pseditor-"));
    const file = Uri.file(join(directory, "open[example].txt"));
    const script = Uri.file(join(directory, "edit[example].ps1"));
    const ready = join(directory, "ready");
    const opened = join(directory, "open-result");
    let terminal: Terminal | undefined;
    try {
      await configuration.update("loadTerminalProfiles", false, true);
      await writeFile(file.fsPath, "Opened from PowerShell");
      const previousTerminals = new Set(window.terminals);
      await commands.executeCommand("pow.openSession");
      await eventually(() => {
        terminal = window.terminals.find(candidate => candidate.name === "Pow" && !previousTerminals.has(candidate));
        return terminal !== undefined;
      }, "The extension did not open a shared terminal");
      assert.ok(terminal);
      const shared = terminal;
      assert.ok(await shared.processId);
      let nextProbe = 0;
      await eventually(() => {
        if (existsSync(ready)) return true;
        if (performance.now() >= nextProbe) {
          shared.sendText(`[IO.File]::WriteAllText(${quote(ready)}, [string]($null -ne $global:psEditor))`);
          nextProbe = performance.now() + 350;
        }
        return false;
      }, `The shared terminal did not accept input: ${JSON.stringify(shared.exitStatus)}`);
      assert.equal(await readFile(ready, "utf8"), "True", "The shared terminal did not expose $psEditor");

      terminal.sendText(`Set-Location -LiteralPath ${quote(directory)}; ` +
        "try { $psEditor.Workspace.OpenFile('./open[example].txt'); $problem = '' } " +
        "catch { $problem = $_.Exception.Message }; " +
        `[IO.File]::WriteAllText(${quote(opened)}, $problem)`);
      await eventually(() => existsSync(opened), "The terminal did not finish its $psEditor call");
      assert.equal(await readFile(opened, "utf8"), "", "$psEditor rejected the existing file");
      await eventually(() => window.activeTextEditor?.document.uri.fsPath === file.fsPath,
        "$psEditor did not open the literal relative file");
      assert.equal(window.activeTextEditor?.document.getText(), "Opened from PowerShell");

      for (const [path, name, message] of [
        ["./missing.txt", "missing-error", /missing\.txt/i],
        ["Env:PATH", "provider-error", /local filesystem path/i],
      ] as const) {
        const errorReport = join(directory, name);
        terminal.sendText(`try { $psEditor.Workspace.OpenFile(${quote(path)}); $problem = 'unexpected success' } ` +
          "catch { $problem = $_.Exception.Message }; " +
          `[IO.File]::WriteAllText(${quote(errorReport)}, $problem)`);
        await eventually(() => existsSync(errorReport), `$psEditor did not report the failed file open: ${path}`);
        assert.match(await readFile(errorReport, "utf8"), message);
      }

      await writeFile(script.fsPath, "Get-Item\n");
      const document = await workspace.openTextDocument(script);
      await window.showTextDocument(document);
      const messages: string[] = [];
      // Development extensions share the test's VS Code API object; installed extensions do not.
      if (!process.env.POW_TEST_VSIX) {
        Object.defineProperty(window, "showInformationMessage", {
          value: (message: string, ...items: never[]) => {
            messages.push(message);
            return showInformationMessage(message, ...items);
          },
        });
      }
      const edited = join(directory, "edit-result");
      terminal.sendText("try { $context = $psEditor.GetEditorContext(); $context.CurrentFile.InsertText('x'); " +
        "$psEditor.Window.ShowInformationMessage('Inserted from PowerShell'); " +
        "$problem = \"$($context.CurrentFile.Language)|$($context.CursorPosition)\" } " +
        "catch { $problem = $_.Exception.Message }; " +
        `[IO.File]::WriteAllText(${quote(edited)}, $problem)`);
      await eventually(() => existsSync(edited), "The terminal did not finish its $psEditor edit");
      assert.equal(await readFile(edited, "utf8"), "powershell|1:1");
      await eventually(() => document.getText() === "xGet-Item\n",
        `$psEditor did not edit the active editor: ${JSON.stringify(document.getText())}`);
      if (!process.env.POW_TEST_VSIX) {
        await eventually(() => messages.includes("Inserted from PowerShell"), "$psEditor did not show its message");
      }
    } finally {
      Object.defineProperty(window, "showInformationMessage", { value: showInformationMessage });
      terminal?.dispose();
      await configuration.update("loadTerminalProfiles", previous, true);
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
      await commands.executeCommand("workbench.action.closeActiveEditor");
      await rm(directory, { recursive: true, force: true });
    }
  });

  test("runs the current line and a multiline selection in a newly opened shared terminal", async function () {
    this.timeout(60_000);
    const configuration = workspace.getConfiguration("pow");
    const previous = configuration.inspect<boolean>("loadTerminalProfiles")?.globalValue;
    let terminal: Terminal | undefined;
    try {
      await configuration.update("loadTerminalProfiles", false, true);
      assert.ok(!window.terminals.some(candidate => candidate.name === "Pow"), "A shared terminal was already open");
      const document = await workspace.openTextDocument({
        language: "powershell",
        content: "$runSelectionProbe = 42\nif ($false) {\n  $runSelectionIf = 1\n}\nelse {\n  $runSelectionElse = 1\n}\n",
      });
      const editor = await window.showTextDocument(document);
      editor.selection = new Selection(0, 5, 0, 5);
      await commands.executeCommand("pow.runSelection");
      terminal = window.terminals.find(candidate => candidate.name === "Pow");
      assert.ok(terminal, "Run Selection did not open the shared terminal");
      assert.equal(window.activeTextEditor?.document, document);

      // Complete in other buffers so that neither the script's assignments nor an earlier result can be suggested.
      const complete = async (prefix: string) => (await commands.executeCommand<CompletionList | undefined>(
        "vscode.executeCompletionItemProvider",
        (await workspace.openTextDocument({ language: "powershell", content: prefix })).uri, new Position(0, prefix.length),
      ))?.items.filter(item => item.detail === "PowerShell session")
        .map(item => String(item.insertText ?? (typeof item.label === "string" ? item.label : item.label.label))) ?? [];
      await eventually(async () => (await complete("$runSelectionP")).includes("$runSelectionProbe"),
        "The selected line did not run in the shared terminal", 20_000);

      // An else on its own line fails if each line runs separately at the prompt.
      editor.selection = new Selection(1, 0, 6, 1);
      await commands.executeCommand("pow.runSelection");
      assert.equal(window.terminals.filter(candidate => candidate.name === "Pow").length, 1);
      await eventually(async () => (await complete("$runSelectionE")).includes("$runSelectionElse"),
        "The multiline selection did not run in the shared terminal", 15_000);
    } finally {
      terminal?.dispose();
      await configuration.update("loadTerminalProfiles", previous, true);
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("attaches to the owned terminal, replaces breakpoints, and detaches without stopping the script", async () => {
    const configuration = workspace.getConfiguration("pow");
    const previous = configuration.inspect<boolean>("loadTerminalProfiles")?.globalValue;
    await configuration.update("loadTerminalProfiles", false, true);
    const directory = await mkdtemp(join(tmpdir(), "pow-debug-"));
    const script = Uri.file(join(directory, "shared[example].ps1"));
    const ready = join(directory, "ready");
    const waiting = join(directory, "waiting");
    const release = join(directory, "release");
    const finished = join(directory, "finished");
    const remaining = join(directory, "breakpoints");
    const breakpoints = [
      new SourceBreakpoint(new Location(script, new Position(0, 0)), true,
        undefined, undefined, "shared-log={$global:LspSharedWord}"),
      new SourceBreakpoint(new Location(script, new Position(1, 0)), true, "$word -eq 'from terminal'"),
      new SourceBreakpoint(new Location(script, new Position(2, 0)), true, "$false"),
    ];
    const replacement = new SourceBreakpoint(new Location(script, new Position(4, 0)), true, "$copy -eq 'from terminal'", "1");
    const messages: string[] = [];
    const breakpointUpdates = () => messages.filter(message => message === "setBreakpoints: ok").length;
    const stops: string[] = [];
    const output: string[] = [];
    let terminal: Terminal | undefined;
    let session: DebugSession | undefined;
    let configuredAt: number | undefined;
    let firstStopAt: number | undefined;
    const tracker = debug.registerDebugAdapterTrackerFactory("pow", {
      createDebugAdapterTracker(attached) {
        session = attached;
        return {
          onDidSendMessage(message) {
            if (message.type === "response" && message.command === "configurationDone" && message.success) {
              configuredAt ??= performance.now();
            }
            messages.push(message.type === "event" ? String(message.event) :
              `${message.command}: ${message.success ? "ok" : message.message}`);
            if (message.type === "event" && message.event === "stopped") {
              firstStopAt ??= performance.now();
              stops.push(message.body.reason);
            }
            if (message.type === "event" && message.event === "output" && typeof message.body?.output === "string") {
              output.push(message.body.output);
            }
          },
        };
      },
    });
    try {
      await writeFile(script.fsPath, "$word = $global:LspSharedWord\n$copy = $word\n" +
        `[IO.File]::WriteAllText(${quote(waiting)}, '')\n` +
        `while (-not [IO.File]::Exists(${quote(release)})) { Start-Sleep -Milliseconds 50 }\n` +
        `[IO.File]::WriteAllText(${quote(finished)}, $copy)\nWrite-Output $copy\n`);
      const document = await workspace.openTextDocument(script);
      await window.showTextDocument(document);
      await commands.executeCommand("pow.openSession");
      await eventually(() => {
        terminal = window.terminals.find(candidate => candidate.name === "Pow");
        return terminal !== undefined;
      }, "The extension did not open a shared terminal");
      assert.ok(terminal, "The shared terminal closed during startup");
      assert.ok(await terminal.processId);
      await eventually(async () => (await commands.executeCommand<CompletionList>(
        "vscode.executeCompletionItemProvider", document.uri, new Position(5, 10),
      )).items.some(item => item.label === "Write-Output" && item.detail === "PowerShell session"),
      "The PowerShell shared terminal did not become ready");
      terminal.sendText("$global:LspSharedWord = 'from terminal'; " +
        "Set-PSBreakpoint -Variable UnrelatedTestVariable -Mode Write | Out-Null; " +
        `[IO.File]::WriteAllText(${quote(ready)}, '')`);
      await eventually(() => existsSync(ready), "The terminal did not reach its prompt");

      debug.addBreakpoints(breakpoints);
      const attaching = performance.now();
      assert.ok(await debug.startDebugging(workspace.workspaceFolders?.[0], {
        type: "pow", request: "attach", name: "Test Shared PowerShell Terminal",
      }));
      await eventually(() => messages.includes("configurationDone: ok"), `Could not configure attach: ${messages}`);
      assert.ok(configuredAt !== undefined);
      assert.ok(session);
      const dispatching = performance.now();
      terminal.sendText(`& ${quote(script.fsPath)}`);
      await eventually(() => stops.length > 0, "The script did not hit the editor breakpoint");
      assert.ok(firstStopAt !== undefined);
      assert.deepEqual(stops, ["breakpoint"]);
      assert.deepEqual(output, ["shared-log=from terminal\n"]);
      const { stackFrames } = await session.customRequest("stackTrace", { threadId: 1 });
      assert.equal(stackFrames[0].source.path, script.fsPath);
      assert.equal(stackFrames[0].line, 2);
      const { result } = await session.customRequest("evaluate", {
        expression: "$word", frameId: stackFrames[0].id, context: "watch",
      });
      assert.equal(result, "from terminal");
      const sharedExpression = await session.customRequest("evaluate", {
        expression: "$word[-1] -eq 'l'", frameId: stackFrames[0].id, context: "repl",
      });
      assert.deepEqual(sharedExpression, { result: "$true", variablesReference: 0 });
      await assert.rejects(Promise.resolve(session.customRequest("evaluate", {
        expression: "1 / 0", frameId: stackFrames[0].id, context: "repl",
      })), /divide by zero/i);
      const previousUpdates = breakpointUpdates();
      debug.addBreakpoints([replacement]);
      await eventually(() => breakpointUpdates() > previousUpdates, "VS Code did not add the replacement breakpoint");
      await session.customRequest("next", { threadId: 1 });
      await eventually(() => stops.length > 1, "The shared debugger did not stop after stepping");
      assert.deepEqual(stops, ["breakpoint", "step"]);
      const stepped = await session.customRequest("stackTrace", { threadId: 1 });
      assert.equal(stepped.stackFrames[0].line, 3);
      debug.removeBreakpoints([breakpoints[2]]);
      await eventually(() => breakpointUpdates() > previousUpdates + 1, "VS Code did not remove the editor breakpoint");
      await session.customRequest("continue", { threadId: 1 });
      await eventually(() => existsSync(waiting), "The terminal script did not reach its running loop");
      await assert.rejects(Promise.resolve(session.customRequest("setBreakpoints", {
        source: { path: script.fsPath }, breakpoints: [],
      })), /unavailable for PowerShell terminal attach\. Pause the script first/);
      await session.customRequest("pause", { threadId: 1 });
      await eventually(() => stops.length > 2, `The shared terminal did not stop on pause: ${messages}`);
      assert.deepEqual(stops, ["breakpoint", "step", "pause"]);
      const paused = await session.customRequest("stackTrace", { threadId: 1 });
      assert.equal(paused.stackFrames[0].source.path, script.fsPath);
      assert.equal(paused.stackFrames[0].line, 4);
      await writeFile(release, "");
      assert.equal(existsSync(finished), false);
      await session.customRequest("continue", { threadId: 1 });
      await eventually(() => stops.length > 3, "The terminal missed the replacement breakpoint");
      assert.equal(stops[3], "breakpoint");
      const updated = await session.customRequest("stackTrace", { threadId: 1 });
      assert.equal(updated.stackFrames[0].line, 5);
      assert.equal(existsSync(finished), false);

      await debug.stopDebugging(session);
      await eventually(() => messages.includes("disconnect: ok"), "The debugger did not detach cleanly");
      await eventually(() => existsSync(finished), "The paused script did not finish after detach");
      assert.equal(await readFile(finished, "utf8"), "from terminal");
      terminal.sendText("$points = @(Get-PSBreakpoint); " +
        `[IO.File]::WriteAllText(${quote(remaining)}, "$($points.Count):$($points[0].Variable)")`);
      await eventually(() => existsSync(remaining), "The terminal did not accept commands after detach");
      assert.equal(await readFile(remaining, "utf8"), "1:UnrelatedTestVariable");

      messages.length = 0;
      assert.ok(await debug.startDebugging(workspace.workspaceFolders?.[0], {
        type: "pow", request: "attach", name: "Reattach to Shared PowerShell Terminal",
      }));
      await eventually(() => messages.includes("configurationDone: ok"), "The debugger could not reattach after disconnect");
      terminal.dispose();
      await eventually(() => messages.includes("terminated"), "Closing the owned terminal did not terminate debugging");
      logSharedTiming("shared-dap-attach-to-configuration-ms", configuredAt - attaching);
      logSharedTiming("shared-dap-dispatch-to-first-stop-ms", firstStopAt - dispatching);
    } finally {
      if (session === debug.activeDebugSession) {
        await debug.stopDebugging(session);
      }
      tracker.dispose();
      debug.removeBreakpoints([...breakpoints, replacement]);
      terminal?.dispose();
      await configuration.update("loadTerminalProfiles", previous, true);
      await commands.executeCommand("workbench.action.closeActiveEditor");
      await rm(directory, { recursive: true, force: true });
    }
  });
});

function logSharedTiming(name: string, elapsed: number): void {
  if (process.env.POW_TEST_TIMINGS === "1") {
    console.log(`[pow-benchmark] ${name}=${elapsed.toFixed(2)}`);
  }
}

function quote(value: string): string {
  return "'" + value.replaceAll("'", "''") + "'";
}


