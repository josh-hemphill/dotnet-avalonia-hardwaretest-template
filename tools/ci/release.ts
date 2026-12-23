import { verifyNativeGpibInstaller, verifyNativeGpibScenarios } from "./release-native-gpib.ts";
import { hostedRelease, releaseFixture, smokeStation } from "./release-fixture.ts";
import { verifyAdvancedTestSet } from "./release-advanced.ts";
import { createHash } from "node:crypto";
import { createReadStream } from "node:fs";
import * as fs from "node:fs/promises";
import { homedir, tmpdir } from "node:os";
import { basename, dirname, join, resolve } from "node:path";
import publishedInstrument from "../instruments/cohort.json" with {
    type: "json",
};
import {
    instrumentProperties,
    type InstrumentSelection,
    instrumentSelection,
} from "./lib/instrument_selection.ts";
import { isDeepStrictEqual } from "node:util";
import { verifyPublishedRelease } from "./lib/instrument_artifacts.ts";
import { publishDir, repoRoot } from "./lib/paths.ts";
import { isNativeRid } from "./lib/rid.ts";
import { stagePublishedNotices } from "./release-notices.ts";
import { run, runCapture } from "./lib/run.ts";

export const releaseRids = ["win-x64", "linux-x64"] as const;
export type ReleaseRid = (typeof releaseRids)[number];
const reportWorkerRids = ["linux-x64", "win-x64", "osx-arm64"] as const;
type ReportWorkerRid = (typeof reportWorkerRids)[number];
export type Asset = { rid: ReleaseRid; file: string; sha256: string };
export type Build = {
    tag: string;
    commit: string;
    appVersion: string;
    repository: string;
};
type SdkAsset = { file: string; sha256: string };
export const releaseSdkIds = [
    "HardwareTest.Deployment",
    "HardwareTest.Reporting.Pdf",
] as const;
type SdkId = (typeof releaseSdkIds)[number];
type InstrumentReceipt = {
    mode: "qualified-artifact-candidate" | "public-release";
    version: string;
    name: string;
    sha256: string;
    cohortSha256?: string;
    hardwareValidated: false;
};
type NativeManifest = Build & {
    asset: Asset;
    sdk?: SdkAsset[];
    instrument?: InstrumentReceipt;
};
type DeploymentRecipe = {
    releaseLock: string;
    archiveDirectory: string;
    programDirectory: string;
    pluginFiles: { source: string }[];
    artifacts?: { name: string }[];
};

export function parseReleaseTag(tag: string): string {
    const match =
        /^v((?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*))(?:-(?:alpha|beta|rc|preview)\.(?:0|[1-9]\d*))?$/
            .exec(tag);
    if (!match || match[0] !== tag) {
        throw new Error(
            "Use vMAJOR.MINOR.PATCH or add -preview.N, -alpha.N, -beta.N or -rc.N.",
        );
    }
    return match[1];
}

export function archiveName(tag: string, rid: ReleaseRid): string {
    parseReleaseTag(tag);
    return `hardwaretest-${tag}-${rid}.${rid === "win-x64" ? "zip" : "tar.gz"}`;
}

async function json<T>(file: string): Promise<T> {
    return JSON.parse(await fs.readFile(file, "utf8"));
}

async function writeJson(file: string, value: unknown): Promise<void> {
    await fs.writeFile(file, JSON.stringify(value, null, 2) + "\n");
}

export async function hashFile(file: string): Promise<string> {
    const hash = createHash("sha256");
    for await (const chunk of createReadStream(file)) {
        hash.update(chunk);
    }
    return hash.digest("hex");
}

function sdkFileName(id: SdkId, tag: string): string {
    return `${id}.${tag.slice(1)}.nupkg`;
}

async function validateSdk(
    path: string,
    expectedId: SdkId,
    tag: string,
): Promise<void> {
    // Every release runner provisions Python. Windows does not provide Info-ZIP.
    const spec = await runCapture([
        process.platform === "win32" ? "python" : "python3",
        "-I", "-c",
        [
            "import sys, zipfile",
            "with zipfile.ZipFile(sys.argv[1]) as package:",
            "    if package.testzip() is not None: raise ValueError('Invalid package CRC')",
            "    if package.namelist().count(sys.argv[2]) != 1: raise ValueError('Expected one package specification')",
            "    sys.stdout.buffer.write(package.read(sys.argv[2]))",
        ].join("\n"),
        path,
        `${expectedId}.nuspec`,
    ]);
    if (spec.code !== 0) throw new Error(`Cannot unzip ${expectedId} for release validation.`);
    const id = spec.stdout.match(/<id>\s*([^<]+?)\s*<\/id>/)?.[1];
    const version = spec.stdout.match(/<version>\s*([^<]+?)\s*<\/version>/)
        ?.[1];
    if (id !== expectedId || version !== tag.slice(1)) {
        throw new Error(
            `${expectedId} package identity differs from the native release.`,
        );
    }
}

