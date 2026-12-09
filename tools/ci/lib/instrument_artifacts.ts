import cohort from "../../instruments/cohort.json" with { type: "json" };
import {
    instrumentProperties,
    type InstrumentSelection,
    instrumentSelection,
} from "./instrument_selection.ts";
import { makeTempDir, readTextFile } from "./fs.ts";
import * as fs from "node:fs/promises";
import { publishDir } from "./paths.ts";
import { resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { runCapture } from "./run.ts";

export type ArtifactOptions = {
    root: string;
    rid: string;
    configuration: string;
};
export const archiveName = cohort.tapPackage.name;
const baseNames = new Set([
    "InstrumentComponents",
    "InstrumentComponents.OpenTap",
    "InstrumentComponents.Visa",
    "InstrumentComponents.OpenTap.Visa",
]);

export function consumerOutputs(
    opts: ArtifactOptions,
): { name: string; path: string }[] {
    const out = publishDir(opts.rid, opts.root);
    return [
        { name: "main", path: out },
        { name: "authoring", path: `${out}/authoring` },
        ...["host", "worker", "validate"].map((name) => ({
            name,
            path: `${out}/tooling/${name}`,
        })),
    ];
}

export async function sha256(bytes: Uint8Array): Promise<string> {
    const digest = new Uint8Array(
        await crypto.subtle.digest("SHA-256", new Uint8Array(bytes).buffer),
    );
    return Array.from(digest, (value) => value.toString(16).padStart(2, "0"))
        .join("");
}

/** Inspect shipped files, including nested output directories, without loading plugins. */
export async function assertNoRuntimeLeak(
    directory: string,
    names: Set<string>,
): Promise<void> {
    for (const entry of await fs.readdir(directory, { withFileTypes: true })) {
        const path = `${directory}/${entry.name}`;
        if (entry.isDirectory()) await assertNoRuntimeLeak(path, names);
        else if (entry.isFile()) {
            if (
                entry.name.endsWith(".dll") &&
                names.has(entry.name.slice(0, -4))
            ) {
                throw new Error(`Loose instrument payload leaked into ${path}`);
            }
            if (entry.name.endsWith(".deps.json")) {
                const graph = JSON.parse(await readTextFile(path));
                for (const library of Object.keys(graph.libraries ?? {})) {
                    if (names.has(library.split("/")[0])) {
                        throw new Error(
                            `Instrument dependency leaked into ${path}: ${library}`,
                        );
                    }
                }
            }
        }
    }
}

export async function verifyPublishedRelease(
    opts: ArtifactOptions,
    selection?: InstrumentSelection,
): Promise<void> {
    const selected = selection ?? await instrumentSelection();
    for (const output of consumerOutputs(opts)) {
        const hash = await sha256(
            await fs.readFile(
                `${output.path}/PublishedArtifacts/${selected.name}`,
            ),
        );
        if (hash !== selected.sha256) {
            throw new Error(`${output.name}: published release hash mismatch`);
        }
        await assertNoRuntimeLeak(output.path, baseNames);
        console.log(
            `verify library release: ${output.name} exact archive and runtime isolation passed`,
        );
    }
}

/** Exercise the real provisioning target; invalid explicit inputs must fail before compilation/download. */
export async function verifyReleaseProvisioning(
    opts: ArtifactOptions,
    selection?: InstrumentSelection,
): Promise<void> {
    const selected = selection ?? await instrumentSelection();
    const selectionProperties = [
        ...instrumentProperties(selected),
        `-p:InstrumentComponentsVersion=[${selected.version}]`,
    ];
    const temporary = await makeTempDir({ prefix: "ht-release-input-" });
    try {
        const evaluated = await runCapture([
            "dotnet",
            "msbuild",
            "src/HardwareTest.OpenTap.Host/HardwareTest.OpenTap.Host.csproj",
            `-p:Configuration=${opts.configuration}`,
            `-p:RuntimeIdentifier=${opts.rid}`,
            "-getProperty:InstrumentComponentsReleaseArchive,_InstrumentComponentsCache",
            ...selectionProperties,
        ], { cwd: opts.root });
        if (evaluated.code !== 0) {
            throw new Error(evaluated.stderr || evaluated.stdout);
        }
        const properties = JSON.parse(evaluated.stdout).Properties;
        const projectRoot = resolve(opts.root, "src/HardwareTest.OpenTap.Host");
        const supplied = resolve(
            projectRoot,
            properties.InstrumentComponentsReleaseArchive,
        );
        const cached = resolve(
            projectRoot,
            properties._InstrumentComponentsCache,
            selected.name,
        );
        let cachedBefore: Uint8Array | undefined;
        try {
            cachedBefore = await fs.readFile(cached);
        } catch (error) {
            if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw error;
        }
        const genuine = await fs.readFile(supplied);
        const valid = `${temporary}/valid.TapPackage`;
        const tampered = `${temporary}/tampered.TapPackage`;
        await fs.writeFile(valid, genuine);
        // Buffer.slice() shares storage; tampering must leave the genuine bytes intact.
        const changed = Uint8Array.from(genuine);
        changed[0] ^= 1;
        await fs.writeFile(tampered, changed);
        for (
            const [path, expected, extra] of [
                [valid, null, []],
                [
                    `${temporary}/missing.TapPackage`,
                    "The supplied InstrumentComponents release archive does not exist",
                    [],
                ],
                [tampered, "InstrumentComponents release SHA256 mismatch", []],
                [
                    `${temporary}/empty-cache/${selected.name}`,
                    "The supplied InstrumentComponents release archive does not exist",
                    [`-p:_InstrumentComponentsCache=${temporary}/empty-cache`],
                ],
            ] as const
        ) {
            const result = await runCapture([
                "dotnet",
                "msbuild",
                "src/HardwareTest.OpenTap.Host/HardwareTest.OpenTap.Host.csproj",
                "-t:ProvisionPublishedInstrumentComponents",
                `-p:Configuration=${opts.configuration}`,
                `-p:RuntimeIdentifier=${opts.rid}`,
                ...selectionProperties.filter((property) =>
                    !property.startsWith(
                        "-p:InstrumentComponentsReleaseArchive=",
                    )
                ),
                `-p:InstrumentComponentsReleaseArchive=${path}`,
                ...extra,
            ], { cwd: opts.root });
            const message = `${result.stdout}\n${result.stderr}`;
            if (
                expected === null
                    ? result.code !== 0
                    : result.code === 0 || !message.includes(expected)
            ) {
                throw new Error(
                    `Unexpected provisioning result for ${path}: ${message}`,
                );
            }
        }
        const controls = await runCapture([
            "python",
            fileURLToPath(
                new URL("../instrument_archive_controls.py", import.meta.url),
            ),
            "--archive",
            valid,
            "--output",
            `${temporary}/structure-controls`,
        ], { cwd: opts.root });
        if (controls.code !== 0) {
            throw new Error(
                `Archive control creation failed: ${controls.stderr}`,
            );
        }
        const variants = JSON.parse(controls.stdout) as {
            name: string;
            file: string;
            sha256: string;
            pythonRejected: boolean;
        }[];
        if (variants.length !== 7) {
            throw new Error("Incomplete portable archive negative controls.");
        }
        for (const variant of variants) {
            if (!variant.pythonRejected) {
                throw new Error(`Python accepted ${variant.name}`);
            }
            const result = await runCapture([
                "dotnet",
                "msbuild",
                "src/HardwareTest.OpenTap.Host/HardwareTest.OpenTap.Host.csproj",
                "-t:ProvisionPublishedInstrumentComponents",
                `-p:Configuration=${opts.configuration}`,
                `-p:RuntimeIdentifier=${opts.rid}`,
                ...selectionProperties.filter((property) =>
                    !property.startsWith(
                        "-p:InstrumentComponentsReleaseArchive=",
                    ) &&
                    !property.startsWith(
                        "-p:ApprovedInstrumentComponentsArchiveSha256=",
                    ) &&
                    !property.startsWith(
                        "-p:ApprovedInstrumentComponentsBundleVersion=",
                    )
                ),
                `-p:InstrumentComponentsReleaseArchive=${variant.file}`,
                `-p:ApprovedInstrumentComponentsArchiveSha256=${variant.sha256}`,
                `-p:ApprovedInstrumentComponentsBundleVersion=${selected.version}`,
            ], { cwd: opts.root });
            const diagnostic = `${result.stdout}\n${result.stderr}`;
            if (
                result.code === 0 || !/ZIP|ordinary files/i.test(diagnostic) ||
                /release SHA256 mismatch/i.test(diagnostic)
            ) {
                throw new Error(
                    `Production MSBuild archive parser did not refuse ${variant.name}: ${diagnostic}`,
                );
            }
        }
        if (
            await sha256(await fs.readFile(valid)) !== selected.sha256 ||
            await sha256(await fs.readFile(supplied)) !== selected.sha256 ||
            (cachedBefore !== undefined &&
                await sha256(await fs.readFile(cached)) !==
                    await sha256(cachedBefore)) ||
            await sha256(await fs.readFile(tampered)) !== await sha256(changed)
        ) {
            throw new Error(
                "Provisioning changed its supplied or cached input bytes",
            );
        }
        console.log(
            "verify release provisioning: genuine, missing and tampered explicit archives passed",
        );
    } finally {
        await fs.rm(temporary, { recursive: true });
    }
}
