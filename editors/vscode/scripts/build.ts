import { rmSync } from "node:fs";

rmSync("dist", { recursive: true, force: true });

const extension = await Bun.build({
  entrypoints: ["src/extension.ts"],
  outdir: "dist",
  target: "node",
  format: "cjs",
  external: ["vscode", "node:*"],
  conditions: ["node", "module", "production"],
  naming: "[name].cjs",
  minify: true,
});

if (!extension.success) {
  throw new AggregateError(extension.logs, "Extension build failed");
}

const tests = await Bun.build({
  entrypoints: [
    "test/acceptance.ts",
    "test/restricted.ts",
    "test/workspaceDiagnostics.ts",
  ],
  outdir: "dist/test",
  target: "node",
  format: "cjs",
  external: ["vscode", "node:*"],
  conditions: ["node", "module", "production"],
  naming: "[name].cjs",
  sourcemap: "linked",
});

if (!tests.success) {
  throw new AggregateError(tests.logs, "Test build failed");
}
