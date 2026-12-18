import { authoringFilter, authoringGroups } from "./lib/windows.ts";
import {
    instrumentProperties,
    type InstrumentSelection,
    instrumentSelection,
} from "./lib/instrument_selection.ts";
import { makeTempDir, readTextFile } from "./lib/fs.ts";
import * as fs from "node:fs/promises";
import { dirname, join } from "node:path";
import { formatProjects } from "./lib/format.ts";
import {
    AUTHORING_FAST_FILTER,
    AUTHORING_UI_WINDOWS_FILTER,
    AUTHORING_WINDOWS_FILTER,
} from "./lib/profile.ts";
import { parseArgs } from "node:util";
import { formatAuditFailure, hasVulnerablePackages } from "./lib/audit.ts";
import { evaluateCobertura, findCobertura } from "./lib/coverage.ts";
import {
    coverageDir,
    publishDir,
    publishedExe,
    repoRoot,
} from "./lib/paths.ts";
import { defaultRid, isNativeRid } from "./lib/rid.ts";
import { publishApplications } from "./lib/publish.ts";
import { run, runCapture } from "./lib/run.ts";
import { verifyStandaloneVisaArtifacts } from "./lib/standalone_visa.ts";
import {
    consumerOutputs,
    verifyPublishedRelease,
    verifyReleaseProvisioning,
} from "./lib/instrument_artifacts.ts";

/** Canonical CI task names — workflow and `list` must stay in sync. */
export const TASKS = [
    "all",
    "audit",
    "build",
    "coverage",
    "format",
    "list",
    "publish",
    "test:arch",
    "test:authoring-compat",
    "test:authoring-ui",
    "test:e2e",
    "test:host",
    "test:vm",
    "verify",
] as const;

/** OpenTAP host tests must not load Coverlet (process-global TapThread flakes). */
export const CORE_COVERAGE_FILTER =
    "FullyQualifiedName!~HardwareTest.Tests.OpenTap";

/** Linux E2E and an explicit --advisory-e2e flag stay non-fatal. */
export function e2eIsAdvisory(
    opts: { advisoryE2e: boolean; rid: string },
): boolean {
    return opts.advisoryE2e || opts.rid.startsWith("linux-");
}

export type TaskName = (typeof TASKS)[number];

type Options = {
    rid: string;
    configuration: string;
    root: string;
    advisoryE2e: boolean;
    hostPart?: string;
    skipProvisioningCheck: boolean;
    profile: "full" | "fast" | "windows-smoke";
};

function usage(): string {
    return `HardwareTest CI tasks

Usage:
  node main.ts <task> [--rid <rid>] [--configuration Release]

Tasks:
  ${TASKS.join(", ")}

RID defaults to the host platform (${defaultRidSafe()}).
  --skip-provisioning-check  build only, when another job verifies package provisioning on the same OS
  --host-part core|authoring|smoke|build|library|workflows|other  isolated test:host part, or targeted build of Authoring or a full Authoring group
  --profile full|fast|windows-smoke  authoring host/UI selection (default full)
  --advisory-e2e   treat test:e2e (and e2e inside all) as non-fatal
`;
}

function defaultRidSafe(): string {
    try {
        return defaultRid();
    } catch {
        return "(unknown — pass --rid)";
    }
}

function parseOptions(args: string[]): Options {
    const { values: parsed } = parseArgs({
        args,
        options: {
            rid: { type: "string" },
            configuration: { type: "string", short: "c", default: "Release" },
            "skip-provisioning-check": { type: "boolean", default: false },
            "host-part": { type: "string" },
            profile: { type: "string" },
            "advisory-e2e": { type: "boolean", default: false },
            help: { type: "boolean", short: "h" },
        },
    });

    if (parsed.help) {
        console.log(usage());
        process.exit(0);
    }

    const rid = typeof parsed.rid === "string" && parsed.rid.length > 0
        ? parsed.rid
        : defaultRid();

    const profile = String(parsed.profile ?? "full");
    if (!["full", "fast", "windows-smoke"].includes(profile)) {
        throw new Error(`Unknown test profile: ${profile}`);
    }
    if (profile === "windows-smoke" && !rid.startsWith("win-")) {
        throw new Error("windows-smoke requires a Windows RID");
    }
    return {
        skipProvisioningCheck: parsed["skip-provisioning-check"],
        hostPart: parsed["host-part"],
        profile: profile as Options["profile"],
        rid,
        configuration: String(parsed.configuration ?? "Release"),
        root: repoRoot(),
        advisoryE2e: Boolean(parsed["advisory-e2e"]),
    };
}

