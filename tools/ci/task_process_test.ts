import { runCapture } from "./lib/run.ts";
import { fileURLToPath } from "node:url";
import { test } from "node:test";
import { readTextFile, writeTextFile, makeTempDir } from "./lib/fs.ts";
import * as fs from "node:fs/promises";
import { assertEquals, assertStringIncludes } from "./lib/assert.ts";
import * as path from "node:path";

test("authoring UI command failures remain fatal with advisory E2E enabled", async () => {
  const directory = await makeTempDir({ prefix: "ht-ci-failing-dotnet-" });
  try {
    const record = path.join(directory, "dotnet-args.json");
    const stub = path.join(directory, "dotnet.js");
    const shim = path.join(directory, "launch-dotnet.js");
    const recordLiteral = JSON.stringify(record);
    const stubLiteral = JSON.stringify(stub);
    await writeTextFile(
      stub,
      `import { writeFile } from "node:fs/promises";
await writeFile(${recordLiteral}, JSON.stringify(process.argv.slice(2)));
process.exit(23);
`,
    );
    // Redirect only dotnet while running the real CLI and subprocess helper.
    await writeTextFile(
      shim,
      `import childProcess from "node:child_process";
import { syncBuiltinESMExports } from "node:module";
const spawn = childProcess.spawn;
childProcess.spawn = (command, args, options) => command === "dotnet"
  ? spawn(process.execPath, [${stubLiteral}, ...args], options)
  : spawn(command, args, options);
syncBuiltinESMExports();
`,
    );
    const output = await runCapture([process.execPath,
      "--import", shim,
      fileURLToPath(new URL("./main.ts", import.meta.url)),
      "test:authoring-ui", "--rid", "linux-x64", "--advisory-e2e",
    ]);

    assertEquals(
      JSON.parse(await readTextFile(record)),
      [
        "test",
        "tests/HardwareTest.Authoring.UI.Tests/HardwareTest.Authoring.UI.Tests.csproj",
        "-c",
        "Release",
        "-r",
        "linux-x64",
        "--no-build",
        "--no-restore",
        "--logger",
        "trx;LogFileName=HardwareTest.Authoring.UI.Tests.trx",
        "--results-directory",
        path.resolve(
          fileURLToPath(
            new URL("../../artifacts/test-results/linux-x64", import.meta.url),
          ),
        ),
        "--",
        "RunConfiguration.TreatNoTestsAsError=true",
      ],
    );
    assertEquals(output.code, 1);
    assertStringIncludes(
      output.stderr,
      "Command failed (exit 23): dotnet test",
    );
  } finally {
    await fs.rm(directory, { recursive: true });
  }
});

test("Linux host partitions preserve the full inventory and fast Authoring filter", async () => {
  const directory = await makeTempDir({ prefix: "ht-ci-partitions-" });
  try {
    const shim = path.join(directory, "record.mjs");
    const record = path.join(directory, "commands.jsonl");
    await writeTextFile(shim, `
import childProcess from "node:child_process";
import { syncBuiltinESMExports } from "node:module";
import { appendFileSync } from "node:fs";
const spawn = childProcess.spawn;
childProcess.spawn = (command, args, options) => {
  if (command !== "dotnet") return spawn(command, args, options);
  appendFileSync(${JSON.stringify(record)}, JSON.stringify(args) + "\\n");
  return spawn(process.execPath, ["-e", ""], options);
};
syncBuiltinESMExports();
`);
    async function commands(...flags: string[]): Promise<string[][]> {
      await writeTextFile(record, "");
      const result = await runCapture([process.execPath, "--import", shim,
        fileURLToPath(new URL("./main.ts", import.meta.url)),
        "test:host", "--rid", "linux-x64", ...flags]);
      assertEquals(result.code, 0, result.stderr);
      return (await readTextFile(record)).trim().split("\n").map(line => JSON.parse(line));
    }
    const core = await commands("--host-part", "core");
    assertEquals(core.map(args => path.basename(args[1]!)), [
      "HardwareTest.StandaloneVisa.Tests.csproj", "HardwareTest.Tests.csproj",
    ]);
    for (const profile of ["fast", "full"]) {
      const authoring = await commands("--host-part", "authoring", "--profile", profile);
      assertEquals([...core, ...authoring], await commands("--profile", profile));
      assertEquals(authoring.length, 1);
      assertEquals(path.basename(authoring[0]![1]!), "HardwareTest.Authoring.Tests.csproj");
      assertEquals(authoring[0]!.includes("Category!=AuthoringIntegration"), profile === "fast");
    }
  } finally {
    await fs.rm(directory, { recursive: true, force: true });
  }
});

test("CI builds narrow graphs only for their intended suites and publishes independently", { skip: process.platform === "win32" }, async () => {
  const yaml = await readTextFile(new URL("../../.github/workflows/ci-suite.yml", import.meta.url));
  const build = yaml.split("id: build\n")[1]!.split("\n      - name:")[0]!;
  assertStringIncludes(build, "if: inputs.suite != 'publish'");
  const script = build.split("run: |\n")[1]!;
  const common = "exec node tools/ci/main.ts build --rid ";
  const targeted = "dotnet build tests/HardwareTest.";
  for (const [suite, expected] of Object.entries({
    host: common + "linux-x64 --skip-provisioning-check --host-part authoring",
    ui: common + "linux-x64 --skip-provisioning-check",
    vm: common + "linux-x64 --skip-provisioning-check",
    quality: common + "linux-x64",
    windows: common + "win-x64",
    "windows-smoke": common + "win-x64 --skip-provisioning-check",
    "windows-authoring-build": common + "win-x64 --skip-provisioning-check --host-part build",
    "windows-ui": targeted + "Authoring.UI.Tests/HardwareTest.Authoring.UI.Tests.csproj -c Release -r win-x64",
    "windows-e2e": targeted + "E2E.Tests/HardwareTest.E2E.Tests.csproj -c Release -r win-x64",
  })) {
    const result = await runCapture(["bash", "-c", `
      pnpm() { echo "$@"; }
      dotnet() { echo dotnet "$@"; }
      ${script}
    `], {env: {CI_SUITE: suite, CI_RID: suite.startsWith("windows") ? "win-x64" : "linux-x64"}});
    assertEquals(result.code, 0, result.stderr);
    assertEquals(result.stdout.trim(), expected, suite);
  }
  const publish = yaml.split("- name: Publish and verify")[1]!.split("\n      - name:")[0]!;
  assertStringIncludes(publish, "if: inputs.suite == 'publish'");
  assertStringIncludes(publish, 'main.ts publish --rid "$CI_RID"\n          pnpm exec node tools/ci/main.ts verify --rid "$CI_RID"');
});
