import { strict as assert } from "node:assert";
import * as fs from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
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