/** Use evaluated traversal references so CI and the root build stay in sync. */
async function projectPaths(opts: Options): Promise<string[]> {
    const result = await runCapture([
        "dotnet",
        "msbuild",
        "dirs.proj",
        "-getItem:ProjectReference",
    ], { cwd: opts.root });
    if (result.code !== 0) {
        throw new Error(
            `Cannot evaluate dirs.proj: ${result.stderr || result.stdout}`,
        );
    }
    const evaluated = JSON.parse(result.stdout) as {
        Items: { ProjectReference: { FullPath: string }[] };
    };
    const projects = evaluated.Items.ProjectReference.map((item) =>
        item.FullPath
    );
    if (projects.length === 0) {
        throw new Error("dirs.proj contains no projects");
    }
    return projects;
}

async function formatCheck(opts: Options): Promise<void> {
    const auxiliaryProjects = await Array.fromAsync(fs.glob(
        ["examples/**/*.csproj", "tools/**/*.csproj", "validation/**/*.csproj"],
        {
            cwd: opts.root,
            exclude: ["**/bin/**", "**/obj/**", "**/node_modules/**"],
        },
    ));
    const projects = formatProjects(opts.root, [...await projectPaths(opts), ...auxiliaryProjects]);
    const restoreInputs = ["dirs.proj", ...auxiliaryProjects];
    for (const project of restoreInputs) {
        await run([
            "dotnet",
            "restore",
            project,
            "--locked-mode",
            "-p:Configuration=" + opts.configuration,
            "-p:RuntimeIdentifier=" + opts.rid,
        ], { cwd: opts.root });
    }
    for (const project of projects) {
        await run([
            "dotnet",
            "format",
            project,
            "--verify-no-changes",
            "--no-restore",
            "--include",
            dirname(project),
            join(opts.root, "tests", "Shared"),
        ], { cwd: opts.root, env: { Configuration: opts.configuration, RuntimeIdentifier: opts.rid } });
    }
}

async function testProject(
    opts: Options,
    project: string,
    filter?: string,
): Promise<void> {
    const args = [
        "dotnet",
        "test",
        `tests/${project}/${project}.csproj`,
        "-c",
        opts.configuration,
        "-r",
        opts.rid,
        "--no-build",
        "--no-restore",
        "--logger",
        `trx;LogFileName=${project}.trx`,
        "--results-directory",
        join(opts.root, "artifacts", "test-results", opts.rid),
    ];
    if (filter) args.push("--filter", filter);
    args.push("--", "RunConfiguration.TreatNoTestsAsError=true");
    await run(args, { cwd: opts.root });
}

async function build(opts: Options): Promise<void> {
    if (opts.hostPart) {
        // Shell graph tests restore Notes offline. Its dependencies are outside the
        // test project's graph. Seed the same cache for every isolated group so
        // moving a class cannot introduce an order or warm-cache dependency.
        await run([
            "dotnet",
            "restore",
            "src/HardwareTest.ShellApps.Notes/HardwareTest.ShellApps.Notes.csproj",
            "--locked-mode",
            "-p:Configuration=" + opts.configuration,
            "-p:RuntimeIdentifier=" + opts.rid,
        ], { cwd: opts.root });
    }
    await run([
        "dotnet",
        "build",
        ...(opts.hostPart ? ["tests/HardwareTest.Authoring.Tests/HardwareTest.Authoring.Tests.csproj"] : []),
        "-c",
        opts.configuration,
        "-r",
        opts.rid,
    ], { cwd: opts.root });
    if (!opts.skipProvisioningCheck) await verifyReleaseProvisioning(opts);
}

async function testHost(opts: Options): Promise<void> {
    if (!opts.hostPart || opts.hostPart === "core") {
        await testProject(opts, "HardwareTest.StandaloneVisa.Tests");
        await testProject(opts, "HardwareTest.Tests");
        if (opts.hostPart === "core") return;
    }
    if (opts.hostPart && authoringGroups.includes(opts.hostPart)) {
        await testProject(opts, "HardwareTest.Authoring.Tests", authoringFilter(opts.hostPart));
        return;
    }
    const filter = opts.profile === "fast"
        ? AUTHORING_FAST_FILTER
        : opts.profile === "windows-smoke"
        ? AUTHORING_WINDOWS_FILTER
        : undefined;
    await testProject(opts, "HardwareTest.Authoring.Tests", filter);
}

