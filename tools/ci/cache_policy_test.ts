import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { windowsSuites } from "./lib/windows.ts";

const github = (path: string) => readFileSync(new URL("../../.github/" + path, import.meta.url), "utf8");
const restore = github("actions/restore-nuget/action.yml");
const ci = github("workflows/ci-suite.yml");
const release = github("workflows/release.yml");
const capture = github("workflows/ui-review-capture.yml");

test("every CI suite selects the right project graph and a single full CI writer",
    { skip: process.platform === "win32" }, t => {
        const directory = mkdtempSync(join(tmpdir(), "ht-cache-"));
        t.after(() => rmSync(directory, { recursive: true, force: true }));
        const script = restore.split("run: |\n")[1]!.split("\n    - id: restore")[0]!;
        const linux = ["host", "ui", "vm", "quality"];
        const full = [...linux, ...windowsSuites("full"), "publish"];
        const suites = new Set([...full, ...windowsSuites("fast")]);
        const graphs: Record<string, string[]> = {};
        for (const suite of suites) {
            const output = join(directory, suite);
            execFileSync("bash", ["-eo", "pipefail", "-c", script], {
                env: { ...process.env, SUITE: suite, GITHUB_OUTPUT: output },
            });
            const { writer, projects } = Object.fromEntries(
                readFileSync(output, "utf8").trim().split("\n").map(line => line.split("=")),
            );
            assert(full.includes(writer), suite);
            (graphs[`${writer} ${projects}`] ??= []).push(suite);
        }
        assert.deepEqual(graphs, {
            "quality tests/**/*.csproj": ["ui", "vm", "quality"],
            "host tests/HardwareTest.Authoring.Tests/*.csproj": ["host"],
            "windows tests/**/*.csproj": ["windows", "windows-smoke"],
            "windows-authoring-build tests/HardwareTest.Authoring.Tests/*.csproj":
                full.filter(suite => suite.startsWith("windows-authoring-")),
            "windows-ui tests/HardwareTest.Authoring.UI.Tests/*.csproj": ["windows-ui"],
            "windows-e2e tests/HardwareTest.E2E.Tests/*.csproj": ["windows-e2e"],
            "publish tests/HardwareTest.StandaloneVisa.CliFixture/*.csproj": ["publish"],
        });
    });

test("only successful integration writers save a missed NuGet key", () => {
    for (const workflow of [ci, release, capture]) {
        assert.doesNotMatch(workflow, /cache: true|uses: actions\/cache@/);
        assert(workflow.includes("uses: ./.github/actions/restore-nuget"));
    }
    for (const reader of [release, capture, restore]) assert(!reader.includes("actions/cache/save"));
    assert.match(release, /restore-nuget\s+with:\s+suite: publish/);
    assert.match(capture, /restore-nuget\s+with:\s+suite: ui/);
    assert.match(restore, /actions\/cache\/restore@[a-f0-9]{40}/);
    assert(restore.includes("steps.restore.outputs.cache-primary-key"));
    assert(restore.includes("runner.os") && restore.includes("steps.graph.outputs.projects"));
    assert(restore.includes("**/packages.lock.json"));
    const save = ci.split("\n      - ").find(step => step.includes("actions/cache/save@"))!;
    assert(save.includes("success() && (github.event_name == 'push' || github.event_name == 'schedule')"));
    assert(save.includes("inputs.suite == steps.nuget.outputs.writer"));
    assert(save.includes("steps.nuget.outputs.cache-hit != 'true'"));
    assert(save.includes("key: ${{ steps.nuget.outputs.cache-key }}"));
    for (const step of [restore, save]) assert(step.includes("path: ~/.nuget/packages"));
});

test("only PR binaries and native release intermediates get shorter retention", () => {
    const short = "${{ github.event_name == 'pull_request' && 2 || 14 }}";
    const artifacts = [ci, release, capture].flatMap(workflow =>
        workflow.split("uses: actions/upload-artifact@").slice(1).map(step => [
            step.match(/\n +name: (.+)/)![1], step.match(/retention-days: (.+)/)![1],
        ])
    );
    assert.deepEqual(Object.fromEntries(artifacts), {
        "diagnostics-${{ inputs.rid }}-${{ inputs.suite }}": "14",
        "hardwaretest-${{ inputs.rid }}": short,
        "native-windows-evidence": "14",
        "release-${{ matrix.rid }}": short,
        "hardwaretest-release": "14",
        "authoring-ui-review": "14",
    });
});