/** Stages only the dependencies that the release build restored for this RID. */
async function stagePdfDependencyFeed(
    root: string,
    feed: string,
    rid: ReportWorkerRid,
): Promise<void> {
    const assets = await json<{
        targets: Record<string, Record<string, { type: string }>>;
        libraries: Record<string, { path: string }>;
        packageFolders: Record<string, unknown>;
    }>(join(
        root,
        "src",
        "HardwareTest.Reporting.Pdf",
        "obj",
        "project.assets.json",
    ));
    const target = assets.targets[`net10.0/${rid}`];
    if (!target) {
        throw new Error(
            `The PDF project has no restored dependency graph for ${rid}.`,
        );
    }

    await fs.mkdir(feed);
    for (const [identity, entry] of Object.entries(target)) {
        if (entry.type !== "package") continue;
        const file = identity.toLowerCase().replace("/", ".") + ".nupkg";
        let copied = false;
        for (const folder of Object.keys(assets.packageFolders)) {
            try {
                await fs.copyFile(
                    join(folder, assets.libraries[identity].path, file),
                    join(feed, file),
                );
                copied = true;
                break;
            } catch (error) {
                if ((error as NodeJS.ErrnoException).code !== "ENOENT") {
                    throw error;
                }
            }
        }
        if (!copied) {
            throw new Error(
                `Could not stage the restored PDF dependency ${identity}.`,
            );
        }
    }
}

async function verifyPdfPackage(
    root: string,
    feed: string,
    rid: ReportWorkerRid,
    tag: string,
): Promise<void> {
    const consumer = join(feed, "pdf-consumer");
    await fs.cp(
        join(root, "tools", "ci", "fixtures", "pdf-consumer"),
        consumer,
        { recursive: true },
    );
    await fs.rename(
        join(consumer, "PdfConsumer.csproj.in"),
        join(consumer, "PdfConsumer.csproj"),
    );
    await fs.copyFile(join(root, "global.json"), join(consumer, "global.json"));
    const dependencies = join(consumer, "dependency-feed");
    await stagePdfDependencyFeed(root, dependencies, rid);
    const config = join(consumer, "NuGet.Config");
    // This independent consumer restores only the staged SDK and its dependencies.
    await fs.writeFile(
        config,
        `<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="sdk" value=".." />
    <add key="dependencies" value="dependency-feed" />
  </packageSources>
</configuration>
`,
    );
    const version = `-p:PdfPackageVersion=${tag.slice(1)}`;
    await run([
        "dotnet",
        "restore",
        "-r",
        rid,
        "--packages",
        join(consumer, "packages"),
        `-p:RestoreConfigFile=${config}`,
        "-p:RestoreAdditionalProjectSources=",
        "-p:RestoreFallbackFolders=",
        "-p:RestoreAdditionalProjectFallbackFolders=",
        "-p:DisableImplicitNuGetFallbackFolder=true",
        "-p:NuGetAudit=false",
        version,
    ], { cwd: consumer });
    const assets = await json<
        { libraries: Record<string, { sha512: string }> }
    >(
        join(consumer, "obj", "project.assets.json"),
    );
    const identity = `HardwareTest.Reporting.Pdf/${tag.slice(1)}`;
    const packageBytes = await fs.readFile(
        join(feed, sdkFileName("HardwareTest.Reporting.Pdf", tag)),
    );
    const packageEntries = await runCapture([
        process.platform === "win32" ? "python" : "python3",
        "-I", "-c",
        "import sys, zipfile; print('\\n'.join(zipfile.ZipFile(sys.argv[1]).namelist()))",
        join(feed, sdkFileName("HardwareTest.Reporting.Pdf", tag)),
    ]);
    for (const workerRid of reportWorkerRids) {
        const prefix = `tools/report-worker/${workerRid}/`;
        if (packageEntries.code !== 0 || !packageEntries.stdout.split(/\r?\n/).some((entry) => entry.startsWith(prefix))) {
            throw new Error(`The PDF package is missing its ${workerRid} report worker.`);
        }
    }
    if (
        assets.libraries[identity]?.sha512 !==
            createHash("sha512").update(packageBytes).digest("base64")
    ) {
        throw new Error(
            "The PDF consumer did not restore the package produced by this release.",
        );
    }
    const forbidden = Object.keys(assets.libraries).filter((identity) =>
        /^(HardwareTest\.(Core|OpenTap)|IviFoundation\.|OpenTap[/.]|Avalonia[/.]|PCSC[/.]|Pkcs11Interop[/.])/i
            .test(identity)
    );
    if (forbidden.length) {
        throw new Error(
            `PDF package restores station or UI dependencies: ${
                forbidden.join(", ")
            }`,
        );
    }
    const consumerCommand = [
        "dotnet",
        "run",
        "-c",
        "Release",
        "-r",
        rid,
        "--no-restore",
        version,
    ];
    await run(consumerCommand, { cwd: consumer });

    const sentinel = join(feed, "report-worker-sentinel.txt");
    await fs.writeFile(sentinel, "report worker must not read this file");
    await run(consumerCommand, {
        cwd: consumer,
        env: { HARDWARETEST_REPORT_SENTINEL: sentinel },
    });

    const suffix = rid === "win-x64" ? ".exe" : "";
    const consumerOutput = join(
        consumer,
        "bin",
        "Release",
        "net10.0",
        rid,
    );
    const consumerExecutable = join(consumerOutput, `PdfConsumer${suffix}`);
    const packagedWorker = join(
        consumerOutput,
        "report-worker",
        rid,
        `HardwareTest.Report.Worker${suffix}`,
    );
    const heldWorker = packagedWorker + ".missing";
    await fs.rename(packagedWorker, heldWorker);
    try {
        const missing = await runCapture([consumerExecutable], { cwd: consumer });
        if (
            missing.code === 0 ||
            !`${missing.stdout} ${missing.stderr}`.includes("dedicated report worker")
        ) {
            throw new Error("The PDF consumer did not fail closed when its worker was missing.");
        }
    } finally {
        await fs.rename(heldWorker, packagedWorker);
    }
}

