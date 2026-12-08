import * as fs from "node:fs/promises";
import { basename, dirname, join, resolve } from "node:path";
import { parseArgs } from "node:util";
import { verifyPublishedRelease } from "./lib/instrument_artifacts.ts";
import { publishDir, repoRoot } from "./lib/paths.ts";
import { publishApplications } from "./lib/publish.ts";
import { defaultRid } from "./lib/rid.ts";
import { run, runCapture } from "./lib/run.ts";
import {
    archiveName,
    hashFile,
    packNativePayload,
    readBuildIdentity,
    releaseSdkIds,
    stageSample,
    tarExecutable,
} from "./release.ts";

type Inputs = {
    "nuget-config"?: string;
    "instrument-archive"?: string;
    "instrument-sha256"?: string;
    "instrument-source"?: string;
    "instrument-version"?: string;
    commit?: string;
    repository?: string;
};

const usage =
    `Build and deploy HardwareTest from approved source and dependencies

  node tools/ci/source-deployment.ts build <new-kit> --commit <40-character SHA>
    --nuget-config <file> --instrument-archive <file> [--repository <owner/name>]
    --instrument-version <version> --instrument-sha256 <approved digest> --instrument-source <upstream source reference>
  node tools/ci/source-deployment.ts starter <new-test-set>
  node tools/ci/source-deployment.ts station <kit> <recipe.json> <new-output>
    [--nuget-config <file> --build-project <project.csproj> ...]
`;

function nativeRid(): "win-x64" | "linux-x64" {
    const rid = defaultRid();
    if (rid !== "win-x64" && rid !== "linux-x64") {
        throw new Error(
            "Source deployment requires a native Linux or Windows x64 host.",
        );
    }
    return rid;
}

async function newDirectory(path: string): Promise<void> {
    await fs.mkdir(dirname(path), { recursive: true });
    await fs.mkdir(path);
}

async function requireAbsent(path: string): Promise<void> {
    const status = await fs.lstat(path).catch(
        (error: NodeJS.ErrnoException) => {
            if (error.code !== "ENOENT") throw error;
            return undefined;
        },
    );
    if (status) throw new Error(`Choose a new output directory: ${path}`);
}

async function temporaryBeside(
    path: string,
    action: (stage: string) => Promise<void>,
): Promise<void> {
    await fs.mkdir(dirname(path), { recursive: true });
    const stage = await fs.mkdtemp(
        join(dirname(path), ".hardwaretest-source-"),
    );
    try {
        await action(stage);
    } finally {
        await fs.rm(stage, { recursive: true, force: true });
    }
}

async function regularFile(
    path: string | undefined,
    option: string,
): Promise<string> {
    if (!path) {
        throw new Error(`Supply ${option} pointing to an approved local file.`);
    }
    const file = resolve(path);
    const status = await fs.stat(file).catch((error: NodeJS.ErrnoException) => {
        if (error.code !== "ENOENT") throw error;
        return undefined;
    });
    if (!status?.isFile()) {
        throw new Error(`${option} does not name a file: ${file}`);
    }
    return file;
}

function restoreOptions(config: string, packages: string) {
    return {
        properties: [
            `-p:RestoreConfigFile=${config}`,
            `-p:RestorePackagesPath=${packages}`,
            "-p:RestoreLockedMode=true",
            "-p:InstrumentComponentsSourceRoot=",
            "-p:RestoreSources=",
            "-p:RestoreAdditionalProjectSources=",
            "-p:RestoreFallbackFolders=",
            "-p:RestoreAdditionalProjectFallbackFolders=",
            "-p:DisableImplicitNuGetFallbackFolder=true",
            "-p:NuGetAudit=false",
        ],
        env: {
            NUGET_PACKAGES: packages,
            NUGET_FALLBACK_PACKAGES: "",
            NUGET_HTTP_CACHE_PATH: join(dirname(packages), "http-cache"),
            DOTNET_CLI_TELEMETRY_OPTOUT: "1",
            DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE: "true",
        },
    };
}

async function restoredPackages(
    cache: string,
): Promise<{ file: string; sha256: string }[]> {
    const entries = await fs.readdir(cache, {
        recursive: true,
        withFileTypes: true,
    });
    const archives = entries.filter((entry) =>
        entry.isFile() && entry.name.endsWith(".nupkg")
    )
        .map((entry) => join(entry.parentPath, entry.name)).sort();
    const inventory = [];
    for (const archive of archives) {
        inventory.push({
            file: basename(archive),
            sha256: await hashFile(archive),
        });
    }
    return inventory;
}

async function gitValue(root: string, args: string[]): Promise<string> {
    const result = await runCapture(["git", ...args], { cwd: root });
    if (result.code !== 0) {
        throw new Error(
            result.stderr.trim() ||
                "The pinned commit is missing from this checkout.",
        );
    }
    return result.stdout.trim();
}

