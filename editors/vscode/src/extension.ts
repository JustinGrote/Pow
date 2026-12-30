import { createHash, randomBytes, randomUUID } from "node:crypto";
import { stat } from "node:fs/promises";
import { basename, dirname, isAbsolute, join, resolve } from "node:path";
import { commands, debug, DebugAdapterExecutable, env, extensions, Position, RelativePattern, Uri, window, workspace, WorkspaceEdit, type ExtensionContext, type FileSystemWatcher, type Terminal, type TextEditor } from "vscode";
import type { LanguageClient } from "vscode-languageclient/node";
import { disposeEditorStatus, editorRequestFeature, registerEditorRequests } from "./editorRequests.js";
import { matchesOpenDocumentVersions } from "./fileRename.js";
import { registerPowerShellRuntime } from "./powerShellRuntime.js";

let connection: { client: LanguageClient; dispose(): Promise<void> } | undefined;
let starting: Promise<void> | undefined;
let specterWatchers: FileSystemWatcher[] = [];
let restarting: Promise<void> | undefined;
let session: {
  terminal: Terminal;
  pipeName: string;
  secret: string;
  debugPipe: string;
  editorPipe: string;
  editorTokenHash: string;
} | undefined;

export async function activate(context: ExtensionContext): Promise<void> {
  context.subscriptions.push(commands.registerCommand("pow.newSpecterConfiguration", async () => {
    if (!workspace.workspaceFolders?.length) {
      void window.showErrorMessage("Open a workspace folder before creating a Specter configuration.");
      return;
    }
    const root = workspace.workspaceFolders?.length === 1
      ? workspace.workspaceFolders[0]
      : await window.showWorkspaceFolderPick({ placeHolder: "Choose a workspace for the Specter configuration" });
    if (!root) return;

    const uri = Uri.joinPath(root.uri, "specter.json");
    if (!await createSpecterConfiguration(uri)) {
      void window.showErrorMessage("Pow could not create specter.json; the file may already exist.");
      return;
    }
    const document = await workspace.openTextDocument(uri);
    if (!await document.save()) {
      void window.showErrorMessage("Pow could not save the Specter configuration.");
      return;
    }
    await window.showTextDocument(document);
  }));
  let executable = registerPowerShellRuntime(context, next => {
    restarting = (async () => {
      // Startup failures are reported by the caller of start().
      await starting?.catch(() => undefined);
      const hadClient = connection !== undefined;
      executable = next;
      await stopLanguageClient();
      if (session) {
        const { terminal } = session;
        const wasActive = window.activeTerminal === terminal;
        session = undefined;
        terminal.dispose();
        const replacement = createSession().terminal;
        if (wasActive) replacement.show(true);
      }
      if (hadClient || session || hasPowerShellDocuments()) {
        await startLanguageClient(context, runtimeEnvironment());
      }
    })().finally(() => { restarting = undefined; });
    return restarting;
  });
  const runtimeEnvironment = () => ({ ...process.env, ...(executable !== undefined && { POW_PWSH: executable }) });
  const hasPowerShellDocuments = () => workspace.textDocuments.some(document => document.languageId === "powershell");
  const start = () => (restarting ?? startLanguageClient(context, runtimeEnvironment())).catch((error: unknown) => {
    void window.showErrorMessage(`Pow could not start: ${String(error)}`);
  });
  context.subscriptions.push(debug.registerDebugAdapterDescriptorFactory("pow", {
    async createDebugAdapterDescriptor(debugSession) {
      if (!workspace.isTrusted) {
        throw new Error("Trust this workspace before running a PowerShell debugging session.");
      }
      await restarting;
      const env = runtimeEnvironment();
      if (debugSession.configuration.request === "attach") {
        if (!session) {
          throw new Error("Run Pow: Open Shared Terminal before attaching.");
        }
        return new DebugAdapterExecutable(serverPath(context), ["dap"], {
          env: { ...env, POW_DAP_PIPE: session.debugPipe },
        });
      }
      return new DebugAdapterExecutable(serverPath(context), ["dap"], { env });
    },
  }));
  function createSession() {
    const pipeName = `pow-${randomUUID().replaceAll("-", "")}`;
    const debugPipe = `pow-d-${randomUUID().replaceAll("-", "")}`;
    const secret = randomUUID().replaceAll("-", "");
    const editorPipe = `pow-e-${randomUUID().replaceAll("-", "")}`;
    const editorToken = randomBytes(32);
    // Only a verifier, not the terminal's credential, may appear in LSP traces.
    const editorTokenHash = createHash("sha256").update(editorToken).digest("hex");
    const loadProfiles = workspace.getConfiguration("pow").get("loadTerminalProfiles", true);
    const terminal = window.createTerminal({
      name: "Pow",
      shellPath: executable ?? "pwsh",
      shellArgs: [
        "-NoLogo", ...(loadProfiles ? [] : ["-NoProfile"]), "-NoExit", "-CustomPipeName", debugPipe,
        "-Command", terminalCommand(context),
      ],
      env: {
        POW_SESSION_PIPE: pipeName,
        POW_SESSION_SECRET: secret,
        POW_EDITOR_PIPE: editorPipe,
        POW_EDITOR_TOKEN: editorToken.toString("hex"),
      },
    });
    return session = { terminal, pipeName, secret, debugPipe, editorPipe, editorTokenHash };
  }
  async function openSession(preserveFocus: boolean): Promise<{ terminal: Terminal | undefined; created: boolean }> {
    if (!workspace.isTrusted) {
      throw new Error("Trust this workspace before opening a PowerShell shared terminal.");
    }
    await restarting;
    const created = !session;
    const { terminal } = session ?? createSession();
    terminal.show(preserveFocus);
    if (created && connection?.client.isRunning()) {
      await publishSession().catch(reportSessionError);
    } else {
      await start();
    }
    return { terminal: session?.terminal, created };
  }
  context.subscriptions.push(commands.registerCommand("pow.openSession", async () => (await openSession(false)).terminal));
  context.subscriptions.push(commands.registerCommand("pow.runSelection", async () => {
    const editor = window.activeTextEditor;
    if (editor?.document.languageId !== "powershell") return;
    const text = selectedCode(editor);
    if (!text.trim()) return;
    let opened: Awaited<ReturnType<typeof openSession>>;
    try {
      opened = await openSession(true);
    } catch (error) {
      void window.showErrorMessage(error instanceof Error ? error.message : String(error));
      return;
    }
    const { terminal, created } = opened;
    if (!terminal) return;
    await runInTerminal(terminal, text, created);
  }));
  context.subscriptions.push(commands.registerCommand("pow.showHelp", async () => {
    const editor = window.activeTextEditor;
    if (editor?.document.languageId !== "powershell") return;
    if (!workspace.isTrusted) {
      void window.showInformationMessage("Trust this workspace to show PowerShell command help.");
      return;
    }
    await (restarting ?? starting)?.catch(() => undefined);
    const client = connection?.client;
    if (!client?.isRunning()) {
      void window.showInformationMessage("Pow is not running.");
      return;
    }
    const help = await client.sendRequest<{ name: string; uri: string } | null>("powershell/commandHelpUri", {
      textDocument: { uri: editor.document.uri.toString() },
      position: client.code2ProtocolConverter.asPosition(editor.selection.active),
    });
    const uri = help ? Uri.parse(help.uri, true) : undefined;
    if (!help || !uri || (uri.scheme !== "https" && uri.scheme !== "http")) {
      void window.showInformationMessage("No online help was found for the PowerShell command at the cursor.");
      return;
    }
    await env.openExternal(uri);
    return help.uri;
  }));
  context.subscriptions.push(window.onDidCloseTerminal(terminal => {
    if (session?.terminal === terminal) {
      session = undefined;
      disposeEditorStatus();
      updateSession();
    }
  }));
  context.subscriptions.push(workspace.onDidGrantWorkspaceTrust(updateSession));
  // Relative custom rule paths resolve against the first workspace folder.
  context.subscriptions.push(workspace.onDidChangeWorkspaceFolders(updateSession));
  context.subscriptions.push(workspace.onDidChangeWorkspaceFolders(watchSpecterConfiguration));
  watchSpecterConfiguration();
  context.subscriptions.push({ dispose: () => specterWatchers.forEach(watcher => watcher.dispose()) });
  context.subscriptions.push(workspace.onDidChangeConfiguration(event => {
    if (event.affectsConfiguration("pow.enableIsolatedCompletion") || event.affectsConfiguration("pow.analysis") ||
        event.affectsConfiguration("pow.sharedTerminal")) {
      updateSession();
    }
    if (event.affectsConfiguration("pow.semanticHighlighting")) {
      void publishHighlightingSettings().catch((error: unknown) => {
        void window.showErrorMessage(`Pow could not apply the highlighting setting: ${String(error)}`);
      });
    }
    if (event.affectsConfiguration("pow.specter")) {
      watchSpecterConfiguration();
      void publishHighlightingSettings().catch((error: unknown) => {
        void window.showErrorMessage(`Pow could not apply Specter settings: ${String(error)}`);
      });
    }
    if (event.affectsConfiguration("pow.formatting")) {
      void publishHighlightingSettings().catch((error: unknown) => {
        void window.showErrorMessage(`Pow could not apply the formatting setting: ${String(error)}`);
      });
    }
  }));
  context.subscriptions.push(workspace.onDidOpenTextDocument(document => {
    if (document.languageId === "powershell") {
      void start();
    }
  }));
  if (hasPowerShellDocuments()) {
    await start();
  }
}