async function verifyPdfWorkerPackage(
    rid: ReportWorkerRid,
    requestedTag?: string,
): Promise<void> {
    const root = repoRoot();
    const tag = requestedTag ?? "v0.1.0-preview.1";
    parseReleaseTag(tag);
    const scratch = await fs.mkdtemp(
        join(tmpdir(), "hardwaretest-pdf-worker-"),
    );
    try {
        const workerRoot = join(scratch, "report-worker-package");
        for (const workerRid of reportWorkerRids) {
            await run([
                "dotnet",
                "publish",
                "src/HardwareTest.Report.Worker",
                "-c",
                "Release",
                "-r",
                workerRid,
                "--no-restore",
                "-p:PublishSelfContained=true",
                "-p:PublishSingleFile=false",
                "-p:PublishTrimmed=false",
                "-o",
                join(workerRoot, workerRid),
            ], { cwd: root });
        }
        await run([
            "dotnet",
            "pack",
            "src/HardwareTest.Reporting.Pdf",
            "-c",
            "Release",
            "--no-restore",
            "-r",
            rid,
            `-p:PackageVersion=${tag.slice(1)}`,
            `-p:ReportWorkerPublishRoot=${workerRoot}/`,
            "-o",
            scratch,
        ], { cwd: root });
        const packet = join(
            scratch,
            sdkFileName("HardwareTest.Reporting.Pdf", tag),
        );
        await validateSdk(packet, "HardwareTest.Reporting.Pdf", tag);
        await verifyPdfPackage(root, scratch, rid, tag);
    } finally {
        await fs.rm(scratch, { recursive: true, force: true });
    }
}

export async function stageSample(
    root: string,
    workspace: string,
): Promise<void> {
    const plans = join(root, "plans", "opentap");
    await fs.mkdir(workspace, { recursive: true });
    for (
        const file of [
            "authoring.schema.json",
            "authoring-draft.schema.json",
            "program.schema.json",
        ]
    ) {
        await fs.copyFile(join(plans, file), join(workspace, file));
    }
    // A distinct id keeps the product plan visible beside the built-in sample.
    await fs.copyFile(
        join(plans, "sample.TapPlan"),
        join(workspace, "starter-voltage.TapPlan"),
    );
    const sidecar = await json<Record<string, unknown>>(
        join(plans, "sample.program.json"),
    );
    await writeJson(join(workspace, "starter-voltage.program.json"), {
        ...sidecar,
        displayName: "Starter Voltage Test (Demo)",
    });
    const manifest = await json<{ package: Record<string, unknown> }>(
        join(plans, "authoring.json"),
    );
    await writeJson(join(workspace, "authoring.json"), {
        ...manifest,
        displayName: "Starter Test Set",
        package: {
            ...manifest.package,
            name: "HardwareTest Starter Test Set",
            os: "Windows,Linux",
        },
    });

    // Keep the original single-program workspace unchanged.
    const paired = join(dirname(workspace), "paired-workspace");
    await fs.cp(workspace, paired, { recursive: true, force: false, errorOnExist: true });
    await writeJson(join(paired, "starter-voltage.program.json"), {
        ...sidecar,
        displayName: "Gated voltage test (simulation)",
        programKind: "dut",
        requireStationHealth: true,
        stationHealthProfileId: "starter-demo",
        stationHealthGate: "block",
        stationHealthMaxAgeHours: 4,
    });
}

async function stageNotices(
    root: string,
    payload: string,
    build: Build,
    packages: string,
): Promise<string[]> {
    await fs.copyFile(join(root, "LICENSE"), join(payload, "LICENSE"));
    await fs.copyFile(
        join(root, "THIRD-PARTY-NOTICES.md"),
        join(payload, "THIRD-PARTY-NOTICES.md"),
    );
    const notices = join(payload, "licenses");
    await fs.mkdir(notices);
    await fs.copyFile(
        join(root, "licenses", "Apache-2.0.txt"),
        join(notices, "Apache-2.0.txt"),
    );
    const published = await stagePublishedNotices(
        payload,
        packages,
        join(root, "licenses", "upstream"),
    );
    const miPdf = published.packages.find((identity) =>
        identity.startsWith("mipdflib/")
    );
    const ivi = published.packages.find((identity) =>
        identity.startsWith("ivifoundation.visa/")
    );
    if (!miPdf || !ivi) {
        throw new Error(
            "The release needs the miPDFlib notice and IVI Foundation VISA agreement.",
        );
    }
    await fs.access(join(notices, "packages", miPdf, "NOTICE"));
    await fs.copyFile(
        join(packages, ivi, "license", "license.txt"),
        join(notices, "ivifoundation.visa-agreement.txt"),
    );
    await fs.writeFile(
        join(payload, "SOURCE.md"),
        [
            "# Source and redistribution",
            "",
            `HardwareTest source and build instructions: https://github.com/${build.repository}/tree/${build.commit}`,
            `miPDFlib source: https://github.com/Mibuw/miPDFlib/tree/v${
                miPdf.split("/")[1]
            }`,
            "",
            "HardwareTest is licensed under MIT and miPDFlib under Apache-2.0. The archive includes the separate IVI Foundation VISA agreement.",
            "See LICENSE, THIRD-PARTY-NOTICES.md, and licenses/DEPENDENCIES.md for license texts, package notices, and available upstream sources.",
            "",
        ].join("\n"),
    );
    return [
        "LICENSE",
        "SOURCE.md",
        "THIRD-PARTY-NOTICES.md",
        "licenses/Apache-2.0.txt",
        "licenses/ivifoundation.visa-agreement.txt",
        ...published.files,
    ];
}

export function tarExecutable(rid: ReleaseRid): string {
    return rid === "win-x64"
        ? join(process.env.SystemRoot ?? "C:\\Windows", "System32", "tar.exe")
        : "tar";
}

