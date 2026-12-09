import { createHash } from "node:crypto";
import * as fs from "node:fs/promises";
import { basename, dirname, join, resolve } from "node:path";
import { advancedProductAssemblies, createAdvancedTestSet } from "./advanced-test-set.ts";
import { run, runCapture } from "./lib/run.ts";

type ProductReview = {
    root: string;
    scratch: string;
    rid: "linux-x64" | "win-x64";
    author: string;
    deploy: string;
    releaseLock: string;
    buildProperties: string[];
};

// This supported product name also exists in the Runner's dependency graph.
const product = "MessagePack";
const id = product.toLowerCase();
const helper = "reports/lib/fixture/ladder.typ";

export async function verifyAdvancedTestSet({
    root,
    scratch,
    rid,
    author,
    deploy,
    releaseLock,
    buildProperties,
}: ProductReview) {
    const work = join(scratch, "product-test-set");
    await fs.mkdir(work);
    const source = await createAdvancedTestSet(root, product);
    const program = join(source, "Program");
    const workspace = join(work, "workspace");
    const editedWorkspace = join(work, "edited-workspace");
    const lock = join(work, "packages");
    const home = join(work, "home");
    const dist = join(work, "dist");
    const station = join(work, "station");
    const assemblies = advancedProductAssemblies(product);
    const runner = join(source, "Runner", "bin", "Release", "net10.0", rid, assemblies.runner + ".dll");
    const command = (args: string[]) => run(args, { cwd: work });

    try {
        await run([
            "dotnet", "build", join(source, "Runner", product + ".csproj"),
            "-c", "Release", "-r", rid, "-p:RestoreLockedMode=true", ...buildProperties,
        ], { cwd: root });
        await command(["dotnet", runner, "generate-product", program]);
        const plan = join(program, id + ".TapPlan");
        const seeded = await fs.readFile(plan);
        const duplicate = await runCapture(["dotnet", runner, "generate-product", program], { cwd: work });
        const full = await runCapture(["dotnet", runner, "generate", program], { cwd: work });
        if (duplicate.code === 0 || full.code !== 2 || !(await fs.readFile(plan)).equals(seeded)) {
            throw new Error("Product generation replaced a plan that already had an owner.");
        }
        const help = await runCapture(["dotnet", runner, "verify", program, work], { cwd: work });
        if (help.code !== 2 || help.stderr.includes(" | verify ") || !help.stderr.includes("verify-product")) {
            throw new Error("Product Runner exposes the full fixture verifier.");
        }
        await fs.access(join(dirname(runner), "MessagePack.dll"));
        await command(["dotnet", runner, "inspect", plan]);
        await command(["dotnet", runner, "authoring-workspace", program, workspace]);
        await command([author, "--lock-packages", workspace, "--out", lock, "--package-folder", workspace]);
        await command([author, "--bootstrap", workspace, "--package-lock", join(lock, "opentap-packages.lock.json"), "--opentap-home", home]);
        const recipeFile = join(source, "station-deployment.json");
        const recipe = JSON.parse(await fs.readFile(recipeFile, "utf8"));
        recipe.releaseLock = resolve(releaseLock);
        recipe.archiveDirectory = dirname(recipe.releaseLock);
        await fs.writeFile(recipeFile, JSON.stringify(recipe, null, 2));
        const payload = join(work, "payload");
        const helperFile = join(program, helper);
        const helperBackup = helperFile + ".withheld";
        await fs.rename(helperFile, helperBackup);
        try {
            const rejected = await runCapture([deploy, "assemble", recipeFile, payload], { cwd: work });
            if (rejected.code === 0 || !rejected.stderr.replaceAll("\\", "/").includes(helper)
                || (await fs.readdir(work)).includes(basename(payload))) {
                throw new Error(`A missing product report dependency did not block assembly: ${rejected.stderr}`);
            }
        } finally {
            await fs.rename(helperBackup, helperFile);
        }
        await command([deploy, "assemble", recipeFile, payload]);
        await command([deploy, "install", payload, station]);
        await command([deploy, "verify", station]);
        const receiptBytes = await fs.readFile(join(station, "station-receipt.json"));
        const receipt: { plan: string; files: { path: string }[] } = JSON.parse(receiptBytes.toString("utf8"));
        const paths = new Set(receipt.files.map(item => item.path));
        const expectedPlan = `app/Programs/${id}/${id}.TapPlan`;
        if (receipt.plan !== expectedPlan || !paths.has(expectedPlan)
            || !paths.has(`app/Programs/${id}/${helper}`)
            || !paths.has(`seed/plugins/${product}/${assemblies.plugin}.dll`)
            || [...paths].some(path => path.endsWith("/" + assemblies.runner + ".dll") || path.endsWith("/" + assemblies.runner + ".exe"))) {
            throw new Error("Product receipt omitted the intended Program or Plugin or included the Runner.");
        }
        const evidence = join(work, "evidence");
        await command([deploy, "smoke", station, evidence]);
        const smoke: { runId: string; result: string } = JSON.parse(
            await fs.readFile(join(evidence, "smoke-receipt.json"), "utf8"),
        );
        if (smoke.result !== "Passed") throw new Error("The installed product did not complete a simulated pass.");
        await command(["dotnet", runner, "verify-product", station, join(evidence, "runs", smoke.runId)]);
        console.info(`Baseline ${rid} station receipt SHA-256 ${createHash("sha256").update(receiptBytes).digest("hex")}, run ${smoke.runId}.`);

        await command(["dotnet", runner, "prepare-point-failure", program, editedWorkspace, home]);
        await command([author, "--validate", editedWorkspace, "--strict", "--opentap-home", home]);
        await command([author, "--pack", editedWorkspace, "--offline", "--out", dist, "--opentap-home", home]);
        const shipped: { files: string[] } = JSON.parse(await fs.readFile(join(dist, "ship-manifest.json"), "utf8"));
        for (const packageName of [`${product} Fixture Programs`, `HardwareTest.${product}.Fixture`]) {
            const files = shipped.files.filter(file => basename(file) === file
                && file.startsWith(packageName + ".") && file.endsWith(".TapPackage"));
            if (files.length !== 1) throw new Error(`Product pack omitted ${packageName}.`);
            await fs.access(join(dist, files[0]));
        }
        // Promote only the reviewed save and its recipe-declared assets.
        for (const file of [`${id}.TapPlan`, `${id}.program.json`, ...recipe.programAssets]) {
            await fs.copyFile(join(editedWorkspace, "plans", file), join(program, file));
        }
        await fs.writeFile(join(work, "baseline-station-receipt.json"), receiptBytes);
        // The evidence and receipt outlive the two disposable runtime copies.
        await fs.rm(payload, { recursive: true });
        await fs.rm(station, { recursive: true });

        const editedPayload = join(work, "edited-payload");
        const editedStation = join(work, "edited-station");
        const editedEvidence = join(work, "edited-evidence");
        await command([deploy, "assemble", recipeFile, editedPayload]);
        await command([deploy, "install", editedPayload, editedStation]);
        await command([deploy, "verify", editedStation]);
        const failed = await runCapture([deploy, "smoke", editedStation, editedEvidence], { cwd: work });
        if (failed.code !== 1) throw new Error(`Expected the edited point-failure smoke to fail: ${failed.stdout} ${failed.stderr}`);
        const editedRun: { runId: string; result: string } = JSON.parse(
            await fs.readFile(join(editedEvidence, "smoke-receipt.json"), "utf8"),
        );
        if (editedRun.result !== "Failed") throw new Error("The edited station did not execute the expected failed measurement.");
        await command(["dotnet", runner, "verify-product", editedStation, join(editedEvidence, "runs", editedRun.runId), "--edited"]);
        const editedReceipt = await fs.readFile(join(editedStation, "station-receipt.json"));
        console.info(`Edited ${rid} station receipt SHA-256 ${createHash("sha256").update(editedReceipt).digest("hex")}, run ${editedRun.runId}.`);
        console.info(`Product split, Authoring edit and pack, installation and reports verified for ${rid}.`);
    } finally {
        await fs.rm(source, { recursive: true, force: true });
    }
}