async function testVm(opts: Options): Promise<void> {
    await testProject(opts, "HardwareTest.ViewModels.Tests");
}

async function testE2e(opts: Options): Promise<void> {
    try {
        await testProject(opts, "HardwareTest.E2E.Tests");
    } catch (err) {
        if (!opts.advisoryE2e) throw err;
        console.warn(`advisory: test:e2e failed on ${opts.rid}: ${err}`);
    }
}

async function testAuthoringCompat(opts: Options): Promise<void> {
    await run([
        "dotnet",
        "test",
        "tests/HardwareTest.Authoring.Tests/HardwareTest.Authoring.Tests.csproj",
        "-c",
        opts.configuration,
        "-r",
        opts.rid,
        "--no-build",
        "--filter",
        "FullyQualifiedName~TuiCompat",
    ], { cwd: opts.root });
}

async function testAuthoringUi(opts: Options): Promise<void> {
    await testProject(
        opts,
        "HardwareTest.Authoring.UI.Tests",
        opts.profile === "windows-smoke"
            ? AUTHORING_UI_WINDOWS_FILTER
            : undefined,
    );
}

async function testArch(opts: Options): Promise<void> {
    await testProject(opts, "HardwareTest.Architecture.Tests");
}

async function collectCoreCoverage(opts: Options): Promise<void> {
    const results = coverageDir(opts.root);
    try {
        await fs.rm(results, { recursive: true });
    } catch (err) {
        if ((err as NodeJS.ErrnoException).code !== "ENOENT") throw err;
    }
    await fs.mkdir(results, { recursive: true });
    await run([
        "dotnet",
        "test",
        "tests/HardwareTest.Tests/HardwareTest.Tests.csproj",
        "-c",
        opts.configuration,
        "-r",
        opts.rid,
        "--no-build",
        "--filter",
        CORE_COVERAGE_FILTER,
        "--logger",
        "trx;LogFileName=coverage.trx",
        "--collect:XPlat Code Coverage",
        "--settings",
        "tests/coverage.runsettings",
        "--results-directory",
        results,
    ], { cwd: opts.root });
}

async function coverage(opts: Options): Promise<void> {
    await collectCoreCoverage(opts);
    const cobertura = await findCobertura(coverageDir(opts.root));
    if (!cobertura) {
        throw new Error(
            "coverage.cobertura.xml not found under artifacts/coverage",
        );
    }

    const xml = await readTextFile(cobertura);
    const report = evaluateCobertura(xml);
    console.log(report.summary);
    for (const failure of report.failures) {
        console.error(failure);
    }
    if (!report.ok) {
        throw new Error(report.failures.join("\n"));
    }
}

async function audit(opts: Options): Promise<void> {
    // Match the build's dependency graph. SDK 10 package listing otherwise restores
    // Debug, whose propagated diagnostics dependency differs from the Release lock.
    await run([
        "dotnet",
        "restore",
        "dirs.proj",
        "-p:Configuration=" + opts.configuration,
        "-p:RuntimeIdentifier=" + opts.rid,
    ], { cwd: opts.root });
    for (const project of await projectPaths(opts)) {
        const result = await runCapture([
            "dotnet",
            "list",
            project,
            "package",
            "--vulnerable",
            "--include-transitive",
            "--no-restore",
        ], { cwd: opts.root });
        const combined = `${result.stdout}\n${result.stderr}`;
        if (result.stdout.trim().length > 0) {
            console.log(result.stdout.trimEnd());
        }
        if (result.stderr.trim().length > 0) {
            console.error(result.stderr.trimEnd());
        }
        if (hasVulnerablePackages(combined)) {
            throw new Error(formatAuditFailure(combined));
        }
        if (result.code !== 0) {
            throw new Error(
                `dotnet list package --vulnerable failed (exit ${result.code})`,
            );
        }
    }
    console.log("audit ok: no known vulnerable packages");
}

async function publish(
    opts: Options,
    selection?: InstrumentSelection,
): Promise<void> {
    const selected = selection ?? await instrumentSelection();
    await publishApplications(
        opts.root,
        opts.rid,
        opts.configuration,
        publishDir(opts.rid, opts.root),
        instrumentProperties(selected),
    );
    await verifyPublishedRelease(opts, selected);
}