async function verifyWorkspaceDeployment(
    root: string,
    deploy: string,
    author: string,
    scratch: string,
    workspace: string,
    rid: ReleaseRid,
    releaseLock: string,
    pluginFiles: DeploymentRecipe["pluginFiles"],
): Promise<void> {
    const manifestPath = join(workspace, "authoring.json");
    const manifest = await json<{ excludedProgramIds?: string[] }>(
        manifestPath,
    );
    const excluded = "excluded-unreadable-draft";
    const drafts = join(workspace, "authoring-drafts");
    await fs.mkdir(drafts, { recursive: true });
    await fs.writeFile(join(drafts, `${excluded}.authoring.json`), "{broken");
    await writeJson(manifestPath, {
        ...manifest,
        excludedProgramIds: [...manifest.excludedProgramIds ?? [], excluded],
    });
    const packages = join(scratch, "starter-packages");
    await run([author, "--lock-packages", workspace, "--out", packages], {
        cwd: scratch,
    });
    const recipe = join(scratch, "workspace-recipe.json");
    await writeJson(recipe, {
        schemaVersion: 1,
        releaseLock,
        archiveDirectory: scratch,
        programId: "starter-voltage",
        workspace,
        workspacePackageLocks: {
            [rid]: join(packages, "opentap-packages.lock.json"),
        },
    });
    const staged = join(scratch, "starter-payload");
    await run([deploy, "assemble", recipe, staged], { cwd: scratch });
    await fs.access(
        join(
            staged,
            "app",
            "Programs",
            "starter-voltage",
            "starter-voltage.TapPlan",
        ),
    );

    // Exercise both sources together on each native release runner. The
    // paired workspace has the same package requirements as the v1 starter.
    const pairRecipe = join(scratch, "station-pair.json");
    const starter = join(root, "starters", "test-set");
    const pair = await json<{ programs: { id: string }[] }>(join(starter, "station-pair.json"));
    await writeJson(pairRecipe, {
        ...pair, releaseLock, archiveDirectory: scratch, pluginFiles,
        nativeGpibEndpoints: Array.from({ length: 8 }, (_, index) => ({ address: `GPIB247::${index + 1}::INSTR` })),
        programs: [
            { ...pair.programs[0], programDirectory: join(starter, "bench") },
            { ...pair.programs[1], workspacePackageLocks: { [rid]: join(packages, "opentap-packages.lock.json") } },
        ],
    });
    const payload = join(scratch, "paired-payload");
    const installed = join(scratch, "paired-station");
    await run([deploy, "assemble", pairRecipe, payload], { cwd: scratch });
    await run([deploy, "install", payload, installed], { cwd: scratch });
    await run([deploy, "verify", installed], { cwd: scratch });
    const approved = await smokeStation(root, scratch, installed);
    const settings = await json<{ nativeGpibEndpoints: unknown[] }>(join(approved, "data", "settings.json"));
    if (settings.nativeGpibEndpoints.length !== 8) throw new Error("Missing shared native GPIB routes.");
    for (const subset of [false, true]) {
        const evidence = join(scratch, subset ? "paired-subset" : "paired-evidence");
        await run([deploy, "smoke", approved, evidence, ...(subset ? ["starter-voltage"] : [])], { cwd: scratch });
        const batch = await json<{
            schemaVersion: number; batchId: string; complete: boolean; result: string;
            programs: { id: string; result: string; runId: string | null }[];
        }>(join(evidence, "smoke-receipt.json"));
        if (batch.schemaVersion !== 2 || !batch.batchId || "runId" in batch || batch.complete !== !subset
            || batch.result !== (subset ? "Partial" : "Passed")
            || !isDeepStrictEqual(batch.programs.map(item => [item.id, item.result]),
                [["bench-check", subset ? "Omitted" : "Passed"], ["starter-voltage", "Passed"]])) {
            throw new Error("The installed multi-program smoke did not record both decisions in recipe order.");
        }
        for (const item of batch.programs.filter(item => item.result === "Passed")) {
            const child = await json<{ runId: string }>(join(evidence, item.id, "smoke-receipt.json"));
            const record = await json<{ planId: string; dutSerial?: string; sessionFields: Record<string, unknown> }>(
                join(evidence, item.id, "runs", child.runId, "run.json"));
            if (item.runId !== child.runId || record.planId !== item.id || (item.id === "bench-check"
                ? !!record.dutSerial || record.sessionFields.fixtureId !== "DEMO-FIXTURE-01"
                : record.dutSerial !== "DEMO-DUT-01")) {
                throw new Error("Station smoke confused the selected program, fixture field or DUT serial.");
            }
        }
    }
    const data = await fs.readdir(join(approved, "data"), { recursive: true });
    if (data.some(path => path.endsWith(".qualification"))) throw new Error("Smoke created a station qualification.");
    if (data.includes("station-health")) {
        const health = await fs.readdir(join(approved, "data", "station-health"), { recursive: true, withFileTypes: true });
        if (health.some(entry => entry.isFile())) throw new Error("Smoke wrote station health records.");
    }
    await fs.rm(installed, { recursive: true });
    await fs.rm(payload, { recursive: true });

    await writeJson(manifestPath, manifest);
    const rejected = join(scratch, "rejected-starter-payload");
    const result = await runCapture([deploy, "assemble", recipe, rejected], {
        cwd: scratch,
    });
    if (
        result.code === 0 ||
        !`${result.stdout}\n${result.stderr}`.includes(
            `BUILD_SOURCE: '${excluded}' is corrupt or unsupported.`,
        )
    ) {
        throw new Error(
            `Workspace deployment did not reject the included corrupt draft: ${result.stdout} ${result.stderr}`,
        );
    }
    if ((await fs.readdir(scratch)).includes(basename(rejected))) {
        throw new Error("Failed workspace deployment published a payload.");
    }
}

