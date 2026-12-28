import { createHash, randomBytes, randomUUID } from "node:crypto";
import { stat } from "node:fs/promises";
import { dirname, isAbsolute, join } from "node:path";
import { commands, debug, DebugAdapterExecutable, extensions, Uri, window, workspace, type ExtensionContext, type Terminal } from "vscode";
import type { LanguageClient } from "vscode-languageclient/node";
import { matchesOpenDocumentVersions } from "./fileRename.js";
import { registerPowerShellRuntime } from "./powerShellRuntime.js";

let client: LanguageClient | undefined;
let starting: Promise<void> | undefined;
let session: {
  terminal: Terminal;
  pipeName: string;
  secret: string;
  debugPipe: string;
  editorPipe: string;
  editorTokenHash: string;
} | undefined;

export async function activate(context: ExtensionContext): Promise<void> {
  const executable = registerPowerShellRuntime(context);
  const env = { ...process.env, ...(executable !== undefined && { POWERSHELL_LSP_PWSH: executable }) };
  const start = () => startLanguageClient(context, env).catch((error: unknown) => {
    void window.showErrorMessage(`PowerShell LSP could not start: ${String(error)}`);
  });
  context.subscriptions.push(debug.registerDebugAdapterDescriptorFactory("powershell-lsp", {
    createDebugAdapterDescriptor(debugSession) {
      if (!workspace.isTrusted) {
        throw new Error("Trust this workspace before running a PowerShell debugging session.");
      }
      if (debugSession.configuration.request === "attach") {
        if (!session) {
          throw new Error("Run PowerShell LSP: Open Shared Terminal before attaching.");
        }
        return new DebugAdapterExecutable(serverPath(context), ["dap"], {
          env: { ...env, POWERSHELL_LSP_DAP_PIPE: session.debugPipe },
        });
      }
      return new DebugAdapterExecutable(serverPath(context), ["dap"], { env });
    },
  }));
  context.subscriptions.push(commands.registerCommand("powershellLsp.openSession", async () => {
    if (!workspace.isTrusted) {
      throw new Error("Trust this workspace before opening a PowerShell shared terminal.");
    }
    let created = false;
    if (!session) {
      const pipeName = `pow-lsp-${randomUUID().replaceAll("-", "")}`;
      // macOS includes the temporary directory and CoreFxPipe_ prefix in its socket path limit.
      const debugPipe = `pow-dap-${randomUUID().replaceAll("-", "")}`;
      const secret = randomUUID().replaceAll("-", "");
      const editorPipe = `pow-ed-${randomUUID().replaceAll("-", "")}`;
      const editorToken = randomBytes(32);
      // Only a verifier, not the terminal's credential, may appear in LSP traces.
      const editorTokenHash = createHash("sha256").update(editorToken).digest("hex");
      const loadProfiles = workspace.getConfiguration("powershellLsp").get("loadTerminalProfiles", true);
      const terminal = window.createTerminal({
        name: "PowerShell LSP",
        shellPath: executable ?? "pwsh",
        shellArgs: [
          "-NoLogo", ...(loadProfiles ? [] : ["-NoProfile"]), "-NoExit", "-CustomPipeName", debugPipe,
          "-File", join(dirname(serverPath(context)), "module", "Start-TerminalSession.ps1"),
        ],
        env: {
          POWERSHELL_LSP_SESSION_PIPE: pipeName,
          POWERSHELL_LSP_SESSION_SECRET: secret,
          POWERSHELL_LSP_EDITOR_PIPE: editorPipe,
          POWERSHELL_LSP_EDITOR_TOKEN: editorToken.toString("hex"),
        },
      });
      session = { terminal, pipeName, secret, debugPipe, editorPipe, editorTokenHash };
      created = true;
    }
    session.terminal.show();
    if (created && client?.isRunning()) {
      await publishSession().catch(reportSessionError);
    } else {
      await start();
    }
    return session?.terminal;
  }));
  context.subscriptions.push(window.onDidCloseTerminal(terminal => {
    if (session?.terminal === terminal) {
      session = undefined;
      updateSession();
    }
  }));
  context.subscriptions.push(workspace.onDidGrantWorkspaceTrust(updateSession));
  context.subscriptions.push(workspace.onDidChangeConfiguration(event => {
    if (event.affectsConfiguration("powershellLsp.enableIsolatedCompletion")) {
      updateSession();
    }
  }));
  context.subscriptions.push(workspace.onDidOpenTextDocument(document => {
    if (document.languageId === "powershell") {
      void start();
    }
  }));
  if (workspace.textDocuments.some(document => document.languageId === "powershell")) {
    await start();
  }
}

