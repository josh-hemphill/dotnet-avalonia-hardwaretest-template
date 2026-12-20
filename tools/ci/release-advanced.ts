import { createHash } from "node:crypto";
import * as fs from "node:fs/promises";
import { basename, dirname, join, resolve } from "node:path";
import { advancedProductAssemblies } from "./advanced-test-set.ts";
import type { InstrumentSelection } from "./lib/instrument_selection.ts";
import { run, runCapture } from "./lib/run.ts";
import { approvedNativeGpibFixture, nativeGpibInstallerProgram, nativeGpibInstallerScenario } from "./release-native-gpib.ts";

import { hostedRelease, releaseFixture, smokeStation } from "./release-fixture.ts";
import { station as installProduct } from "./source-deployment.ts";

// Run the same station workflow in a child so an expected failed measurement retains its exit code.
if (import.meta.main) {
    if (!hostedRelease) throw new Error("Expected a hosted release test");
    const [root, scratch, kit, recipe, directory] = process.argv.slice(2);
    await installProduct(kit, recipe, directory, undefined, [], true, path => smokeStation(root, scratch, path));
}

type ProductReview = {
    root: string;
    scratch: string;
    rid: "linux-x64" | "win-x64";
    author: string;
    deploy: string;
    releaseLock: string;
    instrument: InstrumentSelection;
};

// This supported product name also exists in the Runner's dependency graph.
const product = "MessagePack";
const productNamespace = "Contoso.Stations.Measurement";
const id = product.toLowerCase();
const helper = "reports/lib/fixture/ladder.typ";

