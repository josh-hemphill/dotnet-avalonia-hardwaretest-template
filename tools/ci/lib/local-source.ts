import * as fs from "node:fs/promises";
import { isAbsolute, join } from "node:path";
import { run, runCapture } from "./run.ts";

const localGit = { GIT_NO_REPLACE_OBJECTS: "1", GIT_NO_LAZY_FETCH: "1" };
export const commitPattern = /^[a-f0-9]{40}$/;

export async function localGitValue(root: string, args: string[]): Promise<string> {
    const result = await runCapture(["git", ...args], { cwd: root, env: localGit });
    if (result.code !== 0) throw new Error(result.stderr.trim() || "Cannot read the local Git checkout.");
    return result.stdout.trim();
}

/** Extract only committed source bytes. The caller owns the empty scratch directory. */
export async function exportLocalSource(checkout: string, commit: string, stage: string): Promise<string> {
    if (!commitPattern.test(commit)) throw new Error("Supply the full approved HardwareTest Git commit.");
    const object = await runCapture(["git", "cat-file", "-t", commit], { cwd: checkout, env: localGit });
    if (object.code !== 0 || object.stdout.trim() !== "commit") {
        throw new Error(`Pinned HardwareTest commit ${commit} is not available as a commit in the local checkout: ${checkout}`);
    }
    const objects = await localGitValue(checkout, ["rev-parse", "--path-format=absolute", "--git-path", "objects"]);
    if (!isAbsolute(objects) || /[\r\n]/.test(objects)) throw new Error("Invalid local Git object directory.");

    // Git archive otherwise reads uncommitted info/attributes from the supplied repository.
    const gitDir = join(stage, "export.git");
    const attributes = join(stage, "empty-attributes");
    await fs.writeFile(attributes, "");
    const isolatedGit = { ...localGit, GIT_ATTR_NOSYSTEM: "1" };
    await run(["git", "init", "--bare", "--template=", gitDir], { cwd: stage, env: isolatedGit });
    await fs.writeFile(join(gitDir, "objects", "info", "alternates"), objects + "\n");
    const root = join(stage, "checkout");
    await fs.mkdir(root);
    const tree = join(stage, "checkout.tar");
    await run([
        "git", `--git-dir=${gitDir}`, "-c", `core.attributesFile=${attributes}`,
        "archive", "--format=tar", `--output=${tree}`, commit,
    ], { cwd: stage, env: isolatedGit });
    const tar = process.platform === "win32"
        ? join(process.env.SystemRoot ?? "C:\\Windows", "System32", "tar.exe")
        : "tar";
    await run([tar, "-xf", tree, "-C", root]);
    await fs.unlink(tree);
    return root;
}
