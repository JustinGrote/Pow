import { dirname, join } from "node:path";
import { commands, languages, ProgressLocation, window, type ExtensionContext, type QuickPickItem } from "vscode";
import { discoverLocalPowerShell, downloadedPowerShell, installPowerShellRelease, listPowerShellReleases } from "./powerShellReleases.js";

const selectionKey = "powerShellRuntime";
const selectCommand = "pow.selectPowerShell";
const installCommand = "pow.installPowerShell";

interface RuntimeSelection {
  label: string;
  executable: string;
}

export function registerPowerShellRuntime(
  context: ExtensionContext, restart: (executable: string | undefined) => Promise<void>,
): string | undefined {
  let active = context.globalState.get<RuntimeSelection>(selectionKey);
  const defaultExecutable = process.env.POW_PWSH;
  const storage = join(context.globalStorageUri.fsPath, "powershell");
  const status = languages.createLanguageStatusItem("pow.runtime", "powershell");
  status.name = "Pow PowerShell runtime";
  status.command = { command: selectCommand, title: "Select or Install PowerShell" };
  function updateStatus(): void {
    status.text = active?.label ?? "PowerShell (Default)";
    status.detail = active?.executable ?? defaultExecutable ?? "pwsh on PATH";
  }
  updateStatus();

  async function switchTo(selection: RuntimeSelection | undefined): Promise<void> {
    if (selection?.executable === active?.executable) return;
    await context.globalState.update(selectionKey, selection);
    active = selection;
    updateStatus();
    await restart(active?.executable ?? defaultExecutable);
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
    await switchTo({ label, executable });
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
    else await switchTo(choice.selection);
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
