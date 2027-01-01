// Optional browser integration. Only the test runner needs Playwright.
const { chromium } = require("playwright");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const output = path.resolve(
    process.argv[2] || path.join(__dirname, "../../../artifacts/procedure-review-tests"),
);
const app = path.resolve(process.argv[3] || path.join(__dirname, "../../../artifacts/procedure-review"));
const example = JSON.parse(fs.readFileSync(path.join(app, "example.review.json")));
fs.mkdirSync(output, { recursive: true });
// Runs in the page. Lists visible text below the 4.5 to 1 contrast minimum.
function faint() {
    const rgb = (value) => value.match(/[\d.]+/g).map(Number);
    const level = (value) => {
        const [r, g, b] = rgb(value).map((c) =>
            c / 255 <= 0.04045 ? c / 255 / 12.92 : ((c / 255 + 0.055) / 1.055) ** 2.4,
        );
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    };
    const failures = new Set();
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    while (walker.nextNode()) {
        const el = walker.currentNode.parentElement;
        if (!walker.currentNode.data.trim() || !el.checkVisibility() || el.closest(":disabled,script")) continue;
        let under = el;
        while (under && rgb(getComputedStyle(under).backgroundColor)[3] === 0) under = under.parentElement;
        const pair = [
            getComputedStyle(el).color,
            getComputedStyle(under || document.documentElement).backgroundColor,
        ];
        const [low, high] = pair.map(level).sort((a, b) => a - b);
        const ratio = (high + 0.05) / (low + 0.05);
        if (ratio < 4.5)
            failures.add([ratio.toFixed(2), ...pair, el.tagName, el.className, walker.currentNode.data.trim()].join(" | "));
    }
    return [...failures];
}
async function run(browser, part) {
    const ctx = await browser.newContext({ viewport: { width: 1366, height: 900 }, offline: true });
    const p = await ctx.newPage();
    const url = "http://localhost:4228/";
    const errors = [];
    ctx.on("page", (page) => page.on("pageerror", (e) => errors.push(e.message)));
    p.on("pageerror", (e) => errors.push(e.message));
    // A fixed local origin permits IndexedDB. Fulfill only the packaged HTML with
    // networking disabled, including on reload. Any subresource request fails.
    await ctx.route("**/*", (route) => {
        if (route.request().url() !== url) {
            errors.push(route.request().url());
            return route.abort();
        }
        return route.fulfill({ path: path.join(app, "index.html"), contentType: "text/html" });
    });
    ctx.setDefaultTimeout(4500);
    async function shot(name) {
        await p.waitForFunction(() => !busy);
        await p.evaluate(() => window.scrollTo(0, 0));
        await p.screenshot({
            path: path.join(output, name + ".png"),
            fullPage: true,
            style: "#toast{visibility:hidden}",
        });
        assert(await p.evaluate(() => document.documentElement.scrollWidth <= innerWidth), name);
        // Every captured screen must stay readable in both themes.
        for (const theme of ["dark", "light"]) {
            await p.evaluate((theme) => (document.documentElement.dataset.theme = theme), theme);
            if (theme === "dark")
                await p.screenshot({ path: path.join(output, name + "-dark.png"), fullPage: true });
            assert.deepEqual(await p.evaluate(faint), [], name + " · " + theme);
        }
        console.log(name, await p.locator("h1").innerText());
    }
    const click = async (name, page = p) => page.getByRole("button", { name, exact: true }).click();
    const row = async (name) => p.locator("button.row").filter({ hasText: name }).first().click();
    const fill = (key, value) => p.fill('[name="' + key + '"]', value);
    const back = () => click("Checklist");
    const close = () => click("Close dialog");
    const submit = async (name) => {
        await click(name);
        await p.locator("dialog").waitFor({ state: "hidden" });
    };
    const action = async (name) => {
        await click("Test actions");
        await click(name);
    };
    async function confirm() {
        await click("Mark reviewed & next");
        await fill("actor", "A. Reviewer");
        await submit("Confirm review");
    }
    const pack = (data) => ({
        name: "review.json",
        mimeType: "application/json",
        buffer: Buffer.from(JSON.stringify(data)),
    });
    async function refresh(data, success = true) {
        await click("Import agent draft");
        await p.selectOption("[name=into]", "current");
        await p.setInputFiles("[name=file]", pack(data));
        await click("Import draft");
        await p
            .locator(success ? "dialog" : ".dialogError")
            .waitFor({ state: success ? "hidden" : "visible" });
    }
    async function download(name) {
        await click("Export");
        const [dl] = await Promise.all([p.waitForEvent("download"), click(name)]);
        return fs.readFileSync(await dl.path(), "utf8");
    }
    const inDialog = (name) => p.locator("dialog").getByRole("button", { name, exact: true }).click();
    const groups = async () =>
        (await p.locator("details.group summary").allInnerTexts()).map((s) => s.split("\n")[0]);
    async function restore(data) {
        await click("Projects");
        await inDialog("Open a file");
        await p.setInputFiles("[name=file]", pack(data));
        await inDialog("Open");
        await p.locator("dialog button", { hasText: "Restore as copy" }).waitFor();
        assert.ok(await p.evaluate(() => dialog.contains(document.activeElement)));
        await submit("Restore as copy");
    }
    // A collection from names and drafts, through review and export, to a second
    // import of its single file. Starts and ends on an empty start page.
    async function collections() {
        const heading = (name) => p.locator("h1", { hasText: name }).waitFor();
        const suite = (id, change = () => {}) => {
            const data = structuredClone(example);
            data.project = id;
            change(data);
            return { ...pack(data), name: id + ".json" };
        };
        const table = async () =>
            (await p.locator(".suites tbody tr").allInnerTexts()).map((s) => s.split(/\s*[\t\n]\s*/));
        const load = async (...chosen) => {
            await click("Import files");
            await p.setInputFiles("[name=file]", chosen);
            await inDialog("Import");
        };
        const results = async () => {
            await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
            const text = await p.innerText("dialog");
            await close();
            return text;
        };
        const grab = async (name) => {
            await click("Export");
            const [dl] = await Promise.all([p.waitForEvent("download"), inDialog(name)]);
            return { name: dl.suggestedFilename(), bytes: fs.readFileSync(await dl.path()) };
        };
        await p.locator("[data-action=newcollection]").click();
        await fill("name", "Rack 4 audit");
        await fill("auditor", "A. Auditor");
        await fill("names", "Power Supply\nCalibration");
        await submit("Create collection");
        await load(
            suite("power-supply"),
            suite("signals"),
            { ...pack({ format: "other" }), name: "wrong.json" },
        );
        await p.waitForSelector("dialog h3");
        await shot("import-results");
        assert.match(await results(), /2 new · 0 updated · 0 unchanged · 1 not loaded[^]*Calibration/);
        assert.deepEqual(
            (await table()).map((r) => r.slice(0, 2)),
            [
                ["Power Supply", "Not started"],
                ["Calibration", "No draft yet"],
                ["signals", "Not started"],
            ],
        );
        await click("Resume review");
        await heading("Check loaded output");
        await click("Resolve question");
        await fill("answer", "CR-1");
        await submit("Save decision");
        await click("Mark reviewed & next");
        assert.equal(await p.inputValue("[name=actor]"), "A. Auditor");
        await submit("Confirm review");
        await row("Check loaded");
        await action("Record a finding");
        await fill("text", "Settling time was undocumented");
        await submit("Save finding");
        assert.equal(await p.locator("[data-action=reopen]").count(), 1);
        await p.reload();
        await p.waitForSelector(".reader");
        await back();
        await heading("Power Supply");
        await shot("suite");
        await click("Rack 4 audit");
        await heading("Rack 4 audit");
        assert.match((await table())[0].join("|"), /In progress\|1 of 2/);
        await p.reload();
        await p.waitForSelector(".suites");
        await click("Notes and details");
        await fill("summary", "Rack 4 only");
        await submit("Save");
        await shot("collection");
        await p.selectOption("#suiteFilter", "No draft yet");
        assert.equal((await table()).length, 1);
        await click("Findings · 1");
        assert.match(await p.innerText(".group"), /Settling time[^]*Power Supply/);
        await click("Open questions · 3");
        await shot("collection-questions");
        await p.locator(".group .row").last().click();
        await heading("Compare paired voltage results");
        await back();
        await click("Rack 4 audit");
        // Refreshing drafts reopens only what changed.
        await load(
            suite("power-supply", (d) => (d.tests[0].configuration = "75 Ω")),
            suite("signals"),
        );
        assert.match(await results(), /0 new · 1 updated · 1 unchanged[^]*1 review reopened/);
        // Work saved in another tab since this overview was drawn is in both exports.
        const second = await ctx.newPage();
        const elsewhere = async (text) => {
            await second.goto(url);
            await second.waitForSelector(".suites");
            await second.evaluate(async (text) => {
                await loadProject(audit.data.suites.find((s) => s.name === "signals").project);
                await commit({ type: "evidence", kind: "Finding", id: 1, actor: "Second tab", text });
                await openCollection(audit.data.id);
            }, text);
        };
        await elsewhere("Saved in another tab");
        assert.equal(await p.locator("[data-action=tab]", { hasText: "Findings · 1" }).count(), 1);
        const book = await grab("Download Excel workbook");
        assert.equal(await p.locator("[data-action=tab]", { hasText: "Findings · 2" }).count(), 1);
        await elsewhere("Saved there again");
        assert.equal(book.name, "Rack_4_audit.review.xlsx");
        assert.equal(book.bytes.toString("latin1", 0, 2), "PK");
        fs.writeFileSync(path.join(output, book.name), book.bytes);
        const whole = await grab("Download collection file · JSON");
        assert.equal(whole.name, "Rack_4_audit.collection.json");
        assert.match(whole.bytes.toString(), /Saved in another tab[^]*Saved there again/);
        await second.close();
        const file = { name: whole.name, mimeType: "application/json", buffer: whole.bytes };
        const before = await table();
        // Delete everything, then restore the whole collection from its one file.
        const remove = async () => {
            await click("Collection actions");
            await inDialog("Delete collection");
            await p.check("[name=all]");
            await submit("Delete collection");
            await p.waitForSelector("button.choice");
            assert.equal((await p.evaluate(() => store.read())).length, 0);
        };
        await remove();
        const openFile = async (chosen = file) => {
            await p.locator("[data-action=openfile]").click();
            await p.setInputFiles("[name=file]", chosen);
            await inDialog("Open");
        };
        // A file with names only says so and leads to importing a folder of drafts.
        const bare = JSON.parse(whole.bytes);
        for (const s of bare.suites) delete s.project;
        await openFile(pack(bare));
        await p.locator("dialog", { hasText: "It has no drafts inside" }).waitFor();
        await shot("names-only");
        const folder = path.join(output, "drafts");
        fs.rmSync(folder, { recursive: true, force: true });
        fs.mkdirSync(path.join(folder, "more"), { recursive: true });
        const put = (name, data) => fs.writeFileSync(path.join(folder, name), JSON.stringify(data));
        const planOf = (id) => {
            const data = { ...structuredClone(example), project: id };
            for (const e of data.tests.flatMap((t) => t.excerpts)) {
                delete e.text;
                delete e.sha256;
            }
            return data;
        };
        put("a.json", { ...example, project: "power-supply" });
        put("a.plan.json", planOf("power-supply"));
        put("more/b.json", { ...example, project: "signals" });
        put("more/c.plan.json", planOf("calibration"));
        put("draft.json", { ...example, project: "x", tests: [] });
        put("more/draft.json", { ...example, project: "y", tests: [] });
        put("package.json", { name: "unrelated" });
        // A file from a newer app is refused, and the open collection stays as it was.
        const stored = () => p.evaluate(async () => JSON.stringify(await store.read()));
        const earlier = await stored();
        await inDialog("Import drafts");
        await p.setInputFiles("[name=file]", pack({ ...JSON.parse(whole.bytes), level: 99 }));
        await inDialog("Import");
        assert.match(await results(), /1 not loaded[^]*needs version 99[^]*this is version/);
        assert.equal(await stored(), earlier);
        await click("Projects");
        await inDialog("Open a file");
        await p.setInputFiles("[name=file]", pack({ ...JSON.parse(whole.bytes), level: 99 }));
        await inDialog("Open");
        await p.locator(".dialogError", { hasText: "needs version 99" }).waitFor();
        await shot("newer-file");
        await close();
        await click("Import files");
        await inDialog("Import");
        await p.locator(".dialogError", { hasText: "Choose files or a folder" }).waitFor();
        await shot("import-files");
        await p.setInputFiles("[name=folder]", folder);
        await inDialog("Import");
        const folderResult = await results();
        assert.match(folderResult, /2 new · 0 updated · 0 unchanged · 3 not loaded · 2 other files ignored[^]*c\.plan\.json[^]*Calibration/);
        for (const path of ["drafts/draft.json", "drafts/more/draft.json"]) assert.ok(folderResult.includes(path));
        assert.deepEqual(
            (await table()).map((r) => r.slice(0, 2)),
            [
                ["Power Supply", "Not started"],
                ["Calibration", "No draft yet"],
                ["signals", "Not started"],
            ],
        );
        // The same file as a copy takes the imported drafts along, then stands alone.
        const original = await p.evaluate(() => [audit.data.id, ...audit.projects.keys()]);
        await click("Projects");
        await inDialog("Open a file");
        const longTitle = "x".repeat(149);
        await p.setInputFiles("[name=file]", pack({ ...bare, name: longTitle + "🔋" }));
        await inDialog("Open");
        await p.selectOption("[name=into]", "copy");
        await inDialog("Continue");
        assert.match(await results(), /no draft for 2 suites: Power Supply, signals\. They were copied/);
        assert.equal(await p.evaluate(() => audit.data.name), longTitle + " (copy)");
        await heading(longTitle + " (copy)");
        assert.deepEqual(
            (await table()).map((r) => r[1]),
            ["Not started", "No draft yet", "Not started"],
        );
        const copied = await p.evaluate(() => [audit.data.id, ...audit.projects.keys()]);
        assert.equal(new Set([...original, ...copied]).size, 6);
        await click("Projects");
        await inDialog("Delete Rack 4 audit");
        await p.check("[name=all]");
        await inDialog("Delete collection");
        await p.waitForFunction(() => !busy);
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.equal((await table()).filter((r) => r[1] === "Not started").length, 2);
        await remove();
        await openFile();
        await inDialog("Load decisions");
        assert.match(await results(), /2 new · 0 updated/);
        assert.deepEqual(await table(), before);
        assert.equal(await p.evaluate(() => audit.data.summary), "Rack 4 only");
        // Finishing a suite leads to the next one with work left, and wraps around.
        const banner = p.locator(".finished");
        const clear = async () => {
            while (await p.locator("[data-action=resolve]").count()) {
                await p.locator("footer [data-action=resolve]").click();
                await fill("actor", "A. Auditor");
                await fill("answer", "CR-2");
                await submit("Save decision");
            }
        };
        await p.locator("[data-action=opensuite]", { hasText: "signals" }).click();
        await heading("signals");
        // A suite that nobody has started can be left for later.
        assert.equal(await banner.count(), 0);
        await click("Next suite");
        await heading("Check loaded output");
        assert.match(await p.innerText(".subject"), /Power Supply/);
        await clear();
        await click("Mark reviewed & next");
        await submit("Confirm review");
        await heading("Power Supply");
        assert.match(await banner.innerText(), /1 test left[^]*Next is signals, with 0 of 2 tests/);
        await shot("suite-waiting");
        await click("Resume review");
        await heading("Compare paired voltage results");
        await clear();
        await click("Mark reviewed & next");
        await submit("Confirm review");
        await heading("Power Supply");
        assert.match(await banner.innerText(), /Suite complete[^]*Next is signals, with 0 of 2 tests/);
        assert.equal(await p.evaluate(() => scrollY), 0);
        assert.equal(await p.locator("[data-action=resume]").count(), 0);
        await shot("suite-done");
        await click("Next suite");
        assert.match(await p.innerText(".subject"), /signals/);
        await clear();
        await click("Mark reviewed & next");
        await submit("Confirm review");
        await click("Resume review");
        await clear();
        await click("Mark reviewed & next");
        await submit("Confirm review");
        await heading("signals");
        assert.match(await banner.innerText(), /So is every other suite with a draft\. 1 suite has no draft yet/);
        const blankMessage = await p.evaluate(() => {
            const id = crypto.randomUUID();
            audit.data.suites.push({ id, name: "Empty", project: id });
            audit.projects.set(id, M.project("Empty"));
            try { return suiteDone(); }
            finally {
                audit.data.suites.pop();
                audit.projects.delete(id);
            }
        });
        assert.match(blankMessage, /1 suite has no tests yet\. 1 suite has no draft yet/);
        assert.doesNotMatch(blankMessage, /So is every other suite/);
        await shot("all-suites-done");
        await click("Back to overview");
        await p.waitForSelector(".suites");
        assert.deepEqual(
            (await table()).map((r) => r[1]),
            ["Complete", "No draft yet", "Complete"],
        );
        // The same file again finds nothing to change, and can open as a copy.
        await click("Projects");
        await inDialog("Open a file");
        await p.setInputFiles("[name=file]", file);
        await inDialog("Open");
        await inDialog("Continue");
        await inDialog("Load decisions");
        assert.match(await results(), /0 new · 0 updated · 2 unchanged/);
        await p.setViewportSize({ width: 390, height: 844 });
        await shot("collection-narrow");
        await p.setViewportSize({ width: 1366, height: 900 });
        // A failed save must leave every suite as it was.
        const held = await p.evaluate(async () => JSON.stringify(await store.read()));
        await p.evaluate(async () => {
            const x = await store.read("collection:" + audit.data.id);
            await store.save([{ id: x.id, expected: x.version, data: x.data, kind: x.kind }]);
        });
        await load(suite("power-supply"), suite("extra"));
        await p.locator(".dialogError").filter({ hasText: "Another tab" }).waitFor();
        await close();
        assert.equal(
            await p.evaluate(async () => (await store.read()).filter((x) => !x.kind).length),
            JSON.parse(held).filter((x) => !x.kind).length,
        );
        await p.reload();
        await p.waitForSelector(".suites");
        await click("Actions for signals");
        await inDialog("Remove from collection");
        await submit("Remove");
        await click("Projects");
        await p.locator("dialog .saved").filter({ hasText: "signals" }).waitFor();
        await close();
        await click("Add suites");
        await p.locator("dialog summary").click();
        await p.check("[name=project]");
        await inDialog("Add suites");
        await p.locator("dialog").waitFor({ state: "hidden" });
        assert.equal((await table()).length, 3);
        // A removed suite can take its review with it.
        await load(suite("extra"));
        await results();
        const total = await p.evaluate(async () => (await store.read()).length);
        await click("Actions for extra");
        await inDialog("Remove from collection");
        await p.check("[name=all]");
        await submit("Remove");
        assert.equal((await table()).length, 3);
        assert.equal(await p.evaluate(async () => (await store.read()).length), total - 1);
        // Rename the open collection, then manage others from the Projects list.
        const idle = () => p.waitForFunction(() => !busy);
        const rename = async (name) => {
            await fill("name", name);
            await inDialog("Rename");
            await idle();
        };
        const names = async () =>
            (await p.locator("dialog .saved .item").allInnerTexts()).map((s) => s.split(" · ")[0]).sort();
        await click("Collection actions");
        await inDialog("Rename collection");
        await rename("Rack 4 final");
        await heading("Rack 4 final");
        assert.equal(await p.evaluate(() => audit.data.summary), "Rack 4 only");
        // A second collection lists one of the same reviews and has one of its own.
        await p.evaluate(async () => {
            const [first] = audit.data.suites;
            const id = crypto.randomUUID();
            const copy = (await store.read(first.project)).data;
            // Its ID sorts before that of the open collection, which still has to stay open.
            const data = C.create("Broken", "", "", "00000000");
            data.suites.push({ ...first }, { ...first, id: "own", name: "Own", key: null, project: id });
            // This review cannot be replayed, so the collection cannot be opened.
            await store.save([
                { id, expected: 0, data: { ...copy, events: [{}] } },
                { id: "collection:00000000", expected: 0, data, kind: "collection" },
            ]);
        });
        await p.locator("[data-action=opensuite]").first().click();
        await heading("Power Supply");
        await click("Projects");
        await shot("saved-work");
        await p.locator("dialog [data-action=collection]").filter({ hasText: "Broken" }).click();
        await p.locator(".dialogError").filter({ hasText: /\S/ }).waitFor();
        await inDialog("Rename Broken");
        await rename("Still broken");
        assert.deepEqual(await names(), ["Rack 4 final", "Still broken"]);
        await inDialog("Rename Rack 4 final");
        await rename("Rack 4");
        assert.deepEqual(await names(), ["Rack 4", "Still broken"]);
        assert.match(await p.locator("main").textContent(), /Rack 4Power Supply/);
        // Only the review that no other collection lists can go with it.
        await inDialog("Delete Still broken");
        await p.locator("[name=all]").waitFor();
        assert.match(await p.innerText("dialog"), /Also delete the reviews for 1 suite\n/);
        await p.check("[name=all]");
        await inDialog("Delete collection");
        await idle();
        assert.deepEqual(await names(), ["Rack 4"]);
        assert.equal((await p.evaluate(() => store.read())).length, 3);
        // Deleting the collection around an open suite leaves that suite open.
        await inDialog("Delete Rack 4");
        await inDialog("Delete collection");
        await idle();
        assert.equal((await names()).length, 2);
        assert.equal(await p.evaluate(() => audit), undefined);
        const current = await p.evaluate(() => projectId);
        await p.locator('dialog [data-action=rename][data-arg="' + current + '"]').click();
        await rename("Power Supply, kept");
        assert.equal(await p.locator("h1").innerText(), "Power Supply, kept");
        await close();
        await p.reload();
        await heading("Power Supply, kept");
        await click("Projects");
        // Clean up what the deleted collection left behind. Nothing starts selected.
        await p.evaluate(async () => {
            const p = M.project("Unreviewed");
            M.apply(p, { type: "import", data: example });
            await store.put("left-1", 0, M.record(p));
            await store.put("left-2", 0, M.record(p));
        });
        await inDialog("Clean up");
        await p.locator("dialog fieldset").first().waitFor();
        await shot("clean-up");
        assert.equal(await p.locator("dialog input:checked").count(), 0);
        await inDialog("Delete selected");
        await p.locator(".dialogError", { hasText: "Select at least one" }).waitFor();
        await p.getByLabel("Drafts without review work").check();
        assert.equal(await p.locator("[name=project]:checked").count(), 2);
        await p.locator("[name=project]:checked").first().uncheck();
        assert.equal(await p.getByLabel("Drafts without review work").isChecked(), false);
        await p.getByLabel("Drafts without review work").check();
        await inDialog("Delete selected");
        await p.locator("dialog", { hasText: "Delete 2 projects?" }).waitFor();
        assert.match(await p.innerText("dialog"), /None of them has review work/);
        // A change in another tab stops the whole deletion.
        await p.evaluate(async () => {
            const x = await store.read("left-2");
            await store.put(x.id, x.version, x.data);
        });
        await inDialog("Delete");
        await p.locator(".dialogError", { hasText: "Another tab" }).waitFor();
        assert.equal((await p.evaluate(() => store.read())).length, 4);
        await close();
        await click("Projects");
        await inDialog("Clean up");
        await p.locator("dialog fieldset").first().waitFor();
        for (const box of await p.locator("dialog [data-all]").all()) await box.check();
        await inDialog("Delete selected");
        await p.locator("dialog", { hasText: "Delete 4 projects?" }).waitFor();
        assert.match(await p.innerText("dialog"), /2 of them have review work or edits:/);
        await inDialog("Delete");
        await p.waitForSelector("button.choice");
        assert.equal((await p.evaluate(() => store.read())).length, 0);
    }
    if (part === "omitted") {
        await p.goto(url);
        await p.locator("[data-action=openfile]").click();
        await p.setInputFiles("[name=file]", pack(example));
        await submit("Open");
        const partial = structuredClone(example);
        partial.tests.pop();
        for (const changed of [false, true]) {
            if (changed) partial.tests[0].name += " revised";
            await refresh(partial);
            const message = await p.innerText("#toast");
            assert.match(message, changed ? /Saved locally/ : /No decisions changed/);
            assert.match(message, /1 test missing from this draft, kept here/);
            assert.equal(await p.locator(".row").count(), 2);
        }
        await refresh({ ...example, project: example.project + "-other" });
        assert.equal(await p.innerText("#toast"), "Saved locally");
        assert.deepEqual(errors, []);
        console.log("PASS · refreshing one project reports only its omitted tests");
        return ctx.close();
    }
    if (part === "large") {
        const suites = Array.from({ length: 30 }, (_, n) => {
            const data = structuredClone(example);
            const base = data.tests[0];
            const caller = base.excerpts.find((e) => e.id === "caller");
            data.project = "suite-" + n;
            data.tests = Array.from({ length: 45 }, (_, i) => {
                const t = structuredClone(base);
                // Different in each test, since code that repeats is saved only once.
                const text = String(i).padEnd(24000, "x");
                t.excerpts.push({ ...caller, id: "long", from: 1000 + i, to: 1000 + i, text });
                return { ...t, id: "t" + i, name: "Test " + i };
            });
            return { id: "s" + n, name: "Suite " + n, draft: data };
        });
        const buffer = Buffer.from(
            JSON.stringify({ format: "hardwaretest-review-collection/1", id: "large", name: "Large audit", edited: new Date(0).toISOString(), suites }),
        );
        assert.ok(buffer.length > 30e6);
        const timed = async (what, limit, act) => {
            const from = Date.now();
            const result = await act();
            console.log("large · " + what + " · " + (Date.now() - from) + " ms");
            assert.ok(Date.now() - from < limit, what);
            return result;
        };
        ctx.setDefaultTimeout(30000);
        await p.goto(url);
        await p.locator("[data-action=openfile]").click();
        await p.setInputFiles("[name=file]", { name: "large.json", mimeType: "application/json", buffer });
        await timed("import " + (buffer.length / 1e6).toFixed(0) + " MB, 30 suites", 30000, async () => {
            await p.locator("dialog").getByRole("button", { name: "Open", exact: true }).click();
            await p.locator("dialog", { hasText: "30 new" }).waitFor();
        });
        await close();
        await timed("reload the overview", 20000, async () => {
            await p.reload();
            await p.locator("h1", { hasText: "Large audit" }).waitFor();
        });
        await timed("open a suite", 5000, async () => {
            await p.locator(".suites button", { hasText: "Suite 7" }).first().click();
            await row("Test 3");
            await p.locator(".context").waitFor();
        });
        await timed("save one entry", 5000, () =>
            p.evaluate(() => commit({ type: "evidence", kind: "Finding", id: view.id, actor: "Mel", text: "Large" })),
        );
        // Loading a draft reads the whole collection again, to check the ID and the size.
        await timed("load a newer draft inside a suite", 5000, () =>
            p.evaluate(() => {
                const data = structuredClone(project.events.find((e) => e.cmd.type === "import").cmd.data);
                data.tests[0].configuration = "Changed load";
                return commit({ type: "import", data });
            }),
        );
        const whole = await timed("export the collection", 20000, async () => {
            await p.evaluate(() => openCollection(audit.data.id));
            await click("Export");
            const [dl] = await Promise.all([p.waitForEvent("download"), click("Download collection file · JSON")]);
            return fs.readFileSync(await dl.path(), "utf8");
        });
        assert.equal(JSON.parse(whole).suites.filter((s) => s.project).length, 30);
        assert.ok(whole.length > 30e6);
        assert.deepEqual(errors, []);
        return ctx.close();
    }
    if (["unicodebook", "unicodemenus", "singleexports", "longexports", "prefixexports", "signexports"].includes(part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const prefix = "Power Supply ".repeat(10);
        const distinct = part === "prefixexports" || part === "signexports";
        const labels = part === "longexports" ? Array(2).fill(prefix.trim()) :
            part === "prefixexports" ? [prefix + "A", prefix + "B"] :
            part === "signexports" ? ["+5 V rail", "−5 V rail"] : ["10 Ω", "10 Ω"];
        if (part === "unicodebook") labels.push("Load 10 µA", "Load 10 μA", "Load 10 V", "Load 10\u00a0V");
        const ids = await p.evaluate(async (labels) => {
            const pair = labels.map((name, i) => {
                const value = M.project("Template");
                M.apply(value, { type: "add", names: ["Measure"], group: "Base" });
                M.apply(value, { type: "flag", id: 1, text: "Range?", owner: "Kim" });
                M.apply(value, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Clipped board " + i });
                return ["board" + i, value];
            });
            const data = C.attach(C.create("Rack"), new Map(), pair);
            data.suites.forEach((s, i) => C.renameSuite(s, labels[i], pair[i][1]));
            for (const [id, value] of pair) await store.put(id, 0, M.record(value));
            await saveCollection(data, [], { version: 0 });
            await openCollection(data.id);
            return data.suites.map((s) => s.id);
        }, labels);
        if (part.endsWith("exports")) {
            const rack = await p.evaluate(() => audit.data.id);
            for (const [j, name] of labels.entries()) {
                await p.reload();
                await p.waitForSelector(".suites");
                await p.locator(".suites [data-action=opensuite]").nth(j).click();
                const title = distinct ? name : name + " [" + ids[j] + "]";
                const get = async (label) => {
                    await click("Export");
                    const [download] = await Promise.all([p.waitForEvent("download"), inDialog(label)]);
                    if (part !== "singleexports" && !label.includes("JSON"))
                        assert.ok(download.suggestedFilename().startsWith("row-" + (j + 1) + "-"), download.suggestedFilename());
                    return fs.readFileSync(await download.path(), "utf8");
                };
                const book = await get("Download Excel workbook");
                assert.ok(book.includes(title));
                assert.ok(!book.includes(ids[1 - j]));
                assert.ok(book.includes("Clipped board " + j) && !book.includes("Clipped board " + (1 - j)));
                const handoff = await get("Download full checklist handoff · Text");
                assert.equal(handoff.split("\n")[0], title);
                assert.ok(handoff.includes("Clipped board " + j) && !handoff.includes("Clipped board " + (1 - j)));
                const backup = JSON.parse(await get("Download project backup · JSON"));
                assert.equal(backup.name, name);
                await p.evaluate((id) => openCollection(id), rack);
            }
        } else if (part === "unicodebook") {
            for (const reverse of [false, true]) {
                if (reverse) await p.evaluate(async () => {
                    const data = structuredClone(audit.data);
                    data.suites.reverse();
                    await saveCollection(data, [], audit);
                    await openCollection(data.id);
                });
                await click("Export");
                const [download] = await Promise.all([p.waitForEvent("download"), click("Download Excel workbook")]);
                const sheets = fs.readFileSync(await download.path(), "utf8").match(/<sheetData>.*?<\/sheetData>/gs);
                for (const i of [0, 1, 2, 3, 5]) {
                    const positions = labels.map((name, j) => sheets[i].indexOf(name + " [" + ids[j] + "]"));
                    assert.ok(positions.every((n) => n >= 0), JSON.stringify({ i, positions }));
                    assert.equal(positions[0] > positions[1], reverse);
                }
            }
        } else {
            const original = await p.evaluate(() => store.read());
            const title = labels[1] + " · row 2 [" + ids[1] + "]";
            for (const action of ["Load a newer draft or backup", "Rename", "Remove from collection"]) {
                await p.locator(".suites [data-action=suitemenu]").nth(1).click();
                assert.equal(await p.innerText("#dialogTitle"), title);
                await inDialog(action);
                assert.ok((await p.innerText("dialog")).includes(title));
                await inDialog("Cancel");
            }
            assert.deepEqual(await p.evaluate(() => store.read()), original);
            for (const tab of ["Open questions · 2", "Findings · 2"]) {
                await click(tab);
                assert.ok((await p.locator("button.row").nth(1).innerText()).includes(title));
            }
            await p.locator("button.row").nth(1).click();
            assert.ok((await p.innerText(".subject")).includes(title));
            await back();
            assert.equal(await p.innerText("h1"), title);
        }
        assert.deepEqual(errors, []);
        console.log("PASS · equivalent suite names keep their identity · " + part);
        return ctx.close();
    }
    if (part === "attachsigned" || part === "attachsignedreverse" || part === "copyactions") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const ids = ["board-a", "board-b"];
        const actors = part.endsWith("reverse") ? ["Lee", "Mel"] : ["Mel", "Lee"];
        const expected = await p.evaluate(async ({ ids, actors, copies }) => {
            const rack = C.expect(C.create("Rack"), ["Meter"]);
            for (const [index, id] of ids.entries()) {
                const value = M.project("Meter");
                M.apply(value, { type: "add", names: ["Check " + id], group: "Own" });
                const legacy = { file: "meter.py", revision: "v3", text: "read()", from: 1 };
                M.apply(value, { type: "edit", id: 1, name: "Check " + id, group: "Own", intent: "Read", config: "",
                    depends: [], legacy, target: { ...legacy, file: "Meter.cs" } });
                if (copies) {
                    const copy = C.attach(C.create("Rack (copy)", "", "", "copy-" + index), new Map(), [[id, value]]);
                    await store.put(id, 0, M.record(value));
                    await saveCollection(copy, [], { version: 0 });
                    if (index) continue;
                }
                M.apply(value, { type: "review", id: 1, actor: actors[index] });
                if (copies) await store.save([{ id, expected: (await store.read(id)).version, data: M.record(value) }]);
                else await store.put(id, 0, M.record(value));
            }
            await saveCollection(rack, [], { version: 0 });
            await openCollection(rack.id);
            return rack.suites[0].id;
        }, { ids, actors, copies: part === "copyactions" });
        const before = await p.evaluate(() => store.read());
        if (part === "copyactions") {
            for (const id of ["copy-0", "copy-1"]) {
                const title = "Rack (copy) [" + id + "]";
                for (const action of ["Rename", "Delete"]) {
                    await click("Projects");
                    await p.locator("dialog [data-action=collection]").first().waitFor();
                    const list = await p.locator("dialog [data-action=collection]").allInnerTexts();
                    assert.ok(list.some((x) => x.includes(title + " · 1 suite · Last saved")), list.join(" / "));
                    await inDialog(action + " " + title);
                    await p.waitForFunction(() => !busy);
                    assert.ok((await p.innerText("dialog")).includes("Collection ID · [" + id + "]"));
                    if (action === "Delete") assert.equal(await p.isChecked('[name=all]'), false);
                    await close();
                }
                await click("Projects");
                await p.locator("dialog [data-action=collection]").filter({ hasText: title }).click();
                await p.locator("dialog").waitFor({ state: "hidden" });
                assert.ok((await p.innerText(".page")).includes("Collection ID · [" + id + "]"));
                assert.equal((await p.innerText(".suites")).includes("Mel"), id === "copy-0");
                const book = await download("Download Excel workbook");
                assert.ok(book.includes(">Collection ID<") && book.includes(">" + id + "<"));
            }
            assert.deepEqual(await p.evaluate(() => store.read()), before);
            assert.deepEqual(errors, []);
            console.log("PASS · identify collection copies before opening, renaming and deleting");
            return ctx.close();
        }
        for (const accept of [false, true]) {
            await click("Add suites");
            await p.locator("dialog summary").click();
            for (const id of [...ids].reverse()) await p.check('[name=project][value="' + id + '"]');
            await inDialog("Add suites");
            await p.locator("#dialogTitle", { hasText: "Confirm suite matches" }).waitFor();
            const cards = await p.locator("dialog .card").allInnerTexts();
            assert.equal(cards.length, 2, cards.join(" / "));
            for (const [i, id] of ids.entries()) {
                assert.ok(cards[i].includes("Saved project · [" + id + "]"), cards[i]);
                assert.ok(cards[i].includes("Expected suite · Meter · row " + (i + 1) + " [" + (i ? "" : expected + "]")), cards[i]);
                assert.ok(cards[i].includes("Includes sign-offs"), cards[i]);
            }
            await inDialog(accept ? "Use these matches" : "Cancel");
            await p.locator("dialog").waitFor({ state: "hidden" });
            if (!accept) assert.deepEqual(await p.evaluate(() => store.read()), before);
        }
        await p.reload();
        await p.waitForSelector(".suites");
        const rows = await p.evaluate(() => audit.data.suites.map((s) =>
            [s.id, s.project, audit.projects.get(s.project).tests[0].review.actor]));
        assert.equal(rows[0][0], expected);
        const workbook = await download("Download Excel workbook");
        const lines = workbook.match(/<row\b[^>]*>.*?<\/row>/gs);
        for (const [i, [suite, id, actor]] of rows.entries()) {
            assert.deepEqual([id, actor], [ids[i], actors[i]]);
            const signed = lines.filter((r) => r.includes(">" + actor + "<"));
            assert.ok(signed.length && signed.every((r) => r.includes("Meter [" + suite + "]")));
        }
        assert.deepEqual(errors, []);
        console.log("PASS · confirm each saved project against its suite before attaching · " + part);
        return ctx.close();
    }
    if (part === "spacedtwins" || part === "savedtwins" || part === "orphantwins") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const peer = await p.evaluate(async (example) => {
            const data = C.expect(C.create("Rack"), ["Power Supply", "Spare"]);
            C.renameSuite(data.suites[1], "Power  Supply");
            const signed = M.project("Power Supply");
            const tests = [{ ...example.tests[0], notes: [] }];
            M.apply(signed, { type: "import", data: { ...example, project: "peer", tests } });
            M.apply(signed, { type: "review", id: 1, actor: "Lee" });
            await store.save([{ id: "peer", expected: 0, data: M.record(signed) },
                { id: "manual", expected: 0, data: M.record(M.project("Power  Supply")) }]);
            await saveCollection(data, [], { version: 0 });
            await openCollection(data.id);
            return M.record(signed);
        }, example);
        const before = await p.evaluate(() => store.read());
        if (part === "orphantwins") {
            await click("Projects");
            await p.locator("dialog .saved").first().waitFor();
            const projects = await p.innerText("dialog");
            assert.ok(projects.includes("[peer]") && projects.includes("[manual]"), projects);
            await inDialog("Delete Power Supply [peer]");
            await p.locator("#dialogTitle", { hasText: "Delete project?" }).waitFor();
            assert.match(await p.innerText("dialog"), /Draft ID · peer · Last saved .* \[peer\]/);
            await close();
            await click("Projects");
            await inDialog("Clean up");
            await p.check('[name=project][value="manual"]');
            assert.ok((await p.innerText("dialog")).includes("[manual]"));
            await inDialog("Delete selected");
            const text = await p.innerText("dialog");
            assert.ok(text.includes("[manual]") && !text.includes("[peer]"), text);
            await close();
            assert.deepEqual(await p.evaluate(() => store.read()), before);
            assert.deepEqual(errors, []);
            console.log("PASS · distinguish saved namesakes before deleting or cleaning up projects");
            return ctx.close();
        }
        if (part === "savedtwins") {
            await click("Add suites");
            await p.locator("dialog summary").click();
            const labels = p.locator("dialog label.tick");
            assert.match(await labels.filter({ has: p.locator('[value="peer"]') }).innerText(), /Draft ID · peer · Last saved .* \[peer\]/);
            assert.match(await labels.filter({ has: p.locator('[value="manual"]') }).innerText(), /Last saved .* \[manual\]/);
            await close();
            assert.deepEqual(await p.evaluate(() => store.read()), before);
            assert.deepEqual(errors, []);
            console.log("PASS · saved namesakes show draft, save time and local ID before selection");
            return ctx.close();
        }
        await click("Import files");
        await p.setInputFiles("[name=file]", pack(peer));
        await inDialog("Import");
        await inDialog("Load decisions");
        await p.waitForFunction(() => !busy);
        assert.match(await p.innerText("dialog"), /More than one suite/);
        await close();
        assert.deepEqual(await p.evaluate(() => store.read()), before);
        await click("Add suites");
        await p.locator("dialog summary").click();
        await p.check('[name=project][value="peer"]');
        await inDialog("Add suites");
        await p.locator(".dialogError", { hasText: "More than one suite" }).waitFor();
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate(() => store.read()), before);
        assert.deepEqual(errors, []);
        console.log("PASS · indistinguishable empty rows refuse a signed project by either route");
        return ctx.close();
    }
    if (part === "accentoccupied") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const incoming = await p.evaluate(async (example) => {
            const make = (key, name) => {
                const project = M.project(name);
                const tests = [{ ...example.tests[0], notes: [] }];
                M.apply(project, { type: "import", data: { ...example, project: key, tests } });
                return project;
            };
            const data = C.expect(C.create("Rack"), ["Mètre A", "Spare"]);
            C.renameSuite(data.suites[1], "Mètre-A");
            Object.assign(data.suites[0], { key: "k1", project: "local" });
            await store.put("local", 0, M.record(make("k1", "Mètre A")));
            await saveCollection(data, [], { version: 0 });
            await openCollection(data.id);
            const peer = make("k2", "Me\u0300tre A");
            M.apply(peer, { type: "review", id: 1, actor: "Lee" });
            return M.record(peer);
        }, example);
        const before = await p.evaluate(() => store.read());
        for (const backup of [true, false]) {
            await click("Import files");
            await p.setInputFiles("[name=file]", backup ? pack(incoming) :
                { ...pack(incoming.events[0].cmd.data), name: incoming.name + ".json" });
            await inDialog("Import");
            if (backup) await inDialog("Load decisions");
            await p.waitForFunction(() => !busy);
            assert.equal(await p.innerText("#dialogTitle"), "Import results");
            assert.match(await p.innerText("dialog"), /“Mètre A” already holds something else, and “Mètre-A” only has a similar name/);
            await close();
            await p.reload();
            await p.waitForSelector(".suites");
            assert.deepEqual(await p.evaluate(() => store.read()), before);
        }
        assert.deepEqual(errors, []);
        console.log("PASS · an occupied canonical label protects the similar empty suite");
        return ctx.close();
    }
    if (part === "twinsetup") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const peer = await p.evaluate(async (example) => {
            const own = M.project("Template");
            M.apply(own, { type: "add", names: ["Measure"], group: "Base" });
            const pair = [["left", own], ["right", structuredClone(own)]];
            const projects = new Map(pair);
            const data = C.attach(C.create("Rack"), new Map(), pair);
            for (const s of data.suites) C.renameSuite(s, "Meter", projects.get(s.project));
            for (const [id, value] of pair) await store.put(id, 0, M.record(value));
            await saveCollection(data, [], { version: 0 });
            await openCollection(data.id);
            const input = C.record(data, projects);
            M.apply(own, { type: "import", data: { ...example, project: "core", tests: [{ ...example.tests[0], notes: [] }] } });
            M.apply(own, { type: "review", id: 2, actor: "Lee" });
            return { ...input, id: "peer", suites: [{ ...input.suites[1], project: M.record(own) }] };
        }, example);
        const ids = await p.evaluate(() => audit.data.suites.map((s) => s.id));
        for (const [i, id] of ids.entries()) {
            const name = "Meter · row " + (i + 1) + " [" + id + "]";
            assert.equal(await p.getByRole("button", { name, exact: true }).count(), 1, name);
        }
        const saved = await p.evaluate(() => store.read());
        for (const accept of [false, true]) {
            await click("Import files");
            await p.setInputFiles("[name=file]", pack(peer));
            await inDialog("Import");
            await inDialog("Load decisions");
            await p.waitForFunction(() => !busy);
            const text = await p.innerText("dialog");
            assert.ok(text.includes("Expected suite · Meter · row 2 [" + ids[1] + "]"), text);
            assert.ok(text.includes("Other suites with this name · " + ids[0]), text);
            assert.ok((await p.innerText(".suites")).includes("Row 2 [" + ids[1] + "]"));
            await inDialog(accept ? "Use these matches" : "Cancel");
            if (!accept) assert.deepEqual(await p.evaluate(() => store.read()), saved);
        }
        await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate(() => audit.data.suites.map((s) =>
            audit.projects.get(s.project).tests[1]?.review?.actor ?? null)), [null, "Lee"]);
        await click("Export");
        const [download] = await Promise.all([p.waitForEvent("download"), click("Download Excel workbook")]);
        const rows = fs.readFileSync(await download.path(), "utf8").match(/<row\b[^>]*>.*?<\/row>/gs);
        assert.ok(rows.some((r) => r.includes("Meter [" + ids[0] + "]")));
        const signed = rows.filter((r) => r.includes(">Lee<"));
        assert.ok(signed.length && signed.every((r) => r.includes("Meter [core]")));
        await p.locator(".suites [data-action=opensuite]").nth(1).click();
        assert.ok((await p.innerText(".finished")).includes("Next is Meter · row 1 [" + ids[0] + "]"));
        assert.deepEqual(errors, []);
        console.log("PASS · populated suites with identical names disclose the selected row and IDs");
        return ctx.close();
    }
    if (part === "written") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        await p.evaluate(async () => {
            const own = M.project("Bench procedure");
            M.apply(own, { type: "add", names: ["Check load"], group: "Output" });
            await newProject(own);
            navigate(1);
        });
        await click("Add written procedure");
        const kind = p.locator("[name=legacyKind]");
        assert.equal(await kind.inputValue(), "procedure");
        const text = "Connect the 50 Ω load to J4.\nWait at least 200 ms before reading the RMS voltage.";
        await p.getByLabel("Document name").fill("Bench instructions");
        await fill("legacyRevision", "C");
        await fill("legacyFrom", "21");
        await p.getByLabel("Procedure text").fill(text);
        await kind.selectOption("code");
        assert.equal(await p.locator("[name=legacyStep]").isVisible(), false);
        await kind.selectOption("procedure");
        assert.equal(await p.inputValue("[name=legacyText]"), text);
        await fill("targetFile", "Output.cs");
        await fill("targetRevision", "C");
        await fill("targetText", "SetLoad(50);\nWaitMs(250);\nReadRms();");
        await fill("actor", "Mel");
        await click("Save changes");
        await p.locator(".dialogError", { hasText: "Section or step" }).waitFor();
        await p.getByLabel("Section or step").fill("Step 4.2");
        await submit("Save changes");
        await shot("written");
        const lines = p.locator(".procedure .line");
        assert.deepEqual(await lines.locator("i").allTextContents(), ["21", "22"]);
        assert.deepEqual(await lines.locator("span").allTextContents(), text.split("\n"));
        await p.setViewportSize({ width: 390, height: 844 });
        await shot("written-mobile");
        await p.setViewportSize({ width: 1366, height: 900 });
        await click("Mark reviewed & next");
        assert.deepEqual(await p.locator(".signed li").allInnerTexts(), [
            "Bench instructions · Step 4.2 · L21–22", "Output.cs · L1–3",
        ]);
        await submit("Confirm review");
        await p.reload();
        await row("Check load");
        await action("Edit test and setup");
        assert.equal(await kind.inputValue(), "procedure");
        assert.equal(await p.inputValue("[name=legacyStep]"), "Step 4.2");
        await fill("legacyRevision", "D");
        await fill("actor", "Mel");
        await submit("Save changes");
        assert.match(await p.innerText("footer"), /Recheck/);
        await action("Add written procedure");
        await fill("extraFile", "Bench instructions");
        await fill("extraRevision", "D");
        await fill("extraStep", "Step 4.3");
        await fill("extraFrom", "22");
        await fill("extraText", "Remove the load.");
        await click("Add reference");
        await p.locator(".dialogError", { hasText: "Line 22 conflicts" }).waitFor();
        await fill("extraFrom", "23");
        await submit("Add reference");
        assert.equal(await p.locator(".procedure section").count(), 2);

        // Correct a second step, then promote it as a distinct revision.
        await p.locator(".procedure .file").last().click();
        await click("Edit or remove excerpt");
        assert.equal(await p.inputValue("[name=legacyStep]"), "Step 4.3");
        await fill("legacyRevision", "E");
        await submit("Save changes");
        await p.selectOption("#compare", { label: "Bench instructions · E" });
        await p.locator(".procedure .file").click();
        await submit("Make primary");
        await p.reload();
        await p.waitForSelector(".procedure .file");
        await action("Edit test and setup");
        assert.equal(await p.inputValue("[name=legacyStep]"), "Step 4.3");
        await fill("actor", "Mel");
        await fill("legacyText", "Disconnect the load.");
        await submit("Save changes");
        assert.match(await p.innerText(".procedure pre"), /Disconnect the load/);
        await p.selectOption("#compare", { label: "Bench instructions · D" });
        assert.match(await p.innerText(".procedure pre"), /Connect the 50/);
        await p.locator(".procedure .file").click();
        await click("Edit or remove excerpt");
        await p.check("[name=removeSource]");
        await submit("Save changes");
        assert.equal(await p.locator("#compare").count(), 0);
        assert.match(await p.innerText(".procedure pre"), /Disconnect the load/);

        // With no earlier code, the written instructions can be the primary source.
        await p.evaluate(async (data) => {
            const guide = data.sources.find((s) => s.id === "sop");
            guide.role = "legacy";
            const test = data.tests[1];
            data.tests = [test];
            data.sources = [guide, data.sources.find((s) => s.role === "target")];
            test.excerpts = test.excerpts.filter((e) => ["sop", "ht"].includes(e.source));
            const note = test.notes[0];
            test.notes = [note];
            note.explanation = "The guide calls for a signed difference. The method shows only left and right.";
            note.citations = note.citations.filter((c) => c.excerpt !== "pair");
            const own = M.project("Fixture guide");
            M.apply(own, { type: "import", data });
            await newProject(own);
            navigate(1);
        }, example);
        await click("Fixture guide · Rev C · spec/fixture.txt · Result rows L4");
        assert.match(await p.innerText(".procedure .chosen"), /signed left minus right/);
        await click("Analog.cs L19–20");
        assert.equal(await p.locator("[data-ref=target] .chosen").count(), 2);
        await shot("written-draft");
        await p.evaluate(async (data) => {
            data.tests = [data.tests[0]];
            const test = data.tests[0];
            test.notes = [{ ...test.notes[0], citations: [
                { excerpt: "port", from: 5, to: 7, comment: "First range" },
                { excerpt: "port", from: 7, to: 9, comment: "Overlapping range" },
                { excerpt: "port", from: 8, to: 9, comment: "Same end" },
            ] }];
            const own = M.project("Overlaps");
            M.apply(own, { type: "import", data });
            await newProject(own);
            navigate(1);
        }, example);
        await p.locator("#explain summary").click();
        await click("HardwareTest · L7–9");
        const port = p.locator("[data-ref=port]");
        assert.deepEqual(await port.locator(".chosen i").allTextContents(), ["7", "8", "9"]);
        assert.deepEqual(await port.locator(".remark").evaluateAll((all) =>
            all.map((el) => el.previousElementSibling.dataset.line || el.previousElementSibling.previousElementSibling.dataset.line)),
            ["7", "9", "9"]);
        await click("HardwareTest · L8–9");
        assert.deepEqual(await port.locator(".chosen i").allTextContents(), ["8", "9"]);
        assert.deepEqual(errors, []);
        console.log("PASS · written procedure entry, wrapping, confirmation, reload and revision change");
        return ctx.close();
    }
    if (part === "wrappedheader") {
        await p.setViewportSize({ width: 1024, height: 720 });
        await p.goto(url);
        await p.waitForSelector("button.choice");
        await p.evaluate(async (example) => {
            const test = example.tests[0];
            const side = test.excerpts.find((e) => e.source === "ht");
            Object.assign(side, { from: 1, to: 280, file: "hardware/".repeat(22) + "Meter.cs",
                symbol: "LoadTest".repeat(15), text: Array.from({ length: 280 }, (_, i) => "Run(" + i + ");").join("\n") });
            test.notes = [150, 200].map((from) => ({ ...test.notes[0], title: "Check " + from,
                citations: [{ excerpt: side.id, from, to: from }] }));
            const own = M.project("Bench");
            M.apply(own, { type: "import", data: { ...example, tests: [test] } });
            await newProject(own);
            navigate(1);
        }, example);
        const visible = async (n, tall = false) => {
            const bounds = await p.locator('[data-version=ht] [data-line="' + n + '"]').evaluate((line) => {
                const rect = line.getBoundingClientRect(), code = line.closest(".code").getBoundingClientRect();
                const head = line.closest("section").querySelector(".filehead").getBoundingClientRect();
                return { top: rect.top, bottom: rect.bottom, start: Math.max(code.top, head.bottom),
                    end: code.bottom, height: head.height, pane: code.height };
            });
            assert.ok(bounds.height > 84, JSON.stringify(bounds));
            assert.equal(bounds.height > bounds.pane / 2, tall, JSON.stringify(bounds));
            assert.ok(bounds.top >= bounds.start && bounds.bottom <= bounds.end, JSON.stringify(bounds));
        };
        await visible(150);
        await p.locator('[data-version=ht] .code').evaluate((code) => { code.scrollTop = 0; });
        await p.locator('[data-version=ht] .rail [title="Go to L150"]').click();
        await visible(150);
        await p.setViewportSize({ width: 1200, height: 900 });
        await p.selectOption("#compare", "c18");
        await p.locator('[data-version=ht] .rail [title="Go to L150"]').click();
        await visible(150);
        await click("+ Primary");
        await visible(150);
        await click("Hide primary source");
        await visible(150);
        await click("Next note");
        await visible(200);
        await p.setViewportSize({ width: 1024, height: 400 });
        await p.waitForSelector("[data-version=ht] .filehead.tall");
        await p.locator('[data-version=ht] .rail [title^="Go to L150"]').click();
        await visible(150, true);
        await p.locator("#explain summary").click();
        await p.locator("#explain [data-action=cite]").click();
        await visible(200, true);
        assert.deepEqual(errors, []);
        console.log("PASS · wrapped source headers leave the selected line visible");
        return ctx.close();
    }
    if (part === "stalequestion" || part === "stalecursor") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const input = await p.evaluate(async (example) => {
            const data = C.expect(C.create("Rack", "", "", "rack"), ["Meter"]);
            const first = example.tests[0];
            const second = { ...first, id: "other", name: "Other test" };
            const draft = { ...example, project: "Meter", tests: [first, second] };
            const initial = M.project("Meter");
            M.apply(initial, { type: "import", data: draft });
            data.suites[0].project = "meter";
            await store.put("meter", 0, M.record(initial));
            await saveCollection(data, [], { version: 0 });
            await openCollection(data.id);
            const incoming = M.project("Meter");
            M.apply(incoming, { type: "import", data: { ...draft, tests: [second] } });
            M.apply(incoming, { type: "import", data: draft });
            M.apply(incoming, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Peer finding" });
            return M.record(incoming);
        }, example);
        await click("Open questions · 2");
        const title = "Check loaded output";
        const other = await ctx.newPage();
        await other.goto(url);
        await other.waitForSelector(".suites");
        if (part === "stalecursor") {
            await row(title);
            await p.waitForSelector(".reader");
        }
        await other.evaluate(async (data) => {
            await load(audit, { inputs: [{ file: "Meter.project.json", kind: "backup", data }], problems: [] });
        }, input);
        await other.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        assert.deepEqual(await other.evaluate(() => audit.projects.get("meter").tests.map((t) => t.name)), ["Other test", title]);
        if (part === "stalecursor") await p.evaluate(() => loadProject("meter"));
        else {
            await row(title);
            await p.waitForFunction(() => !busy);
            assert.equal(await p.evaluate(() => project && selected().name || null), null);
            assert.match(await p.innerText("#toast"), /changed.*list/i);
            assert.equal(await p.locator(".reader").count(), 0);
            await row(title);
        }
        await p.waitForSelector(".reader");
        assert.deepEqual(await p.evaluate(() => [selected().name, selected().id]), [title, 2]);
        assert.deepEqual(await p.evaluate(async () => (await store.read("meter")).data.events), input.events);
        assert.deepEqual(errors, []);
        console.log("PASS · a reordered backup cannot redirect a stale test link · " + part);
        return ctx.close();
    }
    if (["staleprojectcopy", "stalelistingcopy", "stalemissingcopy"].includes(part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const incoming = await p.evaluate(async ({ example, missing }) => {
            const data = C.expect(C.create("Rack", "", "", "rack"), ["Board A", "Board B"]);
            const signed = (name) => {
                const q = M.project(name);
                M.apply(q, { type: "import", data: { ...example, project: name.replace(" ", "-"), tests: [{ ...example.tests[0], notes: [] }] } });
                M.apply(q, { type: "review", id: 1, actor: "Mel" });
                return M.record(q);
            };
            data.suites[0].project = "a";
            if (!missing) await store.put("a", 0, signed("Board A"));
            await saveCollection(data, [], { version: 0 });
            await openCollection(data.id);
            const file = C.record(data, new Map());
            file.suites[1].project = signed("Board B");
            return file;
        }, { example, missing: part === "stalemissingcopy" });
        const copy = async () => {
            await click("Projects");
            await inDialog("Open a file");
            await p.setInputFiles("[name=file]", pack(incoming));
            await inDialog("Open");
            await p.selectOption("[name=into]", "copy");
            await inDialog("Continue");
            await p.locator("#dialogTitle", { hasText: "Load recorded decisions?" }).waitFor();
        };
        await copy();
        const other = await ctx.newPage();
        await other.goto(url);
        await other.waitForSelector(".suites");
        await other.evaluate(async (mode) => {
            if (mode === "staleprojectcopy") {
                await loadProject("a");
                await commit({ type: "reopen", id: 1 });
            } else if (mode === "stalelistingcopy") {
                await saveCollection({ ...audit.data, name: "Renamed" });
            } else await store.put("a", 0, M.record(M.project("Restored")));
        }, part);
        await other.close();
        const saved = await p.evaluate(() => store.read());
        await inDialog("Load decisions");
        await p.waitForFunction(() => !busy);
        assert.match(await p.innerText("dialog"), /Another tab.*Reopen.*Nothing was loaded/);
        assert.deepEqual(await p.evaluate(() => store.read()), saved);
        await close();
        await copy();
        await inDialog("Load decisions");
        await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate(async () => {
            const source = await readCollection("rack");
            const [a, b] = audit.data.suites;
            const listed = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
            const tests = C.sheets(audit.data, listed).find((sheet) => sheet.name === "Tests");
            return [audit.data.id !== "rack", a.project !== "a",
                M.canonical(audit.projects.get(a.project).events) === M.canonical(source.projects.get("a").events),
                !!audit.projects.get(a.project).tests[0]?.review, !!audit.projects.get(b.project).tests[0].review,
                tests.rows.filter((row) => row.includes("Mel")).map((row) => row[0])];
        }), [true, true, true, part === "stalelistingcopy", true,
            part === "stalelistingcopy" ? ["Board A", "Board B"] : ["Board B"]]);
        assert.deepEqual(errors, []);
        console.log("PASS · partial copy rechecks source versions before saving · " + part);
        return ctx.close();
    }
    if (part === "missinglink") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const backup = await p.evaluate(async (example) => {
            for (const id of ["first", "second"]) {
                const data = C.expect(C.create(id, "", "", id), ["Board A"]);
                data.suites[0].project = "gone";
                await saveCollection(data, [], { version: 0 });
            }
            await openCollection("first");
            const q = M.project("Board A");
            M.apply(q, { type: "import", data: { ...example, project: "board-a", tests: [{ ...example.tests[0], notes: [] }] } });
            M.apply(q, { type: "review", id: 1, actor: "Mel" });
            return M.record(q);
        }, example);
        const start = async () => {
            await p.locator(".actions [data-action=loadsuites]").click();
            await p.setInputFiles("[name=file]", { ...pack(backup), name: "Board_A.project.json" });
            await inDialog("Import");
        };
        const original = await p.evaluate(() => audit.data.suites[0].id);
        await start();
        await inDialog("Load decisions");
        await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        assert.doesNotMatch(await p.innerText("dialog"), /Still without a draft/);
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate(async () => {
            const ids = audit.data.suites.map((s) => s.id);
            const project = audit.projects.get(audit.data.suites[0].project);
            await openCollection("second");
            return [ids, project?.events, audit.projects.size];
        }), [[original], backup.events, 0]);
        // Simulate a legacy tab restoring the missing ID while the
        // confirmation is open. The new import must not detach it.
        await start();
        await p.evaluate(() => store.put("gone", 0, M.record(M.project("Recovered"))));
        const saved = await p.evaluate(() => store.read());
        await inDialog("Load decisions");
        await p.waitForFunction(() => !busy);
        assert.match(await p.innerText("dialog"), /Another tab.*Reopen.*Nothing was loaded/);
        assert.deepEqual(await p.evaluate(() => store.read()), saved);
        assert.deepEqual(errors, []);
        console.log("PASS · a missing link is repaired only here and a concurrent recovery stops import");
        return ctx.close();
    }
    if (["manualunits", "manualemptyname", "manualblanksnapshot", "blankexpected", "blankwithdraw",
        "blankdraft", "blanktransition", "blankloose", "blankcollected", "blankpacked"].includes(part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const loose = part === "blankloose";
        const packed = part === "blankpacked";
        const expected = part === "blankexpected" || part === "blankdraft" || loose || packed, withdraw = part === "blankwithdraw";
        const collected = part === "blankcollected";
        const snapshot = part === "manualblanksnapshot" || expected || withdraw || part === "blanktransition" || collected;
        const empty = part === "manualemptyname" || snapshot;
        const backup = await p.evaluate(async ({ empty, snapshot, expected, withdraw, part, example }) => {
            const name = empty ? "Board A" : "10 mV";
            const data = C.expect(C.create("Bench"), [name]);
            if (part === "blankpacked") data.suites = [];
            const q = M.project(name);
            M.apply(q, { type: "add", names: ["Meter"], group: "Own" });
            const source = { file: "meter.py", revision: "v3", text: "read()", from: 1 };
            M.apply(q, { type: "edit", id: 1, name: "Meter", group: "Own", intent: "Read", config: "",
                depends: [], legacy: source, target: { ...source, file: "Meter.cs" } });
            const sign = () => M.apply(q, { type: "review", id: 1, actor: "Mel" });
            if (!empty || withdraw) {
                sign();
                data.suites[0].project = "manual";
                await store.put("manual", 0, M.record(q));
            } else if (snapshot && !expected) {
                data.suites[0].project = "manual";
                await store.put("manual", 0, M.record(M.project("Template")));
            }
            await saveCollection(data, [], { version: 0 });
            await openCollection(data.id);
            if (["blankdraft", "blanktransition", "blankloose", "blankcollected"].includes(part)) {
                const project = part === "blanktransition" ? q : M.project(part === "blankloose" ? "Board-A" : name);
                if (project === q) sign();
                const draft = { ...example, project: "board-a", tests: [{ ...example.tests[0], notes: [] }] };
                M.apply(project, { type: "import", data: draft });
                if (project !== q) M.apply(project, { type: "review", id: 1, actor: "Mel" });
                return M.record(project);
            }
            if (empty && !withdraw) sign();
            else M.apply(q, { type: "reopen", id: 1 });
            return M.record(q);
        }, { empty, snapshot, expected, withdraw, part, example });
        const saved = await p.evaluate(() => store.read());
        await p.locator(".actions [data-action=loadsuites]").click();
        if (snapshot) {
            const own = await p.evaluate(({ withdraw, packed, backup }) => {
                const data = C.record(audit.data, audit.projects);
                if (packed) data.suites.push({ id: "a", name: "Board A", project: { ...backup, name: "Template" } });
                else data.suites[0].project = M.record(M.project(withdraw ? "Board A" : "Template"));
                return data;
            }, { withdraw: withdraw || loose, packed, backup });
            const download = packed ? await p.evaluate(() => M.record(M.project("Board A"))) : backup;
            const selected = collected ? [pack(await p.evaluate((data) =>
                C.pack("Collector", [{ kind: "backup", file: "Board_A.project.json", data }]), backup))] :
                loose ? [{ ...pack(own.suites[0].project), name: "Board_A.project.json" },
                { ...pack(backup), name: "Board-A.project.json" }] :
                [pack(own), { ...pack(download), name: "Board_A.project.json" }];
            await p.setInputFiles("[name=file]", selected);
            await inDialog("Import");
            await inDialog("Load decisions");
            if (loose) {
                await p.waitForFunction(() => !busy);
                assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
                assert.match(await p.innerText("dialog"), /Project · Board-A[\s\S]*Includes sign-offs[\s\S]*Expected suite · Board A/);
                await inDialog("Cancel");
                assert.deepEqual(await p.evaluate(() => store.read()), saved);
                await click("Import files");
                await p.setInputFiles("[name=file]", selected.slice().reverse());
                await inDialog("Import");
                await inDialog("Load decisions");
                await inDialog("Use these matches");
            }
            await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
            assert.match(await p.innerText("dialog"), expected ? /1 new · 0 updated/ : /0 new · 1 updated/);
            await close();
            await p.reload();
            await p.waitForSelector(".suites");
            const readBoard = () => p.evaluate(() => {
                const listed = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                const rows = C.sheets(audit.data, listed).find((s) => s.name === "Tests").rows;
                return { ids: listed.map((s) => s.id), project: audit.data.suites[0].project,
                    events: listed[0].project.events, approved: rows.filter((row) => row.includes("Mel")).map((row) => row[0]) };
            });
            const result = await readBoard();
            assert.deepEqual(result.ids, [own.suites[0].id]);
            if (!expected) assert.equal(result.project, "manual");
            assert.deepEqual(result.events, backup.events);
            assert.deepEqual(result.approved, withdraw ? [] : ["Board A"]);
            if (packed) {
                const later = await p.evaluate((backup) => {
                    const q = M.replay(backup);
                    M.apply(q, { type: "reopen", id: 1 });
                    return M.record(q);
                }, backup);
                await click("Import files");
                await p.setInputFiles("[name=file]", { ...pack(later), name: "Board_A.project.json" });
                await inDialog("Import");
                await inDialog("Load decisions");
                await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
                assert.match(await p.innerText("dialog"), /0 new · 1 updated/);
                await close();
                await p.reload();
                await p.waitForSelector(".suites");
                assert.deepEqual(await readBoard(), { ...result, events: later.events, approved: [] });
            }
            assert.deepEqual(errors, []);
            console.log("PASS · a backup beside its blank snapshot updates the original suite · " + part);
            return ctx.close();
        }
        const label = empty ? "Board_B" : "10_MV";
        await p.setInputFiles("[name=file]", { ...pack(backup), name: label + ".project (1).json" });
        await inDialog("Import");
        await inDialog("Load decisions");
        await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        const report = await p.innerText("dialog");
        assert.ok(report.includes("“" + label + (empty ? "” does not match the listed suite" : "” shares history")), report);
        assert.match(report, /intended suite/);
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate(() => store.read()), saved);
        assert.deepEqual(await p.evaluate(() => {
            const listed = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
            const rows = C.sheets(audit.data, listed).find((s) => s.name === "Tests").rows;
            return rows.filter((row) => row.includes("Mel")).map((row) => row[0]);
        }), empty ? [] : ["10 mV"]);
        assert.deepEqual(errors, []);
        console.log("PASS · a conflicting filename leaves approval and stored data untouched · " + part);
        return ctx.close();
    }
    if (["manualowner", "manualolder", "manualreverse", "manualcopy", "manualnamesake", "manualnamesakeentry", "manualfolder", "manualfolderreverse",
        "manualnamesakedraft", "manualnamesakedraftentry", "manualnamesakedraftmenu",
        "manualnamesakepair", "manualnamesakedraftpair", "manualnamesakecase", "manualnamesakedraftcase",
        "manualnamesakecopy", "manualnamesakedraftcopy", "manualnamesakedraftid",
        "manualnamesakeblankcopy", "manualnamesakedraftidblankcopy",
        "manualnamesakedraftidfullblankcopy", "manualnamesakedraftidrenameblank", "manualnamesakerenameblank",
        "manualnamesakeoldcopy", "manualnamesakedraftidoldcopy",
        "manualnamesakedraftidfresh",
        "manualnamesakedraftidboundoldcopy",
        "manualnamesakedraftidforkcopy", "manualnamesakedraftidlooseforkcopy",
        "manualnamesakedraftduplicate", "manualnamesakedraftunicode", "manualnamesakeshadowcase", "manualnamesakedraftshadowcase",
        "manualnamesakepopulated", "manualnamesakedraftpopulated", "manualnamesakemicro",
        "manualnamesakepopulatedcopy", "manualnamesakedraftpopulatedcopy",
        "manualnamesakeoldshadowcase", "manualnamesakedraftoldshadowcase",
        "manualnamesakeaccentshadowcase", "manualnamesakespaceshadowcase",
        "manualfolderduplicate", "manualfolderdated", "manualfolderrenamed", "manualfolderrenamedduplicate",
        "manualfolderconflict", "manualfolderconflictduplicate"].includes(part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const firstDraft = part.startsWith("manualnamesakedraft");
        const data = await p.evaluate(async ({ part, draft }) => {
            const namesake = part.startsWith("manualnamesake");
            const alternative = part.endsWith("case") ? "power-supply" : "Power Supply";
            const data = C.expect(C.create("Rack"), namesake ? ["DC supply", alternative] : ["DC supply"]);
            if (part.endsWith("draftduplicate")) C.renameSuite(data.suites[0], alternative);
            if (part.endsWith("shadowcase")) C.renameSuite(data.suites[0], "Power Supply");
            const own = M.project(["manualfolderduplicate", "manualfolderdated"].includes(part) || part.includes("draftid") ? "DC supply" : "Power Supply");
            if (part.endsWith("unicode")) {
                own.name = "Mètre A";
                C.renameSuite(data.suites[0], own.name);
                C.renameSuite(data.suites[1], "Me\u0300tre A");
            }
            if (part.endsWith("accentshadowcase")) {
                own.name = "Me\u0300tre A";
                C.renameSuite(data.suites[0], "Mètre A");
                C.renameSuite(data.suites[1], "mètre-a");
            }
            if (part.endsWith("spaceshadowcase")) own.name = "Power  Supply";
            M.apply(own, { type: "add", names: ["Meter"], group: "Own" });
            const legacy = { file: "meter.py", revision: "v3", text: "read()", from: 1 };
            M.apply(own, { type: "edit", id: 1, name: "Meter", group: "Own", intent: "Read", config: "",
                depends: [], legacy, target: { ...legacy, file: "Meter.cs" } });
            M.apply(own, { type: "review", id: 1, actor: "Mel" });
            if (part.endsWith("micro")) {
                const rack = C.expect(C.create("Rack"), ["Load 10 μA"]);
                await saveCollection(rack, [], { version: 0 });
                await openCollection(rack.id);
                const signed = structuredClone({ ...M.record(own), name: "Load 10 µA" });
                M.apply(own, { type: "reopen", id: 1 });
                return [signed, { ...M.record(own), name: "Load 10 μA" }];
            }
            const input = C.record(data, new Map());
            if (part.endsWith("draftidfresh")) {
                const fresh = C.create("New rack");
                await saveCollection(fresh, [], { version: 0 });
                await openCollection(fresh.id);
                input.suites[0].project = structuredClone(M.record(own));
                M.apply(own, { type: "import", data: draft });
                M.apply(own, { type: "review", id: 2, actor: "Lee" });
                return { input, backup: M.record(own) };
            }
            data.suites[0].project = "manual";
            const local = structuredClone(own);
            if (part.endsWith("oldshadowcase")) local.name = "Bench";
            if (part.endsWith("boundoldcopy") || part.endsWith("forkcopy")) {
                M.apply(local, { type: "import", data: { ...draft, project: "meter-other" } });
                data.suites[0].key = "meter-other";
            }
            await store.put("manual", 0, M.record(local));
            if (part.includes("populated")) {
                C.renameSuite(data.suites[0], draft ? alternative : "Power  Supply", local);
                input.suites[0].name = data.suites[0].name;
                const other = M.project(alternative);
                M.apply(other, { type: "add", names: ["Other"], group: "Old" });
                data.suites[1].project = "other";
                await store.put("other", 0, M.record(other));
            }
            if (part.endsWith("blankcopy") || part.endsWith("renameblank")) {
                const name = part === "manualnamesakerenameblank" ? "Power-Supply" :
                    part.endsWith("renameblank") ? "Other" : alternative;
                C.renameSuite(data.suites[1], name);
                data.suites[1].project = "blank";
                const blank = M.record(M.project(name));
                await store.put("blank", 0, blank);
                if (part.endsWith("fullblankcopy") || part.endsWith("renameblank")) {
                    input.suites[1].project = blank;
                    input.edited = new Date(Date.parse(data.edited) + 500).toISOString();
                }
            }
            await saveCollection(data, [], { version: 0 });
            await openCollection(data.id);
            if (namesake) {
                if (part.endsWith("oldcopy")) {
                    input.suites[0].project = structuredClone(M.record(own));
                    if (!draft) input.suites[1].needsDraft = true;
                }
                if (draft) M.apply(own, { type: "import", data: draft });
                if (part === "manualnamesakedraftentry" || part.endsWith("draftduplicate") || part.endsWith("unicode") || part.includes("populated"))
                    M.apply(own, { type: "reopen", id: 1 });
                else if (draft) M.apply(own, { type: "review", id: 2, actor: "Lee" });
                else M.apply(own, { type: "reopen", id: 1 });
                if (part === "manualnamesakedraftcopy") input.suites.forEach((s, i) => (s.id = "row" + i));
                if (part === "manualnamesakepopulatedcopy") {
                    input.suites[0].project = M.record(own);
                    return input;
                }
                if (part.endsWith("renameblank") || part === "manualnamesakedraftidforkcopy" ||
                    (part.includes("draftid") && part.endsWith("blankcopy"))) {
                    input.suites[0].project = M.record(own);
                    return input;
                }
                return part.endsWith("entry") || part.endsWith("copy") ? { ...input, entries: [M.record(own)] } : M.record(own);
            }
            if (part.startsWith("manualfolder")) {
                M.apply(own, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Meter drifts" });
                const early = structuredClone(M.record(own));
                M.apply(own, { type: "reopen", id: 1 });
                if (part === "manualfolderrenamed") early.name = "DC supply";
                return [early, { ...M.record(own), name: "DC supply" }];
            }
            if (part === "manualcopy") input.entries = [structuredClone(M.record(own))];
            else if (part !== "manualowner") input.entries = [{ ...structuredClone(M.record(own)), name: "DC supply" }];
            M.apply(own, { type: "reopen", id: 1 });
            input.suites.unshift({ id: "peer", name: own.name, project: M.record(own) });
            if (part === "manualreverse") input.suites.reverse();
            return input;
        }, { part, draft: firstDraft && { ...example, project: part.includes("draftid") ? "power-supply" : "meter-draft",
            tests: [{ ...example.tests[0], notes: [] }] } });
        const copy = part === "manualcopy";
        if (part.startsWith("manualnamesake")) {
            const destination = part.endsWith("accentshadowcase") ? "Mètre A" :
                part.endsWith("shadowcase") ? "Power Supply" : "DC supply";
            const saved = await p.evaluate(() => store.read());
            const menu = part === "manualnamesakedraftmenu";
            const separate = part.endsWith("copy");
            const original = separate && await p.evaluate(() => store.read("manual"));
            const idMatch = part.includes("draftid");
            const backup = data.backup ?? data.entries?.[0] ?? data.suites?.[0].project ?? data;
            const draftId = idMatch ? "power-supply" : "meter-draft";
            if (part.endsWith("micro")) {
                await click("Import files");
                await p.setInputFiles("[name=file]", data.map((x, i) => ({ ...pack(x), name: "review" + i + ".json" })));
                await inDialog("Import");
                await inDialog("Load decisions");
                await p.waitForFunction(() => !busy);
                assert.match(await p.innerText("dialog"), /predates the newer backup/);
                await close();
                await p.reload();
                await p.waitForSelector(".suites");
                assert.deepEqual(await p.evaluate(() => {
                    const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                    const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
                    return [suites.length, suites[0].project.events, rows.some((row) => row.includes("Mel"))];
                }), [1, data[1].events, false]);
                assert.deepEqual(errors, []);
                console.log("PASS · the withdrawal wins across equivalent micro symbols");
                return ctx.close();
            }
            const populated = part.endsWith("populated");
            if (part.endsWith("draftduplicate") || part.endsWith("unicode") || populated) {
                const name = populated && !firstDraft ? "Power  Supply" : data.name;
                await click("Import files");
                await p.setInputFiles("[name=file]", pack(data));
                await inDialog("Import");
                await inDialog("Load decisions");
                await p.waitForFunction(() => !busy);
                assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
                const ids = await p.evaluate(() => audit.data.suites.map((s) => s.id));
                const notice = await p.innerText("dialog");
                assert.ok(notice.includes("Expected suite · " + name + " · row 1 [" + ids[0] + "]"), notice);
                assert.ok(notice.includes("Other suites with this name · " + ids[1]), notice);
                await inDialog("Cancel");
                assert.deepEqual(await p.evaluate(() => store.read()), saved);
                await click("Actions for " + name + " · row 1 [" + ids[0] + "]");
                await inDialog("Load a newer draft or backup");
                await p.setInputFiles("[name=file]", pack(data));
                await inDialog("Load");
                await p.locator("#dialogTitle", { hasText: "Load recorded decisions?" }).waitFor();
                assert.ok((await p.innerText("dialog")).includes(name + " · row 1 [" + ids[0] + "]"));
                await inDialog("Load decisions");
                await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
                const report = await p.innerText("dialog");
                assert.ok(report.replace(/ +/g, " ").includes(name.replace(/ +/g, " ") + " · row 1 [" + ids[0] + "]"), report);
                if (!populated) assert.ok((await p.innerText("dialog")).includes(" · row 2 [" + ids[1] + "]"));
                await close();
                await p.reload();
                await p.waitForSelector(".suites");
                assert.deepEqual(await p.evaluate(() => {
                    const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                    const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
                    return [suites[0].project.events, suites[0].key, !!suites[1].project, rows.some((row) => row.includes("Mel"))];
                }), [data.events, firstDraft ? draftId : null, populated, false]);
                assert.deepEqual(errors, []);
                console.log("PASS · identical names require an explicit suite for a manual withdrawal · " + part);
                return ctx.close();
            }
            const incoming = data.backup ? [{ ...pack(data.input), name: "earlier.json" },
                { ...pack(backup), name: "DC_supply.project.json" }] : [pack(data)];
            if (part.endsWith("pair")) {
                // Recreate the collection as exported before the rename.
                const old = await p.evaluate(() => {
                    const snapshot = C.record(audit.data, audit.projects);
                    snapshot.edited = "2024-01-01T00:00:00.000Z";
                    snapshot.suites = [{ ...snapshot.suites[0], name: "Power Supply" }];
                    return snapshot;
                });
                incoming[0].name = "Power_Supply.project.json";
                incoming.push({ ...pack(old), name: "original.json" });
                if (firstDraft) incoming.reverse();
            }
            for (const accept of menu ? [false] : [false, true]) {
                if (separate) {
                    await click("Projects");
                    await inDialog("Open a file");
                    await p.setInputFiles("[name=file]", incoming);
                    await inDialog("Open");
                    await p.selectOption("[name=into]", "copy");
                    await inDialog("Continue");
                } else {
                    await p.locator(".actions [data-action=loadsuites]").click();
                    await p.setInputFiles("[name=file]", incoming);
                    await inDialog("Import");
                }
                await inDialog("Load decisions");
                if (part.endsWith("renameblank")) await inDialog("Replace and import");
                await p.waitForFunction(() => !busy);
                assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
                const text = await p.innerText("dialog");
                const alternative = part.endsWith("accentshadowcase") ? "mètre-a" :
                    part.endsWith("case") ? "power-supply" : "Power Supply";
                const basis = idMatch ? "draft ID" : "name";
                const message = part.endsWith("shadowcase") ?
                    "The name and history both match “" + destination + "”. Also check the similar suite “" + alternative + "”." :
                    "The " + basis + " matches “" + alternative + "”, but the history continues “" + destination + "”";
                if (part.endsWith("oldshadowcase")) {
                    assert.ok(text.includes("Project · Power Supply"), text);
                    assert.ok(text.includes("Project name kept here · Bench"), text);
                }
                if (part.endsWith("populatedcopy")) {
                    const [owner, peer] = data.suites;
                    assert.ok(text.includes("Expected suite · " + owner.name + " · row 1 [" + owner.id + "]"), text);
                    assert.ok(text.includes("Other suites with this name · " + peer.id), text);
                } else {
                    assert.ok(text.includes(message), text);
                    assert.ok(text.includes("Expected suite · " + destination), text);
                }
                if (firstDraft) assert.ok(text.includes("Draft ID · " + draftId), text);
                if (part.endsWith("pair")) assert.match(await p.innerText("dialog"), /File · Power_Supply\.project\.json/);
                await inDialog(accept ? "Use these matches" : "Cancel");
                if (!accept) assert.deepEqual(await p.evaluate(() => store.read()), saved);
            }
            if (menu) {
                await click("Actions for Power Supply");
                await inDialog("Load its draft");
                await p.setInputFiles("[name=file]", pack(data));
                await inDialog("Load");
                await inDialog("Load decisions");
            }
            await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
            await close();
            await p.reload();
            await p.waitForSelector(".suites");
            const placed = await p.evaluate(() => {
                const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                const rows = C.sheets(audit.data, suites).find((sheet) => sheet.name === "Tests").rows;
                return { keys: suites.map((s) => s.key ?? null), owner: audit.data.suites[0].project,
                    collection: audit.data.name, signed: !!suites[0].project.tests[0].review,
                    credit: rows.filter((row) => row.includes("Lee")).map((row) => row[0]),
                    events: suites.map((s) => s.project?.events ?? null) };
            });
            if (separate) {
                assert.equal(placed.collection, "Rack (copy)");
                assert.notEqual(placed.owner, "manual");
                assert.deepEqual(await p.evaluate(() => store.read("manual")), original);
            } else if (data.backup) assert.equal(placed.collection, "New rack");
            else assert.equal(placed.owner, "manual");
            assert.equal(placed.signed, firstDraft && !part.endsWith("entry") && !part.endsWith("populatedcopy"));
            assert.deepEqual(placed.keys, menu ? [null, draftId] : [firstDraft ? draftId : null, null]);
            assert.deepEqual(placed.credit, placed.signed ? [menu ? "Power Supply" : destination] : []);
            assert.deepEqual(placed.events[menu ? 1 : 0], backup.events);
            if (part.endsWith("oldshadowcase"))
                assert.equal(await p.evaluate(() => audit.projects.get("manual").name), "Bench");
            if (part.endsWith("populatedcopy")) {
                assert.deepEqual(placed.events[1], saved.find((x) => x.id === "other").data.events);
            } else if (!menu) assert.deepEqual(placed.events[1], part.endsWith("blankcopy") || part.endsWith("renameblank") ? [] : null);
            assert.deepEqual(errors, []);
            console.log("PASS · confirm a manual continuation beside a namesake · " + part);
            return ctx.close();
        }
        const folder = part.startsWith("manualfolder");
        const conflict = part.startsWith("manualfolderconflict");
        if (folder) {
            const files = data.map((project) => ({ ...pack(project), name: project.name.replaceAll(" ", "_") + ".project.json" }));
            if (part === "manualfolderdated") files[0].name = "DC supply 2026-10-01.json";
            if (part === "manualfolderrenamed") files[0].name = "DC_supply.project (1).json";
            if (part.endsWith("duplicate")) files[0] = { ...files[1], name: "DC_supply.project (1).json" };
            if (conflict) {
                files[1].name = "AC_supply.project.json";
                if (part.endsWith("duplicate")) {
                    files[0].name = "Sunday.json";
                    files.reverse();
                }
            }
            await click("Import files");
            await p.setInputFiles("[name=file]", part === "manualfolderreverse" ? files.reverse() : files);
            await inDialog("Import");
        } else {
            await click("Projects");
            await inDialog("Open a file");
            await p.setInputFiles("[name=file]", pack(data));
            await inDialog("Open");
            await p.selectOption("[name=into]", copy ? "copy" : "update");
            await inDialog("Continue");
        }
        await inDialog("Load decisions");
        if (!copy && !folder) {
            await p.locator("#dialogTitle", { hasText: "Confirm suite matches" }).waitFor();
            assert.match(await p.innerText("dialog"), /Saved suite · Power Supply[\s\S]*Expected suite · DC supply/);
            await inDialog("Use these matches");
        }
        await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        const result = await p.innerText("dialog");
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate(() => {
            const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
            const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
            return [suites.filter((s) => s.project).map((s) => s.name),
                suites.filter((s) => !s.project).map((s) => s.name), rows.filter((row) => row.includes("Mel")).length];
        }), copy ? [["Power Supply"], ["DC supply"], 0] : [["DC supply"], [], conflict ? 1 : 0]);
        if (conflict) {
            assert.match(result, /“AC_supply” shares history with “DC supply”.*intended suite/);
            assert.match(result, /more review history with “AC_supply”/);
            assert.deepEqual(await p.evaluate(async () => (await store.read("manual")).data.events), data[1].events.slice(0, 3));
            assert.deepEqual(errors, []);
            console.log("PASS · a conflicting generated name cannot withdraw another board's approval · " + part);
            return ctx.close();
        }
        if (!copy) assert.match(result, /1 review reopened/);
        if (part !== "manualowner") assert.match(result, part.endsWith("duplicate") ? /identical/ : /predates/);
        if (folder) {
            assert.doesNotMatch(result, /shares more/);
            assert.deepEqual(await p.evaluate(async () => (await store.read("manual")).data.events), data[1].events);
        }
        assert.deepEqual(errors, []);
        console.log("PASS · a manual continuation clears the original approval after reload · " + part);
        return ctx.close();
    }
    if (["copyclash", "copyinvalid", "copyswap", "copyids", "updateids", "foreignfile", "foreignarray"].includes(part)) {
        const independent = part === "copyids" || part === "updateids";
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const data = await p.evaluate(async ({ example, swap, independent, foreign }) => {
            const data = C.expect(C.create("Rack"), ["Power Supply", "Meter"]);
            const draft = { ...example, project: "power-supply" };
            async function sign(index, key, name, actor) {
                const own = M.project(data.suites[index].name);
                M.apply(own, { type: "import", data: { ...example, project: key } });
                const questions = own.tests[0].questions;
                while (questions.some((q) => !q.answer))
                    M.apply(own, { type: "resolve", id: 1, index: questions.findIndex((q) => !q.answer),
                        actor, answer: "CR-1" });
                M.apply(own, { type: "review", id: 1, actor });
                data.suites[index].name = name;
                data.suites[index].project = key;
                const backup = M.record(own);
                await store.put(key, 0, backup);
                return backup;
            }
            const supply = await sign(0, draft.project, independent ? "Meter" : "DC supply", "Mel");
            if (foreign) {
                data.suites.pop();
                data.suites[0].key = draft.project;
                await saveCollection(data, [], { version: 0 });
                await openCollection(data.id);
                const changed = structuredClone(draft);
                changed.tests[0].configuration = "Revised";
                return { ...C.record(C.create("Peer"), new Map()),
                    suites: [{ id: data.suites[0].id, name: "Thermal limits" }],
                    drafts: { "Thermal limits.json": changed } };
            }
            const entries = independent ? [supply, await sign(1, "meter", "Power Supply", "Lee")]
                : swap ? { "DMM.json": supply, "DC supply.json": await sign(1, "meter", "DMM", "Lee") }
                : { "Meter.json": draft };
            const suites = data.suites.map(({ id, name }, i) => ({ id: independent ? "external-" + i : id, name }));
            await saveCollection(data, [], { version: 0 });
            await openCollection(data.id);
            return { ...C.record({ ...data, suites }, new Map()), entries };
        }, { example, swap: part === "copyswap", independent, foreign: part.startsWith("foreign") });
        if (part === "foreignfile" || part === "foreignarray") {
            if (part === "foreignarray") data.drafts = [{ ...example, project: "thermal-limits", tests: null }];
            await click("Import files");
            await p.setInputFiles("[name=file]", pack(data));
            await inDialog("Import");
            await p.waitForFunction(() => !busy);
            const report = await p.innerText("dialog");
            if (part === "foreignfile") assert.match(report, /file name fits “Thermal limits”.*contents fit “DC supply”/);
            else assert.match(report, /review.tests/);
            assert.match(report, /Still without a draft\s+Thermal limits/);
            await close();
            await p.reload();
            await p.waitForSelector(".suites");
            assert.deepEqual(await p.evaluate(() => {
                const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                const sheets = C.sheets(audit.data, suites);
                const summary = sheets.find((s) => s.name === "Summary").rows;
                const tests = sheets.find((s) => s.name === "Tests").rows;
                return [suites.map((s) => s.name), summary.find((r) => r[0] === "Thermal limits"),
                    tests.filter((r) => r.includes("Mel")).map((r) => r[0])];
            }), [["DC supply", "Thermal limits"], ["Thermal limits", "No draft yet"], ["DC supply"]]);
            if (part === "foreignarray") {
                data.drafts = [{ ...example, project: "thermal-limits" }];
                await click("Import files");
                await p.setInputFiles("[name=file]", pack(data));
                await inDialog("Import");
                await p.waitForFunction(() => !busy);
                assert.doesNotMatch(await p.innerText("dialog"), /Still without a draft|Not loaded/);
                await close();
                await p.reload();
                await p.waitForSelector(".suites");
                assert.deepEqual(await p.evaluate(() => audit.data.suites.map((s) => [s.name, s.key])),
                    [["DC supply", "power-supply"], ["Thermal limits", "thermal-limits"]]);
            }
            assert.deepEqual(errors, []);
            console.log("PASS · preserve the review and missing suite · " + part);
            return ctx.close();
        }
        if (part === "updateids") {
            data.edited = new Date(Date.parse(data.edited) + 1000).toISOString();
            data.summary = "Updated notes";
        }
        if (part === "copyinvalid") {
            data.suites.pop();
            data.entries = { "DC supply.json": { ...data.entries["Meter.json"], tests: null } };
        }
        await click("Projects");
        await inDialog("Open a file");
        await p.setInputFiles("[name=file]", pack(data));
        await inDialog("Open");
        await p.selectOption("[name=into]", part === "updateids" ? "update" : "copy");
        await inDialog("Continue");
        if (part === "copyswap" || independent) await inDialog("Load decisions");
        await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        const result = await p.innerText("dialog");
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        if (part === "copyswap" || independent) {
            assert.deepEqual(await p.evaluate(() => {
                const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
                return ["Mel", "Lee"].map((actor) => rows.filter((row) => row.includes(actor)).map((row) => row[0]));
            }), independent ? [["Meter"], ["Power Supply"]] : [["DC supply"], ["DMM"]]);
            if (independent) assert.doesNotMatch(result, /Still without a draft|Not loaded|were copied/);
            else {
                assert.match(result, /DC supply, DMM. They were copied/);
                assert.match(result, /fits “DMM” but its contents fit “DC supply”/);
                assert.match(result, /fits “DC supply” but its contents fit “DMM”/);
            }
        } else {
            assert.equal(await p.evaluate(() => audit.projects.get(audit.data.suites[0].project).tests[0].review.actor), "Mel");
            assert.match(result, /DC supply. It was copied/);
            if (part === "copyinvalid") assert.match(result, /DC supply.json[^]*tests/i);
            else assert.match(result, /Meter.json[^]*fits “Meter” but its contents fit “DC supply”/);
        }
        assert.doesNotMatch(result, /Still without a draft[^]*DC supply/);
        if (part === "updateids") {
            assert.equal(await p.evaluate(() => audit.data.summary), "Updated notes");
            assert.match(result, /Updated from the file.*scope and conclusions/);
        }
        assert.deepEqual(errors, []);
        console.log("PASS · import preserves a renamed signed suite · " + part);
        return ctx.close();
    }
    if (["firstdraft", "firstbackup", "copyid", "firstpeer", "firstsimilar"].includes(part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const renamed = part === "firstpeer" || part === "firstsimilar";
        const incoming = await p.evaluate(async ({ example, backup, copy, renamed, similar }) => {
            const local = M.project("Power rails");
            M.apply(local, { type: "add", names: ["Meter"], group: "Own" });
            const legacy = { file: "meter.py", revision: "v3", text: "read()", from: 1 };
            M.apply(local, { type: "edit", id: 1, name: "Meter", group: "Own", intent: "Read", config: "",
                depends: [], legacy, target: { ...legacy, file: "Meter.cs" } });
            M.apply(local, { type: "review", id: 1, actor: "Mel" });
            const rack = C.attach(C.create("Rack"), new Map(), [["local", local]]);
            const data = C.expect(rack, ["Thermal limits"]);
            await store.put("local", 0, M.record(local));
            await saveCollection(data, [], { version: 0 });
            await openCollection(data.id);
            if (copy) {
                const other = { ...structuredClone(local), name: "Power rails (copy) (copy)" };
                M.apply(other, { type: "reopen", id: 1 });
                return { ...C.record(C.create("Peer"), new Map()), suites: [
                    { id: data.suites[0].id, name: local.name, project: M.record(other) },
                ] };
            }
            const draft = { ...example, project: "thermal" };
            if (renamed) {
                M.apply(local, { type: "import", data: draft });
                return { ...C.record(C.create("Peer"), new Map()), suites: [
                    { id: similar ? "other" : data.suites[0].id, name: similar ? "Power_rails" : "Load meter", project: M.record(local) },
                ] };
            }
            const peer = M.project("Thermal limits");
            M.apply(peer, { type: "import", data: draft });
            return { ...C.record(C.create("Peer"), new Map()), suites: [
                { id: data.suites[0].id, name: peer.name, ...(backup ? { project: M.record(peer) } : { draft }) },
            ] };
        }, { example, backup: part === "firstbackup", copy: part === "copyid", renamed, similar: part === "firstsimilar" });
        const stored = () => p.evaluate(() => store.read());
        const before = await stored();
        const load = async () => {
            await click("Import files");
            await p.setInputFiles("[name=file]", pack(incoming));
            await inDialog("Import");
            if (part !== "firstdraft") await inDialog("Load decisions");
            await p.waitForFunction(() => !busy);
        };
        for (const accept of [false, true]) {
            await load();
            assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
            const text = await p.innerText("dialog");
            for (const label of part === "copyid"
                ? ["Project · Power rails (copy) (copy)", "Expected suite · Power rails", "update “Power rails” with work from a separate copy"]
                : [part === "firstsimilar" ? "Saved suite · Power_rails" :
                    part === "firstpeer" ? "Saved suite · Load meter" : "Saved suite · Thermal limits",
                    "Expected suite · Power rails", "Draft ID · thermal"])
                assert.ok(text.includes(label), text);
            assert.deepEqual(await stored(), before);
            await inDialog(accept ? "Use these matches" : "Cancel");
            if (!accept) assert.deepEqual(await stored(), before);
        }
        await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate(() => {
            const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
            const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
            return [suites[0].key, !!suites[1].project, rows.length - 1,
                rows.filter((r) => r.includes("Mel")).map((r) => r[0])];
        }), part === "copyid" ? [null, false, 1, []] : ["thermal", false, example.tests.length + 1, ["Power rails"]]);
        if (renamed) {
            incoming.suites[0].project = await p.evaluate((record) => {
                const q = M.replay(record);
                M.apply(q, { type: "reopen", id: 1 });
                return M.record(q);
            }, incoming.suites[0].project);
        }
        await load();
        assert.equal(await p.innerText("#dialogTitle"), "Import results");
        if (renamed) {
            assert.match(await p.innerText("dialog"), /1 updated/);
            await close();
            await p.reload();
            await p.waitForSelector(".suites");
            assert.deepEqual(await p.evaluate(() => {
                const listed = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                const rows = C.sheets(audit.data, listed).find((s) => s.name === "Tests").rows;
                return rows.filter((r) => r.includes("Mel")).map((r) => r[0]);
            }), []);
        }
        assert.deepEqual(errors, []);
        console.log("PASS · confirm incoming work in a signed manual project · " + part);
        return ctx.close();
    }
    if (["onlypair", "literalpair", "backuppair"].includes(part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const peer = await p.evaluate(async ({ example, literal, backup }) => {
            const own = M.project("Supply");
            const draft = { ...example, project: "psu" };
            M.apply(own, { type: "import", data: draft });
            const test = own.tests[0];
            while (test.questions.some((q) => !q.answer))
                M.apply(own, { type: "resolve", id: test.id, index: test.questions.findIndex((q) => !q.answer),
                    actor: "Mel", answer: "CR-1" });
            M.apply(own, { type: "review", id: test.id, actor: "Mel" });
            const projects = new Map([["local", own]]);
            const local = C.attach(C.create("Rack"), new Map(), [...projects]);
            const peer = { ...C.record(local, projects), suites: [{ id: "r1", name: "Supply", ...(!literal && { draft: "psu" }) }] };
            const entries = literal ? { r1: backup ? M.record(own) : draft } : [draft];
            const bytes = new TextEncoder().encode(JSON.stringify({ ...peer, entries }));
            const result = C.plan(local, projects, [{ file: "rack.json", ...reviewFiles.open(bytes) }]);
            if (result.next.suites[0].pairedRow?.listing !== "r1") throw Error("No previous pairing");
            result.next.suites[0].name = "Local PSU";
            await store.put("local", 0, M.record(own));
            await saveCollection(result.next, [], { version: 0 });
            await openCollection(local.id);
            peer.suites[0].name = "Peer Bench";
            return { ...peer, entries: { [literal ? "r1" : "psu.json"]: "{" } };
        }, { example, literal: part !== "onlypair", backup: part === "backuppair" });
        await click("Projects");
        await inDialog("Open a file");
        await p.setInputFiles("[name=file]", pack(peer));
        await inDialog("Open");
        await p.selectOption("[name=into]", "copy");
        await inDialog("Continue");
        await p.waitForFunction(() => !busy);
        const report = await p.innerText("dialog");
        assert.match(report, /Local PSU/);
        assert.match(report, /cannot read/);
        assert.doesNotMatch(report, /Still without a draft/);
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate(async (id) => {
            const original = await readCollection(id);
            const credit = (c) => c.data.suites.map((s) => [s.name, C.stats(c.projects.get(s.project)).reviewed]);
            return [audit.data.id !== id, credit(audit), credit(original)];
        }, peer.id), [true, [["Local PSU", 1]], [["Local PSU", 1]]]);
        assert.deepEqual(errors, []);
        console.log("PASS · a single damaged pairing keeps the review in a separate copy");
        return ctx.close();
    }
    if (part === "refusedowner") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const [bad, signed] = await p.evaluate(async (example) => {
            const local = C.expect(C.create("Rack"), ["Meter", "PSU"]);
            await saveCollection(local, [], { version: 0 });
            await openCollection(local.id);
            const raw = { ...example, project: "psu" };
            const own = M.project("PSU");
            M.apply(own, { type: "import", data: raw });
            const test = own.tests[0];
            while (test.questions.some((q) => !q.answer))
                M.apply(own, { type: "resolve", id: test.id, index: test.questions.findIndex((q) => !q.answer),
                    actor: "Mel", answer: "CR-1" });
            M.apply(own, { type: "review", id: test.id, actor: "Mel" });
            const peer = C.record(C.create("Peer"), new Map());
            peer.suites.push({ id: "bench", name: "Bench", project: M.record(own) });
            return [raw, peer];
        }, example);
        await click("Import files");
        await p.setInputFiles("[name=file]", [
            { ...pack(bad), name: "Meter.json" }, { ...pack(signed), name: "audit.json" },
        ]);
        await inDialog("Import");
        await inDialog("Load decisions");
        await p.waitForFunction(() => !busy);
        const report = await p.innerText("dialog");
        assert.match(report, /Not loaded\s+Meter.json/);
        assert.match(report, /Still without a draft\s+Meter\s+PSU/);
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate(() => {
            const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
            const tests = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
            return [suites.map((s) => s.name), suites.find((s) => s.project)?.id,
                tests.filter((r) => r.includes("Mel")).map((r) => r[0])];
        }), [["Meter", "PSU", "Bench"], "bench", ["Bench"]]);
        assert.deepEqual(errors, []);
        console.log("PASS · a refused draft cannot redirect a packed sign-off");
        return ctx.close();
    }
    if (part === "reservedid" || part === "reservedname") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const peer = await p.evaluate(async () => {
            const local = C.create("Rack");
            await saveCollection(local, [], { version: 0 });
            await openCollection(local.id);
            return { ...C.record(C.create("Peer"), new Map()), suites: [{ id: "psu", name: "Power supply" }] };
        });
        const byName = part === "reservedname";
        if (byName) peer.suites[0].id = "slot";
        for (const broken of [true, false]) {
            const entries = [{ ...example, project: "psu", ...(broken && { tests: null }) },
                { ...example, project: "power-supply" }];
            await p.getByRole("button", { name: "Import files", exact: true }).first().click();
            const payload = byName ? { "Power supply.json": entries[0], second: entries[1] } : entries;
            await p.setInputFiles("[name=file]", [pack({ ...peer, entries: payload })]);
            await inDialog("Import");
            if (byName && !broken) await inDialog("Use these matches");
            await p.waitForFunction(() => !busy);
            const report = await p.innerText("dialog");
            if (broken) {
                assert.match(report, /Still without a draft\s+Power supply/);
                assert.match(report, byName ? /Power supply\.json.*review\.tests/s : /psu.*review\.tests/s);
            } else assert.doesNotMatch(report, /Not loaded|Still without a draft/);
            await close();
            await p.reload();
            await p.waitForSelector(".suites");
            assert.deepEqual(await p.evaluate(() => audit.data.suites.map((s) => [s.name, s.key])),
                [["Power supply", broken ? null : "psu"], ["power-supply", "power-supply"]]);
        }
        assert.deepEqual(errors, []);
        console.log("PASS · a damaged listing stays missing until corrected · " + part);
        return ctx.close();
    }
    if (part === "editfields") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        await p.evaluate(async () => {
            const own = M.project("Supply");
            M.apply(own, { type: "add", names: ["By hand"], group: "Own" });
            M.apply(own, { type: "evidence", kind: "Finding", id: 1, actor: "Alex · QA", text: "Checked" });
            await store.put("Supply", 0, M.record(own));
            await loadProject("Supply");
        });
        await row("By hand");
        await click("1 finding or evidence entry");
        await click("Edit finding 1");
        await fill("name", "Alex");
        await fill("text", "QA · Checked");
        await fill("actor", "Lee");
        await submit("Save correction");
        await p.reload();
        await p.waitForFunction(() => !busy);
        assert.deepEqual(await p.evaluate(async () => {
            const e = M.replay((await store.read("Supply")).data).tests[0].evidence[0];
            return [e.actor, e.text, e.corrected];
        }), ["Alex", "QA · Checked", "Lee"]);
        assert.deepEqual(errors, []);
        console.log("PASS · a correction with identical display text persists both fields");
        return ctx.close();
    }
    const damaged = ["unreadkey", "unreadid", "unreadname", "unreadspaces", "unreadaccent", "localname", "splitfiles", "emptyfile", "topfield",
        "wrappedkey", "flagkey", "filewrapper", "encodedwrapper", "customwrapper", "cutwrapper", "draftwrapper",
        "countwrapper", "fieldkeys", "fieldgaps", "fieldalias", "tableref", "sharedtable", "cellrefs", "cellids", "topref", "filemeta",
        "wrappedcell", "zerometa", "namedcell", "encodedcell", "formatmeta", "badtext", "blankfile", "invalidfile", "savedgap",
        "fragmentcell", "duplicatefile", "fragmentid", "foreigngap", "nestedfragment", "pathmeta", "lateconflict",
        "directfragment", "duplicatestem", "tableduplicate", "coverage", "tablegap", "listedcopy", "statuslabels", "tablepriority",
        "keyedmanual", "partialmanual", "partialkeys", "partialdamage", "partialempty", "partialpeer",
        "partialforeign", "partialgap", "partialcase", "partialsource", "partialbatch", "partialfinding", "partialdraft", "partialcross",
        "partialthird", "partialspare", "partialclone", "partialalias", "partiallocal", "partialonly", "partialordinal",
        "partialnewer", "partialwithdraw", "partialupper", "partialsnapshot", "partiallabel",
        "manualretry", "manualretrycopy", "manualretrylocal", "manualretrycase", "clashsiblings"];
    if (["secondaryid", "standaloneid", "freshloose", "loosechoice", "literalkey", "unlisted", "notekey", "historyversion", "backuplevel", ...damaged].includes(part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const [signed, update] = await p.evaluate(async ({ example, localName }) => {
            const local = localName ? C.expect(C.create("Rack"), [localName]) : C.create("Rack");
            await saveCollection(local, [], { version: 0 });
            await openCollection(local.id);
            const own = M.project("Bench");
            for (const project of ["core", "psu"])
                M.apply(own, { type: "import", data: { ...example, project } });
            const test = own.tests.find((t) => t.key.startsWith("psu/"));
            while (test.questions.some((q) => !q.answer))
                M.apply(own, { type: "resolve", id: test.id, index: test.questions.findIndex((q) => !q.answer),
                    actor: "Mel", answer: "CR-1" });
            M.apply(own, { type: "review", id: test.id, actor: "Mel" });
            const a = C.pack("A", [{ kind: "backup", file: "bench.json", data: M.record(own) }]);
            const revised = structuredClone({ ...example, project: "psu" });
            revised.tests[0].configuration = "Revised";
            const b = C.pack("B", [{ kind: "draft", file: "psu.json", data: revised }]);
            return [a, b];
        }, { example, localName: part === "localname" ? "Supply" : part === "manualretrylocal" ? "Meter" : "" });
        if (part === "historyversion" || part === "backuplevel") {
            const before = await p.evaluate(() => store.read());
            signed.suites.push({ id: "meter", name: "Meter", draft: { ...example, project: "meter" } });
            if (part === "backuplevel") signed.suites[0].project.level = signed.level + 1;
            else signed.suites[0].project.events.find((e) => e.cmd.type === "import").cmd.data.format = "procedure-review/2";
            await p.getByRole("button", { name: "Import files", exact: true }).first().click();
            await p.setInputFiles("[name=file]", [pack(signed)]);
            await inDialog("Import");
            await p.waitForFunction(() => !busy);
            assert.match(await p.innerText("dialog"), part === "backuplevel" ?
                new RegExp("needs version " + (signed.level + 1) + " of Procedure Review") : /needs a newer version of Procedure Review/);
            assert.deepEqual(await p.evaluate(() => store.read()), before);
            assert.deepEqual(errors, []);
            console.log("PASS · an unsupported version blocks the entire file · " + part);
            return ctx.close();
        }
        if (part === "notekey") {
            const before = await p.evaluate(() => store.read());
            const backup = { ...signed.suites[0].project, name: "Supply" };
            for (const field of ["draft", "notes"]) {
                const suites = [{ id: "t", name: "Thermal", [field]: "psu" }, { id: "s", name: "Supply" }];
                await p.getByRole("button", { name: "Import files", exact: true }).first().click();
                await p.setInputFiles("[name=file]", [pack({ ...signed, suites, backups: [backup] })]);
                await inDialog("Import");
                await inDialog("Load decisions");
                await p.waitForFunction(() => !busy);
                if (field === "draft") {
                    assert.match(await p.innerText("dialog"), /Expected suite · Thermal/);
                    await inDialog("Cancel");
                    assert.deepEqual(await p.evaluate(() => store.read()), before);
                } else {
                    assert.match(await p.innerText("dialog"), /Still without a draft\s+Thermal/);
                    await close();
                }
            }
            await p.reload();
            await p.waitForSelector(".suites");
            assert.deepEqual(await p.evaluate(() => {
                const rows = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                return C.sheets(audit.data, rows).find((s) => s.name === "Tests").rows.filter((r) => r.includes("Mel")).map((r) => r[0]);
            }), ["Supply"]);
            assert.deepEqual(errors, []);
            console.log("PASS · a descriptive note cannot redirect a signed project");
            return ctx.close();
        }
        if (part === "unlisted") {
            const suites = [{ id: "slot", name: "Power rails" }];
            const entry = { ...example, project: "power-rails" };
            delete entry.format;
            await p.getByRole("button", { name: "Import files", exact: true }).first().click();
            await p.setInputFiles("[name=file]", [pack({ ...signed, suites, drafts: [entry, null] })]);
            await inDialog("Import");
            await p.waitForFunction(() => !busy);
            const report = await p.innerText("dialog");
            assert.doesNotMatch(report, /lists suite names only/);
            assert.match(report, /Not loaded\s+power-rails\s+Cannot read/);
            assert.match(report, /drafts\[1\]\s+Cannot read/);
            assert.match(report, /Still without a draft\s+Power rails/);
            assert.deepEqual(errors, []);
            console.log("PASS · the report identifies damaged drafts without a matching listing");
            return ctx.close();
        }
        if (damaged.includes(part)) {
            if (part === "clashsiblings") {
                for (const reverse of [false, true]) {
                    if (reverse) await p.evaluate(async () => {
                        const data = C.create("Reversed");
                        await saveCollection(data, [], { version: 0 });
                        await openCollection(data.id);
                    });
                    const suites = [{ id: "one", name: "Power-Supply" }, { id: "two", name: "Power_Supply" }];
                    if (reverse) suites.reverse();
                    suites.push({ id: "three", name: "Other" });
                    const entries = { "Power Supply.json": { ...example, project: "Other" },
                        second: { ...signed.suites[0].project, name: "Power_Supply" } };
                    await p.getByRole("button", { name: "Import files", exact: true }).first().click();
                    await p.setInputFiles("[name=file]", pack({ ...signed, suites, entries }));
                    await inDialog("Import");
                    await inDialog("Load decisions");
                    await p.waitForFunction(() => !busy);
                    const report = await p.innerText("dialog");
                    assert.match(report, /file name fits/);
                    const missing = report.split("Still without a draft")[1] ?? "";
                    for (const s of suites) assert.ok(missing.includes(s.name), report);
                    await close();
                    await p.reload();
                    await p.waitForSelector(".suites");
                    assert.deepEqual(await p.evaluate(() => {
                        const rows = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                        const tests = C.sheets(audit.data, rows).find((s) => s.name === "Tests").rows;
                        return [rows.map((s) => s.key), tests.filter((r) => r.includes("Mel")).map((r) => r[0])];
                    }), [[null, null, null, "core"], ["Power_Supply [core]"]]);
                }
                assert.deepEqual(errors, []);
                console.log("PASS · filename conflicts preserve all similar rows in both orders");
                return ctx.close();
            }
            const supply = part === "unreadspaces" ? "Supply A" : part === "unreadaccent" ? "Supply Å" : "Supply";
            const second = { ...signed.suites[0].project, name: supply };
            if (part === "tablepriority") {
                const data = { ...signed, suites: [{ id: "backups", name: "Supply" }],
                    drafts: [{ ...example, project: "Supply" }], backups: [second] };
                await p.getByRole("button", { name: "Import files", exact: true }).first().click();
                await p.setInputFiles("[name=file]", pack(data));
                await inDialog("Import");
                await inDialog("Load decisions");
                await p.waitForFunction(() => !busy);
                assert.match(await p.innerText("dialog"), /Still without a draft\s+Supply/);
                await close();
                await p.reload();
                await p.waitForSelector(".suites");
                const rows = await p.evaluate(() => audit.data.suites.map((s) =>
                    [s.key, !!s.needsDraft, !!audit.projects.get(s.project)?.tests.some((t) => t.review)]));
                assert.deepEqual(rows[0], [null, true, false]);
                assert.deepEqual(rows.slice(1).sort(), [["Supply", false, false], ["core", false, true]]);
                assert.deepEqual(errors, []);
                console.log("PASS · matching the table name alone cannot choose between a draft and a signed review");
                return ctx.close();
            }
            const partial = part.startsWith("partial");
            const withdrawal = part === "partialwithdraw" || part === "partiallabel";
            const snapshot = part === "partialsnapshot";
            const upper = part === "partialupper" || snapshot;
            const signedBase = part === "partialclone" || part === "partialalias";
            const empty = ["partialempty", "partialforeign", "partialonly"].includes(part);
            const peer = ["partialpeer", "partialgap", "partialcase", "partialsource", "partialbatch"].includes(part);
            if (partial || ["listedcopy", "statuslabels", "keyedmanual"].includes(part) || part.startsWith("manualretry")) {
                const manual = part !== "statuslabels";
                const retry = part.startsWith("manualretry");
                const copying = retry && part !== "manualretry";
                const lower = part === "manualretrycase";
                const data = { ...signed, suites: [{ id: "s1", name: "Supply", draft: { ...example, project: "expected" },
                    status: { project: "expected", tests: ["[HV] Check range"] } }] };
                if (manual) {
                    const original = await p.evaluate(() => {
                        const own = M.project("Meter");
                        M.apply(own, { type: "add", names: ["Meter"], group: "Bench" });
                        const legacy = { file: "meter.py", revision: "v3", text: "read()", from: 1 };
                        M.apply(own, { type: "edit", id: 1, name: "Meter", group: "Bench", intent: "Read", config: "",
                            depends: [], legacy, target: { ...legacy, file: "Meter.cs" } });
                        M.apply(own, { type: "review", id: 1, actor: "Mel" });
                        return M.record(own);
                    });
                    if (partial) {
                        if (signedBase || snapshot) original.name = "First";
                        const before = signedBase || withdrawal || snapshot ? original : { ...original, events: original.events.slice(0, -1) };
                        data.suites = [{ id: peer ? "u1" : "s1", name: "First", project: before }];
                        if (part === "partialnewer") data.suites[0].name = "Old First";
                        if (upper) data.suites[0].id = "u1";
                        if (part === "partiallocal" || part === "partialnewer" || part === "partialupper") data.suites[0].project = await p.evaluate((before) => {
                            const p = M.replay(before);
                            M.apply(p, { type: "evidence", id: 1, kind: "Finding", actor: "Lee", text: "Local only" });
                            return M.record(p);
                        }, before);
                        if (empty) data.suites.push({ id: "s2", name: "Second" });
                        if (part === "partialordinal") data.suites.push({ id: "s2", name: "Second", project: before });
                        if (part === "partialthird") data.suites.push({ id: "s3", name: "Third", project: before });
                        if (part === "partialspare") data.suites.push({ id: "s3", name: "Power Supply" });
                        await p.getByRole("button", { name: "Import files", exact: true }).first().click();
                        await p.setInputFiles("[name=file]", pack(data));
                        await inDialog("Import");
                        await inDialog("Load decisions");
                        await p.waitForFunction(() => !busy);
                        assert.doesNotMatch(await p.innerText("dialog"), /Not loaded/);
                        if (empty) assert.match(await p.innerText("dialog"), /Still without a draft\s+Second/);
                        else if (part === "partialspare") assert.match(await p.innerText("dialog"), /Still without a draft\s+Power Supply/);
                        else assert.doesNotMatch(await p.innerText("dialog"), /Still without a draft/);
                        await close();
                        data.id = await p.evaluate(() => audit.data.id);
                        data.edited = await p.evaluate(() => audit.data.edited);
                        data.suites[1] = { id: "s2", name: "Second", project: original };
                        if (part === "partialforeign" || (peer && part !== "partialpeer")) data.id = "peer";
                        if (peer) {
                            data.suites[0].id = "s1";
                            if (part === "partialcase") data.suites[0].name = "Fi-rst";
                            if (part === "partialgap") data.suites[0] = { id: "s1", name: "FIRST", needsDraft: true };
                            if (part === "partialsource") data.suites[0] = { id: "s1", name: "First", source: "missing.json" };
                            data.suites.reverse();
                        }
                        if (part === "partialdamage") delete before.format;
                        if (part === "partialthird") {
                            delete data.suites[0].project;
                            data.suites.push({ id: "s3", name: "Third", project: before });
                        }
                        if (part === "partialspare") {
                            data.id = "peer";
                            data.suites[0].id = "s3";
                            data.suites.reverse();
                        }
                        if (part === "partialcross" || withdrawal) {
                            data.id = "peer";
                            data.suites[0].id = "s2";
                            data.suites[1].id = "s1";
                            if (part === "partiallabel") data.suites[0].project = { ...original, name: "First" };
                            if (withdrawal) data.suites[1].project = await p.evaluate((original) => {
                                const peer = M.replay(original);
                                M.apply(peer, { type: "reopen", id: 1 });
                                return M.record(peer);
                            }, original);
                        }
                        if (part === "partiallocal") delete data.suites[0].project;
                        if (part === "partialnewer" || upper) {
                            data.edited = new Date(Date.parse(data.edited) + 60000).toISOString();
                            data.suites[0] = { id: "s1", name: upper ? "FIRST" : "First" };
                            if (upper) data.suites.reverse();
                        }
                        if (part === "partialfinding" || part === "partialdraft" || signedBase) {
                            delete data.suites[0].project;
                            data.suites[1].project = await p.evaluate(({ before, example, part, signedBase }) => {
                                const project = M.replay(before);
                                if (part === "partialclone") project.name = "Second";
                                if (part === "partialfinding")
                                    M.apply(project, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Second only" });
                                else {
                                    M.apply(project, { type: "import", data: { ...example, project: signedBase ? "Second" : "psu" } });
                                    const test = project.tests[1];
                                    while (test.questions.some((q) => !q.answer))
                                        M.apply(project, { type: "resolve", id: test.id,
                                            index: test.questions.findIndex((q) => !q.answer), actor: "Mel", answer: "CR-1" });
                                    M.apply(project, { type: "review", id: test.id, actor: signedBase ? "Pat" : "Mel" });
                                }
                                return M.record(project);
                            }, { before, example, part, signedBase });
                        }
                        if (empty) delete data.suites[0].project;
                        if (part === "partialonly" || part === "partialordinal") data.suites.shift();
                        if (part === "partialordinal") {
                            data.id = "peer";
                            data.suites[0].id = "s1";
                        }
                        if (part === "partialkeys") {
                            data.entries = { s1: before, s2: original };
                            for (const s of data.suites) delete s.project;
                        }
                    } else if (retry) {
                        data.suites = [{ id: "s1", name: original.name }];
                        if (lower) original.name = "meter";
                        data.backups = [original];
                        data.entries = [{ project: "Meter", tests: example.tests }];
                        await p.getByRole("button", { name: "Import files", exact: true }).first().click();
                        await p.setInputFiles("[name=file]", pack(data));
                        await inDialog("Import");
                        await inDialog("Load decisions");
                        await p.waitForFunction(() => !busy);
                        assert.match(await p.innerText("dialog"), /Still without a draft\s+Meter/);
                        await close();
                        await p.reload();
                        await p.waitForSelector(".suites");
                        data.id = await p.evaluate(() => audit.data.id);
                        if (part === "manualretrylocal") assert.notEqual(await p.evaluate(() => audit.data.suites[0].id), "s1");
                        data.entries = [{ ...example, project: lower ? "Meter" : "meter" }];
                    } else {
                        const keyed = part === "keyedmanual";
                        data.suites = [{ id: "s1", name: original.name }, { id: "s2", name: keyed ? "PSU 2" : "Meter (copy)" }];
                        const copy = { ...original, name: data.suites[1].name };
                        if (keyed) data.entries = { s1: original, s2: copy };
                        else data.projects = [original, copy];
                    }
                }
                const savedBeforeMatch = empty && await p.evaluate(() => store.read());
                if (copying) {
                    await click("Projects");
                    await inDialog("Open a file");
                    await p.setInputFiles("[name=file]", pack(data));
                    await inDialog("Open");
                    await p.selectOption("[name=into]", "copy");
                    await inDialog("Continue");
                } else {
                    await p.getByRole("button", { name: "Import files", exact: true }).first().click();
                    if (part === "partialbatch") {
                        const inputs = [];
                        for (const actor of ["Pat", "Lee"]) {
                            const branch = await p.evaluate(({ data, actor }) => {
                                const row = data.suites.find((s) => s.id === "s1");
                                const project = M.replay(row.project);
                                M.apply(project, { type: "evidence", kind: "Finding", id: 1, actor, text: actor });
                                row.project = M.record(project);
                                return data;
                            }, { data, actor });
                            inputs.push({ ...pack(branch), name: actor + ".json" });
                        }
                        await p.setInputFiles("[name=file]", inputs);
                    } else await p.setInputFiles("[name=file]", pack(data));
                    await inDialog("Import");
                }
                if (manual) await inDialog("Load decisions");
                await p.waitForFunction(() => !busy);
                if (part === "partialnewer" || upper) {
                    assert.match(await p.innerText("dialog"), upper ? /First[\s\S]*FIRST/ : /Old First[\s\S]*First/);
                    await inDialog("Replace and import");
                    await p.waitForFunction(() => !busy);
                }
                if (snapshot) {
                    const project = () => p.evaluate(() => store.read(audit.data.suites[0].project));
                    const saved = await project();
                    assert.match(await p.innerText("dialog"), /Project · First[\s\S]*Includes sign-offs[\s\S]*Saved suite · Second[\s\S]*Expected suite · First/);
                    await inDialog("Cancel");
                    await p.reload();
                    await p.waitForSelector(".suites");
                    assert.deepEqual(await p.evaluate(() => audit.data.suites.map((s) => s.name)), ["First"]);
                    assert.deepEqual(await project(), saved);
                    await p.getByRole("button", { name: "Import files", exact: true }).first().click();
                    await p.setInputFiles("[name=file]", pack(data));
                    await inDialog("Import");
                    await inDialog("Load decisions");
                    await inDialog("Replace and import");
                    await inDialog("Use these matches");
                    await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
                    await close();
                    await p.reload();
                    await p.waitForSelector(".suites");
                    assert.deepEqual(await project(), saved);
                    assert.deepEqual(await p.evaluate(() => {
                        const listed = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                        const tests = C.sheets(audit.data, listed).find((s) => s.name === "Tests").rows;
                        return [listed.map((s) => s.name), tests.filter((r) => r.includes("Mel")).map((r) => r[0])];
                    }), [["FIRST"], ["FIRST"]]);
                    assert.deepEqual(errors, []);
                    console.log("PASS · confirm unchanged snapshot without rewriting the signed project");
                    return ctx.close();
                }
                if (part === "partialalias") {
                    assert.match(await p.innerText("dialog"), /Draft ID · Second[\s\S]*Saved suite · Second[\s\S]*Expected suite · First/);
                    await inDialog("Cancel");
                    await p.reload();
                    await p.waitForSelector(".suites");
                    assert.deepEqual(await p.evaluate(() => audit.data.suites.map((s) => audit.projects.get(s.project).tests.length)), [1]);
                    await p.getByRole("button", { name: "Import files", exact: true }).first().click();
                    await p.setInputFiles("[name=file]", pack(data));
                    await inDialog("Import");
                    await inDialog("Load decisions");
                    await inDialog("Use these matches");
                    await p.waitForFunction(() => !busy);
                }
                if (empty) {
                    assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
                    assert.match(await p.innerText("dialog"),
                        /Project · Meter[\s\S]*Includes sign-offs[\s\S]*Also shares its setup with “First”[\s\S]*Expected suite · Second/);
                    await inDialog("Cancel");
                    assert.deepEqual(await p.evaluate(() => store.read()), savedBeforeMatch);
                    await p.getByRole("button", { name: "Import files", exact: true }).first().click();
                    await p.setInputFiles("[name=file]", pack(data));
                    await inDialog("Import");
                    await inDialog("Load decisions");
                    await inDialog("Use these matches");
                    await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
                }
                if (part === "partialordinal") {
                    assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
                    assert.match(await p.innerText("dialog"), /Includes sign-offs[\s\S]*Saved suite · Second[\s\S]*Expected suite · Second/);
                    await inDialog("Use these matches");
                    await p.waitForFunction(() => !busy);
                }
                if (part === "partialkeys") {
                    assert.match(await p.innerText("dialog"), /Includes sign-offs[\s\S]*s2\s+Expected suite · Second/);
                    await inDialog("Use these matches");
                    await p.waitForFunction(() => !busy);
                }
                if (part === "listedcopy") {
                    assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
                    assert.match(await p.innerText("dialog"),
                        /Also shares review history with “Meter \(copy\)”[\s\S]*Expected suite · Meter\b/);
                    assert.match(await p.innerText("dialog"),
                        /Also shares review history with “Meter”[\s\S]*Expected suite · Meter \(copy\)/);
                    await inDialog("Use these matches");
                    await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
                }
                if (part === "partialdamage" || part === "partialsource") assert.match(await p.innerText("dialog"), /Not loaded\s+First/);
                else if (part === "partialbatch") assert.match(await p.innerText("dialog"), /Not loaded[\s\S]*Several histories/);
                else if (part === "partialspare") {
                    assert.doesNotMatch(await p.innerText("dialog"), /Not loaded/);
                    assert.match(await p.innerText("dialog"), /Still without a draft\s+Power Supply/);
                }
                else assert.doesNotMatch(await p.innerText("dialog"), /Still without a draft|Not loaded/);
                await close();
                await p.reload();
                await p.waitForSelector(".suites");
                const rows = await p.evaluate(() => audit.data.suites.map((s) =>
                    [s.name, !!s.needsDraft, !!audit.projects.get(s.project)?.tests[0]?.review]));
                if (signedBase) {
                    const separate = part === "partialclone";
                    assert.deepEqual(rows, separate ? [["First", false, true], ["Second", false, true]] : [["First", false, true]]);
                    assert.deepEqual(await p.evaluate(() => {
                        const listed = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                        const tests = C.sheets(audit.data, listed).find((s) => s.name === "Tests").rows;
                        return tests.filter((r) => r.includes("Pat")).map((r) => r[0]);
                    }), [separate ? "Second" : "First"]);
                } else if (partial) {
                    const finding = part === "partialfinding";
                    const ids = await p.evaluate(() => audit.data.suites.map((s) => s.id));
                    if (part === "partialthird" || part === "partialspare") {
                        assert.deepEqual(ids, ["s1", "s3", "s2"]);
                        assert.deepEqual(rows.splice(1, 1), [[part === "partialthird" ? "Third" : "Power Supply", false, false]]);
                        ids.splice(1, 1);
                    }
                    assert.deepEqual(rows, [[upper ? "FIRST" : "First", false, withdrawal],
                        ["Second", false, !withdrawal && !finding && part !== "partialdraft"]]);
                    assert.equal(ids[0], peer || upper ? "u1" : "s1");
                    if (part === "partialcross" || withdrawal) assert.notEqual(ids[1], ids[0]);
                    else assert.equal(ids[1], "s2");
                    assert.deepEqual(await p.evaluate((finding) => {
                        const listed = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                        const name = finding ? "Findings and evidence" : "Tests";
                        const rows = C.sheets(audit.data, listed).find((s) => s.name === name).rows;
                        return rows.filter((r) => r.includes(finding ? "Second only" : "Mel")).map((r) => r[0]);
                    }, finding), [withdrawal ? "First" : "Second"]);
                } else if (retry) {
                    assert.deepEqual(rows, [["Meter", false, false], [lower ? "meter" : "Meter", false, true]]);
                    assert.equal(await p.evaluate(() => audit.data.suites[0].id), "s1");
                    if (copying) assert.notEqual(await p.evaluate(() => audit.data.id), data.id);
                    assert.deepEqual(await p.evaluate(() => {
                        const listed = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                        const tests = C.sheets(audit.data, listed).find((s) => s.name === "Tests").rows;
                        return tests.filter((r) => r.includes("Mel")).map((r) => r[0]);
                    }), [lower ? "meter" : "Meter [" + await p.evaluate(() => audit.data.suites[1].id) + "]"]);
                } else assert.deepEqual(rows, data.suites.map((s) => [s.name, false, manual]));
                if (part === "keyedmanual") {
                    data.id = await p.evaluate(() => audit.data.id);
                    await click("Projects");
                    await inDialog("Open a file");
                    await p.setInputFiles("[name=file]", pack(data));
                    await inDialog("Open");
                    await p.selectOption("[name=into]", "copy");
                    await inDialog("Continue");
                    await inDialog("Load decisions");
                    await p.waitForFunction(() => !busy);
                    assert.doesNotMatch(await p.innerText("dialog"), /Still without a draft|Not loaded/);
                    await close();
                    await p.reload();
                    await p.waitForSelector(".suites");
                    assert.notEqual(await p.evaluate(() => audit.data.id), data.id);
                    assert.deepEqual(await p.evaluate(() => {
                        const listed = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                        const tests = C.sheets(audit.data, listed).find((s) => s.name === "Tests").rows;
                        return tests.filter((r) => r.includes("Mel")).map((r) => r[0]);
                    }), ["Meter", "PSU 2"]);
                }
                assert.deepEqual(errors, []);
                console.log("PASS · listed reviews survive import and reload · " + part);
                return ctx.close();
            }
            if (part === "lateconflict") {
                const rack = (project) => pack({ ...signed, suites: [
                    { id: "a", name: "Other", draft: { ...example, project: "other" } },
                    { id: "b", name: "Supply", draft: { ...example, project } },
                ] });
                for (const [i, data] of [rack("other"), pack(second), rack("expected")].entries()) {
                    await p.getByRole("button", { name: "Import files", exact: true }).first().click();
                    await p.setInputFiles("[name=file]", data);
                    await inDialog("Import");
                    if (i === 1) await inDialog("Load decisions");
                    await p.waitForFunction(() => !busy);
                    const report = await p.innerText("dialog");
                    if (i === 0) assert.match(report, /Not loaded/);
                    if (i < 2) assert.match(report, /Still without a draft\s+Supply/);
                    else assert.doesNotMatch(report, /Still without a draft|Not loaded/);
                    await close();
                    await p.reload();
                    await p.waitForSelector(".suites");
                    const rows = await p.evaluate(() => audit.data.suites.map((s) => [s.key, !!s.needsDraft]));
                    assert.deepEqual(rows, [["other", false], [i < 2 ? null : "expected", i < 2], ...(i ? [["core", false]] : [])]);
                }
                assert.deepEqual(errors, []);
                console.log("PASS · a late draft conflict survives reload, a separate backup and a corrected retry");
                return ctx.close();
            }
            if (part === "savedgap" || part === "foreigngap") {
                await p.evaluate(async (data) => {
                    await store.put("saved", 0, data);
                    const col = C.expect(audit.data, ["Supply"]);
                    col.suites[0].needsDraft = true;
                    await saveCollection(col, [], audit);
                    await openCollection(col.id);
                }, second);
                const before = await p.evaluate(() => store.read());
                const old = await p.evaluate(() => C.record(audit.data, audit.projects));
                delete old.suites[0].needsDraft;
                if (part === "foreigngap") {
                    old.id = crypto.randomUUID();
                    old.suites[0].project = second;
                } else old.signed = [second];
                await click("Import files");
                await p.setInputFiles("[name=file]", pack(old));
                await inDialog("Import");
                await inDialog("Load decisions");
                await p.waitForFunction(() => !busy);
                assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
                const prompt = await p.innerText("dialog");
                for (const label of ["Expected suite · Supply", "Draft ID · core", "Includes sign-offs"])
                    assert.ok(prompt.includes(label), prompt);
                await inDialog("Cancel");
                assert.deepEqual(await p.evaluate(() => store.read()), before);
                if (part === "foreigngap") {
                    assert.deepEqual(errors, []);
                    console.log("PASS · confirm a foreign backup despite a shared listing ID and name");
                    return ctx.close();
                }
                for (const accept of [false, true]) {
                    await click("Add suites");
                    await p.locator("dialog summary").click();
                    await p.check('[name=project][value="saved"]');
                    await inDialog("Add suites");
                    await p.waitForFunction(() => !busy);
                    assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
                    const text = await p.innerText("dialog");
                    for (const label of ["Expected suite · Supply", "Draft ID · core", "Includes sign-offs"])
                        assert.ok(text.includes(label), text);
                    assert.deepEqual(await p.evaluate(() => store.read()), before);
                    await inDialog(accept ? "Use these matches" : "Cancel");
                    await p.locator("dialog").waitFor({ state: "hidden" });
                    if (!accept) assert.deepEqual(await p.evaluate(() => store.read()), before);
                }
                await p.reload();
                await p.waitForSelector(".suites");
                assert.deepEqual(await p.evaluate(() => audit.data.suites.map((s) => [s.key, !!s.needsDraft])), [["core", false]]);
                assert.deepEqual(errors, []);
                console.log("PASS · confirm a saved project before assigning its sign-off to a missing draft");
                return ctx.close();
            }
            const byId = ["unreadid", "encodedwrapper", "customwrapper", "countwrapper", "fragmentid"].includes(part);
            const byName = ["unreadname", "localname", "unreadspaces", "unreadaccent"].includes(part);
            const custom = part === "wrappedkey" || part === "flagkey";
            const split = ["splitfiles", "topfield", "filewrapper", "draftwrapper"].includes(part) || custom;
            const hint = split ? { source: "intended" } : byId ? { source: "expected" } : byName ? {} : { draft: "expected.json" };
            const suites = [part === "cutwrapper" ? { id: "intended", name: "Supply" } : { id: "slot", name: supply, ...hint }];
            if (["tableref", "directfragment", "tableduplicate"].includes(part)) suites[0].draft = "entries";
            if (part === "duplicatestem") delete suites[0].draft;
            const shared = part === "sharedtable" || part === "tablegap";
            const separate = part === "blankfile";
            if (separate) suites.splice(0, 1, { id: "slot", name: "Supply" }, { id: "spare", name: "Other" },
                { id: "batch", name: "Batch" });
            if (part === "badtext") suites.splice(0, 1, { id: "slot", name: "Supply" });
            const refused = part === "namedcell" || part === "encodedcell";
            if (refused) suites.splice(0, 1, { id: "slot", name: "Supply" }, { id: "batch", name: "Batch" });
            const fragment = part === "fragmentcell" || part === "nestedfragment";
            const cellrefs = fragment || ["cellrefs", "cellids", "wrappedcell"].includes(part);
            if (cellrefs) suites.push({ id: "spare", name: "Other", source: "other.json" }, { id: "batch", name: "Batch" });
            if (part === "cellids" || part === "wrappedcell" || fragment) {
                delete suites[0].draft;
                delete suites[1].source;
            }
            if (part === "topref") suites.splice(0, 1, { id: "slot", name: "Supply", source: "custom" },
                { id: "spare", name: "Other", source: "data" });
            const metaKey = part === "filemeta" ? "file" : part === "zerometa" ? "size" :
                part === "coverage" ? "coverage" : part === "pathmeta" ? "owner" : part === "formatmeta" ? "meta" : null;
            if (metaKey) suites.splice(0, 1, { id: "slot", name: "Supply", source: "custom" },
                { id: "data", name: "Data" }, { id: metaKey, name: "File" });
            if (shared) suites.splice(0, 1, { id: "slot", name: "Supply", source: "entries" },
                { id: "spare", name: "Other", source: "entries" });
            if (part === "tablegap") suites.splice(0, 2, { id: "entries", name: "Supply" }, { id: "other", name: "Other" });
            const keys = ["fieldkeys", "fieldgaps", "fieldalias"].includes(part);
            const alias = part === "fieldalias";
            if (keys) suites.splice(0, 1, alias ? { id: "slot", name: "Supply", source: "expected" } :
                { id: "project", name: "Supply" }, { id: "tests", name: "Other" });
            for (const broken of [true, false]) {
                const expected = { ...example, project: "expected" };
                if (broken) delete expected.format;
                const key = part === "unreadspaces" ? "Supply  A.json" : part === "unreadaccent" ? "Supply A\u030a.json" :
                    byName ? "Supply.json" : "expected.json";
                const unreadable = part === "emptyfile" ? "" : "{";
                const entries = byId ? [second, expected] : { [key]: broken ? unreadable : expected, second };
                await p.getByRole("button", { name: "Import files", exact: true }).first().click();
                const intended = !broken ? expected : part === "flagkey" ? false : { data: example };
                const encoded = JSON.stringify({ ...example, project: "expected" });
                const fields = part === "encodedwrapper" || part === "customwrapper" ? {
                    [part === "encodedwrapper" ? "entries" : "batch"]: {
                        "arbitrary.json": !broken ? expected : part === "encodedwrapper" ? [example, encoded] : { data: encoded },
                    },
                    backups: [second],
                } : part === "fragmentid" ? {
                    entries: [second, broken ? { project: "expected", generator: example.generator, sources: example.sources } : expected],
                } : part === "countwrapper" ? {
                    entries: { arbitrary: broken ? { project: "rack", tests: 2, data: [example, encoded] } : expected },
                    backups: [second],
                } : metaKey ? {
                    custom: broken ? {
                        [metaKey]: metaKey === "coverage" ? { tests: ["[HV] Check range"] } :
                            metaKey === "owner" ? { project: "Rack 4", owner: "Lee", sources: [{ path: "a.bas" }] } :
                            metaKey === "size" ? 0 : metaKey === "meta" ? { format: "json", path: "expected.json" } : "expected.json",
                        data: { ...example, project: "expected" },
                    } : expected,
                    drafts: [{ ...example, project: metaKey }], backups: [second],
                } : part === "topref" ? {
                    custom: broken ? { data: { ...example, project: "expected" } } : expected,
                    data: { ...example, project: "other" }, backups: [second],
                } : separate ? {
                    batch: { slot: broken ? null : expected, spare: { ...example, project: "other" } },
                } : part === "badtext" ? {
                    slot: broken ? "{'format': 'procedure-review/1', 'project': 'expected'}" : expected, backups: [second],
                } : refused ? {
                    ...(broken ? { batch: part === "namedcell" ? { "Supply.json": { data: encoded } } :
                        JSON.stringify({ slot: { data: encoded } }) } : { entries: { slot: expected } }),
                    drafts: [{ ...example, project: "batch" }], backups: [second],
                } : part === "wrappedcell" || fragment ? {
                    batch: { slot: !broken ? expected : part === "fragmentcell" ? '{"tests":null}' :
                        part === "nestedfragment" ? { data: ['{"tests":null}'] } : { data: encoded },
                        spare: { ...example, project: "other" } },
                    drafts: [{ ...example, project: "batch" }], backups: [second],
                } : part === "cellids" ? {
                    batch: broken ? { slot: "{", spare: "{" } : { slot: expected, spare: { ...example, project: "auxiliary" } },
                    drafts: [{ ...example, project: "batch" }], backups: [second],
                } : cellrefs ? {
                    batch: { "expected.json": expected, "other.json": { ...example, project: "other" } },
                    drafts: [{ ...example, project: "batch" }], backups: [second],
                } : part === "tablegap" ? {
                    entries: [{ ...example, project: "other" }, broken ? { tests: expected.tests } :
                        { ...example, project: "supply" }], backups: [second],
                } : shared ? {
                    entries: [{ ...example, project: "other" }, broken ? { format: example.format, tests: [] } :
                        { ...example, project: "supply" }], backups: [second],
                } : part === "directfragment" ? {
                    entries: broken ? { tests: expected.tests } : expected, backups: [second],
                } : part === "tableduplicate" ? {
                    entries: broken ? { "supply.json": { ...expected, format: example.format },
                        "supply.draft.json": { ...expected, format: example.format }, "Supply.project.json": second } :
                        { slot: expected },
                } : part === "duplicatestem" ? {
                    entries: broken ? { "Supply.json": { ...expected, format: example.format },
                        "Supply.draft.json": { ...expected, format: example.format } } : { slot: expected },
                } : part === "tableref" ? {
                    entries: broken ? { data: expected } : expected, backups: [second],
                } : alias ? {
                    entries: broken ? expected : { slot: expected, tests: { ...example, project: "other" } },
                    backups: [second],
                } : keys ? {
                    entries: part === "fieldgaps" && broken ? { project: "", tests: null } :
                        { project: JSON.stringify(expected), tests: { ...example, project: "other" } },
                    backups: [second],
                } : custom ? { records: { intended }, backups: [second] } :
                    part === "cutwrapper" ? { batch: { intended: broken ? { data: encoded.slice(0, -1) } : expected }, backups: [second] } :
                    part === "draftwrapper" ? { intended: broken ? { draft: example } : expected, backups: [second] } :
                    part === "filewrapper" ? { intended: broken ? { data: example, filename: "psu.json" } : expected, backups: [second] } :
                    part === "topfield" ? { intended: expected, backups: [second] } :
                    split ? { files: { intended: expected }, backups: [second] } : { entries };
                const invalid = part === "invalidfile";
                const duplicate = part === "duplicatefile";
                const inputs = [pack(invalid || duplicate ? {
                    ...signed, suites: [{ id: "slot", name: "Supply",
                        draft: broken && invalid ? { ...example, project: "expected", tests: [] } : { ...example, project: "expected" } }],
                    ...(duplicate && broken && { entries: [{ ...example, project: "expected" }] }),
                } : { ...signed, suites, ...fields })];
                if (separate || invalid || duplicate || part === "duplicatestem")
                    inputs.push({ ...pack(second), name: "Supply.project.json" });
                await p.setInputFiles("[name=file]", inputs);
                await inDialog("Import");
                if (part !== "tableduplicate" || broken) await inDialog("Load decisions");
                if (byName && !broken) await inDialog("Use these matches");
                await p.waitForFunction(() => !busy);
                const report = await p.innerText("dialog");
                if (broken) {
                    assert.match(report, /Still without a draft\s+Supply/);
                    assert.match(report, duplicate || part === "duplicatestem" || part === "tableduplicate" ? /more than one draft or backup/ :
                        invalid ? /Not loaded/ : /cannot read/);
                    if (separate || fragment) assert.match(report, /batch\[slot\]/);
                } else if (separate) {
                    assert.doesNotMatch(report, /Not loaded|Still without a draft\s+Supply/);
                    assert.match(report, /Still without a draft\s+Batch/);
                } else if (metaKey) {
                    assert.doesNotMatch(report, /Not loaded|Still without a draft\s+Supply/);
                    assert.match(report, /Still without a draft\s+Data/);
                } else assert.doesNotMatch(report, /Not loaded|Still without a draft/);
                await close();
                await p.reload();
                await p.waitForSelector(".suites");
                assert.deepEqual(await p.evaluate(() => {
                    const rows = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                    const tests = C.sheets(audit.data, rows).find((s) => s.name === "Tests").rows;
                    return [rows.map((s) => s.key), tests.filter((r) => r.includes("Mel")).map((r) => r[0])];
                }), [[broken ? null : shared ? "supply" : "expected",
                    ...(keys || shared ? [keys && part !== "fieldkeys" && broken ? null : "other"] : []),
                    ...(part === "topref" ? ["other"] : []),
                    ...(metaKey ? [null, metaKey] : []),
                    ...(refused ? ["batch"] : []),
                    ...(separate ? [broken ? null : "other", null] : []),
                    ...(cellrefs ? [part === "cellids" ? broken ? null : "auxiliary" : "other", "batch"] : []),
                    "core"], [supply + " [core]"]]);
            }
            assert.deepEqual(errors, []);
            console.log("PASS · an unreadable reference cannot take an independent signed review · " + part);
            return ctx.close();
        }
        const first = part === "standaloneid" ? signed.suites[0].project : signed;
        const literal = part === "literalkey";
        const choice = part === "loosechoice" || literal;
        const fresh = part === "freshloose" || choice;
        if (fresh) {
            first.entries = [{ ...first.suites[0].project, name: "Supply" }, { ...example, project: "psu", tests: null }];
            first.suites = [{ id: "psu", name: "Bench" }];
            if (choice) first.suites.push({ id: "aux", name: "Supply" });
            update.entries = [update.suites[0].draft];
            update.suites = first.suites;
            if (literal) {
                first.entries = { "Supply.project.json": first.entries[0], "bad.json": first.entries[1] };
                first.suites[0] = { id: "slot", name: "Bench", draft: "Supply.project.json" };
                update.entries = { "Bench.draft.json": update.entries[0] };
                update.suites = [{ id: "slot", name: "Bench", draft: "Bench.draft.json" }, first.suites[1]];
            }
        }
        for (const batch of [fresh ? [first] : [first, update], [update]]) {
            await p.getByRole("button", { name: "Import files", exact: true }).first().click();
            await p.setInputFiles("[name=file]", batch.map((data) => ({ ...pack(data), name: data === first ? "A.json" : "B.json" })));
            await inDialog("Import");
            if (batch.includes(first)) await inDialog("Load decisions");
            await p.waitForFunction(() => !busy);
            if (literal && batch.includes(first)) {
                const prompt = await p.innerText("dialog");
                assert.match(prompt, /Project · Supply/);
                assert.match(prompt, /Expected suite · Bench/);
                assert.match(prompt, /Includes sign-offs/);
                await inDialog("Use these matches");
                await p.waitForFunction(() => !busy);
            }
            const report = await p.innerText("dialog");
            if (fresh && batch.includes(first)) assert.match(report, /review\.tests/);
            else if (batch.length === 2) assert.match(report, /A\.json\. Import this file again/);
            else assert.doesNotMatch(report, /Not loaded/);
            if (choice) assert.match(report, /Still without a draft\s+Supply/);
            else assert.doesNotMatch(report, /Still without a draft/);
            await close();
            await p.reload();
            await p.waitForSelector(".suites");
            assert.deepEqual(await p.evaluate(() => {
                const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                const tests = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
                return [suites.map((s) => s.name), tests.filter((r) => r.includes("Mel")).map((r) => r[0])];
            }), [choice ? ["Bench", "Supply"] : ["Bench"], batch.includes(first) ? ["Bench"] : []]);
        }
        assert.deepEqual(errors, []);
        console.log("PASS · retry a secondary draft without a false gap or stale approval · " + part);
        return ctx.close();
    }
    if (["sameproject", "differentids", "threefiles", "loosearray", "damagedrow", "longretry"].includes(part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const [draft, signed] = await p.evaluate(async (example) => {
            const local = C.create("Rack");
            await saveCollection(local, [], { version: 0 });
            await openCollection(local.id);
            const raw = { ...example, project: "psu" };
            const own = M.project("Power supply");
            M.apply(own, { type: "import", data: raw });
            const questions = own.tests[0].questions;
            while (questions.some((q) => !q.answer))
                M.apply(own, { type: "resolve", id: 1, index: questions.findIndex((q) => !q.answer),
                    actor: "Mel", answer: "CR-1" });
            M.apply(own, { type: "review", id: 1, actor: "Mel" });
            const peer = (id, entry) => ({ ...C.record(C.create(id), new Map()), id, suites: [{ id: "psu", ...entry }] });
            return [peer("A", { name: "psu", draft: raw }), peer("B", { name: own.name, project: M.record(own) })];
        }, example);
        if (part !== "sameproject") signed.suites[0].id = "local-power";
        if (part === "loosearray") {
            const [row] = signed.suites;
            row.name = "psu";
            signed.entries = [{ ...row.project, name: "psu" }];
            delete row.project;
        }
        const files = [part === "loosearray" ? draft.suites[0].draft : draft, signed];
        if (part === "longretry") {
            const [row] = signed.suites;
            row.project.name = "P".repeat(170);
            row.name = row.project.name.slice(0, 160);
            signed.entries = { [row.name + ".json"]: row.project };
            delete row.project;
            files[0] = draft.suites[0].draft;
        }
        const damaged = part === "damagedrow";
        if (damaged) {
            const raw = draft.suites[0].draft;
            signed.suites.push({ id: "b", name: "Thermal", draft: { ...raw, project: "thermal" } });
            files[0] = raw;
            files[1] = structuredClone(signed);
            files[1].suites[1].draft = { ...raw, tests: null };
        }
        if (part === "threefiles") files.splice(1, 0, draft.suites[0].draft);
        for (const batch of [files, [signed]]) {
            await p.getByRole("button", { name: "Import files", exact: true }).first().click();
            await p.setInputFiles("[name=file]", batch.map((data) => ({ ...pack(data), name: (data.id ?? "psu") + ".json" })));
            await inDialog("Import");
            await inDialog("Load decisions");
            await p.waitForFunction(() => !busy);
            const report = await p.innerText("dialog");
            if (batch.length > 1) assert.match(report, /Import the newer backup on its own/);
            else assert.doesNotMatch(report, /Not loaded/);
            if (damaged && batch.length > 1) assert.match(report, /Still without a draft[\s\S]*Thermal/);
            else assert.doesNotMatch(report, /Still without a draft/);
            await close();
            await p.reload();
            await p.waitForSelector(".suites");
            assert.equal(await p.evaluate(() => audit.data.suites.length), damaged ? 2 : 1);
        }
        assert.deepEqual(await p.evaluate(() => {
            const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
            const tests = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
            return tests.filter((r) => r.includes("Mel")).map((r) => r[0]);
        }), ["psu"]);
        assert.deepEqual(errors, []);
        console.log("PASS · one signed suite after retrying a renamed export of the same draft");
        return ctx.close();
    }
    if (part === "batchids") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const records = await p.evaluate(async () => {
            const local = C.create("Rack");
            await saveCollection(local, [], { version: 0 });
            await openCollection(local.id);
            const own = M.project("Power rails");
            M.apply(own, { type: "add", names: ["Meter"], group: "Bench" });
            const legacy = { file: "test.py", revision: "v3", text: "read()", from: 1 };
            M.apply(own, { type: "edit", id: 1, name: "Meter", group: "Bench", intent: "Read", config: "",
                depends: [], legacy, target: { ...legacy, file: "Test.cs" } });
            M.apply(own, { type: "review", id: 1, actor: "Mel" });
            const peer = (id, name) => ({ ...C.record(C.create(name), new Map()), id, suites: [{ id: "s-1", name }] });
            const thermal = peer("A", "Thermal limits"), power = peer("B", own.name);
            power.suites[0].project = structuredClone(M.record(own));
            M.apply(own, { type: "reopen", id: 1 });
            thermal.entries = { "Thermal limits.json": M.record(own) };
            return [thermal, power];
        });
        const inputs = records.map((record) => ({ ...pack(record), name: record.id + ".json" }));
        for (const batch of [inputs, [...inputs].reverse()]) {
            await p.getByRole("button", { name: "Import files", exact: true }).first().click();
            await p.setInputFiles("[name=file]", batch);
            await inDialog("Import");
            await inDialog("Load decisions");
            await p.waitForFunction(() => !busy);
            assert.equal(await p.innerText("#dialogTitle"), "Import results");
            const report = await p.innerText("dialog");
            assert.match(report, /file name fits “Thermal limits”.*contents fit “Power rails”/);
            assert.match(report, /Still without a draft\s+Thermal limits/);
            await close();
            await p.reload();
            await p.waitForSelector(".suites");
            assert.deepEqual(await p.evaluate(() => {
                const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                const sheets = C.sheets(audit.data, suites);
                const summary = sheets.find((s) => s.name === "Summary").rows;
                const tests = sheets.find((s) => s.name === "Tests").rows;
                return [suites.length, summary.find((r) => r[0] === "Thermal limits"),
                    tests.filter((r) => r.includes("Mel")).map((r) => r[0])];
            }), [2, ["Thermal limits", "No draft yet"], ["Power rails"]]);
        }
        assert.deepEqual(errors, []);
        console.log("PASS · separate conflicting suite IDs across collections before comparing reviews");
        return ctx.close();
    }
    if (part === "draftspare" || part === "draftmanual") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const manual = part === "draftmanual";
        const incoming = await p.evaluate(async ({ example, manual }) => {
            const local = C.expect(C.create("Local"), ["Power Supply", "First"]);
            const project = M.project("psu");
            const draft = { ...example, project: "psu" };
            M.apply(project, { type: "import", data: draft });
            const test = project.tests[0];
            while (test.questions.some((q) => !q.answer))
                M.apply(project, { type: "resolve", id: 1, index: test.questions.findIndex((q) => !q.answer),
                    actor: "Mel", answer: "CR-1" });
            M.apply(project, { type: "review", id: 1, actor: "Mel" });
            local.suites[0].id = "s1";
            if (manual) {
                const own = M.project("Power Supply");
                M.apply(own, { type: "add", names: ["Meter"], group: "Bench" });
                const legacy = { file: "test.py", revision: "v3", text: "read()", from: 1 };
                M.apply(own, { type: "edit", id: 1, name: "Meter", group: "Bench", intent: "Read", config: "",
                    depends: [], legacy, target: { ...legacy, file: "Test.cs" } });
                M.apply(own, { type: "review", id: 1, actor: "Lee" });
                local.suites[0].project = "manual";
                await store.put("manual", 0, M.record(own));
            }
            Object.assign(local.suites[1], { id: "s2", key: "psu", project: "local" });
            await store.put("local", 0, M.record(project));
            await saveCollection(local, [], { version: 0 });
            await openCollection(local.id);
            const peer = C.record(C.create("Peer"), new Map());
            draft.tests[0].configuration = "Revised";
            return { ...peer, suites: [{ id: "s1", name: "First", draft }] };
        }, { example, manual });
        await click("Import files");
        await p.setInputFiles("[name=file]", pack(incoming));
        await inDialog("Import");
        await p.waitForFunction(() => !busy);
        const report = await p.innerText("dialog");
        assert.doesNotMatch(report, /Not loaded/);
        assert.match(report, /1 review reopened/);
        if (manual) assert.doesNotMatch(report, /Still without a draft/);
        else assert.match(report, /Still without a draft\s+Power Supply/);
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate(() => {
            const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
            const tests = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
            return [suites.map((s) => [s.id, s.name, !!s.project]), suites[1].project.tests[0].config,
                tests.some((r) => r.includes("Mel")), tests.filter((r) => r.includes("Lee")).map((r) => r[0])];
        }), [[["s1", "Power Supply", manual], ["s2", "First", true]], "Revised", false, manual ? ["Power Supply"] : []]);
        assert.deepEqual(errors, []);
        console.log("PASS · a returning draft reopens its signed test without taking a foreign ID · " + part);
        return ctx.close();
    }
    const keyedBoards = ["wrongkey", "renamedkey", "peerkey", "shadowkey", "wrongreference", "oldlabel",
        "sharedtemplate", "localrename", "emptyreference", "partialtemplate", "namesonly",
        "deeptemplate", "blanktemplate", "formertemplate", "firstblank", "firstempty", "firstsetup",
        "matchingtemplate", "inlinefirst", "firstfinding"].includes(part);
    if (keyedBoards || ["attachedboards", "renamedboards", "boardcollision", "renamedreturn", "unchangedreturn", "signedcollision",
        "backupfirst", "peeroccupies", "relayed", "renumberedreturn", "twolabels", "shiftolder", "samename"].includes(part)) {
        const collision = part === "signedcollision";
        const twoLabels = part === "twolabels";
        const shifted = part === "shiftolder";
        const sameName = part === "samename";
        const occupied = part === "peeroccupies";
        const renumbered = part === "renumberedreturn";
        const identical = part === "unchangedreturn" || part === "backupfirst" || occupied || part === "relayed" ||
            renumbered || twoLabels || shifted || sameName;
        const returning = part === "renamedreturn" || identical || collision;
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const incoming = await p.evaluate(async ({ mode, keyedBoards }) => {
            const local = C.expect(C.create("Local"), ["Board A", "Board D"]);
            const t = M.project("Template (copy)");
            M.apply(t, { type: "add", names: ["Meter"], group: "Bench" });
            const legacy = { file: "test.py", revision: "v3", text: "read()", from: 1 };
            M.apply(t, { type: "edit", id: 1, name: "Meter", group: "Bench", intent: "Read", config: "",
                depends: [], legacy, target: { ...legacy, file: "Test.cs" } });
            const projects = new Map();
            for (const [i, s] of local.suites.entries()) {
                s.project = "local-" + i;
                projects.set(s.project, structuredClone(t));
                await store.put(s.project, 0, M.record(t));
            }
            const firstApproval = ["firstblank", "firstempty", "firstsetup", "matchingtemplate", "inlinefirst", "firstfinding"].includes(mode);
            const approve = () => M.apply(projects.get("local-1"), { type: "review", id: 1, actor: "Mel" });
            if (!firstApproval) approve();
            if (keyedBoards) {
                const signed = projects.get("local-1");
                const deep = firstApproval || ["deeptemplate", "blanktemplate", "formertemplate"].includes(mode);
                if (mode === "partialtemplate" || deep) local.suites.push({ id: "b", name: "Board B", key: null });
                for (const row of local.suites) {
                    if ((mode === "emptyreference" || deep) && row.name === "Board D") {
                        row.project = null;
                        if (mode === "matchingtemplate") row.name = "Template";
                        if (mode === "blanktemplate" || mode === "firstblank") {
                            row.project = "blank";
                            await store.put(row.project, 0, M.record(M.project("Template")));
                        }
                        continue;
                    }
                    if (deep && !["firstsetup", "firstfinding"].includes(mode) && row.name === "Board B")
                        M.apply(signed, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text: "B1" });
                    row.project = "signed-" + row.id;
                    const template = deep || ["oldlabel", "localrename", "namesonly"].includes(mode) ||
                        (["sharedtemplate", "partialtemplate"].includes(mode) && row.name !== "Board D");
                    await store.put(row.project, 0, M.record({ ...signed, name: template ? "Template" : row.name }));
                }
                if (!["wrongkey", "oldlabel", "localrename", "namesonly", "sharedtemplate", "partialtemplate"].includes(mode))
                    local.suites[0].name = "Bench A";
                if (mode === "formertemplate") {
                    const row = local.suites[0];
                    row.name = "Template";
                    C.renameSuite(row, "Bench A", { ...signed, name: "Template" });
                }
                if (mode === "shadowkey") {
                    local.suites.push({ id: "spare", name: "Spare", key: null, project: "template" });
                    await store.put("template", 0, M.record({ ...t, name: "BOARD A" }));
                }
                await saveCollection(local, [], { version: 0 });
                await openCollection(local.id);
                if (mode === "sharedtemplate") {
                    const suites = local.suites.map(({ id, name }) => ({ id, name }));
                    const original = structuredClone(M.record({ ...signed, name: "Template" }));
                    M.apply(signed, { type: "reopen", id: 1 });
                    return { ...C.record(C.create("Local"), new Map()), id: local.id, suites,
                        entries: { [suites[0].id]: original, [suites[1].id]: M.record({ ...signed, name: "Template" }) } };
                }
                if (mode === "oldlabel")
                    return { ...C.record(C.create("Peer"), new Map()), id: "peer",
                        suites: local.suites.map(({ name }, i) => ({ id: i ? "peer-d" : "peer-a",
                            name, project: M.record({ ...signed, name: "Template" }) })) };
                if (mode === "firstfinding")
                    M.apply(signed, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text: "Input D" });
                else if (firstApproval) approve();
                if (mode !== "emptyreference" && !deep) M.apply(signed, { type: "reopen", id: 1 });
                const id = mode === "peerkey" ? "peer-d" : local.suites[1].id;
                const backup = M.record({ ...signed, name: mode === "shadowkey" ? "BOARD A" : "Board A" });
                if (mode === "partialtemplate" || deep) backup.name = "Template";
                if (mode === "inlinefirst")
                    return { ...C.record(C.create("Peer"), new Map()), id: "peer",
                        suites: [{ id, name: "Board D", project: backup }] };
                if (mode === "matchingtemplate")
                    return { ...C.record(C.create("Local"), new Map()), id: local.id,
                        suites: [{ id, name: "Template", file: "x17.json" }], files: { "x17.json": backup } };
                if (["namesonly", "blanktemplate", "formertemplate", "firstblank"].includes(mode))
                    return { ...C.record(C.create("Local"), new Map()), id: local.id,
                        suites: [{ id, name: "Board D", file: "x17.json" }], files: { "x17.json": backup } };
                if (deep || ["wrongreference", "emptyreference", "partialtemplate"].includes(mode))
                    return { ...C.record(C.create("Peer"), new Map()), id: "peer",
                        suites: [{ id: "peer-d", name: "Board D", file: "x17.json" }], files: { "x17.json": backup } };
                return { ...C.record(C.create("Local"), new Map()), id: mode === "peerkey" ? "peer" : local.id,
                    suites: [{ id, name: "Board D" }], entries: { [id]: backup } };
            }
            const peer = C.record(local, projects);
            Object.assign(peer.suites[1], { id: "new-c", name: "Board C" });
            if (mode === "renamedboards") {
                local.suites.pop();
                peer.suites[1].project.name = "Board C";
            }
            if (mode === "boardcollision" || mode === "renamedreturn") {
                local.suites.push({ id: "new-c", name: "Supply", key: null, project: null });
                peer.id = "peer";
            }
            if (mode === "renumberedreturn") peer.suites[0].id = "peer-a";
            if (mode === "shiftolder") {
                local.suites[0].project = "signed-a";
                await store.put("signed-a", 0, peer.suites[1].project);
                Object.assign(peer.suites[0], { id: "peer-a", project: peer.suites[1].project });
            }
            if (["unchangedreturn", "backupfirst", "peeroccupies", "relayed", "renumberedreturn",
                "twolabels", "shiftolder", "samename"].includes(mode)) {
                local.suites.push({ id: "local-c", name: "Board C", key: null, project: "signed-c" });
                const backup = structuredClone(peer.suites[1].project);
                if (mode === "backupfirst") backup.name = "Board C";
                await store.put("signed-c", 0, backup);
                peer.id = "peer";
            }
            if (mode === "signedcollision") {
                local.suites[0].project = "signed-a";
                await store.put("signed-a", 0, peer.suites[1].project);
                local.suites.push({ id: "local-c", name: "Board C", key: null, project: null });
                peer.suites[1].id = local.suites[0].id;
                Object.assign(peer.suites[0], { id: "peer-a", project: peer.suites[1].project });
                peer.id = "peer";
            }
            await saveCollection(local, [], { version: 0 });
            await openCollection(local.id);
            return peer;
        }, { mode: part, keyedBoards });
        if (keyedBoards) {
            const first = part === "wrongkey" ? "Board A" : "Bench A";
            const firstApproval = ["firstblank", "firstempty", "firstsetup", "matchingtemplate", "inlinefirst", "firstfinding"].includes(part);
            const deep = firstApproval || ["deeptemplate", "blanktemplate", "formertemplate"].includes(part);
            if (part === "namesonly") {
                const labels = await p.evaluate(() => {
                    const { id, name, edited, suites } = audit.data;
                    return { ...C.record(C.create(name), new Map()), id,
                        edited: new Date(Date.parse(edited) + 1000).toISOString(),
                        suites: [{ id: suites[0].id, name: "Bench A" }] };
                });
                await click("Projects");
                await inDialog("Open a file");
                await p.setInputFiles("[name=file]", pack(labels));
                await inDialog("Open");
                await inDialog("Continue");
                await inDialog("Replace and import");
                await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
                await close();
                await p.reload();
                await p.waitForSelector(".suites");
                assert.equal(await p.evaluate(() => audit.data.suites[0].name), first);
            }
            if (part === "oldlabel") {
                await click("Import files");
                await p.setInputFiles("[name=file]", pack(incoming));
                await inDialog("Import");
                await inDialog("Load decisions");
                await p.waitForFunction(() => !busy);
                assert.match(await p.innerText("dialog"), /2 unchanged/);
                await close();
            }
            if (part === "oldlabel" || part === "localrename") {
                await click("Actions for Board A");
                await inDialog("Rename");
                await fill("name", first);
                await inDialog("Rename");
                await p.waitForFunction(() => !busy);
                await p.reload();
                await p.waitForSelector(".suites");
            }
            if (part === "oldlabel") {
                const backup = await p.evaluate((raw) => {
                    const q = M.replay(raw);
                    M.apply(q, { type: "reopen", id: 1 });
                    return M.record({ ...q, name: "Board A" });
                }, incoming.suites[0].project);
                incoming.suites = [{ id: "peer-d", name: "Board D" }];
                incoming.entries = { "peer-d": backup };
            }
            const beforeMatch = part === "inlinefirst" && await p.evaluate(() => store.read());
            await click("Import files");
            await p.setInputFiles("[name=file]", pack(incoming));
            await inDialog("Import");
            await inDialog("Load decisions");
            await p.waitForFunction(() => !busy);
            if (part === "matchingtemplate") {
                assert.match(await p.innerText("dialog"), /reference is for “Template” but the backup fits “Board B”/);
            } else if (part === "inlinefirst") {
                assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
                assert.match(await p.innerText("dialog"), /Also shares review history with “Board B” and its setup with “Bench A”[\s\S]*Expected suite · Board D/);
                await inDialog("Cancel");
                assert.deepEqual(await p.evaluate(() => store.read()), beforeMatch);
                await click("Import files");
                await p.setInputFiles("[name=file]", pack(incoming));
                await inDialog("Import");
                await inDialog("Load decisions");
                await p.locator("#dialogTitle", { hasText: "Confirm suite matches" }).waitFor();
                assert.deepEqual(await p.evaluate(() => store.read()), beforeMatch);
                await inDialog("Use these matches");
                await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
                assert.match(await p.innerText("dialog"),
                    /shares review history with “Board B” and its setup with “Bench A”[\s\S]*To update the original/);
            } else if (part === "firstsetup" || part === "firstfinding") {
                assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
                assert.match(await p.innerText("dialog"), /Also shares its setup with “Bench A”, “Board B”[\s\S]*Expected suite · Board D/);
                if (part === "firstfinding") {
                    await inDialog("Use these matches");
                    await p.waitForFunction(() => !busy);
                    assert.match(await p.innerText("dialog"), /This copy shares its setup with “Bench A”, “Board B”/);
                    assert.doesNotMatch(await p.innerText("dialog"), /update the original/);
                }
            } else if (part === "sharedtemplate" || part === "partialtemplate") {
                assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
                assert.match(await p.innerText("dialog"), /Project · Template[\s\S]*Expected suite · Board D/);
                await inDialog("Use these matches");
                await p.waitForFunction(() => !busy);
                assert.match(await p.innerText("dialog"), part === "sharedtemplate" ?
                    /1 updated · 1 unchanged/ : /1 updated · 0 unchanged/);
            } else {
                const warning = deep || ["wrongreference", "emptyreference", "namesonly"].includes(part) ? "reference is for “Board D” but the backup fits “" :
                    "file name fits “Board D” but its contents fit “";
                assert.ok((await p.innerText("dialog")).includes(warning + (deep ? "Board B" : first) + "”"));
            }
            await close();
            await p.reload();
            await p.waitForSelector(".suites");
            const approvals = () => p.evaluate(() => {
                const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
                return rows.filter((r) => r.includes("Mel")).map((r) => r[0]);
            });
            assert.deepEqual(await approvals(), part === "inlinefirst" ? ["Board D"] : firstApproval ? [] :
                part === "sharedtemplate" ? ["Board A"] : part === "partialtemplate" ? ["Board A", "Board B"] :
                deep ? [first, "Board B"] : part === "emptyreference" ? [first] : [first, "Board D"]);
            if (["firstblank", "firstempty", "firstsetup"].includes(part)) {
                incoming.suites = [{ id: part === "firstblank" ? "b" : "peer-b", name: "Board B", file: "x17.json" }];
                await click("Import files");
                await p.setInputFiles("[name=file]", pack(incoming));
                await inDialog("Import");
                await inDialog("Load decisions");
                await p.waitForFunction(() => !busy);
                if ((await p.innerText("#dialogTitle")) === "Confirm suite matches") {
                    assert.match(await p.innerText("dialog"), /Expected suite · Board B/);
                    await inDialog("Use these matches");
                    await p.waitForFunction(() => !busy);
                }
                assert.match(await p.innerText("dialog"), /1 updated/);
                await close();
                await p.reload();
                await p.waitForSelector(".suites");
                assert.deepEqual(await approvals(), ["Board B"]);
            }
            assert.deepEqual(errors, []);
            console.log("PASS · keyed reviews keep the right board's approval · " + part);
            return ctx.close();
        }
        if (part === "renamedboards") {
            await click("Projects");
            await inDialog("Rename Template (copy)");
            await fill("name", "Board D");
            await inDialog("Rename");
            await p.locator("dialog .saved").filter({ hasText: "Board D" }).waitFor();
            await close();
            await click("Add suites");
            await p.locator("dialog summary").click();
            await p.check('[name=project][value="local-1"]');
            await inDialog("Add suites");
            await p.locator("dialog").waitFor({ state: "hidden" });
        }
        for (let n = 0; n < (returning ? 3 : 2); n++) {
            if (n === 1 && returning && !sameName) {
                if (shifted) {
                    await click("Actions for Board A");
                    await inDialog("Rename");
                    await fill("name", "Bench A");
                    await inDialog("Rename");
                    await p.waitForFunction(() => !busy);
                }
                await click("Actions for Board C");
                await inDialog("Rename");
                await fill("name", "Bench C");
                await inDialog("Rename");
                await p.waitForFunction(() => !busy);
                await p.reload();
                await p.waitForSelector(".suites");
            }
            if (n === 2) incoming.suites[1].project = await p.evaluate((raw) => {
                const q = M.replay(raw);
                M.apply(q, { type: "reopen", id: 1 });
                return M.record(q);
            }, incoming.suites[1].project);
            if (part === "relayed" && n === 2) incoming.suites[1].project.name = "Board C";
            if (sameName && n === 2) {
                Object.assign(incoming.suites[1], { id: "moved-c", name: "BOARD C" });
                incoming.suites.push({ id: "spare", name: "Board C" });
            }
            if (shifted && n === 2) {
                const template = structuredClone(incoming.suites[0].project);
                template.events.pop();
                Object.assign(incoming.suites[0], { id: "moved-a", project: template });
                Object.assign(incoming.suites[1], { id: "peer-a", name: "BOARD C" });
                incoming.suites.push({ id: "new-c", name: "Board B", project: template },
                    { id: "spare", name: "Board C" });
            }
            if (twoLabels && n === 2) {
                incoming.suites[1].id = "moved-c";
                incoming.suites.push({ id: "new-c", name: "Board B", project: incoming.suites[0].project },
                    { id: "spare", name: "Bench C", project: incoming.suites[0].project });
            }
            if (renumbered && n === 1) {
                incoming.suites[0].id = "newer-a";
                Object.assign(incoming.suites[1], { id: "peer-a", name: "BOARD C" });
                incoming.suites.push({ id: "new-c", name: "Board B", project: incoming.suites[0].project });
            }
            await click("Import files");
            const batch = n && collision ? { ...incoming, suites: incoming.suites.slice(1) } : incoming;
            if (occupied && n === 1)
                batch.suites.push({ id: "local-c", name: "Board E", project: batch.suites[0].project });
            await p.setInputFiles("[name=file]", pack(batch));
            await inDialog("Import");
            await inDialog("Load decisions");
            await p.waitForFunction(() => !busy);
            if (!n && collision) {
                assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
                await inDialog("Use these matches");
                await p.waitForFunction(() => !busy);
            }
            if (n === 2) {
                assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
                assert.match(await p.innerText("dialog"), sameName ?
                    /Saved suite · BOARD C[\s\S]*Expected suite · Board C/ :
                    renumbered || shifted ?
                    /Saved suite · BOARD C[\s\S]*Expected suite · Bench C/ :
                    /Saved suite · Board C[\s\S]*Expected suite · Bench C/);
                if (part === "backupfirst" || sameName) {
                    const saved = () => p.evaluate(() => store.read("signed-c"));
                    const before = await saved();
                    await inDialog("Cancel");
                    await p.reload();
                    await p.waitForSelector(".suites");
                    assert.deepEqual(await saved(), before);
                    await click("Import files");
                    await p.setInputFiles("[name=file]", pack(batch));
                    await inDialog("Import");
                    await inDialog("Load decisions");
                    await p.waitForFunction(() => !busy);
                    assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
                }
                await inDialog("Use these matches");
                await p.waitForFunction(() => !busy);
            }
            assert.equal(await p.innerText("#dialogTitle"), "Import results");
            assert.match(await p.innerText("dialog"), twoLabels && n === 2 ? /2 new · 1 updated · 1 unchanged/ :
                shifted && n === 2 ? /1 new · 1 updated · 1 unchanged/ :
                n && (occupied || renumbered) ?
                (n === 2 ? /0 new · 1 updated · 2 unchanged/ : /1 new · 0 updated · 2 unchanged/) :
                n && collision ?
                (n === 2 ? /0 new · 1 updated · 0 unchanged/ : /0 new · 0 updated · 1 unchanged/) :
                n === 2 ? /0 new · 1 updated · 1 unchanged/ :
                n || identical ? /0 new · 0 updated · 2 unchanged/ : /1 new · 0 updated · 1 unchanged/);
            if (part === "boardcollision") assert.match(await p.innerText("dialog"), /Still without a draft\s+Supply/);
            if ((shifted || sameName) && n === 2) assert.match(await p.innerText("dialog"), /Still without a draft\s+Board C/);
            await close();
            await p.reload();
            await p.waitForSelector(".suites");
            assert.deepEqual(await p.evaluate(() => {
                const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
                return rows.slice(1).map((r) => [r[0], r.includes("Mel")]);
            }), twoLabels && n === 2 ?
                [["Board A", false], ["Board D", false], ["Bench C [local-c]", false], ["Board B", false],
                    ["Bench C [spare]", false]] :
                [[n && shifted ? "Bench A" : "Board A", collision || shifted], ["Board D", false],
                [sameName && n === 2 ? "Board C [local-c]" : n && returning && !sameName ? "Bench C" : "Board C", n !== 2],
                ...(n && occupied ? [["Board E", false]] : []),
                ...(n && renumbered || n === 2 && shifted ? [["Board B", false]] : [])]);
        }
        assert.deepEqual(errors, []);
        console.log("PASS · independently attached template boards keep their own reviews · " + part);
        return ctx.close();
    }
    if (["originalsign", "originalwithdraw", "originaltie", "stalesign", "stalewithdraw",
        "batchsign", "batchwithdraw", "batchempty", "batchblank", "plainboards", "plainboardsfolder",
        "batchdownloads", "batchexpected", "batchfresh", "batchfreshwithdraw", "batchpacked", "batchloose", "mixedsign", "mixedwithdraw",
        "batchfreshpartial", "batchfreshpeerwithdraw", "batchfreshentry", "batchfreshentrywithdraw",
        "batchfreshentryalias", "batchfreshentryaliaswithdraw", "batchfreshentrycopy",
        "batchfreshentrynamed", "batchfreshplain",
        "mixedemptysign", "mixedemptywithdraw", "mixedforksign", "mixedforkwithdraw",
        "mixedpeersign", "mixedpeerwithdraw", "mixedtemplatesign", "mixedtemplatewithdraw",
        "mixedemptyownsign", "mixedemptyownwithdraw", "mixedforkownsign", "mixedforkownwithdraw",
        "mixedpeerdistinctsign", "mixedpeerdistinctwithdraw", "mixedsnapshotsign", "mixedsnapshotwithdraw",
        "mixedabsentsign", "mixedabsentwithdraw", "mixedabsenttemplatesign", "mixedabsenttemplatewithdraw",
        "mixedrenamedpeer", "mixedrenamedwithdraw", "mixedloosewithdraw", "mixednumbered", "mixedsamewithdraw"].includes(part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const stale = part.startsWith("stale");
        const withdraw = part.endsWith("withdraw");
        const plainBoards = part.startsWith("plainboards");
        const fresh = part.startsWith("batchfresh");
        const alias = part.startsWith("batchfreshentryalias");
        const expected = part === "batchexpected" || fresh || part === "batchpacked" || part === "batchloose";
        const downloads = part === "batchdownloads" || expected;
        const emptyBoard = part === "batchempty" || part === "batchblank" || plainBoards || downloads;
        const mixed = part.startsWith("mixed");
        const peer = part.startsWith("mixedpeer");
        const snapshot = part.startsWith("mixedsnapshot");
        const absent = part.startsWith("mixedabsent");
        const renamed = part.startsWith("mixedrenamed");
        const previous = part === "mixedloosewithdraw" || part === "mixednumbered";
        const same = part === "mixedsamewithdraw";
        const missing = snapshot || absent || renamed || previous || same;
        const template = part.startsWith("mixedtemplate") || part.startsWith("mixedabsenttemplate") || same;
        const board = template ? "Template" : "Board B";
        const emptyA = emptyBoard || part.startsWith("mixedempty") || peer || template || missing;
        const fork = part.startsWith("mixedfork");
        const copying = part === "batchfreshentrycopy";
        const incoming = await p.evaluate(async ({ withdraw, tie, batch, emptyBoard, blank, downloads, emptyA, fork, board, setup, missing, renamed, previous, fresh, copying }) => {
            const local = C.expect(C.create("Original"), ["Board A", previous ? "Template" : board]);
            const t = M.project(setup);
            M.apply(t, { type: "add", names: ["Meter"], group: "Bench" });
            const legacy = { file: "test.py", revision: "v3", text: "read()", from: 1 };
            M.apply(t, { type: "edit", id: 1, name: "Meter", group: "Bench", intent: "Read", config: "",
                depends: [], legacy, target: { ...legacy, file: "Test.cs" } });
            const sign = () => M.apply(t, { type: "review", id: 1, actor: "Mel" });
            if (withdraw) sign();
            const [a, b] = local.suites;
            if (missing) local.suites.shift();
            if (renamed || previous) C.renameSuite(b, renamed ? "Bench 2" : board, t);
            if (!emptyBoard || blank) {
                b.project = "b";
                await store.put(b.project, 0, M.record(blank ? M.project("Template") : t));
            }
            const finding = () => M.apply(t, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Board A only" });
            if (!tie && !batch) finding();
            if (downloads && blank) {
                a.project = "a";
                await store.put(a.project, 0, M.record(M.project("Template")));
            } else if (!emptyA) {
                a.project = "a";
                const saved = structuredClone(t);
                if (fork) M.apply(saved, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Unsynced" });
                await store.put(a.project, 0, M.record(saved));
            }
            if (copying) {
                finding();
                for (const s of local.suites) {
                    s.project = s.id;
                    await store.put(s.id, 0, M.record(t));
                }
            } else if (fresh) local.suites = [];
            await saveCollection(local, [], { version: 0 });
            await openCollection(local.id);
            if (batch && !copying) finding();
            const sibling = { id: a.id, name: a.name, project: structuredClone(M.record(t)) };
            if (withdraw) M.apply(t, { type: "reopen", id: 1 });
            else sign();
            const project = M.record({ ...t, name: batch ? board : withdraw ? "Board A" : "Template" });
            return { ...C.record(C.create("Original"), new Map()), id: local.id, edited: local.edited,
                suites: [{ id: b.id, name: board, project }, ...(batch ? [sibling] : [])] };
        }, { withdraw, tie: part === "originaltie" || stale, batch: mixed || plainBoards || part.startsWith("batch"),
            emptyBoard, blank: part === "batchblank" || part === "batchdownloads", downloads, emptyA, fork, board, missing, renamed, previous, fresh, copying,
            setup: part.includes("own") ? "Board A" : "Template" });
        if (stale) {
            // The decision changes A's version without updating the collection.
            // Use its actual events under B's ID and name in the stale tab.
            const other = await ctx.newPage();
            await other.goto(url);
            await other.waitForSelector(".suites");
            incoming.suites[0].project = await other.evaluate(async (withdraw) => {
                await loadProject("a");
                await commit({ type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Board A only" });
                await commit(withdraw ? { type: "reopen", id: 1 } : { type: "review", id: 1, actor: "Mel" });
                await openCollection(audit.data.id);
                return { ...(await store.read("a")).data, name: "Board B" };
            }, withdraw);
            await other.close();
        }
        const saved = await p.evaluate(() => store.read());
        const approvals = async () => {
            await p.reload();
            await p.waitForSelector(".suites");
            return p.evaluate(() => {
                const listed = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                const rows = C.sheets(audit.data, listed).find((s) => s.name === "Tests").rows;
                return rows.filter((row) => row.includes("Mel")).map((row) => row[0]);
            });
        };
        let files;
        if (downloads) {
            const [b, a] = incoming.suites;
            const collection = await p.evaluate((rows) => {
                const data = C.record(audit.data, audit.projects);
                if (rows) data.suites = rows.map(({ id, name }) => ({ id, name }));
                for (const s of data.suites) s.project ??= M.record(M.project("Template"));
                return data;
            }, fresh ? [a, b] : null);
            files = [pack(collection),
                { ...pack({ ...a.project, name: a.name }), name: "Board_A.project.json" },
                { ...pack(b.project), name: "Board_B.project.json" }];
            if (part.startsWith("batchfreshentry")) {
                collection.suites[0].project = copying ? a.project : { ...a.project, name: alias ? b.name : a.name };
                delete collection.suites[1].project;
                collection.entries = withdraw ? { "Board_B.project.json": b.project } : [b.project];
                if (part === "batchfreshentrynamed") collection.entries = { "Board B.json": b.project };
                files = [pack(collection)];
            }
            if (part === "batchfreshpartial" || part === "batchfreshpeerwithdraw" || part === "batchfreshplain") {
                collection.suites[0].project = { ...a.project, name: a.name };
                if (withdraw) delete collection.suites[1].project;
                const peer = { ...collection, id: "zz-peer", suites: [{ ...b, id: "other" }] };
                files = [pack(collection), withdraw ? { ...pack(peer), name: "peer.json" } : files[2]];
                if (part === "batchfreshplain") files[1].name = "Board-B.json";
            }
            if (part === "batchpacked") {
                const peer = { ...collection, id: "peer", suites: [a, b].map((s, i) => ({
                    ...s, id: "peer" + i, project: { ...s.project, name: s.name },
                })) };
                files = [pack(collection), { ...pack(peer), name: "peer.json" }];
            }
            if (part === "batchloose") {
                const blank = collection.suites.map((s) => ({
                    ...pack({ ...s.project, name: s.name }), name: s.name.replace(" ", "_") + ".project.json",
                }));
                files = [...blank, ...[a, b].map((s) => {
                    const name = s.name.replace(" ", "-");
                    return { ...pack({ ...s.project, name }), name: name + ".project.json" };
                })];
            }
        }
        if (plainBoards) {
            const [b, a] = incoming.suites;
            files = [{ ...pack(a.project), name: "Board A.json" },
                { ...pack({ ...b.project, name: "Template" }), name: "Board B.json" }];
            if (part === "plainboardsfolder") files.unshift(pack(await p.evaluate(() => C.record(audit.data, audit.projects))));
        }
        if (mixed) {
            const sibling = incoming.suites.pop();
            const project = { ...sibling.project, name: template || previous ? "Template" : sibling.name };
            if (absent || part === "mixedrenamedwithdraw") incoming.suites[0].project.name = project.name;
            if (part === "mixedloosewithdraw") files = [pack({ ...incoming, files: { "Board A.json": project } })];
            else {
                let download;
                if (snapshot || same) {
                    const row = { ...sibling, name: same ? board : sibling.name, project };
                    download = { ...pack({ ...incoming, suites: [row] }), name: "snapshot.json" };
                } else if (peer || part === "mixedrenamedpeer") {
                    const id = part.includes("distinct") || renamed ? "peer-a" : incoming.suites[0].id;
                    download = { ...pack({ ...incoming, id: "peer", suites: [{ ...sibling, id, project }] }), name: "peer.json" };
                } else {
                    const name = previous ? "Board_A.project (1).json" : emptyA || fork ? "Board_A.project.json" : "Board A.project.json";
                    download = { ...pack(project), name };
                }
                files = withdraw ? [pack(incoming), download] : [download, pack(incoming)];
            }
        }
        const importFiles = () => p.locator(".actions [data-action=loadsuites]").click();
        if (copying) {
            const openCopy = async () => {
                await click("Projects");
                await inDialog("Open a file");
                await p.setInputFiles("[name=file]", files);
                await inDialog("Open");
                await p.selectOption("[name=into]", "copy");
                await inDialog("Continue");
                await inDialog("Load decisions");
                await p.waitForFunction(() => !busy);
            };
            await openCopy();
            assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
            assert.match(await p.innerText("dialog"),
                /Project · Board B[\s\S]*Also shares review history with “Board A”[\s\S]*Expected suite · Board B/);
            await inDialog("Cancel");
            assert.deepEqual(await p.evaluate(() => store.read()), saved);
            await openCopy();
            await inDialog("Use these matches");
            await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
            await close();
            assert.deepEqual(await approvals(), ["Board B"]);
            assert.notEqual(await p.evaluate(() => audit.data.id), incoming.id);
            assert.deepEqual(await p.evaluate(() => audit.data.suites.map((s) => audit.projects.get(s.project).events)),
                incoming.suites.map((s) => s.project.events).reverse());
            assert.deepEqual(errors, []);
            console.log("PASS · separate copy preserves both saved template owners · " + part);
            return ctx.close();
        }
        await importFiles();
        await p.setInputFiles("[name=file]", files ?? pack(incoming));
        await inDialog("Import");
        await inDialog("Load decisions");
        await p.waitForFunction(() => !busy);
        if (stale) {
            assert.match(await p.innerText("dialog"), /Another tab.*Reopen.*Nothing was loaded/);
            await close();
            assert.deepEqual(await p.evaluate(() => store.read()), saved);
            assert.deepEqual(await approvals(), [withdraw ? "Board B" : "Board A"]);
            await click("Import files");
            await p.setInputFiles("[name=file]", pack(incoming));
            await inDialog("Import");
            await inDialog("Load decisions");
            await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
            assert.match(await p.innerText("dialog"), /more review history with “Board A”/);
            await close();
            assert.deepEqual(await p.evaluate(() => store.read()), saved);
            assert.deepEqual(errors, []);
            console.log("PASS · a decision in another tab stops a stale match · " + part);
            return ctx.close();
        }
        if (missing && !snapshot) {
            assert.match(await p.innerText("dialog"), same ? /Different suite IDs/ :
                previous ? /more review history with “Template”/ : /more review history with “Board[ _]A”/);
            await close();
            if (part !== "mixedrenamedpeer") assert.deepEqual(await p.evaluate(() => store.read()), saved);
            assert.equal(await p.evaluate(async () => (await store.read("b")).data.events.length), withdraw ? 3 : 2);
            assert.deepEqual(await approvals(), withdraw ? [renamed ? "Bench 2" : board] : []);
            assert.deepEqual(errors, []);
            console.log("PASS · an absent board's download still identifies its finding · " + part);
            return ctx.close();
        }
        if (snapshot) {
            assert.match(await p.innerText("dialog"), /more review history with “Board A”/);
            await close();
            assert.deepEqual(await approvals(), withdraw ? [board, "Board A"] : []);
            assert.deepEqual(await p.evaluate(async () => (await store.read("b")).data.events.length), withdraw ? 3 : 2);
            await click("Actions for Board A");
            await inDialog("Load a newer draft or backup");
            await p.setInputFiles("[name=file]", pack(incoming.suites[0].project));
            await inDialog("Load");
            await inDialog("Load decisions");
            await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
            assert.match(await p.innerText("dialog"), /1 updated/);
            await close();
            assert.deepEqual(await approvals(), [withdraw ? board : "Board A"]);
            assert.deepEqual(errors, []);
            console.log("PASS · snapshots of distinct suites keep decisions separate · " + part);
            return ctx.close();
        }
        if (peer) {
            assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
            assert.match(await p.innerText("dialog"), /Expected suite · Board A/);
            await inDialog("Cancel");
            assert.deepEqual(await p.evaluate(() => store.read()), saved);
            assert.deepEqual(await approvals(), withdraw ? [board] : []);
            await click("Import files");
            await p.setInputFiles("[name=file]", files);
            await inDialog("Import");
            await inDialog("Load decisions");
            await inDialog("Use these matches");
            await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
            assert.match(await p.innerText("dialog"), /more review history with “Board A”/);
            await close();
            assert.deepEqual(await approvals(), withdraw ? ["Board A", board] : []);
            assert.deepEqual(await p.evaluate(async () => (await store.read("b")).data.events.length), withdraw ? 3 : 2);
            assert.deepEqual(errors, []);
            console.log("PASS · a peer listing cannot transfer a decision · " + part);
            return ctx.close();
        }
        if (plainBoards) {
            assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
            assert.match(await p.innerText("dialog"),
                /Project · Template[\s\S]*Includes sign-offs[\s\S]*Also shares review history with “Board A”[\s\S]*Expected suite · Board B/);
            await inDialog("Use these matches");
            await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
            assert.match(await p.innerText("dialog"), /“Board A” shares history with “Board B”[\s\S]*intended suite/);
            assert.doesNotMatch(await p.innerText("dialog"), /predates/);
            await close();
            assert.deepEqual(await approvals(), ["Board B"]);
            await click("Actions for Board A");
            await inDialog("Load its draft");
            await p.setInputFiles("[name=file]", files.find((file) => file.name === "Board A.json"));
            await inDialog("Load");
            await inDialog("Load decisions");
            await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
            assert.match(await p.innerText("dialog"), /1 new[\s\S]*New\s+Board A/);
            await close();
            assert.deepEqual(await approvals(), ["Board B"]);
            assert.deepEqual(await p.evaluate(() => audit.data.suites.map((s) =>
                audit.projects.get(s.project).events.length)), [3, 4]);
            assert.deepEqual(errors, []);
            console.log("PASS · separate board filenames retain the shared finding and only B's sign-off");
            return ctx.close();
        }
        if (emptyBoard) {
            assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
            assert.match(await p.innerText("dialog"), alias ?
                /Project · Board B[\s\S]*The name matches “Board B”, but the history continues “Board A”[\s\S]*Expected suite · Board A/ :
                part === "batchfreshpeerwithdraw" || part === "batchfreshentrywithdraw" ?
                /Project · Board B[\s\S]*Also shares review history with “Board A”[\s\S]*Expected suite · Board B/ :
                fresh && withdraw ?
                /Project · Board A[\s\S]*Includes sign-offs[\s\S]*Also shares review history with “Board B”[\s\S]*Expected suite · Board A/ :
                part === "batchloose" ?
                /Project · Board-B[\s\S]*Includes sign-offs[\s\S]*Also shares review history with “Board-A”[\s\S]*Expected suite · Board B/ :
                /Project · Board B[\s\S]*Includes sign-offs[\s\S]*Also shares review history with “Board A”[\s\S]*Expected suite · Board B/);
            if (downloads) {
                await inDialog("Cancel");
                assert.deepEqual(await p.evaluate(() => store.read()), saved);
                await importFiles();
                await p.setInputFiles("[name=file]", files);
                await inDialog("Import");
                await inDialog("Load decisions");
                await inDialog("Use these matches");
                await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
                assert.match(await p.innerText("dialog"), alias ? /1 new · 0 updated[\s\S]*Still without a draft\s+Board B/ :
                    expected ? /2 new · 0 updated/ : /0 new · 2 updated/);
                await close();
                assert.deepEqual(await approvals(), alias ? (withdraw ? [] : ["Board A"]) : [withdraw ? "Board A" : "Board B"]);
                if (alias) assert.deepEqual(await p.evaluate(() => audit.projects.get(audit.data.suites[0].project).events),
                    incoming.suites[0].project.events);
                assert.deepEqual(await p.evaluate(() => audit.data.suites.map((s) => s.id)),
                    incoming.suites.map((s) => s.id).reverse());
                if (!expected) assert.deepEqual(await p.evaluate(() => audit.data.suites.map((s) => s.project)), ["a", "b"]);
                assert.deepEqual(errors, []);
                console.log("PASS · separate project downloads update both original blank suites · " + part);
                return ctx.close();
            }
            await inDialog("Cancel");
        } else if (part === "originaltie") {
            assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
            assert.match(await p.innerText("dialog"), /Also shares its setup with “Board A”[\s\S]*Expected suite · Board B/);
            await inDialog("Cancel");
        } else {
            assert.match(await p.innerText("dialog"), /Not loaded[\s\S]*more review history with “Board A”[\s\S]*intended suite/);
            if (mixed) assert.doesNotMatch(await p.innerText("dialog"), /predates/);
            await close();
        }
        assert.deepEqual(await p.evaluate(() => store.read()), saved);
        assert.deepEqual(await approvals(), withdraw ? emptyA ? [board] : ["Board A", board] : []);
        if (fork) {
            assert.equal(await p.evaluate(async () => (await store.read("a")).data.events.at(-1).cmd.text), "Unsynced");
            assert.deepEqual(errors, []);
            console.log("PASS · local and incoming findings stay separate · " + part);
            return ctx.close();
        }
        await click("Actions for Board A");
        await inDialog(emptyA ? "Load its draft" : "Load a newer draft or backup");
        await p.setInputFiles("[name=file]", pack(incoming.suites[0].project));
        await inDialog("Load");
        await inDialog("Load decisions");
        await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        assert.match(await p.innerText("dialog"), emptyA ? /1 new[\s\S]*New\s+Board A/ : /1 updated/);
        await close();
        assert.deepEqual(await approvals(), [withdraw ? board : "Board A"]);
        assert.deepEqual(errors, []);
        console.log("PASS · prevent a conflicting inline match and correct it through the suite menu · " + part);
        return ctx.close();
    }
    if (["sharedshift", "sharedtie", "sharedlocal", "sharedfork", "sharedpeer", "sharedboth",
        "backuptie", "backupfork", "relistedtie", "relistedfork", "solocopy", "solocopybatch"].includes(part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const solo = part.startsWith("solocopy");
        const tied = solo || ["sharedtie", "sharedlocal", "backuptie", "relistedtie"].includes(part);
        const fork = ["sharedfork", "backupfork", "relistedfork"].includes(part);
        const download = part.startsWith("backup") || part.startsWith("relisted");
        const peer = part === "sharedpeer" || part === "sharedboth";
        const incoming = await p.evaluate(async ({ tied, fork, peer, part, solo }) => {
            const local = C.expect(C.create("Local"), ["Board A", "Board B"]);
            if (solo) local.suites.pop();
            const t = M.project(part === "solocopybatch" ? "Board A" : "Template");
            M.apply(t, { type: "add", names: ["Meter"], group: "Bench" });
            const legacy = { file: "test.py", revision: "v3", text: "read()", from: 1 };
            M.apply(t, { type: "edit", id: 1, name: "Meter", group: "Bench", intent: "Read", config: "",
                depends: [], legacy, target: { ...legacy, file: "Test.cs" } });
            const projects = new Map();
            const finding = (p, text) => M.apply(p, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text });
            for (const [i, s] of local.suites.entries()) {
                const project = structuredClone(t);
                if (fork && !i) finding(project, "Board A only");
                if (!tied && !fork && !peer && !i) M.apply(project, { type: "review", id: 1, actor: "Mel" });
                s.project = "local-" + i;
                projects.set(s.project, structuredClone(project));
                if (peer && i) break;
                if ((part === "sharedlocal" && i) || ((fork || peer) && !i)) finding(project, "Local only");
                await store.put(s.project, 0, M.record(project));
            }
            const sibling = peer && local.suites.pop();
            await saveCollection(local, [], { version: 0 });
            await openCollection(local.id);
            if (peer) {
                local.suites.push(sibling);
                if (part === "sharedboth") finding(projects.get("local-0"), "Board B only");
                M.apply(projects.get("local-1"), { type: "review", id: 1, actor: "Mel" });
            }
            if (tied || fork) M.apply(projects.get("local-0"), { type: "review", id: 1, actor: "Mel" });
            if (part === "backuptie" || part === "backupfork")
                return M.record({ ...projects.get("local-0"), name: "Board B" });
            const copy = C.record(local, projects);
            if (part.startsWith("relisted")) {
                const project = M.record({ ...projects.get("local-0"), name: "Board B" });
                copy.suites = [{ id: "new-b", name: "Board B", project }];
                return copy;
            }
            copy.id = "copy";
            copy.suites[0].name = "Board B";
            if (solo) return copy;
            if (fork) copy.suites.pop();
            else copy.suites[1].name = peer ? "Board A" : "Board C";
            return copy;
        }, { tied, fork, peer, part, solo });
        const before = await p.evaluate(() => store.read());
        const batch = part === "solocopybatch" && [
            { ...pack(await p.evaluate(() => C.record(audit.data, audit.projects))), name: "original.json" },
            pack(incoming),
        ];
        for (const accept of tied ? [false, true] : [true]) {
            await click("Import files");
            await p.setInputFiles("[name=file]", batch || pack(incoming));
            await inDialog("Import");
            await inDialog("Load decisions");
            await p.waitForFunction(() => !busy);
            // Board B comes from the file. There is no local Board B to match.
            if (part === "sharedboth") assert.equal(await p.innerText("#dialogTitle"), "Import results");
            if (tied) {
                assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
                if (download) assert.match(await p.innerText("dialog"),
                    /Also shares its setup with “Board A”[\s\S]+Expected suite · Board B/);
                else assert.match(await p.innerText("dialog"), /Saved suite · Board B[\s\S]+Expected suite · Board A/);
                await inDialog(accept ? "Use these matches" : "Cancel");
                if (!accept) assert.deepEqual(await p.evaluate(() => store.read()), before);
            }
        }
        await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        if (download || solo) assert.match(await p.innerText("dialog"), fork ?
            /Not loaded[\s\S]*more review history with “Board A”[\s\S]*intended suite/ : /0 new · 1 updated · 0 unchanged/);
        else if (peer) assert.match(await p.innerText("dialog"), /Not loaded\s+Board A[\s\S]*Both copies contain different review work/);
        else if (fork) assert.match(await p.innerText("dialog"), /Both copies of “Board A” contain review work/);
        else assert.match(await p.innerText("dialog"), tied ? /0 new · 1 updated · 1 unchanged/ : /0 new · 0 updated · 2 unchanged/);
        if (!download && !fork && !peer) assert.match(await p.innerText("dialog"), /Board A[\s\S]*Saved suite · Board B/);
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate(() => {
            const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
            const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
            return rows.slice(1).map((r) => [r[0], r.includes("Mel")]);
        }), solo ? [["Board A", true]] :
            [["Board A", !fork && !peer && !download], ["Board B", download && tied]]);
        if (solo) {
            for (const withdraw of [false, true]) {
                if (withdraw) incoming.suites[0].project = await p.evaluate((data) => {
                    const q = M.replay(data);
                    M.apply(q, { type: "reopen", id: 1 });
                    return M.record(q);
                }, incoming.suites[0].project);
                await click("Import files");
                await p.setInputFiles("[name=file]", pack(incoming));
                await inDialog("Import");
                await inDialog("Load decisions");
                await p.waitForFunction(() => !busy);
                assert.equal(await p.innerText("#dialogTitle"), "Import results");
                assert.match(await p.innerText("dialog"), withdraw ? /1 updated/ : /1 unchanged/);
                await close();
                await p.reload();
                await p.waitForSelector(".suites");
                assert.deepEqual(await p.evaluate(() => {
                    const s = audit.data.suites[0];
                    return [s.name, !!audit.projects.get(s.project).tests[0].review];
                }), ["Board A", !withdraw]);
            }
        }
        if (fork || peer || part === "sharedlocal") assert.equal(await p.evaluate((i) =>
            audit.projects.get(audit.data.suites[i].project).events.at(-1).cmd.text, fork || peer ? 0 : 1), "Local only");
        if (part === "sharedboth") assert.equal(await p.evaluate(() =>
            audit.projects.get(audit.data.suites[1].project).events.at(-1).cmd.text), "Board B only");
        assert.deepEqual(errors, []);
        console.log("PASS · a shared template cannot transfer an approval to a renamed board · " + part);
        return ctx.close();
    }
    if (["swappedids", "restoredids", "restorededit", "restoreddraft", "shiftedids", "bareid", "baremanual", "manualsibling", "unlistedid", "loosepower"].includes(part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const edited = part === "restorededit" || part === "restoreddraft";
        const roundtrip = edited || part === "restoredids" || part === "shiftedids";
        const incoming = await p.evaluate(async (mode) => {
            const local = C.expect(C.create("Local"), ["Power rails", "Thermal limits"]);
            const peer = C.create("Peer");
            const projects = new Map();
            for (const [i, name] of ["Thermal limits", "Power rails"].entries()) {
                const id = "s-" + i;
                local.suites[i].id = id;
                const own = M.project(name);
                M.apply(own, { type: "add", names: [name], group: "Bench" });
                const legacy = { file: "test.py", revision: "v3", text: "read()", from: 1 };
                M.apply(own, { type: "edit", id: 1, name, group: "Bench", intent: "Read", config: "",
                    depends: [], legacy, target: { ...legacy, file: "Test.cs" } });
                M.apply(own, { type: "review", id: 1, actor: i ? "Lee" : "Mel" });
                projects.set(id, own);
                peer.suites.push({ id, name, project: id });
            }
            if (mode !== "swappedids") {
                local.suites.pop();
                if (mode !== "manualsibling") delete peer.suites[0].project;
            }
            if (["baremanual", "manualsibling", "unlistedid", "loosepower"].includes(mode)) {
                const power = projects.get("s-1");
                local.suites[0].project = "local";
                await store.put("local", 0, M.record(power));
                M.apply(power, { type: "reopen", id: 1 });
                if (mode === "baremanual") M.apply(power, { type: "review", id: 1, actor: "Pat" });
            }
            await saveCollection(local, [], { version: 0 });
            await openCollection(local.id);
            if (mode === "unlistedid") Object.assign(peer, { id: local.id, name: local.name, edited: local.edited });
            return C.record(peer, projects);
        }, roundtrip ? "swappedids" : part);
        if (part === "unlistedid") {
            incoming.suites.shift();
            incoming.extra = { ...example, project: "s-0" };
        }
        if (part === "loosepower") {
            incoming.extra = incoming.suites.pop().project;
            incoming.suites[0].draft = { ...example, project: "thermal-limits" };
        }
        if (["manualsibling", "unlistedid", "loosepower"].includes(part)) {
            for (let n = 0; n < 2; n++) {
                await click("Import files");
                await p.setInputFiles("[name=file]", pack(incoming));
                await inDialog("Import");
                await inDialog("Load decisions");
                await p.waitForFunction(() => !busy);
                assert.equal(await p.innerText("#dialogTitle"), "Import results");
                assert.doesNotMatch(await p.innerText("dialog"), /Not loaded|Still without a draft/);
                await close();
                await p.reload();
                await p.waitForSelector(".suites");
                assert.deepEqual(await p.evaluate(() => {
                    const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                    const tests = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
                    return [suites.map((s) => s.name), [...new Set(tests.slice(1).map((r) => r[0]))],
                        tests.slice(1).filter((r) => r.includes("Lee") || r.includes("Mel")).map((r) => [r[0], r.includes("Lee"), r.includes("Mel")])];
                }), [["Power rails", part === "unlistedid" ? "s-0" : "Thermal limits"],
                    ["Power rails", part === "unlistedid" ? "s-0" : "Thermal limits"],
                    part === "manualsibling" ? [["Thermal limits", false, true]] : []]);
            }
            assert.deepEqual(errors, []);
            console.log("PASS · reopen only the matching manual review after an ID collision · " + part);
            return ctx.close();
        }
        if (part !== "swappedids" && !roundtrip) {
            for (let n = 0; n < 2; n++) {
                await click("Import files");
                await p.setInputFiles("[name=file]", pack(incoming));
                await inDialog("Import");
                await inDialog("Load decisions");
                await p.waitForFunction(() => !busy);
                assert.equal(await p.innerText("#dialogTitle"), "Import results");
                assert.match(await p.innerText("dialog"), /Still without a draft\s+Thermal limits/);
                await close();
                await p.reload();
                await p.waitForSelector(".suites");
                assert.deepEqual(await p.evaluate((actor) => {
                    const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                    const sheets = C.sheets(audit.data, suites);
                    const summary = sheets.find((s) => s.name === "Summary").rows;
                    const tests = sheets.find((s) => s.name === "Tests").rows;
                    return [suites.map((s) => s.name), summary.find((r) => r[0] === "Thermal limits"),
                        tests.slice(1).map((r) => [r[0], r.includes(actor)])];
                }, part === "baremanual" ? "Pat" : "Lee"),
                [["Power rails", "Thermal limits"], ["Thermal limits", "No draft yet"], [["Power rails", true]]]);
            }
            assert.deepEqual(errors, []);
            console.log("PASS · preserve missing suites across foreign ID collisions and repeated imports · " + part);
            return ctx.close();
        }
        if (edited) incoming.suites.pop();
        const stored = () => p.evaluate(() => store.read());
        const before = await stored();
        for (const accept of [false, true]) {
            await click("Import files");
            await p.setInputFiles("[name=file]", pack(incoming));
            await inDialog("Import");
            await inDialog("Load decisions");
            await p.waitForFunction(() => !busy);
            assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
            const cards = await p.locator("dialog .card").allInnerTexts();
            assert.equal(cards.length, incoming.suites.length);
            for (const [i, { name }] of incoming.suites.entries())
                assert.ok(cards.some((text) => text.includes("Saved suite · " + name) &&
                    text.includes("Expected suite · " + (i ? "Thermal limits" : "Power rails")) && text.includes("Includes sign-offs")));
            assert.deepEqual(await stored(), before);
            await inDialog(accept ? "Use these matches" : "Cancel");
            if (!accept) assert.deepEqual(await stored(), before);
        }
        await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate(() => {
            const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
            const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
            return rows.slice(1).map((r) => [r[0], r.includes("Mel"), r.includes("Lee")]);
        }), edited ? [["Power rails", true, false]] : [["Power rails", true, false], ["Thermal limits", false, true]]);
        if (roundtrip) {
            const download = async () => {
                await click("Export");
                const [dl] = await Promise.all([p.waitForEvent("download"), click("Download collection file · JSON")]);
                return JSON.parse(fs.readFileSync(await dl.path(), "utf8"));
            };
            const original = await download();
            await click("Projects");
            await inDialog("Open a file");
            await p.setInputFiles("[name=file]", pack(original));
            await inDialog("Open");
            await p.selectOption("[name=into]", "copy");
            await inDialog("Continue");
            await inDialog("Load decisions");
            await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
            await close();
            assert.notEqual(await p.evaluate(() => audit.data.id), original.id);
            let returned = incoming;
            if (edited) returned.suites[0].project = await p.evaluate((data) => {
                const project = M.replay(data);
                M.apply(project, { type: "evidence", id: 1, kind: "Finding", actor: "Pat", text: "Recheck" });
                M.apply(project, { type: "reopen", id: 1 });
                return M.record(project);
            }, incoming.suites[0].project);
            if (part === "restoreddraft")
                returned.suites.push({ id: "other", name: "Power rails", draft: { ...example, project: "psu" } });
            if (part === "shiftedids") {
                for (const [from, to] of [["Thermal limits", "Cooling"], ["Power rails", "Thermal limits"]]) {
                    await click("Actions for " + from);
                    await inDialog("Rename");
                    await fill("name", to);
                    await inDialog("Rename");
                    await p.waitForFunction(() => !busy);
                }
                returned = await download();
                assert.deepEqual(returned.suites.map((s) => s.name), ["Thermal limits", "Cooling"]);
                await p.evaluate((id) => openCollection(id), original.id);
            }
            await click("Import files");
            await p.setInputFiles("[name=file]", pack(returned));
            await inDialog("Import");
            await inDialog("Load decisions");
            if (edited) {
                await p.locator("#dialogTitle", { hasText: "Confirm suite matches" }).waitFor();
                assert.match(await p.innerText("dialog"), /Saved suite · Thermal limits[\s\S]+Expected suite · Power rails/);
                await inDialog("Use these matches");
            }
            await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
            assert.match(await p.innerText("dialog"), part === "restoreddraft" ? /1 new · 1 updated · 0 unchanged/ :
                edited ? /0 new · 1 updated · 0 unchanged/ : /0 new · 0 updated · 2 unchanged/);
            await close();
            await p.reload();
            await p.waitForSelector(".suites");
            if (part === "restoreddraft") {
                assert.deepEqual(await p.evaluate(() => {
                    const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                    const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
                    return [suites.map((s) => s.name), suites[0].project.events.at(-1).cmd.type,
                        !!suites[1].project, suites[2].key, rows.some((r) => r.includes("Mel"))];
                }), [["Power rails", "Thermal limits", "Power rails"], "reopen", false, "psu", false]);
            } else assert.deepEqual(await p.evaluate(() => {
                const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
                return rows.slice(1).map((r) => [r[0], r.includes("Mel"), r.includes("Lee")]);
            }), edited ? [["Power rails", false, false]] : [["Power rails", true, false], ["Thermal limits", false, true]]);
        }
        assert.deepEqual(errors, []);
        console.log("PASS · confirm both signed matches when another collection reuses suite IDs · " + part);
        return ctx.close();
    }
    if (["manualplacement", "manualcarry", "foreignid"].includes(part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const foreign = part === "foreignid", copy = part === "manualcarry";
        const expected = foreign ? "Power rails" : "CH 1, 4 V range", saved = foreign ? "Thermal limits" : "CH 1-4 V range";
        const { incoming, signed } = await p.evaluate(async ({ expected, saved, copy, foreign }) => {
            const own = M.project(expected);
            M.apply(own, { type: "add", names: ["Meter"], group: "Own" });
            const legacy = { file: "meter.py", revision: "v3", text: "read()", from: 1 };
            M.apply(own, { type: "edit", id: 1, name: "Meter", group: "Own", intent: "Read", config: "",
                depends: [], legacy, target: { ...legacy, file: "Meter.cs" } });
            const original = C.attach(C.create("Rack"), new Map(), [["local", own]]);
            original.suites[0].name = saved;
            const listing = C.expect(C.create("Other"), [expected]);
            if (foreign) original.suites[0].id = listing.suites[0].id;
            const local = copy ? original : listing;
            if (copy) await store.put("local", 0, M.record(own));
            await saveCollection(local, [], { version: 0 });
            await openCollection(local.id);
            const exportFile = () => C.record(original, new Map([["local", own]]));
            const incoming = copy ? { ...C.record(listing, new Map()), id: original.id } : structuredClone(exportFile());
            M.apply(own, { type: "review", id: 1, actor: "Mel" });
            return { incoming, signed: exportFile() };
        }, { expected, saved, copy, foreign });
        const load = async (data) => {
            await click("Import files");
            await p.setInputFiles("[name=file]", pack(data));
            await inDialog("Import");
            await inDialog("Load decisions");
        };
        const stored = () => p.evaluate(() => store.read());
        const before = await stored();
        for (const accept of [false, true]) {
            if (copy) {
                await click("Projects");
                await inDialog("Open a file");
                await p.setInputFiles("[name=file]", pack(incoming));
                await inDialog("Open");
                await p.selectOption("[name=into]", "copy");
                await inDialog("Continue");
            } else await load(incoming);
            await p.waitForFunction(() => !busy);
            assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
            const text = await p.innerText("dialog");
            for (const label of ["Project · " + expected, "Saved suite · " + saved, "Expected suite · " + expected])
                assert.ok(text.includes(label), text);
            assert.ok(!text.includes("Includes sign-offs") && !text.includes("Draft ID ·"), text);
            assert.ok(!text.includes("differently named suites"), text);
            assert.deepEqual(await stored(), before);
            await inDialog(accept ? "Use these matches" : "Cancel");
            if (!accept) assert.deepEqual(await stored(), before);
        }
        for (const sign of [false, true]) {
            if (sign) await load(signed);
            await p.waitForFunction(() => !busy);
            assert.equal(await p.innerText("#dialogTitle"), "Import results");
            await close();
            await p.reload();
            await p.waitForSelector(".suites");
            assert.deepEqual(await p.evaluate(() => {
                const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
                return rows.slice(1).map((r) => [r[0], r.includes("Mel")]);
            }), [[expected, sign]]);
        }
        assert.deepEqual(errors, []);
        console.log("PASS · confirm unsigned manual history once before its signed continuation · " + part);
        return ctx.close();
    }
    if (["copydraft", "copymatch", "loosematch", "blankcopy", "unrelatedcopy", "copygap"].includes(part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const data = await p.evaluate(async ({ part, example }) => {
            const inferred = part === "blankcopy" || part === "unrelatedcopy";
            const unsigned = part === "copydraft";
            const own = M.project(unsigned ? "CH 1-4 V range" : "CH 1-4" + (inferred ? " " + "x".repeat(154) : ""));
            if (unsigned) M.apply(own, { type: "import", data: { ...example, project: "ch-1-4-v-range" } });
            else {
                M.apply(own, { type: "add", names: ["Meter"], group: "Own" });
                const legacy = { file: "meter.py", revision: "v3", text: "read()", from: 1 };
                M.apply(own, { type: "edit", id: 1, name: "Meter", group: "Own", intent: "Read", config: "",
                    depends: [], legacy, target: { ...legacy, file: "Meter.cs" } });
                M.apply(own, { type: "review", id: 1, actor: "Mel" });
            }
            const local = inferred ? M.project(own.name) : own;
            if (part === "unrelatedcopy") M.apply(local, { type: "add", names: ["Board"], group: "Other" });
            const data = C.attach(C.create("Rack"), new Map(), [["local", local]]);
            const name = unsigned ? "CH 1, 4 V range" : own.name.slice(0, 160).replace("-", "–");
            if (inferred) data.suites[0].name = name;
            await store.put("local", 0, M.record(local));
            await saveCollection(data, [], { version: 0 });
            await openCollection(data.id);
            if (part === "copygap") return { ...C.record(data, new Map()),
                suites: [{ id: "external", name: own.name, needsDraft: true }] };
            return { ...C.record(data, new Map()), suites: [{ id: "external", name }],
                ...(!unsigned && part !== "copymatch" && { backups: [M.record(own)] }) };
        }, { part, example });
        const stored = () => p.evaluate(() => store.read());
        const before = await stored();
        for (const accept of [false, true]) {
            await click("Projects");
            await inDialog("Open a file");
            await p.setInputFiles("[name=file]", pack(data));
            await inDialog("Open");
            await p.selectOption("[name=into]", "copy");
            await inDialog("Continue");
            if (data.backups) await inDialog("Load decisions");
            await p.waitForFunction(() => !busy);
            assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
            const text = await p.innerText("dialog");
            assert.ok(text.includes("Expected suite · " + data.suites[0].name), text);
            if (part === "blankcopy" || part === "unrelatedcopy") assert.ok(text.includes("Project · " + data.backups[0].name), text);
            else assert.ok(text.includes("Saved suite · CH 1-4"), text);
            if (part === "copygap") assert.ok(text.includes("Includes sign-offs"), text);
            if (part === "copydraft") {
                assert.ok(text.includes("Saved suite · CH 1-4 V range"), text);
                assert.ok(text.includes("Draft ID · ch-1-4-v-range"), text);
                assert.ok(!text.includes("Includes sign-offs"), text);
            }
            assert.deepEqual(await stored(), before);
            await inDialog(accept ? "Use these matches" : "Cancel");
            if (!accept) assert.deepEqual(await stored(), before);
        }
        await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate((unsigned) => {
            const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
            const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
            return (unsigned ? rows.slice(1) : rows.filter((r) => r.includes("Mel"))).map((r) => r[0]);
        }, part === "copydraft"), Array(part === "copydraft" ? example.tests.length : 1).fill(data.suites[0].name));
        assert.deepEqual(errors, []);
        console.log("PASS · confirm suite placement before saving · " + part);
        return ctx.close();
    }
    if (part === "entryid" || part === "jsonid") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const listing = await p.evaluate(async (suffix) => {
            const data = C.expect(C.create("Rack"), ["Power rails", "CH 1, 4 V range"]);
            data.suites[0].id = "s-1" + suffix;
            data.suites[1].id = "100" + suffix.toUpperCase();
            await saveCollection(data, [], { version: 0 });
            await openCollection(data.id);
            return C.record(data, new Map());
        }, part === "jsonid" ? ".json" : "");
        const drafts = { [listing.suites[0].id]: { ...example, project: "rails-v2" },
            [listing.suites[1].id]: { ...example, project: "meter-v2" } };
        await click("Import files");
        await p.setInputFiles("[name=file]", pack({ ...listing, drafts }));
        await inDialog("Import");
        await p.waitForFunction(() => !busy);
        assert.equal(await p.innerText("#dialogTitle"), "Import results");
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate(() => audit.data.suites.map((s) => [s.id, s.name, s.key])),
            listing.suites.map((s) => [s.id, s.name, drafts[s.id].project]));
        assert.deepEqual(errors, []);
        console.log("PASS · use explicit draft dictionary IDs without filename confirmation");
        return ctx.close();
    }
    if (["draftmatch", "filematch", "entrymatch"].includes(part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const byFile = part !== "draftmatch", filename = "CH 1, 4 V range.review.json";
        const labels = byFile ? ["CH 1-4 V range"] : ["AIN [1]- & [2A]", "PSU 2, 5 V rail"];
        const ids = byFile ? ["ch-1-and-4-v-range"] : ["ain-1-_and-2a", "psu-2-5-v-rail"];
        const listing = await p.evaluate(async (labels) => {
            const data = C.expect(C.create("Rack", "", "", "rack"), labels);
            await saveCollection(data, [], { version: 0 });
            await openCollection("rack");
            return C.record(data, new Map());
        }, labels);
        const before = await p.evaluate(() => store.read());
        const inputs = ids.map((project) => {
            const draft = { ...example, project };
            if (part === "entrymatch")
                return { ...pack({ ...listing, drafts: { [filename]: draft } }), name: "rack.json" };
            return { ...pack(draft), name: byFile ? filename : project + ".json" };
        });
        const load = async (signed) => {
            await click("Import files");
            await p.setInputFiles("[name=file]", signed ? pack(signed) : inputs);
            await inDialog("Import");
            if (signed) await inDialog("Load decisions");
            await p.waitForFunction(() => !busy);
        };
        for (const accept of [false, true]) {
            await load();
            assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
            const text = await p.innerText("dialog");
            for (const label of labels) assert.ok(text.includes("Expected suite · " + label), text);
            for (const id of ids) assert.ok(text.includes("Draft ID · " + id), text);
            if (byFile) assert.ok(text.includes(filename), text);
            if (part === "entrymatch") assert.ok(text.includes("rack.json"), text);
            assert.deepEqual(await p.evaluate(() => store.read()), before);
            await inDialog(accept ? "Use these matches" : "Cancel");
            if (!accept) assert.deepEqual(await p.evaluate(() => store.read()), before);
        }
        await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate(() => audit.data.suites.map((s) => [s.name, s.key])),
            labels.map((label, i) => [label, ids[i]]));
        await load();
        assert.equal(await p.innerText("#dialogTitle"), "Import results");
        if (byFile) {
            await close();
            const signed = await p.evaluate(() => {
                const own = structuredClone(audit.projects.get(audit.data.suites[0].project));
                const questions = own.tests[0].questions;
                while (questions.some((q) => !q.answer))
                    M.apply(own, { type: "resolve", id: 1, index: questions.findIndex((q) => !q.answer),
                        actor: "Mel", answer: "CR-1" });
                M.apply(own, { type: "review", id: 1, actor: "Mel" });
                return M.record(own);
            });
            await load(signed);
            assert.equal(await p.innerText("#dialogTitle"), "Import results");
            await close();
            await p.reload();
            await p.waitForSelector(".suites");
            assert.deepEqual(await p.evaluate(() => {
                const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
                return rows.filter((r) => r.includes("Mel")).map((r) => r[0]);
            }), labels);
        }
        assert.deepEqual(errors, []);
        console.log("PASS · confirm inferred draft matches once and cancel without saving · " + part);
        return ctx.close();
    }
    if (part === "unsignedmatch") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const expected = "CH 1A & 4 Gain", span = "ch-1a-4-gain", list = "ch-1a-and-4-gain";
        await p.evaluate(async ({ expected, span, list, example }) => {
            const data = C.expect(C.create("Rack", "", "", "rack"), [expected]);
            for (const id of [span, list]) {
                const own = M.project(id);
                M.apply(own, { type: "import", data: { ...example, project: id } });
                await store.put(id, 0, M.record(own));
            }
            await saveCollection(data, [], { version: 0 });
            await openCollection(data.id);
        }, { expected, span, list, example });
        const add = async (id) => {
            await click("Add suites");
            await p.locator("dialog summary").click();
            await p.check('[name=project][value="' + id + '"]');
            await inDialog("Add suites");
            await p.waitForFunction(() => !busy);
        };
        const slots = () => p.evaluate(() => audit.data.suites.map((s) => [s.name, s.key]));
        await add(span);
        assert.deepEqual(await slots(), [[expected, null], [span, span]]);
        const before = await p.evaluate(() => store.read());
        for (const accept of [false, true]) {
            await add(list);
            assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
            const text = await p.innerText("dialog");
            for (const name of [list, expected]) assert.ok(text.includes(name), text);
            assert.deepEqual(await p.evaluate(() => store.read()), before);
            await inDialog(accept ? "Use these matches" : "Cancel");
            await p.locator("dialog").waitFor({ state: "hidden" });
            if (!accept) assert.deepEqual(await p.evaluate(() => store.read()), before);
        }
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await slots(), [[expected, list], [span, span]]);
        const labels = await p.evaluate(() => {
            const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
            const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
            return [...new Set(rows.slice(1).map((r) => r[0]))];
        });
        assert.deepEqual(labels, [expected, span]);
        assert.deepEqual(errors, []);
        console.log("PASS · distinguish a saved range from a selection and confirm the unsigned match");
        return ctx.close();
    }
    if (["matches", "blankmatch", "longmatch", "batchmatch", "idrename", "namerename"].includes(part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const backup = await p.evaluate(async (part) => {
            const data = C.expect(C.create("Rack", "", "", "rack"), ["CH 1–4", "Bus <A>", "Exact"]);
            const full = "x".repeat(161);
            if (part === "blankmatch" || part === "longmatch") {
                data.suites[0].project = "empty";
                await store.put("empty", 0, M.record(M.project(part === "longmatch" ? full : "CH 1–4")));
            }
            const own = M.project(part === "longmatch" ? full : "CH 1-4");
            M.apply(own, { type: "add", names: ["Meter"], group: "Own" });
            const legacy = { file: "meter.py", revision: "v3", text: "read()", from: 1 };
            M.apply(own, { type: "edit", id: 1, name: "Meter", group: "Own", intent: "Read", config: "",
                depends: [], legacy, target: { ...legacy, file: "Meter.cs" } });
            M.apply(own, { type: "review", id: 1, actor: "Mel" });
            await store.put("bus", 0, { ...M.record(own), name: "Bus <a>" });
            await saveCollection(data, [], { version: 0 });
            await openCollection("rack");
            return M.record(own);
        }, part);
        const stored = () => p.evaluate(() => store.read());
        const load = async (data) => {
            await click("Import files");
            await p.setInputFiles("[name=file]", pack(data));
            await inDialog("Import");
            await inDialog("Load decisions");
        };
        if (["batchmatch", "idrename", "namerename", "longmatch"].includes(part)) {
            const base = await p.evaluate(() => C.record(audit.data, new Map()));
            const before = await stored();
            const batch = part === "batchmatch", long = part === "longmatch";
            const slot = { id: "slot", name: "CH 2–5" };
            const incoming = { ...base, id: long ? "independent" : base.id,
                edited: new Date(Date.parse(base.edited) + 1000).toISOString(),
                suites: [{ id: part === "idrename" ? base.suites[0].id : "external",
                    name: batch ? slot.name : "CH 1-4", project: backup }] };
            const files = batch ? [pack({ ...base, id: "list", suites: [slot] }),
                { ...pack({ ...incoming, id: "packed" }), name: "packed.json" }] : [pack(incoming)];
            for (const accept of [false, true]) {
                await click("Import files");
                await p.setInputFiles("[name=file]", files);
                await inDialog("Import");
                await inDialog("Load decisions");
                if (!batch && !long) {
                    await p.waitForFunction(() => !busy);
                    assert.equal(await p.innerText("#dialogTitle"), "Replace saved details?");
                    if (part === "idrename" && !accept) {
                        await inDialog("Cancel");
                        assert.deepEqual(await stored(), before);
                        continue;
                    }
                    await inDialog("Replace and import");
                }
                await p.waitForFunction(() => !busy);
                if (part !== "idrename") {
                    assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
                    const text = await p.innerText("dialog");
                    assert.ok(text.includes("Expected suite · " + (batch ? slot.name : "CH 1–4")), text);
                    assert.ok(text.includes("Project · " + backup.name), text);
                    if (long) assert.ok(text.includes("Saved suite · CH 1-4"), text);
                    assert.deepEqual(await stored(), before);
                    await inDialog(accept ? "Use these matches" : "Cancel");
                    if (!accept) assert.deepEqual(await stored(), before);
                }
            }
            await p.waitForFunction(() => !busy);
            assert.equal(await p.innerText("#dialogTitle"), "Import results");
            await close();
            await p.reload();
            await p.waitForSelector(".suites");
            assert.deepEqual(await p.evaluate(() => {
                const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
                return rows.filter((r) => r.includes("Mel")).map((r) => r[0]);
            }), [batch ? slot.name : long ? "CH 1–4" : backup.name]);
            assert.deepEqual(errors, []);
            console.log("PASS · confirm signed suite placement before saving · " + part);
            return ctx.close();
        }
        for (const fromFile of [true, false]) {
            const before = await stored();
            const propose = async () => {
                if (fromFile) await load(backup);
                else {
                    await click("Add suites");
                    await p.locator("dialog summary").click();
                    await p.check('[name=project][value="bus"]');
                    await inDialog("Add suites");
                }
                await p.waitForFunction(() => !busy);
                assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
                const text = await p.innerText("dialog");
                for (const label of fromFile ? ["CH 1–4", "CH 1-4", "review.json"] : ["Bus <A>", "Bus <a>"])
                    assert.ok(text.includes(label), text);
                assert.equal(await p.evaluate(() => document.activeElement.textContent), "Cancel");
                assert.deepEqual(await stored(), before);
            };
            await propose();
            await inDialog("Cancel");
            assert.deepEqual(await stored(), before);
            await propose();
            await inDialog("Use these matches");
            if (fromFile) {
                await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
                await close();
            }
            await p.locator("dialog").waitFor({ state: "hidden" });
        }
        await load({ ...backup, name: "Exact", events: backup.events.map((e, i) =>
            ({ ...e, at: new Date(1000 * i).toISOString() })) });
        await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        assert.deepEqual(await p.evaluate(async () => {
            const { data, projects } = await readCollection("rack");
            return data.suites.map((s) => [s.name, projects.get(s.project)?.tests[0].review?.actor]);
        }), [["CH 1–4", "Mel"], ["Bus <A>", "Mel"], ["Exact", "Mel"]]);
        assert.deepEqual(errors, []);
        console.log("PASS · confirm signed suite placement before saving · " + part);
        return ctx.close();
    }
    if (part === "details" || part === "twindetails") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const original = await p.evaluate(async (twins) => {
            const data = C.expect(C.create("Rack", "Mel", "Local <decision>", "rack"), ["Supply"]);
            data.suites[0].id = "psu";
            if (twins) data.suites.push({ ...data.suites[0], id: "other" });
            await saveCollection(data, [], { version: 0 });
            await openCollection("rack");
            return C.record(data, new Map());
        }, part === "twindetails");
        const open = async (data) => {
            await click("Projects");
            await inDialog("Open a file");
            await p.setInputFiles("[name=file]", pack(data));
            await inDialog("Open");
            await inDialog("Continue");
            await p.waitForFunction(() => !busy);
        };
        const stored = () => p.evaluate(() => store.read(recordId("rack")));
        const before = await stored();
        const peer = { ...original, summary: "", edited: new Date(Date.parse(original.edited) + 1000).toISOString(),
            suites: [{ ...original.suites[0], name: "Lab <supply>" }] };
        if (part === "twindetails") {
            for (const i of [0, 1]) {
                peer.suites = structuredClone(original.suites);
                peer.suites[i].name = "Lab";
                await open(peer);
                const text = await p.innerText("dialog");
                assert.ok(text.includes("Saved here · Supply · row " + (i + 1) + " [" + peer.suites[i].id + "]"), text);
                await inDialog("Cancel");
                assert.deepEqual(await stored(), before);
            }
            assert.deepEqual(errors, []);
            console.log("PASS · identify which duplicate suite will be renamed before saving");
            return ctx.close();
        }
        await open(peer);
        assert.equal(await p.innerText("#dialogTitle"), "Replace saved details?");
        const warning = await p.innerText("dialog");
        for (const text of ["Local <decision>", "empty", "Supply", "Lab <supply>"]) assert.ok(warning.includes(text));
        assert.deepEqual(await stored(), before);
        await inDialog("Cancel");
        assert.deepEqual(await stored(), before);
        await open(peer);
        await inDialog("Replace and import");
        await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        assert.match(await p.innerText("dialog"), /Updated from the file.*scope and conclusions.*suite names/);
        const accepted = await stored();
        assert.equal(accepted.data.summary, "");
        assert.equal(accepted.data.suites[0].name, "Lab <supply>");
        await close();
        await open(original);
        assert.match(await p.innerText("dialog"), /Kept here.*scope and conclusions.*suite names/);
        assert.deepEqual(await stored(), accepted);
        const unchanged = { ...original, summary: "" };
        for (const input of [
            { ...unchanged, suites: [{ id: "psu", name: " Lab <supply> " }] },
            { ...unchanged, suites: [], drafts: [{ ...example, project: "psu" }] },
        ]) {
            await close();
            await open(input);
            assert.equal(await p.innerText("#dialogTitle"), "Import results");
            assert.doesNotMatch(await p.innerText("dialog"), /Kept here/);
            assert.equal((await stored()).data.suites[0].name, "Lab <supply>");
        }
        const damaged = { ...peer, edited: new Date(Date.parse(peer.edited) + 1000).toISOString(),
            suites: [{ id: "psu", name: "Pending", draft: { ...example, project: "psu", tests: null } }] };
        for (let i = 0; i < 2; i++) {
            await close();
            await open(damaged);
            assert.equal(await p.innerText("#dialogTitle"), "Import results");
            assert.doesNotMatch(await p.innerText("dialog"), /Kept here/);
            const [suite] = (await stored()).data.suites;
            assert.equal(suite.name, "Lab <supply>");
            assert.equal(suite.pendingName?.name, "Pending");
        }
        assert.deepEqual(errors, []);
        console.log("PASS · compare collection details before saving, cancel, accept and keep newer edits");
        return ctx.close();
    }
    if (["staleoverview", "stalesuite", "stalealone", "stalemember", "staleattach"].includes(part)) {
        const overview = part === "staleoverview" || part === "stalemember";
        const original = { ...example, project: "PSU", tests: [{ ...example.tests[0], notes: [], configuration: "Original" }] };
        await p.goto(url);
        await p.waitForSelector("button.choice");
        await p.evaluate(async ({ original, part, overview }) => {
            const own = M.project("PSU");
            M.apply(own, { type: "import", data: original });
            await store.put("PSU", 0, M.record(own));
            if (part !== "stalealone" && part !== "staleattach") {
                const data = C.create("Rack", "Mel", "", "rack");
                data.suites.push({ id: "s", name: "PSU", key: "PSU", project: "PSU" });
                await saveCollection(data, [], { version: 0 });
                await openCollection("rack");
            }
            if (!overview) await loadProject("PSU");
        }, { original, part, overview });
        const other = await ctx.newPage();
        await other.goto(url);
        await other.waitForSelector(overview ? ".suites" : "button.row");
        await other.evaluate(async ({ original, part }) => {
            await loadProject("PSU");
            if (part === "staleattach") {
                const next = C.attach(C.create("Rack"), new Map(), [["PSU", project]]);
                return saveCollection(next, [], { version: 0 });
            }
            if (part !== "stalemember") {
                original.tests[0].configuration = "Revised";
                await commit({ type: "import", data: original });
            }
            await commit({ type: "review", id: 1, actor: "Lee" });
        }, { original, part });
        await p.bringToFront();
        const before = await p.evaluate(() => store.read());
        const load = async () => {
            await click(overview ? "Import files" : "Import agent draft");
            await p.setInputFiles("[name=file]", { ...pack(original), name: "PSU.json" });
            await inDialog(overview ? "Import" : "Import draft");
            await p.waitForFunction(() => !busy);
        };
        await load();
        assert.match(await p.evaluate(() => document.querySelector("dialog[open] .dialogError")?.innerText ?? ""),
            /Another tab.*Reopen/);
        assert.deepEqual(await p.evaluate(() => store.read()), before);
        await close();
        if (overview) await p.evaluate(() => openCollection("rack"));
        else await p.evaluate(() => loadProject("PSU"));
        await load();
        if (!overview) await p.locator("dialog").waitFor({ state: "hidden" });
        if (overview) {
            assert.match(await p.innerText("dialog"), part === "stalemember" ? /1 unchanged/ : /1 review reopened/);
            await close();
        }
        await p.reload();
        await p.waitForSelector(overview ? ".suites" : "button.row");
        assert.deepEqual(await p.evaluate(() => {
            const current = project ?? audit.projects.get("PSU");
            return [current.tests[0].config, current.tests[0].review?.actor ?? null];
        }), ["Original", part === "stalemember" ? "Lee" : null]);
        assert.deepEqual(errors, []);
        console.log("PASS · verify the saved version before reporting an unchanged draft · " + part);
        return ctx.close();
    }
    const conflicts = {
        generatedbackup: { name: "Load", other: "Meter", generated: true, saved: true },
        exactdraft: { name: "Power-Supply", other: "Power Supply", draft: true },
        exactbackup: { name: "Power-Supply", other: "Power Supply" },
        pendingdraft: { name: "PSU legacy", other: "Power Supply", pending: true, draft: true },
        pendingbackup: { name: "PSU legacy", other: "Power Supply", pending: true },
        suffixbackup: { name: "Load", other: "Load.draft", keepName: true },
        savedsuffixbackup: { name: "Load", other: "Load.draft", keepName: true, saved: true },
        custombackup: { name: "PSU+5V", other: "PSU_5V", keepName: true, ext: ".review.project.json" },
        savedcustombackup: { name: "PSU+5V", other: "PSU_5V", keepName: true, ext: ".backup.json", saved: true },
    };
    if (Object.hasOwn(conflicts, part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const { name, other, pending, saved, keepName, ext, draft, generated } = conflicts[part];
        const backup = !draft;
        const [loose, rack] = await p.evaluate(async ({ example, name, other, pending, backup, keepName, saved, generated }) => {
            const local = C.expect(C.create("Rack"), saved ? [name, other] : [pending ? other : name]);
            const own = M.project(name);
            const draft = { ...example, project: "psu", tests: [{ ...example.tests[0], notes: [] }] };
            M.apply(own, { type: "import", data: draft });
            M.apply(own, { type: "review", id: 1, actor: "Mel" });
            if (!pending) {
                await store.put("p", 0, M.record(own));
                Object.assign(local.suites[0], { project: "p", key: "psu" });
            }
            await saveCollection(local, [], { version: 0 });
            await openCollection(local.id);
            const rack = C.record(audit.data, audit.projects);
            rack.edited = new Date(Date.parse(rack.edited) + 500).toISOString();
            rack.suites = [{ id: "new", name: other, draft: { ...draft, project: "psu-new" } }];
            if (pending) rack.suites.unshift({ id: local.suites[0].id, name, project: M.record(own) });
            if (!backup) {
                const changed = structuredClone(draft);
                changed.tests[0].configuration = "new load";
                return [changed, rack];
            }
            if (!pending) {
                M.apply(own, { type: "reopen", id: 1 });
                return [{ ...M.record(own), name: generated ? other : keepName ? name : "Template" }, rack];
            }
            const peer = M.project("Template");
            for (const project of ["old-psu", "psu"]) M.apply(peer, { type: "import", data: { ...draft, project } });
            return [M.record(peer), rack];
        }, { example, name, other, pending, backup, keepName, saved, generated });
        const file = { ...pack(loose), name: other + (ext ?? (backup ? ".project.json" : ".json")) };
        await click("Import files");
        await p.setInputFiles("[name=file]", saved ? [file] : [file, { ...pack(rack), name: "Rack.collection.json" }]);
        await inDialog("Import");
        if (backup || pending) await inDialog("Load decisions");
        await p.waitForFunction(() => !busy);
        if (pending && await p.innerText("#dialogTitle") === "Replace saved details?") await inDialog("Replace and import");
        await p.waitForFunction(() => !busy);
        const report = await p.innerText("dialog");
        if (generated) {
            assert.match(report, /name matches “Meter”, but the history continues “Load”/);
            await inDialog("Cancel");
        } else {
            assert.ok(report.includes("file name fits “" + other + "” but its contents fit “" + name + "”"), report);
            await close();
        }
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate(() => audit.data.suites.map((s) => [s.name, s.key])),
            [[name, "psu"], [other, saved ? null : "psu-new"]]);
        await click("Export");
        const [download] = await Promise.all([p.waitForEvent("download"), click("Download Excel workbook")]);
        const sheets = fs.readFileSync(await download.path(), "utf8").match(/<sheetData>.*?<\/sheetData>/gs);
        const signed = sheets[1].match(/<row\b[^>]*>.*?<\/row>/gs).filter((r) => r.includes(">Mel<"));
        assert.equal(signed.length, 1);
        assert.ok(signed[0].includes(">" + name + "<"), signed[0]);
        if (!pending) {
            await p.reload();
            await click("Actions for " + name);
            await inDialog("Load a newer draft or backup");
            await p.setInputFiles("[name=file]", file);
            await inDialog("Load");
            if (backup) await inDialog("Load decisions");
            await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
            await close();
            assert.equal(await p.evaluate(() => audit.projects.get(audit.data.suites[0].project).tests[0].review), null);
        }
        assert.deepEqual(errors, []);
        console.log("PASS · exact batch name protects signed workbook row · " + part);
        return ctx.close();
    }
    if (["incomingdraftfile", "incomingbackupfile", "secondarybackupfile", "generatedincoming", "generatedsecondary"].includes(part)) {
        const secondary = part.includes("secondary"), backup = part !== "incomingdraftfile";
        const generated = part.startsWith("generated");
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const [incoming, rack] = await p.evaluate(async ({ example, backup, secondary, generated }) => {
            const local = C.create("Rack");
            const own = M.project("Power Supply");
            const draft = { ...example, project: "psu", tests: [{ ...example.tests[0], notes: [] }] };
            M.apply(own, { type: "import", data: draft });
            M.apply(own, { type: "review", id: 1, actor: "Mel" });
            const signed = { id: "p1", name: "Power Supply", project: structuredClone(M.record(own)) };
            const packed = { ...C.record(local, new Map()), suites: [signed] };
            if (backup && !secondary) packed.suites.push({ id: "m1", name: "Meter", draft: { ...draft, project: "meter" } });
            await saveCollection(backup && !secondary ? local : C.expect(local, ["Meter"]), [], { version: 0 });
            await openCollection(local.id);
            if (secondary) {
                const peer = M.project(generated ? "Meter" : "Template");
                for (const project of ["old-psu", "psu"])
                    M.apply(peer, { type: "import", data: { ...draft, project } });
                return [M.record(peer), packed];
            }
            if (backup) {
                M.apply(own, { type: "reopen", id: 1 });
                return [{ ...M.record(own), name: generated ? "Meter" : "Template" }, packed];
            }
            draft.tests[0].configuration = "new load";
            return [draft, packed];
        }, { example, backup, secondary, generated });
        await p.getByRole("button", { name: "Import files", exact: true }).first().click();
        await p.setInputFiles("[name=file]", [
            { ...pack(incoming), name: backup ? "Meter.project.json" : "Meter.json" },
            { ...pack(rack), name: "Rack.collection.json" },
        ]);
        await inDialog("Import");
        await inDialog("Load decisions");
        await p.waitForFunction(() => !busy);
        assert.match(await p.innerText("dialog"), generated ? /backup name fits “Meter” but a draft ID belongs to “Power Supply”/ :
            /file name fits “Meter” but its contents fit “Power Supply”/);
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate(() => {
            const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
            const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
            return [suites.length, suites.find((s) => s.name === "Meter").key,
                rows.filter((r) => r.includes("Mel")).map((r) => r[0])];
        }), [2, backup && !secondary ? "meter" : null, ["Power Supply"]]);
        assert.deepEqual(errors, []);
        console.log("PASS · a loose file cannot preempt an incoming signed owner · " + part);
        return ctx.close();
    }
    if (part === "draftidfile") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const data = await p.evaluate(async (example) => {
            const rack = C.expect(C.create("Rack"), ["PSU legacy", "PSU"]);
            const own = M.project("psu");
            const draft = { ...example, project: "psu", tests: [{ ...example.tests[0], notes: [] }] };
            M.apply(own, { type: "import", data: draft });
            M.apply(own, { type: "review", id: 1, actor: "Mel" });
            await store.put("p", 0, M.record(own));
            Object.assign(rack.suites[0], { project: "p", key: "psu" });
            await saveCollection(rack, [], { version: 0 });
            await openCollection(rack.id);
            draft.tests[0].configuration = "new load";
            return draft;
        }, example);
        const before = await p.evaluate(() => store.read());
        for (const cancel of [true, false]) {
            await click("Import files");
            await p.setInputFiles("[name=file]", { ...pack(data), name: "psu.json" });
            await inDialog("Import");
            await p.waitForFunction(() => !busy);
            assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
            assert.match(await p.innerText("dialog"), /draft ID matches “PSU”[^]*Expected suite · PSU legacy/);
            if (cancel) {
                await inDialog("Cancel");
                assert.deepEqual(await p.evaluate(() => store.read()), before);
            } else {
                await inDialog("Use these matches");
                await p.locator("dialog", { hasText: "1 review reopened" }).waitFor();
                await close();
            }
        }
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate(() => audit.data.suites.map((s) => {
            const test = audit.projects.get(s.project)?.tests[0];
            return [s.name, test?.config ?? null, !!test?.review];
        })), [["PSU legacy", "new load", false], ["PSU", null, false]]);
        assert.deepEqual(errors, []);
        console.log("PASS · confirm a regenerated draft named after its saved ID · " + part);
        return ctx.close();
    }
    if (["helddraft", "heldbackup", "batchdraft", "batchbackup", "renamedraftfile", "renamebackupfile",
        "reuseddraft", "reusedbackup", "reusedid", "reusedoriginalbackup", "reusedoriginalbackupcopy",
        "reusedoriginalbackupmanualcopy", "reusedoriginalbackupmanualupdate", "reusedoriginalbackupfullcopy",
        "reusedoriginalbackupsecondarycopy", "reusedoriginalbackupmanualforkcopy"].includes(part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const original = part.startsWith("reusedoriginalbackup"), copy = part.endsWith("copy");
        const reused = part.startsWith("reused"), confirm = part === "reusedid" || original;
        const backup = part.includes("backup"), batch = part.startsWith("batch"), rename = reused || part.startsWith("rename");
        const manual = part.includes("manual"), empty = part.endsWith("manualupdate");
        const secondary = part.endsWith("secondarycopy");
        const [data, meter] = await p.evaluate(async ({ example, backup, batch, rename, reused, original, manual, empty, secondary, part }) => {
            const rack = C.create("Rack");
            let incoming, meter;
            for (const id of ["PSU", rename ? "Load" : "Meter"]) {
                const own = M.project(id);
                const draft = { ...example, project: reused && id === "PSU" ? "psu" : id, tests: [{ ...example.tests[0], notes: [] }] };
                if (empty && id === "Load") {
                    rack.suites.push({ id, name: id, project: null, key: null });
                    continue;
                }
                if (manual && id === "PSU") {
                    M.apply(own, { type: "add", names: ["Meter"], group: "Own" });
                    const legacy = { file: "meter.py", revision: "v3", text: "read()", from: 1 };
                    M.apply(own, { type: "edit", id: 1, name: "Meter", group: "Own", intent: "Read", config: "",
                        depends: [], legacy, target: { ...legacy, file: "Meter.cs" } });
                } else M.apply(own, { type: "import", data: draft });
                if (batch && id === "Meter") {
                    meter = { ...C.record(rack, new Map()), suites: [{ id, name: id, draft }] };
                    continue;
                }
                M.apply(own, { type: "review", id: 1, actor: "Mel" });
                const local = structuredClone(own);
                if (id === "PSU" && part.endsWith("manualforkcopy"))
                    M.apply(local, { type: "evidence", id: 1, actor: "Kim", kind: "Finding", text: "Local" });
                await store.put(id, 0, M.record(local));
                rack.suites.push({ id, name: id, key: C.keyOf(own), project: id });
                if (id === "PSU") {
                    if (backup) {
                        const revision = secondary ? M.project(id) : own;
                        if (secondary) {
                            M.apply(revision, { type: "import", data: { ...draft, project: "psu-v1" } });
                            M.apply(revision, { type: "import", data: draft });
                            M.apply(revision, { type: "review", id: 1, actor: "Mel" });
                        }
                        M.apply(revision, { type: "reopen", id: 1 });
                        incoming = M.record(revision);
                        if (reused && !original) incoming.name = "Template";
                    } else {
                        incoming = structuredClone(draft);
                        incoming.tests[0].configuration = "new load";
                    }
                }
            }
            await saveCollection(rack, [], { version: 0 });
            await openCollection(rack.id);
            if (rename) {
                meter = C.record(audit.data, audit.projects);
                meter.edited = new Date(Date.parse(meter.edited) + 500).toISOString();
                meter.suites = reused ? [{ id: "PSU", name: "PSU legacy" }, { ...meter.suites[1], name: "PSU" }]
                    : [{ ...meter.suites[1], name: "Meter" }];
            }
            return [incoming, meter];
        }, { example, backup, batch, rename, reused, original, manual, empty, secondary, part });
        const label = part === "reusedid" ? "psu" : reused ? "PSU" : "Meter";
        const file = { ...pack(data), name: label + (backup ? ".project.json" : ".json") };
        const files = [file];
        if (batch || rename) {
            files.push({ ...pack(meter), name: "Rack.collection.json" });
            if (backup) files.reverse();
        }
        const before = await p.evaluate(() => store.read());
        const credit = async () => {
            await p.reload();
            await p.waitForSelector(".suites");
            return p.evaluate(() => {
                const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
                return rows.filter((r) => r.includes("Mel")).map((r) => r[0]);
            });
        };
        const loadFiles = async () => {
            if (copy || empty) {
                const suites = meter.suites.map(({ id, name }) => ({ id, name }));
                const snapshot = { ...meter, suites };
                if (manual || secondary || part.endsWith("fullcopy")) suites[0].project = data;
                else snapshot.entries = { [file.name]: data };
                if (part.endsWith("fullcopy") || part.endsWith("manualforkcopy")) suites[1].project = meter.suites[1].project;
                await click("Projects");
                await inDialog("Open a file");
                await p.setInputFiles("[name=file]", pack(snapshot));
                await inDialog("Open");
                await p.selectOption("[name=into]", copy ? "copy" : "update");
                await inDialog("Continue");
                await inDialog("Load decisions");
                if (!copy) await inDialog("Replace and import");
                return;
            }
            await click("Import files");
            await p.setInputFiles("[name=file]", files);
            await inDialog("Import");
            if (backup || rename) await inDialog("Load decisions");
            if (rename) await inDialog("Replace and import");
        };
        await loadFiles();
        if (reused) {
            await p.waitForFunction(() => !busy);
            if (confirm) {
                assert.equal(await p.innerText("#dialogTitle"), "Confirm suite matches");
                assert.match(await p.innerText("dialog"), original ? /name matches “PSU”[^]*Expected suite · PSU legacy/ :
                    /draft ID matches “PSU”[^]*Expected suite · PSU legacy/);
                await inDialog("Cancel");
                assert.deepEqual(await p.evaluate(() => store.read()), before);
                assert.deepEqual(await credit(), empty ? ["PSU"] : ["PSU", "Load"]);
                if (original) {
                    files.reverse();
                    // A complete snapshot can restore the second board
                    // even when its local copy can no longer be read.
                    if (part.endsWith("fullcopy")) await p.evaluate(async () => {
                        const peer = await store.read("Load");
                        await store.put("Load", peer.version, { ...peer.data, events: [null] });
                    });
                    const source = await p.evaluate(() => store.read());
                    await loadFiles();
                    await inDialog("Use these matches");
                    await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
                    await close();
                    assert.deepEqual(await credit(), empty ? [] : ["PSU"]);
                    if (copy) {
                        assert.notEqual(await p.evaluate(() => audit.data.id), meter.id);
                        const after = await p.evaluate(() => store.read());
                        for (const saved of source) assert.deepEqual(after.find((r) => r.id === saved.id), saved);
                    }
                }
            } else {
                assert.match(await p.innerText("dialog"), /file name fits “PSU” but its contents fit “PSU legacy”/);
                await close();
                assert.deepEqual(await credit(), ["PSU legacy", "PSU"]);
            }
            assert.deepEqual(errors, []);
            console.log("PASS · a reused name cannot bypass a sign-off check · " + part);
            return ctx.close();
        }
        await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        assert.match(await p.innerText("dialog"), /file name fits “Meter” but its contents fit “PSU”/);
        await close();
        const saved = await p.evaluate(() => store.read());
        if (batch || rename) assert.deepEqual(saved.find((x) => x.id === "PSU"), before.find((x) => x.id === "PSU"));
        else assert.deepEqual(saved, before);
        assert.deepEqual(await credit(), batch ? ["PSU"] : ["PSU", "Meter"]);
        assert.deepEqual(await p.evaluate(() => audit.data.suites.map((s) => s.key)), ["PSU", rename ? "Load" : "Meter"]);
        for (const cancel of [true, false]) {
            await click("Actions for PSU");
            await inDialog("Load a newer draft or backup");
            await p.setInputFiles("[name=file]", file);
            if (cancel) {
                await inDialog("Cancel");
                assert.deepEqual(await p.evaluate(() => store.read()), saved);
                continue;
            }
            await inDialog("Load");
            if (backup) await inDialog("Load decisions");
            await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
            await close();
        }
        assert.deepEqual(await credit(), batch ? [] : ["Meter"]);
        assert.deepEqual(errors, []);
        console.log("PASS · require a deliberate retry for a misfiled revision · " + part);
        return ctx.close();
    }
    if (["swapsign", "removesign", "renamesign", "auditorsign", "deletesign", "siblingsign", "importtitle"].includes(part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        await p.evaluate(async () => {
            const own = M.project("Template");
            M.apply(own, { type: "add", names: ["Meter", "Supply"], group: "Bench" });
            const legacy = { file: "meter.py", revision: "v3", text: "read()", from: 1 };
            for (const t of own.tests) M.apply(own, { type: "edit", id: t.id, name: t.name, group: "Bench", intent: "Read",
                config: "", depends: [], legacy, target: { ...legacy, file: "Meter.cs" } });
            const pair = [["left", own], ["right", structuredClone(own)]];
            const rack = C.attach(C.create("Rack", "", "", "rack"), new Map(), pair);
            rack.suites.forEach((s, i) => C.renameSuite(s, i ? "Board B" : "Board A", own));
            for (const [id, value] of pair) await store.put(id, 0, M.record(value));
            await saveCollection(rack, [], { version: 0 });
            await openCollection("rack");
            await loadProject("left");
        });
        if (part === "importtitle") {
            await click("Import agent draft");
            assert.equal(await p.textContent('[name=into] option[value=current]'), "This project · Board A");
            await close();
            assert.deepEqual(errors, []);
            console.log("PASS · a renamed suite is identified in the import dialog · " + part);
            return ctx.close();
        }
        const other = await ctx.newPage();
        await other.goto(url);
        await other.waitForFunction(() => projectId === "left");
        await row("Meter");
        await click("Mark reviewed & next");
        await fill("actor", "Lee");
        await other.evaluate(async (part) => {
            if (part === "siblingsign") {
                await loadProject("right");
                await commit({ type: "review", id: 1, actor: "Mel" });
            }
            const next = structuredClone(audit.data);
            if (part === "deletesign") {
                const saved = await storedCollection(next.id);
                return store.save([{ id: saved.id, expected: saved.version, data: null }]);
            }
            if (part === "removesign") next.suites.shift();
            else if (part === "auditorsign") next.auditor = "Other reviewer";
            else if (part === "renamesign") next.name = "Other rack";
            else if (part === "siblingsign") next.suites[1].name = "Spare";
            else [next.suites[0].name, next.suites[1].name] = ["Board B", "Board A"];
            await saveCollection(C.stamp(next, audit.data));
        }, part);
        const before = await p.evaluate(() => store.read());
        await inDialog("Confirm review");
        await p.waitForFunction(() => !busy);
        const sibling = part === "siblingsign";
        if (sibling) await p.locator("dialog").waitFor({ state: "hidden" });
        else {
            assert.deepEqual(await p.evaluate(() => store.read()), before);
            assert.match(await p.innerText(".dialogError"), /Another tab.*Reopen/);
            assert.equal(await p.evaluate(() => project.tests[0].review), null);
            await close();
        }
        if (part === "deletesign") {
            assert.equal(await other.evaluate(async () => M.replay((await store.read("left")).data).tests[0].review), null);
            assert.deepEqual(errors, []);
            console.log("PASS · deletion in another tab stops a decision · " + part);
            return ctx.close();
        }
        await other.evaluate(() => openCollection("rack"));
        const [download] = await Promise.all([other.waitForEvent("download"), (async () => {
            await click("Export", other);
            await click("Download Excel workbook", other);
        })()]);
        const lines = fs.readFileSync(await download.path(), "utf8").match(/<row\b[^>]*>.*?<\/row>/gs);
        const credited = lines.filter((r) => r.includes(">Lee<"));
        assert.equal(credited.length > 0, sibling);
        if (sibling) {
            assert.ok(credited.every((r) => r.includes("Board A")));
            assert.ok(lines.some((r) => r.includes("Spare") && r.includes(">Mel<")));
        }
        assert.deepEqual(errors, []);
        console.log("PASS · check suite identity during a decision in another tab · " + part);
        return ctx.close();
    }
    if (["progress", "skip", "renameprogress", "staleprogress"].includes(part)) {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        await p.evaluate(async (complete) => {
            const data = C.create("Rack", "Mel", "", "rack");
            for (const id of complete ? ["X", "Y"] : ["X", "Y", "Z"]) {
                const own = M.project(id);
                M.apply(own, { type: "import", data: { ...example, project: id, tests: [{ ...example.tests[0], notes: [] }] } });
                if (complete && id === "Y") M.apply(own, { type: "review", id: 1, actor: "Lee" });
                await store.put(id, 0, M.record(own));
                data.suites.push({ id, name: id, key: id, project: id });
            }
            await saveCollection(data, [], { version: 0 });
            await openCollection("rack");
            await loadProject("X");
        }, part !== "skip");
        const other = await ctx.newPage();
        await other.goto(url);
        await other.waitForFunction(() => projectId === "X");
        await other.evaluate(() => loadProject("Y"));
        const sign = (page) => page.evaluate(() => commit({ type: "review", id: 1, actor: "Mel" }, "advance"));
        const reopen = (page) => page.evaluate(() => commit({ type: "reopen", id: 1 }, "list"));
        if (part !== "skip") await reopen(other);
        await sign(p);
        assert.match(await p.innerText(".finished"), /Next is Y/);
        if (part === "renameprogress" || part === "staleprogress") {
            await other.evaluate(() => loadProject("X"));
            await reopen(other);
            await other.evaluate(() => loadProject("Y"));
            await sign(other);
            await p.bringToFront();
            if (part === "staleprogress") {
                await click("Add tests");
                await fill("names", "Outdated");
                await click("Add to checklist");
                await p.locator(".dialogError", { hasText: "Another tab" }).waitFor();
                await close();
                await p.locator("button.row").first().click();
                await back();
                assert.doesNotMatch(await p.innerText("main"), /So is every other suite|Outdated/);
                assert.match(await p.innerText("main"), /reopen|could not check/i);
                assert.deepEqual(await p.evaluate(async () => Promise.all(["X", "Y"].map(async (id) => {
                    const saved = M.replay((await store.read(id)).data);
                    return [saved.tests.length, saved.tests[0].review?.actor ?? null];
                }))), [[1, null], [1, "Mel"]]);
                assert.deepEqual(errors, []);
                console.log("PASS · a failed stale edit cannot combine decisions from different tabs");
                return ctx.close();
            }
            await click("Projects");
            await inDialog("Rename Rack");
            await fill("name", "Renamed");
            await inDialog("Rename");
            await p.waitForFunction(() => !busy);
            await close();
            assert.equal(await p.locator(".finished").count(), 0);
            assert.deepEqual(await p.evaluate(async () => [
                audit.data.name, project.tests[0].review, version === (await store.read("X")).version,
                audit.projects.get("Y").tests[0].review.actor,
            ]), ["Renamed", null, true, "Mel"]);
            assert.deepEqual(errors, []);
            console.log("PASS · renaming an open collection after a decision in another tab");
            return ctx.close();
        }
        await sign(other);
        await p.bringToFront();
        await click("Next suite");
        await p.waitForFunction(() => !busy);
        assert.equal(await p.evaluate(() => projectId), part === "progress" ? "X" : "Z");
        if (part === "progress") {
            assert.match(await p.innerText(".finished"), /So is every other suite/);
            await reopen(p);
            await p.evaluate(() => { store.group = async () => { throw Error("Read failed"); }; });
            await sign(p);
            assert.doesNotMatch(await p.innerText(".finished"), /So is every other suite/);
            assert.match(await p.innerText(".finished"), /could not check/i);
        }
        assert.deepEqual(await other.evaluate(async () => Promise.all(["X", "Y"].map(async (id) =>
            M.replay((await store.read(id)).data).tests[0].review.actor))), ["Mel", "Mel"]);
        assert.deepEqual(errors, []);
        console.log("PASS · suite progress across tabs · " + part);
        return ctx.close();
    }
    if (part === "identity") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        await p.evaluate(async () => {
            const data = C.create("Rack", "Initial", "", "rack");
            for (const id of ["left", "right"]) {
                const own = M.project(id);
                M.apply(own, { type: "add", names: ["By hand"], group: "Own" });
                await store.put(id, 0, M.record(own));
                data.suites.push({ id, name: id, key: null, project: id });
            }
            await saveCollection(data, [], { version: 0 });
            await openCollection("rack");
        });
        const second = await ctx.newPage();
        await second.goto(url);
        await second.waitForSelector(".suites");
        const update = async (index, name, auditor) => {
            await second.evaluate(async ({ index, name, auditor }) => {
                const data = structuredClone(audit.data);
                data.suites[index].name = name;
                data.auditor = auditor;
                await saveCollection(C.stamp(data, audit.data));
                await openCollection("rack");
            }, { index, name, auditor });
            await p.bringToFront();
        };
        await update(0, "Left rack", "Lee");
        await p.locator("[data-action=opensuite]", { hasText: "left" }).click();
        await p.waitForFunction(() => project && !busy);
        assert.deepEqual(await p.evaluate(() => [suiteName(), reviewer]), ["Left rack", "Lee"]);
        assert.equal(await p.innerText("h1"), "Left rack");
        await update(1, "Right rack", "Mel");
        await click("Next suite");
        await p.waitForFunction(() => projectId === "right" && !busy);
        assert.deepEqual(await p.evaluate(() => [suiteName(), reviewer]), ["Right rack", "Mel"]);
        assert.match(await p.innerText(".subject"), /Right rack/);
        assert.equal(await p.innerText("#toast"), "Now reviewing Right rack");
        await action("Record or inspect evidence");
        assert.equal(await p.inputValue("[name=actor]"), "Mel");
        await fill("text", "Document 42");
        await submit("Add reference");
        assert.equal(await p.evaluate(() => project.events.at(-1).cmd.actor), "Mel");
        await p.evaluate(async () => {
            await openCollection("rack");
            auditFilter = "Complete";
            auditTab = "findings";
            await openCollection("rack");
        });
        assert.deepEqual(await p.evaluate(() => [auditFilter, auditTab]), ["Complete", "findings"]);
        await p.evaluate(async () => {
            const data = C.expect(C.create("Other"), ["Meter"]);
            await saveCollection(data, [], { version: 0 });
            await openCollection(data.id);
        });
        assert.equal(await p.inputValue("#suiteFilter"), "");
        assert.match(await p.innerText(".suites"), /Meter/);
        assert.deepEqual(errors, []);
        console.log("PASS · current suite names and auditor across tabs");
        return ctx.close();
    }
    if (part === "cancel") {
        await p.addInitScript(() => {
            indexedDB.open = () => { throw Error("Storage unavailable"); };
        });
        await p.goto(url);
        await p.getByRole("button", { name: "Explore the example" }).click();
        await p.waitForSelector(".row");
        await p.evaluate(() => commit({ type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Unsaved" }));
        const state = () => p.evaluate(() => [projectId, dirty, M.record(project)]);
        const before = await state();
        assert.equal(before[1], true);
        for (const accept of [false, true]) {
            await click("Import agent draft");
            await p.selectOption("[name=into]", "new");
            await p.setInputFiles("[name=file]", pack(example));
            let message;
            p.once("dialog", async (d) => {
                message = d.message();
                await (accept ? d.accept() : d.dismiss());
            });
            await click("Import draft");
            await p.waitForFunction(() => !busy);
            assert.match(message, /discard changes/);
            assert.equal((await p.textContent("#toast")) === "Opened as a new project", accept);
            if (accept) assert.notEqual((await state())[0], before[0]);
            else {
                assert.deepEqual(await state(), before);
                await close();
            }
        }
        assert.deepEqual(errors, []);
        console.log("PASS · opening a draft with unsaved edits respects cancellation");
        return ctx.close();
    }
    if (part === "paired") {
        await p.goto(url);
        await p.locator("[data-action=newcollection]").click();
        await fill("name", "Paired reviews");
        await submit("Create collection");
        const pair = async (ids, mode = "new") => {
            const [rack, revisions] = await p.evaluate(({ ids, example, mode }) => {
                const rack = C.record(C.create("Reviews"), new Map());
                const revisions = C.record(C.create("Drafts"), new Map());
                revisions.drafts = {};
                for (const id of ids) {
                    const name = id === "same" ? id : "Suite " + id;
                    const old = { ...example, project: id };
                    old.tests[0].configuration = "Earlier";
                    const current = structuredClone(old);
                    current.tests[0].configuration = "Current";
                    let project = M.project(name);
                    if (mode !== "new") {
                        const suite = audit.data.suites.find((s) => s.id === id);
                        project = structuredClone(audit.projects.get(suite.project));
                        if (mode === "finding")
                            M.apply(project, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Follow up" });
                    } else {
                        for (const data of [old, current]) M.apply(project, { type: "import", data });
                        const questions = project.tests[0].questions;
                        while (questions.some((q) => !q.answer))
                            M.apply(project, { type: "resolve", id: 1, index: questions.findIndex((q) => !q.answer),
                                actor: "Mel", answer: "CR-1" });
                        M.apply(project, { type: "review", id: 1, actor: "Mel" });
                    }
                    rack.suites.push({ id, name, project: M.record(project) });
                    if (mode === "revised") current.tests[0].configuration = "Revised";
                    revisions.drafts[name + ".json"] = mode === "repeat" || mode === "revised" ? current : old;
                }
                return [rack, revisions];
            }, { ids, example, mode });
            await p.getByRole("button", { name: "Import files", exact: true }).first().click();
            await p.setInputFiles("[name=file]", [{ ...pack(rack), name: "rack.json" },
                { ...pack(revisions), name: "revisions.json" }]);
            const folder = fs.mkdtempSync(path.join(output, "paired-"));
            try {
                const plan = { format: "procedure-review/1", project: ids[0], tests: [{ excerpts: [{}] }] };
                fs.writeFileSync(path.join(folder, "source.plan.json"), JSON.stringify(plan));
                await p.setInputFiles("[name=folder]", folder);
                await inDialog("Import");
                await inDialog("Load decisions");
                await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
            } finally {
                fs.rmSync(folder, { recursive: true, force: true });
            }
            const text = await p.innerText("dialog");
            assert.ok(text.includes("Draft from revisions.json · “" + ids[0] + "”"), text);
            const offered = mode === "new" || mode === "finding";
            assert.doesNotMatch(text, /source\.plan\.json/);
            assert.match(text, /1 other file ignored/);
            assert.equal(await p.locator("dialog .card [data-action=usedrafts]").count(), offered ? ids.length : 0);
        };
        const approved = () => p.evaluate(() => {
            const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
            const tests = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
            return tests.filter((row) => row.includes("Mel")).map((row) => row[0]);
        });
        await pair(["single"]);
        assert.deepEqual(await approved(), ["Suite single"]);
        await inDialog("Use the file’s draft");
        await p.locator("dialog", { hasText: "1 review reopened" }).waitFor();
        await close();
        await pair(["left", "right"]);
        await inDialog("Use all 2 drafts from the file");
        await p.locator("dialog", { hasText: "2 updated · 0 unchanged" }).waitFor();
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await approved(), []);
        assert.deepEqual(await p.evaluate(() => audit.data.suites.map((s) =>
            audit.projects.get(s.project).tests[0].config)), ["Earlier", "Earlier", "Earlier"]);
        await pair(["choose", "same"]);
        await p.locator("dialog .card", { hasText: "Suite choose" }).locator("[data-action=usedrafts]").click();
        await p.locator("dialog", { hasText: "1 review reopened" }).waitFor();
        const kept = p.locator("dialog .card", { hasText: "same" });
        assert.match(await kept.innerText(), /Draft from revisions\.json/);
        await kept.locator("[data-action=usedrafts]").click();
        await p.locator("dialog", { hasText: "1 review reopened" }).waitFor();
        assert.match(await p.innerText("dialog"), /Draft from revisions\.json/);
        await close();
        await pair(["amended"]);
        await close();
        await pair(["amended"], "revised");
        assert.match(await p.innerText("dialog"), /1 review reopened/);
        assert.deepEqual(await approved(), []);
        await close();
        await pair(["shared"]);
        await close();
        await pair(["shared"], "repeat");
        assert.match(await p.innerText("dialog"), /1 unchanged/);
        assert.deepEqual(await approved(), ["Suite shared"]);
        await close();
        await pair(["shared"], "finding");
        assert.match(await p.innerText("dialog"), /1 updated/);
        const other = await ctx.newPage();
        await other.goto(url);
        await other.waitForSelector(".suites");
        await other.evaluate(async () => {
            await loadProject(audit.data.suites.find((s) => s.id === "shared").project);
            await commit({ type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Concurrent" });
            await openCollection(audit.data.id);
        });
        const after = await p.evaluate(async () => JSON.stringify(await store.read()));
        await p.bringToFront();
        await inDialog("Use the file’s draft");
        await p.locator(".dialogError", { hasText: "Another tab" }).waitFor();
        assert.equal(await p.evaluate(async () => JSON.stringify(await store.read())), after);
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await approved(), ["Suite shared"]);
        assert.deepEqual(errors, []);
        console.log("PASS · paired draft choices, workbook, reload and stale-tab protection");
        return ctx.close();
    }
    if (part === "drafts" || part === "twindrafts") {
        // A collection file that would take suites back to a draft they held before.
        const names = ["one", "two"];
        const rack = (load, name = "Rack +5") =>
            pack({
                ...{ format: "hardwaretest-review-collection/1", level: 1, id: "Rack-5", edited: new Date(0).toISOString() },
                ...{ name, auditor: "", summary: "" },
                suites: names.map((id) => {
                    const data = structuredClone(example);
                    data.project = id;
                    data.tests[0].configuration = load;
                    return { id, name: part === "twindrafts" ? "Meter" : "Suite " + id, draft: data };
                }),
            });
        const open = async (file, update = true) => {
            if (update) await click("Projects");
            await p.locator(update ? "dialog [data-action=openfile]" : "[data-action=openfile]").click();
            await p.setInputFiles("[name=file]", file);
            await inDialog("Open");
            if (update) await inDialog("Continue");
            await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        };
        const configs = () => p.evaluate(() => audit.data.suites.map((s) => audit.projects.get(s.project).tests[0].config));
        await p.goto(url);
        await p.waitForSelector("button.choice");
        await open(rack("v2"), false);
        await close();
        await open(rack("v1"));
        assert.match(await p.innerText("dialog"), /2 updated/);
        await close();
        await open(rack("v2"));
        assert.match(await p.innerText("dialog"), /0 updated · 2 unchanged[^]*held the file’s draft before and has a different one now/);
        assert.deepEqual(await configs(), ["v1", "v1"]);
        if (part === "drafts") await shot("drafts-offered");
        await p.locator("dialog .card", { hasText: "two" }).locator("[data-action=usedrafts]").click();
        await p.locator("dialog", { hasText: "1 updated · 0 unchanged" }).waitFor();
        assert.ok(await p.evaluate(() => dialog.contains(document.activeElement)));
        assert.deepEqual(await configs(), ["v1", "v2"]);
        for (const id of names) assert.ok((await p.innerText("dialog")).includes("From “" + id + "” · review.json"));
        // The other suite's draft is still on offer.
        assert.equal(await p.locator("dialog [data-action=usedrafts]").count(), 1);
        if (part === "twindrafts") {
            const pending = await p.locator("dialog .card").filter({ has: p.locator("[data-action=usedrafts]") }).innerText();
            assert.ok(pending.includes("Meter · row 1 [one]"), pending);
        }
        await p.locator("dialog .card", { hasText: "one" }).locator("[data-action=usedrafts]").click();
        await p.waitForFunction(() => !dialog.querySelector("[data-action=usedrafts]"));
        assert.deepEqual(await configs(), ["v2", "v2"]);
        if (part === "twindrafts") {
            assert.deepEqual(errors, []);
            console.log("PASS · retained drafts identify the remaining suite and row");
            return ctx.close();
        }
        await close();
        await open(rack("v1"));
        await inDialog("Use all 2 drafts from the file");
        await p.locator("dialog", { hasText: "2 updated · 0 unchanged" }).waitFor();
        await close();
        await open(rack("v2"));
        await p.locator("dialog .card", { hasText: "two" }).locator("[data-action=usedrafts]").click();
        await p.locator("dialog", { hasText: "1 updated · 0 unchanged" }).waitFor();
        await close();
        await open(rack("v1"));
        await p.locator("dialog [data-action=usedrafts]").click();
        await p.locator("dialog", { hasText: "1 updated · 0 unchanged" }).waitFor();
        await close();
        await open(rack("v2"));
        await inDialog("Use all 2 drafts from the file");
        await p.locator("dialog", { hasText: "2 updated · 0 unchanged" }).waitFor();
        assert.deepEqual(await configs(), ["v2", "v2"]);
        await close();
        // Two names can make the same ID. Say so before one audit joins the other.
        await click("Projects");
        await inDialog("Open a file");
        await p.setInputFiles("[name=file]", rack("v2", "Rack -5"));
        await inDialog("Open");
        await p.locator("dialog", { hasText: "The file holds Rack -5" }).waitFor();
        assert.match(await p.innerText("dialog"), /same ID as Rack \+5/);
        await close();
        // A newer description alone can also make the collection too large to open again.
        const stored = () => p.evaluate(async () => JSON.stringify(await store.read("collection:Rack-5")));
        const small = await stored();
        await p.evaluate(() => {
            window.fits = C.fits;
            const limit = C.size(audit.data, audit.projects) + 100;
            C.fits = (col, projects, outcome) => window.fits(col, projects, outcome, limit);
        });
        const longer = JSON.parse(rack("v2").buffer);
        Object.assign(longer, { summary: "x".repeat(200), edited: "2099-01-01T00:00:00.000Z" });
        await click("Projects");
        await inDialog("Open a file");
        await p.setInputFiles("[name=file]", pack(longer));
        await inDialog("Open");
        await inDialog("Continue");
        await p.locator(".dialogError", { hasText: "Nothing was loaded." }).waitFor();
        await close();
        await click("Notes and details");
        await fill("summary", "x".repeat(200));
        await inDialog("Save");
        await p.locator(".dialogError", { hasText: "Nothing was saved." }).waitFor();
        await close();
        // A transient failure to read the members cannot waive the
        // export-size limit. Retry the same rename after storage recovers.
        await p.evaluate(() => renameCollection("Rack-5"));
        await fill("name", "n".repeat(150));
        await p.evaluate(() => {
            const group = store.group;
            store.group = async () => {
                store.group = group;
                throw new DOMException("Collection read interrupted", "AbortError");
            };
        });
        await inDialog("Rename");
        await p.waitForFunction(() => !busy);
        assert.equal(await stored(), small);
        assert.match(await p.innerText(".dialogError"), /Collection read interrupted/);
        await inDialog("Rename");
        await p.locator(".dialogError", { hasText: "Nothing was renamed." }).waitFor();
        assert.equal(await stored(), small);
        await close();
        console.log("PASS · a failed collection read cannot bypass the rename size check");
        for (const rename of ["suiteAction('suiterename', 0)", "renameCollection('Rack-5')"]) {
            await p.evaluate(rename);
            await fill("name", "n".repeat(150));
            await inDialog("Rename");
            await p.locator(".dialogError", { hasText: "Nothing was renamed." }).waitFor();
            await close();
        }
        assert.equal(await stored(), small);
        await p.evaluate(() => C.fits(audit.data, audit.projects, ""));
        await p.evaluate(() => (C.fits = window.fits));
        // Only a longer name can make the file too big, so only that one reads every suite first.
        const { name } = await p.evaluate(() => audit.data);
        const reads = async (to) => {
            await p.evaluate(() => {
                const group = store.group;
                window.reads = 0;
                window.ungroup = () => (store.group = group);
                store.group = (key) => (window.reads++, group(key));
            });
            await p.evaluate("renameCollection('Rack-5')");
            await fill("name", to);
            await inDialog("Rename");
            await p.locator("h1", { hasText: to }).waitFor();
            await p.evaluate(() => ungroup());
            return p.evaluate(() => window.reads);
        };
        assert.equal(await reads(name + "9"), 2);
        assert.equal(await reads(name + "8"), 1);
        // The name somebody signs with stays while they go from suite to suite.
        const named = async (suite) => {
            await p.locator("[data-action=opensuite]", { hasText: suite }).first().click();
            await p.locator("h1", { hasText: suite }).waitFor();
            return p.evaluate(() => reviewer);
        };
        assert.equal(await named("one"), "");
        await p.evaluate(() => (reviewer = "Lee"));
        await p.evaluate(() => openCollection("Rack-5"));
        assert.equal(await named("two"), "Lee");
        // Another tab can remove the original suite while the import report
        // offers its older draft. The report cannot reassign it by name.
        await p.evaluate(async () => {
            await openCollection("Rack-5");
            const next = C.expect(audit.data, ["12V"]);
            next.suites[0].name = "5V / 12V";
            await saveCollection(next);
            await openCollection(next.id);
        });
        await open(rack("v1"));
        const remove = await ctx.newPage();
        await remove.goto(url);
        await remove.waitForSelector(".suites");
        await remove.evaluate(async () => {
            const next = structuredClone(audit.data);
            next.suites.shift();
            await saveCollection(next);
        });
        const afterRemoval = await stored();
        await p.bringToFront();
        await p.locator("dialog .card", { hasText: "5V / 12V" }).locator("[data-action=usedrafts]").click();
        await p.locator(".dialogError", { hasText: "Another tab" }).waitFor();
        assert.equal(await stored(), afterRemoval);
        assert.deepEqual(errors, []);
        return ctx.close();
    }
    const exported = async (page, kind) => {
        // The browser slows down a page that is not in front.
        await page.bringToFront();
        await click("Export", page);
        const [file] = await Promise.all([page.waitForEvent("download"), click(kind, page)]);
        return [file.suggestedFilename(), fs.readFileSync(await file.path(), "utf8")];
    };
    if (part === "startread") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const saved = await p.evaluate(async () => {
            await store.put("prior", 0, M.record(M.project("Prior review")));
            return store.read();
        });
        await p.addInitScript(() => {
            if (sessionStorage.getItem("interrupted")) return;
            sessionStorage.setItem("interrupted", "yes");
            IDBObjectStore.prototype.count = () => { throw new DOMException("Read interrupted", "AbortError"); };
        });
        await p.reload();
        await p.waitForSelector("#notice");
        assert.equal(await p.locator("button.choice").count(), 4);
        assert.match(await p.innerText("#notice"), /Export.*Reload/);
        await p.locator("[data-action=openfile]").click();
        await p.setInputFiles("[name=file]", pack(example));
        await inDialog("Open");
        await p.waitForSelector(".row");
        assert.match(await p.innerText("main"), /File mode/);
        const backup = JSON.parse(await download("Download project backup · JSON"));
        assert.equal(backup.events[0].cmd.data.project, example.project);
        assert.deepEqual(await p.evaluate(() => store.read()), saved);
        await p.reload();
        await click("Open saved work (1)");
        await p.locator("dialog .saved", { hasText: "Prior review" }).waitFor();
        assert.deepEqual(await p.evaluate(() => store.read()), saved);
        assert.deepEqual(errors, []);
        console.log("PASS · a failed count after storage opens still allows draft recovery and export");
        return ctx.close();
    }
    if (part === "deleteread") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        await p.evaluate(async () => {
            for (const id of ["open", "closed", "unused"]) await store.put(id, 0, M.record(M.project(id)));
            await saveCollection(C.create("Rack"), [], { version: 0 });
            await loadProject("open");
        });
        for (const [name, submit] of [["closed", "Delete project"], ["unused", "Delete"], ["Rack", "Delete collection"]]) {
            await click("Projects");
            if (name === "unused") {
                await inDialog("Clean up");
                await p.locator('dialog input[value="unused"]').check();
                await inDialog("Delete selected");
            } else await inDialog("Delete " + name);
            await p.locator("dialog").getByRole("button", { name: submit, exact: true }).waitFor();
            await p.evaluate(() => {
                const save = store.save, read = store.read;
                window.writes = 0;
                store.save = async (...args) => {
                    window.writes++;
                    await save(...args);
                    store.read = async () => {
                        store.read = read;
                        throw new DOMException("List read interrupted", "AbortError");
                    };
                };
                window.restoreSave = () => { store.save = save; };
            });
            await inDialog(submit);
            await p.waitForFunction(() => !busy);
            assert.match(await p.innerText("dialog"), /deleted.*List read interrupted/is);
            assert.ok(!(await p.evaluate(() => store.read())).some((x) => x.data.name === name));
            await inDialog("Refresh Projects");
            await p.locator("dialog .saved", { hasText: "open" }).waitFor();
            assert.equal(await p.evaluate(() => { window.restoreSave(); return window.writes; }), 1);
            await close();
            assert.equal(await p.innerText("h1"), "open");
        }
        await click("Projects");
        await inDialog("Delete open");
        await inDialog("Delete project");
        await p.waitForSelector("button.choice");
        assert.equal((await p.evaluate(() => store.read())).length, 0);
        assert.deepEqual(errors, []);
        console.log("PASS · retry only the project list after deletion, cleanup and collection removal");
        return ctx.close();
    }
    if (part === "projectrename") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        await p.evaluate(async () => {
            for (const id of ["open", "closed"]) await store.put(id, 0, M.record(M.project(id)));
            await loadProject("open");
        });
        for (const id of ["open", "closed"]) {
            const before = await p.evaluate(async (id) => (await store.read(id)).version, id);
            await click("Projects");
            await inDialog("Rename " + id);
            await fill("name", "Updated " + id);
            await p.evaluate(() => {
                const read = store.read;
                store.read = async () => {
                    store.read = read;
                    throw new DOMException("Project read interrupted", "AbortError");
                };
            });
            await inDialog("Rename");
            await p.waitForFunction(() => !busy);
            assert.match(await p.innerText("dialog"), /Saved “Updated .*Project read interrupted/);
            const saved = await p.evaluate(() => store.read());
            assert.equal(saved.find((x) => x.id === id).version, before + 1);
            await inDialog("Refresh Projects");
            await p.locator("dialog .saved", { hasText: "Updated " + id }).waitFor();
            assert.deepEqual(await p.evaluate(() => store.read()), saved);
            await close();
            assert.equal(await p.innerText("h1"), "Updated open");
        }
        assert.deepEqual(errors, []);
        console.log("PASS · retry an open or closed project rename without a second save");
        return ctx.close();
    }
    if (part === "renameread") {
        await p.goto(url);
        await p.locator("[data-action=newcollection]").click();
        await fill("name", "Original rack");
        await submit("Create collection");
        await click("Collection actions");
        await inDialog("Rename collection");
        await fill("name", "Rack");
        await p.evaluate(() => {
            const group = store.group;
            store.group = async () => {
                store.group = group;
                throw new DOMException("Rename read interrupted", "AbortError");
            };
        });
        await inDialog("Rename");
        await p.waitForFunction(() => !busy);
        assert.match(await p.innerText("dialog"), /Saved “Rack”.*Rename read interrupted/);
        const saved = await p.evaluate(() => store.collections());
        await submit("Open saved collection");
        assert.equal(await p.innerText("h1"), "Rack");
        assert.deepEqual(await p.evaluate(() => store.collections()), saved);
        assert.deepEqual(errors, []);
        console.log("PASS · a committed rename retries only the read");
        return ctx.close();
    }
    if (part === "createread") {
        await p.goto(url);
        await p.locator("[data-action=newcollection]").click();
        await fill("name", "Saved rack");
        await fill("names", "Meter");
        await p.evaluate(() => {
            const group = store.group;
            store.group = async () => {
                store.group = group;
                throw new DOMException("Collection read interrupted", "AbortError");
            };
        });
        await click("Create collection");
        await p.waitForFunction(() => !busy);
        assert.match(await p.innerText("dialog"), /Saved “Saved rack”.*Collection read interrupted/);
        const committed = await p.evaluate(() => store.collections());
        assert.equal(committed.length, 1);
        await submit("Open saved collection");
        assert.equal(await p.innerText("h1"), "Saved rack");
        assert.match(await p.innerText(".suites"), /Meter/);
        assert.deepEqual(await p.evaluate(() => store.collections()), committed);
        assert.deepEqual(errors, []);
        console.log("PASS · recovering a newly saved collection retries the read without creating another collection");
        return ctx.close();
    }
    if (part === "switchread") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        await p.evaluate(async (data) => {
            const own = M.project("Original");
            M.apply(own, { type: "import", data });
            await store.put("own", 0, M.record(own));
            await store.put("broken", 0, { ...M.record(M.project("Broken")), events: [{}] });
            await store.put("future", 0, { ...M.record(M.project("Future")), level: M.level + 1 });
            const rack = C.create("Rack", "A. Auditor", "Scope of rack", "rack");
            rack.suites.push({ id: "s", name: "Listed name", key: data.project, project: "own" });
            await saveCollection(rack, [], { version: 0 });
        }, { ...example, project: "supply" });
        for (const suite of [true, false]) {
            await p.evaluate(async (suite) => {
                await openCollection("rack");
                if (suite) await loadProject("own");
            }, suite);
            for (const [name, message] of [["Broken", "Missing review timestamp"], ["Future", `This needs version ${await p.evaluate(() => M.level + 1)}`]]) {
                await click("Projects");
                await p.locator("dialog .saved .item", { hasText: name }).click();
                await p.locator(".dialogError", { hasText: message }).waitFor();
                await close();
                const [file, book] = await exported(p, "Download Excel workbook");
                assert.equal(file, suite ? "Listed_name.review.xlsx" : "Rack.review.xlsx");
                assert.match(book, /A\. Auditor/);
                assert.match(book, /Scope of rack/);
                assert.equal(await p.evaluate(() => store.recall("collection")), "rack");
                if (suite) await assert.rejects(
                    p.evaluate((data) => commit({ type: "import", data }, "list"), { ...example, project: "meter" }),
                    /project ID meter but the suite uses supply/,
                );
                await p.reload();
                await p.waitForSelector(suite ? ".row" : ".suites");
                assert.deepEqual(await p.evaluate(() => [audit.data.id, projectId ?? null]), ["rack", suite ? "own" : null]);
            }
        }
        assert.deepEqual(errors, []);
        console.log("PASS · failed project switch preserves the overview, workbook metadata and suite ID checks");
        return ctx.close();
    }
    if (part === "importread") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const incoming = await p.evaluate(async () => {
            const a = C.expect(C.create("Rack A", "", "", "a"), ["Supply"]);
            await saveCollection(a, [], { version: 0 });
            await openCollection("a");
            return C.record(C.expect(C.create("Rack B", "", "", "b"), ["Meter"]), new Map());
        });
        let savedVersion;
        for (const existing of [false, true]) {
            await click("Projects");
            await inDialog("Open a file");
            await p.setInputFiles("[name=file]", pack(incoming));
            await p.evaluate((existing) => {
                const group = store.group;
                let skip = existing;
                store.group = async (id) => {
                    if (skip || id !== recordId("b")) {
                        skip = false;
                        return group(id);
                    }
                    store.group = group;
                    throw new DOMException("Collection read interrupted", "AbortError");
                };
            }, existing);
            await inDialog("Open");
            if (existing) await inDialog("Continue");
            await p.waitForFunction(() => !busy);
            const message = await p.innerText("dialog");
            assert.match(message, /Collection read interrupted/);
            await close();
            assert.equal(await p.innerText("h1"), "Rack A");
            const data = JSON.parse(await download("Download collection file · JSON"));
            assert.equal(data.id, "a");
            assert.equal(await exported(p, "Download Excel workbook").then(([name]) => name), "Rack_A.review.xlsx");
            savedVersion ??= await p.evaluate(async () => (await store.read(recordId("b"))).version);
            assert.deepEqual(await p.evaluate(async () => [audit.data.id, (await store.read(recordId("b"))).version]), ["a", savedVersion]);
            if (!existing) assert.match(message, /saved.*Rack B/i);
        }
        await click("Import files");
        await p.setInputFiles("[name=file]", pack({ ...example, project: "supply" }));
        await inDialog("Import");
        await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        await close();
        await p.reload();
        await p.waitForSelector(".suites");
        assert.deepEqual(await p.evaluate(async () =>
            [audit.data.id, audit.data.suites[0].key, (await store.read(recordId("b"))).version]), ["a", "supply", savedVersion]);
        // Opening the just-saved collection must retry only the read.
        await click("Projects");
        await inDialog("Open a file");
        await p.setInputFiles("[name=file]", pack({ ...incoming, id: "c", name: "Rack C" }));
        await p.evaluate(() => {
            const group = store.group;
            store.group = async () => {
                store.group = group;
                throw new DOMException("Collection read interrupted", "AbortError");
            };
        });
        await inDialog("Open");
        await p.locator("#dialogTitle", { hasText: "Import saved" }).waitFor();
        const committed = await p.evaluate(() => store.read());
        await inDialog("Open saved collection");
        await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        await close();
        assert.equal(await p.innerText("h1"), "Rack C");
        assert.deepEqual(await p.evaluate(() => store.read()), committed);
        assert.deepEqual(errors, []);
        console.log("PASS · failed import refresh leaves exports and subsequent changes on the visible collection");
        return ctx.close();
    }
    if (part === "firstsave") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const previous = await p.evaluate(async () => {
            await store.put("prior", 0, M.record(M.project("Prior review")));
            await welcome();
            store.put = async () => { throw Error("Storage full"); };
            return store.read();
        });
        assert.ok(previous.length);
        await p.getByRole("button", { name: "Explore the example" }).click();
        await p.waitForSelector(".row");
        assert.match(await p.innerText("#notice"), /Local save failed.*Export.*Reload.*previously saved projects.*Storage full/);
        assert.deepEqual(await p.evaluate(() => store.read()), previous);
        await p.reload();
        await p.waitForSelector("button.choice");
        assert.deepEqual(await p.evaluate(() => store.read()), previous);
        await click("Open saved work (1)");
        await p.locator("dialog .saved", { hasText: "Prior review" }).waitFor();
        assert.deepEqual(errors, []);
        console.log("PASS · saved projects are available after reloading following a failed first save");
        return ctx.close();
    }
    if (part === "storage") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        await p.evaluate(async () => {
            const manual = M.project("Manual");
            M.apply(manual, { type: "add", names: ["By hand"], group: "Own" });
            M.apply(manual, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Still saved" });
            await store.put("manual", 0, M.record(manual));
            const data = C.expect(C.create("Tabs", "", "", "tabs"), ["Manual"]);
            data.suites[0].project = "manual";
            await saveCollection(data, [], { version: 0 });
            await openCollection("tabs");
        });
        await p.locator(".suites button", { hasText: "Manual" }).first().click();
        await p.waitForSelector(".row");
        // Clearing the site data takes the storage away from pages that are open. Each can
        // still export what it shows.
        const overview = await ctx.newPage();
        await overview.goto(url);
        // It first opens the last project by itself.
        await overview.waitForSelector(".row");
        await overview.evaluate(() => openCollection("tabs"));
        const browserData = await ctx.newCDPSession(p);
        await browserData.send("Storage.clearDataForOrigin", { origin: new URL(url).origin, storageTypes: "indexeddb" });
        for (const [page, files] of [
            [p, [["Download project backup · JSON", ".project.json"], ["Download full checklist handoff · Text", ".handoff.txt"], ["Download Excel workbook", ".review.xlsx"]]],
            [overview, [["Download collection file · JSON", ".collection.json"], ["Download Excel workbook", ".review.xlsx"]]],
        ]) {
            await assert.rejects(page.evaluate(() => store.read("manual")), /transaction/);
            for (const [kind, ending] of files) {
                const [name, text] = await exported(page, kind);
                assert.ok(name.endsWith(ending), name);
                if (!ending.endsWith("xlsx")) assert.match(text, /Still saved/);
                await page.locator("#notice,#toast", { hasText: "Browser storage cannot be read" }).first().waitFor();
            }
        }
        assert.deepEqual(errors, []);
        return ctx.close();
    }
    if (part === "tabs") {
        // A draft imported while a manual suite is open belongs to that suite.
        const draft = (id, change = () => {}) => {
            const data = structuredClone(example);
            data.project = id;
            change(data);
            return { ...pack(data), name: id + ".json" };
        };
        const into = async (chosen) => {
            await click("Import agent draft");
            await p.selectOption("[name=into]", "current");
            await p.setInputFiles("[name=file]", chosen);
            await click("Import draft");
        };
        await p.goto(url);
        await p.waitForSelector("button.choice");
        await p.evaluate(async () => {
            const manual = M.project("Manual");
            M.apply(manual, { type: "add", names: ["By hand"], group: "Own" });
            await store.put("manual", 0, M.record(manual));
            const data = C.expect(C.create("Tabs", "", "", "tabs"), ["Manual"]);
            data.suites[0].project = "manual";
            await saveCollection(data, [], { version: 0 });
            await openCollection("tabs");
        });
        const load = async (chosen) => {
            await click("Import files");
            await p.setInputFiles("[name=file]", chosen);
            await inDialog("Import");
            await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
            const text = await p.innerText("dialog");
            await close();
            return text;
        };
        await load(draft("signals"));
        await p.locator(".suites button", { hasText: "Manual" }).first().click();
        await into(draft("signals"));
        await p.locator(".dialogError", { hasText: "“signals” already uses the project ID signals" }).waitFor();
        await close();
        await into(draft("psu"));
        await p.locator("dialog").waitFor({ state: "hidden" });
        // Two tabs can each load a draft with the same project ID. Only the first is kept.
        const second = await ctx.newPage();
        await second.goto(url);
        // The page has to finish starting, or it would replace what is opened here.
        await second.waitForSelector("h1");
        await second.evaluate(async () => {
            const own = M.project("Second");
            M.apply(own, { type: "add", names: ["By hand"], group: "Own" });
            await store.put("second", 0, M.record(own));
            const data = C.create("Two tabs", "", "", "two");
            data.suites.push({ id: "s", name: "Second", key: null, project: "second" });
            await saveCollection(data, [], { version: 0 });
            await openCollection("two");
            await loadProject("second");
        });
        await p.evaluate(() => openCollection("two"));
        const importFor = (page, id, into) =>
            page.evaluate(
                async ({ data, into }) => {
                    try {
                        if (into) await commit({ type: "import", data }, "list");
                        else await load(audit, { inputs: [{ file: "x.json", kind: "draft", data }], problems: [] }, null);
                        return "saved";
                    } catch (err) {
                        return err.message;
                    }
                },
                { data: { ...structuredClone(example), project: id }, into },
            );
        assert.equal(await importFor(p, "first-id", false), "saved");
        assert.match(await importFor(second, "first-id", true), /already uses the project ID first-id/);
        await p.evaluate(() => openCollection("two"));
        assert.equal(await importFor(second, "second-id", true), "saved");
        assert.match(await importFor(p, "second-id", false), /Another tab/);
        assert.deepEqual(
            await p.evaluate(async () => (await readCollection("two")).data.suites.map((s) => s.key)),
            ["second-id", "first-id"],
        );
        // A project that is open on its own cannot take an ID after it joined a collection.
        await second.evaluate(async () => {
            const own = M.project("Alone");
            M.apply(own, { type: "add", names: ["By hand"], group: "Own" });
            await store.put("alone", 0, M.record(own));
        });
        const alone = await ctx.newPage();
        await alone.goto(url);
        await alone.waitForSelector("h1");
        await alone.evaluate(async () => {
            leaveCollection();
            await loadProject("alone");
        });
        await p.evaluate(() => openCollection("two"));
        await click("Add suites");
        await p.locator("dialog summary").click();
        await p.check('[name=project][value="alone"]');
        await inDialog("Add suites");
        await p.locator("dialog").waitFor({ state: "hidden" });
        assert.match(await importFor(alone, "first-id", true), /Another tab/);
        await alone.close();
        // The tab that saved can go on working without opening the collection again.
        assert.ok(await second.evaluate(async () => (await upToDate(), audit.version === (await store.read(recordId("two"))).version)));
        // A menu drawn before a project joined a collection opens it inside that collection,
        // also when it is the one that is open here.
        for (const here of [true, false]) {
            await second.evaluate(async (here) => {
                const own = M.project("Late");
                M.apply(own, { type: "add", names: ["By hand"], group: "Own" });
                await store.put("late", 0, M.record(own));
                if (here) await openCollection("two");
                else leaveCollection();
                await projectMenu();
            }, here);
            await p.evaluate(async () => {
                await openCollection("two");
                const x = await store.read("late");
                const data = C.attach(audit.data, audit.projects, [["late", M.replay(x.data)]]);
                await saveCollection(data, [{ id: "late", expected: x.version, data: x.data }]);
            });
            await second.locator("dialog button", { hasText: "Late ·" }).click();
            await second.locator("dialog").waitFor({ state: "hidden" });
            await second.waitForSelector("h1:has-text('Late')");
            assert.equal(await second.evaluate(() => audit?.data.id), "two");
            assert.match(await importFor(second, "first-id", true), /already uses the project ID first-id/);
            if (!here) continue;
            await p.evaluate(async () => {
                await openCollection("two");
                const x = await store.read("late");
                const data = structuredClone(audit.data);
                data.suites = data.suites.filter((s) => s.project !== "late");
                await saveCollection(data, [{ id: "late", expected: x.version, data: null }]);
            });
        }
        // An overview that still lists a project another tab moved opens it where it is now.
        await second.evaluate(async () => {
            const own = M.project("Moved");
            M.apply(own, { type: "add", names: ["By hand"], group: "Own" });
            const data = C.create("From", "", "", "from");
            data.suites.push({ id: "m", name: "Moved", key: null, project: "moved" });
            await store.put("moved", 0, M.record(own));
            await saveCollection(data, [], { version: 0 });
            await openCollection("from");
        });
        await p.evaluate(async (data) => {
            const from = await store.read(recordId("from"));
            await store.save([{ id: from.id, expected: from.version, data: { ...from.data, suites: [] }, kind: "collection" }]);
            await saveCollection(C.create("To", "", "", "to"), [], { version: 0 });
            await openCollection("to");
            await load(audit, { inputs: [{ file: "x.json", kind: "draft", data }], problems: [] }, null);
            const x = await store.read("moved");
            const next = C.attach(audit.data, audit.projects, [["moved", M.replay(x.data)]]);
            await saveCollection(next, [{ id: "moved", expected: x.version, data: x.data }]);
        }, { ...structuredClone(example), project: "moved-id" });
        await second.evaluate(() => loadProject("moved"));
        assert.equal(await second.evaluate(() => audit?.data.id), "to");
        assert.match(await importFor(second, "moved-id", true), /already uses the project ID moved-id/);
        // Two tabs each load code that fits on its own. Together it would not.
        const sizes = await second.evaluate(async () => {
            await loadProject("second");
            return C.size(audit.data, audit.projects);
        });
        for (const page of [p, second])
            await page.evaluate((limit) => {
                window.fits = C.fits;
                C.fits = (col, projects, outcome) => window.fits(col, projects, outcome, limit);
            }, sizes + 9000);
        const code = (page, id) =>
            page.evaluate(async (id) => {
                try {
                    await commit({ type: "add", names: ["Large " + id], group: "Own" });
                    const row = project.tests.at(-1).id;
                    const text = "x = 1\n".repeat(1000);
                    const { name, group, intent, depends } = M.get(project, row);
                    const empty = { file: "", revision: "", from: 1, text: "" };
                    await commit({ type: "edit", id: row, actor: "Mel", name, group, intent, depends, config: "",
                        legacy: { file: "old.py", revision: "r1", from: 1, text }, target: empty });
                    return "saved";
                } catch (err) {
                    return err.message;
                }
            }, id);
        await p.evaluate(async () => {
            await openCollection("two");
            await loadProject("late");
        });
        assert.equal(await code(p, "late"), "saved");
        assert.match(await code(second, "second"), /Nothing was changed/);
        // An earlier rewrite is code too.
        await p.evaluate(async () => {
            const row = project.tests.at(-1);
            const text = "y = 2\n".repeat(1500);
            window.older = await commit({ type: "older", id: row.id, file: "older.py", revision: "r0", from: 1, text, actor: "Mel" })
                .then(() => "saved", (err) => err.message);
        });
        assert.match(await p.evaluate(() => window.older), /Nothing was changed/);
        // So are tests that somebody lists by hand.
        const unlisted = await p.evaluate(async () => (await store.read(projectId)).version);
        const byHand = await p.evaluate(() =>
            commit({ type: "add", names: Array.from({ length: 90 }, (_, i) => i + " " + "n".repeat(150)), group: "Own" })
                .then(() => "saved", (err) => err.message));
        assert.match(byHand, /Nothing was changed/);
        assert.equal(await p.evaluate(async () => (await store.read(projectId)).version), unlisted);
        for (const page of [p, second]) await page.evaluate(() => (C.fits = window.fits));
        // A decision in another tab leaves the version of the collection as it was, and still
        // takes space that this older overview does not know about.
        await p.evaluate(async () => {
            await openCollection("two");
            let limit;
            C.fits = (col, projects, outcome) =>
                window.fits(col, projects, outcome, (limit ??= C.size(col, projects) + 1000));
        });
        const inList = () => p.evaluate(async () => JSON.stringify((await store.read(recordId("two"))).data.suites));
        const unchanged = await inList();
        await second.evaluate(async () => {
            await loadProject("second");
            await commit({ type: "evidence", kind: "Finding", id: project.tests[0].id, actor: "Mel", text: "z".repeat(2000) });
        });
        assert.match(await importFor(p, "space-id", false), /Nothing was loaded/);
        assert.equal(await inList(), unchanged);
        assert.ok(await p.evaluate(async () => JSON.stringify(await store.read("second")).includes("z".repeat(2000))));
        await p.evaluate(() => (C.fits = window.fits));
        // Another tab deletes the collection and restores it from its file. The copy that is
        // still open here lists projects that are gone, so it must not be saved again.
        await second.evaluate(() => openCollection("two"));
        const restored = await p.evaluate(async () => {
            await openCollection("two");
            const data = C.record(audit.data, audit.projects);
            const all = [recordId("two"), ...audit.projects.keys()];
            const saved = await Promise.all(all.map((id) => store.read(id)));
            await store.save(saved.map((x) => ({ id: x.id, expected: x.version, data: null })));
            await load({ data: C.read(data), version: 0, projects: new Map(), versions: new Map() },
                { inputs: [{ file: "two.json", kind: "collection", data }], problems: [] }, null);
            return audit.data.suites.map((s) => s.project);
        });
        assert.equal(new Set(restored).size, 4);
        await click("Notes and details", second);
        await second.fill("[name=summary]", "Written on the old copy");
        await second.locator("dialog button", { hasText: "Save" }).click();
        await second.locator(".dialogError", { hasText: "Another tab" }).waitFor();
        assert.deepEqual(
            await second.evaluate(async () => (await store.read(recordId("two"))).data.suites.map((s) => s.project)),
            restored,
        );
        // Another tab takes the open suite out of its collection. Its workbook must not carry
        // the auditor and conclusions, and an import that fails keeps its dialog open.
        await p.evaluate(async () => {
            const own = M.project("Taken out");
            M.apply(own, { type: "add", names: ["By hand"], group: "Own" });
            await store.put("out", 0, M.record(own));
            const data = C.create("Rack 4", "A. Auditor", "Rack 4 only", "rack");
            data.suites.push({ id: "o", name: "Listed name", key: null, project: "out" });
            await saveCollection(data, [], { version: 0 });
        });
        const remove = () =>
            p.evaluate(async () => {
                const { data, version } = await store.read(recordId("rack"));
                window.taken = data.suites;
                await store.save([{ id: recordId("rack"), expected: version, data: { ...data, suites: [] }, kind: "collection" }]);
            });
        const reopen = () =>
            second.evaluate(async () => {
                await openCollection("rack");
                await loadProject("out");
            });
        await reopen();
        // Another tab saves this suite and new conclusions together, just after the export
        // read the suite. The workbook must not hold those conclusions beside the older review.
        await second.evaluate(() => {
            const { read } = store;
            store.read = async (id) => {
                const found = await read(id);
                if (id !== "out") return found;
                store.read = read;
                const { data, version } = await read(recordId("rack"));
                await store.save([
                    { id, expected: found.version, data: found.data },
                    { id: recordId("rack"), expected: version, data: { ...data, summary: "Newer conclusions" }, kind: "collection" },
                ]);
                return found;
            };
        });
        await click("Export", second);
        await click("Download Excel workbook", second);
        await second.locator(".dialogError", { hasText: "Another tab saved this work" }).waitFor();
        assert.equal(await second.evaluate(() => audit.data.summary), "Rack 4 only");
        await click("Close dialog", second);
        await reopen();
        await remove();
        await click("Export", second);
        const [alone2] = await Promise.all([second.waitForEvent("download"), click("Download Excel workbook", second)]);
        assert.equal(alone2.suggestedFilename(), "Taken_out.review.xlsx");
        const sheet = fs.readFileSync(await alone2.path()).toString("latin1");
        assert.doesNotMatch(sheet, /A\. Auditor|Rack 4 only/);
        assert.equal(await second.evaluate(() => audit), undefined);
        assert.equal(await second.getByText("Rack 4").count(), 0);
        await p.evaluate(async () => {
            const { data, version } = await store.read(recordId("rack"));
            await store.save([{ id: recordId("rack"), expected: version, data: { ...data, suites: window.taken }, kind: "collection" }]);
        });
        await reopen();
        await click("Import agent draft", second);
        await second.setInputFiles("[name=file]", draft("late-one"));
        await second.evaluate(() => {
            window.saving = store.save;
            store.save = async () => {
                throw Error("Storage full");
            };
        });
        await click("Import draft", second);
        await second.locator("dialog[open] .dialogError", { hasText: "Storage full" }).waitFor();
        await second.evaluate(() => (store.save = window.saving));
        await remove();
        await click("Import draft", second);
        await second.locator("dialog[open] .dialogError", { hasText: "Another tab" }).waitFor();
        assert.deepEqual(await second.evaluate(async () => [project.events.length, (await store.read("out")).data.events.length]), [1, 1]);
        await click("Close dialog", second);
        // An overview that another tab deleted, with its reviews, can still be exported.
        await second.evaluate(async (data) => {
            await saveCollection(C.create("Deleted rack", "", "", "gone"), [], { version: 0 });
            await openCollection("gone");
            await load(audit, { inputs: [{ file: "x.json", kind: "draft", data }], problems: [] }, null);
        }, { ...structuredClone(example), project: "gone-id" });
        await click("Close dialog", second);
        await p.evaluate(async () => {
            const { data, version } = await store.read(recordId("gone"));
            const review = await store.read(data.suites[0].project);
            await store.save([{ id: recordId("gone"), expected: version, data: null }, { id: review.id, expected: review.version, data: null }]);
        });
        for (const [kind, name] of [["Download collection file · JSON", "Deleted_rack.collection.json"], ["Download Excel workbook", "Deleted_rack.review.xlsx"]]) {
            await click("Export", second);
            const [copy] = await Promise.all([second.waitForEvent("download"), click(kind, second)]);
            assert.equal(copy.suggestedFilename(), name);
            if (name.endsWith(".json")) assert.ok(JSON.parse(fs.readFileSync(await copy.path(), "utf8")).suites[0].project.events.length);
        }
        await second.locator("#notice", { hasText: "Another tab deleted this collection" }).waitFor();
        // The same warning can come again while it still shows.
        assert.ok(await second.evaluate(async () => {
            const seen = !!passingNotice();
            await run(upToDate);
            return seen && !!passingNotice();
        }));
        // The example is deleted from the collection menu while a collection lists it.
        const offered = (listed) =>
            second.evaluate(async (listed) => {
                leaveCollection();
                const id = listed ? "sample-in" : "sample-alone";
                const own = M.project(exampleName);
                M.apply(own, { type: "import", data: example });
                await store.put(id, 0, M.record(own));
                if (listed) {
                    const data = C.create("Sample rack", "", "", "sample");
                    data.suites.push({ id: "e", name: exampleName, key: null, project: id });
                    await saveCollection(data, [], { version: 0 });
                }
                await loadProject(id);
                return [...document.querySelectorAll("button")].filter((b) => b.textContent.includes("Delete example")).length;
            }, listed);
        assert.deepEqual([await offered(false), await offered(true)], [1, 0]);
        // A longer name must not push a project over the size that can be opened again.
        await second.evaluate(async () => {
            window.limit = M.maxBytes;
            M.maxBytes = M.size((await store.read("moved")).data) + 5;
            await renameDialog("moved");
        });
        await second.fill("[name=name]", "Moved, with a much longer name");
        await second.locator("dialog button", { hasText: "Rename" }).click();
        await second.locator(".dialogError", { hasText: "shorter name" }).waitFor();
        assert.equal(await second.evaluate(async () => (await store.read("moved")).data.name), "Moved");
        await second.evaluate(() => (M.maxBytes = window.limit));
        await click("Close dialog", second);
        // Another tab put the project into a collection after this list was drawn. Its name now
        // counts for the size of that collection, so an old Rename button changes nothing.
        await second.evaluate(async () => {
            await store.put("loose", 0, M.record(M.project("Loose")));
            await projectMenu();
        });
        await p.evaluate(async () => {
            const { data, version } = await store.read("loose");
            const rack = C.attach(C.create("Loose rack", "", "", "loose-rack"), new Map(), [["loose", M.replay(data)]]);
            await saveCollection(rack, [{ id: "loose", expected: version, data }], { version: 0 });
        });
        await second.locator('dialog [aria-label="Rename Loose"]').click();
        await second.fill("[name=name]", "Loose, with a much longer name");
        await second.locator("dialog button", { hasText: "Rename" }).click();
        await second.locator(".dialogError", { hasText: "Another tab saved, moved or deleted this work" }).waitFor();
        assert.equal(await second.evaluate(async () => (await store.read("loose")).data.name), "Loose");
        await second.evaluate(async () => {
            const [rack, own] = [await store.read(recordId("loose-rack")), await store.read("loose")];
            await store.save([rack, own].map((x) => ({ id: x.id, expected: x.version, data: null })));
        });
        await click("Close dialog", second);
        // A backup that only just fits is restored without the longer name of a copy.
        const names = await second.evaluate(async () => {
            const { data } = await store.read("moved");
            const names = [];
            for (const room of [6, 7, 1000]) {
                M.maxBytes = M.size(data) + room;
                const backup = structuredClone(data);
                if (room === 1000) backup.name = "x".repeat(169) + "🔋";
                restoreDialog(backup);
                dialog.querySelector("form button.primary").click();
                while (dialog.open) await new Promise((done) => setTimeout(done, 10));
                names.push(project.name);
                await store.save([{ id: projectId, expected: version, data: null }]);
            }
            M.maxBytes = window.limit;
            await loadProject("moved");
            return names;
        });
        assert.deepEqual(names, ["Moved", "Moved (copy)", "x".repeat(169) + " (copy)"]);
        // Scale the pre-version history allowance to this project's exact
        // size. Both a legacy IndexedDB record and a restored file must
        // still be downloadable with the version and open again.
        const legacy = await second.evaluate(async () => {
            const own = M.project("Legacy");
            M.apply(own, { type: "add", names: ["Meter"], group: "Own" });
            const { level, ...data } = M.record(own);
            M.maxBytes = M.size(data) + (window.limit - 24 * 1024 * 1024);
            await store.put("legacy-limit", 0, data);
            await loadProject("legacy-limit");
            return data;
        });
        const [legacyDownload] = await Promise.all([
            second.waitForEvent("download"),
            second.evaluate(() => download(true)),
        ]);
        const raw = fs.readFileSync(await legacyDownload.path(), "utf8");
        const reopened = await second.evaluate(async ({ raw, legacy }) => {
            const file = JSON.parse(raw);
            if (M.size(file) > M.maxBytes) throw Error("Export exceeds the restore limit.");
            const name = M.replay(file).name;
            restoreDialog(legacy);
            dialog.querySelector("form button.primary").click();
            while (dialog.open && !dialog.querySelector(".dialogError")?.textContent)
                await new Promise((done) => setTimeout(done, 10));
            if (dialog.open) throw Error(dialog.querySelector(".dialogError").textContent);
            const saved = await store.read(projectId);
            const old = await store.read("legacy-limit");
            await store.save([saved, old].map((x) => ({ id: x.id, expected: x.version, data: null })));
            M.maxBytes = window.limit;
            await loadProject("moved");
            return [name, M.replay(saved.data).name, saved.data.events];
        }, { raw, legacy });
        assert.deepEqual(reopened, ["Legacy", "Legacy", legacy.events]);
        // A project that another tab deleted can still be exported. This may be its last copy.
        await second.evaluate(async () => {
            leaveCollection();
            const own = M.project("Deleted elsewhere");
            M.apply(own, { type: "add", names: ["By hand"], group: "Own" });
            await newProject(own);
        });
        const lost = await second.evaluate(() => projectId);
        await p.evaluate(async (id) => {
            const x = await store.read(id);
            await store.save([{ id, expected: x.version, data: null }]);
        }, lost);
        await click("Export", second);
        const [backup] = await Promise.all([
            second.waitForEvent("download"),
            click("Download project backup · JSON", second),
        ]);
        assert.equal(backup.suggestedFilename(), "Deleted_elsewhere.project.json");
        await second.locator("#notice", { hasText: "Another tab deleted this project" }).waitFor();
        await second.close();
        await p.evaluate(() => openCollection("tabs"));
        const again = await load(draft("psu", (d) => (d.tests[0].configuration = "75 Ω")));
        assert.match(again, /0 new · 1 updated/);
        assert.equal(await p.evaluate(() => audit.data.suites.length), 2);
        // Another tab renames the open suite. The next export of that suite uses the new name.
        await p.locator(".suites button", { hasText: "Manual" }).first().click();
        await p.evaluate(async () => {
            const { data, version } = await store.read(recordId("tabs"));
            data.suites.find((s) => s.project === "manual").name = "Renamed elsewhere";
            await store.put(recordId("tabs"), version, data);
        });
        await click("Export");
        const [book] = await Promise.all([p.waitForEvent("download"), inDialog("Download Excel workbook")]);
        assert.equal(book.suggestedFilename(), "Renamed_elsewhere.review.xlsx");
        // The name inside the other two exports is the current one too.
        for (const [label, ending, read] of [
            ["Download full checklist handoff · Text", "handoff.txt", (s) => s.split("\n")[0]],
            ["Download project backup · JSON", "project.json", (s) => JSON.parse(s).name],
        ]) {
            await click("Export");
            const [dl] = await Promise.all([p.waitForEvent("download"), inDialog(label)]);
            assert.equal(dl.suggestedFilename(), "Renamed_elsewhere." + ending);
            assert.equal(read(fs.readFileSync(await dl.path(), "utf8")), "Renamed elsewhere");
        }
        await p.evaluate(() => openCollection("tabs"));
        // Another tab saves two suites together, over and over. Each reading of the
        // collection has to hold both of one save.
        const other = await ctx.newPage();
        await other.goto(url);
        await other.waitForSelector(".suites");
        const ids = await p.evaluate(() => audit.data.suites.map((s) => s.project));
        await other.evaluate(async (ids) => {
            const saved = await Promise.all(ids.map((id) => store.read(id)));
            const top = Math.max(...saved.map((x) => x.version));
            // Give both the same version number, so a mixed reading is easy to see.
            for (const x of saved)
                for (let v = x.version; v < top; v++) await store.put(x.id, v, x.data);
            window.writing = (async () => {
                for (let v = top; !window.enough; v++)
                    await store.save(saved.map((x) => ({ id: x.id, expected: v, data: x.data })));
            })();
        }, ids);
        const seen = await p.evaluate(async () => {
            const list = [];
            for (let i = 0; i < 200; i++) list.push([...(await readCollection("tabs")).versions.values()]);
            return list;
        });
        await other.evaluate(() => ((window.enough = true), window.writing));
        assert.ok(new Set(seen.map(String)).size > 5, "the other tab saved in between");
        assert.deepEqual(seen.filter(([a, b]) => a !== b), []);
        // Another tab puts a review into a collection while this one asks about deleting it.
        const failed = (text) => p.locator(".dialogError", { hasText: text }).waitFor();
        await p.evaluate(async () => {
            for (const name of ["Moved", "Dropped"]) {
                const review = M.project(name);
                M.apply(review, { type: "add", names: ["By hand"], group: "Own" });
                M.apply(review, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Keep me" });
                await store.put(name, 0, M.record(review));
            }
        });
        const move = (id) =>
            other.evaluate(async (id) => {
                const { data, version } = await store.read(recordId("tabs"));
                const added = C.attach(data, new Map(), [[id, M.replay((await store.read(id)).data)]]);
                await store.put(recordId("tabs"), version, added);
            }, id);
        const kept = (id) => p.evaluate(async (id) => (await store.read(id))?.data.events.length, id);
        await p.evaluate(() => openCollection("tabs"));
        await click("Projects");
        await inDialog("Delete Moved");
        await p.locator("dialog", { hasText: "Delete project?" }).waitFor();
        await move("Moved");
        await inDialog("Delete project");
        await failed("Another tab");
        assert.equal(await kept("Moved"), 2);
        await close();
        // The other way round, a deleted review cannot join a collection.
        await p.evaluate(() => openCollection("tabs"));
        const listed = await p.evaluate(() => audit.data.suites.length);
        await click("Add suites");
        await p.locator("dialog summary").click();
        await p.check('[name=project][value="Dropped"]');
        await other.evaluate(async () => {
            const x = await store.read("Dropped");
            await store.save([{ id: x.id, expected: x.version, data: null }]);
        });
        await inDialog("Add suites");
        await failed("Another tab");
        await close();
        assert.equal(await p.evaluate(async () => (await store.read(recordId("tabs"))).data.suites.length), listed);
        // Another tab deletes the collection and keeps its reviews. The open one still exports.
        await p.evaluate(async () => {
            const own = M.project("Kept");
            M.apply(own, { type: "add", names: ["By hand"], group: "Own" });
            await store.put("Kept", 0, M.record(own));
            const data = C.create("Short lived", "", "", "short");
            data.suites.push({ id: "k", name: "Kept suite", key: null, project: "Kept" });
            await saveCollection(data, [], { version: 0 });
            await openCollection("short");
            await loadProject("Kept");
        });
        await other.evaluate(async () => {
            const x = await store.read(recordId("short"));
            await store.save([{ id: x.id, expected: x.version, data: null }]);
        });
        const own = JSON.parse(await download("Download project backup · JSON"));
        assert.equal(own.name, "Kept");
        assert.equal(await p.evaluate(() => audit), undefined);
        assert.match(await download("Download full checklist handoff · Text"), /By hand/);
        assert.ok(await download("Download Excel workbook"));
        // Withdrawing the only entry of a test without notes leaves focus on its heading.
        await row("By hand");
        await p.evaluate(() =>
            commit({ type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Wrong" }, "note"),
        );
        await p.evaluate(() => {
            opener = "[data-action=gone]";
            return commit({ type: "amend", id: 1, item: "evidence", index: 0, actor: "Mel", name: "Mel", text: "Wrong", withdraw: true }, "note");
        });
        assert.equal(await p.evaluate(() => document.activeElement.tagName), "H1");
        await p.evaluate(() => openCollection("tabs"));
        // Code that would make the collection too large is refused from inside a suite
        // and from saved projects. Review decisions must leave room for a single backup too.
        await p.evaluate(async () => {
            const spare = M.project("Spare");
            M.apply(spare, { type: "add", names: ["By hand"], group: "Own" });
            await store.put("Spare", 0, M.record(spare));
            window.originalFits = C.fits;
            C.fits = (col, projects, outcome) => window.originalFits(col, projects, outcome, 1000);
        });
        await click("Add suites");
        await p.locator("dialog summary").click();
        await p.check('[name=project][value="Spare"]');
        await inDialog("Add suites");
        await failed("Nothing was added");
        await close();
        await p.locator(".suites button", { hasText: "Renamed elsewhere" }).first().click();
        const before = await kept("manual");
        await into(draft("psu", (d) => (d.tests[0].configuration = "50 Ω")));
        await failed("Nothing was changed");
        assert.equal(await kept("manual"), before);
        await close();
        const refused = await p.evaluate(async () => {
            const limit = C.size(audit.data, audit.projects) + 100;
            C.fits = (col, projects, outcome) => window.originalFits(col, projects, outcome, limit);
            const message = await commit({ type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "x".repeat(1024) })
                .then(() => "saved", (err) => err.message);
            C.fits = window.originalFits;
            const saved = await readCollection("tabs");
            C.opens(M.size(C.record(saved.data, saved.projects)), "Backup no longer fits.", limit);
            return message;
        });
        assert.match(refused, /Nothing was changed/);
        assert.equal(await kept("manual"), before);
        await p.evaluate(() =>
            commit({ type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Still saved" }),
        );
        assert.equal(await kept("manual"), before + 1);
        // A backup that only just fits keeps the shorter name of its project inside.
        await p.evaluate(() => {
            window.limit = M.maxBytes;
            M.maxBytes = C.projectSize(project) + 1;
        });
        const [savedAs, held] = await exported(p, "Download project backup · JSON");
        assert.equal(savedAs, "Renamed_elsewhere.project.json");
        await p.locator("#notice,#toast", { hasText: "It holds the name “Manual”" }).first().waitFor();
        assert.equal(await p.evaluate((held) => M.replay(JSON.parse(held)).name, held), "Manual");
        await p.evaluate(() => (M.maxBytes = window.limit));
        assert.equal(JSON.parse((await exported(p, "Download project backup · JSON"))[1]).name, "Renamed elsewhere");
        // Two findings on different suites fit individually but not together. Both
        // tabs start from the same overview, so only the transaction sees the race.
        const limit = await p.evaluate(async () => {
            const data = C.create("Small", "", "", "small");
            const records = ["left", "right"].map((id) => {
                const own = M.project(id);
                M.apply(own, { type: "add", names: ["One"], group: "Own" });
                data.suites.push({ id, name: id, key: null, project: id });
                return { id, expected: 0, data: M.record(own) };
            });
            await saveCollection(data, records, { version: 0 });
            await openCollection("small");
            return C.size(audit.data, audit.projects) + 1600;
        });
        for (const [page, id] of [[p, "left"], [other, "right"]])
            await page.evaluate(async ({ id, limit }) => {
                await openCollection("small");
                await loadProject(id);
                const { fits } = C;
                C.fits = (col, projects, outcome) => fits(col, projects, outcome, limit);
            }, { id, limit });
        const findings = await Promise.all([p, other].map((page) =>
            page.evaluate(() => commit({ type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "x".repeat(1024) })
                .then(() => "saved", (err) => err.message)),
        ));
        assert.equal(findings.filter((x) => x === "saved").length, 1);
        assert.match(findings.find((x) => x !== "saved"), /Nothing was changed/);
        assert.deepEqual([await kept("left"), await kept("right")].sort(), [1, 2]);
        assert.ok(await p.evaluate(async (limit) => {
            const now = await readCollection("small");
            return M.size(C.record(now.data, now.projects)) <= limit;
        }, limit));
        assert.deepEqual(errors, []);
        return ctx.close();
    }
    if (part === "recovery") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const snapshot = await p.evaluate(async (example) => {
            const entries = ["Left", "Right", "Third", "DC supply"].map((name) => [name, M.project(name)]);
            const data = C.attach(C.create("Recovery", "", "", "recover"), new Map(), entries);
            for (const [id, item] of entries) {
                if (id === "DC supply") M.apply(item, { type: "add", names: ["Meter"], group: "Own" });
                else M.apply(item, { type: "import", data: { ...example, project: id === "Third" ? "other" : "meter" } });
                M.apply(item, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: id });
                await store.put(id, 0, M.record(item));
            }
            await saveCollection(data, [], { version: 0 });
            await openCollection("recover");
            return C.record(audit.data, audit.projects);
        }, example);
        const second = await ctx.newPage();
        await second.goto(url);
        await second.waitForSelector(".suites");
        for (const deleted of [false, true]) {
            if (deleted) {
                await p.evaluate(() => (store.group = window.originalGroup));
                await second.evaluate(async () => {
                    const all = await store.read();
                    await store.save(all.map((r) => ({ id: r.id, expected: r.version, data: null })));
                });
            } else await p.evaluate(() => {
                window.originalGroup = store.group;
                store.group = () => { throw new DOMException("Storage cleared", "InvalidStateError"); };
            });
            const recovered = JSON.parse(await download("Download collection file · JSON"));
            assert.deepEqual(recovered, JSON.parse(JSON.stringify(snapshot)));
            assert.match(await p.innerText("dialog"), /project ID meter.*skip a review/);
            for (const [i, s] of recovered.suites.entries()) {
                const [dl] = await Promise.all([p.waitForEvent("download"), click("Download " + (i + 1) + ". " + s.name)]);
                const backup = JSON.parse(fs.readFileSync(await dl.path(), "utf8"));
                assert.deepEqual(backup, s.project);
                assert.equal(await p.evaluate((b) => M.replay(b).name, backup), s.name);
                if (s.name === "DC supply") {
                    assert.equal(dl.suggestedFilename(), "DC_supply.project (4).json");
                    assert.deepEqual(await p.evaluate(({ data, file }) => {
                        const plan = C.plan(audit.data, audit.projects, [{ data, file, kind: "backup" }]);
                        return [plan.problems, plan.changes.map((c) => c.action)];
                    }, { data: backup, file: dl.suggestedFilename() }), [[], ["unchanged"]]);
                }
            }
            await close();
        }
        assert.deepEqual(errors, []);
        return ctx.close();
    }
    if (part === "legacy") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        await p.evaluate(async (example) => {
            const entries = ["Left", "Right", "Third", "Empty"].map((name) => [name, M.project(name)]);
            const data = C.attach(C.create("Legacy", "", "", "old"), new Map(), entries);
            // Earlier versions could save a shared ID in two projects.
            for (const [id, item] of entries) {
                if (id !== "Empty")
                    M.apply(item, { type: "import", data: { ...example, project: id === "Third" ? "other" : "meter" } });
                await store.put(id, 0, M.record(item));
            }
            await saveCollection(data, [], { version: 0 });
            await openCollection("old");
            await loadProject("Right");
            for (const [index, q] of project.tests[0].questions.entries())
                if (!q.answer) await commit({ type: "resolve", id: 1, index, actor: "Mel", answer: "CR-1" });
            await commit({ type: "review", id: 1, actor: "Mel" });
        }, example);
        const backup = JSON.parse(await download("Download project backup · JSON"));
        const result = await p.evaluate(async ({ example, backup }) => {
            await openCollection("old");
            for (let i = 0; i < 2; i++) {
                const before = JSON.stringify(await store.read());
                await load(audit, { inputs: [{ kind: "backup", data: backup, file: "Right.project.json" }], problems: [] });
                const matched = dialog.innerText;
                const unchanged = before === JSON.stringify(await store.read());
                await openCollection("old");
                const suites = audit.data.suites.map((s) => ({ ...s, project: audit.projects.get(s.project) }));
                const rows = C.sheets(audit.data, suites).find((s) => s.name === "Tests").rows;
                const approved = rows.filter((r) => r.includes("Mel")).map((r) => r[0]);
                if (!unchanged || !matched.includes("More than one suite uses the project ID meter") ||
                    approved.length !== 1 || approved[0] !== "Right")
                    throw Error("Ambiguous backup was not refused before saving: " + matched + " Approved: " + approved);
                await saveCollection({ ...audit.data, suites: audit.data.suites.toReversed() });
                await openCollection("old");
            }
            for (const id of ["Left", "Third"]) {
                await loadProject(id);
                await commit({ type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Kept" });
                const questions = project.tests[0].questions;
                for (const [index, q] of questions.entries())
                    if (!q.answer) await commit({ type: "resolve", id: 1, index, actor: "Mel", answer: "CR-1" });
                await commit({ type: "review", id: 1, actor: "Mel" });
                await openCollection("old");
            }
            await load(audit, { inputs: [{ kind: "draft", data: { ...example, project: "new" }, file: "new.json" }], problems: [] });
            await openCollection("old");
            const warning = main.querySelector('[role="alert"]')?.textContent;
            const actors = ["Left", "Third"].map((id) => audit.projects.get(id).tests[0].review?.actor);
            const message = await auditAction("collectionfile").then(() => "exported", (err) => err.message);
            await loadProject("Empty");
            const refusal = await commit({ type: "import", data: { ...example, project: "meter" } })
                .then(() => "saved", (err) => err.message);
            return { warning, actors, message, refusal, count: (await readCollection("old")).data.suites.length };
        }, { example, backup });
        assert.deepEqual(result.actors, ["Mel", "Mel"]);
        assert.equal(result.count, 5);
        assert.match(result.warning, /Left.*meter.*Right.*Remove from collection/);
        assert.match(result.message, /meter.*Remove from collection/);
        assert.match(result.refusal, /already uses the project ID meter/);
        assert.deepEqual(errors, []);
        return ctx.close();
    }
    if (part === "linked") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        await p.evaluate(async (example) => {
            const shared = M.project("Shared"), owner = M.project("Meter"), third = M.project("Third");
            M.apply(owner, { type: "import", data: { ...example, project: "meter" } });
            const questions = owner.tests[0].questions;
            while (questions.some((q) => !q.answer))
                M.apply(owner, { type: "resolve", id: 1, index: questions.findIndex((q) => !q.answer), actor: "Mel", answer: "CR-1" });
            M.apply(owner, { type: "review", id: 1, actor: "Mel" });
            const members = [["shared", shared], ["owner", owner], ["third", third]];
            for (const [id, project] of members) await store.put(id, 0, M.record(project));
            for (const [id, items] of [["A", members.slice(0, 1)], ["B", members], ["C", members.slice(2)]]) {
                const data = C.attach(C.create(id, "", "", id), new Map(), items);
                await saveCollection(data, [], { version: 0 });
            }
            await openCollection("A");
            await loadProject("shared");
        }, example);
        const stored = () => p.evaluate(async () => JSON.stringify(await store.read()));
        const attempt = (project, direct) => p.evaluate(async ({ data, direct }) => {
            try {
                if (direct) await commit({ type: "import", data });
                else await load(audit, { inputs: [{ kind: "draft", data, file: "picked.json" }], problems: [] }, 0);
                return "saved";
            } catch (err) {
                return err.message;
            }
        }, { data: { ...example, project }, direct });
        const before = await stored();
        for (const direct of [true, false]) {
            if (!direct) await p.evaluate(() => openCollection("A"));
            assert.match(await attempt("meter", direct), /already uses the project ID meter/);
            assert.equal(await stored(), before);
        }
        // B stays open while the other tab changes one of its members
        // through C. B's collection version does not change.
        await p.evaluate(() => openCollection("B"));
        const second = await ctx.newPage();
        await second.goto(url);
        await second.waitForSelector(".suites");
        await second.evaluate(async (example) => {
            await openCollection("C");
            await loadProject("third");
            await commit({ type: "import", data: { ...example, project: "race" } });
        }, example);
        const after = await stored();
        assert.match(await attempt("race", false), /already uses the project ID race/);
        assert.equal(await stored(), after);
        const replay = await p.evaluate(async () => {
            const saved = await readCollection("B");
            const data = C.record(saved.data, saved.projects);
            const r = C.plan(C.read(data), new Map(), [{ kind: "collection", file: "B.json", data }]);
            return [r.problems, r.changes.map((c) => c.project.tests[0]?.review?.actor ?? null)];
        });
        assert.deepEqual(replay, [[], [null, "Mel", null]]);
        assert.deepEqual(errors, []);
        return ctx.close();
    }
    if (part === "manual") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        const label = "x".repeat(160);
        await p.evaluate(async (label) => {
            const long = M.project(label + "A");
            M.apply(long, { type: "add", names: ["Meter"], group: "Own" });
            const legacy = { file: "meter.py", revision: "v3", text: "read()", from: 1 };
            M.apply(long, { type: "edit", id: 1, name: "Meter", group: "Own", intent: "Read", config: "",
                depends: [], legacy, target: { ...legacy, file: "Meter.cs" } });
            M.apply(long, { type: "review", id: 1, actor: "Mel" });
            const pair = [["short", M.project(label)], ["long", long]];
            for (const [id, project] of pair) await store.put(id, 0, M.record(project));
            const data = C.attach(C.create("Twins", "", "", "twins"), new Map(), pair);
            await saveCollection(data, [], { version: 0 });
            await openCollection("twins");
            await loadProject("long");
        }, label);
        const file = JSON.parse(await download("Download project backup · JSON"));
        await p.evaluate(() => openCollection("twins"));
        await click("Import files");
        await p.setInputFiles("[name=file]", { ...pack(file), name: "x".repeat(90) + ".project.json" });
        await inDialog("Import");
        await inDialog("Load decisions");
        await p.locator("#dialogTitle", { hasText: "Import results" }).waitFor();
        const result = await p.evaluate(async () => {
            const saved = await readCollection("twins");
            const suites = saved.data.suites.map((s) => ({ ...s, project: saved.projects.get(s.project) }));
            const tests = C.sheets(saved.data, suites).find((s) => s.name === "Tests").rows;
            return {
                counts: suites.map((s) => s.project.tests.length),
                expected: suites[1].name + " [" + suites[1].id + "]",
                reviewed: tests.filter((row) => row.includes("Mel")).map((row) => row[0]),
            };
        });
        assert.deepEqual(result.counts, [0, 1]);
        assert.deepEqual(result.reviewed, [result.expected]);
        assert.equal(file.name, label + "A");
        const message = await p.innerText("dialog");
        assert.match(message, /0 new · 0 updated · 1 unchanged/);
        assert.ok(message.includes("From “" + file.name + "” · " + "x".repeat(90) + ".project.json"));
        assert.deepEqual(errors, []);
        return ctx.close();
    }
    if (part === "reports") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        for (const reverse of [false, true]) {
            await p.evaluate(async ({ reverse, example }) => {
                const damaged = {
                    ...C.record(C.create("Damaged"), new Map()),
                    suites: ["s1"],
                    extra: M.record(M.project("Manual")),
                };
                const records = [
                    ["missing.json", { format: "procedure-review/1" }],
                    ["future.json", { format: "hardwaretest-review/1", level: M.level + 1 }],
                    ["future-collection.json", { ...damaged, level: M.level + 1 }],
                    ["damaged.json", damaged],
                    ["broken.json", "{"],
                    ["valid.json", { ...example, project: "power-supply" }],
                    ["exact.json", { ...example, project: "signals" }],
                ];
                const form = new FormData();
                for (const [name, data] of reverse ? records.reverse() : records)
                    form.append("folder", new File([typeof data === "string" ? data : JSON.stringify(data)], name));
                const data = C.expect(C.create("Reports"), ["Power Supply", "signals"]);
                await load({ data, version: 0, projects: new Map(), versions: new Map() }, await openAll(form));
            }, { reverse, example });
            const text = await p.innerText("dialog");
            assert.match(text, /2 new · 0 updated · 0 unchanged · 5 not loaded/);
            const newer = `\\s+This needs version ${await p.evaluate(() => M.level + 1)}`;
            assert.match(text, new RegExp("future.json" + newer));
            assert.match(text, new RegExp("future-collection.json" + newer));
            assert.match(text, /damaged.json\s+Invalid suite ID in the collection file/);
            assert.match(text, /broken.json\s+This file contains incomplete or invalid JSON/);
            assert.ok(text.includes("missing.json"));
            assert.ok(text.includes("From “power-supply” · valid.json"));
            assert.ok(!text.includes("exact.json"));
            await close();
            await p.evaluate(async (example) => {
                const inputs = ["power-supply", "signals"].map((project) => ({
                    file: project + ".json", data: { ...example, project }, kind: "draft",
                }));
                await load(audit, { inputs, problems: [] });
            }, example);
            const repeat = await p.innerText("dialog");
            assert.ok(repeat.includes("2 unchanged"));
            assert.ok(repeat.includes("From “power-supply” · power-supply.json"));
            assert.ok(!repeat.includes("signals.json"));
            await close();
        }
        await p.evaluate(async (example) => {
            // Explicitly placing a backup in a differently named suite should
            // still disclose both names. Automatic matching keeps these apart.
            const data = C.expect(C.create("Dose"), ["10 MRad dose"]);
            const saved = M.project("10 mRad dose");
            M.apply(saved, { type: "import", data: { ...example, project: "meter" } });
            const questions = saved.tests[0].questions;
            while (questions.some((q) => !q.answer))
                M.apply(saved, { type: "resolve", id: 1, index: questions.findIndex((q) => !q.answer), actor: "Mel", answer: "CR-1" });
            M.apply(saved, { type: "review", id: 1, actor: "Mel" });
            const inputs = [{ kind: "backup", data: M.record(saved), file: "10_mRad_dose.project.json" }];
            await load({ data, version: 0, projects: new Map(), versions: new Map() }, { inputs, problems: [] }, 0);
        }, example);
        const report = await p.innerText("dialog");
        assert.ok(report.includes("10 MRad dose"));
        assert.ok(report.includes("From “10 mRad dose” · 10_mRad_dose.project.json"));
        assert.ok(report.includes("1 reviewed"));
        assert.deepEqual(errors, []);
        return ctx.close();
    }
    if (part === "collections") {
        await p.goto(url);
        await p.waitForSelector("button.choice");
        await collections();
        return assert.deepEqual(errors, []);
    }
    // First launch offers a choice. Nothing is stored until the reviewer makes one.
    await p.goto(url);
    await p.waitForSelector("button.choice");
    assert.equal(await p.locator("button.choice").count(), 4);
    assert.equal((await p.evaluate(() => store.read())).length, 0);
    await shot("start");
    assert.match(await p.innerText(".release"), /^Version \d+ · build [0-9a-f]{8}$/);
    const theme = () => p.evaluate(() => document.documentElement.dataset.theme);
    assert.equal(await theme(), "light");
    await p.emulateMedia({ colorScheme: "dark" });
    await p.waitForFunction(() => document.documentElement.dataset.theme === "dark");
    await click("Switch to light mode");
    await p.reload();
    await p.waitForSelector("button.choice");
    assert.equal(await theme(), "light");
    // Returning to the system's theme follows the system again.
    await click("Switch to dark mode");
    assert.equal(await p.evaluate(() => store.recall("theme")), null);
    await p.emulateMedia({ colorScheme: "light" });
    await p.waitForFunction(() => document.documentElement.dataset.theme === "light");
    const own = structuredClone(example);
    own.project = "customer-psu";
    own.tests = [{ ...own.tests[0], name: "Check PSU ripple", group: "Customer PSU" }];
    await p.locator("[data-action=openfile]").click();
    // Windows PowerShell 5.1 redirection produces UTF-16 with a byte order mark.
    await p.setInputFiles("[name=file]", {
        name: "draft.json",
        mimeType: "application/json",
        buffer: Buffer.from("\ufeff" + JSON.stringify(own), "utf16le"),
    });
    await submit("Open");
    assert.equal(await p.innerText("h1"), "customer-psu");
    assert.deepEqual(await groups(), ["Customer PSU"]);
    assert.equal(await p.locator(".sample").count(), 0);
    // A draft imported while the example is open also gets its own project.
    await click("Projects");
    await inDialog("Open a new example");
    await p.waitForSelector(".sample");
    await shot("example");
    const plan = structuredClone(own);
    for (const e of plan.tests[0].excerpts) {
        delete e.text;
        delete e.sha256;
    }
    await click("Import agent draft");
    assert.equal(await p.inputValue("[name=into]"), "new");
    await p.setInputFiles("[name=file]", pack(plan));
    await click("Import draft");
    await p.locator(".dialogError").waitFor({ state: "visible" });
    assert.match(await p.innerText(".dialogError"), /This is a plan/);
    await shot("plan-error");
    await p.setInputFiles("[name=file]", pack(own));
    await submit("Import draft");
    assert.deepEqual(await groups(), ["Customer PSU"]);
    // Delete the other projects from the list, then the open one.
    await click("Projects");
    await shot("projects");
    const open = await p.evaluate(() => projectId);
    const stored = await p.evaluate(async () => (await store.read()).map((x) => x.id));
    assert.equal(stored.length, 3);
    const others = stored.filter((id) => id !== open);
    for (const id of [...others, open]) {
        const trash = p.locator('dialog [data-action=delete][data-arg="' + id + '"]');
        await trash.click();
        await p.locator("#dialogTitle", { hasText: "Delete project?" }).waitFor();
        assert.equal(await p.evaluate(() => dialog.contains(document.activeElement) && document.activeElement.innerText), "Cancel");
        await click("Delete project");
        await trash.waitFor({ state: "detached" });
        await p.waitForFunction(() => !busy);
        assert.equal(await p.locator("dialog[open]").count(), id === open ? 0 : 1);
    }
    await p.waitForSelector("button.choice");
    assert.equal((await p.evaluate(() => store.read())).length, 0);
    await p.reload();
    await p.waitForSelector("button.choice");
    await p.locator("[data-action=example]").click();
    await p.waitForSelector("button.row");
    await shot("checklist");
    await row("Check loaded");
    await shot("reader");
    const shownVersions = () =>
        p.locator(".panes article").evaluateAll((all) => all.map((el) => el.dataset.version));
    assert.deepEqual(await shownVersions(), ["py24", "ht"]);
    await p.setViewportSize({ width: 844, height: 390 });
    const pickerVisible = () => p.evaluate(() => {
        const picker = document.activeElement;
        const rect = picker.getBoundingClientRect();
        return picker.id === "compare" && rect.top >= 0 && rect.bottom <= innerHeight &&
            document.elementFromPoint(rect.left + 5, rect.top + 5) === picker;
    });
    await p.getByRole("button", { name: "+ Column", exact: true }).focus();
    await p.keyboard.press("Enter");
    assert.ok(await pickerVisible());
    await p.keyboard.press("Tab");
    assert.equal(await p.evaluate(() => document.activeElement.ariaLabel), "Hide comparison source");
    await p.keyboard.press("Enter");
    assert.ok(await pickerVisible());
    assert.deepEqual(await shownVersions(), ["py24", "ht"]);
    await p.setViewportSize({ width: 1366, height: 900 });
    await click("+ Column");
    assert.deepEqual(await shownVersions(), ["py24", "c18", "ht"]);
    assert.equal(await p.evaluate(() => document.activeElement.id), "compare");
    assert.equal(await p.locator("[data-action=addColumn]").count(), 0);
    await p.selectOption("#compare", "sop");
    assert.deepEqual(await shownVersions(), ["py24", "sop", "ht"]);
    await click("Hide comparison source");
    assert.deepEqual(await shownVersions(), ["py24", "ht"]);
    await click("+ Column");
    await click("Next test");
    assert.deepEqual(await shownVersions(), ["py24", "ht"]);
    // Several files from one version still belong in a single column.
    await click("+ Column");
    assert.deepEqual(await shownVersions(), ["py24", "sop", "ht"]);
    await click("Previous test");
    assert.deepEqual(await shownVersions(), ["py24", "ht"]);
    assert.equal(await p.locator("details[open]").count(), 0);
    await p.locator("#explain summary").click();
    const checkCitation = async (id) => {
        const refs = example.tests[0].excerpts;
        const e = refs.find((x) => x.id === id);
        const loc = example.tests[0].notes[id === "caller" ? 1 : 0].citations.find((c) => c.excerpt === id);
        const source = example.sources.find((x) => x.id === e.source);
        const several = refs.filter((x) => x.source === e.source).length > 1;
        const lines = "L" + loc.from + (loc.to === loc.from ? "" : "–" + loc.to);
        const name = (source.kind === "procedure"
            ? [source.name, "Rev " + source.revision, e.file, e.symbol, lines]
            : [source.name, several && path.basename(e.file), lines]).filter(Boolean).join(" · ");
        await click(name);
        const panel = p.locator('[data-ref="' + id + '"]');
        const expected = fs
            .readFileSync(path.join(__dirname, "../fixtures", e.file), "utf8")
            .split(/\r?\n/)
            .slice(loc.from - 1, loc.to);
        assert.deepEqual(await panel.locator(".chosen span").allTextContents(), expected);
        assert(
            await panel
                .locator(".chosen")
                .first()
                .evaluate((el) => {
                    const rect = el.getBoundingClientRect();
                    return (
                        rect.top >= 0 &&
                        rect.top < innerHeight &&
                        el.contains(document.elementFromPoint(rect.left + 20, rect.top + 5))
                    );
                }),
            "Selected citation is visible and not underneath the navigation bar",
        );
        const title = await panel.locator(".file").getAttribute("title");
        assert(title.includes(e.file) && title.includes(source.revision));
        console.log("verified", title, name);
    };
    for (const id of ["latest", "port", "middle", "first"]) await checkCitation(id);
    // Another version replaces the primary unless the reviewer keeps both.
    assert.deepEqual(await shownVersions(), ["bas12", "ht"]);
    assert.match(await p.innerText("[data-ref=first] .remark"), /only earlier version that waits 250 ms/);
    await click("+ Primary");
    assert.deepEqual(await shownVersions(), ["py24", "bas12", "ht"]);
    await checkCitation("latest");
    assert.deepEqual(await shownVersions(), ["py24", "bas12", "ht"]);
    await p.selectOption("#compare", "c18");
    assert.deepEqual(await shownVersions(), ["py24", "c18", "ht"]);
    await shot("three");
    await click("Hide primary source");
    assert.deepEqual(await shownVersions(), ["c18", "ht"]);
    await p.selectOption("#compare", "py24");
    assert.deepEqual(await shownVersions(), ["py24", "ht"]);
    await checkCitation("first");
    await shot("older");
    await checkCitation("guide");
    assert.match(await p.innerText(".procedure .file"), /Load conditions/);
    await shot("guide");
    await click("Next note");
    // The focus stays on the button, so a screen reader hears which note is shown.
    assert.equal(await p.innerText("#spoken"), await p.evaluate(() =>
        "Note " + (noteIndex + 1) + " of " + selected().notes.length + " · " + selected().notes[noteIndex].title));
    await checkCitation("caller");
    await shot("second-excerpt");
    await click("Previous note");
    await p.selectOption("#compare", "py24");
    // Several old files face the one method that replaced them.
    await click("Next test");
    const files = () => p.locator("[data-version=py24] section").evaluateAll((all) =>
        all.filter((el) => el.querySelector("pre")).map((el) => el.dataset.ref),
    );
    assert.deepEqual(await files(), ["pair"]);
    await click("Code from 2024/capture.py L1–4");
    assert.deepEqual(await files(), ["pair", "capture"]);
    await click("Next note");
    assert.deepEqual(await files(), ["pair", "capture", "results"]);
    await shot("several-files");
    const port = p.locator("[data-ref=target] .remark");
    assert.equal(await port.count(), 2);
    assert.deepEqual(await port.nth(1).locator("button").allInnerTexts(), [
        "analog.py L13–14",
        "results.py L2",
    ]);
    await port.nth(1).getByRole("button", { name: "results.py L2" }).click();
    assert.match(await p.innerText("[data-ref=results] .chosen"), /round\(value, 3\)/);
    assert.equal(await p.locator(".chosen").count(), 1);
    await p.setViewportSize({ width: 390, height: 844 });
    await shot("several-files-narrow");
    await p.setViewportSize({ width: 1366, height: 900 });
    await click("Previous test");
    // Moving between notes keeps the numbering, and leaves visible code where it is.
    const gutter = () =>
        p.locator("[data-ref=port] .line").evaluateAll((all) =>
            all.map((el) => el.querySelector("i").textContent + el.querySelector("span").textContent),
        );
    const port1 = p.locator("[data-ref=port] [data-line='6']");
    const numbered = await gutter();
    const source = fs.readFileSync(path.join(__dirname, "../fixtures/product/Analog.cs"), "utf8").split(/\r?\n/);
    assert.deepEqual(numbered, source.slice(0, 12).map((line, i) => i + 1 + (line || " ")));
    const at = await port1.boundingBox();
    const arrow = await p.getByRole("button", { name: "Next note" }).boundingBox();
    assert.match(await port1.getAttribute("class"), /lit/);
    await click("Next note");
    assert.deepEqual(await gutter(), numbered);
    assert.match(await port1.getAttribute("class"), /other/);
    assert.equal(await port1.getAttribute("title"), "Cited by note 1");
    assert.equal((await port1.boundingBox()).y, at.y);
    assert((await p.getByRole("button", { name: "Next note" }).boundingBox()).y >= arrow.y);
    await shot("other-note");
    await click("Previous note");
    await p.locator("#explain summary").click();
    await p.setViewportSize({ width: 390, height: 844 });
    await p.locator("#explain summary").click();
    await shot("narrow");
    await p.locator("#explain summary").click();
    await checkCitation("first");
    await shot("narrow-older");
    await p.setViewportSize({ width: 1366, height: 900 });
    await click("Resolve question");
    await fill("actor", "Owner");
    await fill("answer", "Use 250 ms · CR-26");
    await submit("Save decision");
    assert.equal(await p.locator("[data-action=review]").count(), 1);
    await shot("resolved");
    // A plain observation takes a response, and the reader stays on its note.
    await click("Next note");
    await click("Respond");
    await fill("actor", "Mel");
    await fill("text", "The C version also released it on failure");
    await submit("Save response");
    // Keyboard focus stays by the note that was answered, not at the top of the page.
    const inNotes = () => p.evaluate(() => !!document.activeElement.closest(".context,#explain"));
    assert.equal(await inNotes(), true);
    const reply = p.locator(".context .reply");
    assert.match(await reply.innerText(), /released it on failure[^]*Response by Mel/);
    assert.match(await p.innerText(".context"), /2 of 3[^]*Cleanup moved/);
    await click("Edit this response");
    await fill("text", "Intended");
    await submit("Save correction");
    assert.match(await reply.innerText(), /^Intended/);
    assert.equal(await inNotes(), true);
    assert.match(await p.innerText(".context"), /2 of 3/);
    assert.equal(await p.locator("[data-action=evidence]").count(), 0);
    await confirm();
    await back();
    await refresh(example);
    assert.equal(await p.locator(".row .tag.done").count(), 3);
    await row("Check loaded");
    await p.reload();
    await p.waitForSelector("[data-action=reopen]");
    await p.selectOption("#compare", "bas12");
    assert.equal(await p.locator("[data-action=reopen]").count(), 1);
    // Correct a saved answer and a finding while the sign-off stands.
    await click("Edit review");
    await shot("edit-list");
    await p.locator("dialog button.item").filter({ hasText: "CR-26" }).click();
    assert.equal(await p.inputValue("[name=name]"), "Owner");
    assert.equal(await p.inputValue("[name=text]"), "Use 250 ms · CR-26");
    await fill("text", "Use 250 ms · CR-27");
    await fill("actor", "Lee");
    await shot("edit-answer");
    await submit("Save correction");
    await p.getByText("Review decisions").click();
    assert.match(await p.innerText(".context"), /CR-27 · corrected by Lee/);
    // Beside another note the button is only in a section that a redraw closes. The focus
    // still returns to it.
    await click("Next note");
    assert.equal(await p.locator("[data-arg=\"answer:0\"]").count(), 1);
    await p.getByText("Review decisions").click();
    const answer = p.locator("details [data-arg=\"answer:0\"]");
    await answer.click();
    await fill("text", "Use 250 ms · CR-28");
    await submit("Save correction");
    await p.locator("dialog").waitFor({ state: "hidden" });
    assert.ok(await answer.evaluate((el) => el.checkVisibility() && el === document.activeElement));
    await action("Record a finding");
    await fill("text", "Wrong tset");
    await submit("Save finding");
    await click("1 finding or evidence entry");
    await click("Edit finding 1");
    await fill("text", "Wrong test");
    await submit("Save correction");
    await click("1 finding or evidence entry");
    assert.match(await p.innerText("dialog"), /Corrected by Lee\s+Wrong test/);
    await shot("evidence");
    await click("Edit finding 1");
    await p.check("[name=withdraw]");
    await submit("Save correction");
    assert.equal(await p.locator("[data-action=evidence]").count(), 0);
    assert.equal(await p.locator("[data-action=reopen]").count(), 1);
    // Reopening fills in the earlier answer instead of discarding it.
    await click("Reopen review");
    await fill("actor", "Lee");
    await submit("Reopen");
    await click("Resolve question");
    assert.equal(await p.inputValue("[name=answer]"), "Use 250 ms · CR-28");
    await shot("answer-again");
    await submit("Save decision");
    await click("Mark reviewed & next");
    await submit("Confirm review");
    await back();
    await row("Check loaded");
    await p.selectOption("#compare", "bas12");
    await p.locator("[data-ref=first] .file").click();
    await fill("actor", "Lee");
    await submit("Make primary");
    assert.match(JSON.stringify(await p.evaluate(() => selected().history)), /Primary changed by Lee/);
    assert.deepEqual(await shownVersions(), ["bas12", "ht"]);
    await shot("changed-primary");
    await p.locator("#explain summary").click();
    await checkCitation("latest");
    await back();
    await click("Projects");
    await inDialog("New project");
    await fill("name", "Customer fixture");
    await submit("Create project");
    await shot("empty");
    await click("Add tests");
    await fill("group", "Signals");
    await fill("names", "USB echo\nCheck interlock");
    await submit("Add to checklist");
    await row("USB echo");
    await click("Add code");
    await fill("intent", "Check reply after initialization.");
    // The history names whoever changed the test. The next form remembers them.
    await fill("actor", "Alex");
    await submit("Save changes");
    assert.equal(await p.locator("[data-action=review]").count(), 0);
    await click("Add code");
    for (const k of ["legacy", "target"]) {
        await fill(k + "File", k + ".cs");
        await fill(k + "Revision", "rev-1");
        await fill(k + "Text", '\nWait(200);\nRead("' + "long_parameter".repeat(8) + '");');
    }
    await submit("Save changes");
    const original = await p.evaluate(() => structuredClone(selected()));
    await action("Edit test and setup");
    assert.match(await p.inputValue("[name=legacyText]"), /^\nWait/);
    await submit("Save changes");
    assert.deepEqual(await p.evaluate(() => selected()), original);
    await action("Edit test and setup");
    await fill("intent", "Updated note");
    await submit("Save changes");
    assert.deepEqual(await p.evaluate(() => selected().refs), original.refs);
    await shot("manual");
    assert.equal(await p.locator("[data-action=addColumn]").count(), 0);
    await p.setViewportSize({ width: 390, height: 844 });
    await shot("manual-mobile");
    await action("Add earlier rewrite");
    await fill("extraFile", "old.bas");
    await fill("extraRevision", "2012");
    await fill("extraText", "WAIT 250");
    await fill("actor", "Nina");
    await submit("Add reference");
    // Another file of the primary revision belongs to it already.
    await action("Add earlier rewrite");
    await fill("extraFile", "setup.bas");
    await fill("extraRevision", "rev-1");
    await fill("extraText", "INIT");
    await fill("actor", "Nina");
    await submit("Add reference");
    for (const [name, offered] of [["setup.bas", 0], ["old.bas", 1]]) {
        const id = await p.evaluate((name) => selected().refs.find((e) => e.file === name).id, name);
        await p.evaluate((id) => act("ref", id), id);
        assert.equal(await p.getByRole("button", { name: "Make primary" }).count(), offered, name);
        await close();
    }
    await click("+ Column");
    assert.deepEqual(await shownVersions(), ["legacy rev-1", "legacy 2012", "target rev-1"]);
    await shot("manual-mobile-three");
    await click("Hide comparison source");
    await p.selectOption("#compare", { label: "2012" });
    await shot("manual-mobile-extra");
    await p.setViewportSize({ width: 1366, height: 900 });
    await action("Flag a question");
    await fill("owner", "Nina");
    await fill("text", "Confirm framing");
    await fill("actor", "Nina");
    await submit("Save question");
    await click("Resolve question");
    await fill("actor", "Nina");
    await fill("answer", "8N1 · guide 1");
    await submit("Save decision");
    await confirm();
    await p.reload();
    await p.waitForSelector(".row .tag.done");
    await refresh(example);
    await row("Check loaded");
    await click("Resolve question");
    await fill("actor", "Nina");
    await fill("answer", "CR-26");
    await submit("Save decision");
    await confirm();
    await p.reload();
    await p.waitForSelector(".row");
    const total = await p.locator("#list .row").count();
    await p.fill("#search", "USB");
    const shown = await p.locator("#list .row").count();
    assert.ok(shown < total);
    assert.equal(await p.innerText('#showing[role="status"]'), "Showing " + shown + " of " + total);
    await shot("filtered");
    const handoff = await download("Download full checklist handoff · Text");
    assert(
        handoff.includes("analog.pair") &&
            handoff.includes("Nina") &&
            handoff.includes("OPEN") &&
            handoff.includes("CR-26"),
    );
    fs.writeFileSync(path.join(output, "handoff.txt"), handoff);
    const backup = JSON.parse(await download("Download project backup · JSON"));
    await restore(backup);
    assert.equal(await p.locator(".row .tag.done").count(), 2);
    await shot("restored");
    const bad = structuredClone(example);
    bad.tests[1].approved = true;
    await refresh(bad, false);
    assert.match(await p.innerText(".dialogError"), /Unexpected field/);
    await close();
    assert.equal(await p.locator(".row .tag.done").count(), 2);
    const next = structuredClone(example);
    next.tests[0].notes[0].impact = "New uncertainty";
    next.tests[0].name = "<img src=x onerror=alert()>";
    await refresh(next);
    assert.equal(await p.locator("img").count(), 0);
    assert.equal(await p.locator(".row .tag.done").count(), 1);
    await shot("refreshed");
    await click("Projects");
    await p.locator("dialog button.item").filter({ hasText: "Fixture acceptance" }).first().click();
    await row("Check standby");
    await confirm();
    await row("Initialize switch");
    await action("Edit test and setup");
    await fill("config", "J4 · revised");
    await submit("Save changes");
    await back();
    await shot("setup-changed");
    assert.equal(await p.locator(".row .tag.done").count(), 0);
    await row("Initialize switch");
    await confirm();
    await back();
    assert.equal(await p.locator(".row .tag.again").count(), 2);
    await shot("setup-reviewed");
    const duplicate = structuredClone(example);
    duplicate.project = "repeated";
    duplicate.tests[0].name = "Parallel findings";
    duplicate.tests[0].notes[1].title = duplicate.tests[0].notes[0].title;
    duplicate.tests[0].notes[1].kind = "conflict";
    await refresh(duplicate);
    await row("Parallel findings");
    await click("Resolve 2 questions");
    assert.match(await p.innerText("dialog"), /250 ms/);
    await fill("actor", "Nina");
    await fill("answer", "Use 250 ms");
    await submit("Save decision");
    await p.reload();
    await click("Resolve question");
    assert.match(await p.innerText("dialog"), /finally/);
    await shot("second-question");
    await close();
    await click("Answer this conflict");
    assert.match(await p.innerText("dialog"), /finally/);
    await close();
    assert.equal(await p.locator("[data-action=review]").count(), 0);
    await back();
    duplicate.tests[0].notes = [];
    duplicate.sources[0].revision = "py-25";
    duplicate.tests[0].excerpts[0].file = "other.py";
    await refresh(duplicate);
    await row("Parallel findings");
    await click("Resolve 2 questions");
    assert.match(await p.innerText("dialog"), /Previous draft/);
    assert.match(await p.innerText("dialog"), /2024\/analog.py @ py-24.3 L4–6/);
    await shot("prior-sources");
    await close();
    await back();
    // Marks beside the scroll bar lead to every cited section of a long file.
    const long = structuredClone(example);
    long.project = "long-file";
    long.tests = [long.tests[0]];
    const [spread] = long.tests;
    spread.name = "Long file";
    const wideText = Array.from({ length: 280 }, (_, i) => "Step(" + (i + 1) + ");").join("\n");
    const side = spread.excerpts.find((e) => e.source === "ht");
    Object.assign(side, { from: 1, to: 280, text: wideText });
    const cites = (...ranges) => ranges.map(([from, to]) => ({ excerpt: side.id, from, to }));
    spread.notes = [
        { ...spread.notes[0], citations: cites([20, 24], [150, 150], [260, 270]) },
        { ...spread.notes[0], title: "Another", citations: cites([200, 205]) },
    ];
    await refresh(long);
    await row("Long file");
    const rail = p.locator("[data-version=ht] .rail");
    const spots = () =>
        rail.locator("button").evaluateAll((all) => all.map((el) => [el.className, el.title]));
    assert.deepEqual(await spots(), [
        ["mark-lit", "Go to L20–24"],
        ["mark-lit", "Go to L150"],
        ["mark-other", "Go to L200–205 · Cited by note 2"],
        ["mark-lit", "Go to L260–270"],
    ]);
    const inView = (number) =>
        p.locator('[data-version=ht] [data-line="' + number + '"]').evaluate((el) => {
            const code = el.closest(".code").getBoundingClientRect(),
                line = el.getBoundingClientRect();
            const header = el.closest("section").querySelector(".filehead").getBoundingClientRect();
            return line.top >= Math.max(code.top, header.bottom) && line.bottom <= code.bottom;
        });
    assert.deepEqual([await inView(20), await inView(260)], [true, false]);
    await shot("scroll-marks");
    await rail.locator("button").last().click();
    assert.deepEqual([await inView(20), await inView(260)], [false, true]);
    // Each mark sits at the same share of the strip as its lines have of the code.
    const drift = () =>
        rail.evaluate((el) => {
            const code = el.previousElementSibling,
                box = el.getBoundingClientRect();
            return Math.max(
                ...[...el.children].map((mark) => {
                    const line = code.querySelector('[data-line="' + mark.dataset.arg.split(" ")[1] + '"]');
                    const share = (mark.getBoundingClientRect().top - box.top) / box.height;
                    return Math.abs(share - line.offsetTop / code.scrollHeight);
                }),
            );
        });
    assert((await drift()) < 0.005);
    await p.setViewportSize({ width: 700, height: 600 });
    await p.waitForTimeout(100);
    assert((await drift()) < 0.005);
    await p.setViewportSize({ width: 1366, height: 900 });
    await click("Next note");
    assert.equal((await spots()).filter(([kind]) => kind === "mark-lit").length, 1);
    assert.equal(await inView(200), true);
    // Panes that show everything have no strip.
    assert.equal(await p.locator("[data-version]:not([data-version=ht]) .rail").isVisible(), false);
    await back();
    // Several HardwareTest functions from two files face one original.
    const wide = structuredClone(example);
    wide.project = "several-targets";
    wide.tests = [wide.tests[1]];
    const [only] = wide.tests;
    only.name = "Several targets";
    only.excerpts = only.excerpts.filter((e) => ["pair", "target"].includes(e.id));
    only.excerpts.push({ ...example.tests[0].excerpts.find((e) => e.id === "port"), id: "loaded" });
    only.excerpts.push({
        id: "publish",
        source: "ht",
        file: "product/Results.cs",
        symbol: "Publish",
        from: 8,
        to: 9,
        text: "void Publish(string name, double value, string unit)\n    => Rows.Add(new(name, value, unit));",
        sha256: "a".repeat(64),
    });
    only.notes = [
        {
            ...only.notes[1],
            citations: [
                { excerpt: "pair", from: 13, to: 14, match: 1 },
                { excerpt: "target", from: 19, to: 20, match: 1 },
                { excerpt: "publish", from: 9, to: 9, match: 1, quote: "Rows.Add" },
            ],
        },
    ];
    await refresh(wide);
    await row("Several targets");
    const right = p.locator("[data-version=ht] section");
    assert.deepEqual(
        await right.evaluateAll((all) => all.map((el) => [el.dataset.ref, !!el.querySelector("pre")])),
        [
            ["target", true],
            ["loaded", false],
            ["publish", true],
        ],
    );
    assert.deepEqual(await right.locator(".file small").allInnerTexts(), [
        "MeasurePair · L14–21",
        "LoadedOutput · L1–12",
        "Publish · L8–9",
    ]);
    assert.deepEqual(await p.locator("[data-ref=pair] .remark button").allInnerTexts(), [
        "Analog.cs L19–20",
        "Results.cs L9",
    ]);
    await shot("several-targets");
    await click("Mark reviewed & next");
    assert.deepEqual(await p.locator("dialog .signed li").allInnerTexts(), [
        "2024/analog.py · measure_pair · L11–15",
        "product/Analog.cs · MeasurePair · L14–21",
        "product/Analog.cs · LoadedOutput · L1–12",
        "product/Results.cs · Publish · L8–9",
    ]);
    assert.match(await p.innerText("dialog .asks"), /owner of capture\.py/);
    await shot("sign-off");
    await close();
    await click("Respond");
    await shot("respond");
    await fill("actor", "Mel");
    await fill("text", "Confirmed with the owner");
    await submit("Save response");
    await shot("responded");
    await click("Mark reviewed & next");
    assert.equal(await p.locator("dialog .asks").count(), 0);
    await close();
    await back();
    only.excerpts.find((e) => e.id === "publish").file = "product/OtherResults.cs";
    await refresh(wide);
    await row("Several targets");
    await click("Mark reviewed & next");
    assert.match(await p.innerText("dialog .asks"), /owner of capture\.py/);
    await close();
    await back();
    const stale = await ctx.newPage();
    await stale.goto(url);
    await click("Add tests", stale);
    await stale.fill("[name=names]", "Conflicting edit");
    await click("Add tests");
    await fill("names", "Saved by first tab");
    await submit("Add to checklist");
    await click("Add to checklist", stale);
    await stale.waitForSelector(".dialogError");
    assert.match(await stale.innerText(".dialogError"), /Another tab/);
    // A project opened before that save cannot be exported as if it were complete.
    await click("Close dialog", stale);
    for (const name of ["Download project backup · JSON", "Download Excel workbook"]) {
        await click("Export", stale);
        await click(name, stale);
        await stale.locator("dialog,#toast,#notice", { hasText: /Another tab saved this work/ }).first().waitFor();
        await stale.keyboard.press("Escape");
    }
    await stale.reload();
    await stale.waitForSelector(".row");
    assert.match(await stale.innerText("body"), /Saved by first tab/);
    assert.doesNotMatch(await stale.innerText("body"), /Conflicting edit/);
    await p.evaluate(() => {
        store.save = async () => {
            throw Error("Storage full");
        };
    });
    await click("Add tests");
    await fill("names", "Unsaved row");
    await click("Add to checklist");
    assert.match(await p.innerText(".dialogError"), /Storage full/);
    assert.equal(await p.inputValue("[name=names]"), "Unsaved row");
    await close();
    assert.doesNotMatch(await p.innerText("body"), /Unsaved row/);
    await p.reload();
    await p.waitForSelector(".row");
    await p.keyboard.press("Tab");
    assert.equal(await p.evaluate(() => document.activeElement.dataset.action), "import");
    await p.keyboard.press("Enter");
    await p.waitForSelector("dialog[open]");
    await p.keyboard.press("Escape");
    // A lasting warning stays when it replaces one that goes away once something works.
    await p.evaluate(async () => {
        await welcome();
        notice("Could not reopen the last project.", true);
        store.put = async () => {
            throw Error("Storage full");
        };
    });
    await p.getByRole("button", { name: "Explore the example" }).click();
    await p.waitForSelector(".row");
    assert.match(await p.innerText("#notice"), /Local save failed.*Storage full/);
    assert.deepEqual(errors, []);
}
(async () => {
    const browser = await chromium.launch({ executablePath: process.env.CHROMIUM || undefined });
    try {
        await run(browser, "written");
        // Each part has its own browser context and storage, so they can run together.
        await Promise.all([run(browser, "collections"), run(browser, "projects"), run(browser, "tabs")]);
        await run(browser, "linked");
        await run(browser, "legacy");
        await run(browser, "recovery");
        await run(browser, "manual");
        await run(browser, "reports");
        await run(browser, "storage");
        await run(browser, "firstsave");
        await run(browser, "importread");
        await run(browser, "switchread");
        await run(browser, "createread");
        await run(browser, "startread");
        await run(browser, "renameread");
        await run(browser, "projectrename");
        await run(browser, "deleteread");
        await run(browser, "drafts");
        await run(browser, "twindrafts");
        await run(browser, "copyclash");
        await run(browser, "copyinvalid");
        await run(browser, "copyswap");
        await run(browser, "foreignfile");
        await run(browser, "foreignarray");
        await run(browser, "copyids");
        await run(browser, "updateids");
        await run(browser, "manualowner");
        await run(browser, "manualnamesake");
        await run(browser, "manualnamesakeentry");
        await run(browser, "manualnamesakedraft");
        await run(browser, "manualnamesakedraftentry");
        await run(browser, "manualnamesakedraftmenu");
        await run(browser, "manualnamesakepair");
        await run(browser, "manualnamesakedraftpair");
        await run(browser, "manualnamesakecase");
        await run(browser, "manualnamesakedraftcase");
        await run(browser, "manualnamesakecopy");
        await run(browser, "manualnamesakedraftcopy");
        await run(browser, "manualnamesakedraftid");
        await run(browser, "manualnamesakeblankcopy");
        await run(browser, "manualnamesakedraftidblankcopy");
        await run(browser, "manualnamesakedraftidfullblankcopy");
        await run(browser, "manualnamesakedraftidrenameblank");
        await run(browser, "manualnamesakerenameblank");
        await run(browser, "manualnamesakeoldcopy");
        await run(browser, "manualnamesakedraftidoldcopy");
        await run(browser, "manualnamesakedraftidfresh");
        await run(browser, "manualnamesakedraftidboundoldcopy");
        await run(browser, "manualnamesakedraftidforkcopy");
        await run(browser, "manualnamesakedraftidlooseforkcopy");
        await run(browser, "manualnamesakedraftduplicate");
        await run(browser, "manualnamesakepopulated");
        await run(browser, "manualnamesakedraftpopulated");
        await run(browser, "manualnamesakepopulatedcopy");
        await run(browser, "manualnamesakedraftpopulatedcopy");
        await run(browser, "manualnamesakemicro");
        await run(browser, "manualnamesakedraftunicode");
        await run(browser, "manualnamesakeshadowcase");
        await run(browser, "manualnamesakedraftshadowcase");
        await run(browser, "manualnamesakeoldshadowcase");
        await run(browser, "manualnamesakedraftoldshadowcase");
        await run(browser, "manualnamesakeaccentshadowcase");
        await run(browser, "manualnamesakespaceshadowcase");
        await run(browser, "accentoccupied");
        await run(browser, "spacedtwins");
        await run(browser, "savedtwins");
        await run(browser, "orphantwins");
        await run(browser, "attachsigned");
        await run(browser, "attachsignedreverse");
        await run(browser, "copyactions");
        await run(browser, "manualfolder");
        await run(browser, "manualfolderreverse");
        await run(browser, "manualfolderdated");
        await run(browser, "manualfolderrenamed");
        await run(browser, "manualfolderrenamedduplicate");
        await run(browser, "manualfolderconflict");
        await run(browser, "manualfolderconflictduplicate");
        await run(browser, "manualunits");
        await run(browser, "manualemptyname");
        await run(browser, "manualblanksnapshot");
        await run(browser, "blankexpected");
        await run(browser, "blankwithdraw");
        await run(browser, "blankdraft");
        await run(browser, "blanktransition");
        await run(browser, "blankloose");
        await run(browser, "blankcollected");
        await run(browser, "blankpacked");
        await run(browser, "missinglink");
        await run(browser, "staleprojectcopy");
        await run(browser, "stalequestion");
        await run(browser, "twinsetup");
        await run(browser, "unicodebook");
        await run(browser, "singleexports");
        await run(browser, "longexports");
        await run(browser, "prefixexports");
        await run(browser, "signexports");
        await run(browser, "unicodemenus");
        await run(browser, "wrappedheader");
        await run(browser, "stalecursor");
        await run(browser, "stalelistingcopy");
        await run(browser, "stalemissingcopy");
        await run(browser, "manualfolderduplicate");
        await run(browser, "manualolder");
        await run(browser, "manualreverse");
        await run(browser, "manualcopy");
        await run(browser, "identity");
        await run(browser, "progress");
        await run(browser, "skip");
        await run(browser, "renameprogress");
        await run(browser, "staleprogress");
        await run(browser, "swapsign");
        await run(browser, "removesign");
        await run(browser, "renamesign");
        await run(browser, "auditorsign");
        await run(browser, "deletesign");
        await run(browser, "helddraft");
        await run(browser, "heldbackup");
        await run(browser, "batchdraft");
        await run(browser, "batchbackup");
        await run(browser, "renamedraftfile");
        await run(browser, "renamebackupfile");
        await run(browser, "draftidfile");
        await run(browser, "incomingdraftfile");
        for (const part of ["exactdraft", "exactbackup", "pendingdraft", "pendingbackup"]) await run(browser, part);
        await run(browser, "suffixbackup");
        await run(browser, "savedsuffixbackup");
        await run(browser, "custombackup");
        await run(browser, "savedcustombackup");
        await run(browser, "generatedbackup");
        await run(browser, "generatedincoming");
        await run(browser, "generatedsecondary");
        await run(browser, "secondarybackupfile");
        await run(browser, "reuseddraft");
        await run(browser, "reusedbackup");
        await run(browser, "reusedoriginalbackup");
        await run(browser, "reusedoriginalbackupcopy");
        await run(browser, "reusedoriginalbackupmanualcopy");
        await run(browser, "reusedoriginalbackupmanualupdate");
        await run(browser, "reusedoriginalbackupfullcopy");
        await run(browser, "reusedoriginalbackupsecondarycopy");
        await run(browser, "reusedoriginalbackupmanualforkcopy");
        await run(browser, "reusedid");
        await run(browser, "incomingbackupfile");
        await run(browser, "importtitle");
        await run(browser, "staleoverview");
        await run(browser, "stalesuite");
        await run(browser, "stalealone");
        await run(browser, "stalemember");
        await run(browser, "staleattach");
        await run(browser, "siblingsign");
        await run(browser, "copymatch");
        await run(browser, "copygap");
        await run(browser, "copydraft");
        await run(browser, "manualplacement");
        await run(browser, "manualcarry");
        await run(browser, "loosematch");
        await run(browser, "blankcopy");
        await run(browser, "unrelatedcopy");
        await run(browser, "matches");
        await run(browser, "unsignedmatch");
        await run(browser, "draftmatch");
        await run(browser, "filematch");
        await run(browser, "entrymatch");
        await run(browser, "entryid");
        await run(browser, "jsonid");
        await run(browser, "foreignid");
        await run(browser, "swappedids");
        await run(browser, "restoredids");
        await run(browser, "restorededit");
        await run(browser, "shiftedids");
        await run(browser, "sharedshift");
        await run(browser, "sharedtie");
        await run(browser, "sharedlocal");
        await run(browser, "sharedfork");
        await run(browser, "sharedpeer");
        await run(browser, "sharedboth");
        await run(browser, "originalsign");
        await run(browser, "originalwithdraw");
        await run(browser, "originaltie");
        await run(browser, "stalesign");
        await run(browser, "stalewithdraw");
        await run(browser, "batchsign");
        await run(browser, "batchwithdraw");
        await run(browser, "batchempty");
        await run(browser, "plainboards");
        await run(browser, "plainboardsfolder");
        await run(browser, "batchdownloads");
        await run(browser, "batchexpected");
        await run(browser, "batchfresh");
        await run(browser, "batchfreshwithdraw");
        await run(browser, "batchfreshpartial");
        await run(browser, "batchfreshpeerwithdraw");
        await run(browser, "batchfreshentry");
        await run(browser, "batchfreshentrywithdraw");
        await run(browser, "batchfreshentryalias");
        await run(browser, "batchfreshentryaliaswithdraw");
        await run(browser, "batchfreshentrycopy");
        await run(browser, "batchfreshentrynamed");
        await run(browser, "batchfreshplain");
        await run(browser, "batchpacked");
        await run(browser, "batchloose");
        await run(browser, "batchblank");
        await run(browser, "mixedsign");
        await run(browser, "mixedwithdraw");
        await run(browser, "mixedemptysign");
        await run(browser, "mixedemptywithdraw");
        await run(browser, "mixedforksign");
        await run(browser, "mixedforkwithdraw");
        await run(browser, "mixedpeersign");
        await run(browser, "mixedpeerwithdraw");
        await run(browser, "mixedtemplatesign");
        await run(browser, "mixedtemplatewithdraw");
        await run(browser, "mixedemptyownsign");
        await run(browser, "mixedemptyownwithdraw");
        await run(browser, "mixedforkownsign");
        await run(browser, "mixedforkownwithdraw");
        await run(browser, "mixedpeerdistinctsign");
        await run(browser, "mixedpeerdistinctwithdraw");
        await run(browser, "mixedsnapshotsign");
        await run(browser, "mixedsnapshotwithdraw");
        await run(browser, "mixedabsentsign");
        await run(browser, "mixedabsentwithdraw");
        await run(browser, "mixedabsenttemplatesign");
        await run(browser, "mixedabsenttemplatewithdraw");
        await run(browser, "mixedrenamedpeer");
        await run(browser, "mixedrenamedwithdraw");
        await run(browser, "mixedloosewithdraw");
        await run(browser, "mixednumbered");
        await run(browser, "mixedsamewithdraw");
        await run(browser, "backuptie");
        await run(browser, "backupfork");
        await run(browser, "relistedtie");
        await run(browser, "relistedfork");
        await run(browser, "attachedboards");
        await run(browser, "renamedboards");
        await run(browser, "boardcollision");
        await run(browser, "renamedreturn");
        await run(browser, "unchangedreturn");
        await run(browser, "signedcollision");
        await run(browser, "backupfirst");
        await run(browser, "peeroccupies");
        await run(browser, "renumberedreturn");
        await run(browser, "twolabels");
        await run(browser, "shiftolder");
        await run(browser, "samename");
        await run(browser, "wrongkey");
        await run(browser, "renamedkey");
        await run(browser, "peerkey");
        await run(browser, "shadowkey");
        await run(browser, "wrongreference");
        await run(browser, "oldlabel");
        await run(browser, "sharedtemplate");
        await run(browser, "localrename");
        await run(browser, "namesonly");
        await run(browser, "emptyreference");
        await run(browser, "deeptemplate");
        await run(browser, "blanktemplate");
        await run(browser, "formertemplate");
        await run(browser, "firstblank");
        await run(browser, "firstempty");
        await run(browser, "firstsetup");
        await run(browser, "matchingtemplate");
        await run(browser, "inlinefirst");
        await run(browser, "firstfinding");
        await run(browser, "partialtemplate");
        await run(browser, "omitted");
        await run(browser, "relayed");
        await run(browser, "solocopy");
        await run(browser, "solocopybatch");
        await run(browser, "restoreddraft");
        await run(browser, "bareid");
        await run(browser, "baremanual");
        await run(browser, "manualsibling");
        await run(browser, "unlistedid");
        await run(browser, "loosepower");
        await run(browser, "batchids");
        await run(browser, "sameproject");
        await run(browser, "differentids");
        await run(browser, "threefiles");
        await run(browser, "loosearray");
        await run(browser, "damagedrow");
        await run(browser, "longretry");
        await run(browser, "secondaryid");
        await run(browser, "standaloneid");
        await run(browser, "freshloose");
        await run(browser, "loosechoice");
        await run(browser, "literalkey");
        await run(browser, "reservedid");
        await run(browser, "reservedname");
        await run(browser, "unreadkey");
        await run(browser, "unreadid");
        await run(browser, "unreadname");
        await run(browser, "unreadspaces");
        await run(browser, "unreadaccent");
        await run(browser, "clashsiblings");
        await run(browser, "localname");
        await run(browser, "splitfiles");
        await run(browser, "emptyfile");
        await run(browser, "unlisted");
        await run(browser, "refusedowner");
        await run(browser, "onlypair");
        await run(browser, "literalpair");
        await run(browser, "backuppair");
        await run(browser, "notekey");
        await run(browser, "topfield");
        await run(browser, "wrappedkey");
        await run(browser, "filewrapper");
        await run(browser, "encodedwrapper");
        await run(browser, "customwrapper");
        await run(browser, "cutwrapper");
        await run(browser, "draftwrapper");
        await run(browser, "countwrapper");
        await run(browser, "fieldkeys");
        await run(browser, "fieldgaps");
        await run(browser, "fieldalias");
        await run(browser, "tableref");
        await run(browser, "sharedtable");
        await run(browser, "cellrefs");
        await run(browser, "cellids");
        await run(browser, "wrappedcell");
        await run(browser, "fragmentcell");
        await run(browser, "namedcell");
        await run(browser, "encodedcell");
        await run(browser, "topref");
        await run(browser, "filemeta");
        await run(browser, "zerometa");
        await run(browser, "formatmeta");
        await run(browser, "badtext");
        await run(browser, "blankfile");
        await run(browser, "invalidfile");
        await run(browser, "duplicatefile");
        await run(browser, "fragmentid");
        await run(browser, "savedgap");
        await run(browser, "foreigngap");
        await run(browser, "nestedfragment");
        await run(browser, "pathmeta");
        await run(browser, "lateconflict");
        await run(browser, "directfragment");
        await run(browser, "duplicatestem");
        await run(browser, "tableduplicate");
        await run(browser, "coverage");
        await run(browser, "tablegap");
        await run(browser, "listedcopy");
        await run(browser, "keyedmanual");
        await run(browser, "partialmanual");
        await run(browser, "partialkeys");
        await run(browser, "partialempty");
        await run(browser, "partialdamage");
        await run(browser, "partialpeer");
        await run(browser, "partialforeign");
        await run(browser, "partialgap");
        await run(browser, "partialcase");
        await run(browser, "partialsource");
        await run(browser, "partialbatch");
        await run(browser, "partialfinding");
        await run(browser, "partialdraft");
        await run(browser, "partialcross");
        await run(browser, "partialwithdraw");
        await run(browser, "partiallabel");
        await run(browser, "partialthird");
        await run(browser, "partialspare");
        await run(browser, "partialclone");
        await run(browser, "partialalias");
        await run(browser, "partiallocal");
        await run(browser, "partialnewer");
        await run(browser, "partialupper");
        await run(browser, "partialsnapshot");
        await run(browser, "partialonly");
        await run(browser, "partialordinal");
        await run(browser, "draftspare");
        await run(browser, "draftmanual");
        await run(browser, "manualretry");
        await run(browser, "manualretrycopy");
        await run(browser, "manualretrylocal");
        await run(browser, "manualretrycase");
        await run(browser, "statuslabels");
        await run(browser, "tablepriority");
        await run(browser, "historyversion");
        await run(browser, "backuplevel");
        await run(browser, "flagkey");
        await run(browser, "editfields");
        await run(browser, "firstdraft");
        await run(browser, "firstpeer");
        await run(browser, "firstsimilar");
        await run(browser, "firstbackup");
        await run(browser, "copyid");
        await run(browser, "blankmatch");
        await run(browser, "longmatch");
        await run(browser, "batchmatch");
        await run(browser, "idrename");
        await run(browser, "namerename");
        await run(browser, "details");
        await run(browser, "twindetails");
        await run(browser, "cancel");
        await run(browser, "paired");
        // On its own, so its times mean something.
        await run(browser, "large");
        console.log(
            "PASS · offline browser workflow, collections, review persistence, refresh, filtered handoff, rollback, stale tab, keyboard",
        );
    } finally {
        await browser.close();
    }
})();
