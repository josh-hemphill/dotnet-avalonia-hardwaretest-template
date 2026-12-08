import { instrumentSelection } from "./lib/instrument_selection.ts";
import { test } from "node:test";
import { makeTempDir, writeTextFile } from "./lib/fs.ts";
import * as fs from "node:fs/promises";
import { assertRejects } from "./lib/assert.ts";
import { join } from "node:path";
import { verifyReleaseProvisioning } from "./lib/instrument_artifacts.ts";
import { repoRoot } from "./lib/paths.ts";

test("release verifier accepts a genuine external archive with an absent default cache", async () => {
    const root = repoRoot();
    const temporary = await makeTempDir({
        prefix: "ht-offline-release-test-",
    });
    const selected = await instrumentSelection();
    if (!selected.archive) {
        throw new Error(
            "Provisioning qualification needs the verified candidate artifact.",
        );
    }
    try {
        const projectRoot = join(root, "src", "HardwareTest.OpenTap.Host");
        const supplied = selected.archive;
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
        const packageRoot = process.env.NUGET_PACKAGES;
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
                        "0.4.0-alpha.2",
                        "InstrumentComponents.OpenTap.0.4.0-alpha.2.TapPackage",
                    ),
                ),
            { code: "ENOENT" },
        );
    } finally {
        await fs.rm(temporary, { recursive: true });
    }
});