async function verifyExtracted(
    root: string,
    scratch: string,
    rid: ReleaseRid,
    archive: string,
    build: Build,
    noticeFiles: string[],
    selection: InstrumentSelection,
) {
    const app = publishDir(rid, scratch);
    await fs.mkdir(app, { recursive: true });
    await run([tarExecutable(rid), "-xf", archive, "-C", app]);
    const suffix = rid === "win-x64" ? ".exe" : "";
    const operator = join(app, `HardwareTest${suffix}`);
    const worker = join(app, `HardwareTest.OpenTap.Worker${suffix}`);
    const reportWorker = join(
        app,
        "report-worker",
        rid,
        `HardwareTest.Report.Worker${suffix}`,
    );
    const author = join(app, "authoring", `HardwareTest.Authoring${suffix}`);
    const deploy = join(
        app,
        "tooling",
        "deploy",
        `HardwareTest.Deploy${suffix}`,
    );
    for (const file of [operator, worker, reportWorker, author, deploy]) {
        const info = await fs.stat(file);
        if (!info.isFile() || (rid === "linux-x64" && !(info.mode & 0o111))) {
            throw new Error(`Archive lost executable: ${file}`);
        }
    }
    const version = await runCapture([operator, "--version"], { cwd: scratch });
    if (version.code !== 0 || version.stdout.trim() !== build.appVersion) {
        throw new Error(
            "Extracted Operator reports a different build identity.",
        );
    }
    for (const file of noticeFiles) {
        await fs.access(join(app, file));
    }
    await verifyPublishedRelease({
        root: scratch,
        rid,
        configuration: "Release",
    }, selection);

    const workspace = join(scratch, "workspace");
    const home = join(scratch, "authoring-home");
    const data = join(scratch, "station-data");
    const env = {
        HARDWARETEST_DATA_DIRECTORY: data,
        HARDWARETEST_USE_MOCK_VISA: "true",
    };
    await stageSample(root, workspace);
    await run([
        author,
        "--bootstrap",
        workspace,
        "--offline",
        "--opentap-home",
        home,
    ], { cwd: scratch, env });
    await run([
        author,
        "--validate",
        workspace,
        "--strict",
        "--opentap-home",
        home,
    ], { cwd: scratch, env });
    const dist = join(scratch, "dist");
    await run([
        author,
        "--pack",
        workspace,
        "--out",
        dist,
        "--opentap-home",
        home,
    ], { cwd: scratch, env });
    const result = await json<{ files: string[] }>(
        join(dist, "ship-manifest.json"),
    );
    if (
        !result.files.some((file) =>
            file.endsWith(".TapPackage") && basename(file) === file
        )
    ) {
        throw new Error("The starter did not produce a program TapPackage.");
    }
    for (const file of result.files) {
        await fs.access(join(dist, file));
    }

    // Exercise the shipped deployment CLI and Worker using the example's recipe and plugin.
    const example = join(root, "examples", "AdvancedProcedure");
    await run([
        "dotnet",
        "build",
        join(
            example,
            "Runner",
            "AdvancedProcedure.csproj",
        ),
        "-c",
        "Release",
        "-r",
        rid,
        ...instrumentProperties(selection),
    ], { cwd: root });
    const runner = join(
        example,
        "Runner",
        "bin",
        "Release",
        "net10.0",
        rid,
        "AdvancedProcedure.dll",
    );
    const stagedApp = app;
    const stagedData = join(scratch, "runner-data");
    await run([
        "dotnet",
        runner,
        "stage",
        join(example, "Program"),
        stagedApp,
        stagedData,
    ], { cwd: scratch });
    await run(["dotnet", runner, "verify", stagedApp, stagedData], {
        cwd: scratch,
    });
    const runnerWorkspace = join(scratch, "runner-workspace");
    const runnerHome = join(scratch, "runner-home");
    await run([
        "dotnet",
        runner,
        "authoring-workspace",
        join(example, "Program"),
        runnerWorkspace,
    ], { cwd: scratch });
    const runnerPackages = (await fs.readdir(runnerWorkspace)).filter((file) =>
        file.startsWith("HardwareTest.Advanced.Fixture.") &&
        file.endsWith(".TapPackage")
    );
    if (runnerPackages.length !== 1) {
        throw new Error(
            "Expected exactly one generated example plugin package.",
        );
    }
    const runnerPackage = join(runnerWorkspace, runnerPackages[0]);
    console.info(JSON.stringify({
        examplePackage: runnerPackages[0],
        rid,
        sha256: await hashFile(runnerPackage),
    }));
    // The standalone Runner stages its own files in app. Pin a fresh extraction for deployment.
    if (hostedRelease) {
        const pristine = join(scratch, "pristine");
        await fs.mkdir(pristine);
        await run([tarExecutable(rid), "-xf", archive, "-C", pristine]);
        await releaseFixture(root, scratch, "start", pristine, archive, rid);
        await fs.rm(pristine, { recursive: true });
        await releaseFixture(root, scratch, "home", home);
    }
    await releaseFixture(root, scratch, "example", runnerWorkspace);
    const runnerLock = join(scratch, "runner-packages");
    await run([
        author,
        "--lock-packages",
        runnerWorkspace,
        "--out",
        runnerLock,
        "--package-folder",
        runnerWorkspace,
    ], { cwd: scratch, env });
    await run([
        author,
        "--bootstrap",
        runnerWorkspace,
        "--opentap-home",
        runnerHome,
        "--package-lock",
        join(runnerLock, "opentap-packages.lock.json"),
    ], { cwd: scratch, env });
    await releaseFixture(root, scratch, "home", runnerHome);
    await run([
        author,
        "--validate",
        runnerWorkspace,
        "--strict",
        "--opentap-home",
        runnerHome,
    ], { cwd: scratch, env });
    const recipe = await json<DeploymentRecipe>(
        join(example, "station-deployment.json"),
    );
    recipe.releaseLock = join(scratch, "hardwaretest-release.json");
    recipe.archiveDirectory = scratch;
    recipe.programDirectory = join(example, "Program");
    for (const plugin of recipe.pluginFiles) {
        plugin.source = resolve(example, plugin.source);
    }
    await writeJson(recipe.releaseLock, {
        ...build,
        assets: [{
            rid,
            file: basename(archive),
            sha256: await hashFile(archive),
        }],
    });
    await verifyWorkspaceDeployment(
        root,
        deploy,
        author,
        scratch,
        workspace,
        rid,
        recipe.releaseLock,
        recipe.pluginFiles,
    );
    const recipeFile = join(scratch, "station-deployment.json");
    await writeJson(recipeFile, recipe);
    const payload = join(scratch, "station-payload");
    const station = join(scratch, "station-installed");
    const evidence = join(scratch, "station-evidence");
    await run([deploy, "assemble", recipeFile, payload], { cwd: scratch });
    await run([deploy, "install", payload, station], { cwd: scratch });
    await run([deploy, "smoke", await smokeStation(root, scratch, station), evidence], { cwd: scratch });
    const runs = await fs.readdir(join(evidence, "runs"));
    if (runs.length !== 1) throw new Error("Expected one isolated mock run.");
    const runDirectory = join(evidence, "runs", runs[0]);
    const record = await json<{ samples: unknown[] }>(
        join(runDirectory, "run.json"),
    );
    if (
        record.samples.length === 0 ||
        !(await fs.readdir(runDirectory)).some((file) => file.endsWith(".pdf"))
    ) {
        throw new Error(
            "The extracted Worker did not produce samples and a PDF.",
        );
    }
    const nativeGpibInstaller = await verifyNativeGpibInstaller(root, scratch, rid, deploy, recipe.releaseLock);
    await verifyNativeGpibScenarios(root, scratch, deploy, recipe.releaseLock);
    await verifyAdvancedTestSet({
        root,
        scratch,
        rid,
        author,
        deploy,
        releaseLock: recipe.releaseLock,
        instrument: selection,
    });
    return nativeGpibInstaller;
}

