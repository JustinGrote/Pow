import { writeFile } from "node:fs/promises";
import { join } from "node:path";
import { languages, workspace, type Diagnostic, type Uri } from "vscode";

export function serverDiagnostics(uri: Uri): Diagnostic[] {
  return languages.getDiagnostics(uri).filter(diagnostic => diagnostic.source !== "Specter");
}

export function specterDiagnostics(uri: Uri): Diagnostic[] {
  return languages.getDiagnostics(uri).filter(diagnostic => diagnostic.source === "Specter");
}

export function diagnosticsWhen(uri: Uri, predicate: (count: number) => boolean,
  select: (uri: Uri) => Diagnostic[] = serverDiagnostics): Promise<void> {
  return new Promise((resolve, reject) => {
    const subscription = languages.onDidChangeDiagnostics(event => {
      if (event.uris.some(changed => changed.toString() === uri.toString()) &&
          predicate(select(uri).length)) {
        finish(resolve);
      }
    });
    const timeout = setTimeout(() => finish(() => reject(new Error("Timed out waiting for PowerShell diagnostics."))), 15_000);
    function finish(done: () => void): void {
      clearTimeout(timeout);
      subscription.dispose();
      done();
    }
    if (predicate(select(uri).length)) {
      finish(resolve);
    }
  });
}

/** Writes a PowerShell rule module, which needs a runspace, that reports every Get-Date command as NoGetDate. */
export async function writeGetDateRule(directory: string): Promise<string> {
  const path = join(directory, "GetDateRule.psm1");
  await writeFile(path, [
    "function Measure-NoGetDate {",
    "  param([System.Management.Automation.Language.ScriptBlockAst] $ScriptBlockAst)",
    "  foreach ($command in $ScriptBlockAst.FindAll({ param($ast) $ast -is [System.Management.Automation.Language.CommandAst] }, $true)) {",
    "    if ($command.GetCommandName() -eq 'Get-Date') {",
    "      [pscustomobject]@{ Message = 'Avoid Get-Date.'; Extent = $command.Extent; Severity = 'Warning' }",
    "    }",
    "  }",
    "}",
    "Export-ModuleMember -Function Measure-NoGetDate",
    "",
  ].join("\n"));
  return path;
}

/** Sets the runspace rule settings globally and returns a function that restores them. */
export async function useRunspaceRules(enabled: boolean, paths: string[]): Promise<() => Promise<void>> {
  const settings = workspace.getConfiguration("pow.analysis");
  const previousEnabled = settings.inspect<boolean>("enableRunspaceRules")?.globalValue;
  const previousPaths = settings.inspect<string[]>("customRulePaths")?.globalValue;
  await settings.update("customRulePaths", paths, true);
  await settings.update("enableRunspaceRules", enabled, true);
  return async () => {
    await settings.update("enableRunspaceRules", previousEnabled, true);
    await settings.update("customRulePaths", previousPaths, true);
  };
}