async function build(kit: string, options: Inputs): Promise<void> {
    const rid = nativeRid();
    const checkout = repoRoot();
    const commit = options.commit ?? "";
    const repository = options.repository ??
        "josh-hemphill/dotnet-avalonia-hardwaretest-template";
    if (!/^[a-f0-9]{40}$/.test(commit)) {
        throw new Error("Supply the full approved Git commit using --commit.");
    }
    const sourceDate = await gitValue(checkout, [
        "show",
        "-s",
        "--format=%cI",
        commit,
    ]);
    const config = await regularFile(options["nuget-config"], "--nuget-config");
    const nugetConfigSha256 = await hashFile(config);
    const instrument = await regularFile(
        options["instrument-archive"],
        "--instrument-archive",
    );
    const expectedHash = options["instrument-sha256"]?.toLowerCase();
    const instrumentSource = options["instrument-source"];
    const instrumentVersion = options["instrument-version"];
    if (
        !instrumentVersion ||
        !/^[0-9]+\.[0-9]+\.[0-9]+-(?:alpha|beta|rc)\.[0-9]+$/.test(
            instrumentVersion,
        ) || !expectedHash || !instrumentSource?.trim()
    ) {
        throw new Error(
            "Supply one approved instrument archive, version, SHA-256 and source identity.",
        );
    }
    if (
        (expectedHash || instrumentSource) &&
        (!expectedHash || !/^[a-f0-9]{64}$/.test(expectedHash) ||
            !instrumentSource?.trim())
    ) {
        throw new Error(
            "A rebuilt instrument archive requires both --instrument-sha256 and --instrument-source.",
        );
    }
    await requireAbsent(kit);
    await temporaryBeside(kit, async (stage) => {
        const candidate = join(stage, "kit");
        await fs.mkdir(candidate);
        const root = join(stage, "checkout");
        await fs.mkdir(root);
        const tree = join(stage, "checkout.tar");
        await run([
            "git",
            "archive",
            "--format=tar",
            `--output=${tree}`,
            commit,
        ], {
            cwd: checkout,
        });
        await run([tarExecutable(rid), "-xf", tree, "-C", root]);
        await fs.unlink(tree);
        const archiveInput = join(stage, "instrument.TapPackage");
        await fs.copyFile(instrument, archiveInput);
        const instrumentSha256 = await hashFile(archiveInput);
        if (expectedHash && instrumentSha256 !== expectedHash) {
            throw new Error(
                "Rebuilt instrument archive SHA-256 differs from the approved digest.",
            );
        }
        const packages = join(stage, "packages");
        const { properties, env } = restoreOptions(config, packages);
        const sdk = await runCapture(["dotnet", "--version"], {
            cwd: root,
            env,
        });
        if (sdk.code !== 0) {
            throw new Error(
                `Install the .NET SDK specified by the pinned checkout's global.json. ${sdk.stderr.trim()}`,
            );
        }
        const publish = publishDir(rid, root);
        const sourceProperties = [
            ...properties,
            `-p:SourceRevisionId=${commit.slice(0, 7)}`,
            `-p:SourceRevisionDate=${sourceDate}`,
        ];
        await publishApplications(root, rid, "Release", publish, [
            ...sourceProperties,
            `-p:InstrumentComponentsReleaseArchive=${archiveInput}`,
            `-p:ApprovedInstrumentComponentsArchiveSha256=${expectedHash}`,
            `-p:ApprovedInstrumentComponentsBundleVersion=${instrumentVersion}`,
        ], env);
        await verifyPublishedRelease(
            { root, rid, configuration: "Release" },
            {
                name:
                    `InstrumentComponents.OpenTap.${instrumentVersion}.TapPackage`,
                version: instrumentVersion,
                sha256: expectedHash,
                archive: archiveInput,
                nugetConfig: config,
                candidate: true,
            },
        );
        const identity = await readBuildIdentity(
            root,
            publish,
            rid,
            commit,
            repository,
        );
        for (const id of releaseSdkIds) {
            await run([
                "dotnet",
                "pack",
                `src/${id}`,
                "-c",
                "Release",
                "--no-restore",
                `-p:RuntimeIdentifier=${rid}`,
                `-p:PackageVersion=${identity.tag.slice(1)}`,
                "-o",
                join(candidate, "sdk"),
                ...sourceProperties,
            ], { cwd: root, env });
        }
        if (await hashFile(config) !== nugetConfigSha256) {
            throw new Error("NuGet configuration changed during the build.");
        }
        const provenance = {
            commit,
            repository,
            rid,
            sdk: sdk.stdout.trim(),
            nugetConfigSha256,
            nugetPackages: await restoredPackages(packages),
            sdkPackages: await restoredPackages(join(candidate, "sdk")),
            instrument: {
                version: instrumentVersion,
                sha256: instrumentSha256,
                source: instrumentSource ??
                    "Pinned InstrumentComponents release",
            },
        };
        const record = JSON.stringify(provenance, null, 2) + "\n";
        await fs.writeFile(join(publish, "source-build.json"), record);
        const file = archiveName(identity.tag, rid);
        const archive = join(candidate, file);
        await packNativePayload(
            root,
            publish,
            rid,
            identity,
            archive,
            packages,
        );
        await fs.writeFile(
            join(candidate, "hardwaretest-release.json"),
            JSON.stringify(
                {
                    ...identity,
                    assets: [{ rid, file, sha256: await hashFile(archive) }],
                },
                null,
                2,
            ) + "\n",
        );
        await fs.writeFile(join(candidate, "source-build.json"), record);
        await fs.rename(
            join(publish, "tooling", "deploy"),
            join(candidate, "deploy"),
        );
        await requireAbsent(kit);
        await fs.rename(candidate, kit);
    });
    console.log(`Source kit ready in ${kit}`);
}