export async function readBuildIdentity(
    root: string,
    publish: string,
    rid: ReleaseRid,
    commit: string,
    repository: string,
    requestedTag?: string,
): Promise<Build> {
    if (
        !/^[0-9a-f]{40}$/.test(commit) || !/^[\w.-]+\/[\w.-]+$/.test(repository)
    ) {
        throw new Error(
            "Expected a Git commit and GitHub repository identity.",
        );
    }
    const version = await runCapture([
        join(publish, rid === "win-x64" ? "HardwareTest.exe" : "HardwareTest"),
        "--version",
    ], { cwd: root });
    const appVersion = version.stdout.trim();
    const [number, stamp] = appVersion.split("+");
    const tag = requestedTag || `v${number}-preview.0`;
    if (
        version.code !== 0 || parseReleaseTag(tag) !== number ||
        stamp !== commit.slice(0, 7)
    ) {
        throw new Error(
            `Tag ${tag} and source do not match app identity ${appVersion}.`,
        );
    }
    return { tag, commit, appVersion, repository };
}

export async function packNativePayload(
    root: string,
    payload: string,
    rid: ReleaseRid,
    build: Build,
    archive: string,
    packages = process.env.NUGET_PACKAGES ??
        join(homedir(), ".nuget", "packages"),
): Promise<string[]> {
    const noticeFiles = await stageNotices(root, payload, build, packages);
    await writeJson(join(payload, "release.json"), { ...build, rid });
    const create = rid === "win-x64" ? ["-a", "-cf"] : ["-czf"];
    await run([
        tarExecutable(rid),
        ...create,
        archive,
        "--exclude=SessionLogs",
        "--exclude=.opentap_recent_logs",
        "-C",
        payload,
        ".",
    ]);
    return noticeFiles;
}

async function commitReleaseDirectory(
    staged: string,
    output: string,
): Promise<void> {
    // A same-volume rename publishes all files. A non-empty destination stays intact.
    try {
        await fs.rename(staged, output);
    } catch (error) {
        const code = (error as NodeJS.ErrnoException).code;
        if (code === "ENOTEMPTY" || code === "EEXIST") {
            throw new Error(
                `Choose an empty release output directory: ${output}`,
                { cause: error },
            );
        }
        throw error;
    }
}

export async function publishNativeDirectory(
    output: string,
    prepare: (stage: string) => Promise<void>,
): Promise<void> {
    const parent = dirname(output);
    await fs.mkdir(parent, { recursive: true });
    const stage = await fs.mkdtemp(join(parent, ".hardwaretest-native-"));
    try {
        await prepare(stage);
        await commitReleaseDirectory(stage, output);
    } finally {
        await fs.rm(stage, { recursive: true, force: true });
    }
}