async function startLanguageClient(context: ExtensionContext, env: NodeJS.ProcessEnv): Promise<void> {
  if (client) {
    return;
  }
  if (starting) {
    return starting;
  }
  if (extensions.getExtension("ms-vscode.PowerShell")) {
    void window.showWarningMessage(
      "PowerShell LSP did not start because the official PowerShell extension is enabled. Disable one extension for this workspace.",
    );
    return;
  }

  starting = (async () => {
    const { LanguageClient, State, WillRenameFilesRequest } = await import("vscode-languageclient/node");
    const files = workspace.createFileSystemWatcher("**/*.{ps1,psm1,psd1}");
    const pending: LanguageClient = new LanguageClient(
      "nativePowerShell",
      "PowerShell LSP",
      { command: serverPath(context), options: { env } },
      {
        documentSelector: [{ language: "powershell", scheme: "file" }, { language: "powershell", scheme: "untitled" }],
        initializationOptions: {
          workspaceDiagnostics: workspace.getConfiguration("powershellLsp").get("workspaceDiagnostics", false),
        },
        synchronize: { fileEvents: files },
        middleware: {
          workspace: {
            async willRenameFiles(event) {
              const params = pending.code2ProtocolConverter.asWillRenameFilesParams(event);
              const reply = await pending.sendRequest(WillRenameFilesRequest.type, params, event.token);
              if (!reply || event.token.isCancellationRequested) return;

              // The protocol versions are lost when converting to VS Code's WorkspaceEdit.
              const edit = await pending.protocol2CodeConverter.asWorkspaceEdit(reply, event.token);
              if (event.token.isCancellationRequested) return;
              if (!matchesOpenDocumentVersions(reply, workspace.textDocuments)) {
                pending.outputChannel.warn("Skipped PowerShell link updates because an open caller changed during the file rename.");
                return;
              }
              return edit;
            },
          },
          window: {
            async showDocument(params, token, next) {
              const { powershellEditorSession } = params as typeof params & { powershellEditorSession?: string };
              if (powershellEditorSession === undefined) return next(params, token);

              const isActive = () => workspace.isTrusted && session?.editorPipe === powershellEditorSession &&
                !token.isCancellationRequested;
              if (!isActive() || params.external) return { success: false };
              const uri = Uri.parse(params.uri);
              if (uri.scheme !== "file" || uri.authority) return { success: false };
              try {
                if (!(await stat(uri.fsPath)).isFile()) return { success: false };
              } catch (error) {
                const code = error instanceof Error && "code" in error ? error.code : undefined;
                if (isActive() && code !== "ENOENT" && code !== "ENOTDIR" && code !== "EINVAL" &&
                    code !== "ENAMETOOLONG" && code !== "ELOOP" && code !== "ERR_INVALID_ARG_VALUE") {
                  pending.outputChannel.warn("PowerShell LSP could not check the terminal editor's local file.");
                }
                return { success: false };
              }
              return isActive() ? next(params, token) : { success: false };
            },
          },
        },
      },
    );
    try {
      await pending.start();
    } catch (error) {
      files.dispose();
      await pending.dispose();
      throw error;
    }
    context.subscriptions.push(files, pending.onDidChangeState(({ newState }) => {
      if (newState === State.Running) updateSession();
    }));
    client = pending;
    await publishSession();
  })().finally(() => { starting = undefined; });
  return starting;
}

async function publishSession(): Promise<void> {
  if (!client?.isRunning()) return;
  const endpoint = workspace.isTrusted ? session : undefined;
  await Promise.all([
    client.sendNotification("powershell/setCompletionSession", {
      pipeName: endpoint?.pipeName,
      secret: endpoint?.secret,
      isolated: workspace.isTrusted && workspace.getConfiguration("powershellLsp").get("enableIsolatedCompletion", true),
    }),
    client.sendNotification("powershell/setEditorSession", {
      pipeName: endpoint?.editorPipe,
      tokenHash: endpoint?.editorTokenHash,
    }),
  ]);
}

function updateSession(): void {
  void publishSession().catch(reportSessionError);
}

function reportSessionError(): void {
  void window.showErrorMessage("PowerShell LSP could not update the terminal session.");
}

function serverPath(context: ExtensionContext): string {
  const command = process.env.POWERSHELL_LSP_SERVER ?? context.asAbsolutePath(
    process.platform === "win32" ? "server/powershell-lsp.exe" : "server/powershell-lsp",
  );
  if (!isAbsolute(command)) {
    throw new Error("POWERSHELL_LSP_SERVER must be an absolute executable path.");
  }
  return command;
}

export async function deactivate(): Promise<void> {
  const terminal = session?.terminal;
  session = undefined;
  terminal?.dispose();
  try {
    await starting;
  } finally {
    await client?.stop();
  }
}