/** Exercise the shipped app from a directory with no checkout ancestry. */
async function verifyAuthoring(opts: Options): Promise<void> {
    const smoke = await makeTempDir({ prefix: "ht-authoring-published-" });
    try {
        const bundle = `${smoke}/app`;
        const workspace = `${smoke}/workspace`;
        await copyTree(`${publishDir(opts.rid, opts.root)}/authoring`, bundle);
        await copyTree(`${opts.root}/plans/opentap`, workspace);
        const exe = `${bundle}/HardwareTest.Authoring${
            opts.rid.startsWith("win-") ? ".exe" : ""
        }`;
        const help = await runCapture([exe, "--help"], { cwd: smoke });
        if (help.code !== 2 || !help.stdout.includes("--bootstrap")) {
            throw new Error(
                `published authoring --help failed: ${
                    help.stderr || help.stdout
                }`,
            );
        }
        for (
            const args of [
                ["--validate", workspace, "--strict"],
                [
                    "--bootstrap",
                    workspace,
                    "--offline",
                    "--opentap-home",
                    `${smoke}/home`,
                ],
            ]
        ) {
            const result = await runCapture([exe, ...args], { cwd: smoke });
            if (result.code !== 0) {
                throw new Error(
                    `published authoring ${args[0]} failed: ${
                        result.stderr || result.stdout
                    }`,
                );
            }
        }
        for (
            const name of [
                "OpenTAP",
                "HardwareTest Basic",
                "HardwareTest Mixins",
            ]
        ) {
            await fs.stat(`${smoke}/home/Packages/${name}/package.xml`);
        }
        for (
            const file of [
                "tap.dll",
                "tap.runtimeconfig.json",
                "OpenTap.dll",
                "OpenTap.Package.dll",
            ]
        ) {
            await fs.stat(`${smoke}/home/${file}`);
        }
        console.log(
            "verify authoring ok: isolated published startup, strict validate, offline bootstrap",
        );
    } finally {
        await fs.rm(smoke, { recursive: true });
    }
}

async function copyTree(source: string, destination: string): Promise<void> {
    await fs.mkdir(destination, { recursive: true });
    for (const entry of await fs.readdir(source, { withFileTypes: true })) {
        if (entry.isDirectory()) {
            await copyTree(
                `${source}/${entry.name}`,
                `${destination}/${entry.name}`,
            );
        } else if (entry.isFile()) {
            await fs.copyFile(
                `${source}/${entry.name}`,
                `${destination}/${entry.name}`,
            );
            if (process.platform !== "win32") {
                const info = await fs.stat(`${source}/${entry.name}`);
                if (info.mode !== null) {
                    await fs.chmod(`${destination}/${entry.name}`, info.mode);
                }
            }
        }
    }
}

async function verify(opts: Options): Promise<void> {
    const selected = await instrumentSelection();
    const expectedRid = opts.rid;
    if (!isNativeRid(expectedRid)) {
        const hostRid = defaultRidSafe();
        throw new Error(
            `verify requires a native RID (expected host ${hostRid}, got --rid ${expectedRid})`,
        );
    }

    const exe = publishedExe(expectedRid, opts.root);
    try {
        for (const output of consumerOutputs(opts)) {
            await fs.stat(
                `${output.path}/PublishedArtifacts/${selected.name}`,
            );
        }
        await fs.stat(exe);
        await fs.stat(
            `${
                publishDir(expectedRid, opts.root)
            }/authoring/HardwareTest.Authoring${
                expectedRid.startsWith("win-") ? ".exe" : ""
            }`,
        );
    } catch (error) {
        if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw error;
        console.log("publish output missing; running publish first");
        await publish(opts, selected);
    }
    await verifyPublishedRelease(opts, selected);

    const version = await runCapture([exe, "--version"], { cwd: opts.root });
    if (version.code !== 0 || version.stdout.trim().length === 0) {
        throw new Error(
            `--version failed: ${version.stderr || version.stdout}`,
        );
    }
    console.log(`version: ${version.stdout.trim()}`);

    const dataDir = await makeTempDir({ prefix: "ht-verify-" });
    try {
        const config = await runCapture(
            [exe, "--print-config", "--data-directory", dataDir],
            {
                cwd: opts.root,
                env: {
                    ...process.env,
                    HARDWARETEST_LOG_MINIMUM_LEVEL: "Warning",
                },
            },
        );
        if (config.code !== 0) {
            throw new Error(
                `--print-config failed: ${config.stderr || config.stdout}`,
            );
        }

        const lines = config.stdout.split(/\r?\n/);
        const dataRow = lines.find((l) => l.startsWith("DataDirectory\t"));
        if (!dataRow) {
            throw new Error("--print-config missing DataDirectory row");
        }

        const cols = dataRow.split("\t");
        const effective = cols[1] ?? "";
        const source = cols[2] ?? "";
        if (!effective.includes(dataDir) && effective !== dataDir) {
            throw new Error(
                `DataDirectory effective value did not use verify path (got ${effective})`,
            );
        }
        if (source !== "CommandLine" && source !== "Environment") {
            throw new Error(
                `expected DataDirectory source CommandLine|Environment, got ${source}`,
            );
        }

        console.log(`print-config: DataDirectory source=${source}`);
        console.log(`verify ok: rid=${expectedRid} config-source=${source}`);
    } finally {
        try {
            await fs.rm(dataDir, { recursive: true });
        } catch {
            // best-effort cleanup
        }
    }
    await verifyAuthoring(opts);
    await verifyPublishedRelease(opts, selected);
    await verifyStandaloneVisaArtifacts(opts, selected);
}

