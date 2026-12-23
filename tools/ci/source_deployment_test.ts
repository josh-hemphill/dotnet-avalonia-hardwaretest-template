import { createHash } from "node:crypto";
import { verifyScenarioSmoke } from "./release-native-gpib.ts";
import { strict as assert } from "node:assert";
import * as fs from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { productPluginFiles } from "./source-deployment.ts";
import { exportLocalSource, localGitValue } from "./lib/local-source.ts";
import { repoRoot } from "./lib/paths.ts";
import { runCapture } from "./lib/run.ts";

const tool = join(repoRoot(), "tools", "ci", "source-deployment.ts");
const nativeStation = process.arch === "x64" && ["linux", "win32"].includes(process.platform);

// Source users can generate a usable workspace without reaching a release page.
test("source starter generates a recipe and workspace without a release download workflow", async () => {
  const parent = await fs.mkdtemp(join(tmpdir(), "ht-source-starter-"));
  try {
    const destination = join(parent, "test set");
    const result = await runCapture([
      process.execPath,
      tool,
      "starter",
      destination,
    ]);
    assert.equal(result.code, 0, result.stderr);
    const recipe = JSON.parse(
      await fs.readFile(join(destination, "station-deployment.json"), "utf8"),
    );
    await fs.access(
      join(destination, recipe.workspace, `${recipe.programId}.TapPlan`),
    );
    const pair = JSON.parse(await fs.readFile(join(destination, "station-pair.json"), "utf8"));
    assert.equal(pair.schemaVersion, 2);
    const [bench, dut] = pair.programs;
    const settings = async (id: string, folder: string) => {
      await fs.access(join(destination, folder, id + ".TapPlan"));
      return JSON.parse(await fs.readFile(join(destination, folder, id + ".program.json"), "utf8"));
    };
    const health = await settings(bench.id, bench.programDirectory);
    const gated = await settings(dut.id, dut.workspace);
    assert.equal(health.programKind, "stationHealth");
    assert.equal(bench.smoke.dutSerial, "");
    assert.equal(health.sessionFields[0].id, "fixtureId");
    assert.notEqual(bench.smoke.sessionFields.fixtureId, dut.smoke.dutSerial);
    assert.equal(gated.requireSerial, true);
    assert.equal(gated.requireStationHealth, true);
    assert.equal(gated.stationHealthProfileId, health.stationHealthProfileId);
    assert.equal(gated.stationHealthGate, "block");
    assert.equal((await settings(recipe.programId, recipe.workspace)).requireStationHealth, undefined);
    await assert.rejects(fs.access(join(destination, ".github")), {
      code: "ENOENT",
    });
    const repeated = await runCapture([
      process.execPath,
      tool,
      "starter",
      destination,
    ]);
    assert.notEqual(repeated.code, 0);
  } finally {
    await fs.rm(parent, { recursive: true, force: true });
  }
});