// The client's own watcher misses other file names and files outside the workspace.
function watchSpecterConfiguration(): void {
  specterWatchers.forEach(watcher => watcher.dispose());
  const configured = workspace.getConfiguration("pow").get("specter.configurationPath", "").trim();
  const paths = !configured ? [] : isAbsolute(configured) ? [configured] :
    (workspace.workspaceFolders ?? []).map(folder => resolve(folder.uri.fsPath, configured));
  specterWatchers = paths.map(path => {
    const watcher = workspace.createFileSystemWatcher(
      new RelativePattern(Uri.file(dirname(path)), basename(path).replace(/[*?{}[\]]/g, "[$&]")));
    // LSP FileChangeType: 1 created, 2 changed, 3 deleted.
    const notify = (type: number) => (uri: Uri) => {
      const client = connection?.client;
      if (client?.isRunning()) {
        void client.sendNotification("workspace/didChangeWatchedFiles",
          { changes: [{ uri: client.code2ProtocolConverter.asUri(uri), type }] });
      }
    };
    watcher.onDidCreate(notify(1));
    watcher.onDidChange(notify(2));
    watcher.onDidDelete(notify(3));
    return watcher;
  });
}

export async function createSpecterConfiguration(uri: Uri): Promise<boolean> {
  const edit = new WorkspaceEdit();
  edit.createFile(uri, { overwrite: false, ignoreIfExists: false });
  edit.insert(uri, new Position(0, 0), JSON.stringify({
    $schema: "https://raw.githubusercontent.com/justingrote/pow/main/schemas/specter.schema.json",
    Rules: {},
  }, null, 2) + "\n");
  return workspace.applyEdit(edit);
}

