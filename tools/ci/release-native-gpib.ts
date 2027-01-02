import { hostedRelease, smokeStation } from "./release-fixture.ts";
import { createHash } from "node:crypto";
import * as fs from "node:fs/promises";
import { dirname, join, relative, resolve } from "node:path";
import { run, runCapture } from "./lib/run.ts";
import type { ReleaseRid } from "./release.ts";

export const nativeGpibInstallerProgram = "native-gpib-smoke";
export const nativeGpibInstallerScenario = "installer-voltage";
const programId = nativeGpibInstallerProgram;
const scenario = nativeGpibInstallerScenario;
const fixtureHashes = {
    [programId + ".TapPlan"]: "2fc1a13279de5d32a5fb8f9dbfe4e258b599f95e3f6f91a164e1c3be37d0a286",
    [programId + ".program.json"]: "f09cca6949e2bda0e40ea4275a7676e4027f1be4f623860d782aa46a24ab4897",
    "transcript.json": "0547290ead44af02fad77e2ff967423eb650a9547f753140fab2ebcaf5f8ab06",
};
const digest = (bytes: Uint8Array) => createHash("sha256").update(bytes).digest("hex");

export async function approvedNativeGpibFixture(root: string, name: keyof typeof fixtureHashes) {
    const bytes = await fs.readFile(join(root, "tools", "ci", "fixtures", "native-gpib-installer", name));
    if (digest(bytes) !== fixtureHashes[name]) throw new Error(`Unapproved native smoke fixture: ${name}.`);
    return bytes;
}