test("external product fails locally for unavailable source and unapproved instrument bytes", { skip: !nativeStation }, async () => {
  const root = await fs.mkdtemp(join(tmpdir(), "ht-product-inputs-"));
  const local = join(root, "provisioned source");
  const product = join(root, "independent product");
  const feed = join(root, "NuGet.Config");
  const instrument = join(root, "instrument.TapPackage");
  const options = [
    "--hardwaretest-source", local, "--nuget-config", feed,
    "--instrument-archive", instrument, "--instrument-version", "0.4.0-alpha.4",
    "--instrument-sha256", "9".repeat(64), "--instrument-source", "Test cohort",
  ];
  const receiptDir = join(product, "artifacts");
  try {
    await fs.mkdir(local);
    await fs.mkdir(product);
    await fs.mkdir(receiptDir);
    await fs.writeFile(join(receiptDir, "hardwaretest-product-linux-x64.json"), "{}");
    await fs.writeFile(join(receiptDir, "hardwaretest-product-win-x64.json"), "{}");
    await fs.writeFile(feed, "<configuration/>");
    await fs.writeFile(instrument, "wrong TAP bytes");
    const git = async (args: string[]) => {
      const result = await runCapture(["git", ...args], { cwd: local });
      assert.equal(result.code, 0, result.stderr);
      return result.stdout.trim();
    };
    await git(["init"]);
    await fs.writeFile(join(local, "marker"), "approved checkout");
    await git(["add", "marker"]);
    await git(["-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "--no-gpg-sign", "-m", "Approved source"]);
    const head = await git(["rev-parse", "HEAD"]);
    const locked = (commit: string) =>
      fs.writeFile(join(product, "hardwaretest-source.json"), JSON.stringify({ schemaVersion: 1, product: "SignalBoard", commit }));
    await locked("1".repeat(40));
    const missing = await runCapture([process.execPath, tool, "product", product, ...options]);
    assert.notEqual(missing.code, 0);
    assert.match(missing.stderr, /is not available as a commit in the local checkout/);
    assert.doesNotMatch(missing.stdout, /dotnet build/);

    await locked(head);
    const digest = await runCapture([process.execPath, tool, "product", product, ...options]);
    assert.notEqual(digest.code, 0);
    assert.match(digest.stderr, /SHA-256 differs from the approved digest/);
    assert.doesNotMatch(digest.stdout, /dotnet build/);
    const native = process.platform === "win32" ? "win-x64" : "linux-x64";
    const oldReceipt = join(receiptDir, `hardwaretest-product-${native}.json`);
    await fs.writeFile(oldReceipt, "{}");
    await fs.unlink(instrument);
    const absent = await runCapture([process.execPath, tool, "product", product, ...options]);
    assert.notEqual(absent.code, 0);
    assert.match(absent.stderr, /--instrument-archive does not name a file/);
    await assert.rejects(fs.access(oldReceipt), { code: "ENOENT" });
    assert.equal(await fs.readFile(join(local, "marker"), "utf8"), "approved checkout");
    const rid = process.platform === "win32" ? "win-x64" : "linux-x64";
    await assert.rejects(fs.access(join(receiptDir, `hardwaretest-product-${rid}.json`)), { code: "ENOENT" });
    assert.equal((await fs.readdir(receiptDir)).some(file => file.startsWith(".")), false);
  } finally {
    await fs.rm(root, { recursive: true, force: true });
  }
});

test("external station rejects a different kit identity without assembling", { skip: !nativeStation }, async () => {
  const root = await fs.mkdtemp(join(tmpdir(), "ht-product-kit-"));
  const product = join(root, "product");
  const kit = join(root, "kit");
  const output = join(root, "output");
  const rid = process.platform === "win32" ? "win-x64" : "linux-x64";
  const pin = { schemaVersion: 1, product: "SignalBoard", commit: "1".repeat(40) };
  try {
    await fs.mkdir(join(product, "artifacts"), { recursive: true });
    await fs.mkdir(join(kit, "deploy"), { recursive: true });
    const recipe = join(product, "station-deployment.json");
    await fs.writeFile(recipe, "{}");
    await fs.writeFile(join(product, "hardwaretest-source.json"), JSON.stringify(pin));
    await fs.writeFile(join(product, "artifacts", `hardwaretest-product-${rid}.json`), JSON.stringify({
      ...pin, rid, instrument: { version: "0.4.0-alpha.4", sha256: "b".repeat(64), source: "Test cohort" },
    }));
    await fs.writeFile(join(kit, "deploy", rid === "win-x64" ? "HardwareTest.Deploy.exe" : "HardwareTest.Deploy"), "");
    const kitLock = join(kit, "hardwaretest-release.json");
    for (const [unmatched, flags] of [
      [{ commit: "2".repeat(40), assets: [{ rid }] }, ["--product-build"]],
      [{ commit: pin.commit, assets: [{ rid: "other-rid" }] }, []],
    ] as const) {
      await fs.writeFile(kitLock, JSON.stringify(unmatched));
      const result = await runCapture([process.execPath, tool, "station", kit, recipe, output, ...flags]);
      assert.notEqual(result.code, 0);
      assert.match(result.stderr, /Native kit must match product HardwareTest commit.*RID/);
      await assert.rejects(fs.access(output), { code: "ENOENT" });
    }
  } finally {
    await fs.rm(root, { recursive: true, force: true });
  }
});

test("local source export ignores checkout edits and local export attributes", async () => {
  const root = await fs.mkdtemp(join(tmpdir(), "ht-export-test-"));
  try {
    const checkout = join(root, "local source");
    const scratch = join(root, "scratch");
    await fs.mkdir(checkout);
    await fs.mkdir(scratch);
    await localGitValue(checkout, ["init"]);
    await fs.writeFile(join(checkout, "build.props"), "committed build settings");
    await localGitValue(checkout, ["add", "build.props"]);
    await localGitValue(checkout, ["-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "--no-gpg-sign", "-m", "Pin source"]);
    const head = await localGitValue(checkout, ["rev-parse", "HEAD"]);
    const info = join(checkout, ".git", "info", "attributes");
    await fs.writeFile(join(checkout, "build.props"), "working build settings");
    await fs.mkdir(join(checkout, ".git", "info"), { recursive: true });
    await fs.writeFile(info, "build.props export-ignore\n");
    const exported = await exportLocalSource(checkout, head, scratch);
    assert.equal(await fs.readFile(join(exported, "build.props"), "utf8"), "committed build settings");
    assert.equal(await fs.readFile(join(checkout, "build.props"), "utf8"), "working build settings");
    assert.equal(await fs.readFile(info, "utf8"), "build.props export-ignore\n");
  } finally {
    await fs.rm(root, { recursive: true, force: true });
  }
});

test("multi-program recipes pin the shared product independently of program IDs", async () => {
  const root = await fs.mkdtemp(join(tmpdir(), "station-programs-"));
  try {
    const recipe = join(root, "station.json");
    const pin = { schemaVersion: 1, product: "Bench", commit: "1".repeat(40) } as const;
    const assembly = "HardwareTest.Examples.ProductBench";
    const plugin = { directory: "Bench", assembly };
    const files = [{ source: "plugin.dll", destination: "Bench/" + assembly + ".dll" }];
    const shared = { schemaVersion: 2, programs: [{ id: "health" }, { id: "dut" }], productPlugin: plugin, pluginFiles: files };
    const verify = async (value: unknown) => {
      await fs.writeFile(recipe, JSON.stringify(value));
      return productPluginFiles(recipe, pin, "linux-x64");
    };
    await fs.writeFile(join(root, "plugin.dll"), "test file");
    const legacy = await verify({ schemaVersion: 1, programId: "bench", pluginFiles: files });
    assert.deepEqual(await verify(shared), legacy);
    const programs = Array.from({ length: 4096 }, (_, i) => ({ id: `station-${i}` }));
    assert.deepEqual(await verify({ ...shared, programs }), legacy);
    await assert.rejects(verify({ ...shared, programs: [...programs, { id: "extra" }] }), /4096/);
    const document = JSON.stringify(shared).padEnd(4 * 1024 * 1024);
    await fs.writeFile(recipe, document);
    assert.deepEqual(await productPluginFiles(recipe, pin, "linux-x64"), legacy);
    await fs.appendFile(recipe, " ");
    await assert.rejects(productPluginFiles(recipe, pin, "linux-x64"), /4 MiB/);
    await assert.rejects(verify({ schemaVersion: 1, programId: "dut", pluginFiles: files }));
    await assert.rejects(verify({ ...shared, programId: "bench" }));
    for (const key of ["programDirectory", "workspace", "authoringHome", "programAssets", "workspacePackages", "workspacePackageLocks", "smoke"]) {
      await assert.rejects(verify({ ...shared, [key]: null }), /pinned product/);
    }
    await assert.rejects(verify({ ...shared, programs: [] }));
    await assert.rejects(verify({ ...shared, productPlugin: undefined }));
    await assert.rejects(verify({ ...shared, productPlugin: { ...plugin, assembly: "Other" } }));
    await assert.rejects(verify({ ...shared, productPlugin: { ...plugin, directory: "Other" } }));
    await assert.rejects(verify({ ...shared, pluginFiles: [...files, ...files] }));
    await fs.writeFile(join(root, "plugin.dll"), "replaced file");
    assert.notEqual((await verify(shared))[0].sha256, legacy[0].sha256);
  } finally {
    await fs.rm(root, { recursive: true, force: true });
  }
});

test("station smoke follows the verified installation when the source recipe changes", {
  skip: process.platform !== "linux" || !nativeStation,
}, async () => {
  const parent = await fs.mkdtemp(join(tmpdir(), "ht-station-source-"));
  try {
    const kit = join(parent, "kit");
    const recipe = join(parent, "station.json");
    const deploy = join(kit, "deploy", "HardwareTest.Deploy");
    await fs.mkdir(join(kit, "deploy"), { recursive: true });
    await fs.writeFile(join(kit, "hardwaretest-release.json"), "{}");
    // Only the native CLI is simulated. Swap the source after install, at verify.
    await fs.writeFile(deploy, `#!/usr/bin/env node
const fs = require("node:fs");
const path = require("node:path");
const root = path.resolve(__dirname, "../..");
const [command, dir, dest, ...ids] = process.argv.slice(2);
switch (command) {
  case "assemble":
    fs.mkdirSync(dest);
    fs.copyFileSync(dir, path.join(dest, "station-receipt.json"));
    break;
  case "install":
    fs.cpSync(dir, dest, { recursive: true });
    break;
  case "verify":
    fs.copyFileSync(path.join(root, "replacement.json"), path.join(root, "station.json"));
    break;
  case "smoke":
    fs.writeFileSync(dest, JSON.stringify({ dir, ids }));
    break;
  default: throw new Error(command);
}
`, { mode: 0o755 });
    const pair = { schemaVersion: 2, programs: [{ id: "health" }, { id: "dut" }] };
    const legacy = { schemaVersion: 1 };
    const check = async (name: string, original: object, replacement: object, smoke: boolean) => {
      const output = join(parent, name);
      await fs.writeFile(recipe, JSON.stringify(original));
      await fs.writeFile(join(parent, "replacement.json"), JSON.stringify(replacement));
      const result = await runCapture([process.execPath, tool, "station", kit, recipe, output]);
      assert.equal(result.code, 0, result.stderr);
      assert.deepEqual(JSON.parse(await fs.readFile(recipe, "utf8")), replacement);
      const evidence = join(output, "evidence");
      if (smoke) {
        assert.deepEqual(JSON.parse(await fs.readFile(evidence, "utf8")), {
          dir: join(output, "station"), ids: [],
        });
      } else {
        await assert.rejects(fs.access(evidence), { code: "ENOENT" });
      }
    };
    await check("multi", pair, legacy, true);
    await check("legacy", legacy, pair, false);
    await check("legacy-smoke", { ...legacy, smoke: {} }, legacy, true);
    const approval = { programId: "health", scenario: "check", sha256: "a".repeat(64) };
    await check("changed-source", pair, { ...pair, nativeGpibSimulations: [approval] }, true);
    const mapped = { schemaVersion: 2, programs: [{ id: "health", simulation: approval }] };
    await fs.writeFile(recipe, JSON.stringify(mapped));
    await fs.writeFile(join(parent, "replacement.json"), JSON.stringify(legacy));
    const failed = await runCapture([process.execPath, tool, "station", kit, recipe, join(parent, "mapped")]);
    assert.notEqual(failed.code, 0);
    assert.match(failed.stderr, /smoke-receipt.json/);
  } finally {
    await fs.rm(parent, { recursive: true, force: true });
  }
});

test("source scenarios pin both scripts and require matching isolated smoke evidence", async () => {
  const source = join(repoRoot(), "starters", "test-set", "native-scenarios");
  const recipe = JSON.parse(await fs.readFile(join(source, "station.json"), "utf8"));
  assert.equal(recipe.schemaVersion, 2);
  assert.equal(recipe.nativeGpibEndpoints.length, 8);
  const approvals = recipe.nativeGpibSimulations;
  assert.equal(approvals.length, 2);
  const evidence = await fs.mkdtemp(join(tmpdir(), "ht-scenarios-"));
  try {
    const programs = [];
    for (const [i, approval] of approvals.entries()) {
      const { programId, scenario, sha256 } = approval;
      assert.equal(programId, recipe.programs[i].id);
      assert.equal(recipe.programs[i].smoke.useApprovedNativeGpibSimulation, true);
      const script = await fs.readFile(join(source, approval.source));
      assert.equal(createHash("sha256").update(script).digest("hex"), sha256);
      const doc = JSON.parse(script.toString());
      assert.equal(doc.version, 2);
      assert.equal(doc.scenario, scenario);
      assert.equal(doc.routes.length, 8);
      assert.ok(doc.routes.some((route: { unused: boolean }) => route.unused));
      const sidecar = JSON.parse(await fs.readFile(join(source, programId + ".program.json"), "utf8"));
      assert.equal(sidecar.nativeGpibSimulationScenario, scenario);
      const runId = String(i).repeat(32);
      programs.push({ id: programId, result: "Passed", runId, simulation: { programId, scenario, sha256 } });
      const folder = join(evidence, programId, "training-runs", runId);
      await fs.mkdir(folder, { recursive: true });
      await fs.writeFile(join(folder, "run.json"), JSON.stringify({
        planId: programId, runId, simulation: { mode: "native-gpib", scenario, digest: sha256 },
        result: "Passed", defaultReportKind: "status", reports: [{ kind: "status" }],
        executionScope: "full-suite", selection: { executionScope: "full-suite", changedStepIds: "" },
      }));
    }
    const batch = { schemaVersion: 2, batchId: "f".repeat(32), complete: true, result: "Passed", programs };
    const save = (edits = {}) => fs.writeFile(join(evidence, "smoke-receipt.json"), JSON.stringify({ ...batch, ...edits }));
    await save();
    await verifyScenarioSmoke(evidence, approvals);
    for (const invalid of [{ complete: false }, { schemaVersion: 1 }, { batchId: "" }, { runId: null }, { simulation: null }]) {
      await save(invalid);
      await assert.rejects(verifyScenarioSmoke(evidence, approvals), /Incomplete/);
    }
    programs[1].simulation.scenario = programs[0].simulation.scenario;
    await save();
    await assert.rejects(verifyScenarioSmoke(evidence, approvals), /Unverified/);
    programs[1].simulation.scenario = approvals[1].scenario;
    await save();
    const path = join(evidence, programs[1].id, "training-runs", programs[1].runId, "run.json");
    const record = JSON.parse(await fs.readFile(path, "utf8"));
    await fs.writeFile(path, JSON.stringify({ ...record, selection: undefined }));
    await assert.rejects(verifyScenarioSmoke(evidence, approvals), /Incorrect/);
    await fs.writeFile(path, JSON.stringify({ ...record, executionScope: "diagnostic-selection" }));
    await assert.rejects(verifyScenarioSmoke(evidence, approvals), /Incorrect/);
    record.simulation.digest = approvals[0].sha256;
    await fs.writeFile(path, JSON.stringify(record));
    await assert.rejects(verifyScenarioSmoke(evidence, approvals), /Incorrect/);
  } finally {
    await fs.rm(evidence, { recursive: true, force: true });
  }
});
