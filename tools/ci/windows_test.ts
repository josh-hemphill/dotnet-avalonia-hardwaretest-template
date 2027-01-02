import { test } from "node:test";
import { readFile } from "node:fs/promises";
import assert from "node:assert/strict";
import { main } from "./main.ts";
import { authoringFilter, authoringGroups, windowsSuites } from "./lib/windows.ts";

test("Windows partitions include core and blocking E2E on both profiles", async () => {
    assert.deepEqual(windowsSuites("fast"), ["windows", "windows-e2e", "windows-smoke"]);
    assert.deepEqual(windowsSuites("full"), [
        "windows", "windows-e2e", "windows-ui",
        "windows-authoring-build", "windows-authoring-library",
        "windows-authoring-workflows", "windows-authoring-other",
    ]);
    const parent = await readFile(new URL("../../.github/workflows/ci.yml", import.meta.url), "utf8");
    const suite = await readFile(new URL("../../.github/workflows/ci-suite.yml", import.meta.url), "utf8");
    assert.match(parent, /windows:\s+needs: policy\s+if: needs\.policy\.outputs\.heavy == 'true'\s+strategy:\s+fail-fast: false\s+matrix:\s+suite: .*fromJSON\(needs\.policy\.outputs\.windows_suites\)/);
    assert.match(parent, /needs: \[policy, windows, publish-win\]/);
    assert.match(suite, /if: inputs.suite == 'publish' && inputs.rid == 'win-x64'\s+env:\s+VISA_PREFLIGHT_RUNNER_KIND: .*\s+run: pnpm exec node tools\/ci\/windows-visa-preflight\.ts/);
    assert.match(suite, /windows-e2e\)\s+pnpm exec node tools\/ci\/main.ts test:e2e --rid "\$CI_RID"\s+;;/);
    assert.match(suite, /windows-smoke\)\s+.*test:host .*--profile windows-smoke --host-part smoke\s+.*test:authoring-ui .*--profile windows-smoke/);
    assert.match(suite, /windows-authoring-\*\)\s+.*test:host .*--host-part "\$\{CI_SUITE#windows-authoring-}"/);
    assert.match(suite, /name: Require blocking test results[\s\S]*?if \[\[ ! -s "\$result" \]\][\s\S]*?exit 1/);
    assert.match(suite, /name: diagnostics-.*inputs.suite/);
    assert.match(suite, /native-windows:\s+if: inputs.suite == 'windows'/);
});

test("Full Windows Authoring filters are disjoint and have an exact catch-all", () => {
    const names = authoringGroups.filter(group => group !== "other")
        .flatMap(group => authoringFilter(group).split("|"))
        .map(term => {
            assert.match(term, /^FullyQualifiedName~\.[a-zA-Z0-9]+Tests\.$/);
            return term.slice("FullyQualifiedName~".length);
        });
    assert.equal(new Set(names.map(name => name.toLowerCase())).size, names.length);
    assert.equal(authoringFilter("other"), names.map(name => "FullyQualifiedName!~" + name).join("&"));
    assert.throws(() => authoringFilter("unknown"));
});

test("A partition cannot silently narrow the wrong command or profile", async () => {
    for (const [task, profile, part] of [
        ["all", "full", "build"],
        ["test:host", "full", "smoke"],
        ["test:host", "fast", "other"],
        ["test:host", "windows-smoke", "library"],
        ["test:host", "full", "typo"],
        ["build", "full", "core"],
        ["build", "fast", "authoring"],
        ["test:host", "windows-smoke", "authoring"],
    ]) {
        await assert.rejects(
            main([task, "--rid", "win-x64", "--profile", profile, "--host-part", part]),
            /Invalid --host-part/,
        );
    }
});

test("local all cannot opt out of package qualification", async () => {
    await assert.rejects(main(["all", "--skip-provisioning-check"]), /requires build/);
});
