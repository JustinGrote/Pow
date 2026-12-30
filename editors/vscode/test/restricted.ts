import { strict as assert } from "node:assert";
import {
  commands, DocumentHighlightKind, extensions, Position, Range, Selection, window, workspace,
  type CompletionList, type DocumentHighlight, type Hover, type Location,
} from "vscode";
import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { diagnosticsWhen, specterDiagnostics, useRunspaceRules, writeGetDateRule } from "./diagnostics.js";
import { eventually } from "./eventually.js";

suite("PowerShell in Restricted Mode", () => {
  test("provides syntax diagnostics without allowing a shared terminal", async () => {
    assert.equal(workspace.isTrusted, false);
    assert.equal(window.terminals.length, 0);
    const document = await workspace.openTextDocument({ language: "powershell", content: "Write-Outp\nfunction Before {\n" });
    const diagnostics = diagnosticsWhen(document.uri, count => count > 0);
    await window.showTextDocument(document);
    await diagnostics;
    const completion = await commands.executeCommand<CompletionList>(
      "vscode.executeCompletionItemProvider", document.uri, new Position(0, 10),
    );
    assert.ok(!completion.items.some(item => item.detail === "Isolated PowerShell"));
    await assert.rejects(Promise.resolve(commands.executeCommand("pow.openSession")),
      /Trust this workspace before opening a PowerShell shared terminal/);
    await commands.executeCommand("pow.runSelection");
    assert.equal(window.terminals.length, 0);
    await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
  });

  test("does not run custom runspace rules in Restricted Mode", async () => {
    const directory = await mkdtemp(join(tmpdir(), "pow-rules-"));
    const restore = await useRunspaceRules(true, [await writeGetDateRule(directory)]);
    const document = await workspace.openTextDocument({ language: "powershell", content: "gci\nGet-Date\n" });
    const reported = diagnosticsWhen(document.uri, count => count > 0, specterDiagnostics);
    await window.showTextDocument(document);
    try {
      await reported;
      await delay(3000);
      const codes = specterDiagnostics(document.uri).map(diagnostic => diagnostic.code);
      assert.ok(codes.includes("AvoidUsingCmdletAliases"));
      assert.ok(!codes.includes("NoGetDate"));
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
      await restore();
      await rm(directory, { recursive: true, force: true });
    }
  });

  test("accepts a local parameter suggestion without changing its value in Restricted Mode", async () => {
    assert.equal(workspace.isTrusted, false);
    const tail = ":'keep' -Namespace 'other' -Count 1";
    const document = await workspace.openTextDocument({
      language: "powershell",
      content: `function Show-Selection { param($Name, $Namespace, $Count) }\nShow-Selection -naOld${tail}\n`,
    });
    const editor = await window.showTextDocument(document);
    try {
      const extension = extensions.getExtension("pow.pow");
      assert.ok(extension);
      await extension.activate();
      const position = new Position(1, "Show-Selection -na".length);
      const completion = await commands.executeCommand<CompletionList>(
        "vscode.executeCompletionItemProvider", document.uri, position,
      );
      const suggestions = completion.items.filter(item => item.detail === "Parameter of Show-Selection");
      assert.deepEqual(suggestions.map(item => item.label), ["-Name"]);
      assert.ok(suggestions[0].range instanceof Range && suggestions[0].range.isEqual(new Range(1, 15, 1, 21)));
      assert.ok(!completion.items.some(item => item.detail === "Isolated PowerShell" || item.detail === "PowerShell session"));

      const version = document.version;
      editor.selection = new Selection(position, position);
      await commands.executeCommand("editor.action.triggerSuggest");
      await eventually(async () => {
        await commands.executeCommand("acceptSelectedSuggestion");
        return document.version !== version;
      }, "VS Code did not accept the local parameter suggestion");
      assert.equal(document.lineAt(1).text, `Show-Selection -Name${tail}`);
      assert.equal(window.terminals.length, 0);
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("navigates from a function body parameter use and a named argument in Restricted Mode", async () => {
    assert.equal(workspace.isTrusted, false);
    const declaration = "function Show-Definition { param($Name, $Count); $nAME }";
    const document = await workspace.openTextDocument({
      language: "powershell",
      content: `${declaration}\nShow-Definition -nAME:'keep'\n`,
    });
    await window.showTextDocument(document);
    try {
      const extension = extensions.getExtension("pow.pow");
      assert.ok(extension);
      await extension.activate();
      const definitionsAt = (line: number, character: number) => commands.executeCommand<Location[] | undefined>(
        "vscode.executeDefinitionProvider", document.uri, new Position(line, character),
      );
      const definitions = await definitionsAt(1, "Show-Definition -n".length);
      assert.equal(definitions?.length ?? 0, 1, "The named argument must link to its local declaration");
      const definition = definitions?.[0];
      assert.ok(definition);
      assert.equal(definition.uri.toString(), document.uri.toString());
      assert.equal(definition.range.start.line, 0);
      assert.equal(document.getText(definition.range), "$Name");
      assert.deepEqual(await definitionsAt(1, "Show-Definition -nAME".length) ?? [], []);
      assert.deepEqual(await definitionsAt(1, "Show-Definition -nAME:".length) ?? [], []);
      const bodyDefinitions = await definitionsAt(0, declaration.lastIndexOf("$nAME") + 2);
      assert.equal(bodyDefinitions?.length ?? 0, 1, "A plain parameter use in the function body must link to its declaration");
      const bodyDefinition = bodyDefinitions?.[0];
      assert.ok(bodyDefinition);
      assert.equal(bodyDefinition.uri.toString(), definition.uri.toString());
      assert.ok(bodyDefinition.range.isEqual(definition.range));
      const hoversAt = (character: number) => commands.executeCommand<Hover[] | undefined>(
        "vscode.executeHoverProvider", document.uri, new Position(1, character),
      );
      const hover = (await hoversAt("Show-Definition -n".length))?.[0];
      assert.ok(hover, "The named argument must show a static hover");
      assert.ok(hover.range);
      assert.equal(document.getText(hover.range), "-nAME");
      const content = hover.contents.map(part => typeof part === "string" ? part : part.value).join(" ");
      assert.equal(content.replaceAll("\\", "").replaceAll("&nbsp;", " "),
        "PowerShell parameter -Name of Show-Definition (this document)");
      assert.deepEqual(await hoversAt("Show-Definition -nAME".length) ?? [], []);
      assert.equal(window.terminals.length, 0);
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("finds and highlights local parameter uses and named arguments in Restricted Mode", async () => {
    assert.equal(workspace.isTrusted, false);
    const declaration = "function Show-Parameter { param($Name); $Name }";
    const document = await workspace.openTextDocument({
      language: "powershell",
      content: `${declaration}\nShow-Parameter -nAME:'first'\nShow-Parameter -Name 'second'\nShow-Parameter -Na 'partial'\n`,
    });
    await window.showTextDocument(document);
    try {
      const extension = extensions.getExtension("pow.pow");
      assert.ok(extension);
      await extension.activate();
      const declarationStart = declaration.indexOf("$Name");
      const argumentStart = "Show-Parameter ".length;
      const references = await commands.executeCommand<Location[]>(
        "vscode.executeReferenceProvider", document.uri, new Position(0, declarationStart + 1),
      );
      assert.deepEqual((references ?? []).map(reference => [
        reference.uri.toString(), reference.range.start.line, document.getText(reference.range),
      ]), [
        [document.uri.toString(), 0, "$Name"],
        [document.uri.toString(), 0, "$Name"],
        [document.uri.toString(), 1, "-nAME"],
        [document.uri.toString(), 2, "-Name"],
      ]);
      const highlights = await commands.executeCommand<DocumentHighlight[]>(
        "vscode.executeDocumentHighlights", document.uri, new Position(1, argumentStart + 1),
      );
      assert.deepEqual((highlights ?? []).map(highlight => [
        highlight.range.start.line, document.getText(highlight.range), highlight.kind,
      ]), [
        [0, "$Name", DocumentHighlightKind.Write],
        [0, "$Name", DocumentHighlightKind.Read],
        [1, "-nAME", DocumentHighlightKind.Read],
        [2, "-Name", DocumentHighlightKind.Read],
      ]);
      assert.equal(window.terminals.length, 0);
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });

  test("opens the script parameter declaration from a direct use in Restricted Mode", async () => {
    assert.equal(workspace.isTrusted, false);
    const document = await workspace.openTextDocument({
      language: "powershell",
      content: "param($Path)\nWrite-Output $pATH\nfunction Get-Nested { Write-Output $Path }\n",
    });
    await window.showTextDocument(document);
    try {
      const extension = extensions.getExtension("pow.pow");
      assert.ok(extension);
      await extension.activate();
      const definitionAt = (line: number) => commands.executeCommand<Location[] | undefined>(
        "vscode.executeDefinitionProvider", document.uri, new Position(line, document.lineAt(line).text.indexOf("$") + 2),
      );
      const definitions = await definitionAt(1);
      assert.equal(definitions?.length ?? 0, 1, "The script parameter use must link to the top-level declaration");
      const definition = definitions?.[0];
      assert.ok(definition);
      assert.equal(definition.uri.toString(), document.uri.toString());
      assert.ok(definition.range.isEqual(new Range(0, 6, 0, 11)));
      assert.deepEqual(await definitionAt(2) ?? [], []);
      assert.equal(window.terminals.length, 0);
    } finally {
      await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
    }
  });
});