export async function verifyNativeGpibInstaller(
    root: string,
    scratch: string,
    rid: ReleaseRid,
    deploy: string,
    releaseLock: string,
) {
    const work = join(scratch, "native-gpib-installation");
    const source = join(work, "approved-inputs");
    await fs.mkdir(source, { recursive: true });
    for (const name of Object.keys(fixtureHashes) as (keyof typeof fixtureHashes)[]) {
        await fs.writeFile(join(source, name), await approvedNativeGpibFixture(root, name));
    }
    const recipePath = join(work, "station-deployment.json");
    const recipe = {
        schemaVersion: 1,
        releaseLock: resolve(releaseLock),
        archiveDirectory: dirname(resolve(releaseLock)),
        programId,
        programDirectory: source,
        nativeGpibEndpoints: [{
            address: "GPIB247::7::INSTR",
            driverId: "keysight.34401a",
            commissioning: "GpibScpiRevision2Confirmed",
        }],
        nativeGpibSimulation: { source: join(source, "transcript.json"), sha256: fixtureHashes["transcript.json"] },
        serialEndpoints: [
            { slot: "Installer fixture serial", address: "mock::fixture", baudRate: 19200, timeoutMilliseconds: 500 },
            { slot: "Installer mock serial", address: "mock::serial", baudRate: 115200, timeoutMilliseconds: 1000 },
        ],
        reportPlotPolicy: { embedPlots: true, typedCap: 6, logFrequency: true, prioritizeAcceptance: true },
        smoke: { useApprovedNativeGpibSimulation: true, reports: ["certification", "status"] },
        artifacts: [] as unknown[],
    };
    if (rid === "win-x64") {
        const windows = join(root, "starters", "test-set", "deployment", "windows");
        await fs.cp(windows, join(work, "windows"), { recursive: true });
        if (hostedRelease) {
            // Only the disposable verifier copy receives the fixture step, after a real kit install.
            const verifier = join(work, "windows", "Verify-InstallKit.ps1");
            const text = await fs.readFile(verifier, "utf8");
            const anchor = "    & $deploy smoke $station $Evidence";
            if (!text.includes(anchor)) throw new Error("Expected the installed kit smoke command");
            const quote = (path: string) => "'" + path.replaceAll("'", "''") + "'";
            const helper = quote(join(root, "tools", "ci", "release-policy.py"));
            const result = quote(join(scratch, "fixture-station.txt"));
            await fs.writeFile(verifier, text.replace(anchor, () => [
                `    & python ${helper} ${quote(scratch)} station $station`,
                '    if ($LASTEXITCODE -ne 0) { throw "Fixture approval failed." }',
                `    $station = [IO.File]::ReadAllText(${result})`,
                anchor,
            ].join("\n")));
        }
        recipe.artifacts = [{
            name: "windows-install-kit",
            kind: "Installer",
            file: "station-install-kit.zip",
            build: { executable: "powershell.exe", arguments: ["-NoProfile", "-NonInteractive", "-File", "windows/Build-InstallKit.ps1", "{payload}", "{artifact}"] },
            verify: { executable: "powershell.exe", arguments: ["-NoProfile", "-NonInteractive", "-File", "windows/Verify-InstallKit.ps1", "{artifact}", "-Evidence", "{work}/evidence"] },
        }];
    }
    await fs.writeFile(recipePath, JSON.stringify(recipe));
    const payload = join(work, "payload");
    await run([deploy, "assemble", recipePath, payload], { cwd: work });
    // The normal installation starts with only packaged inputs available.
    await fs.rename(source, join(work, "withheld-source"));
    const seed = await fs.readFile(join(payload, "seed", "native-gpib-simulation.json"));
    if (digest(seed) !== fixtureHashes["transcript.json"]) throw new Error("The payload omitted the approved transcript.");
    const settings = JSON.parse(await fs.readFile(join(payload, "seed", "settings.json"), "utf8"));
    const serial = settings.serialEndpoints?.[0];
    const mockSerial = settings.serialEndpoints?.[1];
    if (settings.serialEndpoints?.length !== 2 || serial?.slot !== "Installer fixture serial" || serial?.address !== "MOCK::FIXTURE"
        || serial?.baudRate !== 19200 || serial?.timeoutMilliseconds !== 500 || settings.embedPlotsInReport !== true
        || mockSerial?.slot !== "Installer mock serial" || mockSerial?.address !== "MOCK::SERIAL"
        || settings.reportTypedPlotCap !== 6 || settings.reportLogFrequency !== true || settings.prioritizeAcceptanceReportPlots !== true) {
        throw new Error("The station payload omitted or changed the serial mapping and report policy.");
    }

    let installation = join(work, "station");
    const kit = join(work, "kit");
    const evidence = rid === "win-x64" ? join(kit, "evidence") : join(work, "evidence");
    if (rid === "win-x64") {
        await run([deploy, "artifact", recipePath, "windows-install-kit", payload, kit], { cwd: work });
    } else {
        await run([deploy, "install", payload, installation], { cwd: work });
        installation = await smokeStation(root, scratch, installation);
        await run([join(installation, "app", "tooling", "deploy", "HardwareTest.Deploy"), "smoke", installation, evidence], { cwd: work });
    }

    const smoke = JSON.parse(await fs.readFile(join(evidence, "smoke-receipt.json"), "utf8"));
    const runId = smoke.runId;
    if (typeof runId !== "string" || !/^[a-f0-9]{32}$/.test(runId) || smoke.result !== "Passed"
        || smoke.samples !== 1 || !Array.isArray(smoke.reports) || smoke.reports.length !== 1) {
        throw new Error("The installed smoke test did not report the exact scripted pass and diagnostic report.");
    }
    const runDir = join(evidence, "training-runs", runId);
    const record = JSON.parse(await fs.readFile(join(runDir, "run.json"), "utf8"));
    const report = record.reports?.[0];
    const policy = report?.plotPolicy;
    const sample = record.samples?.[0];
    if (record.simulation?.scenario !== scenario || record.simulation?.mode !== "native-gpib"
        || record.simulation?.digest !== fixtureHashes["transcript.json"]
        || record.samples.length !== 1 || sample?.value !== -0.1 || sample?.unit !== "V"
        || sample?.instrumentResult?.parameters?.Operation !== "DmmRead"
        || record.attestations?.length !== 0 || record.reports?.length !== 1 || report?.kind !== "status"
        || record.defaultReportKind !== "status" || record.requestedReportKinds?.join(",") !== "status") {
        throw new Error(`Installed smoke evidence differs from the approved native measurement: ${JSON.stringify({ sample, simulation: record.simulation })}`);
    }
    if (policy?.embedPlots !== true || policy?.typedCap !== 6 || policy?.logFrequency !== true || policy?.prioritizeAcceptance !== true) {
        throw new Error("The installed Operator report did not capture the deployed plot policy.");
    }
    const pdfPath = resolve(evidence, smoke.reports[0]);
    if (dirname(pdfPath) !== runDir || relative(evidence, pdfPath) !== relative(evidence, report.pdfPath)) {
        // Windows uses evidence inside a temporary staging path which the artifact
        // publisher renames once verified. The relative receipt stays authoritative.
        if (dirname(pdfPath) !== runDir || pdfPath.split(/[\\/]/).at(-1) !== report.pdfPath.split(/[\\/]/).at(-1))
            throw new Error("The diagnostic PDF is outside its run evidence.");
    }
    const pdf = await fs.readFile(pdfPath);
    if (pdf.subarray(0, 5).toString() !== "%PDF-") throw new Error("The installed Operator did not render a diagnostic PDF.");

    if (rid === "linux-x64") {
        const installed = join(installation, "data", "native-gpib-simulation.json");
        await fs.appendFile(installed, "\n");
        const tampered = await runCapture([join(installation, "app", "tooling", "deploy", "HardwareTest.Deploy"),
            "smoke", installation, join(work, "tampered")], { cwd: work });
        if (tampered.code === 0 || !(/approved digest|differs from/i.test(tampered.stdout + tampered.stderr)))
            throw new Error("The installed station accepted a changed native transcript.");
    }

    const proof = {
        schemaVersion: 1, rid, runId, scenario, transcriptSha256: record.simulation.digest,
        measurement: { value: sample.value, unit: sample.unit },
        pdfSha256: digest(pdf), reportKind: report.kind,
        installerSha256: rid === "win-x64" ? digest(await fs.readFile(join(kit, "station-install-kit.zip"))) : undefined,
    };
    console.info(`Verified installed native GPIB smoke ${JSON.stringify(proof)}`);
    return proof;
}

