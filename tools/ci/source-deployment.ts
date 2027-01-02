import { type ScenarioApproval, verifyScenarioSmoke } from "./release-native-gpib.ts";
import * as fs from "node:fs/promises";
import { basename, dirname, isAbsolute, join, relative, resolve, sep } from "node:path";
import { advancedProductAssemblies, productNamePattern, productPinFile, reservedProductName, scaffoldPinnedProduct, validProductNamespace } from "./advanced-test-set.ts";
import { commitPattern, exportLocalSource, localGitValue } from "./lib/local-source.ts";
import { parseArgs } from "node:util";
import { verifyPublishedRelease } from "./lib/instrument_artifacts.ts";
import { publishDir, repoRoot } from "./lib/paths.ts";
import { publishApplications } from "./lib/publish.ts";
import { refreshProductLocks } from "./lib/product-locks.ts";
import { defaultRid } from "./lib/rid.ts";
import { run, runCapture } from "./lib/run.ts";
import {
    archiveName,
    hashFile,
    packNativePayload,
    publishReportWorkers,
    readBuildIdentity,
    releaseSdkIds,
    stageSample,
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
  node tools/ci/source-deployment.ts product init <ProductName> <new-product-directory> [--namespace <Company.Product>]
  node tools/ci/source-deployment.ts product <product-directory> [--action build|test|refresh-locks]
    [--hardwaretest-source <local-checkout>]
    --nuget-config <file> --instrument-archive <file> --instrument-version <version>
    --instrument-sha256 <approved digest> --instrument-source <upstream source reference>
  node tools/ci/source-deployment.ts station <kit> <recipe.json> <new-output>
    [--product-build | --nuget-config <file> --build-project <project.csproj> ...]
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
        await fs.rm(stage, { recursive: true, force: true, maxRetries: 5 });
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
            // MSBuild nodes can keep restored task DLLs open after the CLI exits on Windows.
            "--disable-build-servers",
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

const instrumentVersionPattern = /^[0-9]+\.[0-9]+\.[0-9]+-(?:alpha|beta|rc)\.[0-9]+$/;
const sha256Pattern = /^[a-f0-9]{64}$/;

async function readInstrument(options: Inputs) {
    const archive = await regularFile(options["instrument-archive"], "--instrument-archive");
    const version = options["instrument-version"] ?? "";
    const sha256 = options["instrument-sha256"]?.toLowerCase() ?? "";
    const source = options["instrument-source"]?.trim() ?? "";
    if (!instrumentVersionPattern.test(version) || !sha256Pattern.test(sha256) || !source) {
        throw new Error("Supply an approved instrument archive, version, SHA-256 and source identity.");
    }
    return { archive, version, sha256, source };
}

type InstrumentPin = Omit<Awaited<ReturnType<typeof readInstrument>>, "archive">;

async function stageInstrument(instrument: Awaited<ReturnType<typeof readInstrument>>, stage: string) {
    const archive = join(stage, "instrument.TapPackage");
    await fs.copyFile(instrument.archive, archive);
    if (await hashFile(archive) !== instrument.sha256) {
        throw new Error("Instrument archive SHA-256 differs from the approved digest.");
    }
    return [
        `-p:InstrumentComponentsReleaseArchive=${archive}`,
        `-p:ApprovedInstrumentComponentsArchiveSha256=${instrument.sha256}`,
        `-p:ApprovedInstrumentComponentsBundleVersion=${instrument.version}`,
    ];
}

async function build(kit: string, options: Inputs): Promise<void> {
    const rid = nativeRid();
    const checkout = repoRoot();
    const commit = options.commit ?? "";
    const repository = options.repository ?? "josh-hemphill/dotnet-avalonia-hardwaretest-template";
    if (!commitPattern.test(commit)) throw new Error("Supply the full approved Git commit using --commit.");
    const sourceDate = await localGitValue(checkout, ["show", "-s", "--format=%cI", commit]);
    const config = await regularFile(options["nuget-config"], "--nuget-config");
    const nugetConfigSha256 = await hashFile(config);
    const instrument = await readInstrument(options);
    await requireAbsent(kit);
    await temporaryBeside(kit, async (stage) => {
        const candidate = join(stage, "kit");
        await fs.mkdir(candidate);
        const root = await exportLocalSource(checkout, commit, stage);
        const instrumentProperties = await stageInstrument(instrument, stage);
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
            ...instrumentProperties,
        ], env);
        await verifyPublishedRelease(
            { root, rid, configuration: "Release" },
            {
                name:
                    `InstrumentComponents.OpenTap.${instrument.version}.TapPackage`,
                version: instrument.version,
                sha256: instrument.sha256,
                archive: join(stage, "instrument.TapPackage"),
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
        const reportWorkers = await publishReportWorkers(root, join(stage, "report-worker-package"), sourceProperties, env);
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
                ...(id === "HardwareTest.Reporting.Pdf" ? [reportWorkers] : []),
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
                version: instrument.version,
                sha256: instrument.sha256,
                source: instrument.source,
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

type ProductPin = { schemaVersion: 1 | 2; product: string; commit: string; namespace?: string };
type ProductAction = "build" | "test" | "refresh-locks";
type ProductRecipe = {
    schemaVersion: 1 | 2;
    programId?: string;
    programs?: { id: string }[];
    productPlugin?: { directory: string; assembly: string };
    pluginFiles: { source: string; destination: string; rid?: string }[];
};
type ProductBuild = ProductPin & {
    rid: string;
    sdk: string;
    instrument: InstrumentPin;
    nugetConfigSha256: string;
    nugetPackages: { file: string; sha256: string }[];
    pluginFiles: { source: string; destination: string; sha256: string }[];
};

async function readJson<T>(file: string): Promise<T> {
    return JSON.parse(await fs.readFile(file, "utf8"));
}

async function readStationDocument<T>(file: string, kind: "recipe" | "receipt"): Promise<T> {
    const maximumBytes = 4 * 1024 * 1024;
    const input = await fs.open(file, "r");
    try {
        const { size } = await input.stat();
        if (size > maximumBytes) throw new Error(`Station ${kind} exceeds 4 MiB.`);
        const bytes = Buffer.alloc(size + 1);
        let offset = 0;
        while (offset < bytes.length) {
            const { bytesRead } = await input.read(bytes, offset, bytes.length - offset);
            if (!bytesRead) break;
            offset += bytesRead;
        }
        if (offset !== size) throw new Error(`Station ${kind} changed while reading.`);
        const document = JSON.parse(bytes.toString("utf8", 0, size).replace(/^\uFEFF/, ""));
        if (document?.schemaVersion !== 1 && document?.schemaVersion !== 2) {
            throw new Error(`Unsupported station ${kind} schema.`);
        }
        if (document.schemaVersion === 2 && (!Array.isArray(document.programs) ||
            document.programs.length < 1 || document.programs.length > 4096)) {
            throw new Error("A version 2 station needs 1 to 4096 programs.");
        }
        return document as T;
    } finally {
        await input.close();
    }
}

async function readProductPin(product: string): Promise<ProductPin> {
    const pin = await readJson<ProductPin>(join(product, productPinFile));
    const identity = pin?.schemaVersion === 1 ? pin.namespace === undefined
        : pin?.schemaVersion === 2 && typeof pin.namespace === "string" && validProductNamespace(pin.namespace);
    if (!identity || typeof pin.product !== "string" ||
        !productNamePattern.test(pin.product) || reservedProductName.test(pin.product) ||
        typeof pin.commit !== "string" || !commitPattern.test(pin.commit)) {
        throw new Error(`Invalid product source pin: ${join(product, productPinFile)}`);
    }
    return pin;
}

const productReceipt = (root: string, rid: string) => join(root, "artifacts", `hardwaretest-product-${rid}.json`);

export async function productPluginFiles(recipePath: string, pin: ProductPin, rid: string) {
    const recipe = await readStationDocument<ProductRecipe>(recipePath, "recipe");
    // v1 names the program after the product. v2 identifies the shared
    // product by its pinned Plugin and hashes, independent of program IDs.
    const multi = recipe.schemaVersion === 2;
    const matches = multi
        ? !["programId", "programDirectory", "workspace", "authoringHome", "programAssets", "workspacePackages", "workspacePackageLocks", "smoke"]
            .some(key => key in recipe) && Array.isArray(recipe.programs) && recipe.programs.length > 0
        : recipe.schemaVersion === 1 && !("programs" in recipe) && recipe.programId === pin.product.toLowerCase();
    if (!matches || !Array.isArray(recipe.pluginFiles)) {
        throw new Error("Product station recipe must describe the pinned product and its Plugin files.");
    }
    const files = recipe.pluginFiles.filter(file => !file.rid || file.rid === rid)
        .sort((a, b) => a.destination.localeCompare(b.destination, "en"));
    if (files.length === 0) throw new Error(`Product station recipe has no Plugin files for ${rid}.`);
    const folder = await fs.realpath(dirname(recipePath));
    const assembly = advancedProductAssemblies(pin.product, pin.namespace).plugin;
    if ((multi || pin.schemaVersion === 2 || recipe.productPlugin) &&
        (recipe.productPlugin?.directory !== pin.product || recipe.productPlugin.assembly !== assembly)) {
        throw new Error("Product station recipe does not declare its pinned Plugin directory and assembly.");
    }
    const destinations = new Set<string>();
    const checked = [];
    for (const { source, destination } of files) {
        const segments = destination.split("/");
        const key = destination.toLowerCase();
        if (segments.length < 2 || segments[0] !== pin.product || destinations.has(key) || key === `${pin.product.toLowerCase()}/package.xml`
            || segments.some(segment => !/^[A-Za-z0-9._ -]+$/.test(segment) || segment !== segment.trim() || segment.endsWith(".")
                || reservedProductName.test(segment.split(".")[0]))) {
            throw new Error(`Expected a unique portable product plugin destination: ${destination}`);
        }
        destinations.add(key);
        const path = resolve(folder, source);
        const fromRoot = relative(folder, path);
        if (isAbsolute(source) || /[\\:\r\n]/.test(source) || source.split("/").some(segment => !segment || /[. ]$/.test(segment))
            || !fromRoot || fromRoot === ".." || fromRoot.startsWith(".." + sep) || isAbsolute(fromRoot)
            || relative(path, await fs.realpath(path)) !== "") {
            throw new Error(`Product plugin sources must be regular files inside the product: ${source}`);
        }
        const file = await regularFile(path, "product plugin file");
        const name = segments.at(-1)!.replace(/\.dll$/i, "");
        if (/^(?:OpenTap|HardwareTest|InstrumentComponents)/i.test(name) &&
            ![assembly, "InstrumentComponents.IO", "InstrumentComponents.Analysis"].some(allowed => allowed.toLowerCase() === name.toLowerCase())) {
            throw new Error(`Product plugin file conflicts with an application assembly: ${destination}`);
        }
        checked.push({ source, destination, sha256: await hashFile(file) });
    }
    if (!destinations.has(`${pin.product}/${assembly}.dll`.toLowerCase())) {
        throw new Error(`The product station recipe does not include ${assembly}.dll for ${rid}.`);
    }
    return checked;
}

async function buildProduct(product: string, checkout: string, options: Inputs, action: ProductAction): Promise<void> {
    const rid = nativeRid();
    const pin = await readProductPin(product);
    const artifacts = join(product, "artifacts");
    const receipt = productReceipt(product, rid);
    await fs.mkdir(artifacts, { recursive: true });
    // Serialize builds and prevent a failed rebuild from authorizing stale output.
    const lock = join(artifacts, ".hardwaretest-product-build.lock");
    try {
        await fs.mkdir(lock);
    } catch (error) {
        if ((error as NodeJS.ErrnoException).code === "EEXIST") {
            throw new Error(`A product build owns ${lock}. Remove it only after confirming the build has stopped.`);
        }
        throw error;
    }
    try {
        if (action !== "test") await fs.rm(receipt, { force: true });
        const config = await regularFile(options["nuget-config"], "--nuget-config");
        const nugetConfigSha256 = await hashFile(config);
        const instrument = await readInstrument(options);
        await temporaryBeside(receipt, async stage => {
            const source = await exportLocalSource(checkout, pin.commit, stage);
            const sourceDate = await localGitValue(checkout, ["show", "-s", "--format=%cI", pin.commit]);
            const approvedTAP = await stageInstrument(instrument, stage);
            const packages = join(stage, "packages");
            const { properties, env } = restoreOptions(config, packages);
            const sdk = await runCapture(["dotnet", "--version"], { cwd: product, env });
            if (sdk.code !== 0) throw new Error(`Install the product's pinned SDK. ${sdk.stderr.trim()}`);
            const graph = await fs.lstat(join(product, "dirs.proj")).catch((error: NodeJS.ErrnoException) => {
                if (error.code === "ENOENT") return undefined;
                throw error;
            });
            if (graph && !graph.isFile()) throw new Error("The product dirs.proj must be a regular file.");
            if (!graph && action !== "build") throw new Error("Add a product dirs.proj before running tests or refreshing locks.");
            const project = graph ? "dirs.proj" : join("Runner", pin.product + ".csproj");
            const sourceProperties = [
                ...approvedTAP,
                `-p:HardwareTestSourceRoot=${source}`,
                `-p:HardwareTestSourceRevision=${pin.commit.slice(0, 7)}`,
                `-p:HardwareTestSourceRevisionDate=${sourceDate}`,
            ];
            if (action === "refresh-locks") {
                const refreshed = await refreshProductLocks(product, source, async staged => {
                    await run([
                        "dotnet", "restore", project, "-p:Configuration=Release", `-p:RuntimeIdentifier=${rid}`,
                        ...properties.filter(property => property !== "-p:RestoreLockedMode=true"),
                        ...sourceProperties, "-p:HardwareTestRefreshProductLocks=true",
                    ], { cwd: staged, env: { ...env, GITHUB_SHA: "", RestoreLockedMode: "true" } });
                    if (await hashFile(config) !== nugetConfigSha256) throw new Error("NuGet configuration changed during restore.");
                }, async staged => {
                    await run([
                        "dotnet", "restore", project, "--force", "-p:Configuration=Release", `-p:RuntimeIdentifier=${rid}`,
                        ...properties, ...sourceProperties, "-p:RestoreForceEvaluate=false",
                    ], { cwd: staged, env: { ...env, GITHUB_SHA: "" } });
                    if (await hashFile(config) !== nugetConfigSha256) throw new Error("NuGet configuration changed during locked restore.");
                });
                console.log(refreshed.length ? `Refreshed product locks: ${refreshed.join(", ")}` : "Product locks already match the approved graph.");
                return;
            }
            await run([
                "dotnet", action, project, "-c", "Release", "-r", rid,
                ...properties, ...sourceProperties,
                ...(action === "build" ? ["-p:HardwareTestProductRelease=true"] : []),
            ], { cwd: product, env: { ...env, GITHUB_SHA: "" } });
            if (await hashFile(config) !== nugetConfigSha256) {
                throw new Error("NuGet configuration changed during the build.");
            }
            if (action === "test") return;
            const { version, sha256, source: instrumentSource } = instrument;
            const build: ProductBuild = {
                ...pin,
                rid,
                sdk: sdk.stdout.trim(),
                instrument: { version, sha256, source: instrumentSource },
                nugetConfigSha256,
                nugetPackages: await restoredPackages(packages),
                pluginFiles: await productPluginFiles(join(product, "station-deployment.json"), pin, rid),
            };
            const pending = join(stage, "product-build.json");
            await fs.writeFile(pending, JSON.stringify(build, null, 2) + "\n");
            await fs.rename(pending, receipt);
        });
    } catch (error) {
        if (action !== "test") await fs.rm(receipt, { force: true });
        throw error;
    } finally {
        await fs.rmdir(lock);
    }
    if (action === "build") console.log(`Product ready using HardwareTest ${pin.commit}. Build receipt: ${receipt}`);
}

async function requireMatchingBuild(recipe: string, kitLock: string, rid: string): Promise<ProductBuild> {
    const root = dirname(recipe);
    const pin = await readProductPin(root);
    const lock = join(root, "artifacts", ".hardwaretest-product-build.lock");
    await requireAbsent(lock);
    const receipt = await regularFile(productReceipt(root, rid), "successful product build receipt");
    const built = await readJson<ProductBuild>(receipt);
    if (built.schemaVersion !== pin.schemaVersion || built.product !== pin.product || built.commit !== pin.commit || built.namespace !== pin.namespace ||
        built.rid !== rid || !built.instrument || !instrumentVersionPattern.test(built.instrument.version) ||
        !sha256Pattern.test(built.instrument.sha256)) {
        throw new Error("Product build receipt does not match its source pin, RID or approved instrument archive. Rebuild the product.");
    }
    const kit = await readJson<{ commit: string; assets: { rid: string }[] }>(kitLock);
    if (kit.commit !== built.commit || !kit.assets?.some(asset => asset.rid === rid)) {
        throw new Error(`Native kit must match product HardwareTest commit ${built.commit} and RID ${rid}.`);
    }
    const pluginFiles = await productPluginFiles(recipe, pin, rid);
    if (!Array.isArray(built.pluginFiles) || pluginFiles.length !== built.pluginFiles.length ||
        pluginFiles.some((file, i) => file.source !== built.pluginFiles[i].source ||
            file.destination !== built.pluginFiles[i].destination || file.sha256 !== built.pluginFiles[i].sha256)) {
        throw new Error("Plugin files differ from the approved product build receipt. Rebuild the product.");
    }
    return built;
}

export async function station(
    kit: string,
    recipe: string,
    directory: string,
    config: string | undefined,
    projects: string[],
    productBuild = false,
    prepareSmoke?: (installed: string) => Promise<string>,
): Promise<void> {
    await requireAbsent(directory);
    const rid = nativeRid();
    const deploy = join(
        kit,
        "deploy",
        rid === "win-x64"
            ? "HardwareTest.Deploy.exe"
            : "HardwareTest.Deploy",
    );
    const pin = await regularFile(
        join(kit, "hardwaretest-release.json"),
        "kit release lock",
    );
    await regularFile(deploy, "kit tool");
    await regularFile(recipe, "station recipe");
    const external = await fs.lstat(join(dirname(recipe), productPinFile)).then(() => true, (error: NodeJS.ErrnoException) => {
        if (error.code !== "ENOENT") throw error;
        return false;
    });
    if ((productBuild || external) && (projects.length > 0 || config)) {
        throw new Error("Build the external product with the product command before using station --product-build.");
    }
    const built = productBuild || external ? await requireMatchingBuild(recipe, pin, rid) : undefined;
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
        const payload = join(directory, "payload");
        const installed = join(directory, "station");
        const env = settings ? { NUGET_PACKAGES: packages } : undefined;
        if (built) {
            const staged = join(stage, "payload");
            await run([deploy, "assemble", recipe, staged, "--release-lock", pin], { env });
            const stagedRelease = await readJson<{ commit: string; rid: string }>(join(staged, "app", "release.json"));
            if (stagedRelease.commit !== built.commit || stagedRelease.rid !== rid) {
                throw new Error("Staged native kit commit or RID differs from the approved product build.");
            }
            const stagedReceipt = await readStationDocument<{ files: { path: string; sha256: string }[] }>(
                join(staged, "station-receipt.json"), "receipt",
            );
            const hashes = new Map(stagedReceipt.files.filter(file => file.path.startsWith("seed/plugins/"))
                .map(file => [file.path, file.sha256]));
            if (hashes.size !== built.pluginFiles.length ||
                built.pluginFiles.some(file => hashes.get("seed/plugins/" + file.destination) !== file.sha256)) {
                throw new Error("Staged Plugin files differ from the approved product build receipt.");
            }
            const name = `InstrumentComponents.OpenTap.${built.instrument.version}.TapPackage`;
            const bundled = join(staged, "app", "PublishedArtifacts", name);
            const sha256 = await hashFile(bundled).catch((error: NodeJS.ErrnoException) => {
                if (error.code !== "ENOENT") throw error;
                return undefined;
            });
            if (sha256 !== built.instrument.sha256) {
                throw new Error(`Native kit does not carry the product's approved Instrument Components archive: ${name} (SHA-256 ${built.instrument.sha256}).`);
            }
            await newDirectory(directory);
            await fs.rename(staged, payload);
        } else {
            await newDirectory(directory);
            await run([deploy, "assemble", recipe, payload, "--release-lock", pin], { env });
        }
        await run([deploy, "install", payload, installed]);
        await run([deploy, "verify", installed]);
        // The source may have changed since assembly. Use the same installation we just verified.
        const receipt = await readStationDocument<
            { schemaVersion: 1; smoke?: unknown } |
            { schemaVersion: 2; programs: { id: string; simulation?: ScenarioApproval }[] }
        >(join(installed, "station-receipt.json"), "receipt");
        if (receipt.schemaVersion === 2 || receipt.smoke) {
            await run([
                deploy,
                "smoke",
                prepareSmoke ? await prepareSmoke(installed) : installed,
                join(directory, "evidence"),
            ]);
        }
        if (receipt.schemaVersion === 2 && receipt.programs.some(program => program.simulation)) {
            const approvals = receipt.programs.map(({ id, simulation }) => {
                if (!simulation || simulation.programId !== id) throw new Error(`Missing native GPIB approval for ${id}.`);
                return simulation;
            });
            await verifyScenarioSmoke(join(directory, "evidence"), approvals);
        }
        console.log(`Station ready in ${installed}`);
    });
}

if (import.meta.main) {
    try {
        const [command, ...args] = process.argv.slice(2);
        const common = { "nuget-config": { type: "string" } } as const;
        if (command === "product" && args[0] === "init") {
            const { positionals, values } = parseArgs({
                args: args.slice(1), allowPositionals: true,
                options: { namespace: { type: "string" } },
            });
            if (positionals.length !== 2) throw new Error(usage);
            console.log(await scaffoldPinnedProduct(repoRoot(), positionals[0], resolve(positionals[1]), values.namespace));
        } else if (command === "build" || command === "product") {
            const { positionals, values } = parseArgs({
                args,
                allowPositionals: true,
                options: {
                    ...common,
                    action: { type: "string" },
                    commit: { type: "string" },
                    repository: { type: "string" },
                    "hardwaretest-source": { type: "string" },
                    "instrument-archive": { type: "string" },
                    "instrument-sha256": { type: "string" },
                    "instrument-source": { type: "string" },
                    "instrument-version": { type: "string" },
                },
            });
            if (positionals.length !== 1) throw new Error(usage);
            if (command === "product") {
                if (values.commit || values.repository) throw new Error("The external product records its source commit in hardwaretest-source.json.");
                const action = values.action ?? "build";
                if (action !== "build" && action !== "test" && action !== "refresh-locks") throw new Error(usage);
                await buildProduct(resolve(positionals[0]), resolve(values["hardwaretest-source"] ?? repoRoot()), values, action);
            } else {
                if (values["hardwaretest-source"] || values.action) throw new Error("Use the approved HardwareTest checkout to run build.");
                await build(resolve(positionals[0]), values);
            }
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
                    "product-build": { type: "boolean" },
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
                values["product-build"],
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
