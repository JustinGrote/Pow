import { mkdirSync, rmdirSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { defineConfig } from "@vscode/test-cli";

const vsix = process.env.POWERSHELL_LSP_TEST_VSIX;
if (vsix && process.env.POWERSHELL_LSP_SERVER) {
  throw new Error("Unset POWERSHELL_LSP_SERVER when testing the installed VSIX.");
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
    files: "dist/test/acceptance.cjs",
    launchArgs: ["--disable-workspace-trust"],
  },
  {
    ...common,
    label: "restricted",
    files: "dist/test/restricted.cjs",
    enableWorkspaceTrust: true,
    launchArgs: [
      "--user-data-dir", fileURLToPath(new URL(".vscode-test/restricted-user-data", import.meta.url)),
      "--skip-welcome",
    ],
  },
  {
    ...common,
    label: "workspace-diagnostics",
    files: "dist/test/workspaceDiagnostics.cjs",
    workspaceFolder: "test/workspace-diagnostics.code-workspace",
    launchArgs: [
      "--disable-workspace-trust",
      "--user-data-dir", fileURLToPath(new URL(".vscode-test/workspace-diagnostics-user-data", import.meta.url)),
    ],
  },
]);