export type ScenarioApproval = { programId: string; scenario: string; sha256: string };

// Source kits and archived releases must return evidence for the actual
// approved profile of every program, even when a tool exits successfully.
export async function verifyScenarioSmoke(evidence: string, approvals: ScenarioApproval[]) {
    const batch = JSON.parse(await fs.readFile(join(evidence, "smoke-receipt.json"), "utf8"));
    if (batch.schemaVersion !== 2 || batch.complete !== true || !/^[a-f0-9]{32}$/.test(batch.batchId)
        || "runId" in batch || "simulation" in batch || batch.result !== "Passed" || !Array.isArray(batch.programs) || batch.programs.length !== approvals.length
        || !approvals.length || new Set(approvals.map(item => item.programId)).size !== approvals.length) {
        throw new Error("Incomplete native GPIB scenario smoke batch.");
    }
    for (const { programId, scenario, sha256 } of approvals) {
        const matching = batch.programs.filter((item: { id: string }) => item.id === programId);
        const result = matching[0];
        if (!/^[a-zA-Z0-9_-]+$/.test(programId) || matching.length !== 1 || result.result !== "Passed" || result.error != null
            || !/^[a-f0-9]{32}$/.test(result.runId) || result.simulation?.programId !== programId
            || result.simulation.scenario !== scenario || result.simulation.sha256 !== sha256.toLowerCase()) {
            throw new Error(`Unverified native GPIB smoke result for ${programId}.`);
        }
        const record = JSON.parse(await fs.readFile(
            join(evidence, programId, "training-runs", result.runId, "run.json"), "utf8"));
        if (record.planId !== programId || record.runId !== result.runId || record.result !== "Passed" || record.simulation?.mode !== "native-gpib"
            || record.simulation.scenario !== scenario || record.simulation.digest !== sha256.toLowerCase()
            || record.executionScope !== "full-suite" || record.selection?.executionScope !== record.executionScope
            || record.selection.changedStepIds !== ""
            || record.defaultReportKind !== "status" || record.reports?.some((report: { kind: string }) => report.kind !== "status")) {
            throw new Error(`Incorrect native GPIB training evidence for ${programId}.`);
        }
    }
}

export async function verifyNativeGpibScenarios(root: string, scratch: string, deploy: string, releaseLock: string) {
    const work = join(scratch, "native-scenarios");
    const source = join(work, "input");
    await fs.cp(join(root, "starters", "test-set", "native-scenarios"), source, { recursive: true });
    const recipe = join(source, "station.json");
    const input = JSON.parse(await fs.readFile(recipe, "utf8"));
    const payload = join(work, "payload");
    const station = join(work, "station");
    const evidence = join(work, "evidence");
    await run([deploy, "assemble", recipe, payload, "--release-lock", resolve(releaseLock)], { cwd: work });
    await fs.rename(source, join(work, "withheld-source"));
    await run([deploy, "install", payload, station], { cwd: work });
    await run([deploy, "verify", station], { cwd: work });
    await run([deploy, "smoke", await smokeStation(root, scratch, station), evidence], { cwd: work });
    await verifyScenarioSmoke(evidence, input.nativeGpibSimulations);
    console.info("Verified installed station health and voltage scenarios on eight scripted native GPIB routes.");
}
