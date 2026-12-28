import { strict as assert } from "node:assert";
import { mkdir, rm, writeFile } from "node:fs/promises";
import { basename, dirname, join } from "node:path";
import { commands, DiagnosticSeverity, extensions, languages, Uri, window, workspace } from "vscode";
import { diagnosticsWhen } from "./diagnostics.js";

suite("PowerShell workspace diagnostics in VS Code", () => {
  test("finds and clears syntax diagnostics for a file that was never opened", async () => {
    const extension = extensions.getExtension("powershell-lsp.native-powershell-lsp");
    assert.ok(extension);
    if (process.env.POWERSHELL_LSP_TEST_VSIX) {
      assert.equal(process.env.POWERSHELL_LSP_SERVER, undefined);
      assert.ok(extension.extensionPath.includes(".vscode-test"));
    }
    assert.equal(workspace.getConfiguration("powershellLsp").get("workspaceDiagnostics"), true);
    const root = workspace.workspaceFolders?.[0]?.uri.fsPath;
    assert.ok(root);
    assert.equal(basename(root), "vscode-workspace-diagnostics-fixture");
    assert.equal(basename(dirname(root)), "artifacts");
    await mkdir(dirname(root), { recursive: true });
    await mkdir(root);
    const file = Uri.file(join(root, "closed # test.ps1"));
    const assertClosed = () => assert.ok(workspace.textDocuments.every(document => document.uri.toString() !== file.toString()));
    try {
      await writeFile(file.fsPath, "function Closed {\n");
      const active = await workspace.openTextDocument({ language: "powershell", content: "'activate the language client'\n" });
      await window.showTextDocument(active);
      await diagnosticsWhen(file, count => count === 1);
      assertClosed();
      const [diagnostic] = languages.getDiagnostics(file);
      assert.equal(diagnostic.source, "PowerShell");
      assert.equal(diagnostic.code, "MissingEndCurlyBrace");
      assert.equal(diagnostic.severity, DiagnosticSeverity.Error);
      await rm(file.fsPath);
      await diagnosticsWhen(file, count => count === 0);
      assertClosed();
    } finally {
      try {
        await commands.executeCommand("workbench.action.revertAndCloseActiveEditor");
      } finally {
        await rm(root, { recursive: true, force: true });
      }
    }
  });
});
