import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { createHash } from "node:crypto";
import {
    mkdir,
    mkdtemp,
    readdir,
    readFile,
    rm,
    writeFile,
} from "node:fs/promises";
import test from "node:test";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import published from "../instruments/cohort.json" with { type: "json" };
import { stagePublishedNotices } from "./release-notices.ts";
import {
    archiveName,
    combineInstrumentReceipts,
    combineManifests,
    parseReleaseTag,
    publishNativeDirectory,
    releaseRids,
    releaseSdkIds,
} from "./release.ts";

test("validates release tags and uses native archive formats", () => {
    assert.equal(parseReleaseTag("v0.1.0-preview.1"), "0.1.0");
    assert.equal(
        archiveName("v0.1.0", "win-x64"),
        "hardwaretest-v0.1.0-win-x64.zip",
    );
    assert.equal(
        archiveName("v0.1.0", "linux-x64"),
        "hardwaretest-v0.1.0-linux-x64.tar.gz",
    );
    for (
        const tag of ["v00.1.0", "v0.1.0-preview.01", "v0.1.0\n", "v0.1.0/next"]
    ) {
        assert.throws(() => parseReleaseTag(tag), /Use vMAJOR/);
    }
});

test("combines only a complete pair for the exact tag, inventory, and commit", () => {
    const commit = "a".repeat(40);
    const tag = "v0.1.0-preview.1";
    const repository = "owner/repo";
    const manifests = releaseRids.map((rid) => ({
        tag,
        commit,
        repository,
        appVersion: "0.1.0+aaaaaaa",
        asset: { rid, file: archiveName(tag, rid), sha256: "b".repeat(64) },
    }));
    assert.equal(
        combineManifests(manifests, tag, commit, repository).assets.length,
        2,
    );
    assert.throws(
        () => combineManifests(manifests.slice(1), tag, commit, repository),
        /complete release/,
    );
    assert.throws(
        () =>
            combineManifests(
                [manifests[0], manifests[0]],
                tag,
                commit,
                repository,
            ),
        /metadata disagrees/,
    );
    assert.throws(() =>
        combineManifests(
            [
                manifests[0],
                { ...manifests[1], commit: "c".repeat(40) },
            ],
            tag,
            commit,
            repository,
        ), /metadata disagrees/);
});

test("candidate cohorts must match across native platforms and cannot imply publication eligibility", () => {
    const instrument = {
        mode: "qualified-artifact-candidate" as const,
        version: "0.4.0-alpha.3",
        name: "InstrumentComponents.OpenTap.0.4.0-alpha.3.TapPackage",
        sha256: "d".repeat(64),
        cohortSha256: "e".repeat(64),
        hardwareValidated: false as const,
    };
    const manifests = releaseRids.map((rid) => ({
        tag: "v0.1.0",
        commit: "a".repeat(40),
        repository: "owner/repo",
        appVersion: "0.1.0+aaaaaaa",
        asset: {
            rid,
            file: archiveName("v0.1.0", rid),
            sha256: "b".repeat(64),
        },
        instrument,
    }));
    assert.equal(combineInstrumentReceipts(manifests).promotionEligible, false);
    const released = manifests.map((manifest) => ({
        ...manifest,
        instrument: {
            mode: "public-release" as const,
            version: published.version,
            name: published.tapPackage.name,
            sha256: published.tapPackage.sha256,
            hardwareValidated: false as const,
        },
    }));
    assert.equal(combineInstrumentReceipts(released).promotionEligible, true);
    assert.throws(
        () =>
            combineInstrumentReceipts(
                manifests.map((manifest) => ({
                    ...manifest,
                    instrument: {
                        ...instrument,
                        mode: "public-release" as const,
                    },
                })),
            ),
        /cohort receipts/,
    );
    assert.throws(
        () =>
            combineInstrumentReceipts([manifests[0], {
                ...manifests[1],
                instrument: { ...instrument, sha256: "f".repeat(64) },
            }]),
        /cohort receipts/,
    );
    assert.throws(
        () =>
            combineInstrumentReceipts([manifests[0], {
                ...manifests[1],
                instrument: undefined,
            }]),
        /cohort receipts/,
    );
});

