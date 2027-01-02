import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import * as fs from "node:fs/promises";
import { join } from "node:path";
import { makeTempDir } from "./lib/fs.ts";
import { publishDir, repoRoot } from "./lib/paths.ts";
import { defaultRid } from "./lib/rid.ts";

// Only the clean hosted image should exercise the unprovisioned station path.
assert.equal(process.env.GITHUB_ACTIONS, "true");
assert.equal(process.env.VISA_PREFLIGHT_RUNNER_KIND, "github-hosted");
assert.equal(defaultRid(), "win-x64");

const published = publishDir("win-x64");
// A hosted runner's TEMP can contain an 8.3 user name. Give the app host
// and the plan validator the same expanded path, including the space.
const root = await fs.realpath(await makeTempDir({ prefix: "ht visa-" }));
const app = join(root, "app");
const plan = join(app, "Programs", "bench-check.TapPlan");
const validate = ["--deployment-validate-native", plan];
const optIn = [...validate, "--visa-preflight"];
const prefix = "VISA verification unavailable. ";
const mock = prefix + "Mock or scripted VISA is selected. Keep simulation isolated and check the physical station separately.";
const policy = prefix + "Have the administrator verify the installed release and protected physical station policy.";

function run(label: string, args: string[], exit: number) {
    const result = spawnSync(join(app, "HardwareTest.exe"), args, {
        cwd: app, encoding: "utf8", timeout: 60_000, windowsHide: true,
    });
    if (result.error) throw result.error;
    console.log(label, "exit", result.status, result.stdout, result.stderr);
    assert.equal(result.status, exit, label);
    assert.equal(result.stderr, "", label);
    return result.stdout;
}

function worker(controllers: string, reason: string) {
    const text = run("worker", ["--visa-inventory-worker", controllers], 0);
    assert.equal(text.trimEnd().split(/\r?\n/).length, 1);
    assert.deepEqual(JSON.parse(text), { Status: 1, Message: reason });
}

function preflight(label: string, reason: string) {
    const output = run(label, optIn, 2);
    assert.match(output, /^1 plan, 0 errors,/m);
    assert.deepEqual(output.split(/\r?\n/).filter(line => line.includes("VISA preflight")),
        ["VISA preflight [Unverified] " + reason]);
}

async function settings(folder: "seed" | "data", addresses: string[], extra = {}) {
    await fs.writeFile(join(root, folder, "settings.json"), JSON.stringify({
        schemaVersion: 1, useMockVisa: false, nativeGpibEndpoints: addresses.map(address => ({ address })), ...extra,
    }));
}

try {
    await fs.cp(published, app, {
        recursive: true,
        filter: path => path !== join(published, "authoring") && path !== join(published, "tooling"),
    });
    for (const name of ["bench-check.TapPlan", "bench-check.program.json"]) {
        await fs.copyFile(join(repoRoot(), "starters", "test-set", "bench", name), join(app, "Programs", name));
    }
    await fs.mkdir(join(root, "seed"));
    await fs.mkdir(join(root, "data"));
    const addresses = ["GPIB3::7::INSTR", "GPIB2::1::INSTR", "GPIB2::2::INSTR"];
    const controllers = "GPIB2::INTFC,GPIB3::INTFC";

    await settings("seed", []);
    await settings("data", addresses);
    const invalid = run("invalid seed", optIn, 1);
    assert.match(invalid, /error NATIVE_INVENTORY/);
    assert.doesNotMatch(invalid, /VISA preflight/);

    await settings("seed", ["GPIB5::7::INSTR"]);
    const passive = run("passive validation", validate, 0);
    assert.match(passive, /^1 plan, 0 errors,/m);
    assert.doesNotMatch(passive, /VISA preflight/);

    await settings("data", addresses, { useMockVisa: true });
    preflight("mock station", mock);
    worker(controllers, mock);
    // A selected profile must veto inventory without reading a transcript.
    await settings("data", addresses, { nativeGpibSimulation: { path: "script", sha256: "unused" } });
    preflight("scripted station", mock);
    worker(controllers, mock);

    // The worker must compare the installed controller snapshot before checking
    // admission. Only the matching snapshot can produce the policy diagnostic.
    await settings("data", addresses);
    worker("GPIB5::INTFC", prefix + "The installed controller list changed. Reload station settings and retry.");
    worker(controllers, policy);
    preflight("Operator to isolated worker on an unprovisioned station", policy);
} finally {
    await fs.rm(root, { recursive: true, force: true, maxRetries: 3 });
}
