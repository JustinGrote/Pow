import { languages, type Diagnostic, type Uri } from "vscode";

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