async function all(opts: Options): Promise<void> {
    opts = { ...opts, profile: "full" };
    await build(opts);
    await formatCheck(opts);
    await audit(opts);
    await testArch(opts);
    await testHost(opts);
    await testAuthoringCompat(opts);
    await testAuthoringUi(opts);
    await testVm(opts);

    // Linux Avalonia headless E2E starts advisory; Windows keeps it required.
    await testE2e({
        ...opts,
        advisoryE2e: e2eIsAdvisory(opts),
    });

    await coverage(opts);
    await publish(opts);
    await verify(opts);
}

function listTasks(): void {
    console.log(TASKS.join("\n"));
}

export async function main(argv = process.argv.slice(2)): Promise<void> {
    const [task, ...rest] = argv;
    if (!task || task === "help" || task === "--help" || task === "-h") {
        console.log(usage());
        process.exit(task ? 0 : 2);
    }

    if (!(TASKS as readonly string[]).includes(task)) {
        console.error(`Unknown task: ${task}\n`);
        console.error(usage());
        process.exit(2);
    }

    if (task === "list") {
        listTasks();
        return;
    }

    const opts = parseOptions(rest);
    if (opts.skipProvisioningCheck && task !== "build") {
        throw new Error("--skip-provisioning-check requires build");
    }
    if (opts.hostPart !== undefined) {
        const part = opts.hostPart;
        const valid = opts.profile === "full" && (
            ((task === "build" || task === "test:host") && authoringGroups.includes(part))
            || (task === "build" && part === "authoring")
            || (task === "test:host" && part === "core")
        ) || (task === "test:host" && part === "authoring" && opts.profile !== "windows-smoke")
            || (opts.profile === "windows-smoke" && part === "smoke" && task === "test:host");
        if (!valid) throw new Error("Invalid --host-part for this task and profile: " + part);
    }
    console.log(
        `task=${task} rid=${opts.rid} configuration=${opts.configuration} profile=${opts.profile}`,
    );

    switch (task as TaskName) {
        case "build":
            await build(opts);
            break;
        case "format":
            await formatCheck(opts);
            break;
        case "audit":
            await audit(opts);
            break;
        case "test:host":
            await testHost(opts);
            break;
        case "test:vm":
            await testVm(opts);
            break;
        case "test:e2e":
            await testE2e(opts);
            break;
        case "test:arch":
            await testArch(opts);
            break;
        case "test:authoring-compat":
            await testAuthoringCompat(opts);
            break;
        case "test:authoring-ui":
            await testAuthoringUi(opts);
            break;
        case "coverage":
            await coverage(opts);
            break;
        case "publish":
            await publish(opts);
            break;
        case "verify":
            await verify(opts);
            break;
        case "all":
            await all(opts);
            break;
    }
}

if (import.meta.main) {
    try {
        await main();
    } catch (err) {
        console.error(err instanceof Error ? err.message : err);
        process.exit(1);
    }
}