async function bundle(
    rid: ReleaseRid,
    directory: string,
    requestedTag?: string,
): Promise<void> {
    if (!releaseRids.includes(rid) || !isNativeRid(rid)) {
        throw new Error(`Unsupported native release RID: ${rid}`);
    }
    const root = repoRoot();
    const commitResult = await runCapture(["git", "rev-parse", "HEAD"], {
        cwd: root,
    });
    if (commitResult.code !== 0) {
        throw new Error("Expected a Git checkout for release packaging.");
    }
    const publish = publishDir(rid, root);
    const build = await readBuildIdentity(
        root,
        publish,
        rid,
        commitResult.stdout.trim(),
        process.env.GITHUB_REPOSITORY ??
            "josh-hemphill/dotnet-avalonia-hardwaretest-template",
        requestedTag,
    );
    const { tag } = build;
    const selectedInstrument = await instrumentSelection();
    const instrument: InstrumentReceipt = {
        mode: selectedInstrument.candidate
            ? "qualified-artifact-candidate"
            : "public-release",
        version: selectedInstrument.version,
        name: selectedInstrument.name,
        sha256: selectedInstrument.sha256,
        cohortSha256: selectedInstrument.cohortSha256,
        hardwareValidated: false,
    };
    const file = archiveName(tag, rid);
    const scratch = await fs.mkdtemp(join(tmpdir(), "hardwaretest-release-"));
    try {
        const payload = join(scratch, "payload");
        const archive = join(scratch, file);
        await fs.cp(publish, payload, {
            recursive: true,
            filter: (path) =>
                !["SessionLogs", ".opentap_recent_logs"].includes(
                    basename(path),
                ),
        });
        const noticeFiles = await packNativePayload(
            root,
            payload,
            rid,
            build,
            archive,
        );
        const nativeGpibInstaller = await verifyExtracted(
            root,
            scratch,
            rid,
            archive,
            build,
            noticeFiles,
            selectedInstrument,
        ).finally(async () => {
            if ((await fs.readdir(scratch)).includes("fixture-approval.json")) {
                await releaseFixture(root, scratch, "finish");
            }
        });
        await publishNativeDirectory(directory, async (stage) => {
            await fs.copyFile(archive, join(stage, file));
            await writeJson(join(stage, "native-gpib-installer-proof.json"), {
                commit: build.commit, releaseSha256: await hashFile(archive), ...nativeGpibInstaller,
            });
            const sdk: SdkAsset[] = [];
            if (rid === "linux-x64") {
                for (const id of releaseSdkIds) {
                    const packArguments = [
                        "dotnet",
                        "pack",
                        `src/${id}`,
                        "-c",
                        "Release",
                        "--no-restore",
                        "-r",
                        rid,
                        `-p:PackageVersion=${tag.slice(1)}`,
                        "-o",
                        scratch,
                    ];
                    if (id === "HardwareTest.Reporting.Pdf") {
                        const workerRoot = join(scratch, "report-worker-package");
                        for (const workerRid of reportWorkerRids) {
                            await run([
                                "dotnet",
                                "publish",
                                "src/HardwareTest.Report.Worker",
                                "-c",
                                "Release",
                                "-r",
                                workerRid,
                                "--no-restore",
                                "-p:PublishSelfContained=true",
                                "-p:PublishSingleFile=false",
                                "-p:PublishTrimmed=false",
                                "-o",
                                join(workerRoot, workerRid),
                            ], { cwd: root });
                        }
                        packArguments.push(`-p:ReportWorkerPublishRoot=${workerRoot}/`);
                    }
                    await run(packArguments, { cwd: root });
                    const file = sdkFileName(id, tag);
                    const packet = join(scratch, file);
                    await validateSdk(packet, id, tag);
                    sdk.push({ file, sha256: await hashFile(packet) });
                    await fs.copyFile(packet, join(stage, file));
                }
                await verifyPdfPackage(root, scratch, rid, tag);
            }
            await writeJson(
                join(stage, "native-manifest.json"),
                {
                    ...build,
                    asset: { rid, file, sha256: await hashFile(archive) },
                    instrument,
                    sdk,
                } satisfies NativeManifest,
            );
        });
    } finally {
        await fs.rm(scratch, { recursive: true, force: true });
    }
}

export function combineManifests(
    manifests: NativeManifest[],
    tag: string,
    commit: string,
    repository: string,
): Build & { assets: Asset[] } {
    const number = parseReleaseTag(tag);
    const appVersion = `${number}+${commit.slice(0, 7)}`;
    if (
        !/^[0-9a-f]{40}$/.test(commit) ||
        manifests.length !== releaseRids.length
    ) {
        throw new Error(
            "A complete release requires one manifest per supported platform.",
        );
    }
    const assets = releaseRids.map((rid) => {
        const matching = manifests.filter((manifest) =>
            manifest.asset.rid === rid
        );
        const manifest = matching[0];
        if (
            matching.length !== 1 || manifest.tag !== tag ||
            manifest.commit !== commit ||
            manifest.repository !== repository ||
            manifest.appVersion !== appVersion ||
            manifest.asset.file !== archiveName(tag, rid) ||
            !/^[0-9a-f]{64}$/.test(manifest.asset.sha256)
        ) {
            throw new Error(`Release metadata disagrees for ${rid}.`);
        }
        return manifest.asset;
    });
    return { tag, commit, appVersion, repository, assets };
}

