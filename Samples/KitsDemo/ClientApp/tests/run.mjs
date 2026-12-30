// Runs the tests of the pure state of the "Agentes" tab (tests/*.test.ts) with node:test. The app has no test runner of its
// own: rolldown (which vite already brings) bundles each test with the kit aliased to its source, into the system's temp
// folder, and node runs the bundles. Usage: npm test
import { mkdtempSync, readdirSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { spawnSync } from "node:child_process";
import { rolldown } from "rolldown";

const here = dirname(fileURLToPath(import.meta.url));
const repo = resolve(here, "../../../..");
const out = mkdtempSync(join(tmpdir(), "kitsdemo-client-tests-"));
try {
  const files = readdirSync(here).filter((f) => f.endsWith(".test.ts"));
  for (const file of files) {
    const bundle = await rolldown({
      input: join(here, file),
      // The reducer only needs the kit's own reducer (no React): its state module stands for the whole package.
      resolve: { alias: { "@jlrozano/aitaskagent-chat": resolve(repo, "Web/chat/src/state.ts") } },
      external: [/^node:/],
      logLevel: "silent",
    });
    await bundle.write({ dir: out, format: "esm", entryFileNames: file.replace(/\.ts$/, ".mjs"), codeSplitting: false });
  }
  const run = spawnSync(process.execPath, ["--test", ...files.map((f) => join(out, f.replace(/\.ts$/, ".mjs")))], { stdio: "inherit" });
  process.exitCode = run.status ?? 1;
} finally {
  rmSync(out, { recursive: true, force: true });
}