async function startLanguageClient(context: ExtensionContext, env: NodeJS.ProcessEnv): Promise<void> {
  if (starting) {
    return starting;
  }
  if (connection) {
    return;
  }
  if (extensions.getExtension("ms-vscode.PowerShell")) {
    void window.showWarningMessage(
      "Pow did not start because the official PowerShell extension is enabled. Disable one extension for this workspace.",
    );
    return;
  }

  starting = (async () => {
    const { LanguageClient, State, WillRenameFilesRequest } = await import("vscode-languageclient/node");
    const files = workspace.createFileSystemWatcher("**/{*.ps1,*.psm1,*.psd1,specter.json,.editorconfig}");
    const pending: LanguageClient = new LanguageClient(
      "nativePowerShell",
      "Pow",
      { command: serverPath(context), options: { env } },
      {
        documentSelector: [{ language: "powershell", scheme: "file" }, { language: "powershell", scheme: "untitled" }],
        // A function, so that an automatic restart reads the current settings.
        initializationOptions: () => ({
          workspaceDiagnostics: workspace.getConfiguration("pow").get("workspaceDiagnostics", true),
          ...highlightingSettings(),
          runspaceTimeoutNotification: true,
          showReferencesCommand: true,
        }),
        synchronize: { fileEvents: files },
        middleware: {
          async resolveCodeLens(lens, token, next) {
            const resolved = await next(lens, token);
            const argument = resolved?.command?.command === "pow.showReferences" ? resolved.command.arguments?.[0] : undefined;
            if (resolved?.command && isReferencesLensArgument(argument)) {
              const converter = pending.protocol2CodeConverter;
              resolved.command = {
                ...resolved.command,
                command: "editor.action.showReferences",
                arguments: [converter.asUri(argument.uri), converter.asPosition(argument.position),
                  argument.locations.map((location) => converter.asLocation(location))],
              };
            }
            return resolved;
          },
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
                  pending.outputChannel.warn("Pow could not check the terminal editor's local file.");
                }
                return { success: false };
              }
              return isActive() ? next(params, token) : { success: false };
            },
          },
        },
      },
    );
    pending.registerFeature(editorRequestFeature);
    registerEditorRequests(pending, editorSession => workspace.isTrusted && session?.editorPipe === editorSession);
    try {
      pending.onNotification("powershell/runspaceTimeout", ({ message }: { message: string }) => {
        window.setStatusBarMessage(`$(warning) ${message}`, 10_000);
      });
      await pending.start();
    } catch (error) {
      files.dispose();
      await pending.dispose();
      throw error;
    }
    const state = pending.onDidChangeState(({ newState }) => {
      if (newState === State.Running) updateSession();
    });
    connection = {
      client: pending,
      dispose() {
        state.dispose();
        files.dispose();
        return pending.dispose();
      },
    };
    await publishSession();
  })().finally(() => { starting = undefined; });
  return starting;
}

