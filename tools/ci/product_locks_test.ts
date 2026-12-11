import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { refreshProductLocks } from "./lib/product-locks.ts";

test("refresh publishes only product lockfiles after the scratch restore succeeds", async () => {
    const root = await fs.mkdtemp(join(tmpdir(), "product-locks-test-"));
    try {
        const product = join(root, "Product Worktree");
        const source = join(root, "HardwareTest");
        await fs.mkdir(join(product, "Tests"), { recursive: true });
        await fs.mkdir(source);
        const lock = join(product, "packages.lock.json");
        const upstream = join(source, "packages.lock.json");
        await fs.writeFile(lock, "old-product");
        const committed = '{\n  "version": 1,\n  "dependencies": {}\n}\n';
        await fs.writeFile(upstream, committed);
        const restore = async (staged: string) => {
            assert.notEqual(staged, product);
            await fs.writeFile(join(staged, "packages.lock.json"), "new-product");
            await fs.writeFile(join(staged, "Tests", "packages.lock.json"), "tests");
        };
        await assert.rejects(refreshProductLocks(product, source, async staged => {
            await restore(staged);
            throw new Error("restore rejected");
        }, async () => assert.fail("verification ran after a failed refresh")), /restore rejected/);
        assert.equal(await fs.readFile(lock, "utf8"), "old-product");
        await assert.rejects(fs.stat(join(product, "Tests", "packages.lock.json")), { code: "ENOENT" });
        assert.deepEqual(await refreshProductLocks(product, source, async staged => {
            await restore(staged);
            await fs.writeFile(upstream, '{\r\n  "dependencies": {},\r\n  "version": 1\r\n}\r\n');
        }, async staged => {
            assert.equal(await fs.readFile(upstream, "utf8"), committed);
            assert.equal(await fs.readFile(join(staged, "packages.lock.json"), "utf8"), "new-product");
        }), ["Tests/packages.lock.json", "packages.lock.json"]);
        assert.equal(await fs.readFile(lock, "utf8"), "new-product");
        assert.equal(await fs.readFile(upstream, "utf8"), committed);
        await assert.rejects(refreshProductLocks(product, source, restore, async staged => {
            await fs.writeFile(join(staged, "packages.lock.json"), "rewritten-during-verification");
        }), /Locked restore changed the refreshed product lock files/);
        assert.equal(await fs.readFile(lock, "utf8"), "new-product");
        await assert.rejects(refreshProductLocks(product, source, async staged => {
            await fs.writeFile(join(staged, "packages.lock.json"), "unexpected");
            await fs.writeFile(upstream, '{"version": 2, "dependencies": {}}');
        }, async () => assert.fail("verification ran against changed pins")), /pinned HardwareTest lock graph: packages.lock.json/);
        assert.equal(await fs.readFile(lock, "utf8"), "new-product");
    } finally {
        await fs.rm(root, { recursive: true, force: true });
    }
});
