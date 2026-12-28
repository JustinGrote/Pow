import { dirname, join } from "node:path";
import { commands, languages, ProgressLocation, window, type ExtensionContext, type QuickPickItem } from "vscode";
import { discoverLocalPowerShell, downloadedPowerShell, installPowerShellRelease, listPowerShellReleases } from "./powerShellReleases.js";

const selectionKey = "powerShellRuntime";
const selectCommand = "powershellLsp.selectPowerShell";
const installCommand = "powershellLsp.installPowerShell";

interface RuntimeSelection {
  label: string;
  executable: string;
}

export function registerPowerShellRuntime(context: ExtensionContext): string | undefined {
  const active = context.globalState.get<RuntimeSelection>(selectionKey);
  const defaultExecutable = process.env.POWERSHELL_LSP_PWSH;
  const storage = join(context.globalStorageUri.fsPath, "powershell");
  const status = languages.createLanguageStatusItem("powershellLsp.runtime", "powershell");
  status.name = "Pow PowerShell runtime";
  status.text = active?.label ?? "PowerShell (Default)";
  status.detail = active?.executable ?? defaultExecutable ?? "pwsh on PATH";
  status.command = { command: selectCommand, title: "Select or Install PowerShell" };

  async function switchTo(selection: RuntimeSelection | undefined, message: string): Promise<void> {
    if (selection?.executable === active?.executable) return;
    const action = await window.showInformationMessage(message, { modal: true }, "Use and Reload");
    if (action !== "Use and Reload") return;
    await context.globalState.update(selectionKey, selection);
    await commands.executeCommand("workbench.action.reloadWindow");
  }

  async function install(): Promise<void> {
    const [{ channels, releases }, downloaded] = await window.withProgress({
      location: ProgressLocation.Notification,
      title: "Pow: Checking PowerShell releases on GitHub",
    }, () => Promise.all([listPowerShellReleases(), downloadedPowerShell(storage)]));
    const installed = new Map(downloaded.map(({ version, executable }) => [version, executable]));
    const choices = [
      ...channels.map(({ label, release }) => ({
        label, release,
        description: release
          ? `${release.version}${installed.has(release.version) ? " (Downloaded)" : ""}`
          : "No compatible release",
      })),
      ...releases.filter(({ version }) => !installed.has(version))
        .map(release => ({ label: `PowerShell ${release.version}`, release })),
    ];
    const choice = await window.showQuickPick(choices, {
      placeHolder: "Choose a PowerShell version to download from GitHub",
      matchOnDescription: true,
    });
    if (!choice) return;
    const { release } = choice;
    if (!release) throw new Error(`The ${choice.label} channel has no compatible release for this host.`);
    const label = `PowerShell ${release.version}`;
    const existing = installed.get(release.version);
    const executable = existing ?? await window.withProgress({
      location: ProgressLocation.Notification,
      title: `Pow: Installing ${label}`,
    }, () => installPowerShellRelease(storage, release));
    await switchTo({ label, executable },
      `${label} ${existing ? "is already downloaded" : "was downloaded"}. Reload this window to use it now, or select it later from the PowerShell language status menu.`);
  }

  async function select(): Promise<void> {
    const [local, downloaded] = await Promise.all([discoverLocalPowerShell(), downloadedPowerShell(storage)]);
    const choices: (QuickPickItem & { selection?: RuntimeSelection; install?: boolean })[] = [
      { label: "$(cloud-download) Install PowerShell...", install: true },
      { label: "PowerShell (Default)", detail: defaultExecutable ?? "pwsh on PATH",
        description: active ? undefined : "Current" },
      ...downloaded.map(({ version, executable }) => ({
        label: `PowerShell ${version}`, description: executable === active?.executable ? "Downloaded (Current)" : "Downloaded",
        detail: executable, selection: { label: `PowerShell ${version}`, executable },
      })),
      ...local.map(executable => ({
        label: `PowerShell (${dirname(executable)})`, description: executable === active?.executable ? "Local (Current)" : "Local",
        detail: executable, selection: { label: "PowerShell (Local)", executable },
      })),
    ];
    const choice = await window.showQuickPick(choices, {
      placeHolder: "Choose the PowerShell runtime for Pow",
      matchOnDetail: true,
    });
    if (!choice) return;
    if (choice.install) await install();
    else await switchTo(choice.selection,
      `Reload this window to use ${choice.label} for PowerShell language features, debugging, and new shared terminals.`);
  }

  let running = false;
  const run = (action: () => Promise<void>) => async () => {
    if (running) return;
    running = true;
    try {
      await action();
    } catch (error) {
      void window.showErrorMessage(`Pow could not manage PowerShell runtimes: ${String(error)}`);
    } finally {
      running = false;
    }
  };
  context.subscriptions.push(status, commands.registerCommand(selectCommand, run(select)),
    commands.registerCommand(installCommand, run(install)));
  return active?.executable ?? defaultExecutable;
}
