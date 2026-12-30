import { Selection, TabInputText, TextEditorRevealType, window, workspace, type CancellationToken, type Disposable, type TextDocument } from "vscode";
import type { LanguageClient, StaticFeature } from "vscode-languageclient/node";

/** The parameters of the server's `powershell/editorRequest` request for the shared terminal's `$psEditor`. */
interface EditorRequest {
  kind: "getEditorContext" | "newFile" | "closeFile" | "saveFile" | "setSelection" | "setStatusBarMessage";
  session: string;
  uri?: string;
  targetUri?: string;
  text?: string;
  range?: { start: { line: number; character: number }; end: { line: number; character: number } };
  timeout?: number;
}

type EditorStatus = "ok" | "noActiveEditor" | "notOpen" | "alreadyExists" | "invalidRange" | "rejected" | "unsupported";

/** Advertises `powershell/editorRequest` support through an experimental client capability. */
export const editorRequestFeature: StaticFeature = {
  fillClientCapabilities(capabilities) {
    capabilities.experimental = { ...capabilities.experimental as object | undefined, powershellEditorRequests: true };
  },
  initialize() { /* Static capability only. */ },
  getState: () => ({ kind: "static" }),
  clear() { /* Nothing to release. */ },
};

let statusMessage: Disposable | undefined;

export function registerEditorRequests(client: LanguageClient, isActive: (session: string) => boolean): Disposable {
  return client.onRequest("powershell/editorRequest", async (params: EditorRequest, token: CancellationToken) => {
    if (!isActive(params.session) || token.isCancellationRequested) return { status: "rejected" };
    try {
      return await handle(client, params, () => isActive(params.session) && !token.isCancellationRequested);
    } catch {
      client.outputChannel.warn("Pow could not complete a $psEditor request.");
      return { status: "rejected" };
    }
  });
}

async function handle(client: LanguageClient, params: EditorRequest, isActive: () => boolean):
  Promise<{ status: EditorStatus; context?: unknown }> {
  const toUri = (uri: string) => client.protocol2CodeConverter.asUri(uri);
  const findDocument = (uri: string): TextDocument | undefined => {
    const target = toUri(uri).toString();
    return workspace.textDocuments.find(document => document.uri.toString() === target);
  };

  switch (params.kind) {
    case "getEditorContext": {
      const editor = window.activeTextEditor;
      if (!editor) return { status: "noActiveEditor" };
      const { document, selection } = editor;
      return {
        status: "ok",
        context: {
          uri: client.code2ProtocolConverter.asUri(document.uri),
          languageId: document.languageId,
          version: document.version,
          text: document.getText(),
          selection: client.code2ProtocolConverter.asRange(selection),
          cursor: client.code2ProtocolConverter.asPosition(selection.active),
        },
      };
    }
    case "newFile": {
      const document = await workspace.openTextDocument({ language: "powershell", content: params.text ?? "" });
      if (!isActive()) return { status: "rejected" };
      await window.showTextDocument(document);
      return { status: "ok" };
    }
    case "closeFile": {
      if (!params.uri) return { status: "rejected" };
      const target = toUri(params.uri).toString();
      const tabs = window.tabGroups.all.flatMap(group => group.tabs)
        .filter(tab => tab.input instanceof TabInputText && tab.input.uri.toString() === target);
      if (tabs.length === 0) return { status: "notOpen" };
      return { status: await window.tabGroups.close(tabs) ? "ok" : "rejected" };
    }
    case "saveFile": {
      const document = params.uri ? findDocument(params.uri) : undefined;
      if (!document) return { status: "notOpen" };
      if (!params.targetUri) {
        // Saving an untitled document would open a dialog that the terminal cannot wait for.
        if (document.isUntitled) return { status: "rejected" };
        return { status: await document.save() ? "ok" : "rejected" };
      }
      const target = toUri(params.targetUri);
      if (target.scheme !== "file" || target.authority) return { status: "rejected" };
      try {
        await workspace.fs.stat(target);
        return { status: "alreadyExists" };
      } catch {
        // The destination does not exist.
      }
      if (!isActive()) return { status: "rejected" };
      await workspace.fs.writeFile(target, new TextEncoder().encode(document.getText()));
      await window.showTextDocument(await workspace.openTextDocument(target));
      return { status: "ok" };
    }
    case "setSelection": {
      if (!params.uri || !params.range) return { status: "rejected" };
      const document = findDocument(params.uri);
      if (!document) return { status: "notOpen" };
      const range = client.protocol2CodeConverter.asRange(params.range);
      if (!document.validateRange(range).isEqual(range)) return { status: "invalidRange" };
      const editor = window.visibleTextEditors.find(candidate => candidate.document === document) ??
        await window.showTextDocument(document);
      if (!isActive()) return { status: "rejected" };
      editor.selection = new Selection(range.start, range.end);
      editor.revealRange(range, TextEditorRevealType.InCenterIfOutsideViewport);
      return { status: "ok" };
    }
    case "setStatusBarMessage": {
      statusMessage?.dispose();
      const text = params.text ?? "";
      statusMessage = params.timeout ? window.setStatusBarMessage(text, params.timeout) : window.setStatusBarMessage(text);
      return { status: "ok" };
    }
    default:
      return { status: "unsupported" };
  }
}

export function disposeEditorStatus(): void {
  statusMessage?.dispose();
  statusMessage = undefined;
}
