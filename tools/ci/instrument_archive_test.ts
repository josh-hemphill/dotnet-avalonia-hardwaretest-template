import test from "node:test";
import { execFile } from "node:child_process";
import { promisify } from "node:util";
import { fileURLToPath } from "node:url";

test("portable candidate archive structure rejects local-header and type aliases", async () => {
    await promisify(execFile)("python", [
        fileURLToPath(new URL("test_instrument_archive.py", import.meta.url)),
    ]);
});