export async function verifyAdvancedTestSet({
    root,
    scratch,
    rid,
    author,
    deploy,
    releaseLock,
    instrument,
}: ProductReview) {
    const work = join(scratch, "product-test-set");
    await fs.mkdir(work);
    const source = join(work, "separate product");
    const deployment = join(root, "tools", "ci", "source-deployment.ts");
    await run([process.execPath, deployment, "product", "init", product, source, "--namespace", productNamespace], { cwd: work });
    await run(["git", "init", source], { cwd: work });
    await run(["git", "add", "."], { cwd: source });
    await run(["git", "-c", "user.name=HardwareTest CI", "-c", "user.email=ci@example.invalid", "commit", "-m", "Seed external product"], { cwd: source });
    const config = instrument.nugetConfig ?? join(work, "NuGet.Config");
    if (!instrument.nugetConfig) {
        await fs.writeFile(config, '<configuration><packageSources><clear /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources></configuration>');
    }
    const kit = dirname(releaseLock);
    await fs.cp(dirname(deploy), join(kit, "deploy"), { recursive: true });
    const instrumentArchive = join(dirname(dirname(dirname(deploy))), "PublishedArtifacts", instrument.name);
    const program = join(source, "Program");
    const workspace = join(work, "workspace");
    const editedWorkspace = join(work, "edited-workspace");
    const lock = join(work, "packages");
    const home = join(work, "home");
    const dist = join(work, "dist");
    const baseline = join(work, "baseline");
    const station = join(baseline, "station");
    const assemblies = advancedProductAssemblies(product, productNamespace);
    const runner = join(source, "Runner", "bin", "Release", "net10.0", rid, assemblies.runner + ".dll");
    const command = (args: string[]) => run(args, { cwd: work });

    try {
        const build = [
            process.execPath, deployment, "product", source, "--hardwaretest-source", root,
            "--nuget-config", config, "--instrument-archive", instrument.archive ?? instrumentArchive,
            "--instrument-version", instrument.version, "--instrument-sha256", instrument.sha256,
            "--instrument-source", "Verified native release cohort",
        ];
        await run([...build, "--action", "refresh-locks"], { cwd: root });
        await run([...build, "--action", "test"], { cwd: root });
        await run(build, { cwd: root });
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
        await releaseFixture(root, scratch, "product", workspace);
        await command([author, "--lock-packages", workspace, "--out", lock, "--package-folder", workspace]);
        await command([author, "--bootstrap", workspace, "--package-lock", join(lock, "opentap-packages.lock.json"), "--opentap-home", home]);
        await releaseFixture(root, scratch, "home", home);
        const recipeFile = join(source, "station-deployment.json");
        const recipe = JSON.parse(await fs.readFile(recipeFile, "utf8"));
        recipe.releaseLock = resolve(releaseLock);
        recipe.archiveDirectory = dirname(recipe.releaseLock);
        await fs.writeFile(recipeFile, JSON.stringify(recipe, null, 2));
        const payload = join(work, "missing-helper-payload");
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
        const productStation = (target: string) => hostedRelease
            ? [process.execPath, join(root, "tools", "ci", "release-advanced.ts"), root, scratch, kit, recipeFile, target]
            : [process.execPath, deployment, "station", kit, recipeFile, target, "--product-build"];
        // The smoke deployer provisions a separate protected installation on hosted
        // machines. Start the product verifier's worker from that same installation.
        const verifiedStation = async (staged: string) => hostedRelease
            ? await fs.readFile(join(scratch, "fixture-station.txt"), "utf8")
            : staged;
        await command(productStation(baseline));
        const receiptBytes = await fs.readFile(join(station, "station-receipt.json"));
        const receipt: { plan: string; files: { path: string }[] } = JSON.parse(receiptBytes.toString("utf8"));
        const paths = new Set(receipt.files.map(item => item.path));
        const expectedPlan = `app/Programs/${id}/${id}.TapPlan`;
        if (receipt.plan !== expectedPlan || !paths.has(expectedPlan)
            || !paths.has(`app/Programs/${id}/bench-program.json`)
            || !paths.has(`app/Programs/${id}/${helper}`)
            || !paths.has(`seed/plugins/${product}/${assemblies.plugin}.dll`)
            || [...paths].some(path => path.endsWith("/" + assemblies.runner + ".dll") || path.endsWith("/" + assemblies.runner + ".exe"))) {
            throw new Error("Product receipt omitted the intended Program or Plugin or included the Runner.");
        }
        const evidence = join(baseline, "evidence");
        const smoke: { runId: string; result: string } = JSON.parse(
            await fs.readFile(join(evidence, "smoke-receipt.json"), "utf8"),
        );
        if (smoke.result !== "Passed") throw new Error("The installed product did not complete a simulated pass.");
        await command(["dotnet", runner, "verify-product", await verifiedStation(station), join(evidence, "runs", smoke.runId)]);
        console.info(`Baseline ${rid} station receipt SHA-256 ${createHash("sha256").update(receiptBytes).digest("hex")}, run ${smoke.runId}.`);

        // Migrate before editing. The Runner must find its product after the bench check.
        const { programId, programDirectory, programAssets, smoke: editedSmoke, ...shared } = recipe;
        const starter = join(root, "starters", "test-set");
        const pair = JSON.parse(await fs.readFile(join(starter, "station-pair.json"), "utf8"));
        const migrated = {
            ...shared, schemaVersion: 2,
            programs: [
                { ...pair.programs[0], programDirectory: join(starter, "bench") },
                { id: programId, programDirectory, programAssets, smoke: editedSmoke },
            ],
        };
        const rejectWorkspace = async (invalid: unknown, diagnostic: string) => {
            await fs.writeFile(recipeFile, JSON.stringify(invalid));
            const target = join(work, "rejected-workspace");
            const rejected = await runCapture(["dotnet", runner, "authoring-workspace", program, target], { cwd: work });
            if (rejected.code !== 1 || !rejected.stderr.includes(diagnostic) || (await fs.readdir(work)).includes(basename(target))) {
                throw new Error(`Expected Runner refusal before writing a workspace (${diagnostic}): ${rejected.stderr}`);
            }
        };
        await rejectWorkspace({ ...migrated, programs: [migrated.programs[0]] }, `must include program '${id}'`);
        await rejectWorkspace({ ...migrated, productPlugin: { ...shared.productPlugin, assembly: "Other.Plugin" } },
            "must declare the generated product plugin identity");

        await fs.writeFile(recipeFile, JSON.stringify(migrated));
        const migratedWorkspace = join(work, "migrated-workspace");
        const stage = join(work, "runner-stage");
        await command(["dotnet", runner, "authoring-workspace", program, migratedWorkspace]);
        await command(["dotnet", runner, "stage", program, join(stage, "app"), join(stage, "data")]);
        for (const directory of [join(migratedWorkspace, "plans"), join(stage, "app", "Programs")]) {
            if (!(await fs.readFile(join(directory, basename(plan)))).equals(seeded)) {
                throw new Error("The migrated Runner did not retain the generated product plan.");
            }
        }
        for (const file of shared.pluginFiles) {
            if (file.rid && file.rid !== rid) continue;
            const staged = await fs.readFile(join(stage, "data", "plugins", file.destination));
            if (!staged.equals(await fs.readFile(join(source, file.source)))) {
                throw new Error(`The migrated Runner changed plugin file ${file.destination}.`);
            }
        }
        await command(["dotnet", runner, "prepare-point-failure", program, editedWorkspace, home]);
        await command([author, "--validate", editedWorkspace, "--strict", "--opentap-home", home]);
        await command([author, "--pack", editedWorkspace, "--offline", "--out", dist, "--opentap-home", home]);
        const shipped: { files: string[] } = JSON.parse(await fs.readFile(join(dist, "ship-manifest.json"), "utf8"));
        for (const packageName of [`${productNamespace}.Programs`, `${productNamespace}.Plugin`]) {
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
        await fs.rm(join(baseline, "payload"), { recursive: true });
        await fs.rm(station, { recursive: true });

        const edited = join(work, "edited-output");
        const editedStation = join(edited, "station");
        const editedEvidence = join(edited, "evidence");
        // The bench check passes before the edited product intentionally fails.
        const failed = await runCapture(productStation(edited), { cwd: work });
        if (failed.code !== 1) throw new Error(`Expected the edited point-failure smoke to fail: ${failed.stdout} ${failed.stderr}`);
        const batch = JSON.parse(await fs.readFile(join(editedEvidence, "smoke-receipt.json"), "utf8"));
        if (batch.result !== "Failed" || batch.programs.length !== 2
            || batch.programs[0].id !== "bench-check" || batch.programs[0].result !== "Passed"
            || batch.programs[1].id !== id || batch.programs[1].result !== "Failed") {
            throw new Error("The edited product did not retain the successful first program and the failed second program.");
        }
        const editedRun: { runId: string; result: string } = JSON.parse(
            await fs.readFile(join(editedEvidence, id, "smoke-receipt.json"), "utf8"),
        );
        if (editedRun.result !== "Failed") throw new Error("The edited station did not execute the expected failed measurement.");
        await command(["dotnet", runner, "verify-product", await verifiedStation(editedStation), join(editedEvidence, id, "runs", editedRun.runId), "--edited"]);
        const editedReceipt = await fs.readFile(join(editedStation, "station-receipt.json"));
        console.info(`Edited ${rid} station receipt SHA-256 ${createHash("sha256").update(editedReceipt).digest("hex")}, run ${editedRun.runId}.`);
        await fs.rm(join(edited, "payload"), { recursive: true });
        await fs.rm(editedStation, { recursive: true });

        // Use the same two transport checks in one deployed procedure. The authored
        // serial value is a placeholder, so success requires the installed mapping.
        const nativePlan = (await approvedNativeGpibFixture(root, `${nativeGpibInstallerProgram}.TapPlan`)).toString("utf8");
        const voltageSteps = nativePlan.match(/<Steps>([\s\S]+)<\/Steps>/)?.[1];
        const authoredSerial = "<Address>MOCK::SERIAL</Address>";
        const originalPlan = seeded.toString("utf8");
        if (!voltageSteps || originalPlan.split(authoredSerial).length !== 2 || originalPlan.split("</Steps>").length !== 2)
            throw new Error("The mixed transport smoke inputs no longer have the expected plan structure.");
        for (const file of [`${id}.program.json`, ...recipe.programAssets]) {
            await fs.copyFile(join(workspace, "plans", file), join(program, file));
        }
        await fs.writeFile(plan, originalPlan.replace(authoredSerial, "<Address>COM147</Address><StationSerialSlot>Installed DUT serial</StationSerialSlot>")
            .replace("</Steps>", voltageSteps + "</Steps>"));
        const sidecarFile = join(program, id + ".program.json");
        const sidecar = JSON.parse(await fs.readFile(sidecarFile, "utf8"));
        sidecar.nativeGpibSimulationScenario = nativeGpibInstallerScenario;
        await fs.writeFile(sidecarFile, JSON.stringify(sidecar));
        const transcript = await approvedNativeGpibFixture(root, "transcript.json");
        await fs.writeFile(join(source, "transcript.json"), transcript);
        const sha256 = createHash("sha256").update(transcript).digest("hex");
        recipe.nativeGpibEndpoints = [{ address: "GPIB247::7::INSTR", driverId: "keysight.34401a", commissioning: "GpibScpiRevision2Confirmed" }];
        recipe.nativeGpibSimulation = { source: "transcript.json", sha256 };
        recipe.serialEndpoints = [{ slot: "Installed DUT serial", address: "MOCK::SERIAL" }];
        recipe.smoke.useApprovedNativeGpibSimulation = true;
        await fs.writeFile(recipeFile, JSON.stringify(recipe));
        const mixed = join(work, "mixed-installed");
        await command(productStation(mixed));
        const mixedEvidence = join(mixed, "evidence");
        const mixedSmoke = JSON.parse(await fs.readFile(join(mixedEvidence, "smoke-receipt.json"), "utf8"));
        const record = JSON.parse(await fs.readFile(join(mixedEvidence, "training-runs", mixedSmoke.runId, "run.json"), "utf8"));
        if (mixedSmoke.result !== "Passed" || record.simulation?.scenario !== nativeGpibInstallerScenario || record.simulation?.digest !== sha256
            || !record.samples.some((sample: { metricKey: string; value: number }) => sample.metricKey === "dut-commands.status" && sample.value === 1)
            || !record.samples.some((sample: { unit: string; value: number; instrumentResult?: { parameters?: Record<string, string> } }) =>
                sample.unit === "V" && sample.value === -0.1 && sample.instrumentResult?.parameters?.Operation === "DmmRead")) {
            throw new Error("The deployed mixed smoke did not retain the two approved transport results.");
        }
        console.info(`Installed ${rid} scripted GPIB and station serial run ${mixedSmoke.runId}.`);
        console.info(`Product split, Authoring edit and pack, installation and reports verified for ${rid}.`);
    } finally {
        await fs.rm(source, { recursive: true, force: true });
    }
}
