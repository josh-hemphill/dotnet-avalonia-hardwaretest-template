const { test } = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const os = require("node:os");
const crypto = require("node:crypto");
const { spawnSync } = require("node:child_process");
const extract = require("../extract.cjs");
const build = require("../build.cjs");
const validate = require("../validate.js");
const schema = require("../review.schema.json");
const M = require("../src/model.js")(validate, schema);
const files = require("../src/files.js");
const fixtures = path.join(__dirname, "../fixtures");
const plan = () => structuredClone(require("../example.plan.json"));
const packet = () => JSON.parse(extract(plan(), fixtures));
const sample = () => {
    const p = M.project("Fixture");
    M.apply(p, { type: "import", data: packet() });
    return p;
};
const answer = (p, id = 1) =>
    M.apply(p, { type: "resolve", id, index: 0, actor: "Sam", answer: "Reviewed CR-12" });
const approve = (p, id = 1) => M.apply(p, { type: "review", id, actor: "Mel" });
const edit = (id, depends = [], intent = "worksheet 3") => ({ type: "edit", id, depends, intent });
function manual(id, depends = [], name = "Meter") {
    const legacy = { file: "meter.py", revision: "v3", text: "read()", from: 18 };
    return {
        ...edit(id, depends),
        name,
        group: "Setup",
        config: "J4",
        legacy,
        target: { ...legacy, file: "Meter.cs" },
    };
}
test("an incomplete manual excerpt names the missing field and source before saving", () => {
    const p = M.project("Bench");
    M.apply(p, { type: "add", names: ["Meter"], group: "Setup" });
    const saved = structuredClone(p);
    for (const role of ["legacy", "target"])
    for (const [key, field] of [["file", "File and symbol"], ["revision", "Revision"], ["text", "Code excerpt"]]) {
        const cmd = manual(1);
        cmd[role][key] = "  ";
        const section = role === "target" ? "HardwareTest implementation" : "legacy source";
        assert.throws(() => M.apply(p, cmd), { message: "Fill in “" + field + "” for the " + section + "." });
        assert.deepEqual(p, saved);
    }
});
function tmp(t) {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), "ht-review-"));
    t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
    return dir;
}
test("offline build embeds executable source with a matching CSP hash", (t) => {
    const dir = tmp(t);
    build(dir);
    const html = fs.readFileSync(path.join(dir, "index.html"), "utf8");
    const js = html.match(/<script>([\s\S]+)<\/script>/)[1];
    const hash = crypto.createHash("sha256").update(js.replaceAll("\r\n", "\n")).digest("base64");
    assert.ok(html.includes("script-src 'sha256-" + hash + "'"));
    assert.doesNotMatch(html, /<script src=|<link /);
    assert.deepEqual(JSON.parse(fs.readFileSync(path.join(dir, "example.review.json"))), packet());
});
test("the build code covers the template and stylesheet while the CSP hash covers only the script", (t) => {
    const dir = tmp(t), read = fs.readFileSync;
    let changed;
    t.mock.method(fs, "readFileSync", (file, ...args) => {
        const data = read(file, ...args);
        return changed && file === path.join(__dirname, "../src", changed) ? data + "\n" : data;
    });
    const codes = (file) => {
        changed = file;
        build(dir);
        const html = read(path.join(dir, "index.html"), "utf8");
        return { build: html.match(/data-build="([a-f0-9]+)"/)[1], script: html.match(/script-src 'sha256-([^']+)'/)[1] };
    };
    const first = codes();
    for (const file of ["style.css", "page.html"]) {
        const other = codes(file);
        assert.notEqual(other.build, first.build);
        assert.equal(other.script, first.script);
    }
    assert.deepEqual(codes(), first);
});
test("re-extraction checks raw source bytes outside cited ranges and exact supplied text", (t) => {
    const dir = tmp(t),
        root = path.join(dir, "fixtures"),
        review = path.join(dir, "review.json");
    fs.cpSync(fixtures, root, { recursive: true });
    const data = packet();
    const verify = () =>
        spawnSync(process.execPath, [
            path.join(__dirname, "../extract.cjs"),
            path.join(__dirname, "../example.plan.json"),
            root,
            "--verify",
            review,
        ]);
    fs.writeFileSync(review, JSON.stringify(data));
    assert.equal(verify().status, 0);
    const first = data.tests[0].excerpts[2];
    assert.equal(first.text.split("\n")[5 - first.from].trim(), "CALL WaitMs(250)");
    first.text = first.text.replace("250", "205");
    fs.writeFileSync(review, JSON.stringify(data));
    assert.equal(verify().status, 1);
    fs.writeFileSync(review, JSON.stringify(packet()));
    fs.appendFileSync(path.join(root, "2012/load.bas"), "\nExtra line\n");
    assert.equal(verify().status, 1);
});
test("reject invalid input, conflicts, unknown fields, ranges and escaping paths", (t) => {
    for (const mutate of [
        (d) => (d.tests[1].reviewed = true),
        (d) => (d.tests[1].id = d.tests[0].id),
        (d) => (d.tests[0].notes[0].citations[0].to = 88),
        (d) => (d.tests[0].notes[0].citations[0].excerpt = "other"),
        (d) => (d.tests[0].excerpts[0].file = "../file"),
        (d) => (d.tests[0].excerpts[0].file = "C:/foo"),
        (d) => (d.tests[0].excerpts[0].text = "bad"),
        (d) => (d.tests[1].excerpts[0].sha256 = "1".repeat(64)),
        (d) =>
            d.tests[0].excerpts.push({
                ...d.tests[0].excerpts[0],
                id: "clash",
                from: 1,
                to: 1,
                text: "other",
            }),
        (d) => (d.tests[1].notes[1].citations[0].match = 3),
        (d) => (d.tests[1].notes[1].citations[0].match = 0),
        (d) => (d.tests[1].notes[1].citations[0].comment = " "),
        (d) => (d.tests[1].notes[1].citations[0].comment = "two\nlines"),
        (d) => (d.sources[0].role = "target"),
        (d) => (d.sources[0].revision = "x".repeat(1000)),
    ]) {
        const d = packet();
        mutate(d);
        assert.throws(() => validate(d, schema, true));
    }
    const d = plan();
    d.tests[0].excerpts[0].to = 120;
    assert.throws(() => extract(d, fixtures), /file length/);
    if (process.platform !== "win32") {
        const root = tmp(t);
        fs.symlinkSync(fixtures, path.join(root, "linked"));
        d.tests[0].excerpts[0].file = "linked/2024/analog.py";
        assert.throws(() => extract(d, root), /outside source root/);
    }
});
test("invalid UTF-8 identifies the source excerpt file", (t) => {
    const dir = tmp(t), input = plan();
    fs.cpSync(fixtures, dir, { recursive: true });
    const { file } = input.tests[0].excerpts[1];
    fs.writeFileSync(path.join(dir, file), Buffer.from([0xb5]));
    assert.throws(() => extract(input, dir), (err) => err.message.includes(file) && /UTF-8/.test(err.message));
});
test("agent questions require human disposition and review, no-op refresh keeps approvals", () => {
    const p = sample(),
        row = p.tests[0];
    assert.equal(M.primary(row).source, "py24");
    assert.throws(() => approve(p), /settling interval/);
    answer(p);
    assert.equal(M.status(p, row), "To review");
    approve(p);
    assert.equal(M.apply(p, { type: "import", data: packet() }), false);
    assert.equal(row.review.actor, "Mel");
    assert.deepEqual(M.replay(M.record(p)), p);
    const altered = packet();
    altered.tests[1].configuration = "new load";
    M.apply(p, { type: "import", data: altered });
    assert.equal(row.review.actor, "Mel");
    M.apply(p, { type: "primary", id: 1, ref: "first" });
    assert.equal(M.primary(row).source, "bas12");
    assert.equal(M.status(p, row), "Blocked");
    assert.match(M.handoff(p), /Reviewed by Mel/);
    assert.match(M.handoff(p), /CR-12/);
    assert.throws(() => approve(p));
});
test("changed review reopens only affected tests and retains both kinds of concern", () => {
    const p = sample();
    for (const id of [1, 2]) {
        answer(p, id);
        approve(p, id);
    }
    const change = packet();
    change.tests[0].notes = [];
    M.apply(p, { type: "import", data: change });
    assert.equal(M.status(p, p.tests[0]), "Blocked");
    assert.equal(p.tests[1].review.actor, "Mel");
    M.apply(p, { type: "flag", id: 1, owner: "Pat", text: "Verify callback" });
    M.apply(p, { type: "import", data: packet() });
    assert.equal(p.tests[0].questions.length, 2);
    assert.match(M.handoff(p), /OPEN · Pat/);
    assert.deepEqual(M.replay(M.record(p)), p);
});
test("dependent reviews reopen transitively and stale evidence remains separate", () => {
    const p = M.project("Bench");
    M.apply(p, { type: "add", names: ["A", "B", "C", "D"], group: "Rack" });
    assert.throws(() => approve(p), /legacy/);
    for (const id of [1, 2, 3, 4]) {
        M.apply(p, manual(id, id === 1 || id === 4 ? [] : [id - 1]));
        approve(p, id);
    }
    const row = p.tests[2];
    M.apply(p, { type: "evidence", kind: "Mock", text: "Run 123", id: 3 });
    assert.throws(() => M.apply(p, manual(1, [3])), /cycle/);
    assert.equal(M.apply(p, manual(1)), false);
    M.apply(p, manual(1, [], "Changed"));
    assert.equal(M.status(p, row), "Blocked");
    assert.ok(p.tests[3].review);
    assert.throws(() => approve(p, 2), /setup first/);
    approve(p, 1);
    approve(p, 2);
    assert.equal(M.status(p, row), "Recheck");
    assert.match(M.handoff(p), /Previous Mock/);
    M.apply(p, { type: "older", id: 3, file: "old.c", from: 1, text: "wait()", revision: "v1" });
    assert.equal(M.primary(row).revision, "v3");
    assert.deepEqual(M.replay(M.record(p)), p);
});
test("backup replay rejects unknown commands and missing source or decision", () => {
    const p = sample();
    assert.throws(() => M.replay(packet()));
    assert.throws(() => M.apply(p, { type: "review", id: 3, actor: "X" }));
    for (const type of ["review", "setStatus"]) {
        assert.throws(() =>
            M.replay({
                ...M.record(p),
                events: [...p.events, { cmd: { type, id: 1, actor: "X" }, at: new Date().toISOString() }],
            }),
        );
    }
    const data = packet();
    data.tests[0].excerpts = data.tests[0].excerpts.slice(0, 1);
    data.tests[0].notes = [];
    M.apply(p, { type: "import", data });
    answer(p);
    assert.throws(() => approve(p), /implementation/);
});
test("two prompts with the same title require separate answers across refresh and restore", () => {
    const d = packet(),
        first = d.tests[0].notes[0],
        other = d.tests[0].notes[1];
    other.title = first.title;
    other.kind = "conflict";
    const p = M.project("Testing");
    M.apply(p, { type: "import", data: d });
    assert.equal(p.tests[0].questions.length, 2);
    answer(p);
    assert.throws(() => approve(p));
    const next = structuredClone(d);
    next.tests[0].configuration = "changed";
    next.tests[0].notes.reverse();
    M.apply(p, { type: "import", data: next });
    assert.equal(p.tests[0].questions.length, 2);
    answer(p);
    const copy = M.replay(M.record(p));
    assert.throws(() => approve(copy));
    assert.match(M.concern(copy.tests[0].questions[1]), /finally/);
    M.apply(copy, { type: "resolve", index: 1, id: 1, actor: "Sam", answer: "Checked cleanup" });
    approve(copy);
    assert.equal(M.status(copy, copy.tests[0]), "Reviewed");
});
test("one version groups its files and inline comments never duplicate a question", () => {
    const old = packet();
    for (const t of old.tests)
        for (const n of t.notes)
            for (const c of n.citations) {
                delete c.comment;
                delete c.match;
            }
    const p = M.project("Older draft");
    M.apply(p, { type: "import", data: old });
    answer(p, 2);
    approve(p, 2);
    M.apply(p, { type: "import", data: packet() });
    const t = p.tests[1];
    assert.deepEqual(
        M.versions(t).map((v) => [v.key, v.refs.map((e) => e.id)]),
        [
            ["py24", ["pair", "capture", "results"]],
            ["ht", ["target"]],
            ["sop", ["spec"]],
        ],
    );
    // New commentary reopens the review but stays with the question already raised.
    assert.equal(t.questions.length, 1);
    assert.equal(t.questions[0].index, 0);
    assert.equal(M.status(p, t), "Blocked");
    assert.match(M.handoff(p), /results L2–2 · match 2 · Rounds every value/);
    assert.deepEqual(M.replay(M.record(p)), p);
    // Pasted code has no source list, so matching revisions share a pane.
    const m = M.project("Manual");
    M.apply(m, { type: "add", names: ["A"], group: "Rack" });
    M.apply(m, manual(1));
    for (const revision of ["v3", "v1"])
        M.apply(m, { type: "older", id: 1, file: "relay.py", from: 1, text: "open()", revision });
    assert.deepEqual(
        M.versions(m.tests[0]).map((v) => [v.label, v.refs.length]),
        [
            ["v3", 2],
            ["HardwareTest", 1],
            ["v1", 1],
        ],
    );
});
test("a quote catches miscounted lines and says where the code is", () => {
    const wrong = plan();
    const [first, second] = wrong.tests[0].notes[0].citations;
    // Off by one, and a quote that belongs to another version.
    Object.assign(first, { from: 6, to: 7, quote: "station.wait_ms( 200 )" });
    second.quote = "WaitMs(999)";
    assert.throws(
        () => extract(wrong, fixtures),
        (err) =>
            /analog\.py · “station\.wait_ms\( 200 \)” is not on L6–7\. Found on L5/.test(err.message) &&
            /Analog\.cs · “WaitMs\(999\)” is not on L6–8 or elsewhere in the excerpt/.test(err.message),
    );
    const several = plan().tests[0].notes[0].citations[0];
    several.quote = "station.set_load(50)\n station.wait_ms(200)".replace("\n", "");
    const spanning = plan();
    spanning.tests[0].notes[0].citations[0] = several;
    assert.ok(extract(spanning, fixtures));
    // The app applies the same check to a draft it opens.
    const edited = packet();
    edited.tests[0].notes[0].citations[0].quote = "elsewhere";
    assert.throws(() => validate(edited, schema, true), /is not on L4–6/);
});
test("a sign-off lists every excerpt it covers on both sides", () => {
    const d = packet();
    const row = d.tests[1];
    const other = d.tests[0].excerpts.find((e) => e.id === "port");
    row.excerpts.push({ ...other, id: "loaded" });
    const p = M.project("Several targets");
    M.apply(p, { type: "import", data: d });
    answer(p, 2);
    const t = p.tests[1];
    assert.deepEqual(M.covered(t, M.target).map((e) => e.id), ["target", "loaded"]);
    const excerpts = ["pair", "capture", "results", "target", "loaded"];
    const sign = (list) => M.apply(p, { type: "review", id: 2, actor: "Mel", excerpts: list });
    for (const bad of [[], ["pair"], ["pair", "target"], excerpts.slice(0, 4), ["capture", "target"], [...excerpts, "spec"], [...excerpts, "pair"], "pair"])
        assert.throws(() => sign(bad), /sign-off/);
    assert.equal(t.review, null);
    sign(excerpts);
    const message = t.history.at(-1).message;
    assert.match(message, /analog\.py @ py-24\.3 L11–15 \+ 2024\/capture\.py L1–4 \+ 2024\/results\.py L1–2 → /);
    assert.match(message, /Analog\.cs @ product-r7 L14–21 \+ product\/Analog\.cs L1–12/);
    assert.deepEqual(M.replay(M.record(p)), p);
    // An earlier sign-off never claims more than it showed at the time.
    M.apply(p, { type: "reopen", id: 2 });
    answer(p, 2);
    approve(p, 2);
    assert.doesNotMatch(t.history.at(-1).message, /capture|L1–12/);
});
test("anyone can respond to a note, and a requested clarification never blocks", () => {
    const p = sample(),
        t = p.tests[1];
    const respond = (note, text = "Nobody else used it", actor = "Mel") =>
        M.apply(p, { type: "evidence", kind: "Response", id: 2, note, actor, text });
    const wanted = t.notes.findIndex((n) => n.ask);
    assert.equal(t.notes[wanted].kind, "observation");
    assert.deepEqual(M.unanswered(t), [t.notes[wanted]]);
    assert.throws(() => respond(t.notes.findIndex((n) => n.kind === "conflict")), /Answer this question/);
    assert.throws(() => respond(9), /no longer exists/);
    assert.throws(() => respond(wanted, "x", " "));
    // Sign-off works without a response, and a response leaves the sign-off alone.
    answer(p, 2);
    approve(p, 2);
    respond(wanted);
    assert.ok(t.review);
    assert.equal(M.unanswered(t).length, 0);
    M.apply(p, {
        ...{ type: "amend", id: 2, item: "evidence", index: 0, actor: "Lee" },
        ...{ name: "Mel", text: "Nobody else uses it" },
    });
    assert.equal(M.responses(t, t.notes[wanted])[0].text, "Nobody else uses it");
    assert.match(t.history.at(-1).message, /Corrected by Lee · response · was: Mel · Nobody else used it/);
    assert.match(M.handoff(p), /Response by Mel to “Three Python files[^]*Nobody else uses it/);
    // Rewording the request keeps the response. Rewriting the note detaches it.
    const refresh = (change) => {
        const data = packet();
        change(data.tests[1].notes[wanted]);
        M.apply(p, { type: "import", data });
        return M.responses(p.tests[1], p.tests[1].notes[wanted]).length;
    };
    assert.doesNotMatch(M.handoff(p), /given before this request/);
    assert.equal(refresh((n) => (n.ask = "Who used it?")), 1);
    assert.match(M.handoff(p), /^(Previous )?Response by Mel to “[^”]*” \(given before this request\) · /m);
    // It is shown with the new request, and does not count as its answer.
    const [now] = M.unanswered(p.tests[1]);
    assert.equal(now?.ask, "Who used it?");
    assert.ok(M.earlier(now, M.responses(p.tests[1], now)[0]));
    respond(wanted);
    assert.equal(M.unanswered(p.tests[1]).length, 0);
    assert.equal(refresh((n) => (n.ask = "Who used it?")), 2);
    assert.equal(refresh((n) => (n.explanation = "Something else")), 0);
    assert.equal(p.tests[1].evidence.length, 2);
    assert.deepEqual(M.replay(M.record(p)), p);
    const data = packet();
    data.tests[1].notes.find((n) => n.kind === "conflict").ask = "Why?";
    assert.throws(() => M.apply(M.project("x"), { type: "import", data }), /leave out ask/);
});
test("responses follow the cited source and lines across refresh and replay", () => {
    const data = packet();
    const at = data.tests[1].notes.findIndex((n) => n.ask);
    const p = sample();
    const respond = (text) => M.apply(p, { type: "evidence", kind: "Response", id: 2, note: at, actor: "Mel", text });
    respond("Fixture A");
    const check = (name, expected) => {
        const saved = JSON.parse(JSON.stringify(M.record(p)));
        const restored = M.replay(saved);
        assert.deepEqual(restored, p);
        const t = restored.tests[1];
        assert.deepEqual(M.responses(t, t.notes[at]).map((e) => e.text), expected, name);
        assert.equal(M.unanswered(t).includes(t.notes[at]), !expected.length, name);
        assert.equal(t.evidence[0].text, "Fixture A");
    };
    for (const [name, edit, matches] of [
        ["different file", (e) => e.file = "2025/capture.py"],
        ["different source", (e) => e.source = data.sources[1].id],
        ["different unquoted line", (e) => e.text = e.text.replace("trigger()", "trigger(2)")],
        ["changed quote", (e, c) => {
            e.text = e.text.replace("station.arm", "station.armB");
            c.quote = c.quote.replace("station.arm", "station.armB");
        }],
        ["uncited line", (e) => e.text = e.text.replace("capture_pair", "capture_both"), true],
        ["comment only", (_, c) => c.comment = "Clarification", true],
    ]) {
        const next = structuredClone(data);
        const test = next.tests[1];
        edit(test.excerpts.find((e) => e.id === "capture"), test.notes[at].citations[0]);
        M.apply(p, { type: "import", data: next });
        check(name, matches ? ["Fixture A"] : []);
    }
    const other = structuredClone(data);
    other.tests[1].excerpts.find((e) => e.id === "capture").file = "2025/capture.py";
    M.apply(p, { type: "import", data: other });
    respond("Fixture B");
    check("new file", ["Fixture B"]);
    M.apply(p, { type: "import", data });
    check("original file", ["Fixture A"]);
});
test("requests that share their wording and code each need their own response", () => {
    const d = packet();
    const note = d.tests[1].notes.find((n) => n.ask);
    d.tests[1].notes.push({ ...structuredClone(note), ask: "Which fixture was this for?" });
    const p = M.project("Two requests");
    M.apply(p, { type: "import", data: d });
    const t = p.tests[1],
        [first, second] = t.notes.filter((n) => n.ask);
    const respond = (n, text) =>
        M.apply(p, { type: "evidence", kind: "Response", id: 2, note: t.notes.indexOf(n), actor: "Mel", text });
    respond(first, "Nobody else used it");
    assert.deepEqual(M.unanswered(t), [second]);
    respond(second, "Fixture B");
    assert.equal(M.responses(t, first)[0].text, "Nobody else used it");
    assert.equal(M.responses(t, second)[0].text, "Fixture B");
    assert.deepEqual(M.replay(M.record(p)), p);
    // A refreshed draft can move, drop or reword one of them. No answer changes owner.
    const said = (change) => {
        const next = M.replay(M.record(p)),
            data = structuredClone(d);
        change(data.tests[1].notes);
        M.apply(next, { type: "import", data });
        const [, u] = M.replay(M.record(next)).tests;
        assert.equal(u.evidence.length, 2);
        return u.notes.filter((n) => n.ask).map((n) => [n.ask, ...M.responses(u, n).map((e) => e.text)]);
    };
    const one = [note.ask, "Nobody else used it"],
        two = ["Which fixture was this for?", "Fixture B"];
    assert.deepEqual(said((notes) => notes.reverse()), [two, one]);
    const at = d.tests[1].notes.findIndex((n) => n.ask);
    assert.deepEqual(said((notes) => notes.splice(at, 1)), [two]);
    assert.deepEqual(said((notes) => notes.pop()), [one]);
    assert.deepEqual(said((notes) => (notes[at].ask = "Who?")), [["Who?"], two]);
    assert.deepEqual(said((notes) => (notes.splice(at, 1), (notes.at(-1).ask = "Who?"))), [["Who?"]]);
    assert.deepEqual(said((notes) => (notes[at].citations[0].comment = "Here")), [one, two]);
});
test("a response never moves to another note that asked the same thing", () => {
    for (const late of [false, true]) {
        const d = packet();
        const { notes } = d.tests[1];
        const at = notes.findIndex((n) => n.ask);
        const other = structuredClone(notes[at]);
        other.citations[0].comment = "Another place";
        const both = structuredClone(d);
        both.tests[1].notes.push(other);
        const p = M.project("Same request twice");
        // The second note can also arrive after the response.
        M.apply(p, { type: "import", data: late ? d : both });
        M.apply(p, { type: "evidence", kind: "Response", id: 2, note: at, actor: "Mel", text: "First only" });
        if (late) M.apply(p, { type: "import", data: both });
        const said = () => p.tests[1].notes.filter((n) => n.ask).map((n) => M.responses(p.tests[1], n).length);
        assert.deepEqual(said(), [1, 0]);
        const second = structuredClone(both);
        second.tests[1].notes.splice(at, 1);
        M.apply(p, { type: "import", data: second });
        assert.deepEqual(said(), [0]);
        assert.equal(M.unanswered(p.tests[1]).length, 1);
        assert.equal(p.tests[1].evidence[0].text, "First only");
        assert.deepEqual(M.replay(M.record(p)), p);
        M.apply(p, { type: "import", data: both });
        assert.deepEqual(said(), [1, 0]);
    }
});
test("notes that are the same in every field share one response, also after a refresh", () => {
    const d = packet();
    const note = d.tests[1].notes.find((n) => n.ask);
    d.tests[1].notes.push(structuredClone(note));
    const p = M.project("Repeated request");
    M.apply(p, { type: "import", data: d });
    const twins = () => p.tests[1].notes.filter((n) => n.ask);
    assert.equal(twins().length, 2);
    const index = p.tests[1].notes.indexOf(twins()[1]);
    M.apply(p, { type: "evidence", kind: "Response", id: 2, note: index, actor: "Mel", text: "Once" });
    const said = () => twins().map((n) => M.responses(p.tests[1], n).map((e) => e.text));
    assert.deepEqual(said(), [["Once"], ["Once"]]);
    assert.deepEqual(M.unanswered(p.tests[1]), []);
    // Once they ask different things, nobody knows which one was answered.
    d.tests[1].notes.at(-1).ask = "Which fixture?";
    M.apply(p, { type: "import", data: d });
    assert.deepEqual(said(), [["Once"], []]);
});
test("the version covers everything a saved file can hold", () => {
    const names = [];
    const walk = (rule, at) => {
        if (rule.enum) names.push(at + "=" + rule.enum.join("|"));
        for (const [k, v] of Object.entries(rule.properties ?? {})) {
            names.push(at + "." + k);
            walk(v, at + "." + k);
        }
        if (rule.items) walk(rule.items, at + "[]");
    };
    walk(schema, "");
    const source = fs.readFileSync(path.join(__dirname, "../src/model.js"), "utf8");
    // A field counts once for each operation, so adding one to another operation shows too.
    let operation = "";
    const operations = [...source.matchAll(/case "(\w+)"|cmd\.(\w+)|"(\w+)"\]\.includes\(cmd/g)].map(([, name, field, other]) => {
        if (name) operation = name;
        return name ?? other ?? operation + "." + field;
    });
    const holds = [...names, ...new Set(operations)].sort().join("\n");
    const digest = crypto.createHash("sha256").update(holds).digest("hex").slice(0, 12);
    // When this fails, a file may now hold something older apps cannot read. If so,
    // raise `level` in src/model.js. Then record the new pair here.
    assert.deepEqual([M.level, digest], [5, "e811c9cb369d"]);
});
test("two dropped questions that differ only in a comment can be told apart", () => {
    const data = packet();
    const note = data.tests[0].notes.find((n) => n.kind === "question");
    const [citation] = note.citations;
    const ask = (comment) => ({ ...note, citations: [{ ...citation, comment }] });
    data.tests[0].notes = [ask("Lower limit"), ask("Upper limit")];
    const p = M.project("x");
    M.apply(p, { type: "import", data });
    const next = structuredClone(data);
    next.tests[0].notes = [{ ...note, kind: "observation" }];
    M.apply(p, { type: "import", data: next });
    const check = (q) => {
        const [a, b] = q.tests[0].questions.map(M.concern);
        assert.match(a, /Previous draft[^]*Lower limit$/);
        assert.match(b, /Upper limit$/);
    };
    check(p);
    M.apply(p, { type: "resolve", id: 1, index: 1, actor: "Sam", answer: "Upper only" });
    const again = M.replay(M.record(p));
    check(again);
    assert.match(again.tests[0].history.at(-1).message, /Upper limit[^]*Upper only/);
});
test("a backup from a newer app is refused, and older ones still open", () => {
    const old = packet();
    for (const source of old.sources) delete source.kind;
    const project = M.project("Earlier draft");
    M.apply(project, { type: "import", data: old });
    const backup = M.record(project);
    assert.equal(backup.level, M.level);
    assert.deepEqual(M.replay({ ...backup, level: 3 }), project);
    assert.throws(() => M.replay({ ...backup, level: M.level + 1 }), /this is version 5/);
    assert.deepEqual(M.replay({ ...backup, level: 2 }), M.replay(backup));
    assert.throws(() => M.replay({ ...backup, level: "3" }), /Invalid version/);
    assert.throws(() => M.replay({ ...backup, level: null }), /Invalid version/);
    const { level, ...older } = backup;
    assert.deepEqual(M.replay(older), M.replay(backup));
    const data = packet();
    data.tests[0].notes[0].later = "x";
    assert.throws(() => M.apply(M.project("x"), { type: "import", data }), /Unexpected field later.*newer version/);
});
test("the history says who reopened, flagged, repointed and added evidence", () => {
    const p = sample(),
        t = p.tests[0];
    const last = () => t.history.at(-1).message;
    answer(p);
    approve(p);
    M.apply(p, { type: "reopen", id: 1, actor: "Lee" });
    assert.equal(last(), "Review reopened by Lee");
    M.apply(p, { type: "flag", id: 1, owner: "Pat", text: "Why?", actor: "Lee" });
    assert.equal(last(), "Raised by Lee · Pat · Why?");
    M.apply(p, { type: "evidence", kind: "Mock", id: 1, text: "Run 1", actor: "Lee" });
    assert.equal(last(), "Mock evidence by Lee · Run 1");
    assert.equal(t.evidence.at(-1).actor, "Lee");
    M.apply(p, { type: "evidence", kind: "Mock", id: 1, text: "Run 0" });
    assert.ok(!("actor" in t.evidence.at(-1)));
    M.apply(p, { ...edit(1, [], "worksheet 4"), actor: "Lee" });
    assert.equal(last(), "Test details changed by Lee · expected behavior");
    M.apply(p, edit(1, [], "worksheet 5"));
    assert.equal(last(), "Test details changed");
    // Files saved before names were kept still open.
    M.apply(p, { type: "flag", id: 1, owner: "Pat", text: "When?" });
    assert.equal(last(), "Pat · When?");
    assert.deepEqual(M.replay(M.record(p)).tests, p.tests);
});
test("the text handoff names who recorded each entry", () => {
    const p = sample();
    M.apply(p, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Missing load" });
    M.apply(p, { type: "evidence", kind: "Mock", id: 1, actor: "Lee", text: "Run 1" });
    assert.match(M.handoff(p), /^Finding by Mel · Missing load · /m);
    assert.match(M.handoff(p), /^Mock by Lee · Run 1 · /m);
});
test("saved entries can be corrected without losing the sign-off or the earlier wording", () => {
    const p = sample(),
        t = p.tests[0];
    const amend = (item, fields, index = 0) =>
        M.apply(p, { type: "amend", id: 1, item, index, actor: "Lee", ...fields });
    answer(p);
    M.apply(p, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Typo hear" });
    M.apply(p, { type: "evidence", kind: "Mock", id: 1, text: "Run 1" });
    approve(p);
    amend("answer", { name: "Sam", text: "Reviewed CR-13" });
    amend("review", { name: "Melanie" });
    amend("evidence", { name: "Mel", text: "Typo here" });
    amend("evidence", { kind: "Physical", text: "Run 2" }, 1);
    assert.equal(M.status(p, t), "Reviewed");
    assert.deepEqual([t.review.actor, t.review.rev], ["Melanie", t.rev]);
    assert.equal(t.questions[0].answer, "Sam · Reviewed CR-13");
    assert.deepEqual(t.evidence.map((e) => [e.kind, e.text, e.corrected]), [
        ["Finding", "Typo here", "Lee"],
        ["Physical", "Run 2", "Lee"],
    ]);
    assert.match(M.handoff(p), /Corrected by Lee · answer to .* was: Sam · Reviewed CR-12 · now: Sam · Reviewed CR-13/);
    assert.equal(amend("review", { name: "Melanie" }), false);
    // Evidence can be withdrawn, but a decision must be reopened.
    amend("evidence", { name: "Mel", text: "Typo here", withdraw: true });
    assert.deepEqual(t.evidence.map((e) => e.text), ["Run 2"]);
    assert.match(M.handoff(p), /Withdrawn by Lee · finding · Mel · Typo here/);
    assert.throws(() => amend("review", { name: "Melanie", withdraw: true }), /Reopen the review/);
    assert.throws(() => amend("answer", { name: "Sam", text: "x", withdraw: true }), /Reopen the review/);
    for (const bad of [
        () => amend("question", { name: "Sam", text: "Changed" }),
        () => amend("evidence", { name: "Mel", text: "x" }, 5),
        () => amend("evidence", { kind: "Finding", text: "x" }),
        () => amend("tests", { text: "x" }),
        () => amend("answer", { name: "Sam", text: " " }),
        () => amend("review", { name: "Mel", actor: "" }),
    ])
        assert.throws(bad);
    // Reopening clears the decisions and keeps the last wording to confirm.
    M.apply(p, { type: "reopen", id: 1 });
    assert.equal(t.questions[0].answer, null);
    assert.deepEqual(t.questions[0].said, { name: "Sam", answer: "Reviewed CR-13" });
    assert.throws(() => amend("answer", { name: "Sam", text: "x" }), /open again/);
    assert.throws(() => amend("review", { name: "Mel" }), /no longer exists/);
    M.apply(p, { type: "flag", id: 1, owner: "Pat", text: "Chek callback" });
    amend("question", { name: "Pat", text: "Check callback" }, 1);
    assert.equal(t.questions[1].text, "Check callback");
    amend("question", { name: "Pat", text: "Check callback", withdraw: true }, 1);
    assert.equal(t.questions.length, 1);
    assert.deepEqual(M.replay(M.record(p)), p);
});
test("omitted concerns retain the last cited file and revision when excerpt IDs move", () => {
    const p = sample();
    const next = packet();
    next.sources[0].revision = "py-25";
    next.tests[0].excerpts[0].file = "other.py";
    next.tests[0].notes = [];
    M.apply(p, { type: "import", data: next });
    const copy = M.replay(M.record(p));
    const q = copy.tests[0].questions[0];
    assert.match(M.concern(q), /Previous draft/);
    assert.match(M.concern(q), /latest · 2024\/analog.py @ py-24.3 L4–6/);
    assert.doesNotMatch(M.concern(q), /py-25/);
    assert.match(M.handoff(copy), /first · 2012\/load.bas @ station-12.1 L5–5/);
});
test("opening a file identifies drafts and backups and explains the usual mistakes", (t) => {
    const bytes = (text, encoding = "utf8") => new Uint8Array(Buffer.from(text, encoding));
    const text = JSON.stringify(packet());
    for (const input of [bytes(text), bytes("\ufeff" + text), bytes("\ufeff" + text, "utf16le")])
        assert.deepEqual(files.open(input), { kind: "draft", data: packet() });
    const backup = M.record(sample());
    assert.deepEqual(files.open(bytes(JSON.stringify(backup))), { kind: "backup", data: backup });
    for (const [input, message] of [
        ["", /empty/],
        [JSON.stringify(plan()), /This is a plan.*extract\.cjs/],
        ["```json\n" + text + "\n```", /Remove the ```/],
        ["def measure():\n    pass", /not a review file/],
        [text.slice(0, 200), /incomplete or invalid JSON/],
        ["{}", /not a draft, project backup or collection/],
        ["null", /not a draft, project backup or collection/],
    ])
        assert.throws(() => files.open(bytes(input)), message);
    assert.throws(() => files.open(new Uint8Array([0x7b, 0xc3, 0x28])), /not readable text/);
    // The extractor accepts the same encodings for a saved review.
    const file = path.join(tmp(t), "review.json");
    fs.writeFileSync(file, Buffer.from("\ufeff" + text, "utf16le"));
    const verified = spawnSync(process.execPath, [
        path.join(__dirname, "../extract.cjs"),
        path.join(__dirname, "../example.plan.json"),
        fixtures,
        "--verify",
        file,
    ]);
    assert.equal(verified.status, 0, verified.stderr.toString());
});
test("answers saved by an earlier app stay with the question the reviewer saw", () => {
    // Each history was saved by commit 1f237b2c after a refresh moved its questions. The
    // reviewer answered with the title and comment of the question on the screen.
    const histories = require("./earlier.questions.json");
    assert.deepEqual(histories.map((h) => h.events.filter((e) => e.cmd.type === "resolve").length), [2, 3]);
    for (const saved of histories) {
        const p = M.replay(saved);
        const [t] = p.tests;
        assert.equal(t.review.actor, "Mel");
        for (const q of t.questions) {
            const note = t.notes[q.index];
            assert.equal(q.said.answer, note.title + " / " + note.citations[0].comment);
            assert.equal(q.answer, "Mel · " + q.said.answer);
            assert.equal(q.note, M.canonical(note));
        }
        assert.deepEqual(M.replay(M.record(p)), p);
    }
});
test("a question that leaves the draft keeps what it asked and who answered it", () => {
    const d = packet();
    const { notes } = d.tests[0];
    const base = notes.find((n) => ["question", "conflict"].includes(n.kind));
    const ask = (comment) => ({ ...base, citations: [{ ...base.citations[0], comment }] });
    const load = (...list) => ({ type: "import", data: { ...d, tests: [{ ...d.tests[0], notes: list }] } });
    const p = M.project("Dropped question");
    M.apply(p, load(ask("Lower"), ask("Upper")));
    const [t] = p.tests;
    for (const [index, answer] of ["0.1 V", "0.9 V"].entries()) M.apply(p, { type: "resolve", id: t.id, index, actor: "Mel", answer });
    M.apply(p, load(ask("Upper")));
    const seen = () => t.questions.map((q) => [q.index, JSON.parse(q.note).citations[0].comment, q.said?.answer]);
    assert.deepEqual(seen(), [[0, "Upper", "0.9 V"], [null, "Lower", "0.1 V"]]);
    M.apply(p, load(ask("Upper"), ask("Lower")));
    assert.deepEqual(seen(), [[0, "Upper", "0.9 V"], [1, "Lower", "0.1 V"]]);
});
test("two questions that differ only in a comment keep their own earlier answers when they move", () => {
    const d = packet();
    const { notes } = d.tests[0];
    const first = structuredClone(notes.find((n) => ["question", "conflict"].includes(n.kind)));
    first.citations[0].comment = "Lower limit";
    const second = structuredClone(first);
    second.citations[0].comment = "Upper limit";
    const load = (...list) => ({ type: "import", data: { ...d, tests: [{ ...d.tests[0], notes: list }, ...d.tests.slice(1)] } });
    const p = M.project("Moved questions");
    const [t] = (M.apply(p, load(first, second)), p.tests);
    const said = () => t.questions.filter((q) => q.index !== null).toSorted((a, b) => a.index - b.index).map((q) => q.said?.answer);
    for (const [index, answer] of ["0.1 V", "0.9 V"].entries())
        M.apply(p, { type: "resolve", id: t.id, index, actor: "Mel", answer });
    M.apply(p, load(second, first));
    assert.deepEqual(said(), ["0.9 V", "0.1 V"]);
    assert.ok(t.questions.every((q) => q.answer === null));
    M.apply(p, load(second));
    assert.deepEqual(said(), ["0.9 V"]);
    M.apply(p, load(first, second));
    assert.deepEqual(said(), ["0.1 V", "0.9 V"]);
    // One comment changed. The other question still says which one that is.
    const reworded = structuredClone(first);
    reworded.citations[0].comment = "Lower limit, cold";
    M.apply(p, load(second, reworded));
    assert.deepEqual(said(), ["0.9 V", "0.1 V"]);
    // Both changed, so nobody can tell whose answer was whose.
    const others = ["Left", "Right"].map((comment) => ({ ...first, citations: [{ ...first.citations[0], comment }, ...first.citations.slice(1)] }));
    M.apply(p, load(...others));
    assert.deepEqual(said(), [undefined, undefined]);
    assert.equal(t.questions.filter((q) => !q.answer).length, 2);
    assert.deepEqual(M.replay(M.record(p)), p);
});
test("written steps stay with their document, survive replay and reopen dependent reviews", () => {
    const p = M.project("Bench");
    M.apply(p, { type: "add", names: ["Set load", "Read"], group: "Fixture" });
    const step = { kind: "procedure", file: "Load guide", revision: "C", symbol: "Step 2", from: 21,
        text: "Connect J4.\nWait 200 ms." };
    const change = { ...manual(1), legacy: step };
    for (const key of ["file", "revision", "symbol", "text"])
        assert.throws(() => M.apply(p, { ...change, legacy: { ...step, [key]: " " } }), /written procedure/);
    assert.throws(() => M.apply(p, { ...change, target: step }), /Invalid source type/);
    M.apply(p, change);
    assert.equal(M.apply(p, change), false);
    const t = p.tests[0];
    assert.equal(M.primary(t).to, 22);
    M.apply(p, { type: "older", id: 1, ...step, symbol: "Step 3", from: 23, text: "Read." });
    M.apply(p, { type: "older", id: 1, ...step, file: "Other guide" });
    M.apply(p, { type: "older", id: 1, file: "load.py", revision: "C", from: 1, text: "read()" });
    assert.equal(M.versions(t).length, 4);
    assert.deepEqual(M.covered(t, M.primary).map((e) => e.symbol), ["Step 2", "Step 3"]);
    const review = { type: "review", id: 1, actor: "Sam", excerpts: ["legacy", "target"] };
    assert.throws(() => M.apply(p, review), /omits/);
    M.apply(p, { ...review, excerpts: t.refs.slice(0, 3).map((e) => e.id) });
    assert.match(t.history.at(-1).message, /Load guide · Step 2 @ C L21–22.*Load guide · Step 3 L23/);
    assert.match(M.handoff(p), /Load guide · Step 2 @ C L21–22/);
    M.apply(p, manual(2, [1]));
    approve(p, 2);
    const copy = M.replay(JSON.parse(JSON.stringify(M.record(p))));
    assert.deepEqual(copy, p);
    M.apply(copy, { ...change, legacy: { ...step, revision: "D" } });
    assert.deepEqual(copy.tests.map((row) => M.status(copy, row)), ["Recheck", "Blocked"]);
    assert.equal(copy.tests[1].review, null);
});
test("written draft sources use their role for sign-off and section for citation identity", () => {
    const input = plan();
    const guide = input.sources.find((s) => s.id === "sop");
    const target = input.sources.find((s) => s.role === "target");
    const test = input.tests[1];
    input.sources = [guide, target];
    input.tests = [test];
    test.excerpts = test.excerpts.filter((e) => [guide.id, target.id].includes(e.source));
    const note = test.notes[0];
    test.notes = [{ ...note, kind: "observation", citations: note.citations.filter((c) => c.excerpt !== "pair") }];
    const packet = () => JSON.parse(extract(structuredClone(input), fixtures));
    assert.throws(packet, /missing legacy source/);
    guide.role = "legacy";
    target.kind = "procedure";
    assert.throws(packet, /cannot be the HardwareTest target/);
    delete target.kind;
    const p = M.project("Guide");
    const refresh = () => M.apply(p, { type: "import", data: packet() });
    refresh();
    const t = p.tests[0];
    assert.equal(M.primary(t).kind, "procedure");
    assert.equal(M.primary(t).symbol, "Result rows");
    M.apply(p, { type: "evidence", kind: "Response", id: 1, note: 0, actor: "Mel", text: "Checked" });
    M.apply(p, { type: "review", id: 1, actor: "Sam", excerpts: ["spec", "target"] });
    assert.equal(refresh(), false);
    assert.equal(M.status(p, t), "Reviewed");
    test.excerpts.find((e) => e.id === "spec").symbol = "Step 7";
    refresh();
    assert.equal(M.status(p, t), "Recheck");
    assert.equal(M.responses(t, t.notes[0]).length, 0);
    assert.deepEqual(M.replay(M.record(p)), p);
});
test("manual overlap checks run before changes and sign-off coverage survives replay", () => {
    const p = M.project("Steps");
    M.apply(p, { type: "add", group: "Meter", names: ["Load"] });
    const guide = { kind: "procedure", file: "Guide", revision: "A", symbol: "Setup", from: 7,
        text: "Connect.\nWait 200 ms." };
    const first = { ...manual(1), legacy: guide };
    M.apply(p, first);
    const second = { ...guide, from: 8, text: "Wait 200 ms.\nRead.", symbol: "Reading" };
    assert.throws(() => M.apply(p, { type: "older", id: 1, ...second, text: "Wait 500 ms." }), /Line 8 conflicts/);
    M.apply(p, { type: "older", id: 1, ...second });
    const t = p.tests[0], ref = t.refs.at(-1).id;
    M.apply(p, { type: "review", id: 1, actor: "Mel", excerpts: ["legacy", ref, "target"] });
    const saved = structuredClone(p);
    assert.throws(() => M.apply(p, { ...first, ref, legacy: { ...second, text: "Stop." } }), /Line 8 conflicts/);
    assert.deepEqual(p, saved);
    const file = structuredClone(M.record(p));
    delete file.events.at(-1).cmd.excerpts;
    assert.throws(() => M.replay(file), /must list all/);
    file.events.at(-1).cmd.excerpts = ["legacy", "target"];
    assert.throws(() => M.replay(file), /omits/);
    M.apply(p, { ...first, ref, legacy: { ...second, text: "Wait 200 ms.\nRead twice." } });
    assert.equal(M.status(p, t), "Recheck");
    assert.equal(M.primary(t).text, guide.text);
    assert.equal(t.refs.at(-1).id, ref);
    assert.deepEqual(M.replay(M.record(p)), p);
    M.apply(p, { type: "primary", id: 1, ref });
    M.apply(p, { ...first, ref, legacy: { file: "", text: "", revision: "" } });
    assert.equal(M.primary(t).id, "legacy");
    assert.deepEqual(M.replay(M.record(p)), p);
});
test("source anchors resolve independently across overlaps and reject ambiguous or mixed coordinates", () => {
    const build = (...citations) => {
        const data = plan();
        data.tests = [data.tests[0]];
        const test = data.tests[0];
        test.excerpts.find((e) => e.id === "port").from = 3;
        test.notes = [{ ...test.notes[0], citations: citations.map((c) => ({ excerpt: "port", ...c })) }];
        return JSON.parse(extract(data, fixtures)).tests[0].notes[0].citations;
    };
    const a = { anchor: "SetLoad(50);\nWaitMs(250);", comment: "First" };
    const b = { anchor: " WaitMs(250);\n  var v = ReadRms();\nPublish(\"loaded\", v, \"V\");", comment: "Second" };
    const resolved = build(b, a, { anchor: "Route(J4);" }, { from: 9, to: 10 });
    assert.deepEqual(resolved.map((c) => [c.from, c.to]), [[7, 9], [6, 7], [3, 3], [9, 10]]);
    assert.equal(resolved[0].comment, "Second");
    assert.ok(resolved.every((c) => !("anchor" in c)));
    assert.throws(() => build({ ...a, from: 3 }), /anchor or from/);
    assert.throws(() => build({ from: 3 }), /out-of-range/);
    assert.throws(() => build({ anchor: "Publish(\"loaded\"" }), /anchor not found/);
    assert.throws(() => build({ anchor: "}" }), /ambiguous anchor at L10 and L12/);
    assert.throws(() => build({ anchor: "\nRoute(J4);" }), /nonblank/);
    assert.throws(() => build({ ...a, quote: "Publish" }), /is not on L6–7/);
});