function highlightingSettings() {
  return {
    semanticHighlightingParser: workspace.getConfiguration("pow").get("semanticHighlighting.usePowerShellParser", true),
    specterConfigurationPath: workspace.getConfiguration("pow").get("specter.configurationPath", ""),
    formattingPreset: workspace.getConfiguration("pow").get("formatting.preset", ""),
  };
}

async function publishHighlightingSettings(): Promise<void> {
  await starting?.catch(() => undefined);
  const client = connection?.client;
  if (client?.isRunning()) {
    await client.sendNotification("workspace/didChangeConfiguration", { settings: highlightingSettings() });
  }
}

async function stopLanguageClient(): Promise<void> {
  const previous = connection;
  connection = undefined;
  await previous?.dispose();
}

async function publishSession(): Promise<void> {
  const client = connection?.client;
  if (!client?.isRunning()) return;
  const endpoint = workspace.isTrusted ? session : undefined;
  await Promise.all([
    client.sendNotification("powershell/setCompletionSession", {
      pipeName: endpoint?.pipeName,
      secret: endpoint?.secret,
      isolated: workspace.isTrusted && workspace.getConfiguration("pow").get("enableIsolatedCompletion", true),
      timeoutSeconds: workspace.getConfiguration("pow").get("sharedTerminal.timeout", 5),
    }),
    client.sendNotification("powershell/setEditorSession", {
      pipeName: endpoint?.editorPipe,
      tokenHash: endpoint?.editorTokenHash,
    }),
    client.sendNotification("powershell/setRunspaceRules", runspaceRules()),
  ]);
}

