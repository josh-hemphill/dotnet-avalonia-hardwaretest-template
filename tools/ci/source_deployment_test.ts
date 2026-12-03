import { strict as assert } from "node:assert";
import * as fs from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { repoRoot } from "./lib/paths.ts";
import { runCapture } from "./lib/run.ts";

const tool = join(repoRoot(), "tools", "ci", "source-deployment.ts");

// Source users can generate a usable workspace without reaching a release page.
test("source starter generates a recipe and workspace without a release download workflow", async () => {
  const parent = await fs.mkdtemp(join(tmpdir(), "ht-source-starter-"));
  try {
    const destination = join(parent, "test set");
    const result = await runCapture([
      process.execPath,
      tool,
      "starter",
      destination,
    ]);
    assert.equal(result.code, 0, result.stderr);
    const recipe = JSON.parse(
      await fs.readFile(join(destination, "station-deployment.json"), "utf8"),
    );
    await fs.access(
      join(destination, recipe.workspace, `${recipe.programId}.TapPlan`),
    );
    await assert.rejects(fs.access(join(destination, ".github")), {
      code: "ENOENT",
    });
    const repeated = await runCapture([
      process.execPath,
      tool,
      "starter",
      destination,
    ]);
    assert.notEqual(repeated.code, 0);
  } finally {
    await fs.rm(parent, { recursive: true, force: true });
  }
});