test("native publication discards a verified archive if the SDK step fails", async (t) => {
    const root = await mkdtemp(join(tmpdir(), "hardwaretest-native-test-"));
    t.after(() => rm(root, { recursive: true, force: true }));
    const output = join(root, "native");
    const archive = archiveName("v0.1.0", "linux-x64");
    const failAfterArchive = (stage: string) =>
        writeFile(join(stage, archive), "new archive")
            .then(() => {
                throw new Error("SDK packaging failed");
            });

    await assert.rejects(
        publishNativeDirectory(output, failAfterArchive),
        /SDK packaging failed/,
    );
    assert.deepEqual(await readdir(root), []);
    await mkdir(output);
    await writeFile(join(output, archive), "previous verified archive");
    await assert.rejects(
        publishNativeDirectory(output, failAfterArchive),
        /SDK packaging failed/,
    );
    assert.equal(
        await readFile(join(output, archive), "utf8"),
        "previous verified archive",
    );
    assert.deepEqual(await readdir(root), ["native"]);
});

test("collect publishes a complete release in one step and preserves an existing release", async (t) => {
    const root = await mkdtemp(join(tmpdir(), "hardwaretest-collect-test-"));
    t.after(() => rm(root, { recursive: true, force: true }));
    const native = join(root, "native");
    const output = join(root, "release");
    const tag = "v0.1.0";
    const commit = "a".repeat(40);
    const repository = "owner/repo";
    const checksum = (bytes: string | Buffer) =>
        createHash("sha256").update(bytes).digest("hex");
    for (const rid of releaseRids) {
        const directory = join(native, `release-${rid}`);
        await mkdir(directory, { recursive: true });
        const file = archiveName(tag, rid);
        const payload = `fixture payload for ${rid}`;
        await writeFile(
            join(directory, "native-manifest.json"),
            JSON.stringify({
                tag,
                commit,
                repository,
                appVersion: "0.1.0+aaaaaaa",
                asset: { rid, file, sha256: checksum(payload) },
                instrument: {
                    mode: "qualified-artifact-candidate",
                    version: "0.4.0-alpha.3",
                    name:
                        "InstrumentComponents.OpenTap.0.4.0-alpha.3.TapPackage",
                    sha256: "d".repeat(64),
                    cohortSha256: "e".repeat(64),
                    hardwareValidated: false,
                },
            }),
        );
        await writeFile(join(directory, file), payload);
    }
    const [sdkName, pdfSdkName] = releaseSdkIds.map((id) =>
        `${id}.0.1.0.nupkg`
    );
    const sdk = join(native, "release-linux-x64", sdkName);
    const pdfSdk = join(native, "release-linux-x64", pdfSdkName);
    const linux = join(
        native,
        "release-linux-x64",
        archiveName(tag, "linux-x64"),
    );
    const sdkSource = join(native, "package-source");
    await mkdir(sdkSource);
    for (const id of releaseSdkIds) {
        const spec = `${id}.nuspec`;
        await writeFile(
            join(sdkSource, spec),
            `<package><metadata><id>${id}</id><version>0.1.0</version></metadata></package>`,
        );
        await promisify(execFile)("zip", [
            "-q",
            join(sdkSource, `${id}.0.1.0.nupkg`),
            spec,
        ], { cwd: sdkSource });
    }
    const validSdk = await readFile(join(sdkSource, sdkName));
    const validPdfSdk = await readFile(join(sdkSource, pdfSdkName));
    const linuxManifestPath = join(
        native,
        "release-linux-x64",
        "native-manifest.json",
    );
    const linuxManifest = JSON.parse(await readFile(linuxManifestPath, "utf8"));
    const pinSdk = (bytes: Buffer) =>
        writeFile(
            linuxManifestPath,
            JSON.stringify({
                ...linuxManifest,
                sdk: [
                    { file: sdkName, sha256: checksum(bytes) },
                    { file: pdfSdkName, sha256: checksum(validPdfSdk) },
                ],
            }),
        );
    await pinSdk(validSdk);
    await writeFile(pdfSdk, validPdfSdk);
    const collect = () =>
        promisify(execFile)(process.execPath, [
            fileURLToPath(new URL("./release.ts", import.meta.url)),
            "collect",
            native,
            output,
            tag,
        ], {
            env: {
                ...process.env,
                GITHUB_SHA: commit,
                GITHUB_REPOSITORY: repository,
            },
        });

    await writeFile(linux, "damaged second archive");
    await assert.rejects(collect(), /Archive checksum mismatch/);
    assert.deepEqual(await readdir(root), ["native"]);

    await writeFile(linux, "fixture payload for linux-x64");
    await assert.rejects(collect(), /ENOENT/);
    assert.deepEqual(await readdir(root), ["native"]);

    const invalidSdk = Buffer.from("invalid package");
    await writeFile(sdk, invalidSdk);
    await assert.rejects(collect(), /SDK checksum mismatch/);
    assert.deepEqual(await readdir(root), ["native"]);
    await pinSdk(invalidSdk);
    await assert.rejects(collect(), /unzip/);
    assert.deepEqual(await readdir(root), ["native"]);

    await pinSdk(validSdk);
    await writeFile(sdk, validSdk);
    await collect();
    assert.deepEqual((await readdir(output)).sort(), [
        sdkName,
        pdfSdkName,
        "SHA256SUMS.txt",
        `hardwaretest-testset-starter-${tag}.zip`,
        archiveName(tag, "linux-x64"),
        archiveName(tag, "win-x64"),
        "instrument-provenance.json",
        "release.json",
    ]);
    const receipt = await readFile(join(output, "SHA256SUMS.txt"), "utf8");
    for (const line of receipt.trimEnd().split("\n")) {
        const [digest, file] = line.split("  ");
        assert.equal(checksum(await readFile(join(output, file))), digest);
    }

    await rm(pdfSdk);
    await assert.rejects(collect(), /ENOENT/);
    await writeFile(pdfSdk, invalidSdk);
    await assert.rejects(
        collect(),
        /SDK checksum mismatch: HardwareTest.Reporting.Pdf/,
    );
    await writeFile(pdfSdk, validPdfSdk);

    await rm(sdk);
    await assert.rejects(collect(), /ENOENT/);
    assert.equal(
        await readFile(join(output, "SHA256SUMS.txt"), "utf8"),
        receipt,
    );
    await writeFile(sdk, invalidSdk);
    await assert.rejects(collect(), /SDK checksum mismatch/);
    assert.deepEqual(await readFile(join(output, sdkName)), validSdk);
    await writeFile(sdk, validSdk);
    await assert.rejects(collect(), /Choose an empty release output directory/);
    assert.deepEqual(await readFile(join(output, sdkName)), validSdk);
    assert.deepEqual(await readdir(root), ["native", "release"]);
});