function runspaceRules(): { enabled: boolean; rulePaths: string[] } {
  const settings = workspace.getConfiguration("pow.analysis");
  if (!workspace.isTrusted || !settings.get("enableRunspaceRules", false)) {
    return { enabled: false, rulePaths: [] };
  }
  const root = workspace.workspaceFolders?.[0]?.uri.fsPath;
  // Settings files are not schema-checked, so a hand-written single string is accepted too.
  const configured = settings.get<unknown>("customRulePaths", []);
  const rulePaths = (Array.isArray(configured) ? configured : [configured])
    .filter((path): path is string => typeof path === "string" && path.length > 0)
    .map(path => root ? resolve(root, path) : path)
    .filter(path => isAbsolute(path));
  return { enabled: true, rulePaths };
}

function updateSession(): void {
  void publishSession().catch(reportSessionError);
}

function reportSessionError(): void {
  void window.showErrorMessage("Pow could not update the terminal session.");
}

// Joins the non-empty selections in document order, or uses the cursor's line when nothing is selected.
function selectedCode(editor: TextEditor): string {
  const selections = editor.selections.filter(selection => !selection.isEmpty)
    .sort((a, b) => a.start.compareTo(b.start));
  if (selections.length === 0) return editor.document.lineAt(editor.selection.active.line).text;
  return selections.map(selection => editor.document.getText(selection)).join("\n");
}

const shellIntegrationTimeoutMs = 3_000;

async function runInTerminal(terminal: Terminal, text: string, created: boolean): Promise<void> {
  const code = text.replace(/\r\n?/g, "\n").replace(/\s+$/, "");
  // A new terminal may still be starting; wait briefly in case it reports shell integration.
  const shellIntegration = terminal.shellIntegration ?? (created ? await new Promise<Terminal["shellIntegration"]>(resolve => {
    const timer = setTimeout(() => { subscription.dispose(); resolve(undefined); }, shellIntegrationTimeoutMs);
    const subscription = window.onDidChangeTerminalShellIntegration(event => {
      if (event.terminal !== terminal) return;
      clearTimeout(timer);
      subscription.dispose();
      resolve(event.shellIntegration);
    });
  }) : undefined);
  if (shellIntegration) {
    shellIntegration.executeCommand(code);
  } else if (!code.includes("\n")) {
    terminal.sendText(code, true);
  } else {
    // Without shell integration, each sent line would run as soon as it parses, so run the
    // whole selection as one dot-sourced script block in the prompt's scope instead.
    const encoded = Buffer.from(code, "utf8").toString("base64");
    terminal.sendText(`. ([scriptblock]::Create([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('${encoded}'))))`, true);
  }
}

function serverPath(context: ExtensionContext): string {
  const command = process.env.POW_SERVER ?? context.asAbsolutePath(
    process.platform === "win32" ? "server/pow.exe" : "server/pow",
  );
  if (!isAbsolute(command)) {
    throw new Error("POW_SERVER must be an absolute executable path.");
  }
  return command;
}

function terminalCommand(context: ExtensionContext): string {
  const manifest = join(dirname(serverPath(context)), "module", "Pow.psd1").replaceAll("'", "''");
  return `$ErrorActionPreference = 'Stop'; Import-Module -Name '${manifest}'; Start-TerminalSession`;
}

export async function deactivate(): Promise<void> {
  try {
    await restarting;
    await starting;
  } finally {
    const terminal = session?.terminal;
    session = undefined;
    terminal?.dispose();
    await stopLanguageClient();
  }
}

type ReferencesLensArgument = {
  uri: string;
  position: { line: number; character: number };
  locations: { uri: string; range: { start: { line: number; character: number }; end: { line: number; character: number } } }[];
};

function isReferencesLensArgument(value: unknown): value is ReferencesLensArgument {
  const argument = value as Partial<ReferencesLensArgument> | undefined;
  return typeof argument?.uri === "string" && typeof argument.position?.line === "number" &&
    Array.isArray(argument.locations);
}
