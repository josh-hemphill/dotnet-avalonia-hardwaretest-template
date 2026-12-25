const { test } = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const zlib = require("node:zlib");
const { spawnSync } = require("node:child_process");
const extract = require("../extract.cjs");
const schema = require("../review.schema.json");
const M = require("../src/model.js")(require("../validate.js"), schema);
const C = require("../src/collection.js")(M);
const files = require("../src/files.js");
const workbook = require("../src/xlsx.js");
const packet = JSON.parse(
    extract(structuredClone(require("../example.plan.json")), path.join(__dirname, "../fixtures")),
);
const draft = (project, change = () => {}) => {
    const data = structuredClone(packet);
    data.project = project;
    change(data);
    return data;
};
const file = (data, name = "x.json", kind = "draft") => ({ file: name, kind, data });
// Apply a plan the way the app does, with memory in place of browser storage.
function world(col = C.create("Audit", "Mel", "")) {
    const w = { col, projects: new Map() };
    w.load = (inputs, target) => {
        const result = C.plan(w.col, w.projects, inputs, target);
        for (const c of result.changes)
            if (c.project) {
                const id = c.id ?? "p" + w.projects.size;
                w.projects.set(id, c.project);
                result.next.suites[c.suite].project = id;
            }
        w.col = result.next;
        return result;
    };
    w.project = (name) => w.projects.get(w.col.suites.find((s) => s.name === name).project);
    w.file = () => JSON.parse(JSON.stringify(C.record(w.col, w.projects)));
    return w;
}
const actions = (r) => r.changes.map((c) => c.name + " " + c.action);
function review(p, id = 1) {
    while (p.tests[id - 1].questions.some((q) => !q.answer))
        M.apply(p, {
            type: "resolve",
            id,
            index: p.tests[id - 1].questions.findIndex((q) => !q.answer),
            actor: "Mel",
            answer: "CR-1",
        });
    M.apply(p, { type: "review", id, actor: "Mel" });
}
test("drafts become suites, fill expected names and refresh in place", () => {
    const w = world(C.expect(C.create("Audit"), ["Power Supply", "Calibration", "power-supply"]));
    assert.deepEqual(
        w.col.suites.map((s) => s.name),
        ["Power Supply", "Calibration"],
    );
    let r = w.load([file(draft("power-supply")), file(draft("signals"))]);
    assert.deepEqual(actions(r), ["Power Supply new", "signals new"]);
    assert.deepEqual(r.without, ["Calibration"]);
    review(w.project("Power Supply"));
    r = w.load([file(draft("power-supply")), file(draft("signals", (d) => d.tests.pop()))]);
    assert.deepEqual(actions(r), ["Power Supply unchanged", "signals unchanged"]);
    assert.equal(r.changes[1].absent, 1);
    r = w.load([file(draft("power-supply", (d) => (d.tests[0].configuration = "new load")))]);
    assert.equal(r.changes[0].reopened, 1);
    assert.equal(w.project("Power Supply").tests[0].review, null);
    assert.deepEqual(
        ["Power Supply", "signals"].map((n) => C.state(C.stats(w.project(n)))),
        ["In progress", "Not started"],
    );
    assert.equal(w.col.suites.length, 3);
});
test("one unusable file is reported without stopping the others", () => {
    const w = world();
    const r = w.load([
        file(draft("a")),
        file(draft("a", (d) => (d.tests[0].name = "Other suite")), "copy.json"),
        file(draft("b", (d) => (d.tests[0].approved = true)), "bad.json"),
        file(draft("c")),
    ]);
    assert.deepEqual(actions(r), ["a new", "c new"]);
    assert.match(r.problems[0].message, /its own project ID/);
    assert.match(r.problems[1].message, /Unexpected field/);
    assert.equal(w.project("a").tests[0].name, packet.tests[0].name);
});
test("a file loaded for one suite cannot replace a different suite", () => {
    const w = world(C.expect(C.create("Audit"), ["Rails", "Noise"]));
    assert.deepEqual(actions(w.load([file(draft("psu-24"))], 0)), ["Rails new"]);
    assert.match(w.load([file(draft("psu-24"))], 1).problems[0].message, /already uses/);
    assert.match(w.load([file(draft("other"))], 0).problems[0].message, /Keep the same ID/);
});
test("reviewer backups move a suite forward and never overwrite diverged work", () => {
    const lead = world();
    lead.load([file(draft("psu"))]);
    const theirs = M.project("Bench 4");
    M.apply(theirs, { type: "import", data: draft("psu") });
    review(theirs);
    const backup = (p) => file(structuredClone(M.record(p)), "from-reviewer.json", "backup");
    const early = backup(theirs);
    const r = lead.load([early]);
    assert.deepEqual(actions(r), ["psu updated"]);
    assert.deepEqual(r.changes[0].reviewers, ["Mel"]);
    assert.equal(lead.project("psu").tests[0].review.actor, "Mel");
    review(theirs, 2);
    assert.deepEqual(actions(lead.load([backup(theirs)])), ["psu updated"]);
    // An older backup and a draft without review work both leave the suite alone.
    const untouched = M.project("psu");
    M.apply(untouched, { type: "import", data: draft("psu") });
    for (const older of [early, backup(untouched)])
        assert.deepEqual(actions(lead.load([older])), ["psu unchanged"]);
    assert.equal(C.stats(lead.project("psu")).reviewed, 2);
    M.apply(lead.project("psu"), { type: "flag", id: 1, owner: "Lead", text: "Check" });
    M.apply(theirs, { type: "flag", id: 2, owner: "Pat", text: "Check" });
    assert.match(lead.load([backup(theirs)]).problems[0].message, /Both copies/);
    const owners = C.stats(lead.project("psu")).open.map((x) => x.question.owner);
    assert.ok(owners.includes("Lead") && !owners.includes("Pat"));
});
test("one collection file creates and later updates the whole collection", () => {
    const w = world(C.expect(C.create("Audit", "Mel", "Rack 4 only"), ["Calibration"]));
    w.load([file(draft("a")), file(draft("b"))]);
    review(w.project("a"));
    w.col.suites.push(w.col.suites.shift());
    const one = w.file();
    assert.equal(files.open(Buffer.from(JSON.stringify(one))).kind, "collection");
    assert.ok(C.trusted(file(one, "", "collection")));
    const other = world(C.read(one));
    assert.deepEqual(actions(other.load([file(one, "all.json", "collection")])), ["a new", "b new"]);
    assert.deepEqual(other.file(), one);
    assert.deepEqual(
        other.col.suites.map((s) => s.name),
        ["a", "b", "Calibration"],
    );
    assert.deepEqual(actions(other.load([file(one, "all.json", "collection")])), [
        "a unchanged",
        "b unchanged",
    ]);
    // Work continues in the first copy, including a rename and new notes.
    review(w.project("b"));
    w.col.suites.find((s) => s.name === "b").name = "Bench B";
    Object.assign(w.col, { summary: "Two suites accepted", edited: "2999-01-01T00:00:00.000Z" });
    assert.deepEqual(actions(other.load([file(w.file(), "all.json", "collection")])), [
        "a unchanged",
        "Bench B updated",
    ]);
    assert.equal(other.col.summary, "Two suites accepted");
    // The earlier file changes nothing.
    other.load([file(one, "all.json", "collection")]);
    assert.equal(other.col.summary, "Two suites accepted");
    assert.equal(C.stats(other.project("Bench B")).reviewed, 1);
});
test("drafts are found wherever a collection file keeps them", () => {
    const names = ["Power Supply", "Signals"];
    const drafts = [draft("power-supply"), draft("signals")];
    const backups = drafts.map((d) => {
        const p = M.project(d.project);
        M.apply(p, { type: "import", data: d });
        return M.record(p);
    });
    const load = (suites, extra = {}) => {
        const data = {
            ...{ format: "hardwaretest-review-collection/1", id: "hand", edited: new Date(0).toISOString() },
            ...{ name: "Hand", auditor: "", summary: "", ...extra },
            suites: names.map((name, i) => ({ id: "s" + i, name, ...suites(i) })),
        };
        const opened = files.open(Buffer.from(JSON.stringify(data)));
        const w = world(C.read(opened.data));
        return { ...w.load([file(opened.data, "c.json", opened.kind)]), trusted: C.trusted(opened) };
    };
    const both = ["Power Supply new", "Signals new"];
    for (const [suites, extra] of [
        [(i) => ({ draft: drafts[i] })],
        [(i) => ({ review: drafts[i], order: i })],
        [(i) => ({ project: drafts[i] })],
        [(i) => ({ draft: backups[i] })],
        [(i) => ({ draft: JSON.stringify(drafts[i]) })],
        [() => ({}), { drafts }],
        [() => ({}), { drafts: { "signals.json": drafts[1], "power-supply.json": drafts[0] } }],
        [() => ({}), { projects: backups }],
        [(i) => ({ project: ["signals", "power-supply"][i] }), { drafts }],
    ]) {
        const r = load(suites, extra);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(actions(r).sort(), both);
        assert.equal(r.next.suites.length, 2);
    }
    // Decisions still need confirmation, whatever field they arrive in.
    assert.equal(load((i) => ({ draft: backups[i] })).trusted, true);
    assert.equal(load((i) => ({ project: drafts[i] })).trusted, false);
    const unread = load((i) => ({ file: "drafts/" + i + ".json", order: i }));
    assert.equal(unread.changes.length, 0);
    assert.match(unread.problems[1].message, /cannot read, under: file, order/);
    assert.deepEqual(unread.without, names);
    // Drafts that match no listed suite become suites of their own.
    assert.equal(load(() => ({}), { drafts: [draft("extra")] }).next.suites.length, 3);
});
test("a collection from a newer app is refused before anything is read", () => {
    const w = world();
    w.load([file(draft("a"))]);
    const saved = w.file();
    assert.equal(saved.level, M.level);
    const open = (change) => {
        const data = { ...structuredClone(saved), ...change };
        return files.open(Buffer.from(JSON.stringify(data))).data;
    };
    assert.equal(C.read(open({})).name, "Audit");
    assert.equal(C.read(open({ level: undefined })).name, "Audit");
    assert.throws(() => C.read(open({ level: M.level + 1 })), /needs version \d+ of Procedure Review/);
    assert.throws(
        () => C.plan(w.col, w.projects, [file(open({ level: 99 }), "c.json", "collection")]),
        /needs version 99/,
    );
    assert.throws(() => open({ format: "hardwaretest-review-collection/2" }), /newer version/);
    assert.equal(C.pack("X", [file(draft("a"))]).level, M.level);
});
test("a copy takes drafts the file omits from the stored collection", () => {
    const w = world(C.expect(C.create("Audit"), ["Power Supply", "Signals", "Calibration"]));
    w.load([file(draft("power-supply")), file(draft("signals"))]);
    review(w.project("Signals"));
    const bare = w.file();
    for (const s of bare.suites) if (s.name !== "Power Supply") delete s.project;
    // An agent's own list can use other suite IDs, so names match too.
    bare.suites[1].id = "other";
    const { data, carried } = C.fill(bare, w.col, w.projects);
    assert.deepEqual(carried, ["Signals"]);
    assert.equal(bare.suites[1].project, undefined);
    const copy = world({ ...C.read(data), id: "copy" });
    assert.deepEqual(actions(copy.load([file(data, "c.json", "collection")])), [
        "Power Supply new",
        "Signals new",
    ]);
    assert.equal(C.stats(copy.project("Signals")).reviewed, 1);
    assert.notEqual(copy.project("Signals"), w.project("Signals"));
    assert.equal(copy.col.suites[2].project, null);
});
test("collection files with invalid structure are rejected as a whole", () => {
    const w = world();
    w.load([file(draft("a"))]);
    for (const change of [
        (d) => (d.suites = null),
        (d) => (d.id = "../x"),
        (d) => (d.edited = "soon"),
        (d) => d.suites.push(d.suites[0]),
        (d) => (d.suites[0].name = "two\nlines"),
        (d) => (d.suites[0].draft = {}),
    ]) {
        const d = w.file();
        change(d);
        assert.throws(() => C.plan(w.col, w.projects, [file(d, "c.json", "collection")]));
    }
    const forged = w.file();
    forged.suites[0].project.events.push({ at: new Date().toISOString(), cmd: { type: "approveAll" } });
    const target = world();
    assert.match(target.load([file(forged, "c.json", "collection")]).problems[0].message, /Unknown/);
    assert.deepEqual(
        target.col.suites.map((s) => [s.name, s.project]),
        [["a", null]],
    );
});
test("the collect command builds one file and rebuilding it keeps the audit notes", (t) => {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), "ht-collect-"));
    t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
    const input = path.join(dir, "suites");
    fs.mkdirSync(input);
    fs.copyFileSync(path.join(__dirname, "../example.plan.json"), path.join(input, "1.json"));
    fs.writeFileSync(path.join(input, "2.json"), JSON.stringify(draft("signals")));
    const run = (out, ...args) =>
        spawnSync(process.execPath, [
            path.join(__dirname, "../collect.cjs"),
            "Rack 4 audit",
            input,
            ...args,
            "--out",
            path.join(dir, out),
        ]);
    assert.match(run("a.json").stderr.toString(), /Add --source/);
    const source = ["--source", path.join(__dirname, "../fixtures")];
    const done = run("a.json", ...source);
    assert.equal(done.status, 0, done.stderr.toString());
    assert.match(run("a.json", ...source).stderr.toString(), /already exists/);
    const { kind, data } = files.open(fs.readFileSync(path.join(dir, "a.json")));
    const w = world(C.read(data));
    assert.deepEqual(actions(w.load([file(data, "a.json", kind)])), ["fixture-demo new", "signals new"]);
    assert.equal(C.trusted(file(data, "", kind)), false);
    review(w.project("signals"));
    w.col.suites[1].name = "Signal paths";
    Object.assign(w.col, { summary: "Accepted", auditor: "Mel", edited: new Date().toISOString() });
    assert.equal(run("b.json", ...source).status, 0);
    const again = files.open(fs.readFileSync(path.join(dir, "b.json"))).data;
    assert.deepEqual(actions(w.load([file(again, "b.json", "collection")])), [
        "fixture-demo unchanged",
        "Signal paths unchanged",
    ]);
    assert.equal(w.col.summary, "Accepted");
    assert.equal(C.stats(w.project("Signal paths")).reviewed, 1);
    fs.writeFileSync(path.join(input, "3.json"), JSON.stringify(draft("signals")));
    assert.match(run("c.json", ...source).stderr.toString(), /repeats the suite ID signals/);
    // A draft kept beside its plan counts once. The plan wins when it can be extracted.
    fs.rmSync(path.join(input, "3.json"));
    const stale = { ...draft("fixture-demo"), generator: "Old extraction" };
    fs.writeFileSync(path.join(input, "4.json"), JSON.stringify(stale));
    const suites = (out) => files.open(fs.readFileSync(path.join(dir, out))).data.suites;
    assert.match(run("d.json", ...source).stdout.toString(), /Skipped .*4\.json · extracted again/);
    assert.deepEqual(suites("d.json"), again.suites);
    assert.match(run("e.json").stdout.toString(), /Skipped .*1\.json · its draft is here too/);
    assert.deepEqual(
        suites("e.json").map((s) => s.draft.generator === "Old extraction"),
        [false, true],
    );
});
test("a finding is attributed, replays and leaves the test reviewable", () => {
    const p = M.project("Bench");
    M.apply(p, { type: "import", data: draft("a") });
    assert.throws(() => M.apply(p, { type: "evidence", kind: "Finding", id: 1, text: "Undocumented delay" }));
    M.apply(p, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Undocumented delay" });
    review(p);
    assert.equal(C.stats(p).findings[0].finding.actor, "Mel");
    assert.deepEqual(M.replay(M.record(p)), p);
});
// Minimal reader for the stored entries written by the exporter.
function unzip(bytes) {
    const b = Buffer.from(bytes),
        out = {};
    for (let i = 0; b.readUInt32LE(i) === 0x04034b50; ) {
        const size = b.readUInt32LE(i + 18),
            n = b.readUInt16LE(i + 26);
        const body = b.subarray(i + 30 + n, i + 30 + n + size);
        assert.equal(b.readUInt32LE(i + 14), zlib.crc32(body));
        out[b.toString("utf8", i + 30, i + 30 + n)] = body.toString("utf8");
        i += 30 + n + size;
    }
    return out;
}
test("the workbook covers every suite and keeps hostile text inert", () => {
    const w = world(C.expect(C.create("A & B", "Mel", "=1+1"), ["Calibration"]));
    w.load([
        file(
            draft("psu", (d) => {
                d.tests[0].name = '=HYPERLINK("http://x","<b>")';
                d.tests[0].notes[0].explanation = "x\u0007_x000D_" + "y".repeat(1900);
            }),
        ),
    ]);
    const p = w.project("psu");
    review(p);
    M.apply(p, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "z".repeat(3000) });
    const sheets = C.sheets(
        w.col,
        w.col.suites.map((s) => ({ name: s.name, project: w.projects.get(s.project) })),
        new Date("2026-12-23T12:00:00Z"),
    );
    assert.deepEqual(
        sheets.map((s) => s.name),
        ["Summary", "Tests", "Questions", "Findings and evidence", "Agent notes", "History"],
    );
    for (const s of sheets) {
        const head = s.rows[s.head ?? 0];
        assert.equal(head.length, s.widths.length, s.name);
        for (const r of s.rows) assert.ok(r.length <= head.length, s.name);
    }
    // Every compared excerpt is listed, with one digest for each file.
    const [head, , pair] = sheets[1].rows;
    const cell = (name) => pair[head.indexOf(name)];
    assert.equal(cell("Legacy lines"), "2024/analog.py L11–15\n2024/capture.py L1–4\n2024/results.py L1–2");
    assert.match(cell("Legacy file SHA-256"), /^(2024\/\w+\.py [a-f0-9]{64}\n?){3}$/);
    assert.match(cell("Implementation file SHA-256"), /^[a-f0-9]{64}$/);
    const parts = unzip(workbook.build(sheets));
    assert.equal(Object.keys(parts).length, 5 + sheets.length);
    const all = Object.values(parts).join("");
    assert.doesNotMatch(all, /<f>|<b>"|\u0007/);
    assert.match(all, /=HYPERLINK\(&quot;http:\/\/x&quot;,&quot;&lt;b&gt;&quot;\)/);
    assert.match(all, /_x005F_x000D_/);
    assert.match(parts["xl/worksheets/sheet1.xml"], /<v>46379\.5<\/v>/);
    assert.match(parts["xl/worksheets/sheet1.xml"], /Calibration.*No draft yet/);
});
