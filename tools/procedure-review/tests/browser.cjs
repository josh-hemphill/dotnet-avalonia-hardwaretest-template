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
async function run(browser) {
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
        await inDialog("Open a draft or backup");
        await p.setInputFiles("[name=file]", pack(data));
        await inDialog("Open");
        await submit("Restore as copy");
    }
    // First launch offers a choice. Nothing is stored until the reviewer makes one.
    await p.goto(url);
    await p.waitForSelector("button.choice");
    assert.equal(await p.locator("button.choice").count(), 3);
    assert.equal((await p.evaluate(() => store.read())).length, 0);
    await shot("start");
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
    assert.equal(await p.locator(".panes article").count(), 2);
    assert.equal(await p.locator("details[open]").count(), 0);
    await p.locator("#explain summary").click();
    const checkCitation = async (id) => {
        const refs = example.tests[0].excerpts;
        const e = refs.find((x) => x.id === id);
        const loc = example.tests[0].notes[id === "caller" ? 1 : 0].citations.find((c) => c.excerpt === id);
        const source = example.sources.find((x) => x.id === e.source);
        const name = source.name + " · L" + loc.from + (loc.to === loc.from ? "" : "–" + loc.to);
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
    await shot("older");
    await checkCitation("guide");
    await shot("guide");
    await click("Next note");
    await checkCitation("caller");
    await shot("second-excerpt");
    await click("Previous note");
    await click("Hide additional source");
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
    await confirm();
    await back();
    await refresh(example);
    assert.equal(await p.locator(".row .tag.done").count(), 3);
    await row("Check loaded");
    await p.reload();
    await p.waitForSelector("[data-action=reopen]");
    await p.selectOption("#compare", "first");
    assert.equal(await p.locator("[data-action=reopen]").count(), 1);
    await p.locator("[data-ref=first] .file").click();
    await submit("Make primary");
    assert.equal(await p.locator("article").first().getAttribute("data-ref"), "first");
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
    await p.setViewportSize({ width: 390, height: 844 });
    await shot("manual-mobile");
    await action("Add earlier rewrite");
    await fill("extraFile", "old.bas");
    await fill("extraRevision", "2012");
    await fill("extraText", "WAIT 250");
    await submit("Add reference");
    await p.selectOption("#compare", { label: "2012 · old.bas" });
    await shot("manual-mobile-extra");
    await p.setViewportSize({ width: 1366, height: 900 });
    await action("Flag a question");
    await fill("owner", "Nina");
    await fill("text", "Confirm framing");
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
    await p.fill("#search", "USB");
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
    await stale.reload();
    await stale.waitForSelector(".row");
    assert.match(await stale.innerText("body"), /Saved by first tab/);
    assert.doesNotMatch(await stale.innerText("body"), /Conflicting edit/);
    await p.evaluate(() => {
        store.put = async () => {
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
    assert.deepEqual(errors, []);
    console.log(
        "PASS · offline browser workflow, review persistence, refresh, filtered handoff, rollback, stale tab, keyboard",
    );
}
(async () => {
    const browser = await chromium.launch({ executablePath: process.env.CHROMIUM || undefined });
    try {
        await run(browser);
    } finally {
        await browser.close();
    }
})();
