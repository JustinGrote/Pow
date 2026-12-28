import { Uri, type TextDocument } from "vscode";
import type { WorkspaceEdit } from "vscode-languageclient/node";

export function matchesOpenDocumentVersions(edit: WorkspaceEdit, documents: readonly TextDocument[]): boolean {
  const versions = new Map(documents.map(document => [document.uri.toString(), document.version]));
  return !!edit.documentChanges?.length && edit.documentChanges.every(change =>
    "textDocument" in change && typeof change.textDocument.version === "number" &&
    versions.get(Uri.parse(change.textDocument.uri).toString()) === change.textDocument.version);
}
