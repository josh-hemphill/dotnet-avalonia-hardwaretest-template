import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import {
    instrumentProperties,
    instrumentSelection,
    selectInstrumentArguments,
} from "./lib/instrument_selection.ts";

test("a historical candidate stops before any restore uses the public lock graph", async () => {
    const temp = await fs.mkdtemp(path.join(os.tmpdir(), "historical-cohort-"));
    try {
        const manifest = path.join(temp, "candidate.json");
        await fs.writeFile(manifest, JSON.stringify({ version: "0.4.0-alpha.3" }));
        await assert.rejects(
            selectInstrumentArguments(["dotnet", "restore"], manifest),
            /Qualified candidate 0\.4\.0-alpha\.3 requires matching source and NuGet locks\. This revision targets 0\.4\.0-alpha\.4/,
        );
    } finally {
        await fs.rm(temp, { recursive: true, force: true });
    }
});

test("explicit MSBuild aliases and combined properties keep their approved input authority", async () => {
    for (
        const argument of [
            "-p:InstrumentComponentsReleaseArchive=explicit",
            "-property:InstrumentComponentsReleaseArchive=explicit",
            "--property:InstrumentComponentsReleaseArchive=explicit",
            "/property:Configuration=Release;RestoreConfigFile=explicit",
            "-p:Configuration=Release,ApprovedInstrumentComponentsBundleVersion=explicit",
        ]
    ) {
        const command = ["dotnet", "msbuild", argument];
        assert.deepEqual(
            await selectInstrumentArguments(command, "/unused-manifest.json"),
            [...command, "-p:InstrumentComponentsSourceRoot="],
        );
    }
    const separated = [
        "dotnet",
        "build",
        "--property",
        "RestoreConfigFile=explicit",
    ];
    assert.deepEqual(
        await selectInstrumentArguments(separated, "/unused-manifest.json"),
        [...separated, "-p:InstrumentComponentsSourceRoot="],
    );
});

test("build properties precede test-runner arguments", async (context) => {
    if (!process.env.HARDWARETEST_CI_COHORT_MANIFEST) {
        context.skip("Requires the verified candidate artifact.");
        return;
    }
    const selected = await instrumentSelection();
    const command = [
        "dotnet",
        "test",
        "sample.csproj",
        "--",
        "RunConfiguration.MaxCpuCount=1",
    ];
    assert.deepEqual(await selectInstrumentArguments(command), [
        "dotnet",
        "test",
        "sample.csproj",
        ...instrumentProperties(selected),
        "--",
        "RunConfiguration.MaxCpuCount=1",
    ]);
});

test("a property-looking token inside a quoted data value does not replace the candidate selection", async (context) => {
    if (!process.env.HARDWARETEST_CI_COHORT_MANIFEST) {
        context.skip("Requires the verified candidate artifact.");
        return;
    }
    const selected = await instrumentSelection();
    const command = [
        "dotnet",
        "build",
        '-p:Other="a;RestoreConfigFile=ordinary-data"',
    ];
    assert.deepEqual(await selectInstrumentArguments(command), [
        ...command,
        ...instrumentProperties(selected),
    ]);
});

test("already-built tests and ordinary executables never receive build flags", async () => {
    for (
        const command of [["dotnet", "test", "--no-build", "--no-restore"], [
            "worker",
            "--run",
        ], ["dotnet", "--version"]]
    ) {
        assert.deepEqual(
            await selectInstrumentArguments(command, "/unused-manifest.json"),
            command,
        );
    }
});

test("candidate builds refuse explicit implementation source replacement", async () => {
    await assert.rejects(
        selectInstrumentArguments([
            "dotnet",
            "build",
            "-p:InstrumentComponentsSourceRoot=/source",
        ], "/unused-manifest.json"),
        /package-only/,
    );
});