test("stages nested packages, exact versions, runtime notices, and source fallbacks", async (t) => {
    const root = await mkdtemp(join(tmpdir(), "hardwaretest-notices-test-"));
    t.after(() => rm(root, { recursive: true, force: true }));
    const payload = join(root, "payload");
    const cache = join(root, "cache");
    const sources = join(root, "sources");
    await mkdir(join(payload, "authoring"), { recursive: true });
    await mkdir(sources);
    await writeFile(
        join(payload, "HardwareTest.deps.json"),
        JSON.stringify({
            libraries: {
                "Example/1.0.0": { type: "package" },
                "runtimepack.Runtime.Linux/1.0.0": { type: "runtimepack" },
                "HardwareTest/1.0.0": { type: "project" },
            },
        }),
    );
    await writeFile(
        join(payload, "authoring", "Authoring.deps.json"),
        JSON.stringify({
            libraries: {
                "Example/2.0.0": { type: "package" },
                "Parlot/1.5.9": { type: "package" },
            },
        }),
    );
    for (
        const [identity, notice] of [
            ["example/1.0.0", "first"],
            ["example/2.0.0", "second"],
            ["runtime.linux/1.0.0", "runtime"],
        ]
    ) {
        await mkdir(join(cache, identity), { recursive: true });
        await writeFile(join(cache, identity, "LICENSE.txt"), notice);
    }
    await mkdir(join(cache, "parlot", "1.5.9"), { recursive: true });
    await writeFile(join(sources, "Parlot-LICENSE.txt"), "Parlot attribution");
    await writeFile(join(sources, "catalog.json"), "{}");
    await assert.rejects(
        stagePublishedNotices(payload, cache, sources),
        /No release license or notice files for parlot\/1\.5\.9/,
    );

    await writeFile(
        join(sources, "catalog.json"),
        JSON.stringify({
            "parlot/1.5.9": {
                source: "https://example.org/parlot",
                files: ["Parlot-LICENSE.txt"],
            },
        }),
    );
    const staged = await stagePublishedNotices(payload, cache, sources);
    assert.deepEqual(staged.packages, [
        "example/1.0.0",
        "example/2.0.0",
        "parlot/1.5.9",
        "runtime.linux/1.0.0",
    ]);
    for (
        const [identity, file, expected] of [
            ["example/1.0.0", "LICENSE.txt", "first"],
            ["example/2.0.0", "LICENSE.txt", "second"],
            ["parlot/1.5.9", "Parlot-LICENSE.txt", "Parlot attribution"],
            ["runtime.linux/1.0.0", "LICENSE.txt", "runtime"],
        ]
    ) {
        const relativePath = `licenses/packages/${identity}/${file}`;
        assert.ok(staged.files.includes(relativePath));
        assert.equal(
            await readFile(join(payload, relativePath), "utf8"),
            expected,
        );
    }
    assert.match(
        await readFile(join(payload, "licenses", "DEPENDENCIES.md"), "utf8"),
        /https:\/\/example\.org\/parlot/,
    );
});
