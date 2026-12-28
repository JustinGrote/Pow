import { builtinModules } from "node:module";
import { defineConfig } from "vite";

export default defineConfig(({ mode }) => {
  const testing = mode === "test";
  const entry: Record<string, string> = testing ?
    { acceptance: "test/acceptance.ts", restricted: "test/restricted.ts", workspaceDiagnostics: "test/workspaceDiagnostics.ts" } :
    { extension: "src/extension.ts" };
  return {
    resolve: { conditions: ["node", "module", "production"] },
    build: {
      lib: {
        entry,
        formats: ["cjs"],
        fileName: (_format, name) => `${name}.cjs`,
      },
      target: "node22",
      minify: !testing,
      sourcemap: testing,
      outDir: testing ? "dist/test" : "dist",
      rolldownOptions: {
        external: ["vscode", /^node:/, ...builtinModules],
      },
    },
  };
});
