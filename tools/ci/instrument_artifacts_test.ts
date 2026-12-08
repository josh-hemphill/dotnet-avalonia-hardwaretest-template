import { instrumentSelection } from "./lib/instrument_selection.ts";
import { test } from "node:test";
import { makeTempDir, writeTextFile } from "./lib/fs.ts";
import * as fs from "node:fs/promises";
import { assertRejects } from "./lib/assert.ts";
import { join, resolve } from "node:path";
import { verifyReleaseProvisioning } from "./lib/instrument_artifacts.ts";
import { repoRoot } from "./lib/paths.ts";
import { runCapture } from "./lib/run.ts";

test("release verifier accepts a genuine external archive with an absent default cache", async () => {
    const root = repoRoot();
    const temporary = await makeTempDir({
        prefix: "ht-offline-release-test-",
    });
    const selected = await instrumentSelection();
    try {
        const projectRoot = join(root, "src", "HardwareTest.OpenTap.Host");
        const evaluated = await runCapture([
            "dotnet",
            "msbuild",
            join(projectRoot, "HardwareTest.OpenTap.Host.csproj"),
            "-getProperty:InstrumentComponentsReleaseArchive,NuGetPackageRoot",
        ], { cwd: root });
        if (evaluated.code !== 0) {
            throw new Error(evaluated.stderr || evaluated.stdout);
        }
        const properties = JSON.parse(evaluated.stdout).Properties;
        const supplied = resolve(
            projectRoot,
            properties.InstrumentComponentsReleaseArchive,
        );
        const archive = join(temporary, "external.TapPackage");
        await fs.copyFile(supplied, archive);
        const isolated = join(temporary, "checkout");
        const host = join(isolated, "src", "HardwareTest.OpenTap.Host");
        await fs.mkdir(host, { recursive: true });
        const target = join(
            projectRoot,
            "PublishedInstrumentComponents.targets",
        )
            .replaceAll("&", "&amp;").replaceAll('"', "&quot;");
        const packageRoot = properties.NuGetPackageRoot;
        if (!packageRoot) {
            throw new Error(
                "Provisioning qualification requires the actual restored NuGet cache.",
            );
        }
        const escapedCache = packageRoot.replaceAll("&", "&amp;").replaceAll(
            '"',
            "&quot;",
        );
        await writeTextFile(
            join(host, "HardwareTest.OpenTap.Host.csproj"),
            `<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><InstrumentComponentsVersion>[${selected.version}]</InstrumentComponentsVersion><NuGetPackageRoot>${escapedCache}/</NuGetPackageRoot></PropertyGroup><Import Project="${target}" /></Project>`,
        );
        await verifyReleaseProvisioning({
            root: isolated,
            rid: process.platform === "win32" ? "win-x64" : "linux-x64",
            configuration: "Release",
        }, { ...selected, archive });
        await assertRejects(
            () =>
                fs.stat(
                    join(
                        host,
                        "obj",
                        "published-instrument-components",
                        selected.version,
                        selected.name,
                    ),
                ),
            { code: "ENOENT" },
        );
    } finally {
        await fs.rm(temporary, { recursive: true });
    }
});
