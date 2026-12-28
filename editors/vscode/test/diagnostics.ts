import { languages, type Uri } from "vscode";

export function diagnosticsWhen(uri: Uri, predicate: (count: number) => boolean): Promise<void> {
  return new Promise((resolve, reject) => {
    const subscription = languages.onDidChangeDiagnostics(event => {
      if (event.uris.some(changed => changed.toString() === uri.toString()) &&
          predicate(languages.getDiagnostics(uri).length)) {
        finish(resolve);
      }
    });
    const timeout = setTimeout(() => finish(() => reject(new Error("Timed out waiting for PowerShell diagnostics."))), 15_000);
    function finish(done: () => void): void {
      clearTimeout(timeout);
      subscription.dispose();
      done();
    }
    if (predicate(languages.getDiagnostics(uri).length)) {
      finish(resolve);
    }
  });
}