export function combineInstrumentReceipts(
    manifests: NativeManifest[],
): InstrumentReceipt & { schemaVersion: 1; promotionEligible: boolean } {
    const selected = manifests[0]?.instrument;
    if (
        manifests.length !== 2 || !selected ||
        !["qualified-artifact-candidate", "public-release"].includes(
            selected.mode,
        ) ||
        !/^[a-f0-9]{64}$/.test(selected.sha256) ||
        !/^[0-9]+\.[0-9]+\.[0-9]+(?:-[a-z]+\.[0-9]+)?$/.test(
            selected.version,
        ) ||
        selected.name !==
            `InstrumentComponents.OpenTap.${selected.version}.TapPackage` ||
        selected.hardwareValidated !== false ||
        (selected.mode === "qualified-artifact-candidate" &&
            !/^[a-f0-9]{64}$/.test(selected.cohortSha256 ?? "")) ||
        (selected.mode === "public-release" &&
            (selected.version !== publishedInstrument.version ||
                selected.name !== publishedInstrument.tapPackage.name ||
                selected.sha256 !== publishedInstrument.tapPackage.sha256)) ||
        manifests.some((manifest) =>
            !isDeepStrictEqual(manifest.instrument, selected)
        )
    ) {
        throw new Error(
            "Native release instrument cohort receipts disagree or are incomplete.",
        );
    }
    return {
        ...selected,
        schemaVersion: 1,
        promotionEligible: selected.mode === "public-release",
    };
}

async function collect(
    directory: string,
    output: string,
    tag: string,
): Promise<void> {
    const root = repoRoot();
    const commit = process.env.GITHUB_SHA ?? "";
    const repository = process.env.GITHUB_REPOSITORY ?? "";
    const manifests = await Promise.all(
        releaseRids.map((rid) =>
            json<NativeManifest>(
                join(directory, `release-${rid}`, "native-manifest.json"),
            )
        ),
    );
    const release = combineManifests(
        manifests,
        tag || manifests[0].tag,
        commit,
        repository,
    );
    const instrument = combineInstrumentReceipts(manifests);

    const parent = dirname(output);
    await fs.mkdir(parent, { recursive: true });
    const scratch = await fs.mkdtemp(join(parent, ".hardwaretest-release-"));
    try {
        const staged = join(scratch, "release");
        const starterSource = join(scratch, "starter");
        await fs.mkdir(staged);
        for (const asset of release.assets) {
            const path = join(directory, `release-${asset.rid}`, asset.file);
            const destination = join(staged, asset.file);
            await fs.copyFile(path, destination);
            if (await hashFile(destination) !== asset.sha256) {
                throw new Error(`Archive checksum mismatch: ${asset.file}`);
            }
        }
        await writeJson(join(staged, "release.json"), release);
        await writeJson(join(staged, "instrument-provenance.json"), instrument);
        const declaredSdk = manifests.find((manifest) =>
            manifest.asset.rid === "linux-x64"
        )?.sdk;
        if (declaredSdk?.length !== releaseSdkIds.length) {
            throw new Error(
                "Linux native manifest must bind each SDK package.",
            );
        }
        const sdk = releaseSdkIds.map((id) => sdkFileName(id, release.tag));
        for (const id of releaseSdkIds) {
            const file = sdkFileName(id, release.tag);
            const manifest = declaredSdk.find((asset) => asset.file === file);
            if (!manifest || !/^[0-9a-f]{64}$/.test(manifest.sha256)) {
                throw new Error(`Linux native manifest does not bind ${id}.`);
            }
            const destination = join(staged, file);
            await fs.copyFile(
                join(directory, "release-linux-x64", file),
                destination,
            );
            if (await hashFile(destination) !== manifest.sha256) {
                throw new Error(`SDK checksum mismatch: ${file}`);
            }
            await validateSdk(destination, id, release.tag);
        }
        await fs.cp(join(root, "starters", "test-set"), starterSource, {
            recursive: true,
        });
        await fs.copyFile(
            join(root, "global.json"),
            join(starterSource, "global.json"),
        );
        await fs.copyFile(
            join(root, "LICENSE"),
            join(starterSource, "LICENSE"),
        );
        await stageSample(root, join(starterSource, "workspace"));
        await writeJson(
            join(starterSource, "hardwaretest-release.json"),
            release,
        );
        const starter = join(
            staged,
            `hardwaretest-testset-starter-${release.tag}.zip`,
        );
        await run(["zip", "-q", "-r", starter, "."], { cwd: starterSource });
        const files = [
            ...release.assets.map(({ file }) => file),
            ...sdk,
            basename(starter),
            "release.json",
            "instrument-provenance.json",
        ];
        const checksums = await Promise.all(
            files.map(async (file) =>
                `${await hashFile(join(staged, file))}  ${file}`
            ),
        );
        await fs.writeFile(
            join(staged, "SHA256SUMS.txt"),
            checksums.join("\n") + "\n",
        );
        await commitReleaseDirectory(staged, output);
    } finally {
        await fs.rm(scratch, { recursive: true, force: true });
    }
}

if (import.meta.main) {
    const args = process.argv.slice(2);
    try {
        if (args[0] === "bundle" && (args.length === 3 || args.length === 4)) {
            await bundle(args[1] as ReleaseRid, resolve(args[2]), args[3]);
        } else if (args[0] === "collect" && args.length === 4) {
            await collect(resolve(args[1]), resolve(args[2]), args[3]);
        } else if (
            args[0] === "verify-pdf-worker" &&
            (args.length === 2 || args.length === 3) &&
            reportWorkerRids.includes(args[1] as ReportWorkerRid)
        ) {
            await verifyPdfWorkerPackage(args[1] as ReportWorkerRid, args[2]);
        } else {
            throw new Error(
                "Usage: release.ts bundle <rid> <output> [tag] | collect <artifacts> <output> <tag> | verify-pdf-worker <rid> [tag]",
            );
        }
    } catch (error) {
        console.error(error instanceof Error ? error.message : error);
        process.exitCode = 1;
    }
}
