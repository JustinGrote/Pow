import { mkdirSync, rmdirSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { defineConfig } from "@vscode/test-cli";

const vsix = process.env.POW_TEST_VSIX;
const reportDir = process.env.POW_TEST_REPORT_DIR;
if (vsix && process.env.POW_SERVER) {
  throw new Error("Unset POW_SERVER when testing the installed VSIX.");
}

// On Windows the editor holds the workspace folder open until it exits.
const diagnosticsRoot = fileURLToPath(new URL("../../artifacts/vscode-workspace-diagnostics-fixture", import.meta.url));
if (mkdirSync(diagnosticsRoot, { recursive: true }) !== undefined) {
  process.once("exit", () => rmdirSync(diagnosticsRoot));
}

const common = {
  version: "stable",
  workspaceFolder: "test/fixtures",
  mocha: { timeout: 20_000, failZero: true },
  env: {
    GITHUB_TOKEN: "",
    GH_TOKEN: "",
    GITHUB_ENTERPRISE_TOKEN: "",
    GH_ENTERPRISE_TOKEN: "",
  },
  ...(vsix && {
    extensionDevelopmentPath: "test/driver",
    installExtensions: [vsix],
  }),
};

export default defineConfig([
  {
    ...common,
    label: "trusted",
    ...(reportDir && { mocha: { ...common.mocha, reporter: "json", reporterOptions: { output: join(reportDir, "vscode-trusted.json") } } }),
    files: "dist/test/acceptance.cjs",
    launchArgs: ["--disable-workspace-trust", "--disable-extension=GitHub.copilot-chat"],
  },
  {
    ...common,
    label: "restricted",
    ...(reportDir && { mocha: { ...common.mocha, reporter: "json", reporterOptions: { output: join(reportDir, "vscode-restricted.json") } } }),
    files: "dist/test/restricted.cjs",
    enableWorkspaceTrust: true,
    launchArgs: [
      "--user-data-dir", fileURLToPath(new URL(".vscode-test/restricted-user-data", import.meta.url)),
      "--skip-welcome",
      "--disable-extension=GitHub.copilot-chat",
    ],
  },
  {
    ...common,
    label: "workspace-diagnostics",
    ...(reportDir && { mocha: { ...common.mocha, reporter: "json", reporterOptions: { output: join(reportDir, "vscode-workspace-diagnostics.json") } } }),
    files: "dist/test/workspaceDiagnostics.cjs",
    workspaceFolder: "test/workspace-diagnostics.code-workspace",
    launchArgs: [
      "--disable-workspace-trust",
      "--user-data-dir", fileURLToPath(new URL(".vscode-test/workspace-diagnostics-user-data", import.meta.url)),
      "--disable-extension=GitHub.copilot-chat",
    ],
  },
]);