async function starter(destination: string): Promise<void> {
    const root = repoRoot();
    await newDirectory(destination);
    // The release starter also has a workflow that downloads the public archives.
    await fs.cp(join(root, "starters", "test-set"), destination, {
        recursive: true,
        filter: (source) => basename(source) !== ".github",
    });
    await fs.copyFile(join(root, "LICENSE"), join(destination, "LICENSE"));
    await fs.copyFile(
        join(root, "global.json"),
        join(destination, "global.json"),
    );
    await stageSample(root, join(destination, "workspace"));
    console.log(`Starter workspace and recipe ready in ${destination}`);
}

async function station(
    kit: string,
    recipe: string,
    directory: string,
    config: string | undefined,
    projects: string[],
): Promise<void> {
    await requireAbsent(directory);
    const deploy = join(
        kit,
        "deploy",
        nativeRid() === "win-x64"
            ? "HardwareTest.Deploy.exe"
            : "HardwareTest.Deploy",
    );
    const pin = await regularFile(
        join(kit, "hardwaretest-release.json"),
        "kit release lock",
    );
    await regularFile(deploy, "kit tool");
    await regularFile(recipe, "station recipe");
    const projectPaths = await Promise.all(
        projects.map((project) => regularFile(project, "--build-project")),
    );
    const settings = projectPaths.length > 0 || config
        ? await regularFile(config, "--nuget-config")
        : undefined;
    await temporaryBeside(directory, async (stage) => {
        const packages = join(stage, "packages");
        if (settings) {
            const { properties, env } = restoreOptions(settings, packages);
            for (const project of projectPaths) {
                await run([
                    "dotnet",
                    "build",
                    basename(project),
                    "-c",
                    "Release",
                    "-r",
                    nativeRid(),
                    ...properties,
                ], { cwd: dirname(project), env });
            }
        }
        await newDirectory(directory);
        const payload = join(directory, "payload");
        const installed = join(directory, "station");
        const env = settings ? { NUGET_PACKAGES: packages } : undefined;
        await run(
            [deploy, "assemble", recipe, payload, "--release-lock", pin],
            {
                env,
            },
        );
        await run([deploy, "install", payload, installed]);
        await run([deploy, "verify", installed]);
        const stationRecipe = JSON.parse(await fs.readFile(recipe, "utf8"));
        if (stationRecipe.smoke) {
            await run([
                deploy,
                "smoke",
                installed,
                join(directory, "evidence"),
            ]);
        }
        console.log(`Station ready in ${installed}`);
    });
}

if (import.meta.main) {
    try {
        const [command, ...args] = process.argv.slice(2);
        const common = { "nuget-config": { type: "string" } } as const;
        if (command === "build") {
            const { positionals, values } = parseArgs({
                args,
                allowPositionals: true,
                options: {
                    ...common,
                    commit: { type: "string" },
                    repository: { type: "string" },
                    "instrument-archive": { type: "string" },
                    "instrument-sha256": { type: "string" },
                    "instrument-source": { type: "string" },
                    "instrument-version": { type: "string" },
                },
            });
            if (positionals.length !== 1) throw new Error(usage);
            await build(resolve(positionals[0]), values);
        } else if (
            command === "starter" && args.length === 1 &&
            !args[0].startsWith("--")
        ) {
            await starter(resolve(args[0]));
        } else if (command === "station") {
            const { positionals, values } = parseArgs({
                args,
                allowPositionals: true,
                options: {
                    ...common,
                    "build-project": { type: "string", multiple: true },
                },
            });
            if (positionals.length !== 3) throw new Error(usage);
            const [kit, recipe, directory] = positionals.map((path) =>
                resolve(path)
            );
            await station(
                kit,
                recipe,
                directory,
                values["nuget-config"],
                values["build-project"] ?? [],
            );
        } else if (command === "--help" || !command) {
            console.log(usage);
        } else {
            throw new Error(usage);
        }
    } catch (error) {
        console.error(error instanceof Error ? error.message : error);
        process.exitCode = 1;
    }
}
