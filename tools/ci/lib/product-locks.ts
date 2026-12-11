import * as fs from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, join, relative } from "node:path";

const buildDirectories = new Set([".git", "artifacts", "bin", "obj", "node_modules"]);

export async function snapshotProductLocks(root: string) {
    const locks = new Map<string, Buffer>();
    for await (const file of fs.glob("**/packages*.lock.json", {
        cwd: root,
        exclude: path => path.split(/[\\/]/).some(part => buildDirectories.has(part)),
    })) {
        const path = join(root, file);
        if (!(await fs.lstat(path)).isFile()) throw new Error(`Expected a regular lockfile: ${path}`);
        locks.set(file.replaceAll("\\", "/"), await fs.readFile(path));
    }
    return locks;
}

function sameLocks(left: Map<string, Buffer>, right: Map<string, Buffer>): boolean {
    return left.size === right.size && [...left].every(([name, bytes]) => right.get(name)?.equals(bytes));
}

export async function refreshProductLocks(product: string, source: string, restore: (stagedProduct: string) => Promise<void>) {
    const original = await snapshotProductLocks(product);
    const upstream = await snapshotProductLocks(source);
    const scratch = await fs.mkdtemp(join(tmpdir(), "hardwaretest-product-locks-"));
    try {
        const staged = join(scratch, "product");
        await fs.cp(product, staged, {
            recursive: true,
            filter: path => !relative(product, path).split(/[\\/]/).some(part => buildDirectories.has(part)),
        });
        await restore(staged);
        if (!sameLocks(upstream, await snapshotProductLocks(source))) {
            throw new Error("Restore changed the pinned HardwareTest lock graph.");
        }
        const updated = await snapshotProductLocks(staged);
        if (!updated.size || [...original.keys()].some(file => !updated.has(file))) {
            throw new Error("Restore did not retain the existing product lock graph.");
        }
        if (!sameLocks(original, await snapshotProductLocks(product))) {
            throw new Error("Product lock files changed during restore.");
        }

        const written: string[] = [];
        async function replace(file: string, bytes: Buffer) {
            const target = join(product, file);
            const temporary = await fs.mkdtemp(join(dirname(target), ".lock-refresh-"));
            try {
                const pending = join(temporary, "lock.json");
                await fs.writeFile(pending, bytes);
                await fs.rename(pending, target);
            } finally {
                await fs.rm(temporary, { recursive: true, force: true });
            }
        }
        try {
            for (const [file, bytes] of updated) {
                if (original.get(file)?.equals(bytes)) continue;
                await replace(file, bytes);
                written.push(file);
            }
        } catch (error) {
            const failures = [error];
            for (const file of written.reverse()) {
                try {
                    const before = original.get(file);
                    if (before) await replace(file, before);
                    else await fs.rm(join(product, file));
                } catch (rollback) {
                    failures.push(rollback);
                }
            }
            throw new AggregateError(failures, "Could not publish the refreshed product locks.");
        }
        return written.sort();
    } finally {
        await fs.rm(scratch, { recursive: true, force: true, maxRetries: 5 });
    }
}
