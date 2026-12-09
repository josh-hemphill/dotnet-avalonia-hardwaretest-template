import { strict as assert } from "node:assert";
import * as fs from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { createAdvancedTestSet } from "./advanced-test-set.ts";
import { repoRoot } from "./lib/paths.ts";

test("advanced adaptation creates explicit product identities and a complete asset inventory", async () => {
    const root = await fs.mkdtemp(join(tmpdir(), "ht-advanced-input-"));
    try {
        const fixture = join(root, "examples", "AdvancedProcedure");
        await fs.cp(join(repoRoot(), "examples", "AdvancedProcedure"), fixture, {
            recursive: true,
            filter: path => !/(^|[/\\])(bin|obj)$/.test(path),
        });
        const product = await createAdvancedTestSet(root, "PulseBoard");
        const recipeFile = join(product, "station-deployment.json");
        const recipe = JSON.parse(await fs.readFile(recipeFile, "utf8"));
        assert.equal(recipe.programId, "pulseboard");
        assert.equal(recipe.programDirectory, "Program");
        assert.deepEqual(recipe.smoke.reports, ["status", "ladder"]);
        for (const file of recipe.programAssets) {
            assert.ok((await fs.stat(join(product, "Program", file))).isFile());
        }
        assert.match(await fs.readFile(join(product, "Plugin", "SerialDutPort.cs"), "utf8"),
            /namespace HardwareTest\.Examples\.ProductPulseBoard;/);
        assert.match(await fs.readFile(join(product, "Runner", "PulseBoard.csproj"), "utf8"),
            /\.\.\/Plugin\/HardwareTest\.Examples\.ProductPulseBoard\.csproj/);
        assert.match(await fs.readFile(join(product, "Runner", "packages.lock.json"), "utf8"),
            /"hardwaretest\.examples\.productpulseboard"/);
        const overlapping = await createAdvancedTestSet(root, "AdvancedProcedurePro");
        const overlappingRecipe = JSON.parse(await fs.readFile(join(overlapping, "station-deployment.json"), "utf8"));
        assert.equal(overlappingRecipe.programId, "advancedprocedurepro");
        assert.match(await fs.readFile(join(overlapping, "Runner", "ProcedurePlan.cs"), "utf8"),
            /PlanId = "advancedprocedurepro"/);
        const pathProduct = await createAdvancedTestSet(root, "Path");
        assert.match(await fs.readFile(join(pathProduct, "Plugin", "ProcedureTables.cs"), "utf8"),
            /namespace HardwareTest\.Examples\.ProductPath;/);
        const messagePack = await createAdvancedTestSet(root, "MessagePack");
        assert.match(await fs.readFile(join(messagePack, "Runner", "MessagePack.csproj"), "utf8"),
            /<AssemblyName>HardwareTest\.Examples\.ProductMessagePack\.Runner<\/AssemblyName>/);
        await assert.rejects(createAdvancedTestSet(root, "AUX"), /non-reserved/);
        await assert.rejects(createAdvancedTestSet(root, "Pulseboard"), /Choose a new product directory/);
        await assert.rejects(createAdvancedTestSet(root, "../Outside"), /PascalCase product name/);
        const template = join(fixture, "Product", "reports", "lib", "fixture", "ladder.typ");
        await fs.rm(template);
        await assert.rejects(createAdvancedTestSet(root, "MissingInput"), /ENOENT/);
        await assert.rejects(fs.access(join(root, "examples", "MissingInput")), { code: "ENOENT" });
    } finally {
        await fs.rm(root, { recursive: true, force: true });
    }
});
