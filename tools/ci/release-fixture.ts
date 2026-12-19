import * as fs from "node:fs/promises";
import { join } from "node:path";
import { run } from "./lib/run.ts";

export const hostedRelease = process.env.GITHUB_ACTIONS === "true"
    && process.env.RELEASE_FIXTURE_RUNNER_KIND === "github-hosted";

// Persistent machines use administrator-provided approvals.
export async function releaseFixture(root: string, scratch: string, ...args: string[]) {
    if (hostedRelease) {
        await run(["python", join(root, "tools", "ci", "release-policy.py"), scratch, ...args], { cwd: root });
    }
}

export async function smokeStation(root: string, scratch: string, installed: string) {
    if (!hostedRelease) return installed;
    await releaseFixture(root, scratch, "station", installed);
    return await fs.readFile(join(scratch, "fixture-station.txt"), "utf8");
}
