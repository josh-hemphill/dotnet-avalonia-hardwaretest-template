import * as fs from "node:fs/promises";
import { join } from "node:path";
import { run } from "./run.ts";

export async function publishApplications(
  root: string,
  rid: string,
  configuration: string,
  output: string,
  properties: string[] = [],
  env?: Record<string, string>,
): Promise<void> {
  await fs.mkdir(output, { recursive: true });
  for (
    const [project, directory, selfContained] of [
      ["HardwareTest", output, true],
      ["HardwareTest.Authoring", join(output, "authoring"), true],
      ["HardwareTest.OpenTap.Host", join(output, "tooling", "host"), false],
      ["HardwareTest.OpenTap.Worker", join(output, "tooling", "worker"), false],
      ["HardwareTest.PlanValidate", join(output, "tooling", "validate"), false],
      ["HardwareTest.Deploy", join(output, "tooling", "deploy"), true],
    ] as const
  ) {
    await run([
      "dotnet",
      "publish",
      join("src", project),
      "-c",
      configuration,
      "-r",
      rid,
      "--self-contained",
      String(selfContained),
      "-p:PublishAot=false",
      "-o",
      directory,
      ...properties,
    ], { cwd: root, env });
  }
}
