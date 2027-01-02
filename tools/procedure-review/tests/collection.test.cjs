const { test } = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const zlib = require("node:zlib");
const { spawnSync } = require("node:child_process");
const extract = require("../extract.cjs");
const schema = require("../review.schema.json");
const validate = require("../validate.js");
const M = require("../src/model.js")(validate, schema);
const files = require("../src/files.js");
const C = require("../src/collection.js")(M, files);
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
function review(p, id = 1, actor = "Mel") {
    while (p.tests[id - 1].questions.some((q) => !q.answer))
        M.apply(p, {
            type: "resolve",
            id,
            index: p.tests[id - 1].questions.findIndex((q) => !q.answer),
            actor,
            answer: "CR-1",
        });
    M.apply(p, { type: "review", id, actor });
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
test("a backup never replaces a draft its reviewer had not seen", () => {
    const lead = world();
    lead.load([file(draft("psu"))]);
    const theirs = M.project("Bench 4");
    M.apply(theirs, { type: "import", data: draft("psu") });
    review(theirs);
    const backup = file(structuredClone(M.record(theirs)), "from-reviewer.json", "backup");
    const newer = draft("psu", (d) => (d.tests[0].configuration = "new load"));
    lead.load([file(newer)]);
    const late = (p) => (p.events.at(-1).at = "2099-01-01T00:00:00.000Z");
    late(lead.project("psu"));
    // The review work arrives, and the draft it never covered goes on top of it.
    const [change] = lead.load([backup]).changes;
    assert.deepEqual([change.action, change.reopened, change.reviewed], ["updated", 1, 0]);
    assert.equal(lead.project("psu").tests[0].config, "new load");
    assert.equal(lead.project("psu").tests[0].review, null);
    assert.ok(lead.project("psu").tests[0].history.some((h) => /Reviewed by Mel/.test(h.message)));
    // When the draft here was loaded before the reviewer's, nobody can tell which is newer.
    const odd = world();
    odd.load([file(newer)]);
    odd.project("psu").events[0].at = "2020-01-01T00:00:00.000Z";
    assert.match(odd.load([backup]).problems[0].message, /made with a different draft. The one here was kept/);
    assert.equal(odd.project("psu").tests[0].config, "new load");
    // A separate copy of the same draft, loaded at another time, still accepts it.
    const same = world();
    same.load([file(draft("psu"))]);
    same.project("psu").events[0].at = "2020-01-01T00:00:00.000Z";
    assert.deepEqual(actions(same.load([backup])), ["psu updated"]);
});
test("a newer draft inside an unreviewed backup reopens the review it changes", () => {
    const lead = world();
    lead.load([file(draft("psu"))]);
    review(lead.project("psu"));
    const other = M.project("psu");
    M.apply(other, { type: "import", data: draft("psu") });
    M.apply(other, { type: "import", data: draft("psu", (d) => (d.tests[0].configuration = "new load")) });
    const send = (at) => {
        const data = structuredClone(M.record(other));
        data.events.at(-1).at = at;
        return file(data, "psu.json", "backup");
    };
    const r = lead.load([send("2020-01-01T00:00:00.000Z")]);
    assert.match(r.problems[0].message, /different draft of “psu”, and the order[^]*The one here was kept/);
    assert.equal(lead.project("psu").tests[0].review.actor, "Mel");
    const [change] = lead.load([send("2099-01-01T00:00:00.000Z")]).changes;
    assert.deepEqual([change.action, change.reopened], ["updated", 1]);
    assert.equal(lead.project("psu").tests[0].config, "new load");
    assert.equal(lead.project("psu").tests[0].review, null);
    assert.deepEqual(actions(lead.load([send("2099-01-01T00:00:00.000Z")])), ["psu unchanged"]);
});
test("two drafts loaded at the same moment have no order, unless one history goes on from the other", () => {
    const at = "2026-01-01T00:00:00.000Z";
    const copy = (...loads) => {
        const p = M.project("psu");
        for (const [load, time] of loads) M.apply(p, { type: "import", data: draft("psu", (d) => (d.tests[0].configuration = load)) }, time);
        return p;
    };
    const open = (here, there) => {
        const w = world();
        w.load([file(M.record(here), "here.json", "backup")]);
        review(w.project("psu"));
        const r = w.load([file(M.record(there), "there.json", "backup")]);
        return [r.problems.length, w.project("psu").tests[0].config, !!w.project("psu").tests[0].review];
    };
    const early = "2020-01-01T00:00:00.000Z";
    assert.deepEqual(open(copy(["A", at]), copy(["B", at])), [1, "A", true]);
    assert.deepEqual(open(copy(["B", at]), copy(["A", at])), [1, "B", true]);
    assert.deepEqual(open(copy(["A", early], ["B", at]), copy(["A", at])), [1, "B", true]);
    // The same draft loaded at another time is not the same history.
    assert.deepEqual(open(copy(["A", at]), copy(["A", early], ["B", at])), [1, "A", true]);
    // One copy goes on from the other, so its later draft is the current one.
    assert.deepEqual(open(copy(["A", at]), copy(["A", at], ["B", at])), [0, "B", false]);
    assert.deepEqual(open(copy(["A", at], ["B", at]), copy(["A", at])), [0, "B", true]);
});
test("a backup says how many tests its newest draft left out", () => {
    const lead = world();
    lead.load([file(draft("psu"))]);
    const total = lead.project("psu").tests.length;
    const other = M.project("psu");
    M.apply(other, { type: "import", data: draft("psu") });
    const [kept] = lead.load([file(M.record(other), "psu.json", "backup")]).changes;
    assert.equal(kept.absent, 0);
    // The later draft changes one test and leaves another out.
    const change = (d) => ((d.tests[0].configuration = "new load"), d.tests.pop());
    M.apply(other, { type: "import", data: draft("psu", change) });
    for (const w of [lead, world()]) {
        const [c] = w.load([file(M.record(other), "psu.json", "backup")]).changes;
        assert.equal(c.absent, 1);
        assert.equal(w.project(w.col.suites[0].name).tests.length, total);
    }
});
test("a file that changes nothing is described by the suite that is kept", () => {
    const lead = world();
    lead.load([file(draft("psu"))]);
    const older = M.record(lead.project("psu"));
    review(lead.project("psu"));
    // Someone else opened a later draft that only leaves a test out.
    const shorter = draft("psu", (d) => d.tests.pop());
    const other = M.project("psu");
    M.apply(other, { type: "import", data: shorter });
    const sent = M.record(other);
    sent.events[0].at = "2099-01-01T00:00:00.000Z";
    const [c] = lead.load([file(sent, "psu.json", "backup")]).changes;
    assert.deepEqual([c.action, c.absent, c.reviewed], ["unchanged", 1, 1]);
    // An earlier copy leaves the suite as it is, with its review.
    const [again] = lead.load([file(older, "psu.json", "backup")]).changes;
    assert.deepEqual([again.action, again.absent, again.reviewed], ["unchanged", 0, 1]);
});
test("going back to an earlier draft reopens a review of the one between", () => {
    const [a, b] = [draft("psu"), draft("psu", (d) => (d.tests[0].configuration = "new load"))];
    // Both copies start with A then B. One goes back to A, the other reviews B.
    const copy = (data, last, at) => {
        const p = M.project("psu");
        for (const d of [a, b]) M.apply(p, { type: "import", data: d }, "2026-01-01T00:00:00.000Z");
        if (data) M.apply(p, { type: "import", data }, at);
        if (last) review(p);
        return p;
    };
    for (const reviewedHere of [false, true]) {
        const reviewed = copy(null, true),
            reverted = copy(a, false, "2026-01-02T00:00:00.000Z");
        const [here, there] = reviewedHere ? [reviewed, reverted] : [reverted, reviewed];
        const w = world();
        w.load([file(M.record(here), "here.json", "backup")]);
        const [change] = w.load([file(M.record(there), "there.json", "backup")]).changes;
        assert.deepEqual([change.action, change.reopened], ["updated", 1]);
        assert.equal(w.project("psu").tests[0].config, a.tests[0].configuration);
        assert.equal(w.project("psu").tests[0].review, null);
        assert.ok(w.project("psu").tests[0].history.some((h) => /Reviewed by Mel/.test(h.message)));
    }
    // Someone who only ever had A, but loaded it last, may or may not mean to go back.
    const w = world();
    w.load([file(M.record(copy(null, true)), "here.json", "backup")]);
    const only = M.project("psu");
    M.apply(only, { type: "import", data: a }, "2026-01-03T00:00:00.000Z");
    assert.match(w.load([file(M.record(only), "a.json", "backup")]).problems[0].message, /The one here was kept/);
    assert.equal(w.project("psu").tests[0].review.actor, "Mel");
});
test("a minus after any separator keeps a negative suite apart", () => {
    for (const listed of [["PSU -15V", "PSU 15V"], ["PSU 15V", "PSU -15V"]])
        for (const id of ["psu_-15v", "psu--15v", "psu -15v"]) {
            const w = world(C.expect(C.create("Audit"), listed));
            w.load([file(draft("x"), id + ".json")]);
            assert.deepEqual(w.col.suites.filter((s) => s.project).map((s) => s.name), ["PSU -15V"], id);
            w.load([file(draft("y"), "psu-15v.json")]);
            assert.equal(w.project("PSU 15V").events[0].cmd.data.project, "y");
        }
});
for (const value of [",5", ".5", "5", "0,5"])
test("negative quantities preserve their sign through attachment and import · " + value, () => {
    const positive = value + " V", negative = "-" + positive;
    for (const name of [negative, "- " + positive, "−" + positive, "– " + positive, "‑ " + positive]) {
        const signed = M.project(name);
        M.apply(signed, { type: "import", data: draft("rail") });
        review(signed);
        for (const names of [[positive], [positive, negative], [negative, positive]]) {
            const col = C.expect(C.create("Audit"), names);
            assert.deepEqual(col.suites.map((s) => s.name), names);
            const label = names.length === 1 ? name : negative;
            const attached = world(C.attach(col, new Map(), [["signed", signed]]));
            attached.projects.set("signed", signed);
            assert.deepEqual(approvedSuites(attached), [label]);
            assert.equal(attached.project(positive), undefined);
            const loaded = world(col);
            const result = loaded.load([manualBackup(signed)]);
            assert.deepEqual(result.problems, []);
            assert.deepEqual(result.without, [positive]);
            assert.deepEqual(approvedSuites(loaded), [label]);
            assert.equal(loaded.project(positive), undefined);
            const restored = world();
            assert.deepEqual(restored.load([file(attached.file(), "saved.json", "collection")]).without, [positive]);
            assert.deepEqual(approvedSuites(restored), [label]);
        }
    }
});
test("pin polarity is independent of the following measurement or connection", () => {
    for (const pin of ["VIN", "D", "d0", "AIN12", "P2A8", "INPUT", "P1.0", "GPIO_1", "AIN[1]", "AIN_1", "CH_2", "J1-2", "P0.1"])
        for (const suffix of ["", " 1.8 V", " .5V", " 100 mA", " and output-stage", " to GND-sense"])
            for (const sign of ["-", "–", "‑", "−", " (-)", " [ – ]"]) {
                const marked = pin + sign + suffix;
                assert.notEqual(files.plain(marked), files.plain(pin + suffix), marked);
                assert.equal(files.plain(marked), files.plain(pin + "−" + suffix), marked);
            }
});
test("pin polarity and measurement sign stay attached to different tokens", () => {
    for (const pin of ["AIN1", "GPIO_1", "VIN", "P1.0", "AIN[1]"])
        for (const sign of ["-", "–", "−", "+"])
            for (const value of ["3.3 V", ".5V", "100 mA"]) {
                const signedPin = pin + sign + " " + value;
                const signedValue = pin + " " + sign + value;
                assert.notEqual(files.plain(signedPin), files.plain(signedValue), signedPin);
                for (const separator of [":", ";", ",", "/", "·", "_", "|", "=", "→", "@"]) {
                    const before = pin + sign + separator + " " + value;
                    const after = pin + separator + " " + sign + value;
                    assert.notEqual(files.plain(before), files.plain(after), before);
                    assert.equal(files.plain(before), files.plain(pin + " (" + sign + ")" + separator + " " + value), before);
                }
                assert.equal(files.plain(pin + sign + "(" + value + ")"), files.plain(signedPin));
                assert.equal(files.plain(pin + " (" + sign + ") " + value), files.plain(signedPin));
                assert.equal(files.plain(pin + " (" + sign + value + ")"), files.plain(signedValue));
            }
});
for (const [negative, positive] of [["-VCC rail", "VCC rail"], ["VIN-", "VIN"], ["Rail -V", "Rail V"], ["D- signal", "D signal"],
    ["AIN1-", "AIN1"], ["D0- signal", "D0 signal"], ["CH2- (low)", "CH2 (low)"],
    ["–VCC rail", "VCC rail"], ["VIN–", "VIN"], ["‑VCC rail", "VCC rail"], ["AIN1‑", "AIN1"],
    ["PSU -5V", "PSU - 5V"], ["PSU - 5V", "PSU -5V"], ["0 V -5 V", "0 V - 5 V"],
    ["Rail: - 5 V", "Rail 5 V"], ["Board (Rev 1) -5V", "Board (Rev 1) - 5V"],
    ["AIN1- 3.3 V", "AIN1 3.3 V"], ["D10‑ 5V", "D10 5V"], ["CH2– ,5 V", "CH2 ,5 V"],
    ["VIN- to GND-sense resistance", "VIN to GND-sense resistance"],
    ["VIN- and VOUT-sense", "VIN and VOUT-sense"], ["D- or D-plus", "D or D-plus"],
    ["INPUT- or OUTPUT-stage", "INPUT or OUTPUT-stage"], ["VIN (-)", "VIN"], ["VIN [ – ]", "VIN"], ["(-)VIN", "VIN"], ["VIN -", "VIN"], ["- VIN", "VIN"],
    ["AIN1-: 3.3 V", "AIN1 -3.3 V"], ["AIN1-, 3.3 V", "AIN1 -3.3 V"], ["AIN1-/3.3 V", "AIN1 -3.3 V"],
    ["AIN1-, VREF", "AIN1 -VREF"], ["D-, D+", "D -D+"],
    ...["PSU rev.", "Load 50%", "CS#", "CS*", "Angle 45°", 'Fixture "A"', "Fixture ‘A’", "Fixture “A”"].flatMap((label) =>
        [[label + " -5 V", label + " - 5 V"], [label + " — 5 V", label + " -5 V"]]),
    ["VIN- /CS", "VIN-/CS"], ["VIN+ /EN", "VIN+/EN"], ["D+ /D-", "D+/D-"],
    ["AIN[1] /CS", "AIN[1]/CS"], ["PSU (5V) /EN", "PSU (5V)/EN"],
    ["Load 50% /CS", "Load 50%/CS"], ['Fixture "A" /CS', 'Fixture "A"/CS'],
    ["ADC1 / ADC4", "ADC1–ADC4"], ["TP1 / TP4", "TP1–TP4"],
    ["P0.1 & P0.4", "P0.1–P0.4"], ["GPIO_1 / GPIO_4", "GPIO_1–GPIO_4"],
    ["5 V / - 12 V", "5 V – -12 V"], ["AIN1- & AIN2-", "AIN1- – AIN2-"],
    ["100 uA / 200 uA", "100 uA – 200 uA"],
    ["Test Point 1 / Test Point 4", "Test Point 1–Test Point 4"],
    ["Power Supply 1 & Power Supply 2", "Power Supply 1–Power Supply 2"],
    ["Relay K1 / Relay K2", "Relay K1–Relay K2"],
    ["Slot 1B / 2C", "Slot 1B – 2C"],
    ["CH 1A & 4 Gain", "CH 1A–4 Gain"], ["CH 1B & 2 Gain", "CH 1B–2 Gain"],
    ["CH 1- & 2 Gain", "CH 1- – 2 Gain"], ["Relay 1A & 2B", "Relay 1A–2B"],
    ["AIN [1]- & [2A]", "AIN [1]- – [2A]"], ["CH 1- & 2A Gain", "CH 1- – 2A Gain"],
    ["Connector 1A, 1D Continuity", "Connector 1A–1D Continuity"],
    ["Relay 1B & 2", "Relay 1B–2"], ["Relay 1A & 2 Gain", "Relay 1A–2 Gain"],
    ["Relay 1- & 2 Gain", "Relay 1- – 2 Gain"],
    ["DC Voltage 1, 10, 100 V", "DC Voltage 1 and 10–100 V"],
    ["Slot 1A & 2C & 3A", "Slot 1A & 2C–3A"], ["AIN 1A / 2C", "AIN 1A – 2C"],
    ["I2C1 / I2C4", "I2C1–I2C4"], ["I2C 1 & I2C 4", "I2C 1 – I2C 4"],
    ["I2S1 / I2S2", "I2S1–I2S2"], ["J1A-1 & J1A-4", "J1A-1 – J1A-4"],
    ["Bank 1 CH 1 / Bank 1 CH 4", "Bank 1 CH 1 – Bank 1 CH 4"],
    ["100 uS", "100 us"], ["100 uS / 200 mS", "100 uS – 200 mS"],
    ["100 mVp / 2 V", "100 mVp – 2 V"], ["100 mVp / 2 Vpp", "100 mVp – 2 Vpp"],
    ["CH 1- & 2", "CH 1- – 2"], ["CH 1+ / 2", "CH 1+ – 2"],
    ["CH 1- & 2-", "CH 1- – 2-"], ["CH 1+ / 2+", "CH 1+ – 2+"],
    ["AIN 1- & 2-", "AIN 1- – 2-"], ["CH 1 (-) & 2 (-)", "CH 1 (-) – 2 (-)"],
    ["100 mV DC / 5 V DC", "100 mV DC – 5 V DC"], ["5 V DC / 12 V AC", "5 V DC – 12 V AC"],
    ["100 mV RMS & 2 V RMS", "100 mV RMS – 2 V RMS"], ["5 V DC / 12 V", "5 V DC – 12 V"],
    ["CH 1 / 4", "CH 1–4"], ["5 V / 12 V", "5 V–12 V"], ["5V/12V", "5V–12V"],
    ["1/4 V", "1 & 4 V"], ["CH 1 & 4", "CH 1–4"], ["CH [1] & [4]", "CH [1–4]"], ["CH 1, 4", "CH 1–4"],
    ["CH1 & CH4", "CH1–CH4"], ["5 V & 12 V", "5 V–12 V"], ["CH1,CH4", "CH1–CH4"],
    ["Sweep 0 V → - 5 V", "Sweep 0 V → 5 V"], ["Range -10 … - 5 V", "Range -10 … 5 V"],
    ["CH (1), (4)", "CH (1–4)"], ["CH 1; 4", "CH 1-4"], ["CH 1, 4", "CH 1,4"],
    ["VIN+ -5 V", "VIN+ - 5 V"], ["VIN+ -5 V", "VIN+ — 5 V"],
    ["VIN- -5 V", "VIN- - 5 V"], ["AIN1- -5 V", "AIN1- - 5 V"],
    ...[":", ";", "/", ",", "·", "_"].flatMap((sep) =>
        ["-", "+"].map((sign) => ["VIN" + sign + sep + " 5 V", "VIN" + sep + " " + sign + "5 V"])),
    ["AIN1- 3.3 V", "AIN1 -3.3 V"], ["VIN (-) 5 V", "VIN (-5 V)"], ["VIN (+) 5 V", "VIN (+5 V)"],
    ...["AIN_1", "J1-2", "P0.1"].map((pin) => [pin + "- 3.3 V", pin + " 3.3 V"]),
    ["VIN+ 5 V", "VIN +5 V"], ["P1.0- 3.3 V", "P1.0 3.3 V"], ["GPIO_1- 3.3 V", "GPIO_1 3.3 V"], ["AIN[1]- 3.3 V", "AIN[1] 3.3 V"],
    ...["Input- and Output- short", "Input- & Output+ short", "input- and output- short", "input- & output+ short",
        "Input- or Output", "Input- and Output− short"].map((s) => [s, s.replace("-", "")]),
    ['Trip (" - 5 V")', 'Trip (" 5 V")'], ['Trip (" – 5 V")', 'Trip (" 5 V")'],
    ...[">", "<", "→", "⇒", "↔", "…", "...", "±", "~", "×", "≥", "≤", "@", "&", "|", "=", ":", "“", '"'].flatMap((op) =>
        ["-", "–"].map((dash) => ["Trip " + op + " " + dash + " 5 V", "Trip " + op + " 5 V"]))])
test("pin and rail polarity survives import and export · " + negative + " vs " + positive, () => {
    const signed = M.project(negative);
    M.apply(signed, { type: "import", data: draft("negative") });
    review(signed);
    for (const names of [[positive], [positive, negative], [negative, positive]]) {
        const expected = C.expect(C.create("Audit"), names);
        assert.deepEqual(expected.suites.map((s) => s.name), names);
        const attached = world(C.attach(expected, new Map(), [["signed", signed]]));
        attached.projects.set("signed", signed);
        assert.deepEqual(approvedSuites(attached), [negative]);
        assert.equal(attached.project(positive), undefined);
        const w = world(expected);
        assert.deepEqual(w.load([manualBackup(signed)]).without, [positive]);
        assert.deepEqual(approvedSuites(w), [negative]);
        const data = w.file();
        for (const copy of [false, true]) {
            const other = world();
            const input = copy ? C.fill(data, w.col, w.projects).data : data;
            const result = other.load([file(input, "rack.json", "collection")]);
            assert.deepEqual(result.problems, []);
            assert.deepEqual(result.without, [positive]);
            assert.deepEqual(approvedSuites(other), [negative]);
        }
    }
    assert.equal(files.plain("psu-main"), files.plain("PSU main"));
});
test("backups need confirmation when a different name fills an empty suite, even before sign-off", () => {
    const signed = M.project("CH 1-4");
    M.apply(signed, { type: "import", data: draft("range") });
    const backup = () => file(M.record(signed), "review.json", "backup");
    const listing = () => world(C.expect(C.create("Rack"), ["CH 1–4"]));
    const verify = (w, inputs, needed, target) => {
        const result = w.load(inputs, target);
        assert.deepEqual(result.problems, []);
        assert.equal(result.changes.length, 1);
        assert.equal(result.changes[0].name, "CH 1–4");
        assert.equal(!!result.changes[0].confirmMatch, needed);
    };
    verify(listing(), [backup()], true);
    review(signed);
    verify(listing(), [backup()], true);
    verify(listing(), [backup()], false, 0);
    const slots = listing().file();
    const loose = files.open(Buffer.from(JSON.stringify({ ...slots, entries: [M.record(signed)] })));
    verify(world(), [{ file: "list.json", ...loose }], true);
    verify(world(), [file(slots, "list.json", "collection"), backup()], true);
    const exact = { ...M.record(signed), name: "CH 1–4" };
    verify(listing(), [file(exact, "review.json", "backup")], false);
    const linked = listing();
    verify(linked, [backup()], false, 0);
    verify(linked, [backup()], false);
    verify(world(), [file(linked.file(), "saved.json", "collection")], false);
});
test("a packed sign-off respects empty listings from another manifest in either order", () => {
    const signed = signedManual("CH 1-4");
    const list = world(C.expect(C.create("List"), ["CH 1–4"])).file();
    const slots = file(list, "list.json", "collection");
    for (const name of ["CH 1-4", "CH 1–4"]) {
        const project = M.record(signed);
        const packed = file({ ...world().file(), suites: [{ id: "other", name, project }] },
            "packed.json", "collection");
        for (const batch of [[slots, packed], [packed, slots]]) {
            const w = world();
            const result = w.load(batch);
            assert.deepEqual(result.problems, []);
            assert.equal(result.changes.length, 1);
            // A listing from another file in this batch accepts only an
            // exact suite label. The project can still have another name.
            const shared = name === "CH 1–4";
            assert.equal(result.changes[0].confirmMatch, shared ? name : undefined);
            assert.deepEqual(result.without, shared ? [] : ["CH 1–4"]);
            assert.deepEqual(approvedSuites(w), [name]);
        }
        const single = world().load([packed]);
        assert.equal(!!single.changes[0].confirmMatch, false);
    }
});
test("a rename checks the previous expected name only when the match was inferred", () => {
    const signed = signedManual("CH 1-4");
    for (const sameId of [true, false]) {
        const w = world(C.expect(C.create("Rack"), ["CH 1–4"]));
        const id = sameId ? w.col.suites[0].id : "new-row";
        const peer = { ...w.file(), edited: new Date(Date.parse(w.col.edited) + 1000).toISOString(),
            suites: [{ id, name: signed.name, project: M.record(signed) }] };
        const result = w.load([file(peer, "update.json", "collection")]);
        assert.deepEqual(result.problems, []);
        assert.equal(result.changes[0].confirmMatch, sameId ? undefined : "CH 1–4");
        if (!sameId) assert.equal(result.changes[0].sourceSuite, signed.name);
        assert.deepEqual(approvedSuites(w), [signed.name]);
    }
});
test("a blank manual project cannot prove who owns a signed backup", () => {
    const signed = signedManual("CH 1-4");
    for (const name of ["CH 1–4", signed.name]) for (const target of [0, null]) {
        const blank = M.project(name);
        const w = world(C.attach(C.create("Rack"), new Map(), [["blank", blank]]));
        w.projects.set("blank", blank);
        const result = w.load([manualBackup(signed)], target);
        assert.deepEqual(result.problems, []);
        const [change] = result.changes;
        assert.equal(change.action, "updated");
        assert.equal(!!change.confirmMatch, target === null && name !== signed.name);
        assert.deepEqual(approvedSuites(w), [name]);
        assert.equal(!!w.load([manualBackup(signed)]).changes[0].confirmMatch, false);
    }
});
test("an exact full manual project name cannot establish an empty suite's identity", () => {
    for (const length of [160, 161, 180]) for (const sameId of [true, false]) {
        const name = "x".repeat(length);
        const blank = M.project(name);
        const w = world(C.attach(C.create("Rack"), new Map(), [["blank", blank]]));
        w.projects.set("blank", blank);
        const [slot] = w.col.suites;
        slot.name = "CH 1–4";
        const id = sameId ? slot.id : "external";
        const data = { ...world().file(), suites: [{ id, name: "CH 1-4", project: M.record(signedManual(name)) }] };
        const result = w.load([file(data, "packed.json", "collection")]);
        assert.deepEqual(result.problems, []);
        assert.equal(result.changes.length, 1);
        const [change] = result.changes;
        assert.equal(change.action, "updated");
        assert.equal(change.confirmMatch, slot.name, String(length));
        assert.equal(change.sourceSuite, "CH 1-4");
        assert.deepEqual(approvedSuites(w), [slot.name]);
    }
});
for (const unrelated of [false, true])
test("a separate copy needs shared history for a loose sign-off · " + (unrelated ? "unrelated" : "blank"), () => {
    for (const length of [160, 161, 180]) {
        const name = "CH 1-4 " + "x".repeat(length - 7);
        const local = M.project(name), signed = signedManual(name);
        if (unrelated) M.apply(local, { type: "add", names: ["Board"], group: "Other" });
        const before = M.record(local);
        const w = world(C.attach(C.create("Rack"), new Map(), [["local", local]]));
        w.projects.set("local", local);
        const [owner] = w.col.suites;
        owner.name = name.slice(0, 160).replace("-", "–");
        for (const id of [owner.id, "external"]) for (const dictionary of [true, false]) {
            const backups = dictionary ? { [files.saved(name) + ".project.json"]: M.record(signed) } : [M.record(signed)];
            const data = { ...w.file(), suites: [{ id, name: owner.name }], backups };
            const opened = files.open(Buffer.from(JSON.stringify(data))).data;
            const filled = C.fill(opened, w.col, w.projects);
            assert.deepEqual(filled.carried, []);
            const copy = world({ ...C.read(opened), id: "copy" });
            const result = copy.load([file(filled.data, "copy.json", "collection")]);
            assert.deepEqual(result.problems, []);
            assert.equal(result.changes[0].confirmMatch, owner.name, JSON.stringify({ length, id, dictionary }));
            assert.deepEqual(approvedSuites(copy), [owner.name]);
            assert.deepEqual(copy.project(owner.name).events, signed.events);
            assert.deepEqual(M.record(local), before);
        }
    }
});
for (const kind of ["manual", "drafted", "redirected"])
test("a separate copy confirms the original suite of a loose signed backup · " + kind, () => {
    const saved = "CH 1-4", original = kind === "redirected" ? "Old Name" : saved;
    const w = world();
    const local = kind === "manual" ? signedManual(original) : M.project(original);
    if (kind !== "manual") M.apply(local, { type: "import", data: draft("ch-1-4") });
    w.col = C.attach(w.col, w.projects, [["local", local]]);
    w.projects.set("local", local);
    const [owner] = w.col.suites;
    owner.name = saved;
    const signed = M.replay(M.record(local));
    if (kind !== "manual") review(signed);
    for (const id of [owner.id, "external"]) for (const name of [saved, "CH 1–4"])
        for (const dictionary of [true, false]) {
            const suites = [{ id, name }];
            if (kind === "redirected") suites.push({ id: "old", name: original });
            const backups = dictionary ? { [files.saved(original) + ".project.json"]: M.record(signed) } : [M.record(signed)];
            const opened = files.open(Buffer.from(JSON.stringify({ ...w.file(), suites, backups }))).data;
            const filled = C.fill(opened, w.col, w.projects);
            assert.deepEqual(filled.carried, []);
            const copy = world({ ...C.read(opened), id: "copy" });
            const result = copy.load([file(filled.data, "copy.json", "collection")]);
            assert.deepEqual(result.problems, []);
            const [change] = result.changes;
            const inferred = id !== owner.id && name !== saved;
            // The saved ID settles placement. A new sign-off named for
            // the other listed board still needs the reviewer's check.
            const redirected = kind === "redirected";
            assert.equal(change.confirmMatch, inferred || redirected ? name : undefined, JSON.stringify({ id, name, dictionary }));
            if (redirected) assert.equal(change.inferredSuite, original);
            if (inferred) assert.equal(change.sourceSuite, saved);
            assert.deepEqual(approvedSuites(copy), [name]);
            assert.deepEqual(copy.project(name).events, signed.events);
        }
});
test("a separate copy confirms a signed suite carried by a similar name alone", () => {
    for (const projectName of ["CH 1-4", "CH 1–4", "Previously named"]) {
        const w = world();
        w.load([manualBackup(signedManual(projectName))]);
        const [owner] = w.col.suites;
        owner.name = "CH 1-4";
        for (const id of [owner.id, "external"]) for (const name of [owner.name, "CH 1–4"]) {
            const data = { ...w.file(), suites: [{ id, name }] };
            const input = files.open(Buffer.from(JSON.stringify(data))).data;
            const filled = C.fill(input, w.col, w.projects);
            const copy = world();
            const result = copy.load([file(filled.data, "list.json", "collection")]);
            assert.deepEqual(result.problems, []);
            const inferred = id !== owner.id && name !== owner.name;
            assert.equal(!!result.changes[0].confirmMatch, inferred);
            if (inferred) assert.equal(result.changes[0].sourceSuite, owner.name);
            assert.deepEqual(approvedSuites(copy), [name]);
            const restored = world();
            const again = restored.load([file(copy.file(), "saved.json", "collection")]);
            assert.equal(!!again.changes[0].confirmMatch, false);
            assert.deepEqual(approvedSuites(restored), [name]);
        }
    }
});
for (const route of ["backup", "loose", "packed", "copy"])
test("confirm inferred manual history before its first sign-off · " + route, () => {
    const names = ["CH 1-4 V range", "CH 1, 4 V range"];
    for (const saved of names) for (const renamed of [false, true]) {
        const expected = names.find((name) => name !== saved);
        const hasSuite = route === "packed" || route === "copy";
        const signed = signedManual(renamed && hasSuite ? expected : saved);
        const unsigned = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const origin = world();
        origin.load([manualBackup(unsigned)]);
        const [owner] = origin.col.suites;
        owner.name = saved;
        const listing = () => world(C.expect(C.create("Other"), [expected]));
        const target = listing();
        const input = (project) => {
            if (route === "backup") return manualBackup(project);
            if (route === "loose") return looseManual(project);
            if (route === "copy" && project === unsigned) {
                const data = { ...origin.file(), suites: target.col.suites };
                const filled = C.fill(data, origin.col, origin.projects);
                assert.deepEqual(filled.carried, [expected]);
                return file(filled.data, "copy.json", "collection");
            }
            origin.projects.set(owner.project, project);
            return file(origin.file(), "rack.json", "collection");
        };
        const first = input(unsigned);
        const result = target.load([first]);
        assert.deepEqual(result.problems, []);
        assert.equal(result.changes[0].confirmMatch, expected);
        if (hasSuite) assert.equal(result.changes[0].sourceSuite, saved);
        assert.deepEqual(approvedSuites(target), []);
        if (route === "backup") assert.equal(listing().load([first], 0).changes[0].confirmMatch, undefined);
        const next = target.load([input(signed)]);
        assert.deepEqual(next.problems, []);
        assert.equal(next.changes[0].confirmMatch, undefined);
        assert.deepEqual(approvedSuites(target), [expected]);
    }
});
test("a separate copy confirms an unsigned draft carried between differently named suites", () => {
    const key = "ch-1-4-v-range";
    const names = ["CH 1-4 V range", "CH 1, 4 V range"];
    for (const saved of names) {
        const w = world(C.expect(C.create("Rack"), [saved]));
        w.load([file(draft(key))]);
        const [owner] = w.col.suites;
        for (const id of [owner.id, "external"]) for (const name of names) {
            const data = { ...w.file(), suites: [{ id, name }] };
            const opened = files.open(Buffer.from(JSON.stringify(data))).data;
            const filled = C.fill(opened, w.col, w.projects);
            const copy = world();
            const result = copy.load([file(filled.data, "list.json", "collection")]);
            assert.deepEqual(result.problems, []);
            const inferred = id !== owner.id && name !== saved;
            assert.equal(result.changes[0].confirmMatch, inferred ? name : undefined);
            if (inferred) assert.equal(result.changes[0].sourceSuite, saved);
            assert.deepEqual(copy.project(name).events, w.project(saved).events);
            const restored = world();
            const again = restored.load([file(copy.file(), "saved.json", "collection")]);
            assert.equal(again.changes[0].confirmMatch, undefined);
            const continuation = structuredClone(w.project(saved));
            review(continuation);
            const signed = restored.load([file(M.record(continuation), "review.json", "backup")]);
            assert.deepEqual(signed.problems, []);
            assert.equal(signed.changes[0].confirmMatch, undefined);
            assert.deepEqual(approvedSuites(restored), [name]);
            const update = restored.load([file(draft(key, (d) => (d.tests[0].configuration = "changed")))]);
            assert.equal(update.changes[0].action, "updated");
            assert.equal(update.changes[0].confirmMatch, undefined);
        }
    }
});
for (const [title, id] of [
    ["Relay 10A / 250V", "relay-10a-250v"],
    ["Relay 5A, 10s", "relay-5a-10s"],
    ["Module 5V, 85C", "module-5v-85c"],
    ["Module 5V, 10K", "module-5v-10k"],
    ["Connector 24V / 60C", "connector-24v-60c"],
    ["Connector 2 A / 60 C", "connector-2-a-60-c"],
    ["Relay 12V / 2s", "relay-12v-2s"],
    ["Relay 2, 24V", "relay-2-24v"],
    ["Connector 5A / 250V", "connector-5a-250v"],
    ["Module 24V / 2A", "module-24v-2a"],
    ["Bay 24V / 15W", "bay-24v-15w"],
    ["PSU 2, (5V)", "psu-2-5v"],
    ["24 V I/O Module 2", "24v-io-module-2"],
    ["24 V, 10 A PSU", "24-v-10-a-psu"],
    ["Board 1B, 5V rail", "board-1b-5v-rail"],
    ["CH 1, 10 V range", "ch-1-10-v-range"],
    ["Slot 3, 5V rail", "slot-3-5v-rail"],
    ["Slot 1B, 5V rail", "slot-1b-5v-rail"],
    ["CH 1A, 10V range", "ch-1a-10v-range"],
    ["CH 1A, 4-wire ohms", "ch-1a-4-wire-ohms"],
    ["COM 3, 9600 baud", "com-3-9600-baud"],
    ["ADC 2, 12 bit", "adc-2-12-bit"],
    ["Overload 5A, 10s", "overload-5a-10s"],
    ["Overload 5 A, 10 s", "overload-5-a-10-s"],
    ["Regulator 5V, 85C", "regulator-5v-85c"],
    ["Divider 5V, 10K", "divider-5v-10k"],
    ["Cable 2A / 60C", "cable-2a-60c"],
    ["DMM 1, 4-wire ohms", "dmm-1-4-wire-ohms"],
    ["AIN1-/5V", "ain1-_5v"],
    ["CH 1- / 2V", "ch-1-_2v"],
    ["100 ohm, 4-wire", "100-ohm-4-wire"],
    ["5V, 2x gain", "5v-2x-gain"],
    ["100 uS, 200 ms", "100-uS-200-ms"],
    ["US adapter", "us-adapter"],
    ["24 V, 2-channel PSU", "24-v-2-channel-psu"],
    ["PSU 2, 5 V rail", "psu-2-5-v-rail"],
    ["5 V / 2 A supply", "5-v-2-a-supply"],
    ["12V / 500mA adapter", "12v-500ma-adapter"],
    ["5 V, 10 W supply", "5-v-10-w-supply"],
    ["Bench 2 AC/DC Supply 12 V", "bench-2-ac-dc-supply-12-v"],
    ["Bridge 2 mV/V 350 ohm", "bridge-2-mv-v-350-ohm"],
    ["RS232/RS485 adapter", "rs232-rs485-adapter"],
    ["Rack 4, PSU 2", "rack-4-psu-2"],
    ["Rack 4; PSU 2", "rack-4-psu-2"],
    ["Bench 1 R&D station 2", "bench-1-rd-station-2"],
    ["Rack 4, PSU 2, CH 1 & 4", "rack-4-psu-2-ch-1-and-4"],
])
test("numbered titles keep ordinary punctuation across loose and packed drafts · " + title, () => {
    const item = file(draft(id), id + ".json");
    const packed = file(C.pack("From agent", [item]), "packed.json", "collection");
    for (const input of [item, packed]) {
        const w = world(C.expect(C.create("Audit"), [title]));
        assert.equal(C.expect(C.create("Audit"), [id, title]).suites.length, 1);
        const result = w.load([input]);
        assert.deepEqual(result.problems, []);
        assert.deepEqual(result.without, []);
        assert.deepEqual(w.col.suites.map((s) => [s.name, s.key]), [[title, id]]);
    }
});
for (const [first, second, id] of [
    ["5 V DC", "12 V DC", "5-v-dc-and-12-v-dc"],
    ["CH-1", "CH-4", "ch-1-and-ch-4"],
    ["P0.1", "P0.4", "p0.1-and-p0.4"],
    ["J1-1", "J1-4", "j1-1-and-j1-4"],
    ["GPIO_1", "GPIO_4", "gpio_1-and-gpio_4"],
    ["AIN[1][1]", "AIN[1][4]", "ain-1-1-and-ain-1-4"],
    ["CH1B", "CH4C", "ch1b-and-ch4c"],
    ["J1", "J4", "j1-and-j4"],
    ["K1", "K2", "k1-and-k2"],
    ["2-wire", "4-wire", "2-wire-and-4-wire"],
    ["Slot 1B", "2B", "slot-1b-and-2b"],
    ["Slot 1B", "1C", "slot-1b-and-1c"],
    ["Slot 1B", "2C", "slot-1b-and-2c"],
    ["Slot 1A", "2C", "slot-1a-and-2c"],
    ["Relay 1A", "2B", "relay-1a-and-2b"],
    ["Relay 1A", "2C", "relay-1a-and-2c"],
    ["Relay 1A", "4 Gain", "relay-1a-and-4-gain"],
    ["Connector 1A", "1D Continuity", "connector-1a-and-1d-continuity"],
    ["Connector 1A", "2B", "connector-1a-and-2b"],
    ["Bay 1B", "2A", "bay-1b-and-2a"],
    ["Module 1A", "2B", "module-1a-and-2b"],
    ["CH 1A", "4 Gain", "ch-1a-and-4-gain"],
    ["CH 1B", "2 Gain", "ch-1b-and-2-gain"],
    ["AIN 1A", "2C", "ain-1a-and-2c"],
    ["I2C1", "I2C4", "i2c1-and-i2c4"],
    ["I2C 1", "I2C 4", "i2c-1-and-i2c-4"],
    ["I2S1", "I2S2", "i2s1-and-i2s2"],
    ["J1A-1", "J1A-4", "j1a-1-and-j1a-4"],
    ["Bank 1 CH 1", "Bank 1 CH 4", "bank-1-ch-1-and-bank-1-ch-4"],
    ["100 uS", "200 mS", "100-uS-and-200-mS"],
    ["100 uS", "200 S", "100-uS-and-200-S"],
    ["100 nS", "200 uS", "100-nS-and-200-uS"],
    ["100 mVp", "2 V", "100-mvp-and-2-v"],
    ["100 mVp", "2 Vpp", "100-mvp-and-2-vpp"],
    ["100 mAp", "2 A", "100-map-and-2-a"],
    ["100 mWp", "2 Wpk", "100-mwp-and-2-wpk"],
    ["Pin 1V", "2A", "pin-1v-and-2a"],
    ["5 V DC", "12 V AC", "5-v-dc-and-12-v-ac"],
    ["10 mV DC", "1 V DC", "10-mv-dc-and-1-v-dc"],
    ["100 mV RMS", "2 V RMS", "100-mv-rms-and-2-v-rms"],
    ["5 V DC", "12 V", "5-v-dc-and-12-v"],
    ["1 VAC", "2 VDC", "1-vac-and-2-vdc"],
    ["Power Supply 1", "Power Supply 2", "power-supply-1-and-power-supply-2"],
    ["Test Point 1", "Test Point 4", "test-point-1-and-test-point-4"],
    ["Relay K1", "Relay K2", "relay-k1-and-relay-k2"],
    ["100 uA", "200 mA", "100-ua-and-200-ma"],
    ["3 dB", "6 dB", "3-db-and-6-db"],
])
test("selections with repeated labels or suffixes stay distinct from ranges · " + id, () => {
    const span = id.replace("-and-", "-");
    for (const separator of [" & ", " / ", ", ", "; "]) {
        const name = first + separator + second, range = first + " – " + second;
        assert.equal(files.plain(name), files.plain(id), name);
        assert.notEqual(files.plain(name), files.plain(range), name);
        for (const names of [[name, range], [range, name]])
            assert.deepEqual(C.expect(C.create("Rack"), names).suites.map((s) => s.name), names);
        for (const packed of [false, true]) {
            const input = (key) => {
                const item = file(draft(key), key + ".json");
                return packed ? file(C.pack("Agent", [item]), "packed.json", "collection") : item;
            };
            const w = world(C.expect(C.create("Rack"), [name]));
            assert.deepEqual(w.load([input(span)]).without, [name]);
            assert.deepEqual(w.load([input(id)]).without, []);
            assert.equal(w.project(name).tests[0].key.split("/")[0], id);
        }
    }
});
test("repeated numbered selections stay separate from range drafts", () => {
    for (const label of ["ADC", "TP", "AI", "CH", "Input", "Sensor"]) {
        const list = label + "1 / " + label + "4", range = label + "1–" + label + "4";
        const first = label.toLowerCase() + "1", last = label.toLowerCase() + "4";
        const selected = first + "-and-" + last, span = first + "-" + last;
        assert.equal(files.plain(list), files.plain(selected), list);
        for (const [name, other] of [[list, span], [range, selected]]) {
            const item = file(draft(other), other + ".json");
            for (const input of [item, file(C.pack("Agent", [item]), "packed.json", "collection")]) {
                const w = world(C.expect(C.create("Rack"), [name]));
                assert.deepEqual(w.load([input]).without, [name], name);
            }
        }
        for (const names of [[list, range], [range, list]]) {
            const w = world(C.expect(C.create("Rack"), names));
            w.load([file(draft(span)), file(draft(selected))]);
            assert.deepEqual(w.col.suites.map((s) => s.name), names);
            assert.equal(w.project(list).tests[0].key.split("/")[0], selected);
            assert.equal(w.project(range).tests[0].key.split("/")[0], span);
        }
    }
});
test("explicit channel lists retain their separators across brackets and spacing", () => {
    const list = files.plain("ch-1-and-4"), range = files.plain("ch-1-4");
    assert.notEqual(list, range);
    assert.notEqual(list, files.plain("CH 1,4"));
    for (const left of ["1", "(1)", "[1]", "{1}"])
        for (const right of ["4", "(4)", "[4]", "{4}"])
            for (const separator of [" & ", "&", ", ", ";", "; ", " and ", " / "]) {
                const name = "CH " + left + separator + right;
                assert.equal(files.plain(name), list, name);
            }
    for (const pair of ["CH1,CH4", "CH1 & CH4", "CH1 / CH4", "CH1/CH4", "CH [1] & CH [4]"])
        assert.equal(files.plain(pair), files.plain("ch1-and-ch4"), pair);
    assert.equal(files.plain("CH [1], [4] & [6]"), files.plain("ch-1-and-4-and-6"));
});
test("a numeric range inside brackets keeps its meaning across dash spacing", () => {
    for (const brackets of ["()", "[]", "{}"])
        for (const dash of ["-", "–", "—"])
            for (const gap of [dash, dash + " ", " " + dash + " "]) {
                const name = "CH " + brackets[0] + "1" + gap + "4" + brackets[1];
                assert.equal(files.plain(name), files.plain("CH 1-4"), name);
            }
    assert.equal(files.plain("Load 50% - 5 V"), files.plain("Load 50% 5 V"));
    assert.equal(files.plain("AIN1-: 3.3 V"), files.plain("AIN1- 3.3 V"));
});
test("a shared channel label applies to every index until the list ends", () => {
    for (const [name, id, span] of [
        ["Slot 1A & 2C & 3A", "slot-1a-and-2c-and-3a", "slot-1a-and-2c-3a"],
        ["AIN 1A / 2C / 3A", "ain-1a-and-2c-and-3a", "ain-1a-and-2c-3a"],
        ["GPIO 1V, 2A, 3V", "gpio-1v-and-2a-and-3v", "gpio-1v-and-2a-3v"],
        ["CH 1- & 2", "ch-1-_and-2", "ch-1-_2"],
        ["CH 1- & 2 & 3-", "ch-1-_and-2-and-3-", "ch-1-_2-and-3-"],
        ["CH 1, 2, CH 3", "ch-1-and-2-and-ch-3", "ch-1-and-2-ch-3"],
        ["Rack 1 CH 2 & CH 3", "rack-1-ch-2-and-ch-3", "rack-1-ch-2-ch-3"],
        ["Rack 1 Slot 1A & 2C", "rack-1-slot-1a-and-2c", "rack-1-slot-1a-2c"],
        ["AIN 1- & 2B", "ain-1-_and-2b", "ain-1-_2b"],
        ["AIN 1- & 2A", "ain-1-_and-2a", "ain-1-_2a"],
        ["AIN [1]- & [2A]", "ain-1-_and-2a", "ain-1-_2a"],
        ["AIN [1]- & [2B]", "ain-1-_and-2b", "ain-1-_2b"],
        ["CH 1- & 2A Gain", "ch-1-_and-2a-gain", "ch-1-_2a-gain"],
        ["CH 1B & 2", "ch-1b-and-2", "ch-1b-2"],
        ["CH 1- & 2 Gain", "ch-1-_and-2-gain", "ch-1-_2-gain"],
        ["DC Voltage 1, 10, 100 V", "dc-voltage-1-and-10-and-100-v", "dc-voltage-1-and-10-100-v"],
        ["DC Voltage 10, 100 V", "dc-voltage-10-and-100-v", "dc-voltage-10-100-v"],
    ]) for (const packed of [false, true]) {
        const input = (key) => {
            const item = file(draft(key), key + ".json");
            return packed ? file(C.pack("Agent", [item]), "packed.json", "collection") : item;
        };
        const w = world(C.expect(C.create("Rack"), [name]));
        assert.deepEqual(w.load([input(span)]).without, [name], name);
        assert.deepEqual(w.load([input(id)]).without, [], name);
        assert.equal(w.project(name).tests[0].key.split("/")[0], id);
    }
});
test("check inferred punctuation matches before importing an unsigned draft", () => {
    const name = "AIN [1]- & [2A]", id = "ain-1-_and-2a";
    const listing = () => world(C.expect(C.create("Rack"), [name]));
    const loose = file(draft(id), id + ".json");
    const packed = file(C.pack("Agent", [loose]), "packed.json", "collection");
    for (const input of [loose, packed]) {
        const w = listing();
        const result = w.load([input]);
        assert.equal(result.changes[0].confirmMatch, name);
        assert.equal(result.changes[0].sourceName, id);
        assert.equal(w.load([input]).changes[0].confirmMatch, undefined);
        assert.equal(listing().load([loose], 0).changes[0].confirmMatch, undefined);
        const restored = world();
        assert.equal(restored.load([file(w.file(), "saved.json", "collection")]).changes[0].confirmMatch, undefined);
    }
});
for (const kind of ["signed", "manual", "draft", "bare"])
test("foreign empty listings cannot hide a missing suite or reserve a sibling · " + kind, () => {
    for (const reverse of [false, true]) for (const existing of [false, true]) {
        const w = world(C.expect(C.create("Local"), existing ? ["Power rails", "Thermal limits"] : ["Power rails"]));
        const [local] = w.col.suites;
        const power = { id: "peer-power", name: local.name };
        const thermal = { id: local.id, name: "Thermal limits" };
        const suites = reverse ? [power, thermal] : [thermal, power];
        if (kind === "signed") {
            const p = M.project(power.name);
            M.apply(p, { type: "import", data: draft("power-rails") });
            review(p);
            power.project = M.record(p);
        } else if (kind === "manual") power.project = M.record(signedManual(power.name));
        else if (kind === "draft") power.draft = draft("power-rails");
        const input = file({ ...world().file(), suites }, "peer.json", "collection");
        for (let n = 0; n < 2; n++) {
            const result = w.load([input]);
            assert.deepEqual(result.problems, []);
            assert.deepEqual(result.without, kind === "bare" ? [power.name, thermal.name] : [thermal.name]);
            assert.deepEqual(w.col.suites.map((s) => s.name), [power.name, thermal.name]);
            assert.equal(w.col.suites[0].id, local.id);
            assert.notEqual(w.col.suites[1].id, local.id);
            assert.deepEqual(approvedSuites(w), power.project ? [power.name] : []);
        }
    }
});
test("foreign listing order follows the file identities before ID collisions are released", () => {
    const local = C.expect(C.create("Local"), ["Power rails"]);
    const peer = world().file();
    const inputs = ["Signals", "Motor"].map((name) => file({ ...peer, suites: [
        { id: local.suites[0].id, name },
    ] }, name + ".json", "collection"));
    for (const pair of [inputs, [...inputs].reverse()])
        assert.deepEqual(world(local).load(pair).without, ["Power rails", "Motor", "Signals"]);
});
for (const kind of ["bare", "manual conflict", "draft conflict", "packed", "named", "explicit"])
test("suite IDs from separate files cannot combine unrelated work in one batch · " + kind, () => {
    for (const reverse of [false, true]) for (const earlier of [false, true]) {
        const w = world();
        const power = { id: "s-1", name: "Power rails" };
        const thermal = { id: "s-1", name: "Thermal limits" };
        const a = { ...world().file(), id: earlier ? "A" : "Z", suites: [thermal] };
        const b = { ...world().file(), id: "B", suites: [power] };
        const manual = kind === "manual conflict";
        const signed = manual ? signedManual(power.name) : M.project(power.name);
        if (!manual) {
            M.apply(signed, { type: "import", data: draft("power-rails") });
            review(signed);
        }
        power.project = M.record(signed);
        const conflict = kind.endsWith("conflict");
        if (manual) {
            const other = structuredClone(signed);
            M.apply(other, { type: "reopen", id: 1 });
            a.entries = { "Thermal limits.json": M.record(other) };
        } else if (conflict) a.entries = { "Thermal limits.json":
            draft("power-rails", (d) => d.tests[0].configuration = "Revised") };
        else if (kind === "packed") thermal.draft = draft("thermal-limits");
        else if (kind !== "bare")
            a.entries = { [kind === "explicit" ? thermal.id : "Thermal limits.json"]: draft("thermal-limits") };
        const inputs = [a, b].map((data) => ({ file: data.id + ".json", ...files.open(Buffer.from(JSON.stringify(data))) }));
        if (reverse) inputs.reverse();
        const missing = conflict || kind === "bare";
        for (let n = 0; n < 2; n++) {
            const result = w.load(inputs);
            assert.equal(result.problems.length, Number(conflict), JSON.stringify(result.problems));
            if (conflict) assert.match(result.problems[0].message, /file name fits “Thermal limits”.*contents fit “Power rails”/);
            assert.ok(result.changes.every((c) => !c.confirmMatch));
            assert.deepEqual(result.without, missing ? [thermal.name] : []);
            assert.deepEqual(w.file().suites.map((s) => s.name).sort(), [power.name, thermal.name]);
            assert.deepEqual(approvedSuites(w), [power.name]);
            assert.deepEqual(w.project(power.name).events, signed.events);
            if (!missing) assert.equal(w.col.suites.find((s) => s.name === thermal.name).key, "thermal-limits");
        }
    }
});
for (const kind of ["draft", "backup", "invalid", "competing", "several"])
test("a foreign listing cannot hide a misfiled revision of a signed suite · " + kind, () => {
    for (const shared of [true, false]) for (const placement of ["misfiled", "hint", "correct"]) {
        const misfiled = placement !== "correct";
        const w = world();
        w.load([file(draft("power-rails"))]);
        const [local] = w.col.suites;
        local.name = "Power rails";
        const own = w.project(local.name);
        review(own);
        const before = M.record(own);
        const revised = draft("power-rails", (d) => d.tests[0].configuration = "Revised");
        const backup = structuredClone(own);
        M.apply(backup, { type: "import", data: revised });
        const slot = { id: shared ? local.id : "peer-thermal", name: "Thermal limits" };
        const label = (misfiled ? slot.name : local.name) + ".json";
        if (placement === "hint") slot.source = label;
        const data = { ...world().file(), suites: [slot] };
        if (kind === "several") Object.assign(slot, { a: draft("a"), b: draft("b") });
        else {
            data.entries = { [label]: kind === "backup" ? M.record(backup) :
                kind === "invalid" ? { ...revised, tests: null } : revised };
            if (kind === "competing") data.other = [M.record(backup)];
        }
        const input = { file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) };
        const refused = misfiled || !["draft", "backup"].includes(kind);
        for (let n = 0; n < 2; n++) {
            const result = w.load([input]);
            assert.deepEqual(result.without, [slot.name]);
            assert.deepEqual(w.col.suites.map((s) => s.name), [local.name, slot.name]);
            assert.deepEqual(approvedSuites(w), refused ? [local.name] : []);
            if (refused) {
                assert.deepEqual(result.changes, []);
                assert.deepEqual(M.record(w.project(local.name)), before);
                assert.equal(result.problems.length, 1);
                if (kind === "draft" || kind === "backup")
                    assert.match(result.problems[0].message, /file name fits “Thermal limits”.*contents fit “Power rails”/);
            } else {
                assert.deepEqual(result.problems, []);
                assert.equal(w.project(local.name).tests[0].config, "Revised");
            }
        }
    }
});
for (const placement of ["array", "direct", "filename", "id", "packed"])
test("an unreadable foreign revision keeps its own listing for a corrected retry · " + placement, () => {
    for (const kind of ["draft", "backup", "manual"]) {
        const w = world();
        w.load([file(draft("power-rails"))]);
        const [local] = w.col.suites;
        local.name = "Power rails";
        review(w.project(local.name));
        const before = w.file().suites[0];
        const peer = world().file();
        const manual = signedManual("Thermal limits");
        const load = (invalid) => {
            const slot = { id: local.id, name: "Thermal limits" };
            const data = { ...peer, suites: [slot] };
            const raw = draft("thermal-limits");
            const p = M.project(slot.name);
            M.apply(p, { type: "import", data: raw });
            const backup = kind !== "draft";
            const entry = backup ? structuredClone(M.record(kind === "manual" ? manual : p)) : raw;
            if (invalid) {
                if (backup) entry.events.push({ cmd: { type: "unknown" } });
                else entry.tests = null;
            }
            if (placement === "packed") slot[backup ? "project" : "draft"] = entry;
            else if (placement === "array") data.entries = [entry];
            else if (placement === "direct") data.entries = entry;
            else data.entries = { [placement === "id" ? slot.id : slot.name + ".json"]: entry };
            return w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        };
        for (const invalid of [true, true, false, false]) {
            const result = load(invalid);
            assert.equal(result.problems.length, Number(invalid), JSON.stringify(result.problems));
            assert.deepEqual(result.without, invalid ? ["Thermal limits"] : []);
            assert.deepEqual(w.col.suites.map((s) => s.name), ["Power rails", "Thermal limits"]);
            assert.deepEqual(w.file().suites[0], before);
            if (!invalid && kind === "manual") assert.deepEqual(w.project("Thermal limits").events, manual.events);
            else if (!invalid) assert.equal(w.col.suites[1].key, "thermal-limits");
        }
    }
});
for (const placement of ["array", "direct", "filename", "id", "packed"])
test("a faulty foreign entry leaves the original ID free for its sibling · " + placement, () => {
    for (const reverse of [true, false]) {
        const w = world(C.expect(C.create("Local"), ["Power rails"]));
        const local = w.col.suites[0].id;
        const peer = world().file();
        for (const invalid of [true, true, false, false]) {
            const slot = { id: local, name: "Thermal limits" };
            const suites = [slot, { id: "peer-power", name: "Power rails", draft: draft("power-rails") }];
            if (reverse) suites.reverse();
            const entry = draft("thermal-limits");
            if (invalid) entry.tests = null;
            const data = { ...peer, suites };
            if (placement === "packed") slot.draft = entry;
            else if (placement === "array") data.entries = [entry];
            else if (placement === "direct") data.entries = entry;
            else data.entries = { [placement === "id" ? local : slot.name + ".json"]: entry };
            const result = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
            assert.equal(result.problems.length, Number(invalid), JSON.stringify(result.problems));
            assert.deepEqual(result.without, invalid ? [slot.name] : []);
            assert.deepEqual(w.file().suites.map((s) => s.name), ["Power rails", slot.name]);
            assert.equal(w.col.suites[0].id, local);
            assert.equal(w.col.suites[0].key, "power-rails");
            assert.equal(w.col.suites[1].key, invalid ? null : "thermal-limits");
        }
    }
});
test("foreign unknown fields stay reported on the correct missing suite", () => {
    for (const reverse of [false, true]) {
        const w = world(C.expect(C.create("Local"), ["Power rails"]));
        const suites = [{ id: w.col.suites[0].id, name: "Thermal limits", source: "thermal.json", order: 1 },
            { id: "peer-power", name: "Power rails", draft: draft("power-rails") }];
        if (reverse) suites.reverse();
        const data = { ...world().file(), suites };
        const input = { ...files.open(Buffer.from(JSON.stringify(data))), file: "peer.json" };
        for (let n = 0; n < 2; n++) {
            const result = w.load([input]);
            assert.deepEqual(result.problems.map((x) => x.file), ["Thermal limits"]);
            assert.match(result.problems[0].message, /source, order/);
            assert.deepEqual(result.without, ["Thermal limits"]);
            assert.deepEqual(w.col.suites.map((s) => s.name), ["Power rails", "Thermal limits"]);
            assert.equal(w.col.suites[0].key, "power-rails");
        }
    }
});
for (const kind of ["manual", "signed", "draft", "backup"]) for (const split of [false, true])
test("a manual continuation retains its owner beside an unrelated foreign suite · " + kind + (split ? " split" : ""), () => {
    const signed = kind === "manual" || kind === "signed";
    for (const together of signed && !split ? [false, true] : [true]) for (const reverse of [false, true])
    for (const earlier of split ? [false, true] : [true]) {
        const power = signedManual("Power rails", "2026-01-01T00:00:00.000Z");
        const w = world(C.attach(C.create("Rack"), new Map(), [["local", power]]));
        w.projects.set("local", power);
        const [local] = w.col.suites;
        const thermal = { id: local.id, name: "Thermal limits" };
        const raw = draft("thermal-limits");
        if (kind === "draft") thermal.draft = raw;
        else if (kind === "manual") thermal.project = M.record(signedManual(thermal.name, "2026-02-01T00:00:00.000Z"));
        else {
            const p = M.project(thermal.name);
            M.apply(p, { type: "import", data: raw });
            if (signed) review(p);
            thermal.project = M.record(p);
        }
        const suites = [thermal];
        const next = structuredClone(power);
        if (together) {
            M.apply(next, { type: "reopen", id: 1 });
            suites.push({ id: "peer-power", name: power.name, project: M.record(next) });
        }
        if (reverse) suites.reverse();
        const peer = (rows, id) => ({ file: id + ".json", ...files.open(Buffer.from(JSON.stringify({
            ...world().file(), id, suites: rows,
        }))) });
        const inputs = split ? suites.map((s) => peer([s], s === thermal ? (earlier ? "A" : "Z") : "B")) : [peer(suites, "A")];
        for (let n = 0; n < 2; n++) {
            const r = w.load(inputs);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(r.without, []);
            assert.ok(r.changes.every((c) => !c.confirmMatch));
            assert.equal(w.col.suites[0].id, local.id);
            assert.deepEqual(w.file().suites.map((s) => s.name), [power.name, thermal.name]);
            assert.deepEqual(w.project(power.name).events, next.events);
            assert.deepEqual(approvedSuites(w), signed ? (together ? [thermal.name] : [power.name, thermal.name]) : []);
        }
    }
});
for (const kind of ["manual", "reopened", "drafted"])
test("an unlisted draft cannot claim a stored suite by its generated ID · " + kind, () => {
    for (const same of [false, true]) for (const backup of [false, true]) {
        const p = kind === "drafted" ? M.project("Power rails") : signedManual("Power rails");
        if (kind === "drafted") {
            M.apply(p, { type: "import", data: draft("power-rails") });
            review(p);
        }
        const w = world(C.attach(C.create("Rack"), new Map(), [["local", p]]));
        w.projects.set("local", p);
        w.col.suites[0].id = "s-1";
        const other = M.project("Thermal limits");
        M.apply(other, { type: "import", data: draft("s-1") });
        const peer = { ...world().file(), id: same ? w.col.id : "peer", suites: [],
            extra: backup ? M.record(other) : draft("s-1") };
        const next = structuredClone(p);
        if (kind === "reopened") {
            M.apply(next, { type: "reopen", id: 1 });
            peer.suites.push({ id: "peer-power", name: p.name, project: M.record(next) });
        }
        for (let i = 0; i < 2; i++) {
            const input = { file: "peer.json", ...files.open(Buffer.from(JSON.stringify(peer))) };
            const r = w.load([input]);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(r.without, []);
            assert.ok(r.changes.every((c) => !c.confirmMatch));
            assert.equal(w.col.suites[0].id, "s-1");
            assert.deepEqual(w.col.suites.map((s) => s.name), [p.name, backup ? other.name : "s-1"]);
            assert.equal(w.col.suites[1].key, "s-1");
            assert.deepEqual(w.project(p.name).events, next.events);
            assert.deepEqual(approvedSuites(w), kind === "reopened" ? [] : [p.name]);
        }
    }
});
for (const loose of ["embedded", "standalone"])
test("a loose manual continuation keeps a foreign draft off the signed suite · " + loose, () => {
    for (const reverse of [false, true]) for (const backup of [false, true]) {
        const p = signedManual("Power rails");
        const w = world(C.attach(C.create("Rack"), new Map(), [["local", p]]));
        w.projects.set("local", p);
        const next = structuredClone(p);
        M.apply(next, { type: "reopen", id: 1 });
        const thermal = { id: w.col.suites[0].id, name: "Thermal limits" };
        const raw = draft("thermal-limits");
        if (backup) {
            const other = M.project(thermal.name);
            M.apply(other, { type: "import", data: raw });
            thermal.project = M.record(other);
        } else thermal.draft = raw;
        const peer = { ...world().file(), suites: [thermal] };
        if (loose === "embedded") peer.extra = M.record(next);
        const inputs = [{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(peer))) }];
        if (loose === "standalone") inputs.push(file(M.record(next), "Power rails.review.json", "backup"));
        if (reverse) inputs.reverse();
        for (let i = 0; i < 2; i++) {
            const r = w.load(inputs);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(r.without, []);
            assert.ok(r.changes.every((c) => !c.confirmMatch));
            assert.deepEqual(w.col.suites.map((s) => s.name), [p.name, thermal.name]);
            assert.deepEqual(w.project(p.name).events, next.events);
            assert.deepEqual(approvedSuites(w), []);
        }
    }
});
test("renamed snapshots of one foreign suite keep one listing after an ID collision", () => {
    for (const reverse of [false, true]) {
        const w = world();
        w.load([file(draft("power-rails"))]);
        const [power] = w.col.suites;
        power.name = "Power rails";
        review(w.project(power.name));
        const source = world().file();
        const old = { ...source, suites: [{ id: power.id, name: "Thermal limits" }] };
        const newer = { ...source, edited: new Date(Date.parse(source.edited) + 1000).toISOString(),
            suites: [{ id: power.id, name: "Thermal limits v2", draft: draft("thermal-limits") }] };
        const inputs = [file(old, "old.json", "collection"), file(newer, "new.json", "collection")];
        if (reverse) inputs.reverse();
        for (let n = 0; n < 2; n++) {
            const r = w.load(inputs);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(r.without, []);
            assert.deepEqual(w.col.suites.map((s) => s.key), ["power-rails", "thermal-limits"]);
            assert.deepEqual(approvedSuites(w), [power.name]);
        }
    }
});
for (const action of ["same", "reopen", "draft", "fork", "invalid"])
test("a returning manual review does not consume an unrelated foreign listing · " + action, () => {
    for (const reverse of [false, true]) for (const unread of [false, true]) {
        const p = signedManual("Power rails");
        const w = world(C.attach(C.create("Local"), new Map(), [["local", p]]));
        w.projects.set("local", p);
        const q = action === "fork" ? forkManual(p) : structuredClone(p);
        if (action === "reopen") M.apply(q, { type: "reopen", id: 1 });
        if (action === "draft") M.apply(q, { type: "import", data: draft("power-rails") });
        const local = w.col.suites[0].id;
        const suites = [{ id: local, name: "Thermal limits" },
            { id: "peer-power", name: p.name, project: M.record(q) }];
        if (action === "invalid") suites[1].project.events.push({ cmd: { type: "unknown" } });
        if (unread) suites[0].source = "thermal.json";
        if (reverse) suites.reverse();
        const data = { ...world().file(), suites };
        const input = { ...files.open(Buffer.from(JSON.stringify(data))), file: "peer.json" };
        for (let n = 0; n < 2; n++) {
            const result = w.load([input]);
            assert.equal(result.problems.length, Number(unread) + Number(action === "fork" || action === "invalid"));
            if (unread) assert.ok(result.problems.some((x) => x.file === "Thermal limits" && /source/.test(x.message)));
            assert.deepEqual(result.without, ["Thermal limits"]);
            assert.deepEqual(w.col.suites.map((s) => s.name), [p.name, "Thermal limits"]);
            assert.equal(w.col.suites[0].id, local);
            assert.deepEqual(w.project(p.name).events, action === "fork" || action === "invalid" ? p.events : q.events);
            assert.deepEqual(approvedSuites(w), action === "reopen" ? [] : [p.name]);
        }
    }
});
test("a missing foreign suite stays visible beside a signed review with its ID", () => {
    const w = world();
    w.load([file(draft("power"))]);
    review(w.project("power"));
    const [saved] = w.file().suites;
    const input = file({ ...world().file(), suites: [{ id: saved.id, name: "Thermal limits" }] },
        "peer.json", "collection");
    for (let n = 0; n < 2; n++) {
        assert.deepEqual(w.load([input]).without, ["Thermal limits"]);
        assert.deepEqual(w.file().suites[0], saved);
        assert.deepEqual(approvedSuites(w), ["power"]);
    }
});
test("a bare suite rename still belongs to the same collection", () => {
    const w = world(C.expect(C.create("Local"), ["Power rails"]));
    const peer = w.file();
    peer.edited = new Date(Date.parse(peer.edited) + 1000).toISOString();
    peer.suites[0].name = "Power supply";
    assert.deepEqual(w.load([file(peer, "newer.json", "collection")]).without, ["Power supply"]);
    assert.equal(w.col.suites[0].id, peer.suites[0].id);
});
for (const depth of [1, 2, 4])
test("a manual copy with a reused suite ID checks before reopening the original · " + depth, () => {
    for (const reverse of [false, true]) for (const label of ["same", "project", "suite"]) {
        const names = ["Power rails", "Power rails" + " (copy)".repeat(depth)];
        if (reverse) names.reverse();
        const [local, other] = names;
        const p = signedManual(local);
        const w = world(C.attach(C.create("Local"), new Map(), [["local", p]]));
        w.projects.set("local", p);
        const q = { ...structuredClone(p), name: label === "suite" ? local : other };
        M.apply(q, { type: "reopen", id: 1 });
        const slot = { id: w.col.suites[0].id, name: label === "same" ? local : other, project: M.record(q) };
        const input = file({ ...world().file(), suites: [slot] }, "peer.json", "collection");
        const planned = C.plan(w.col, w.projects, [input]);
        assert.deepEqual(planned.problems, []);
        assert.equal(planned.changes[0].confirmMatch, local);
        assert.equal(planned.changes[0].priorProject, local);
        assert.equal(planned.changes[0].sourceSuite, label === "same" ? undefined : other);
        assert.deepEqual(approvedSuites(w), [local]);
        assert.equal(C.plan(w.col, w.projects, [manualBackup(q)], 0).changes[0].confirmMatch, undefined);
        w.load([input]);
        assert.deepEqual(approvedSuites(w), []);
        assert.equal(w.load([input]).changes[0].confirmMatch, undefined);
    }
});
for (const kind of ["draft", "dictionary", "backup", "continuation"])
test("a manual suite checks its first foreign draft even when history continues · " + kind, () => {
    for (const signed of [true, false]) for (const foreign of [true, false]) {
        const local = signedManual("Power rails");
        const own = signed ? local : M.replay({ ...M.record(local), events: local.events.slice(0, -1) });
        const w = world(C.attach(C.create("Local"), new Map(), [["local", own]]));
        w.projects.set("local", own);
        w.col = C.expect(w.col, ["Thermal limits"]);
        const id = w.col.suites[0].id;
        const slot = { id, name: "Thermal limits" };
        const data = { ...(foreign ? world().file() : w.file()), suites: [slot] };
        const raw = draft("thermal");
        if (kind === "draft") slot.draft = raw;
        else if (kind === "dictionary") data.drafts = { [id]: raw };
        else {
            const peer = kind === "continuation" ? structuredClone(own) : M.project(slot.name);
            M.apply(peer, { type: "import", data: raw });
            slot.project = M.record(peer);
        }
        const input = { ...files.open(Buffer.from(JSON.stringify(data))), file: "peer.json" };
        const result = w.load([input]);
        assert.deepEqual(result.problems, []);
        assert.equal(result.changes[0].confirmMatch, foreign ? "Power rails" : undefined);
        if (foreign) assert.equal(result.changes[0].sourceSuite, slot.name);
        assert.equal(w.col.suites[0].key, "thermal");
        assert.equal(w.project("Power rails").tests.length, 1 + raw.tests.length);
        assert.deepEqual(approvedSuites(w), signed ? ["Power rails"] : []);
        const again = w.load([input]);
        assert.deepEqual(again.problems, []);
        assert.equal(again.changes[0].confirmMatch, undefined);
    }
});
for (const kind of ["signed", "manual", "draft", "dictionary"])
test("foreign suite IDs require confirmation before filling a different label · " + kind, () => {
    for (const reverse of [false, true]) for (const pair of [false, true]) {
        const expected = ["Power rails", "Thermal limits"];
        const w = world(C.expect(C.create("Rack"), expected));
        const suites = w.col.suites.map((slot, i) => {
            slot.id = "s-" + i;
            return { id: slot.id, name: expected[1 - i] };
        });
        if (!pair) suites.pop();
        if (reverse) suites.reverse();
        const data = { ...world().file(), suites, drafts: {} };
        for (const slot of suites) {
            const raw = draft(slot.name.toLowerCase().replace(" ", "-"));
            if (kind === "dictionary") data.drafts[slot.id] = raw;
            if (kind === "draft") slot.draft = raw;
            if (kind === "manual") slot.project = M.record(signedManual(slot.name));
            if (kind === "signed") {
                const project = M.project(slot.name);
                M.apply(project, { type: "import", data: raw });
                review(project);
                slot.project = M.record(project);
            }
        }
        const input = { ...files.open(Buffer.from(JSON.stringify(data))), file: "other.json" };
        const result = w.load([input]);
        assert.deepEqual(result.problems, []);
        assert.equal(result.changes.length, suites.length);
        for (const change of result.changes) {
            assert.equal(change.confirmMatch, expected[change.suite]);
            assert.equal(change.sourceSuite, expected[1 - change.suite]);
        }
        if (kind === "signed" || kind === "manual")
            assert.deepEqual(approvedSuites(w).sort(), expected.slice(0, suites.length));
        const again = w.load([input]);
        assert.deepEqual(again.problems, []);
        assert.ok(again.changes.every((change) => !change.confirmMatch));
    }
});
for (const evidence of [false, true])
test("a confirmed foreign manual placement survives retries with overlapping timestamps · evidence " + evidence, () => {
    for (const pair of [false, true]) for (const overlap of [0, 1, 3]) for (const renamed of [false, true, "spaces"]) {
        const labels = ["Power rails", "Thermal limits"];
        const w = world(C.expect(C.create("Rack"), labels));
        const suites = w.col.suites.map((slot, i) => {
            slot.id = "s-" + i;
            const name = labels[1 - i], project = M.record(signedManual(renamed === true ? "Meter " + i : name));
            if (renamed === "spaces") project.name = " " + name + " ";
            project.events.forEach((e, j) => {
                e.at = new Date(Date.UTC(2025, 1, 1, 1, 1, j + (j < overlap ? 0 : i * 5))).toISOString();
            });
            return { id: slot.id, name, project };
        });
        if (!pair) suites.pop();
        const data = { ...world().file(), suites };
        const input = () => ({ ...files.open(Buffer.from(JSON.stringify(data))), file: "peer.json" });
        const planned = C.plan(w.col, w.projects, [input()]);
        assert.deepEqual(planned.changes.map((c) => c.confirmMatch), labels.slice(0, suites.length));
        assert.ok(w.col.suites.every((s) => !s.manualSource));
        assert.deepEqual(w.load([input()]).problems, []);
        w.col = JSON.parse(JSON.stringify(w.col));
        const saved = w.file(), again = w.load([input()]);
        assert.deepEqual(again.problems, []);
        assert.ok(again.changes.every((c) => c.action === "unchanged" && !c.confirmMatch));
        assert.deepEqual(w.file(), saved);
        const restored = world();
        const savedInput = { ...files.open(Buffer.from(JSON.stringify(saved)), M.readable), file: "saved.json" };
        assert.deepEqual(restored.load([savedInput]).problems, []);
        assert.ok(restored.col.suites.every((s) => !s.manualSource));
        const replay = restored.load([input()]);
        assert.deepEqual(replay.problems, []);
        assert.deepEqual(approvedSuites(restored), labels.slice(0, suites.length));
        assert.deepEqual(restored.col.suites.map((s) => s.name), labels);
        const older = input();
        const revised = M.replay(suites[0].project);
        if (evidence) {
            M.apply(revised, { type: "evidence", id: 1, actor: "Jay", kind: "Finding", text: "Check this" });
            suites[0].project = M.record(revised);
            const separate = world();
            assert.deepEqual(separate.load([savedInput]).problems, []);
            assert.deepEqual(separate.load([input()]).problems, []);
            assert.deepEqual(separate.project(labels[0]).events, revised.events);
            assert.deepEqual(approvedSuites(separate), labels.slice(0, suites.length));
            assert.deepEqual(separate.col.suites.map((s) => s.name), labels);
        }
        M.apply(revised, { type: "reopen", id: 1 });
        suites[0].project = M.record(revised);
        for (const target of [w, restored]) {
            assert.deepEqual(target.load([input()]).problems, []);
            assert.deepEqual(target.project(labels[0]).events, revised.events);
            assert.deepEqual(approvedSuites(target), pair ? [labels[1]] : []);
            assert.deepEqual(target.load([older]).problems, []);
            assert.deepEqual(target.col.suites.map((s) => s.name), labels);
            assert.deepEqual(approvedSuites(target), pair ? [labels[1]] : []);
        }
    }
});
test("a first sign-off after restore follows the accepted foreign manual history", () => {
    const labels = ["Power rails", "Thermal limits"], w = world(C.expect(C.create("Rack"), labels));
    const signed = signedManual("Thermal limits");
    const row = { id: w.col.suites[0].id, name: signed.name,
        project: { ...M.record(signed), events: signed.events.slice(0, -1) } };
    const incoming = { ...world().file(), suites: [row] };
    const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data))), file: "peer.json" });
    assert.equal(w.load([input(incoming)]).changes[0].confirmMatch, labels[0]);
    const restored = world();
    assert.deepEqual(restored.load([input(w.file())]).problems, []);
    row.project = M.record(signed);
    assert.deepEqual(restored.load([input(incoming)]).problems, []);
    assert.deepEqual(approvedSuites(restored), [labels[0]]);
    assert.equal(restored.project(labels[1]), undefined);
});
for (const action of ["finding", "withdraw", "fork"])
test("a restored foreign manual placement stays with its history · " + action, () => {
    for (const sibling of ["none", "empty", "inline", "keyed", "backup"]) for (const reverse of [true, false]) {
        const labels = ["Power rails", "Thermal limits"], w = world(C.expect(C.create("Rack"), labels));
        const signed = signedManual(labels[1]), id = w.col.suites[0].id;
        const row = { id, name: labels[1], project: M.record(signed) };
        if (action === "fork") row.project = { ...row.project, events: signed.events.slice(0, -1) };
        const incoming = { ...world().file(), suites: [row] };
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "peer.json" });
        assert.equal(w.load([input(incoming)]).changes[0].confirmMatch, labels[0]);
        const restored = world();
        assert.deepEqual(restored.load([input(w.file())]).problems, []);
        assert.ok(!restored.col.suites[0].manualSource);
        const p = action === "fork" ? restored.project(labels[0]) : signed;
        M.apply(p, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text: "Recheck" });
        if (action === "withdraw") M.apply(p, { type: "reopen", id: 1 });
        row.project = M.record(signed);
        if (sibling !== "none") {
            const other = { id: "other", name: labels[0] };
            if (sibling === "inline") other.draft = draft("psu");
            if (sibling === "keyed") incoming.entries = { other: draft("psu") };
            if (sibling === "backup") {
                const project = M.project("psu");
                M.apply(project, { type: "import", data: draft("psu") });
                other.project = M.record(project);
            }
            incoming.suites.push(other);
            if (reverse) incoming.suites.reverse();
        }
        for (let i = 0; i < 2; i++) {
            const result = restored.load([input(incoming)]);
            if (action === "fork") {
                assert.equal(result.problems.length, 1);
                assert.match(result.problems[0].message, /Both copies of “Power rails” contain review work/);
            } else assert.deepEqual(result.problems, []);
            assert.deepEqual(restored.project(labels[0]).events, p.events);
            assert.equal(restored.project(labels[1]), undefined);
            const listed = restored.col.suites.map((s) => ({ ...s, project: restored.projects.get(s.project) }));
            const tests = C.sheets(restored.col, listed).find((s) => s.name === "Tests").rows;
            const owner = sibling === "none" ? labels[0] : labels[0] + " [" + id + "]";
            assert.deepEqual(tests.filter((r) => r.includes("Mel")).map((r) => r[0]), action === "finding" ? [owner] : []);
            assert.equal(listed.length, sibling === "none" ? 2 : 3);
            if (["inline", "keyed", "backup"].includes(sibling)) assert.equal(listed[2].key, "psu");
        }
    }
});
for (const rename of ["shifted", "swapped", "removed"])
test("a returning separate copy keeps its manual histories when labels are " + rename, () => {
    for (const reverse of [true, false]) for (const update of [false, true]) for (const keyed of [true, false]) {
        const w = world(), labels = ["Rail 1", "Rail 2"];
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "copy.json" });
        const suites = labels.map((name, i) => ({
            name, id: "u" + i, project: M.record(signedManual(name, "2025-01-01T00:00:0" + i + ".000Z")),
        }));
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        const copy = { ...w.file(), id: "copy" }, expected = suites.map((s) => s.project.events);
        if (rename === "removed") copy.suites.pop();
        for (const [i, row] of copy.suites.entries()) {
            row.name = i ? (rename === "shifted" ? "Rail 3" : "Rail 1") : "Rail 2";
            if (update) {
                const p = M.replay(row.project);
                M.apply(p, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: labels[i] });
                row.project = M.record(p);
                expected[i] = p.events;
            }
            if (keyed) {
                (copy.entries ??= {})[row.id] = row.project;
                delete row.project;
            }
        }
        if (reverse) copy.suites.reverse();
        for (let i = 0; i < 2; i++) {
            const result = w.load([input(copy)]);
            assert.deepEqual(result.problems, []);
            assert.deepEqual(w.col.suites.map((s) => s.id), ["u0", "u1"]);
            assert.deepEqual(labels.map((name) => w.project(name).events), expected);
            assert.deepEqual(approvedSuites(w), labels);
        }
    }
});
for (const rename of ["shifted", "swapped", "removed"])
test("a returning separate copy keeps shared template histories when labels are " + rename, () => {
    for (const reverse of [true, false]) for (const update of [false, true]) for (const keyed of [true, false])
    for (const state of ["first", "second", "fork", "both", "neither"]) {
        const w = world(), labels = ["Board A", "Board B"], signed = signedManual("Template");
        const base = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "copy.json" });
        const suites = labels.map((name, i) => {
            const p = structuredClone(state === "neither" || state === (i ? "first" : "second") ? base : signed);
            if (state === "fork") M.apply(p, { type: "evidence", kind: "Finding", id: 1, actor: "Pat", text: name });
            return { name, id: "u" + i, project: M.record(p) };
        });
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        const copy = { ...w.file(), id: "copy" }, expected = suites.map((s) => s.project.events);
        const approvals = approvedSuites(w);
        if (rename === "removed") copy.suites.pop();
        const tied = state === "both" || state === "neither";
        for (const [i, row] of copy.suites.entries()) {
            row.name = i ? (rename === "shifted" ? "Board C" : "Board A") : "Board B";
            if (update) {
                const p = M.replay(row.project);
                M.apply(p, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: labels[i] });
                row.project = M.record(p);
                // Identical histories and complete label matches are
                // indistinguishable from a peer reusing ordinal IDs.
                expected[tied && rename !== "shifted" ? 1 - i : i] = p.events;
            }
            if (keyed) {
                (copy.entries ??= {})[row.id] = row.project;
                delete row.project;
            }
        }
        if (reverse) copy.suites.reverse();
        for (let i = 0; i < 2; i++) {
            const result = w.load([input(copy)]);
            const context = JSON.stringify({ reverse, update, keyed, state, i });
            assert.deepEqual(result.problems, [], context);
            if (tied && update && !i) {
                assert.equal(result.changes.length, copy.suites.length);
                for (const c of result.changes) {
                    assert.equal(c.confirmMatch, c.name, context);
                    assert.ok(copy.suites.some((s) => s.name === c.sourceSuite), context);
                }
            }
            assert.deepEqual(w.col.suites.map((s) => s.id), ["u0", "u1"], context);
            assert.deepEqual(labels.map((name) => w.project(name).events), expected, context);
            assert.deepEqual(approvedSuites(w), approvals, context);
        }
    }
});
for (const local of ["finding", "approval"])
test("a local decision on another board cannot suppress a shared history check · " + local, () => {
    for (const sibling of ["removed", "template", "unrelated"]) for (const reverse of [true, false])
    for (const keyed of [true, false]) {
        const w = world(), signed = signedManual("Template");
        const base = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "copy.json" });
        const suites = ["Board A", "Board B"].map((name, i) => ({ id: "u" + i, name, project: M.record(base) }));
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        const copy = { ...w.file(), id: "copy" };
        const b = w.project("Board B");
        if (local === "approval") review(b, 1, "Lee");
        else M.apply(b, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text: "Local only" });
        const saved = w.file();
        copy.suites[0].project = M.record(signed);
        copy.suites[0].name = "Board B";
        if (sibling === "removed") copy.suites.pop();
        else {
            copy.suites[1].name = "Board C";
            if (sibling === "unrelated") {
                const c = M.project("Board C");
                M.apply(c, { type: "add", names: ["Sensor"], group: "Own" });
                copy.suites[1].project = M.record(c);
            }
        }
        if (keyed) for (const row of copy.suites) {
            (copy.entries ??= {})[row.id] = row.project;
            delete row.project;
        }
        if (reverse) copy.suites.reverse();
        const plan = C.plan(w.col, w.projects, [input(copy)]);
        assert.deepEqual(plan.problems, []);
        assert.deepEqual(plan.changes.filter((c) => c.confirmMatch).map((c) => [c.sourceSuite, c.confirmMatch]),
            [["Board B", "Board A"]]);
        assert.deepEqual(w.file(), saved);
        for (let i = 0; i < 2; i++) {
            const result = w.load([input(copy)]);
            assert.deepEqual(result.problems, []);
            assert.deepEqual(w.project("Board A").events, signed.events);
            assert.deepEqual(w.project("Board B").events, saved.suites[1].project.events);
            assert.deepEqual(approvedSuites(w), ["Board A"]);
        }
    }
});
for (const action of ["sign", "withdraw", "fork", "older", "same"])
test("independent boards attached from the same manual template keep separate reviews · " + action, () => {
    for (const renamed of ["neither", "local", "peer", "both"])
    for (const foreign of [false, true]) for (const extra of [false, true]) for (const newer of [false, true])
    for (const reverse of [false, true]) for (const keyed of [false, true]) {
        const w = world(), signed = signedManual("Template (copy)");
        const base = action === "withdraw" ? signed : M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const d = structuredClone(base), c = structuredClone(["same", "older"].includes(action) ? base : signed);
        if (renamed === "local" || renamed === "both") d.name = "Board D";
        if (renamed === "peer" || renamed === "both") c.name = "Board C";
        if (action === "withdraw") M.apply(c, { type: "reopen", id: 1 });
        if (action === "fork" || action === "older")
            M.apply(d, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Board D only" });
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "peer.json" });
        const common = extra ? [{ id: "a", name: "Board A", project: M.record(base) }] : [];
        const suites = [...common, { id: "d", name: "Board D", project: M.record(d) }];
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        const saved = w.file();
        const data = { ...saved, id: foreign ? "peer" : saved.id,
            edited: new Date(Date.parse(saved.edited) + (newer ? 60000 : -60000)).toISOString(),
            suites: [...common, { id: "c", name: "Board C", project: M.record(c) }] };
        if (keyed) for (const row of data.suites) {
            (data.entries ??= {})[row.id] = row.project;
            delete row.project;
        }
        if (reverse) data.suites.reverse();
        const check = (target, r) => {
            assert.deepEqual(r.problems, []);
            assert.deepEqual(target.col.suites.map((s) => s.id), extra ? ["a", "d", "c"] : ["d", "c"]);
            assert.deepEqual(target.project("Board D").events, d.events);
            assert.deepEqual(target.project("Board C").events, c.events);
            assert.deepEqual(approvedSuites(target), action === "withdraw" ? (extra ? ["Board A", "Board D"] : ["Board D"]) :
                c.tests[0].review ? ["Board C"] : []);
        };
        check(w, w.load([input(data)]));
        check(w, w.load([input(data)]));
        const restored = world();
        check(restored, restored.load([input(w.file())]));
    }
});
for (const mode of ["drafted sibling", "empty sibling", "local draft", "peer draft", "both drafts"])
test("a foreign ID collision or first draft cannot absorb a separate manual board · " + mode, () => {
    const collision = mode.endsWith("sibling");
    for (const foreign of collision ? [true] : [true, false]) for (const keyed of [false, true])
    for (const state of ["same", "sign", "fork", "older"]) {
        const w = world(), c = signedManual("Template (copy)");
        const d = M.replay({ ...M.record(c), events: c.events.slice(0, -1) });
        const incoming = state === "same" || state === "older" ? structuredClone(d) : c;
        if (state === "fork" || state === "older")
            M.apply(d, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Board D only" });
        if (mode === "local draft" || mode === "both drafts") M.apply(d, { type: "import", data: draft("board-d") });
        if (mode === "peer draft" || mode === "both drafts") M.apply(incoming, { type: "import", data: draft("board-c") });
        const sibling = { id: "c", name: "Supply" };
        if (mode === "drafted sibling") sibling.draft = draft("psu");
        const local = { id: "d", name: "Board D", project: M.record(d) };
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "peer.json" });
        assert.deepEqual(w.load([input({ ...w.file(), suites: collision ? [sibling, local] : [local] })]).problems, []);
        const saved = w.file(), row = { id: "c", name: "Board C" };
        const data = { ...saved, id: foreign ? "peer" : saved.id, suites: [row] };
        if (keyed) data.entries = { c: M.record(incoming) };
        else row.project = M.record(incoming);
        const check = (target, result) => {
            assert.deepEqual(result.problems, []);
            assert.deepEqual(target.file().suites.slice(0, -1), saved.suites);
            assert.equal(target.col.suites.at(-1).name, "Board C");
            assert.deepEqual(target.project("Board C").events, incoming.events);
            assert.deepEqual(approvedSuites(target), incoming.tests[0].review ? ["Board C"] : []);
        };
        check(w, w.load([input(data)]));
        const id = w.col.suites.at(-1).id;
        check(w, w.load([input(data)]));
        assert.equal(w.col.suites.at(-1).id, id);
        const restored = world();
        check(restored, restored.load([input(w.file())]));
    }
});
for (const mode of ["expected", "collision", "unchanged", "unsigned"])
test("a renamed manual review remembers the original peer listing · " + mode, () => {
    for (const foreign of mode === "collision" ? [true] : [true, false])
    for (const rename of ["local", "peer"]) for (const keyed of [true, false])
    for (const action of mode === "unsigned" ? ["same", "sign"] : ["same", "withdraw", "fork"]) {
        const w = world(), signed = signedManual("Template");
        const q = mode === "unsigned" ? M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) }) : signed;
        const local = mode === "collision" ? { id: "c", name: "Supply", draft: draft("psu") } :
            { id: "d", name: "Board C" };
        if (mode === "unchanged" || mode === "unsigned") local.project = M.record(q);
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "peer.json" });
        assert.deepEqual(w.load([input({ ...w.file(), suites: [local] })]).problems, []);
        const peer = (name) => {
            const row = { id: "c", name };
            const data = { ...w.file(), id: foreign ? "peer" : w.col.id, suites: [row] };
            if (keyed) data.entries = { c: M.record(q) };
            else row.project = M.record(q);
            return input(data);
        };
        const first = w.load([peer("Board C")]);
        assert.deepEqual(first.problems, []);
        if (mode === "expected") assert.equal(first.changes[0].confirmMatch, "Board C");
        if (local.project) assert.equal(first.changes[0].action, "unchanged");
        const held = w.col.suites.at(-1), id = held.id;
        assert.notEqual(id, "c");
        if (rename === "local") held.name = "Bench C";
        const source = rename === "peer" ? "Bench C" : "Board C";
        w.col = JSON.parse(JSON.stringify(w.col));
        assert.ok(!w.file().suites.at(-1).manualOrigins);
        if (action === "fork") M.apply(w.project(held.name),
            { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Local only" });
        if (action === "sign") review(q);
        else if (action !== "same") M.apply(q, { type: "reopen", id: 1 });
        const before = w.file();
        const proposal = C.plan(w.col, w.projects, [peer(source)]);
        assert.deepEqual(w.file(), before);
        const updated = action === "withdraw" || action === "sign";
        if (updated) {
            assert.equal(proposal.changes[0].confirmMatch, held.name);
            assert.equal(proposal.changes[0].sourceSuite, source);
        }
        for (let n = 0; n < 2; n++) {
            const r = w.load([peer(source)]);
            const context = JSON.stringify({ mode, foreign, rename, keyed, action, n, problems: r.problems });
            assert.equal(r.problems.length, Number(action === "fork"), context);
            if (action === "fork") assert.match(r.problems[0].message, /Both copies.*review work/);
            else assert.equal(r.changes[0].action, updated && !n ? "updated" : "unchanged");
            assert.deepEqual(w.col.suites.map((s) => s.id), mode === "collision" ? ["c", id] : [id]);
            const approved = mode === "unsigned" ? action === "sign" : action !== "withdraw";
            assert.deepEqual(approvedSuites(w), approved ? [held.name] : []);
            if (!updated) assert.deepEqual(w.file(), before);
        }
    }
});
for (const mode of ["unsigned", "signed", "finding", "draft", "rename"])
test("a remembered peer listing survives a local ID collision · " + mode, () => {
    for (const keyed of [false, true]) for (const replay of [false, true]) {
        const w = world(), q = signedManual("Template");
        const base = M.replay({ ...M.record(q), events: q.events.slice(0, -1) });
        if (mode === "finding")
            M.apply(base, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Local only" });
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "peer.json" });
        const a = { id: "c", name: "Board A", project: M.record(mode === "signed" ? q : base) };
        const slot = { id: "d", name: "Board C" };
        const local = mode === "draft" ? [{ id: "c", name: "Supply", draft: draft("psu") }] :
            mode === "rename" ? [slot] : [a, slot];
        assert.deepEqual(w.load([input({ ...w.file(), suites: local })]).problems, []);
        const original = w.file().suites[0];
        const peer = (first = false) => {
            const row = { id: "c", name: mode === "draft" && !first ? "Supply" : "Board C" };
            const data = { ...w.file(), suites: [row] };
            if (mode !== "rename") data.id = "peer";
            else if (!first) data.edited = new Date(Date.parse(data.edited) + 1000).toISOString();
            if (keyed) data.entries = { c: M.record(q) };
            else row.project = M.record(q);
            if (first && mode === "signed") data.suites.push({ ...a, id: "a" });
            return input(data);
        };
        assert.deepEqual(w.load([peer(true)]).problems, []);
        const held = w.col.suites.at(-1);
        assert.equal(held.name, "Board C");
        if (mode !== "draft") held.name = "Bench C";
        w.col = structuredClone(w.col);
        if (replay && mode !== "rename") {
            const repeat = w.load([peer()]);
            assert.deepEqual(repeat.problems, []);
            assert.deepEqual(actions(repeat), [held.name + " unchanged"]);
        }
        M.apply(q, { type: "reopen", id: 1 });
        const r = w.load([peer()]);
        assert.deepEqual(r.problems, []);
        assert.equal(r.changes[0].confirmMatch, held.name);
        const owner = w.col.suites.at(-1);
        assert.equal(owner.id, held.id);
        assert.equal(owner.manualOrigins[0].destination, owner.name);
        assert.equal(owner.name, mode === "rename" ? "Board C" : held.name);
        assert.deepEqual(w.project(owner.name).events, q.events);
        if (mode !== "rename") assert.deepEqual(w.file().suites[0], original);
        assert.deepEqual(approvedSuites(w), mode === "signed" ? ["Board A"] : []);
    }
});
for (const form of ["empty", "template", "signed"])
test("a second peer board cannot take the remembered destination ID · " + form, () => {
    for (const reverse of [true, false]) for (const keyed of [true, false])
    for (const local of [true, false]) for (const collision of ["none", "draft", "signed"]) {
        const w = world(), q = signedManual("Template");
        const signed = structuredClone(M.record(q));
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "peer.json" });
        const rows = [{ id: "d", name: "Board C" }];
        if (collision === "draft") rows.unshift({ id: "c", name: "Supply", draft: draft("psu") });
        if (collision === "signed") rows.unshift({ id: "c", name: "Board A", project: signed });
        assert.deepEqual(w.load([input({ ...w.file(), suites: rows })]).problems, []);
        const peer = (first = false) => {
            const suites = [{ id: "c", name: first || local ? "Board C" : "Bench C", project: M.record(q) }];
            if (first && collision === "signed") suites.push({ id: "a", name: "Board A", project: signed });
            if (!first) {
                const extra = { id: "d", name: "Board E" };
                if (form === "signed") extra.project = signed;
                if (form === "template") extra.project = { ...signed, events: signed.events.slice(0, -1) };
                suites.push(extra);
            }
            if (reverse) suites.reverse();
            const data = { ...w.file(), id: "peer", suites };
            if (keyed) for (const s of suites) if (s.project) {
                (data.entries ??= {})[s.id] = s.project;
                delete s.project;
            }
            return input(data);
        };
        assert.deepEqual(w.load([peer(true)]).problems, []);
        const owner = w.col.suites.at(-1);
        if (local) owner.name = "Bench C";
        const before = w.file().suites;
        for (const step of ["same", "withdraw", "repeat"]) {
            if (step === "withdraw") M.apply(q, { type: "reopen", id: 1 });
            const r = w.load([peer()]);
            const context = JSON.stringify({ form, reverse, keyed, local, collision, step, changes: actions(r) });
            assert.deepEqual(r.problems, [], context);
            assert.deepEqual(w.col.suites.map((s) => s.name), [...before.map((s) => s.name), "Board E"], context);
            if (collision !== "none") assert.deepEqual(w.file().suites[0], before[0], context);
            if (step === "withdraw") assert.equal(r.changes.find((c) => c.action === "updated")?.confirmMatch, owner.name, context);
            assert.deepEqual(w.project(owner.name).events, q.events, context);
            const expected = collision === "signed" ? ["Board A"] : [];
            if (step === "same") expected.push(owner.name);
            if (form === "signed") expected.push("Board E");
            assert.deepEqual(approvedSuites(w), expected, context);
            w.col = structuredClone(w.col);
        }
    }
});
test("a peer ID swap keeps both manual boards after both destinations are renamed", () => {
    for (const reverse of [true, false]) for (const keyed of [true, false]) for (const empty of [true, false]) {
        const w = world(), c = signedManual("Template"), d = structuredClone(c);
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "peer.json" });
        const local = [{ id: "d", name: "Board C" }, { id: "c", name: "Board D" }];
        if (!empty) for (const row of local) row.project = M.record(c);
        assert.deepEqual(w.load([input({ ...w.file(), suites: local })]).problems, []);
        const peer = () => {
            const suites = [{ id: "c", name: "Board C", project: M.record(c) },
                { id: "d", name: "Board D", project: M.record(d) }];
            if (reverse) suites.reverse();
            const data = { ...w.file(), id: "peer", suites };
            if (keyed) for (const row of suites) {
                (data.entries ??= {})[row.id] = row.project;
                delete row.project;
            }
            return input(data);
        };
        const initial = w.load([peer()]);
        assert.deepEqual(initial.problems, []);
        // Empty slots have no prior association. The user must
        // confirm the foreign ID against the proposed local name.
        if (empty) for (const change of initial.changes) {
            assert.equal(change.confirmMatch, local[change.suite].name);
            assert.equal(change.sourceSuite, local[1 - change.suite].name);
        }
        for (const s of w.col.suites) s.name = s.name.replace("Board", "Bench");
        M.apply(c, { type: "reopen", id: 1 });
        for (const first of [true, false]) {
            const r = w.load([peer()]);
            assert.deepEqual(r.problems, []);
            if (first) assert.equal(r.changes.find((x) => x.action === "updated").confirmMatch,
                empty ? "Bench D" : "Bench C");
            assert.deepEqual(w.col.suites.map((s) => s.id), ["d", "c"]);
            assert.deepEqual(approvedSuites(w), [empty ? "Bench C" : "Bench D"]);
        }
    }
});
test("a returning fork keeps its destination beside a new draft reusing the local ID", () => {
    for (const keyed of [true, false]) for (const reverse of [true, false]) {
        const w = world(), q = signedManual("Template");
        const peer = (extra) => {
            const row = { id: "c", name: "Board C" };
            const data = { ...w.file(), id: "peer", suites: [row] };
            if (keyed) data.entries = { c: M.record(q) };
            else row.project = M.record(q);
            if (extra) data.suites.push({ id: "d", name: "Power Supply", draft: draft("psu") });
            if (reverse) data.suites.reverse();
            return { ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "peer.json" };
        };
        w.load([file({ ...w.file(), suites: [{ id: "d", name: "Board C" }] }, "base.json", "collection")]);
        assert.deepEqual(w.load([peer(false)]).problems, []);
        w.col.suites[0].name = "Bench C";
        M.apply(w.project("Bench C"), { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Local" });
        M.apply(q, { type: "reopen", id: 1 });
        const before = w.file().suites[0];
        for (const action of ["new", "unchanged"]) {
            const r = w.load([peer(true)]);
            assert.equal(r.problems.length, 1);
            assert.match(r.problems[0].message, /Both copies.*review work/);
            assert.deepEqual(actions(r), ["Power Supply " + action]);
            assert.deepEqual(w.file().suites[0], before);
            assert.deepEqual(approvedSuites(w), ["Bench C"]);
            assert.equal(w.col.suites[1].key, "psu");
        }
    }
});
for (const order of ["before", "between"]) for (const action of ["same", "sign", "withdraw", "finding", "fork"])
test("a suite-labelled project backup " + order + " peer exports preserves the manual match · " + action, () => {
    for (const id of ["c", "d"])
    for (const local of [true, false]) for (const keyed of [true, false]) for (const target of [null, 0]) {
        const w = world(), signed = signedManual("Template");
        const q = action === "sign" ? M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) }) : signed;
        const peer = (name) => {
            const row = { id, name };
            const data = { ...w.file(), id: "peer", suites: [row] };
            if (keyed) data.entries = { [id]: M.record(q) };
            else row.project = M.record(q);
            return { ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "peer.json" };
        };
        w.load([file({ ...w.file(), suites: [{ id: "d", name: "Board C" }] }, "base.json", "collection")]);
        if (order === "between") {
            const first = w.load([peer("Board C")]);
            assert.deepEqual(actions(first), ["Board C new"]);
            assert.equal(first.changes[0].confirmMatch, id === "d" && !keyed ? undefined : "Board C");
        }
        const finding = (p, text) => M.apply(p, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text });
        finding(q, "From the peer");
        const backup = file(M.record({ ...q, name: "Board C" }), "Board C.project.json", "backup");
        assert.equal(w.load([backup], target).changes[0].action, order === "before" ? "new" : "updated");
        if (order === "before") assert.deepEqual(actions(w.load([peer("Board C")])), ["Board C unchanged"]);
        if (local) w.col.suites[0].name = "Bench C";
        const destination = w.col.suites[0].name;
        w.col = JSON.parse(JSON.stringify(w.col));
        if (action === "fork") finding(w.project(destination), "Local only");
        if (action === "finding") finding(q, "Later finding");
        if (action === "sign") review(q);
        if (action === "withdraw" || action === "fork") M.apply(q, { type: "reopen", id: 1 });
        const r = w.load([peer(local ? "Board C" : "Bench C")]);
        assert.deepEqual(w.col.suites.map((s) => s.id), ["d"]);
        if (action === "fork") assert.match(r.problems[0].message, /Both copies.*review work/);
        else {
            assert.deepEqual(r.problems, []);
            if (action !== "same") assert.equal(r.changes[0].confirmMatch, destination);
            assert.deepEqual(w.project(destination).events, q.events);
        }
        assert.deepEqual(approvedSuites(w), action === "withdraw" ? [] : [destination]);
    }
});
for (const path of ["batch", "reverse", "relay", "same collection"]) for (const action of ["sign", "withdraw", "finding", "fork"])
test("a returning manual review survives a change of project name · " + path + " · " + action, () => {
    for (const keyed of [false, true]) for (const same of [true, false]) for (const renameLocal of [true, false]) {
        const w = world(), peer = world(), signed = signedManual("Template");
        const q = action === "sign" ? M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) }) : signed;
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "peer.json" });
        const seed = (target, id, filled) => {
            const row = { id, name: "Board C" };
            if (filled) row.project = M.record(q);
            assert.deepEqual(target.load([input({ ...target.file(), suites: [row] })]).problems, []);
        };
        const shared = path === "same collection";
        if (shared && !same) continue;
        if (shared) peer.col.id = w.col.id;
        seed(w, same ? "c" : "d", path === "relay" || shared);
        seed(peer, "c", true);
        const incoming = () => {
            const data = peer.file();
            if (keyed) {
                data.entries = { c: data.suites[0].project };
                delete data.suites[0].project;
            }
            return input(data);
        };
        const backup = () => file(M.record({ ...peer.project("Board C"), name: "Board C" }), "Board C.project.json", "backup");
        const finding = (p, text) => M.apply(p, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text });
        const work = (p) => {
            if (action === "sign") review(p);
            else if (action === "finding") finding(p, "Peer update");
            else M.apply(p, { type: "reopen", id: 1 });
        };
        if (path === "relay" || shared) {
            assert.deepEqual(actions(w.load([incoming()])), ["Board C unchanged"]);
            const relay = world();
            seed(relay, "r", false);
            assert.deepEqual(relay.load([backup()], 0).problems, []);
            work(relay.project("Board C"));
            assert.deepEqual(actions(peer.load([input(relay.file())])), ["Board C updated"]);
        } else {
            const older = incoming();
            finding(peer.project("Board C"), "In the newer backup");
            const pair = [older, backup()];
            const r = w.load(path === "reverse" ? pair.reverse() : pair);
            assert.deepEqual(actions(r), ["Board C new"]);
            assert.equal(r.problems.length, 1);
            assert.match(r.problems[0].message, /predates/);
            assert.deepEqual(w.project("Board C").events, peer.project("Board C").events);
            work(peer.project("Board C"));
        }
        if (action === "fork") finding(w.project("Board C"), "Local change");
        (renameLocal ? w : peer).col.suites[0].name = "Bench C";
        const destination = w.col.suites[0].name, before = w.file();
        w.col = structuredClone(w.col);
        const plan = C.plan(w.col, w.projects, [incoming()]);
        assert.deepEqual(w.file(), before);
        if (action !== "fork" && !shared) assert.equal(plan.changes[0].confirmMatch, destination);
        for (const step of ["updated", "unchanged"]) {
            const r = w.load([incoming()]);
            assert.deepEqual(w.col.suites.map((s) => s.name), [destination]);
            if (action === "fork") {
                assert.match(r.problems[0].message, /Both copies.*review work/);
                assert.deepEqual(w.file(), before);
            } else {
                assert.deepEqual(r.problems, []);
                assert.deepEqual(actions(r), [destination + " " + step]);
                assert.deepEqual(w.project(destination).events, peer.project(peer.col.suites[0].name).events);
            }
            assert.deepEqual(approvedSuites(w), action === "withdraw" ? [] : [destination]);
        }
    }
});
test("a local rename before the first collection exchange keeps an explicitly keyed project backup", () => {
    for (const keyed of [true, false]) for (const foreign of [true, false]) {
        const w = world(), q = signedManual("Template");
        w.load([file({ ...w.file(), suites: [{ id: "d", name: "Board C" }] }, "base.json", "collection")]);
        const backup = file(M.record({ ...q, name: "Board C" }), "Board C.project.json", "backup");
        assert.deepEqual(w.load([backup], 0).problems, []);
        w.col.suites[0].name = "Bench C";
        M.apply(q, { type: "reopen", id: 1 });
        const row = { id: "d", name: "Board C" };
        const data = { ...w.file(), id: foreign ? "peer" : w.col.id, suites: [row] };
        if (keyed) data.entries = { d: M.record(q) };
        else row.project = M.record(q);
        const incoming = { ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "incoming.json" };
        const result = C.plan(w.col, w.projects, [incoming]);
        assert.deepEqual(result.problems, []);
        assert.deepEqual(actions(result), ["Bench C updated"]);
        if (foreign) assert.equal(result.changes[0].confirmMatch, "Bench C");
        assert.deepEqual(approvedSuites(w), ["Bench C"]);
        w.load([incoming]);
        assert.deepEqual(approvedSuites(w), []);
        assert.deepEqual(actions(w.load([incoming])), ["Bench C unchanged"]);
    }
});
for (const label of ["Board C", "BOARD C", "Board  C", "Rig C"])
test("a renumbered peer cannot replace the returning board with a fresh template · " + label, () => {
    for (const keyed of [true, false]) for (const reverse of [false, true])
    for (const renamed of [true, false]) for (const signed of [false, true]) {
        if (label === "Rig C" && signed) continue; // No name or history advantage.
        const w = world(), q = signedManual("Template");
        const b = structuredClone(M.record(q));
        if (!signed) b.events.pop();
        const peer = (first) => {
            const suites = [{ id: first ? "1" : "2", name: first ? "Board C" : label, project: M.record(q) }];
            if (!first) suites.push({ id: "1", name: "Board B", project: b });
            if (reverse) suites.reverse();
            const data = { ...w.file(), id: "peer", suites };
            if (keyed) for (const row of suites) {
                (data.entries ??= {})[row.id] = row.project;
                delete row.project;
            }
            return { ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "peer.json" };
        };
        w.load([file({ ...w.file(), suites: [{ id: "d", name: "Board C" }] }, "base.json", "collection")]);
        assert.deepEqual(w.load([peer(true)]).problems, []);
        if (renamed) w.col.suites[0].name = "Bench C";
        const expected = w.col.suites[0].name;
        M.apply(q, { type: "reopen", id: 1 });
        for (const first of [true, false]) {
            const r = w.load([peer(false)]);
            assert.deepEqual(r.problems, []);
            if (first && renamed) assert.equal(r.changes.find((x) => x.action === "updated").confirmMatch, expected);
            assert.deepEqual(w.col.suites.map((s) => s.name), [expected, "Board B"]);
            assert.deepEqual(w.project("Board B").events, b.events);
            assert.deepEqual(w.project(expected).events, q.events);
            assert.deepEqual(approvedSuites(w), signed ? ["Board B"] : []);
        }
    }
});
function peerFile(w, keyed, reverse) {
    return (suites) => {
        const data = { ...w.file(), id: "peer", suites: structuredClone(suites) };
        if (reverse) data.suites.reverse();
        if (keyed) for (const row of data.suites) if (row.project) {
            (data.entries ??= {})[row.id] = row.project;
            delete row.project;
        }
        return { ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "peer.json" };
    };
}
for (const layout of ["absent", "empty", "draft", "unrelated", "swap", "shift", "shift older", "shift fork", "two steps"])
test("renumbered peer keeps all boards across a local rename · " + layout, () => {
    for (const keyed of [false, true]) for (const reverse of [true, false]) for (const both of [false, true]) {
        const w = world(), q = signedManual("Template"), signed = structuredClone(M.record(q));
        const pair = layout === "swap" || layout.startsWith("shift");
        const local = [{ id: "d", name: "Board C", project: signed }];
        if (pair) local.push({ id: "e", name: "Board B", project: signed });
        w.load([file({ ...w.file(), suites: local }, "base.json", "collection")]);
        const peer = peerFile(w, keyed, reverse);
        const initial = local.map((s, i) => ({ ...s, id: String(i + 1) }));
        assert.deepEqual(w.load([peer(initial)]).problems, []);
        if (layout === "two steps")
            assert.deepEqual(w.load([peer([{ ...initial[0], id: "2" }])]).problems, []);
        w.col.suites[0].name = "Bench C";
        if (pair && both) w.col.suites[1].name = "Bench B";
        const names = w.col.suites.map((s) => s.name);
        const incoming = [];
        if (pair) incoming.push({ ...initial[1], id: layout === "swap" ? "1" : "3" });
        if (layout === "shift older") incoming[0].project = { ...signed, events: signed.events.slice(0, -1) };
        if (layout === "shift fork") incoming[0].project = M.record(forkManual(q));
        if (!["absent", "swap"].includes(layout)) {
            const row = { id: "1", name: "Board A" };
            if (layout === "draft") row.draft = draft("board-a");
            else if (layout === "unrelated") row.project = M.record(signedManual("Other", "2024-01-02T00:00:00.000Z"));
            else if (layout !== "empty") row.project = { ...signed, events: signed.events.slice(0, -1) };
            incoming.push(row);
            names.push(row.name);
        }
        M.apply(q, { type: "reopen", id: 1 });
        incoming.push({ id: "2", name: "Board C", project: M.record(q) });
        for (const first of [true, false]) {
            w.col = structuredClone(w.col);
            const r = w.load([peer(incoming)]);
            if (layout === "shift fork") {
                assert.equal(r.problems.length, 1);
                assert.match(r.problems[0].message, /Both copies.*review work/);
            } else assert.deepEqual(r.problems, []);
            if (pair) assert.deepEqual(w.project(names[1]).events, signed.events);
            assert.deepEqual(w.col.suites.map((s) => s.name), names);
            if (first) assert.equal(r.changes.find((x) => x.action === "updated").confirmMatch, "Bench C");
            assert.deepEqual(w.project("Bench C").events, q.events);
            assert.deepEqual(approvedSuites(w), pair ? [names[1]] : layout === "unrelated" ? ["Board A"] : []);
        }
    }
});
for (const renamed of [true, false]) for (const spare of ["empty", "draft", "unrelated", "template"])
test("a renumbered peer ignores an exact label without matching history · " + spare +
    (renamed ? " · renamed" : " · original"), () => {
    for (const keyed of [true, false]) for (const reverse of [false, true]) for (const reused of [true, false])
    for (const label of reused ? ["BOARD C", "Board  C", "Rig C"] : ["BOARD C", "Board  C"]) {
        const w = world(), q = signedManual("Template");
        const peer = peerFile(w, keyed, reverse);
        w.load([file({ ...w.file(), suites: [{ id: "d", name: "Board C" }] }, "base.json", "collection")]);
        w.load([peer([{ id: "1", name: "Board C", project: M.record(q) }])]);
        const destination = renamed ? "Bench C" : "Board C";
        w.col.suites[0].name = destination;
        const other = { id: "3", name: "Board C" };
        if (spare === "draft") other.draft = draft("board-c");
        if (spare === "template") other.project = { ...M.record(q), events: q.events.slice(0, -1) };
        if (spare === "unrelated") other.project = M.record(signedManual("Other", "2024-01-02T00:00:00.000Z"));
        const rows = [other];
        if (reused) rows.push({ id: "1", name: "Board A", project: { ...M.record(q), events: q.events.slice(0, -1) } });
        M.apply(q, { type: "reopen", id: 1 });
        rows.push({ id: "2", name: label, project: M.record(q) });
        for (const first of [true, false]) {
            const r = w.load([peer(rows)]);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(w.col.suites.map((s) => s.name).sort(), rows.map((s) => s.id === "2" ? destination : s.name).sort());
            if (first) assert.equal(r.changes.find((x) => x.action === "updated")?.confirmMatch, destination);
            assert.deepEqual(w.projects.get(w.col.suites.find((s) => s.id === "d").project).events, q.events);
            const listed = w.col.suites.map((s) => ({ ...s, project: w.projects.get(s.project) }));
            const tests = C.sheets(w.col, listed).find((s) => s.name === "Tests").rows;
            const approvals = tests.filter((r) => r.includes("Mel")).map((r) => r[0]);
            assert.deepEqual(approvals, spare === "unrelated" ? [renamed ? "Board C" : "Board C [3]"] : []);
        }
    }
});
for (const reused of ["Board A", "Bench C", "Board C"])
test("a renumbered peer lists both current and former labels beside a withdrawal · " + reused, () => {
    for (const keyed of [false, true]) for (const reverse of [true, false]) for (const label of ["Board C", "BOARD C"]) {
        const w = world(), q = signedManual("Template");
        const template = { ...M.record(q), events: q.events.slice(0, -1) };
        const peer = peerFile(w, keyed, reverse);
        w.load([file({ ...w.file(), suites: [{ id: "d", name: "Board C" }] }, "base.json", "collection")]);
        w.load([peer([{ id: "2", name: "Board C", project: M.record(q) }])]);
        w.col.suites[0].name = "Bench C";
        M.apply(q, { type: "reopen", id: 1 });
        const rows = [{ id: "2", name: reused, project: template },
            { id: "3", name: label, project: M.record(q) },
            { id: "4", name: reused === "Bench C" ? "Board A" : "Bench C", project: template }];
        for (const first of [true, false]) {
            const r = w.load([peer(rows)]);
            assert.deepEqual(r.problems, []);
            assert.equal(w.col.suites.length, 3);
            if (first) assert.equal(r.changes.find((x) => x.action === "updated")?.confirmMatch, "Bench C");
            assert.deepEqual(w.projects.get(w.col.suites[0].project).events, q.events);
            assert.deepEqual(approvedSuites(w), []);
        }
    }
});
test("renumbered peer cannot infer an owner from a different unit or tied histories", () => {
    for (const tied of [false, true]) for (const reverse of [false, true]) {
        const w = world(), q = signedManual("Template");
        const input = (suites) => file({ ...w.file(), id: "peer", suites }, "peer.json", "collection");
        w.load([file({ ...w.file(), suites: [{ id: "d", name: "10 mΩ" }] }, "base.json", "collection")]);
        w.load([input([{ id: "1", name: "10 mΩ", project: M.record(q) }])]);
        w.col.suites[0].name = "Bench C";
        const old = structuredClone(M.record(q));
        if (tied) old.events.pop();
        M.apply(q, { type: "reopen", id: 1 });
        const rows = [{ id: "1", name: "Board B", project: old },
            { id: "2", name: "10 MΩ", project: M.record(q) }];
        if (tied) rows.push({ id: "3", name: "Another board", project: M.record(q) });
        const r = w.load([input(reverse ? rows.reverse() : rows)]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(approvedSuites(w), ["Bench C"]);
        assert.equal(w.col.suites.length, rows.length);
        assert.deepEqual(w.project("10 MΩ").events, q.events);
    }
});
for (const route of ["several", "remembered", "empty", "blank"])
test("a partial backup can keep a shared template name · " + route, () => {
    for (const reverse of [true, false]) for (const ref of [true, false]) {
        const w = world(), p = signedManual("Template");
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "peer.json" });
        const suites = [{ id: "a", name: "Board A", project: M.record(p) }, { id: "d", name: "Board D" }];
        if (route === "blank") suites[1].project = M.record(M.project("Template"));
        else if (route !== "empty") suites[1].project = M.record({ ...p, name: "Board D" });
        if (route !== "remembered") suites.push({ id: "b", name: "Board B", project: M.record(p) });
        if (reverse) suites.reverse();
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        const row = { id: "peer-d", name: "Board D" };
        const peer = { ...w.file(), id: "peer", suites: [row] };
        if (route === "remembered") {
            const r = w.load([input({ ...peer, suites: [{ ...row, project: M.record(p) }] })]);
            assert.deepEqual(actions(r), ["Board D unchanged"]);
        }
        const q = structuredClone(p);
        M.apply(q, { type: "reopen", id: 1 });
        if (ref) row.file = "x17.json";
        const r = w.load([input({ ...peer, entries: { [row.file ?? row.id]: M.record(q) } })]);
        assert.deepEqual(r.problems, []);
        assert.equal(r.changes[0].confirmMatch, "Board D");
        if (route === "blank" || route === "empty")
            assert.deepEqual(r.changes[0].related.slice().sort(), ["Board A", "Board B"]);
        assert.deepEqual(w.project("Board D").events, q.events);
        assert.deepEqual(approvedSuites(w).sort(), route === "remembered" ? ["Board A"] : ["Board A", "Board B"]);
    }
});
test("a longer shared review distinguishes similar former board labels", () => {
    for (const reverse of [false, true]) {
        const w = world(), base = signedManual("Template"), b = structuredClone(base);
        M.apply(b, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text: "B1" });
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "boards.json" });
        const d = { id: "d", name: "Board D" };
        const suites = [{ id: "a", name: "Board A", project: M.record(base) },
            { id: "b", name: "Board B", project: M.record(b) }];
        if (reverse) suites.reverse();
        assert.deepEqual(w.load([input({ ...w.file(), suites: [...suites, d] })]).problems, []);
        for (const row of w.col.suites.slice(0, 2)) {
            const name = row.name, p = w.project(name);
            C.renameSuite(row, row.id === "a" ? "Meter" : "METER", p);
            C.renameSuite(row, name, p);
        }
        const entries = { d: M.record({ ...b, name: "Meter" }) };
        const r = w.load([input({ ...w.file(), suites: [d], entries })]);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /Board D.*Board B/);
        assert.deepEqual(r.without, ["Board D"]);
    }
});
for (const kind of ["signed", "finding", "question", "inline", "same label", "setup", "named finding", "named question"])
test("shared manual work is checked before saving to a matching label or ID · " + kind, () => {
    for (const blank of [true, false]) for (const peer of [true, false]) for (const ref of [false, true]) {
        const named = kind.startsWith("named");
        const w = world(), signed = signedManual(named ? "Board A" : "Template");
        const base = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const q = structuredClone(base);
        if (kind.endsWith("question")) M.apply(q, { type: "flag", id: 1, owner: "Lee", text: "Which input?" });
        if (kind.endsWith("finding") || ["inline", "same label"].includes(kind))
            M.apply(q, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text: "Input A" });
        const shared = ["signed", "inline", "same label"].includes(kind);
        if (kind === "signed") review(q);
        const a = { id: "a", name: "Board A", project: structuredClone(M.record(shared ? q : base)) };
        const d = { id: "d", name: kind === "inline" || named ? "Board D" : "Template" };
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "boards.json" });
        const suites = [a, blank ? { ...d, project: M.record(M.project("Template")) } : d];
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        if (["inline", "same label"].includes(kind)) review(q);
        const before = w.file(), row = { ...d };
        const data = { ...before, id: peer ? "peer" : before.id, suites: [row] };
        if (kind === "inline") row.project = M.record(q);
        else {
            if (peer) row.id = "peer-d";
            if (ref) row.file = "x17.json";
            data.files = { [row.file ?? row.id]: M.record(q) };
        }
        const plan = C.plan(w.col, w.projects, [input(data)]);
        if (named || kind === "signed" || kind === "same label") {
            assert.equal(plan.problems.length, 1);
            assert.match(plan.problems[0].message, named ? /Board D.*Board A/ : /Template.*Board A/);
        } else {
            assert.deepEqual(plan.problems, []);
            const change = plan.changes.find((x) => x.name === d.name);
            if (kind === "setup") assert.equal(change.related, undefined);
            else {
                assert.equal(change.confirmMatch, d.name);
                assert.deepEqual(change.related, ["Board A"]);
                assert.deepEqual(change.sharedSetups, kind === "inline" ? undefined : ["Board A"]);
            }
        }
        assert.deepEqual(w.file().suites, before.suites);
        assert.deepEqual(approvedSuites(w), kind === "signed" ? ["Board A"] : []);
    }
});
for (const kind of ["board", "template", "twins", "listed"])
test("a first sign-off identifies its unsigned setup · " + kind, () => {
    for (const blank of [true, false]) for (const peer of [true, false]) for (const ref of [true, false]) {
        const w = world(), q = signedManual(kind === "board" ? "Board A" : "Template");
        const base = { ...M.record(q), events: q.events.slice(0, -1) };
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "boards.json" });
        const a = { id: "a", name: "Board A" }, d = { id: "d", name: "Board D" };
        const suites = [{ ...a, project: base }, blank ? { ...d, project: M.record(M.project(q.name)) } : d];
        if (kind === "twins") suites.push({ id: "b", name: "Board B", project: base });
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        const before = w.file(), row = { ...d, id: peer ? "peer-d" : d.id };
        if (ref) row.file = "x17.json";
        const data = { ...before, id: peer ? "peer" : before.id, suites: [row], files: { [row.file ?? row.id]: M.record(q) } };
        if (kind === "listed") data.suites.push({ ...a, id: peer ? "peer-a" : a.id });
        const plan = C.plan(w.col, w.projects, [input(data)]);
        if (kind !== "board") {
            assert.deepEqual(plan.problems, []);
            const change = plan.changes.find((c) => c.name === d.name);
            assert.equal(change.confirmMatch, d.name);
            assert.deepEqual(change.related, kind === "twins" ? ["Board A", "Board B"] : ["Board A"]);
        } else {
            assert.equal(plan.problems.length, 1);
            assert.match(plan.problems[0].message, /Board D.*Board A/);
        }
        assert.deepEqual(w.file().suites, before.suites);
        assert.deepEqual(approvedSuites(w), []);
    }
});
for (const kind of ["finding", "answer", "tie"])
test("a first sign-off follows review work recorded before approval · " + kind, () => {
    for (const blank of [true, false]) for (const reverse of [false, true])
    for (const peer of [true, false]) for (const ref of [true, false]) {
        const w = world(), tied = kind === "tie";
        const signed = signedManual(tied ? "Board A" : "Template");
        const base = tied ? signed : M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const b = structuredClone(base);
        if (kind === "answer") {
            M.apply(b, { type: "flag", id: 1, owner: "Lee", text: "Which input?" });
            M.apply(b, { type: "resolve", id: 1, index: 0, actor: "Lee", answer: "B1" });
        } else M.apply(b, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text: "B1" });
        const suites = [{ id: "a", name: "Board A", project: M.record(base) },
            { id: "b", name: "Board B", project: M.record(b) }];
        if (tied) suites.push({ id: "c", name: "Board C", project: M.record(b) });
        if (reverse) suites.reverse();
        const d = { id: "d", name: "Board D" };
        suites.push(blank ? { ...d, project: M.record(M.project(base.name)) } : d);
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "boards.json" });
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        const before = w.file(), row = { ...d }, q = structuredClone(b);
        if (!tied) review(q);
        if (ref) row.file = "x17.json";
        if (peer) row.id = "peer-d";
        const data = { ...before, id: peer ? "peer" : before.id, suites: [row], files: { [row.file ?? row.id]: M.record(q) } };
        const r = w.load([input(data)]);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /Board D.*Board B/);
        if (tied) assert.match(r.problems[0].message, /backup also matches .*Board C/);
        if (!blank) before.suites.at(-1).needsDraft = true;
        assert.deepEqual(w.file().suites, before.suites);
        assert.deepEqual(approvedSuites(w).sort(), tied ? ["Board A", "Board B", "Board C"] : []);
        if (!tied) {
            const corrected = { id: peer ? "peer-b" : "b", name: "Board B" };
            const files = { [corrected.id]: M.record(q) };
            assert.deepEqual(w.load([input({ ...data, suites: [corrected], files })]).problems, []);
            assert.deepEqual(approvedSuites(w), ["Board B"]);
        }
    }
});
for (const kind of ["empty", "blank", "diverged", "diverged template", "former template", "former label", "separately listed"])
test("a deeper template history identifies the misplaced backup · " + kind, () => {
    for (const reverse of [true, false]) for (const peer of [true, false]) for (const ref of [true, false]) {
        const w = world(), base = signedManual("Template");
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "boards.json" });
        const branch = (name, text) => {
            const p = structuredClone(base);
            M.apply(p, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text });
            return { ...p, name };
        };
        const b = branch("Template", "B1"), d = { id: "d", name: "Board D" };
        const first = kind.startsWith("former") ? "Template" : "Board A";
        const a = kind === "former label" ? { ...base, name: "Meter" } : base;
        const suites = [{ id: "a", name: first, project: M.record(a) },
            { id: "b", name: "Board B", project: M.record(b) }];
        if (reverse) suites.reverse();
        const diverged = kind.startsWith("diverged"), blank = kind === "blank";
        const local = diverged ? branch(kind === "diverged" ? "Board D" : "Template", "D1") :
            blank ? M.project("Template") : null;
        suites.push(local ? { ...d, project: M.record(local) } : d);
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        if (first === "Template") C.renameSuite(w.col.suites.find((x) => x.id === "a"), "Board A", w.project(first));
        const before = w.file(), row = { ...d }, q = structuredClone(b);
        if (diverged) M.apply(q, { type: "reopen", id: 1 });
        if (peer) row.id = "peer-d";
        if (ref) row.file = "x17.json";
        const data = { ...before, id: peer ? "peer" : before.id, suites: [row], files: { [row.file ?? row.id]: M.record(q) } };
        if (kind === "separately listed") {
            data.suites.push({ id: peer ? "peer-b" : "b", name: "Board B" });
            if (reverse) data.suites.reverse();
            const plan = C.plan(w.col, w.projects, [input(data)]);
            assert.deepEqual(plan.problems, []);
            const placement = plan.changes.find((c) => c.name === "Board D");
            assert.equal(placement.confirmMatch, "Board D");
            assert.ok(placement.related.includes("Board B"));
            assert.deepEqual(w.file().suites, before.suites);
            continue;
        }
        const r = w.load([input(data)]);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /Board D.*Board B/);
        if (!local) before.suites[2].needsDraft = true;
        assert.deepEqual(w.file().suites, before.suites);
        assert.deepEqual(approvedSuites(w).sort(), diverged ? ["Board A", "Board B", "Board D"] : ["Board A", "Board B"]);
        if (!diverged) {
            assert.deepEqual(w.load([file(M.record(q), "own.json", "backup")], 2).problems, []);
            assert.deepEqual(w.project("Board D").events, q.events);
        }
    }
});
for (const renamed of [true, false])
test("a misplaced sign-off cannot fill an empty board · renamed " + renamed, () => {
    for (const peer of [false, true]) for (const ref of [false, true]) {
        const w = world(), p = signedManual("First");
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "boards.json" });
        const second = { id: "b", name: "Second" };
        const suites = [{ id: "a", name: "First", project: M.record(p) }, second];
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        const first = renamed ? "Bench A" : "First";
        if (renamed) C.renameSuite(w.col.suites[0], first, w.project("First"));
        if (ref) second.file = "x17.json";
        const data = { ...w.file(), suites: [second], files: { [second.file ?? second.id]: M.record(p) } };
        if (peer) data.id = "peer";
        const r = w.load([input(data)]);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /Second.*(Bench A|First)/);
        assert.deepEqual(r.without, ["Second"]);
        assert.equal(w.file().suites[1].needsDraft, true);
        assert.deepEqual(approvedSuites(w), [first]);
        assert.deepEqual(w.load([file(M.record(p), "own.json", "backup")], 1).problems, []);
        assert.deepEqual(approvedSuites(w), [first, "Second"]);
    }
});
for (const mixed of [true, false])
test("a names-only rename protects the former label on a later import · mixed " + mixed, () => {
    for (const ref of [true, false]) for (const fork of [true, false]) {
        const w = world(), signed = signedManual("Template");
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "local.json" });
        const a = { id: "a", name: "Board A" }, d = { id: "d", name: "Board D" };
        const saved = [a, d].map((x) => ({ ...x, project: M.record(signed) }));
        assert.deepEqual(w.load([input({ ...w.file(), suites: saved })]).problems, []);
        const suites = [{ ...a, name: "Bench A" }];
        if (mixed) suites.push({ id: "other", name: "Supply", draft: draft("psu") });
        const edited = new Date(Date.parse(w.col.edited) + 1000).toISOString();
        assert.deepEqual(w.load([input({ ...w.file(), suites, edited })]).problems, []);
        w.col = structuredClone(w.col);
        const before = w.file();
        assert.equal(before.suites[0].name, "Bench A");
        assert.ok(!before.suites[0].previousNames);
        if (ref) d.file = "x17.json";
        const p = fork ? forkManual(signed) : structuredClone(signed);
        if (!fork) M.apply(p, { type: "reopen", id: 1 });
        const entries = { [d.file ?? d.id]: M.record({ ...p, name: a.name }) };
        const r = w.load([input({ ...before, suites: [d], entries })]);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /Board D.*Bench A/);
        assert.deepEqual(w.file().suites, before.suites);
        assert.deepEqual(approvedSuites(w), ["Bench A", "Board D"]);
        if (!fork) {
            const fixed = { id: "a", name: "Bench A" };
            if (ref) fixed.file = "x17.json";
            const corrected = { [fixed.file ?? fixed.id]: M.record({ ...p, name: a.name }) };
            assert.deepEqual(w.load([input({ ...before, suites: [fixed], entries: corrected })]).problems, []);
            assert.deepEqual(approvedSuites(w), ["Board D"]);
        }
    }
});
for (const fork of [true, false])
test("a former local suite name still protects a template board · fork " + fork, () => {
    for (const ref of [true, false]) for (const reverse of [false, true]) {
        const w = world(), q = signedManual("Template");
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "local.json" });
        const rows = [{ id: "a", name: "Board A" }, { id: "d", name: "Board D" }];
        if (reverse) rows.reverse();
        w.load([input({ ...w.file(), suites: rows.map((s) => ({ ...s, project: M.record(q) })) })]);
        const a = w.col.suites.find((x) => x.id === "a");
        C.renameSuite(a, "Bench A", w.project("Board A"));
        C.renameSuite(a, "Rig A", w.project("Bench A"));
        const before = w.file();
        assert.ok(before.suites.every((x) => !x.previousNames));
        const p = fork ? forkManual(q) : structuredClone(q);
        if (!fork) M.apply(p, { type: "reopen", id: 1 });
        const dest = { id: "d", name: "Board D" };
        if (ref) dest.file = "x17.json";
        const entries = { [dest.file ?? dest.id]: M.record({ ...p, name: "Board A" }) };
        const load = () => w.load([input({ ...before, suites: [dest], entries })]);
        const r = load();
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /Board D.*Rig A/);
        assert.deepEqual(w.file().suites, before.suites);
        if (!fork) {
            C.renameSuite(w.col.suites.find((x) => x.id === "d"), "Board A", w.project("Board D"));
            dest.name = "Board A";
            assert.deepEqual(load().problems, []);
            assert.deepEqual(approvedSuites(w), ["Rig A"]);
        }
    }
});
for (const both of [true, false])
test("a remembered peer template label permits a withdrawal after rename · both " + both, () => {
    for (const reverse of [false, true]) for (const ref of [true, false]) {
        const w = world(), p = signedManual("Template");
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "boards.json" });
        const a = { id: "a", name: "Template" }, d = { id: "d", name: "Board D" };
        const suites = [{ ...a, project: M.record(p) }, { ...d, project: M.record({ ...p, name: d.name }) }];
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        const peer = { ...w.file(), id: "peer", suites: [a, d].map((x) => ({ ...x, project: M.record(p) })) };
        assert.deepEqual(w.load([input(peer)]).problems, []);
        a.name = "Board A";
        C.renameSuite(w.col.suites[0], a.name, w.project("Template"));
        const q = structuredClone(p);
        M.apply(q, { type: "reopen", id: 1 });
        if (ref) d.file = "x17.json";
        const entries = { [d.file ?? d.id]: M.record(q) };
        if (both) entries.a = M.record(p);
        const rows = both ? [a, d] : [d];
        const r = w.load([input({ ...peer, suites: reverse ? rows.reverse() : rows, entries })]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(approvedSuites(w), ["Board A"]);
        assert.deepEqual(w.project("Board D").events, q.events);
    }
});
for (const action of ["sign", "withdraw", "finding"])
test("separately listed boards can return under a common template name · " + action, () => {
    for (const route of ["local", "peer", "independent"]) for (const reverse of [true, false])
    for (const keyed of [true, false]) for (const both of [true, false]) {
        const w = world(), signed = signedManual("Template");
        const p = action === "sign" ? M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) }) : signed;
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "boards.json" });
        const a = { id: "a", name: "Board A" }, d = { id: "d", name: "Board D" };
        const renamed = route === "local" && reverse;
        const saved = [{ id: a.id, name: renamed ? "Template" : a.name, project: M.record(p) },
            { ...d, project: M.record({ ...p, name: d.name }) }];
        assert.deepEqual(w.load([input({ ...w.file(), suites: saved })]).problems, []);
        if (renamed) C.renameSuite(w.col.suites[0], a.name, w.project("Template"));
        const before = w.file().suites;
        const q = structuredClone(p);
        if (action === "sign") review(q);
        if (action === "withdraw") M.apply(q, { type: "reopen", id: 1 });
        if (action === "finding") M.apply(q, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text: "D only" });
        const suites = both ? [a, d] : [d], entries = {};
        if (reverse) suites.reverse();
        for (const row of suites) {
            if (route === "independent") row.id = "peer-" + row.id;
            if (both && reverse && keyed) row.name = " " + row.name + " ";
            const record = M.record(row === d ? q : p);
            if (keyed) entries[row.id] = record;
            else row.project = record;
        }
        const data = { ...w.file(), suites, entries };
        if (route !== "local") data.id = "peer";
        const r = w.load([input(data)]);
        if (keyed && !both) {
            // The same partial file could be a misplaced withdrawal.
            // Don't suggest changing a valid key on this evidence.
            assert.equal(r.problems.length, 1);
            assert.equal(r.problems[0].file, d.id);
            assert.match(r.problems[0].message, /Board D.*Board A.*Template.*intended suite/);
            assert.doesNotMatch(r.problems[0].message, /Correct the entry/);
            assert.deepEqual(w.file().suites, before);
            assert.match(r.problems[0].message, /complete record as a separate JSON file/);
            const extracted = input(data.entries[d.id]);
            assert.equal(extracted.kind, "backup");
            assert.deepEqual(w.load([extracted], 1).problems, []);
        } else assert.deepEqual(r.problems, []);
        assert.deepEqual(w.file().suites[0], before[0]);
        assert.deepEqual(w.project("Board D").events, q.events);
        assert.deepEqual(approvedSuites(w), action === "sign" ? ["Board D"] :
            action === "withdraw" ? ["Board A"] : ["Board A", "Board D"]);
    }
});
for (const route of ["local", "peer", "remembered"])
test("a misfiled keyed manual backup cannot change a sibling with shared history · " + route, () => {
    for (const both of [false, true]) for (const reverse of [false, true]) for (const fork of [false, true]) {
        const w = world(), q = signedManual("First");
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "boards.json" });
        const rows = [{ id: "a", name: "First" }, { id: "b", name: "Second" }];
        const data = { ...w.file(), suites: rows.map((row) => ({ ...row, project: M.record({ ...q, name: row.name }) })) };
        assert.deepEqual(w.load([input(data)]).problems, []);
        if (route !== "local") data.id = "peer";
        if (route === "remembered") assert.deepEqual(w.load([input(data)]).problems, []);
        const before = w.file().suites;
        const incoming = fork ? forkManual(q) : structuredClone(q);
        if (!fork) M.apply(incoming, { type: "reopen", id: 1 });
        const suites = both ? rows : rows.slice(1);
        if (reverse) suites.reverse();
        const load = (id) => w.load([input({ ...data, suites, entries: { [id]: M.record(incoming) } })]);
        const r = load("b");
        assert.equal(r.problems.length, 1);
        assert.equal(r.problems[0].file, "b");
        assert.match(r.problems[0].message, /fits “Second” but its contents fit “First”/);
        assert.deepEqual(w.file().suites, before);
        assert.deepEqual(approvedSuites(w), ["First", "Second"]);
        if (!fork) {
            assert.deepEqual(load("a").problems, []);
            assert.deepEqual(approvedSuites(w), ["Second"]);
        }
    }
});
for (const route of ["local", "remembered", "independent"])
for (const fork of [false, true])
for (const referenced of [false, true])
test("a misfiled key cannot override a saved project name · " + route + (fork ? " fork" : " withdrawal") +
    (referenced ? " by reference" : ""), () => {
    for (const both of [false, true]) for (const reverse of [false, true]) for (const edited of [false, true]) {
        const w = world(), q = signedManual("First");
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "boards.json" });
        const rows = [{ id: "a", name: "First" }, { id: "b", name: "Second" }];
        const data = { ...w.file(), suites: rows.map((row) => ({ ...row, project: M.record({ ...q, name: row.name }) })) };
        assert.deepEqual(w.load([input(data)]).problems, []);
        if (route !== "local") data.id = "peer";
        if (route === "remembered") assert.deepEqual(w.load([input(data)]).problems, []);
        if (route === "independent") for (const row of rows) row.id = "peer-" + row.id;
        const first = route === "independent" && !edited ? "First" : "Bench A";
        w.col.suites[0].name = first;
        const before = w.file().suites;
        const incoming = fork ? forkManual(q) : structuredClone(q);
        if (!fork) M.apply(incoming, { type: "reopen", id: 1 });
        if (edited) incoming.name = "FIRST";
        const suites = both ? rows.slice() : rows.slice(1);
        if (reverse) suites.reverse();
        const bad = referenced ? "x17.json" : rows[1].id;
        if (referenced) rows[1].file = bad;
        const table = referenced ? "files" : "entries";
        const r = w.load([input({ ...data, suites, [table]: { [bad]: M.record(incoming) } })]);
        assert.equal(r.problems.length, 1);
        assert.equal(r.problems[0].file, bad);
        const prefix = referenced ? "The reference is for “Second” but the backup fits " :
            "The file name fits “Second” but its contents fit ";
        const expected = both ? [first, "First"] : [first];
        assert.ok(expected.some((name) => r.problems[0].message.startsWith(prefix + "“" + name + "”")),
            r.problems[0].message);
        const saved = w.file().suites;
        assert.deepEqual(saved.slice(0, 2), before);
        // An empty peer listing under the old name cannot prove a
        // rename. It still reserves a missing suite for the next load.
        const gap = both && first !== "First" && route !== "local";
        assert.deepEqual(saved.slice(2).map((s) => [s.name, s.needsDraft]), gap ? [["First", referenced ? undefined : true]] : []);
        assert.deepEqual(r.without, gap ? ["First"] : []);
        assert.deepEqual(approvedSuites(w), [first, "Second"]);
        if (!fork) {
            const corrected = { ...rows[0], name: first };
            if (referenced) corrected.file = bad;
            const backup = M.record({ ...incoming, name: first });
            const retry = w.load([input({ ...data, suites: [corrected], [table]: { [corrected.file ?? corrected.id]: backup } })]);
            assert.deepEqual(retry.problems, []);
            assert.deepEqual(approvedSuites(w), ["Second"]);
        }
    }
});
for (const route of ["local", "remembered", "independent"])
for (const spare of ["template", "unrelated"])
test("an exact namesake without the review cannot hide a misplaced entry · " + route + " " + spare, () => {
    for (const reverse of [false, true]) for (const fork of [false, true]) for (const bySuite of [false, true]) {
        const w = world(), signed = signedManual("First");
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "boards.json" });
        const extra = M.project(bySuite ? "Spare" : "FIRST");
        M.apply(extra, { type: "add", names: ["Other"], group: "More" });
        const project = M.record(extra);
        if (spare === "template") project.events = signed.events.slice(0, 1);
        const suites = [
            { id: "a", name: "First", project: M.record(signed) },
            { id: "b", name: "Second", project: M.record({ ...signed, name: "Second" }) },
            { id: "c", name: bySuite ? "FIRST" : "Spare", project },
        ];
        if (reverse) suites.reverse();
        const data = { ...w.file(), suites };
        assert.deepEqual(w.load([input(data)]).problems, []);
        if (route !== "local") data.id = "peer";
        if (route === "remembered") assert.deepEqual(w.load([input(data)]).problems, []);
        w.col.suites.find((s) => s.id === "a").name = "Bench A";
        const before = w.file().suites;
        const incoming = fork ? forkManual(signed) : structuredClone(signed);
        if (!fork) M.apply(incoming, { type: "reopen", id: 1 });
        const id = route === "independent" ? "peer-b" : "b";
        const entries = { [id]: M.record({ ...incoming, name: "FIRST" }) };
        const r = w.load([input({ ...data, suites: [{ id, name: "Second" }], entries })]);
        assert.equal(r.problems.length, 1);
        assert.equal(r.problems[0].file, id);
        assert.match(r.problems[0].message, /fits “Second” but its contents fit “Bench A”/);
        assert.deepEqual(w.file().suites, before);
        assert.deepEqual(approvedSuites(w).sort(), ["Bench A", "Second"]);
        if (!fork) {
            const corrected = { id: route === "independent" ? "peer-a" : "a", name: "Bench A" };
            const backup = M.record({ ...incoming, name: corrected.name });
            const retry = w.load([input({ ...data, suites: [corrected], entries: { [corrected.id]: backup } })]);
            assert.deepEqual(retry.problems, []);
            assert.deepEqual(approvedSuites(w), ["Second"]);
        }
    }
});
for (const fork of [false, true])
test("a remembered peer label protects a renamed board from a misplaced " + (fork ? "fork" : "withdrawal"), () => {
    for (const changedId of [false, true]) for (const reverse of [false, true]) for (const edited of [false, true]) {
        const w = world(), q = signedManual("Template");
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "peer.json" });
        const rows = [{ id: "a", name: "Board A" }, { id: "d", name: "Board D" }];
        const suites = rows.map((s) => ({ ...s, project: M.record(q) }));
        if (reverse) suites.reverse();
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        const data = { ...w.file(), id: "peer", suites: suites.map((s) => ({ ...s, id: "peer-" + s.id })) };
        assert.deepEqual(w.load([input(data)]).problems, []);
        const a = w.col.suites.find((s) => s.id === "a");
        assert.equal(a.manualOrigins.find((x) => x.collection === "peer").label, "Board A");
        a.name = "Bench A";
        const before = w.file().suites;
        const incoming = fork ? forkManual(q) : structuredClone(q);
        if (!fork) M.apply(incoming, { type: "reopen", id: 1 });
        const backup = M.record({ ...incoming, name: edited ? "BOARD A" : "Board A" });
        const load = (id, name) => w.load([input({ ...data, suites: [{ id, name }], entries: { [id]: backup } })]);
        const id = changedId ? "next-d" : "peer-d";
        const r = load(id, "Board D");
        assert.equal(r.problems.length, 1);
        assert.equal(r.problems[0].file, id);
        assert.match(r.problems[0].message, /fits “Board D” but its contents fit “Bench A”/);
        assert.deepEqual(w.file().suites, before);
        assert.deepEqual(approvedSuites(w).sort(), ["Bench A", "Board D"]);
        if (!fork) {
            assert.deepEqual(load("peer-a", "Board A").problems, []);
            assert.deepEqual(approvedSuites(w), ["Board D"]);
        }
    }
});
test("an exact loose name cannot hide a listed sibling in a referenced backup", () => {
    const w = world(), signed = signedManual("Template");
    const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "boards.json" });
    const second = { id: "b", name: "Second" };
    w.load([input({ ...w.file(), suites: [{ ...second, project: M.record(signed) }] })]);
    const spare = M.project("FIRST"), other = M.project("Other");
    M.apply(spare, { type: "add", names: ["Spare"], group: "Group" });
    M.apply(other, { type: "add", names: ["Unrelated"], group: "Group" });
    M.apply(signed, { type: "reopen", id: 1 });
    const suites = [{ id: "a", name: "First", project: M.record(other) }, { ...second, file: "x17.json" }];
    const entries = { "x17.json": M.record({ ...signed, name: "FIRST" }), "neutral.json": M.record(spare) };
    const incoming = input({ ...w.file(), suites, entries });
    assert.ok(incoming.data.suites.some((s) => s.name === "FIRST" && s.loose));
    const r = w.load([incoming]);
    assert.equal(r.problems.length, 1);
    assert.equal(r.problems[0].file, "x17.json");
    assert.match(r.problems[0].message, /reference is for “Second” but the backup fits “First”/);
    assert.deepEqual(approvedSuites(w), ["Second"]);
    assert.deepEqual(w.project("First").events, other.events);
    assert.deepEqual(w.project("FIRST").events, spare.events);
});
test("a same collection relay keeps the explicit listing across independent renames and forks", () => {
    for (const keyed of [true, false]) for (const fork of [false, true]) {
        const w = world(), q = signedManual(fork ? "Board C" : "Template");
        const input = (row) => {
            const data = { ...w.file(), suites: [row] };
            if (keyed) {
                data.entries = { c: row.project };
                delete row.project;
            }
            return { ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "incoming.json" };
        };
        w.load([input({ id: "c", name: "Board C", project: M.record(q) })]);
        w.col.suites[0].name = "Bench C";
        const p = w.project("Bench C");
        if (fork) M.apply(p, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Local" });
        const before = structuredClone(p.events);
        M.apply(q, { type: "reopen", id: 1 });
        const r = w.load([input({ id: "c", name: fork ? "Board C" : "Rig C",
            project: M.record({ ...q, name: fork ? "Template" : "Board C" }) })]);
        if (fork) assert.match(r.problems[0].message, /Both copies.*review work/);
        else assert.deepEqual(r.problems, []);
        assert.equal(w.col.suites.length, 1);
        assert.deepEqual(w.project("Bench C").events, fork ? before : q.events);
        assert.deepEqual(approvedSuites(w), fork ? ["Bench C"] : []);
    }
});
test("a remembered old label cannot take a withdrawal from its new owner", () => {
    const w = world(), q = signedManual("Template");
    const input = (suites) => file({ ...w.file(), id: "peer", suites }, "peer.json", "collection");
    w.load([file({ ...w.file(), suites: [{ id: "d", name: "Board C" }] }, "base.json", "collection")]);
    w.load([input([{ id: "1", name: "Board C", project: M.record(q) }])]);
    w.col.suites[0].name = "Bench C";
    w.col.suites.push({ id: "2", name: "Board C", project: "other", key: null });
    w.projects.set("other", structuredClone(q));
    const previous = { id: "1", name: "Board B", project: structuredClone(M.record(q)) };
    M.apply(q, { type: "reopen", id: 1 });
    const r = w.load([input([previous, { id: "2", name: "Board C", project: M.record(q) }])]);
    assert.deepEqual(r.problems, []);
    assert.equal(r.changes.find((x) => x.action === "updated").confirmMatch, "Board C");
    assert.deepEqual(approvedSuites(w), ["Bench C"]);
});
test("a newly listed board identifies a shared sign-off after both projects were renamed", () => {
    const w = world(), q = signedManual("Board D");
    const input = (name, id) => manualCollection(id, { id, name, project: M.record({ ...q, name }) });
    w.load([input("Board D", "d")]);
    const result = w.load([input("Board C", "c")]);
    assert.deepEqual(result.problems, []);
    assert.deepEqual(result.changes[0].related, ["Board D"]);
    assert.deepEqual(approvedSuites(w), ["Board D", "Board C"]);
});
test("a batch of separate board exports explains how to load both histories", () => {
    for (const renamed of [false, true]) for (const reverse of [false, true]) for (const signed of [false, true]) {
        const w = world(), c = signedManual("Template");
        const e = M.replay({ ...M.record(c), events: c.events.slice(0, -1) });
        const input = (id, name, p) => manualCollection(id, { id, name, project: M.record({ ...p, name: renamed ? name : p.name }) });
        const batch = [input("c", "Board C", signed ? c : e), input("e", "Board E", e)];
        const reused = structuredClone(batch);
        reused[1].data.suites[0].id = "c";
        const conflict = world().load(reused);
        assert.match(conflict.problems[0].message, /separate boards.*new suite.*project backup/);
        if (reverse) batch.reverse();
        const result = w.load(structuredClone(batch));
        assert.equal(result.problems.length, 1);
        assert.match(result.problems[0].message, /separate boards.*one at a time/);
        for (const entry of batch) assert.deepEqual(w.load([entry]).problems, []);
        assert.deepEqual(w.project("Board E").events, e.events);
        assert.deepEqual(w.project("Board C").events, (signed ? c : e).events);
        assert.deepEqual(approvedSuites(w), signed ? ["Board C"] : []);
    }
});
test("a first manual match requires confirmation even when both labels normalize alike", () => {
    for (const name of ["Board_A", "Board-A", "BOARD A"]) for (const foreign of [true, false])
    for (const action of ["sign", "withdraw", "draft"]) {
        const w = world(), q = signedManual("Board A");
        const p = action === "sign" ? M.replay({ ...M.record(q), events: q.events.slice(0, -1) }) : structuredClone(q);
        if (action === "withdraw") M.apply(q, { type: "reopen", id: 1 });
        if (action === "draft") M.apply(q, { type: "import", data: draft("board") });
        w.load([manualCollection("saved", { id: "d", name: p.name, project: M.record(p) })]);
        const before = w.file();
        const peer = () => file({ ...before, id: foreign ? "peer" : before.id,
            suites: [{ id: "c", name, project: M.record(q) }] }, "boards.json", "collection");
        const plan = C.plan(w.col, w.projects, [peer()]);
        assert.deepEqual(plan.problems, []);
        assert.equal(plan.changes[0].confirmMatch, p.name);
        assert.equal(plan.changes[0].sourceSuite, name);
        assert.deepEqual(w.file(), before);
        assert.deepEqual(actions(w.load([peer()])), ["Board A updated"]);
        assert.deepEqual(approvedSuites(w), action === "withdraw" ? [] : [p.name]);
        if (action === "withdraw") review(q);
        else M.apply(q, { type: "reopen", id: 1 });
        const next = w.load([peer()]);
        assert.deepEqual(actions(next), ["Board A updated"]);
        assert.equal(next.changes[0].confirmMatch, undefined);
        assert.deepEqual(w.project(p.name).events, q.events);
    }
});
test("a new listing must confirm a different label even if one board kept the template name", () => {
    for (const name of ["Board C", "Board D"]) for (const foreign of [true, false]) for (const withdraw of [true, false]) {
        const w = world(), q = signedManual(name);
        const p = withdraw ? structuredClone(q) : M.replay({ ...M.record(q), events: q.events.slice(0, -1) });
        if (withdraw) M.apply(q, { type: "reopen", id: 1 });
        const row = (id, label, project) => ({ id, name: label, project: M.record(project) });
        const input = (data) => file(data, "boards.json", "collection");
        w.load([input({ ...w.file(), suites: [row("d", "Board D", p)] })]);
        const saved = w.file();
        const incoming = input({ ...saved, id: foreign ? "peer" : saved.id, suites: [row("c", "Board C", q)] });
        const result = C.plan(w.col, w.projects, [incoming]);
        assert.deepEqual(result.problems, []);
        assert.equal(result.changes[0].confirmMatch, "Board D");
        assert.equal(result.changes[0].sourceSuite, "Board C");
        assert.deepEqual(w.file(), saved);
        w.load([incoming]);
        assert.deepEqual(w.project("Board D").events, q.events);
        assert.equal(w.load([incoming]).changes[0].confirmMatch, undefined);
    }
});
for (const action of ["sign", "withdraw", "finding"])
test("a separate collection with one renamed board confirms new manual work on the same ID · " + action, () => {
    for (const drafted of [false, true])
    for (const keyed of [true, false]) for (const name of ["Board C", "Template", "Board D"]) {
        const w = world(), q = signedManual(name);
        const p = action === "sign" ? M.replay({ ...M.record(q), events: q.events.slice(0, -1) }) : structuredClone(q);
        if (drafted) {
            M.apply(p, { type: "import", data: draft("board") });
            Object.assign(q, structuredClone(p));
            if (action === "sign") review(q);
        }
        if (action === "withdraw") M.apply(q, { type: "reopen", id: 1 });
        const finding = (text) => M.apply(q, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text });
        if (action === "finding") finding("First");
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "copy.json" });
        w.load([input({ ...w.file(), suites: [{ id: "d", name: "Board D", project: M.record(p) }] })]);
        const saved = w.file();
        const incoming = (id = "copy", label = "Board C") => {
            const row = { id: "d", name: label };
            const data = { ...saved, id, suites: [row] };
            if (keyed) data.entries = { d: M.record(q) };
            else row.project = M.record(q);
            return input(data);
        };
        const plan = (...args) => C.plan(w.col, w.projects, [incoming(...args)]).changes[0];
        assert.equal(plan().confirmMatch, "Board D");
        assert.equal(plan().sourceSuite, "Board C");
        assert.deepEqual(w.file(), saved);
        assert.equal(w.col.suites[0].manualSource, undefined);
        assert.deepEqual(w.load([incoming()]).problems, []);
        assert.deepEqual(w.project("Board D").events, q.events);
        w.col = structuredClone(w.col);
        assert.equal(plan().confirmMatch, undefined);
        finding("Next");
        assert.equal(plan().confirmMatch, undefined);
        assert.equal(plan("another").confirmMatch, "Board D");
        assert.equal(plan("copy", "Board E").confirmMatch, "Board D");
        w.col.suites[0].name = "Board F";
        assert.equal(plan().confirmMatch, "Board F");
    }
});
for (const action of ["sign", "withdraw", "finding"])
test("confirm a renamed peer before a draft establishes a lasting match · " + action, () => {
    for (const name of ["Board D", "Template"]) {
        const w = world(), signed = signedManual(name);
        const q = action === "withdraw" ? signed : M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const input = (id, label) => file({ ...w.file(), id, suites: [
            { id: "d", name: label, project: M.record(q) },
        ] }, id + ".json", "collection");
        w.load([input(w.col.id, "Board D")]);
        const saved = w.file();
        const peer = () => input("peer", "Board C");
        M.apply(q, { type: "import", data: draft("board") });
        const first = C.plan(w.col, w.projects, [peer()]);
        assert.equal(first.changes[0].confirmMatch, "Board D");
        assert.equal(first.changes[0].sourceSuite, "Board C");
        assert.deepEqual(w.file(), saved);
        assert.equal(w.load([peer()]).changes[0].confirmMatch, "Board D");
        w.col = structuredClone(w.col);
        if (action === "sign") review(q);
        if (action === "withdraw") M.apply(q, { type: "reopen", id: 1 });
        if (action === "finding") M.apply(q, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Check" });
        const next = w.load([peer()]);
        assert.equal(next.changes[0].confirmMatch, undefined);
        assert.deepEqual(w.project("Board D").events, q.events);
    }
});
for (const action of ["sign", "withdraw", "finding"])
test("a renamed copy still needs confirmation beside its original · " + action, () => {
    const input = (data, file) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file });
    for (const name of ["Board D", "Template"]) for (const original of ["unchanged", "names", "shared"])
    for (const local of ["a", "z"]) for (const reverse of [false, true]) {
        const w = world(), signed = signedManual(name);
        w.col.id = local;
        const base = action === "sign" ? M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) }) : signed;
        w.load([input({ ...w.file(), suites: [{ id: "d", name: "Board D", project: M.record(base) }] }, "saved.json")]);
        const saved = w.file(), other = w.file(), q = structuredClone(base);
        const find = (text) => M.apply(q, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text });
        if (original === "names") delete other.suites[0].project;
        if (original === "shared") {
            find("Shared finding");
            other.suites[0].project = structuredClone(M.record(q));
        }
        if (action === "sign") review(q);
        if (action === "withdraw") M.apply(q, { type: "reopen", id: 1 });
        if (action === "finding") find("New finding");
        const copy = input({ ...saved, id: "copy", suites: [{ id: "d", name: "Board C", project: M.record(q) }] }, "copy.json");
        const batch = [input(other, "original.json"), copy];
        if (reverse) batch.reverse();
        const plan = C.plan(w.col, w.projects, batch);
        // An unchanged template may win the tie. The suggested retry
        // of the newer file alone must still confirm the destination.
        const retry = plan.changes[0].action === "unchanged";
        if (retry) {
            assert.equal(name, "Template");
            assert.equal(original, "unchanged");
            assert.match(plan.problems[0].message, /newer backup on its own/);
        }
        const chosen = retry ? [copy] : batch;
        const first = retry ? C.plan(w.col, w.projects, chosen) : plan;
        for (const result of [first, C.plan(w.col, w.projects, chosen)]) {
            assert.equal(result.changes[0].confirmMatch, "Board D");
            assert.equal(result.changes[0].sourceSuite, "Board C");
            assert.deepEqual(w.file(), saved);
        }
        w.load(chosen);
        assert.deepEqual(w.project("Board D").events, q.events);
        assert.equal(w.load([copy]).changes[0].confirmMatch, undefined);
    }
});
for (const id of ["d", "c"])
test("a renamed destination cannot use a stale confirmation to bypass a competing board · " + id, () => {
    const w = world(), q = signedManual("Template");
    const input = () => file({ ...w.file(), id: "copy", suites: [
        { id, name: "Board C", project: M.record(q) },
    ] }, "copy.json", "collection");
    const name = id === "d" ? "Board D" : "Board C";
    w.load([file({ ...w.file(), suites: [{ id: "d", name }] }, "local.json", "collection")]);
    assert.equal(w.load([input()]).changes[0].confirmMatch, name);
    w.col.suites[0].name = "Board F";
    w.col = C.expect(w.col, ["Board C"]);
    w.col.suites[1].project = "other";
    w.projects.set("other", structuredClone(q));
    M.apply(q, { type: "reopen", id: 1 });
    const saved = w.file();
    const result = C.plan(w.col, w.projects, [input()]);
    assert.deepEqual(result.problems, []);
    assert.equal(result.changes[0].confirmMatch, "Board C");
    assert.deepEqual(result.changes[0].sharedSuites, ["Board F"]);
    assert.deepEqual(w.file(), saved);
    assert.deepEqual(w.load([input()]).problems, []);
    w.col.suites[1].name = "Board G";
    const replay = w.load([input()]);
    assert.deepEqual(replay.problems, []);
    assert.deepEqual(actions(replay), ["Board G unchanged"]);
    assert.deepEqual(approvedSuites(w), ["Board F"]);
});
test("a longer matching board history outranks a renamed destination with a displaced ID", () => {
    const w = world(), q = signedManual("Template");
    const peer = () => file({ ...w.file(), id: "peer", suites: [
        { id: "c", name: "Board C", project: M.record(q) },
    ] }, "peer.json", "collection");
    const supply = { id: "c", name: "Supply", draft: draft("psu") };
    w.load([file({ ...w.file(), suites: [supply] }, "base.json", "collection")]);
    assert.deepEqual(w.load([peer()]).problems, []);
    w.col.suites[1].name = "Board F";
    w.col = C.expect(w.col, ["Board C"]);
    M.apply(q, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Only C" });
    w.col.suites[2].project = "other";
    w.projects.set("other", structuredClone(q));
    M.apply(q, { type: "reopen", id: 1 });
    const result = w.load([peer()]);
    assert.deepEqual(result.problems, []);
    assert.deepEqual(actions(result), ["Board C updated"]);
    assert.deepEqual(approvedSuites(w), ["Board F"]);
});
test("a longer matching board history outranks two IDs at the common template", () => {
    for (const reverse of [true, false]) for (const keyed of [true, false]) {
        const w = world(), signed = signedManual("Template");
        const base = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const a = structuredClone(base);
        M.apply(a, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text: "Local A" });
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "peer.json" });
        const local = [{ id: "s1", name: "Board A", project: M.record(a) },
            { id: "s2", name: "Board C", project: M.record(base) }];
        assert.deepEqual(w.load([input({ ...w.file(), suites: local })]).problems, []);
        review(a);
        const suites = [{ id: "s1", name: "Board B", project: M.record(base) },
            { id: "s2", name: "Board A", project: M.record(a) }];
        const copy = { ...w.file(), id: "peer", suites };
        if (keyed) for (const row of suites) {
            (copy.entries ??= {})[row.id] = row.project;
            delete row.project;
        }
        if (reverse) suites.reverse();
        for (let i = 0; i < 2; i++) {
            const result = w.load([input(copy)]);
            assert.deepEqual(result.problems, []);
            assert.ok(!result.changes.some((c) => c.confirmMatch === "Board C"));
            assert.deepEqual(w.col.suites.map((s) => s.name), ["Board A", "Board C", "Board B"]);
            assert.deepEqual(w.project("Board A").events, a.events);
            for (const name of ["Board B", "Board C"]) assert.deepEqual(w.project(name).events, base.events);
            assert.deepEqual(approvedSuites(w), ["Board A"]);
        }
    }
});
for (const local of ["finding", "approval"]) for (const peer of ["template", "finding", "approval"])
test("a peer template cannot conceal the co-listed board's divergent work · " + local + " / " + peer, () => {
    for (const reverse of [true, false]) for (const keyed of [true, false]) for (const prior of [false, true]) {
        const w = world(), signed = signedManual("Template");
        const base = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "peer.json" });
        const a = structuredClone(base);
        if (prior) M.apply(a, { type: "evidence", id: 1, actor: "Jo", kind: "Finding", text: "Specific to A" });
        const incoming = structuredClone(a);
        review(incoming);
        if (local === "approval") review(a, 1, "Lee");
        else M.apply(a, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text: "Local only" });
        const saved = { id: "s1", name: "Board A", project: M.record(a) };
        assert.deepEqual(w.load([input({ ...w.file(), suites: [saved] })]).problems, []);
        if (peer === "finding") M.apply(base, { type: "evidence", id: 1, actor: "Pat", kind: "Finding", text: "Board B only" });
        if (peer === "approval") review(base, 1, "Pat");
        const suites = [{ id: "s1", name: "Board B", project: M.record(base) },
            { id: "s2", name: "Board A", project: M.record(incoming) }];
        const copy = { ...w.file(), id: "peer", suites };
        if (keyed) for (const row of suites) {
            (copy.entries ??= {})[row.id] = row.project;
            delete row.project;
        }
        if (reverse) suites.reverse();
        for (let i = 0; i < 2; i++) {
            const result = w.load([input(copy)]);
            assert.equal(result.problems.length, 1);
            assert.equal(result.problems[0].file, keyed ? "s2" : "Board A");
            assert.match(result.problems[0].message, /Both copies.*review work\. The one here was kept/);
            assert.deepEqual(w.col.suites.map((s) => s.name), ["Board A", "Board B"]);
            assert.deepEqual(w.project("Board A").events, a.events);
            assert.deepEqual(w.project("Board B").events, base.events);
            assert.deepEqual(approvedSuites(w), []);
        }
        const restored = world();
        assert.deepEqual(restored.load([input(w.file())]).problems, []);
        assert.deepEqual(restored.file().suites, w.file().suites);
        const listed = restored.col.suites.map((s) => ({ ...s, project: restored.projects.get(s.project) }));
        const tests = C.sheets(restored.col, listed).find((s) => s.name === "Tests").rows;
        assert.deepEqual(tests.slice(1).map((r) => [r[0], r.includes("Lee"), r.includes("Pat"), r.includes("Mel")]),
            [["Board A", local === "approval", false, false], ["Board B", false, peer === "approval", false]]);
    }
});
for (const action of ["sign", "withdraw"])
test("a fork on a renamed board cannot extend a sibling's shorter history · " + action, () => {
    for (const rename of ["shifted", "swapped", "removed"]) for (const reverse of [true, false])
    for (const keyed of [true, false]) {
        const w = world(), signed = signedManual("Template");
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "copy.json" });
        const base = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const board = structuredClone(base);
        const finding = (p, text) => M.apply(p, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text });
        finding(board, "Board A only");
        if (action === "withdraw") review(board);
        const suites = [{ id: "u0", name: "Board A", project: M.record(board) },
            { id: "u1", name: "Board B", project: M.record(base) }];
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        const copy = { ...w.file(), id: "copy" };
        finding(w.project("Board A"), "Local change");
        const saved = w.file();
        if (action === "withdraw") M.apply(board, { type: "reopen", id: 1 });
        else review(board);
        copy.suites[0].project = M.record(board);
        copy.suites[0].name = "Board B";
        if (rename === "removed") copy.suites.pop();
        else copy.suites[1].name = rename === "shifted" ? "Board C" : "Board A";
        if (keyed) for (const row of copy.suites) {
            (copy.entries ??= {})[row.id] = row.project;
            delete row.project;
        }
        if (reverse) copy.suites.reverse();
        for (let i = 0; i < 2; i++) {
            const result = w.load([input(copy)]);
            assert.equal(result.problems.length, 1, JSON.stringify({ rename, reverse, keyed, i }));
            assert.match(result.problems[0].message, /Both copies.*contain.*review work\. The one here was kept/);
            assert.deepEqual(w.file().suites, saved.suites);
            assert.deepEqual(approvedSuites(w), action === "withdraw" ? ["Board A"] : []);
        }
    }
});
test("the confirmation identifies the backup entry inside the collection file", () => {
    const w = world(C.expect(C.create("Rack"), ["CH 1-4 V range"]));
    const label = "CH 1, 4 V range.review.json";
    const data = { ...w.file(), backups: { [label]: M.record(signedManual("Other Name")) } };
    const result = w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
    assert.deepEqual(result.problems, []);
    assert.equal(result.changes[0].confirmMatch, "CH 1-4 V range");
    assert.equal(result.changes[0].sourceFile, "rack.json · " + label);
});
test("an explicit suite ID in a draft dictionary needs no filename confirmation", () => {
    for (const id of ["s-1", "100", "s-1.json", "100.JSON", "x.review.json"]) for (const name of ["Power rails", "CH 1, 4 V range"]) {
        const w = world(C.expect(C.create("Rack"), [name]));
        w.col.suites[0].id = id;
        const data = { ...w.file(), drafts: { [id]: draft("rails-v2") } };
        const input = { ...files.open(Buffer.from(JSON.stringify(data))), file: "rack.json" };
        const result = w.load([input]);
        assert.deepEqual(result.problems, []);
        assert.deepEqual(result.without, []);
        assert.equal(result.changes[0].confirmMatch, undefined);
        assert.equal(w.col.suites[0].key, "rails-v2");
        assert.equal(w.load([input]).changes[0].confirmMatch, undefined);
        // A file can have the same stem as a suite ID. It is not a
        // literal ID, and a similarly named suite elsewhere may differ.
        const viaFile = { ...data, drafts: { [id + ".review.json"]: draft("rails-v2") } };
        const opened = files.open(Buffer.from(JSON.stringify(viaFile)));
        const fresh = world();
        const fromFile = fresh.load([{ ...opened, file: "rack.json" }]);
        assert.equal(fromFile.changes[0].confirmMatch, name);
        const other = world(C.expect(C.create("Other"), [name.toUpperCase()]));
        const across = other.load([input]);
        assert.equal(across.changes[0].confirmMatch, name.toUpperCase());
    }
});
for (const dictionary of [false, true])
test("confirm a draft placed by its filename alone · " + (dictionary ? "dictionary" : "folder"), () => {
    const title = "CH 1-4 V range", filename = "CH 1, 4 V range.review.json";
    const listing = () => world(C.expect(C.create("Rack"), [title]));
    const input = (w, id) => {
        if (!dictionary) return file(draft(id), "folder/" + filename);
        const data = { ...w.file(), drafts: { [filename]: draft(id) } };
        return { ...files.open(Buffer.from(JSON.stringify(data))), file: "rack.json" };
    };
    for (const id of ["ch-1-and-4-v-range", "range-b", "ch-1-4-v-range"]) {
        const w = listing();
        const first = input(w, id);
        const result = w.load([first]);
        assert.deepEqual(result.problems, []);
        assert.deepEqual(result.without, []);
        const inferred = id !== "ch-1-4-v-range";
        assert.equal(result.changes[0].confirmMatch, inferred ? title : undefined);
        if (inferred) {
            assert.ok(result.changes[0].sourceFile.includes(first.file));
            assert.ok(result.changes[0].sourceFile.includes(filename));
        }
        assert.equal(w.load([first]).changes[0].confirmMatch, undefined);
        if (!dictionary) assert.equal(listing().load([first], 0).changes[0].confirmMatch, undefined);
        const signed = structuredClone(w.project(title));
        review(signed);
        const continuation = w.load([manualBackup(signed)]);
        assert.deepEqual(continuation.problems, []);
        assert.equal(continuation.changes[0].confirmMatch, undefined);
        assert.deepEqual(approvedSuites(w), [title]);
    }
});
test("an exact project title with a different draft ID still checks an ambiguous rating", () => {
    const title = "CH 1, 4 V range";
    const project = M.project(title);
    M.apply(project, { type: "import", data: draft("ch-1-4-v-range") });
    const w = world(C.expect(C.create("Rack"), [title]));
    const first = w.load([manualBackup(project)]);
    assert.equal(first.changes[0].confirmMatch, title);
    assert.equal(w.load([manualBackup(project)]).changes[0].confirmMatch, undefined);
});
test("a draft from a list-like suite needs confirmation when the destination looks like a range", () => {
    const name = "CH 1-4 V range", source = "CH 1, 4 V range", id = "ch-1-4-v-range";
    const w = world(C.expect(C.create("Rack"), [source]));
    w.load([file(draft(id))]);
    for (const input of [file(w.file(), "rack.json", "collection"), file(M.record(w.project(source)), "backup.json", "backup")]) {
        const destination = world(C.expect(C.create("Rack"), [name]));
        const result = destination.load([input]);
        assert.deepEqual(result.problems, []);
        assert.equal(result.changes[0].confirmMatch, name);
        assert.equal(destination.load([input]).changes[0].confirmMatch, undefined);
    }
});
test("signed channels can share a label without taking a range draft", () => {
    for (const first of ["CH 1-", "CH [1]-", "CH 1 (-)"]) for (const second of ["2-", "[2]-", "2 (-)"])
        for (const separator of [" / ", " & ", ", ", "; "]) {
            const name = first + separator + second;
            const w = world(C.expect(C.create("Rack"), [name]));
            assert.deepEqual(w.load([file(draft("ch-1-_2-"))]).without, [name]);
            assert.deepEqual(w.load([file(draft("ch-1-_and-2-"))]).without, []);
        }
    for (const end of ["2+", "2 (-)", "2 (+)", "[2]-", "2B-"])
        assert.equal(files.plain("CH 1- / " + end), files.plain("CH 1- and " + end), end);
    assert.equal(files.plain("AIN1- / -3.3 V"), files.plain("AIN1- -3.3 V"));
    assert.equal(files.plain("AIN1-/5V"), files.plain("AIN1- 5V"));
    assert.equal(files.plain("CH 1- / 2 V"), files.plain("CH 1 (-) 2 V"));
});
test("numbered pins and signed measurements retain selection separators", () => {
    for (const [first, second] of [["5 V", "- 12 V"], ["5 V", "+ 12 V"], ["AIN1-", "AIN2-"],
        ["AIN1+", "AIN2+"], ["AIN1 (-)", "AIN2 (-)"], ["100 uA", "200 mA"],
        ...["uA", "uV", "us", "uF"].map((unit) => ["100 " + unit, "200 " + unit])]) {
        const list = files.plain(first + " and " + second.replace("- ", "−").replace("+ ", "+"));
        for (const separator of [" / ", " & ", ", ", "; "]) {
            const name = first + separator + second;
            assert.equal(files.plain(name), list, name);
            assert.notEqual(files.plain(name), files.plain(first + " – " + second.replace("- ", "-")), name);
        }
    }
    assert.equal(files.plain("AIN1-/3.3 V"), files.plain("AIN1- 3.3 V"));
    assert.equal(files.plain("AIN1-, 3.3 V"), files.plain("AIN1- 3.3 V"));
});
test("spacing around a slash preserves signed pairs", () => {
    for (const left of ["D+", "VIN-", "AIN[1]+", "J1-2+", "VIN(+)", "VIN (-)", "AIN[1]", "Load 50%",
        "PSU (5V)", "CS#", "Rev.", 'Fixture "A"', "Fixture ‘A’", "Fixture “A”"])
        for (const right of ["CS", "D-", "AIN[1]-", "J1-2-", "VIN(-)"]) {
            const name = left + "/" + right, low = left + " /" + right;
            for (const spaced of [left + " / " + right, left + "/ " + right]) {
                assert.equal(files.plain(name), files.plain(spaced), name);
                assert.equal(C.expect(C.create("Pair"), [name, spaced, low]).suites.length, 2, name);
            }
            assert.notEqual(files.plain(name), files.plain(low), low);
        }
    for (const start of ["", "(", " [", " “", ' "', "Trip:", "Trip=", "Gate / ", "Gate/", "Gate → "])
        assert.notEqual(files.plain(start + "/CS"), files.plain(start + "CS"), start);
});
for (const [title, id] of [['Fixture "A" - 5 V', "fixture-a-5-v"], ["CH 1 & 4", "ch-1-and-4"], ["CH [1] & [4]", "ch-1-and-4"], ["CH 1, 4", "ch-1-and-4"], ["Power Supply - 5 V", "power-supply-5-v"], ["PSU — 5 V", "psu-5-v"],
    ["Over- and under-voltage", "over-and-under-voltage"], ["Input- or output-stage", "input-or-output-stage"],
    ["Over- and undervoltage", "over-and-undervoltage"], ["Pre- & post-test", "pre-post-test"]])
test("title separators match the corresponding draft ID · " + title, () => {
    for (const [listed, incoming] of [[title, id], [id, title]]) {
        const w = world(C.expect(C.create("Audit"), [listed]));
        assert.deepEqual(C.expect(w.col, [incoming]).suites.map((s) => s.name), [listed]);
        w.load([file(draft(id), id + ".json")]);
        assert.deepEqual(w.col.suites.map((s) => [s.name, s.key]), [[listed, id]]);
    }
    assert.notEqual(files.plain("PSU - 5 V"), files.plain("PSU -5 V"));
    assert.equal(files.plain("PSU (– 5 V)"), files.plain("PSU -5 V"));
});
test("a separated fixture number matches an ID without dropping signal markers or ratings", () => {
    for (const [name, key, matches] of [
        ["Fixture #2", "fixture-2", true], ["Fixture #12", "fixture-2", false],
        ["Bank 2 #5", "bank-2-5", true], ["Bank 2 #5", "bank-2-to-5", false],
        ["CS#", "CS", false], ["CS#2", "CS2", false], ["Load 5%", "Load 5", false],
    ]) {
        assert.equal(files.plain(name) === files.plain(key), matches, name);
    }
    for (const packed of [false, true]) {
        const w = world(C.expect(C.create("Rack"), ["Fixture #2"]));
        const [slot] = w.col.suites;
        const data = draft("fixture-2");
        const input = packed ? file({ ...w.file(), suites: [{ id: slot.id, name: slot.name, draft: data }] },
            "rack.json", "collection") : file(data, "fixture-2.json");
        const result = w.load([input]);
        assert.deepEqual(result.problems, []);
        assert.deepEqual(result.without, []);
        assert.deepEqual(w.col.suites.map((s) => [s.id, s.name, s.key]), [[slot.id, slot.name, data.project]]);
        assert.deepEqual(actions(w.load([input])), ["Fixture #2 unchanged"]);
    }
});
test("signs, decimals and number groups keep suite names apart", () => {
    const fractions = ["PSU .5V", "PSU 5V", "PSU -.5V", "PSU -5V", "PSU (.5 V)", "Rev.5"];
    const [half, , minus] = C.expect(C.create("Audit"), fractions).suites.map((s) => s.name);
    assert.deepEqual([half, minus], ["PSU .5V", "PSU -.5V"]);
    assert.deepEqual(
        C.expect(C.create("Audit"), [...fractions, "rev 5"]).suites.map((s) => s.name),
        fractions.filter((n) => n !== "PSU (.5 V)"),
    );
    const v = world(C.expect(C.create("Audit"), ["PSU 5V", "PSU -5V", "PSU .5V", "PSU -.5V"]));
    v.load([file(draft("half", (d) => (d.project = "x")), "psu .5v.json")]);
    assert.deepEqual(v.col.suites.filter((s) => s.project).map((s) => s.name), ["PSU .5V"]);
    v.load([file(draft("y"), "PSU -.5 V.review.json")]);
    assert.deepEqual(v.col.suites.filter((s) => s.project).map((s) => s.name), ["PSU .5V", "PSU -.5V"]);
    const names = ["PSU 1.5V", "PSU 15V", "PSU +12 V", "PSU -12 V", "PSU 12 V", "Rev 1-2", "Load 5%", "Load 5"];
    const skipped = [];
    const col = C.expect(C.create("Audit"), [...names, "psu_1.5v", "Rev 1 2"], skipped);
    assert.deepEqual(col.suites.map((s) => s.name), names);
    assert.deepEqual(skipped, [["psu_1.5v", "PSU 1.5V"], ["Rev 1 2", "Rev 1-2"]]);
    const w = world(col);
    w.load([file(draft("psu-15v"), "psu-15v.review.json")]);
    const marked = ["CS low", "/CS low", "!CS low", "\\\\CS low"];
    assert.deepEqual(C.expect(C.create("Audit"), [...marked, "(CS) low", "/cs-low", "I/O", "I O", "Rack / PSU", "Rack PSU"]).suites.map((s) => s.name), [...marked, "I/O", "Rack / PSU"]);
    const loaded = () => w.col.suites.filter((s) => s.project).map((s) => s.name);
    assert.deepEqual(loaded(), ["PSU 15V"]);
    w.load([file(draft("psu-1.5v"), "psu-1.5v.review.json")]);
    assert.deepEqual(loaded(), ["PSU 1.5V", "PSU 15V"]);
});
test("a file never guesses between two suites with similar names", () => {
    const col = C.expect(C.create("Audit"), ["Bench A", "Bench B"]);
    col.suites[1].name = "bench-a";
    const w = world(col);
    assert.match(w.load([file(draft("bench_a"))]).problems[0].message, /More than one suite.*“Bench A”, “bench-a”/);
    assert.deepEqual(actions(w.load([file(draft("other"), "bench-a.json")])), ["bench-a new"]);
});
test("a collection file never guesses between two suites with similar names", () => {
    const col = C.expect(C.create("Audit"), ["Bench A", "Bench B", "Bench C"]);
    col.suites[1].name = "bench-a";
    const w = world(col);
    const suites = [
        { id: "s1", name: "bench_a", draft: draft("bench_a") },
        { id: "s2", name: "Bench C", draft: draft("bench-c") },
    ];
    const r = w.load([file({ ...w.file(), id: "other", suites }, "all.json", "collection")]);
    assert.deepEqual(r.problems.map((x) => x.file), ["bench_a"]);
    assert.match(r.problems[0].message, /More than one suite.*“Bench A”, “bench-a”/);
    assert.deepEqual(w.col.suites.map((s) => [s.name, !!s.project]), [["Bench A", false], ["bench-a", false], ["Bench C", true]]);
    // Two manual suites can even share one name.
    const manual = M.project("Same");
    M.apply(manual, { type: "add", names: ["By hand"], group: "Own" });
    const two = world(C.expect(C.create("Audit"), ["One", "Two"]));
    for (const s of two.col.suites) s.name = "Same";
    const same = [{ id: "s1", name: "Same", project: M.record(manual) }];
    assert.match(
        two.load([file({ ...two.file(), id: "other", suites: same }, "all.json", "collection")]).problems[0].message,
        /More than one suite.*“Same”, “Same”/,
    );
    assert.equal(two.projects.size, 0);
});
test("an ambiguous expected name in a collection is reported even without a draft", () => {
    const expected = { id: "s1", name: "bench_a" };
    const spare = { id: "s2", name: "Spare", draft: draft("spare") };
    for (const suites of [[expected], [expected, spare], [spare, expected]]) {
        const w = world(C.expect(C.create("Audit"), ["Bench A", "Bench B"]));
        w.load([file(draft("first"))], 0);
        w.load([file(draft("second"))], 1);
        w.col.suites[1].name = "bench-a";
        for (const p of w.projects.values()) review(p);
        const before = w.file().suites;
        const input = file({ ...world().file(), suites }, "rack.json", "collection");
        const r = w.load([input]);
        assert.deepEqual(r.problems.map((p) => p.file), ["bench_a"]);
        assert.match(r.problems[0].message, /More than one suite.*“Bench A”, “bench-a”/);
        assert.deepEqual(actions(r), suites.includes(spare) ? ["Spare new"] : []);
        assert.deepEqual(w.file().suites.slice(0, 2), before);
        assert.deepEqual(approvedSuites(w), ["Bench A", "bench-a"]);
    }
});
test("loose drafts in a collection file keep signs and decimals apart", () => {
    const open = (names, ...ids) => {
        const data = { ...world().file(), suites: names.map((name, i) => ({ id: "s" + i, name })), drafts: ids.map((id) => draft(id)) };
        const w = world();
        w.load([file(files.open(Buffer.from(JSON.stringify(data))).data, "all.json", "collection")]);
        return w.col.suites.map((s) => [s.name, s.key]);
    };
    assert.deepEqual(open(["PSU 1.5V", "PSU 15V"], "psu-15v", "psu-1.5v"), [["PSU 1.5V", "psu-1.5v"], ["PSU 15V", "psu-15v"]]);
    assert.deepEqual(open(["Bench A", "bench-a"], "bench_a").slice(0, 2), [["Bench A", null], ["bench-a", null]]);
});
test("a collection file from a newer app says so before anything else", () => {
    assert.throws(() => C.read({ format: world().file().format, level: M.level + 1, suites: null }), /needs version/);
});
test("a suite entry with a draft and a backup loads neither and says so", () => {
    const w = world();
    w.load([file(draft("psu"))]);
    review(w.project("psu"));
    const backup = M.record(w.project("psu"));
    for (const extra of [{ draft: draft("psu"), backup }, { backup, draft: draft("psu") }, { draft: draft("psu"), project: backup }, { a: draft("a"), b: draft("b") }]) {
        const data = { ...w.file(), suites: [{ id: "one", name: "One", ...extra }, { id: "two", name: "Two", draft: draft("two") }], drafts: { "one.json": draft("one") } };
        const { kind, data: opened } = files.open(Buffer.from(JSON.stringify(data)));
        const target = world();
        const r = target.load([file(opened, "all.json", kind)]);
        assert.deepEqual(r.problems.map((p) => p.file), ["One"]);
        assert.match(r.problems[0].message, new RegExp("more than one draft or backup.*" + Object.keys(extra).join(", ")));
        assert.equal(target.col.suites.find((s) => s.name === "One").project, null);
        assert.equal(target.project("Two").tests[0].key.split("/")[0], "two");
    }
});
for (const manual of [false, true]) for (const copy of [false, true])
test("multiple payloads cannot rename a separately listed review · manual " + manual + " copy " + copy, () => {
    for (const sibling of manual ? [false, true] : [false])
    for (const reverse of [false, true]) for (const independent of [false, true]) {
        const w = world();
        if (manual) w.load([manualBackup(signedManual("PSU"))]);
        else {
            w.load([file(draft("psu"))]);
            review(w.project("psu"));
        }
        const [local] = w.col.suites;
        local.name = "PSU original";
        if (sibling) {
            const restored = { ...structuredClone(w.project(local.name)), name: "PSU (copy)" };
            assert.deepEqual(w.load([manualBackup(restored)]).problems, []);
        }
        const signed = sibling && !copy ? [local.name, "PSU (copy)"] : [local.name];
        const saved = w.file(), edited = new Date(Date.parse(saved.edited) + 1000).toISOString();
        const name = independent ? "PSU Original" : "DC supply";
        const revised = structuredClone(w.project(local.name));
        M.apply(revised, { type: "reopen", id: 1 });
        const open = (bad) => {
            const suites = [{ id: independent ? "external" : local.id, name },
                { id: "other", name: "Replacement",
                    ...(bad || manual ? { project: M.record(revised) } : {}),
                    ...(manual ? bad && { old: saved.suites[0].project } :
                        { draft: draft("psu", (d) => d.tests[0].configuration = "Revised") }) }];
            if (reverse) suites.reverse();
            return files.open(Buffer.from(JSON.stringify({ ...saved, edited, suites }))).data;
        };
        const incoming = open(true);
        const target = copy ? world({ ...C.read(incoming), id: "copy" }) : w;
        const data = copy ? C.fill(incoming, w.col, w.projects).data : incoming;
        const result = target.load([file(data, "rack.json", "collection")]);
        assert.equal(result.problems.length, 1);
        assert.match(result.problems[0].message, /more than one draft or backup.*project/);
        assert.deepEqual(approvedSuites(target), signed);
        assert.deepEqual(result.without, []);
        assert.equal(target.col.suites.length, signed.length);
        assert.deepEqual(w.file().suites, saved.suites);
        const restored = world();
        assert.deepEqual(restored.load([file(target.file(), "saved.json", "collection")]).problems, []);
        assert.deepEqual(approvedSuites(restored), signed);
        if (copy) continue;
        assert.deepEqual(w.col.suites[0].pendingName, { name, edited });
        const retry = w.load([file(open(false), "rack.json", "collection")]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, []);
        if (manual) assert.deepEqual(w.project(name).events, revised.events);
        else assert.equal(w.project(name).tests[0].config, "Revised");
        assert.deepEqual(approvedSuites(w), sibling ? ["PSU (copy)"] : []);
    }
});
test("competing loose drafts and backups in one manifest leave only the real listings", () => {
    const signed = M.project("psu");
    M.apply(signed, { type: "import", data: draft("psu") });
    review(signed);
    const backup = M.record(signed);
    const revised = draft("psu", (d) => d.tests[0].configuration = "Revised");
    for (const id of ["s1", "psu"]) for (const array of [false, true]) {
        for (const [listed, loose] of [
            [{ project: backup }, [revised]], [{ draft: revised }, [backup]], [{}, [draft("psu"), revised]],
            [{}, [backup, revised]], [{}, [revised, backup]],
        ]) {
            const entries = array ? loose : Object.fromEntries(loose.map((x, i) => [i ? "update.json" : "PSU.json", x]));
            const suites = [{ id, name: "PSU", ...listed }, { id: "meter", name: "Meter", draft: draft("meter") }];
            const data = { ...world().file(), suites, entries };
            const input = { file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) };
            const w = world();
            const r = w.load([input]);
            assert.deepEqual(actions(r), ["Meter new"]);
            assert.deepEqual(r.without, ["PSU"]);
            assert.equal(r.problems.length, 1);
            assert.match(r.problems[0].message, /more than one draft or backup.*psu/i);
            assert.deepEqual(w.col.suites.map((s) => s.name), ["PSU", "Meter"]);
            assert.deepEqual(approvedSuites(w), []);
            const restored = world();
            const again = restored.load([file(w.file(), "saved.json", "collection")]);
            assert.deepEqual(again.problems, []);
            assert.deepEqual(again.without, ["PSU"]);
            assert.deepEqual(approvedSuites(restored), []);
        }
    }
});
for (const direct of [true, false]) test("competing entries include " +
    (direct ? "backups assigned by ID" : "files set aside for name conflicts"), () => {
    const p = M.project("PSU");
    M.apply(p, { type: "import", data: draft("psu") });
    review(p);
    const backup = M.record(p);
    const revised = draft("psu", (d) => d.tests[0].configuration = "Revised");
    for (const reverse of [false, true]) for (const array of direct ? [true, false] : [false])
        for (const [listed, loose] of [[{ draft: revised }, backup], [{ project: backup }, revised]]) {
            const first = { id: "s1", name: "PSU", ...listed };
            const second = { id: direct ? "psu" : "s2", name: "PSU rev B" };
            const suites = reverse ? [second, first] : [first, second];
            suites.push({ id: "meter", name: "Meter", draft: draft("meter") });
            const entries = array ? [loose] : { "PSU rev B.json": loose };
            const data = { ...world().file(), suites, entries };
            const input = { file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) };
            if (!direct) assert.equal(input.data.unplaced.length, 1);
            const w = world();
            const r = w.load([input]);
            assert.deepEqual(actions(r), ["Meter new"]);
            assert.deepEqual(r.without, suites.slice(0, 2).map((s) => s.name));
            assert.equal(r.problems.length, 1);
            assert.match(r.problems[0].message, /more than one draft or backup.*psu/i);
            assert.deepEqual(approvedSuites(w), []);
            const restored = world();
            const again = restored.load([file(w.file(), "saved.json", "collection")]);
            assert.deepEqual(again.problems, []);
            assert.deepEqual(again.without, r.without);
            assert.deepEqual(approvedSuites(restored), []);
        }
});
test("colliding entries leave unrelated filename errors and valid siblings intact", () => {
    const signed = M.project("PSU");
    M.apply(signed, { type: "import", data: draft("psu") });
    review(signed);
    for (const invalid of [false, true]) for (const reverse of [false, true]) {
        const w = world();
        const suites = [
            { id: "a", name: "PSU", project: M.record(signed) },
            { id: "b", name: "Meter", draft: draft("meter") },
            { id: "c", name: "Signal" }, { id: "d", name: "Scope" },
        ];
        const revision = draft("psu");
        if (invalid) revision.tests = null;
        const filesByName = [["Meter.json", revision], ["Scope.json", draft("signal")]];
        const entries = Object.fromEntries(reverse ? filesByName.reverse() : filesByName);
        const data = { ...world().file(), suites, entries };
        const input = { file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) };
        assert.equal(input.data.unplaced.length, 2);
        const r = w.load([input]);
        assert.equal(r.problems.length, 2);
        assert.match(r.problems.find((x) => x.file === "Scope.json").message, /fits “Scope” but its contents fit “Signal”/);
        if (invalid) assert.match(r.problems.find((x) => x.file === "Meter.json").message, /tests/);
        else assert.match(r.problems.find((x) => x.file === "rack.json").message, /more than one draft or backup.*psu/);
        assert.deepEqual(approvedSuites(w), invalid ? ["PSU"] : []);
        assert.ok(w.project("Meter"));
    }
});
test("a stored suite cannot recover a competing backup from a filename conflict", () => {
    const w = world();
    const suite = { id: "s1", name: "PSU" };
    const p = M.project("PSU old");
    M.apply(p, { type: "import", data: draft("psu") });
    w.load([manualCollection("local", { ...suite, project: structuredClone(M.record(p)) })]);
    const before = w.file().suites[0];
    review(p);
    const suites = [suite,
        { id: "s2", name: "PSU old", draft: draft("psu", (d) => d.tests[0].configuration = "Revised") },
        { id: "meter", name: "Meter", draft: draft("meter") }];
    const data = { ...world().file(), suites, entries: { "PSU.json": M.record(p) } };
    const input = { file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) };
    assert.equal(input.data.unplaced.length, 1);
    const r = w.load([input]);
    assert.deepEqual(actions(r), ["Meter new"]);
    assert.equal(r.problems.length, 1);
    assert.match(r.problems[0].message, /more than one draft or backup.*psu/);
    assert.deepEqual(w.file().suites[0], before);
    assert.deepEqual(approvedSuites(w), []);
});
test("refusing competing entries preserves a renamed local review and allows a corrected retry", () => {
    const signed = M.project("PSU");
    M.apply(signed, { type: "import", data: draft("psu") });
    review(signed);
    const continued = structuredClone(signed);
    M.apply(continued, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Follow up" });
    const changed = draft("psu", (d) => d.tests[0].configuration = "Revised");
    const local = { id: "local", name: "PSU rev B", project: M.record(signed) };
    for (const array of [false, true]) for (const backup of [false, true]) for (const id of ["local", "s1", "psu"]) {
        const w = world();
        w.load([manualCollection("stored", structuredClone(local))]);
        const listed = backup ? { project: M.record(continued) } : { draft: changed };
        const loose = backup ? changed : M.record(continued);
        const data = { ...world().file(), suites: [{ id, name: "PSU", ...listed }] };
        const load = (data) => w.load([{ file: "incoming.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        const before = w.file();
        const result = load({ ...data, entries: array ? [loose] : { "PSU.json": loose } });
        assert.equal(result.problems.length, 1);
        assert.match(result.problems[0].message, /more than one draft or backup.*psu/);
        assert.deepEqual(result.changes, []);
        assert.deepEqual(result.without, []);
        assert.deepEqual(w.file(), before);
        assert.deepEqual(approvedSuites(w), [local.name]);
        const corrected = load(data);
        assert.deepEqual(corrected.problems, []);
        assert.deepEqual(actions(corrected), [local.name + " updated"]);
        assert.equal(w.col.suites.length, 1);
        assert.deepEqual(approvedSuites(w), backup ? [local.name] : []);
        if (backup) assert.deepEqual(w.project(local.name).events, continued.events);
        else assert.equal(w.project(local.name).tests[0].config, "Revised");
    }
});
for (const problem of ["competing", "invalid draft", "invalid backup"])
test("a refused loose entry cannot rename its separately listed signed suite · " + problem, () => {
    const w = world();
    w.load([file(draft("psu"))]);
    review(w.project("psu"));
    const [suite] = w.col.suites;
    suite.name = "PSU original";
    const before = w.file().suites[0];
    const revision = draft("psu", (d) => d.tests[0].configuration = "Revised");
    const edited = new Date(Date.parse(w.col.edited) + 1000).toISOString();
    const name = "DC supply";
    const data = { ...w.file(), edited, suites: [{ id: suite.id, name }] };
    const load = (entries) => w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify({ ...data, entries }))) }]);
    const refused = load(problem === "competing" ? [revision, before.project] :
        problem === "invalid draft" ? [{ ...revision, tests: null }] : [{ ...before.project, level: 99 }]);
    assert.equal(refused.problems.length, 1);
    assert.deepEqual(w.file().suites[0], before);
    assert.deepEqual(approvedSuites(w), [before.name]);
    assert.deepEqual(w.col.suites[0].pendingName, { name, edited });
    const retry = load([revision]);
    assert.deepEqual(retry.problems, []);
    assert.deepEqual(actions(retry), [name + " updated"]);
    assert.deepEqual(approvedSuites(w), []);
});
for (const kind of ["bare", "damaged", "packed"])
test("ambiguous inbound labels cannot rename a signed suite · " + kind, () => {
    for (const reverse of [false, true]) {
        const w = world();
        w.load([file(draft("psu"))]);
        review(w.project("psu"));
        w.col.suites[0].name = "DC supply";
        const saved = w.file();
        const suites = [{ id: "ext-1", name: "DC Supply" }, { id: "ext-2", name: "DC-Supply" }];
        const bad = { ...draft("psu"), tests: null };
        if (kind === "packed") suites.push({ id: "ext-3", name: "Power", draft: bad });
        if (reverse) suites.reverse();
        const load = (suites, entries, offset) => {
            const edited = new Date(Date.parse(saved.edited) + offset).toISOString();
            const data = { ...saved, edited, suites: [...suites, { id: "spare", name: "Spare", draft: draft("spare") }], entries };
            return w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        };
        const refused = load(suites, kind === "damaged" ? [bad] : [], 1000);
        assert.deepEqual(approvedSuites(w), ["DC supply"]);
        assert.deepEqual(w.file().suites[0], saved.suites[0]);
        assert.deepEqual(actions(refused), ["Spare new"]);
        assert.deepEqual(refused.without, []);
        assert.ok(refused.problems.some((p) => /more than one suite/i.test(p.message)));
        if (kind !== "bare") assert.ok(refused.problems.some((p) => /tests/i.test(p.message)));
        const restored = world();
        assert.deepEqual(restored.load([file(w.file(), "saved.json", "collection")]).problems, []);
        assert.deepEqual(approvedSuites(restored), ["DC supply"]);
        const changed = draft("psu", (d) => d.tests[0].configuration = "Revised");
        const retry = load([{ id: saved.suites[0].id, name: "DC Supply", draft: changed }], [], 2000);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(approvedSuites(w), []);
        assert.deepEqual(w.col.suites.map((s) => s.name), ["DC Supply", "Spare"]);
    }
});
for (const kind of ["damaged", "misfiled", "version", "competing", "manual", "fork", "named fork"])
test("a refused loose record protects an independent listing until a corrected retry · " + kind, () => {
    for (const reverse of [false, true]) {
        const w = world();
        if (kind === "manual") w.load([manualBackup(signedManual("Power Supply"))]);
        else {
            w.load([file(draft("psu"))]);
            review(w.project("psu"));
        }
        const [local] = w.col.suites;
        local.name = "DC supply";
        const saved = w.file(), edited = new Date(Date.parse(saved.edited) + 1000).toISOString();
        const updated = structuredClone(w.project(local.name));
        M.apply(updated, { type: "reopen", id: 1 });
        const name = "DC Supply";
        const suites = [{ id: "ext-1", name }, { id: "ext-2", name: "Meter" }];
        if (reverse) suites.reverse();
        const load = (entries) => {
            const data = { ...saved, edited, suites, entries };
            return w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        };
        const refused = load(kind === "damaged" ? [{ ...draft("psu"), tests: null }] :
            kind === "misfiled" ? { "Meter.json": draft("psu") } :
            kind === "version" ? [{ ...M.record(updated), level: 99 }] :
            kind === "competing" ? { "a.json": draft("psu"), "b.json": draft("psu") } :
            kind.endsWith("fork") ? [{ ...M.record(forkManual(w.project(local.name))), name: kind === "fork" ? "Supply" : name }] :
            { "PSU.json": M.record(forkManual(w.project(local.name))) });
        assert.ok(refused.problems.length);
        assert.deepEqual(approvedSuites(w), [local.name]);
        assert.deepEqual(w.file().suites[0], saved.suites[0]);
        assert.deepEqual(w.col.suites[0].pendingName, { name, edited });
        const revision = draft("psu", (d) => d.tests[0].configuration = "Revised");
        const retry = load([kind === "manual" || kind === "version" ? M.record(updated) : revision]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(actions(retry), [name + " updated"]);
        assert.deepEqual(retry.without, ["Meter"]);
        assert.deepEqual(approvedSuites(w), []);
        assert.equal(w.col.suites[0].pendingName, undefined);
        const restored = world();
        assert.deepEqual(restored.load([file(w.file(), "saved.json", "collection")]).problems, []);
        assert.deepEqual(restored.file().suites, w.file().suites);
        assert.deepEqual(approvedSuites(restored), []);
    }
});
function repeatAfterRename(w, load) {
    w.col = JSON.parse(JSON.stringify(w.col));
    w.col.suites[0].name = "Bench supply";
    w.col.edited = new Date(Date.parse(w.col.edited) + 1000).toISOString();
    const before = w.file();
    const repeated = load();
    assert.deepEqual(repeated.problems, []);
    assert.deepEqual(repeated.without, []);
    assert.deepEqual(w.file(), before);
    const restored = world();
    assert.deepEqual(restored.load([file(w.file(), "saved.json", "collection")]).problems, []);
    assert.deepEqual(restored.file().suites, before.suites);
}
for (const kind of ["manual", "loose draft", "loose backup", "loose manual", "named draft", "named backup", "named manual"])
test("an accepted pairing survives a newer local name · " + kind, () => {
    for (const reverse of [false, true]) {
        const w = world();
        if (kind.includes("manual")) w.load([manualBackup(signedManual("Power Supply"))]);
        else {
            w.load([file(draft("psu"))]);
            review(w.project("psu"));
        }
        w.col.suites[0].name = reverse ? "DC Supply" : "DC supply";
        const saved = w.file(), edited = new Date(Date.parse(saved.edited) + 1000).toISOString();
        const revised = structuredClone(w.project(w.col.suites[0].name));
        M.apply(revised, { type: "reopen", id: 1 });
        const suites = [{ id: "ext-1", name: "DC Supply" }];
        const entries = [];
        if (kind === "manual") suites.push({ id: "ext-2", name: revised.name, project: M.record(revised) });
        else entries.push(kind.endsWith("draft") ? draft("psu", (d) => d.tests[0].configuration = "Changed") : M.record(revised));
        if (reverse) suites.reverse();
        const data = { ...saved, edited, suites, entries: kind.startsWith("named")
            ? { "DC Supply.json": entries[0] } : entries };
        const load = () => w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        const accepted = load();
        assert.deepEqual(accepted.problems, []);
        assert.deepEqual(accepted.without, []);
        assert.deepEqual(approvedSuites(w), []);
        repeatAfterRename(w, load);
        repeatAfterRename(w, load);
    }
});
for (const kind of ["bare", "damaged", "version"])
test("an empty ID cannot take a renamed manual continuation · " + kind, () => {
    const w = world(), signed = signedManual("Power Supply");
    w.load([manualBackup(signed)]);
    const [owner] = w.col.suites;
    owner.name = "DC supply";
    const saved = w.file(), revised = structuredClone(signed);
    M.apply(revised, { type: "reopen", id: 1 });
    const load = (project) => {
        const suites = [{ id: "ext", name: signed.name, project }];
        return w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify({ ...saved, suites }))) }]);
    };
    const empty = kind === "bare";
    const first = load(empty ? undefined : { ...M.record(revised), ...(kind === "version" ? { level: 99 } : { events: {} }) });
    assert.equal(first.problems.length, empty ? 0 : 1);
    assert.deepEqual(approvedSuites(w), [owner.name]);
    assert.deepEqual(first.without, empty ? [signed.name] : []);
    w.col = JSON.parse(JSON.stringify(w.col));
    const retry = load(M.record(revised));
    assert.deepEqual(retry.problems, []);
    assert.deepEqual(actions(retry), [owner.name + " updated"]);
    assert.deepEqual(retry.without, []);
    assert.deepEqual(w.col.suites.map((s) => s.id), [owner.id]);
    assert.deepEqual(w.project(owner.name).events, revised.events);
    assert.deepEqual(approvedSuites(w), []);
    const restored = world();
    assert.deepEqual(restored.load([file(w.file(), "saved.json", "collection")]).problems, []);
    assert.deepEqual(restored.file().suites, w.file().suites);
    assert.deepEqual(approvedSuites(restored), []);
});
for (const kind of ["local draft", "incoming draft", "long name", "unsupported"])
test("an unrelated manual history keeps its own listing · " + kind, () => {
    const orders = kind === "unsupported" ? ["alone", "first", "last"] :
        kind.endsWith("draft") ? ["listed", "alone", "standalone"] : ["listed"];
    for (const order of orders) {
        const w = world(), long = kind === "long name";
        const name = long ? "Power Supply " + "x".repeat(160) : "Power Supply";
        const local = signedManual(name, "2024-05-01T00:00:00.000Z");
        const other = signedManual(long ? name.slice(0, -1) + "y" : name, "2024-05-02T00:00:00.000Z");
        if (kind.endsWith("draft")) {
            const p = kind === "local draft" ? local : other;
            M.apply(p, { type: "import", data: draft("psu-b") });
        }
        M.apply(other, { type: "amend", item: "review", id: 1, name: "Lee", actor: "Lee" });
        const slot = { id: "ext", name: long ? files.suiteLabel(name).toLowerCase() : "Power Supply B" };
        const owner = { id: "local", name: files.suiteLabel(name), project: M.record(local) };
        const bad = kind === "unsupported";
        w.load([manualCollection("original", owner, ...(order === "listed" ? [slot] : []))]);
        const rename = order === "first" || order === "last";
        const label = rename ? "Power Supply Rev 2" : owner.name;
        const edited = new Date(Date.parse(w.col.edited) + 2000).toISOString();
        const load = (project) => {
            if (order === "standalone") return w.load([manualBackup(other)]);
            const rows = [{ ...slot, project }];
            if (rename) rows.push({ id: owner.id, name: label });
            if (order === "first") rows.reverse();
            return w.load([file({ ...w.file(), edited, suites: rows }, "peer.json", "collection")]);
        };
        if (bad) {
            const rejected = load({ ...M.record(other), level: 99 });
            assert.match(rejected.problems[0].message, /needs version 99/);
            assert.deepEqual(rejected.without, [slot.name]);
            assert.deepEqual(approvedSuites(w), [label]);
        }
        const result = load(M.record(other));
        assert.deepEqual(result.problems, []);
        if (order === "standalone") {
            assert.equal(w.col.suites.length, 2);
            assert.deepEqual(w.projects.get(w.col.suites[0].project).events, local.events);
            assert.deepEqual(w.projects.get(w.col.suites[1].project).events, other.events);
            continue;
        }
        assert.deepEqual(actions(result), [slot.name + " new"]);
        assert.deepEqual(result.without, []);
        assert.deepEqual(w.col.suites.map((s) => s.id), [owner.id, slot.id]);
        assert.deepEqual(w.project(label).events, local.events);
        assert.deepEqual(w.project(slot.name).events, other.events);
        assert.deepEqual(approvedSuites(w), [label]);
        const listed = w.col.suites.map((s) => ({ name: s.name, project: w.projects.get(s.project) }));
        const tests = C.sheets(w.col, listed).find((s) => s.name === "Tests").rows;
        assert.deepEqual(tests.filter((r) => r.includes("Lee")).map((r) => r[0]), [slot.name]);
    }
});
test("an empty ID is retired only after success and only while still empty", () => {
    for (const filled of [false, true]) for (const reverse of [false, true]) {
        const w = world(), signed = signedManual("Power Supply");
        const alias = { id: "ext", name: signed.name };
        w.load([manualCollection("peer", alias)]);
        const owner = { id: "local", name: "DC supply", project: M.record(signed) };
        w.load([manualCollection("work", alias, owner)]);
        const load = (p) => manualCollection("peer", { ...alias, project: M.record(p) });
        const before = w.file();
        assert.equal(w.load([load(forkManual(signed))]).problems.length, 1);
        assert.deepEqual(w.file(), before);
        const revised = structuredClone(signed);
        M.apply(revised, { type: "reopen", id: 1 });
        const meter = { id: filled ? alias.id : "spare", name: filled ? alias.name : "Meter", draft: draft("meter") };
        const inputs = [load(revised), manualCollection("other", meter)];
        if (reverse) inputs.reverse();
        const result = w.load(inputs);
        assert.deepEqual(result.problems, []);
        assert.deepEqual(result.without, []);
        assert.deepEqual(w.col.suites.map((s) => s.id).sort(), [meter.id, owner.id].sort());
        assert.deepEqual(w.project(owner.name).events, revised.events);
        assert.equal(w.project(meter.name).events[0].cmd.data.project, "meter");
        assert.deepEqual(approvedSuites(w), []);
    }
});
for (const kind of ["manual", "loose draft", "loose backup", "loose manual", "packed backup", "loose named", "manual fork", "loose manual fork",
    "packed to loose", "packed manual to loose", "loose to packed", "loose manual to packed"])
test("a refused pairing survives a local rename until a readable retry · " + kind, () => {
    for (const refuse of kind.includes(" to ") ? [true, false] : [true])
    for (const reverse of [false, true]) for (const newer of [false, true]) {
        const w = world();
        if (kind.includes("manual")) w.load([manualBackup(signedManual("Power Supply"))]);
        else {
            w.load([file(draft("psu"))]);
            review(w.project("psu"));
        }
        const [owner] = w.col.suites;
        owner.name = "DC supply";
        const saved = w.file(), signed = w.project(owner.name), revised = structuredClone(signed);
        M.apply(revised, { type: "reopen", id: 1 });
        const edited = new Date(Date.parse(saved.edited) + 2000).toISOString();
        const load = (stage) => {
            const suites = [{ id: "ext-1", name: "DC Supply" }], entries = [];
            const entry = kind === "loose draft" ?
                draft("psu", (d) => {
                    if (stage === "bad") d.tests = null;
                    if (stage === "retry") d.tests[0].configuration = "Changed";
                }) : stage === "bad" && kind.endsWith("fork") ? M.record(forkManual(signed)) :
                    { ...M.record(stage === "first" ? signed : revised), ...(stage === "bad" && { level: 99 }) };
            const loose = stage !== "first" && kind.includes(" to ") ? kind.endsWith("loose") : kind.startsWith("loose");
            if (loose) entries.push(entry);
            else suites.push({ id: "ext-2", name: signed.name, project: entry });
            if (reverse) suites.reverse();
            const data = { ...saved, suites, entries: kind === "loose named" && stage === "bad"
                ? { "DC Supply.json": entry } : entries };
            if (newer && stage !== "first") data.edited = edited;
            return w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        };
        assert.deepEqual(load("first").problems, []);
        w.col.suites[0].name = "Bench supply";
        w.col.edited = new Date(Date.parse(saved.edited) + 1000).toISOString();
        w.col = JSON.parse(JSON.stringify(w.col));
        if (refuse) {
            const before = w.file(), refused = load("bad");
            assert.equal(refused.problems.length, 1);
            assert.deepEqual(refused.without, []);
            assert.deepEqual(w.file().suites, before.suites);
            if (newer) assert.deepEqual(w.col.suites[0].pendingName, { name: "DC Supply", edited });
            else assert.deepEqual(w.file(), before);
            assert.deepEqual(approvedSuites(w), ["Bench supply"]);
            w.col = JSON.parse(JSON.stringify(w.col));
        }
        const retry = load("retry");
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, []);
        assert.deepEqual(actions(retry), [newer ? "DC Supply updated" : "Bench supply updated"]);
        assert.equal(w.col.suites[0].pendingName, undefined);
        assert.deepEqual(w.col.suites.map((s) => s.id), [owner.id]);
        assert.deepEqual(approvedSuites(w), []);
        const restored = world();
        assert.deepEqual(restored.load([file(w.file(), "saved.json", "collection")]).problems, []);
        assert.deepEqual(restored.file().suites, w.file().suites);
        assert.deepEqual(approvedSuites(restored), []);
    }
});
for (const manual of [false, true]) for (const copy of [false, true])
test("remembered pairs protect a peer rename with competing fields · manual " + manual + " copy " + copy, () => {
    for (const loose of [false, true]) for (const reverse of [false, true]) {
        const w = world();
        if (manual) w.load([manualBackup(signedManual("psu"))]);
        else {
            w.load([file(draft("psu"))]);
            review(w.project("psu"));
        }
        const saved = w.file(), name = "DC supply";
        const revised = structuredClone(w.project("psu"));
        M.apply(revised, { type: "reopen", id: 1 });
        const edited = new Date(Date.parse(saved.edited) + 2000).toISOString();
        const open = (first, bad) => {
            const suites = [{ id: "ext-1", name: first ? "PSU" : name }, {
                id: "ext-2", name: "Replacement",
                project: first ? saved.suites[0].project : M.record(revised),
                ...(bad && (manual ? { old: saved.suites[0].project } : { draft: draft("psu") })),
            }];
            const entries = first && loose ? [suites.pop().project] : undefined;
            if (reverse) suites.reverse();
            const data = { ...saved, suites, entries, edited: first ? new Date(Date.parse(saved.edited) + 1000).toISOString() : edited };
            return files.open(Buffer.from(JSON.stringify(data))).data;
        };
        const input = (data) => file(data, "rack.json", "collection");
        assert.deepEqual(w.load([input(open(true, false))]).problems, []);
        if (loose) w.col.suites[0].name = "Bench supply";
        const original = loose ? "Bench supply" : "PSU";
        w.col = JSON.parse(JSON.stringify(w.col));
        assert.deepEqual(approvedSuites(w), [original]);
        const before = w.file(), incoming = open(false, true);
        const target = copy ? world({ ...C.read(incoming), id: "copy" }) : w;
        const refused = target.load([input(copy ? C.fill(incoming, w.col, w.projects).data : incoming)]);
        assert.equal(refused.problems.length, 1);
        assert.match(refused.problems[0].message, /more than one draft or backup/);
        assert.deepEqual(refused.without, []);
        assert.deepEqual(approvedSuites(target), [original]);
        assert.deepEqual(w.file().suites, before.suites);
        if (copy) continue;
        assert.deepEqual(w.col.suites[0].pendingName, { name, edited });
        w.col = JSON.parse(JSON.stringify(w.col));
        const retry = w.load([input(open(false, false))]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, []);
        assert.deepEqual(actions(retry), [name + " updated"]);
        assert.deepEqual(w.project(name).events, revised.events);
        assert.deepEqual(approvedSuites(w), []);
        const restored = world();
        assert.deepEqual(restored.load([file(w.file(), "saved.json", "collection")]).problems, []);
        assert.deepEqual(restored.file().suites, w.file().suites);
        assert.deepEqual(approvedSuites(restored), []);
    }
});
for (const kind of ["clash", "broken", "truncated", "missing format"])
for (const ref of ["clash", "broken"].includes(kind) ? ["key"] :
    ["key", "collector", "filename", "batch", "literal", "top", "sources", "literal backup", "top backup",
        ...(kind === "missing format" ? ["inline"] : ["damaged namesake"])])
test("a refused filename keeps a referenced pairing on copy and corrected retry · " + kind + " · " + ref, () => {
    for (const reverse of [true, false]) {
        const w = world();
        w.load([file(draft("psu"))]);
        review(w.project("psu"));
        w.col.suites[0].name = "Supply";
        const saved = w.file(), edited = new Date(Date.parse(saved.edited) + 2000).toISOString();
        const open = (suites, entries, date) => files.open(Buffer.from(JSON.stringify({
            ...saved, suites, ...(ref.startsWith("top") ? { r1: entries.r1, entries: entries["meter.json"] ? [entries["meter.json"]] : [] }
                : { entries }), edited: date,
        }))).data;
        const input = (data) => file(data, "rack.json", "collection");
        const backup = ref.endsWith("backup"), namesake = ref === "damaged namesake";
        const filename = backup ? "r1" : namesake ? "intended" :
            { batch: "batch-a.json", filename: "psu.json", literal: "r1", top: "r1", sources: "batch-a.json" }[ref];
        const listing = ref === "collector" ? { id: "psu" } : filename === "r1" ? { id: "r1" } :
            { id: "r1", draft: filename ?? "psu", ...(ref === "sources" && { source: ["a.bas", "b.c"] }) };
        const first = open([{ ...listing, name: "Supply" }],
            filename ? { [filename]: backup ? M.record(w.project("Supply")) : draft("psu") } : [draft("psu")], saved.edited);
        assert.deepEqual(w.load([input(first)]).problems, []);
        assert.equal(w.col.suites[0].pairedRow.listing, listing.id);
        if (backup || namesake) assert.equal(w.col.suites[0].pairedRow.reference, filename);
        w.col.suites[0].name = "Local PSU";
        // A literal key for r1 and contents naming another row would
        // independently trigger the conflicting-filename check.
        const spare = filename === "r1" ? "Scope" : "PSU";
        const next = (fixed) => {
            const suites = [{ ...listing, name: "Peer Bench" },
                { id: "r2", name: "Meter", draft: "meter" }, { id: "r3", name: spare }];
            if (reverse) suites.reverse();
            const psu = draft("psu", (d) => d.tests[0].configuration = "Changed");
            const meter = draft("meter");
            if (ref === "inline") {
                if (!fixed) delete psu.format;
                suites.find((x) => x.id === listing.id).draft = psu;
                return open(suites, [meter], edited);
            }
            if (filename) {
                if (!fixed && kind === "missing format") delete psu.format;
                const extra = namesake && !fixed ? { "Peer Bench.json": "{" } : {};
                return open(suites, { [filename]: !fixed && kind === "truncated" ? "{" : psu, ...extra, "meter.json": meter }, edited);
            }
            if (fixed) return open(suites, [psu, meter], edited);
            if (kind === "truncated") return open(suites, { "psu.json": "{", meter }, edited);
            if (kind === "missing format") {
                delete psu.format;
                return open(suites, [psu, meter], edited);
            }
            if (kind === "broken") psu.tests = null;
            return open(suites, { "Meter.json": psu, meter }, edited);
        };
        const broken = next(false);
        if (namesake) assert.equal(broken.suites.find((s) => s.id === "r1").unreadLabel, filename);
        const filled = C.fill(broken, w.col, w.projects);
        assert.deepEqual(filled.carried, ["Local PSU"]);
        const copy = world({ ...C.read(filled.data), id: "copy" });
        for (const target of [copy, w]) {
            const refused = target.load([input(target === copy ? filled.data : next(false))]);
            assert.deepEqual(refused.without, [spare]);
            assert.equal(refused.problems.length, namesake ? 2 : 1);
            if (namesake) assert.ok(refused.problems.some((p) => p.file === "Peer Bench.json"));
            assert.deepEqual(approvedSuites(target), ["Local PSU"]);
        }
        assert.deepEqual(w.col.suites[0].pendingName, { name: "Peer Bench", edited });
        w.col = JSON.parse(JSON.stringify(w.col));
        const retry = w.load([input(next(true))]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, [spare]);
        assert.equal(w.col.suites[0].name, "Peer Bench");
        assert.equal(w.project("Peer Bench").tests[0].config, "Changed");
        assert.deepEqual(approvedSuites(w), []);
    }
});
for (const double of [false, true])
test("a damaged loose reference keeps a paired approval on copy and retry beside a healthy draft · double " + double, () => {
    for (const reverse of [true, false]) {
        const w = world();
        w.load([file(draft("psu"))]);
        review(w.project("psu"));
        w.col.suites[0].name = "Power supply";
        const saved = w.file();
        const first = [{ id: "r1", name: "Power supply" }, { id: "r2", name: "PSU", draft: draft("psu") }];
        const input = (data) => file(data, "rack.json", "collection");
        assert.deepEqual(w.load([input({ ...saved, suites: first })]).problems, []);
        assert.equal(w.col.suites[0].pairedRow.listing, "r1");
        w.col.suites[0].name = "Local PSU";
        const edited = new Date(Date.parse(saved.edited) + 2000).toISOString();
        const incoming = (bad) => {
            const suites = [{ id: "r1", name: "Peer Bench", draft: "psu" }, { id: "r2", name: "Meter", draft: "meter" }];
            const psu = draft("psu", (d) => bad ? d.tests = null : d.tests[0].configuration = "Changed");
            if (reverse) suites.reverse();
            const meter = draft("meter");
            const entries = double && bad ? reverse ? [psu, meter, psu] : { psu1: psu, psu2: psu, meter } : { psu, meter };
            return files.open(Buffer.from(JSON.stringify({ ...saved, suites, edited, entries }))).data;
        };
        const filled = C.fill(incoming(true), w.col, w.projects);
        assert.deepEqual(filled.carried, ["Local PSU"]);
        const copy = world({ ...C.read(filled.data), id: "copy" });
        const copied = copy.load([input(filled.data)]);
        assert.equal(copied.problems.length, double ? 2 : 1);
        assert.deepEqual(copied.without, []);
        assert.deepEqual(approvedSuites(copy), ["Local PSU"]);
        const refused = w.load([input(incoming(true))]);
        assert.equal(refused.problems.length, double ? 2 : 1);
        assert.deepEqual(refused.without, []);
        assert.deepEqual(approvedSuites(w), ["Local PSU"]);
        assert.deepEqual(w.col.suites[0].pendingName, { name: "Peer Bench", edited });
        w.col = JSON.parse(JSON.stringify(w.col));
        const retry = w.load([input(incoming(false))]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, []);
        assert.deepEqual(w.col.suites.map((s) => s.name), ["Peer Bench", "Meter"]);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("a peer can rename a paired listing while retaining both IDs", () => {
    for (const reverse of [false, true]) {
        const w = world();
        w.load([file(draft("psu"))]);
        review(w.project("psu"));
        const saved = w.file();
        const load = (name, offset) => {
            const edited = new Date(Date.parse(saved.edited) + offset).toISOString();
            const suites = [{ id: "ext-1", name }, { id: "ext-2", name: "Replacement", project: saved.suites[0].project }];
            if (reverse) suites.reverse();
            return w.load([file({ ...saved, edited, suites }, "peer.json", "collection")]);
        };
        assert.deepEqual(load("PSU", 1000).problems, []);
        const renamed = load("DC supply", 2000);
        assert.deepEqual(renamed.problems, []);
        assert.deepEqual(renamed.without, []);
        assert.deepEqual(approvedSuites(w), ["DC supply"]);
        assert.deepEqual(w.file().suites, [{ ...saved.suites[0], name: "DC supply" }]);
    }
});
for (const kind of ["valid", "invalid", "packed"])
test("a collector collision cannot lose diagnostics or a healthy sibling · " + kind, () => {
    for (const collected of [true, false]) for (const reverse of [false, true]) {
        const w = world(), initial = file(draft("psu"));
        w.load([collected ? file(C.pack("Rack", [initial]), "rack.json", "collection") : initial]);
        review(w.project("psu"));
        w.col.suites[0].name = "DC supply";
        w.load([file(draft("meter"))]);
        const saved = w.file(), signed = w.project("DC supply");
        const revised = structuredClone(signed);
        M.apply(revised, { type: "reopen", id: 1 });
        const changed = (key) => draft(key, (d) => d.tests[0].configuration = "Revised");
        const load = (first, bad, copy) => {
            const suites = [{ id: "ext-1", name: first ? "DC Supply" : "Lab supply" }];
            const packed = kind === "packed";
            const invalid = { ...M.record(revised), level: 99 };
            const item = first ? M.record(signed) : bad ? invalid : M.record(revised);
            if (packed) suites.push({ id: "ext-2", name: "psu", project: item });
            const entries = packed ? [] : [item];
            if (bad) {
                entries.push(kind === "invalid" ? { ...changed("psu"), tests: null } : changed("psu"));
                suites.push({ id: saved.suites[1].id, name: "meter", draft: changed("meter") });
            }
            if (reverse) entries.reverse();
            const edited = first ? saved.edited : new Date(Date.parse(saved.edited) + 2000).toISOString();
            const data = { ...saved, edited, suites, entries };
            const opened = files.open(Buffer.from(JSON.stringify(data)));
            if (!copy) return w.load([{ file: "peer.json", ...opened }]);
            const filled = C.fill(opened.data, w.col, w.projects);
            return copy.load([file(filled.data, "peer.json", "collection")]);
        };
        assert.deepEqual(load(true, false).problems, []);
        w.col.suites[0].name = "Bench supply";
        w.col.edited = new Date(Date.parse(saved.edited) + 1000).toISOString();
        const before = w.file(), copy = world();
        const copied = load(false, true, copy);
        assert.ok(copied.problems.some((p) => /needs version 99/.test(p.message)));
        if (kind !== "invalid") assert.ok(copied.problems.some((p) => /Several entries fit/.test(p.message)));
        assert.deepEqual(copied.without, []);
        assert.deepEqual(approvedSuites(copy), ["Bench supply"]);
        assert.equal(copy.project("meter").tests[0].config, "Revised");
        assert.deepEqual(w.file(), before);
        const result = load(false, true);
        assert.ok(result.problems.some((p) => /needs version 99/.test(p.message)), JSON.stringify(result.problems));
        assert.deepEqual(result.without, []);
        assert.equal(w.project("meter").tests[0].config, "Revised");
        assert.deepEqual(approvedSuites(w), ["Bench supply"]);
        assert.equal(w.col.suites[0].pendingName.name, "Lab supply");
        const retry = load(false, false);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(actions(retry), ["Lab supply updated"]);
        assert.deepEqual(approvedSuites(w), []);
    }
});
for (const kind of ["named", "array", "packed"])
test("a manual listing follows later revisions after its first paired draft · " + kind, () => {
    for (const refused of [false, true]) for (const reverse of [false, true]) {
        const w = world(), signed = signedManual("Power Supply");
        w.load([manualBackup(signed)]);
        const saved = w.file(), joined = structuredClone(signed);
        M.apply(joined, { type: "import", data: draft("psu") });
        review(joined, 2);
        const initial = [{ id: "ext-1", name: signed.name }, { id: "ext-2", name: "psu", project: M.record(joined) }];
        if (reverse) initial.reverse();
        const input = (data) => file(data, "peer.json", "collection");
        assert.deepEqual(w.load([input({ ...saved, suites: initial })]).problems, []);
        w.col.suites[0].name = "Bench supply";
        w.col.edited = new Date(Date.parse(saved.edited) + 1000).toISOString();
        const before = w.file();
        const open = (bad) => {
            const suites = [{ id: "ext-1", name: "Lab supply" }];
            const changed = draft("psu", (d) => bad ? d.tests = null : d.tests[0].configuration = "Revised");
            if (kind === "packed") suites.push({ id: "ext-2", name: "psu", draft: changed });
            if (reverse) suites.reverse();
            const entries = kind === "packed" ? [] : kind === "array" ? [changed] : { "Lab supply.json": changed };
            const edited = new Date(Date.parse(saved.edited) + 2000).toISOString();
            return files.open(Buffer.from(JSON.stringify({ ...saved, suites, entries, edited }))).data;
        };
        if (refused) {
            const bad = w.load([input(open(true))]);
            assert.equal(bad.problems.length, 1);
            assert.deepEqual(bad.without, []);
            assert.deepEqual(w.file().suites, before.suites);
        }
        if (kind !== "packed") {
            const copy = world();
            const result = copy.load([input(C.fill(open(false), w.col, w.projects).data)]);
            assert.deepEqual(result.problems, []);
            assert.deepEqual(result.without, []);
            assert.equal(copy.project("Lab supply").tests[0].config, "Revised");
            assert.deepEqual(approvedSuites(copy), []);
        }
        const result = w.load([input(open(false))]);
        assert.deepEqual(result.problems, []);
        assert.deepEqual(result.without, []);
        assert.deepEqual(actions(result), ["Lab supply updated"]);
        assert.equal(w.project("Lab supply").tests[1].config, "Revised");
        assert.deepEqual(approvedSuites(w), ["Lab supply"]);
    }
});
function signedCollector(...extra) {
    const both = M.project("Bench");
    for (const project of ["core", "psu", ...extra]) M.apply(both, { type: "import", data: draft(project) });
    const test = both.tests.find((t) => t.key.startsWith("psu/"));
    review(both, test.id);
    const w = world(C.attach(C.create("Rack"), new Map(), [["both", both]]));
    w.projects.set("both", both);
    const saved = w.file();
    const input = (data) => file(data, "peer.json", "collection");
    const open = (entries, suites = [{ id: "psu", name: "Lab" }]) => files.open(Buffer.from(JSON.stringify({
        ...saved, suites, entries,
    }))).data;
    return { w, both, test, saved, input, open };
}
for (const key of ["psu", "meter"])
test("a queued backup reserves its later draft for a collector retry · " + key, () => {
    for (const reverse of [false, true]) for (const renamed of [false, true]) {
        const { both, saved } = signedCollector("meter");
        const test = both.tests.find((t) => t.key.startsWith(key + "/"));
        if (key === "meter") review(both, test.id);
        saved.suites[0].project = M.record(both);
        const changed = draft(key, (d) => d.tests[0].configuration = "Revised");
        const first = file({ ...saved, id: "A" }, "a.json", "collection");
        const data = { ...C.pack("Collector", [file(changed)]), id: "B" };
        if (renamed) Object.assign(data.suites[0], { id: "external", name: "Updated instrument" });
        const second = file(data, "b.json", "collection");
        const w = world();
        const r = w.load(reverse ? [second, first] : [first, second]);
        assert.deepEqual(r.without, []);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /Import this file again/);
        assert.deepEqual(w.project("Bench").events, both.events);
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        const update = restored.load([second]);
        assert.deepEqual(update.problems, []);
        assert.deepEqual(update.without, []);
        assert.deepEqual(actions(update), ["Bench updated"]);
        assert.equal(restored.col.suites.length, 1);
        const revised = M.get(restored.project("Bench"), test.id);
        assert.equal(revised.config, "Revised");
        assert.equal(revised.review, null);
    }
});
for (const collision of ["single", "damaged", "competing", "damaged backup", "competing backups"])
test("collector retry for a secondary draft ID · " + collision, () => {
    const { w, both, test, saved, input, open } = signedCollector();
    const changed = draft("psu", (d) => d.tests[0].configuration = "Revised");
    const invalid = { ...changed, tests: null };
    const bad = () => open({
        single: [invalid],
        damaged: [invalid, invalid],
        competing: [changed, draft("psu")],
        "damaged backup": [{ ...M.record(both), level: 99 }],
        "competing backups": [M.record(both), M.record(both)],
    }[collision]);
    const copy = world();
    const copied = copy.load([input(C.fill(bad(), w.col, w.projects).data)]);
    assert.deepEqual(copied.without, []);
    assert.deepEqual(approvedSuites(copy), ["Bench"]);
    const refused = w.load([input(bad())]);
    assert.ok(refused.problems.length);
    assert.deepEqual(refused.without, []);
    assert.deepEqual(w.file(), saved);
    const retry = w.load([input(open([changed]))]);
    assert.deepEqual(retry.problems, []);
    assert.deepEqual(actions(retry), ["Bench updated"]);
    assert.deepEqual(approvedSuites(w), []);
    assert.equal(M.get(w.project("Bench"), test.id).config, "Revised");
    assert.deepEqual(w.col.suites.map((s) => s.id), [saved.suites[0].id]);
});
for (const mixed of [false, true])
test("a corrected backup can use its secondary collector ID · mixed " + mixed, () => {
    const { w, both, test, saved, input, open } = signedCollector();
    const bad = { ...M.record(both), level: 99 };
    assert.equal(w.load([input(open([bad]))]).problems.length, 1);
    assert.deepEqual(w.file(), saved);
    const next = structuredClone(both);
    M.apply(next, { type: "reopen", id: test.id });
    const data = open([M.record(next), ...(mixed ? [bad] : [])]);
    const copy = world();
    for (const dest of [copy, w]) {
        const result = dest.load([input(dest === w ? data : C.fill(data, w.col, w.projects).data)]);
        assert.equal(result.problems.length, mixed ? 1 : 0);
        assert.deepEqual(result.without, []);
        assert.deepEqual(approvedSuites(dest), []);
        assert.equal(dest.col.suites.length, 1);
        assert.deepEqual(dest.projects.get(dest.col.suites[0].project).events, next.events);
    }
});
for (const reverse of [false, true])
for (const [good, bad, ids] of [
    ["core", "draft", ["psu"]], ["psu", "draft", ["core"]],
    ["core", "backup", ["psu"]], ["psu", "backup", ["core"]],
    ["core", "backup", ["psu", "meter"]], ["earlier", "backup", ["psu"]],
])
test("a surviving draft ID displaces the owner's refused aliases · " + [good, bad, ids, reverse].join(" "), () => {
    const { w, both, saved, input, open } = signedCollector("meter");
    const earlier = M.project("Bench");
    M.apply(earlier, { type: "import", data: draft("core") });
    const entries = [good === "earlier" ? M.record(earlier) : draft(good),
        bad === "backup" ? { ...M.record(both), level: 99 } : { ...draft(ids[0]), tests: null }];
    if (reverse) entries.reverse();
    const data = open(entries, ids.map((id) => ({ id, name: "Lab " + id })));
    const filled = C.fill(data, w.col, w.projects);
    const copy = world();
    const result = copy.load([input(filled.data)]);
    assert.equal(result.problems.length, 1);
    assert.deepEqual(result.without, []);
    assert.deepEqual(filled.carried, []);
    assert.deepEqual(copy.col.suites.map((s) => s.key), [good === "earlier" ? "core" : good]);
    assert.deepEqual(approvedSuites(copy), []);
    assert.deepEqual(w.file(), saved);
});
for (const reverse of [false, true])
test("two refused secondary listings carry one signed project into a copy · reverse " + reverse, () => {
    const { w, both, saved, open } = signedCollector("meter");
    const suites = [{ id: "psu", name: "Lab" }, { id: "meter", name: "Lab meter" }];
    if (reverse) suites.reverse();
    const data = open([{ ...M.record(both), level: 99 }], suites);
    const filled = C.fill(data, w.col, w.projects);
    assert.deepEqual(filled.carried, ["Bench"]);
    const copy = world();
    const result = copy.load([file(filled.data, "peer.json", "collection")]);
    assert.deepEqual(approvedSuites(copy), ["Bench"]);
    assert.deepEqual(result.without, []);
    assert.equal(result.problems.length, 1);
    assert.equal(copy.col.suites.length, 1);
    assert.deepEqual(w.file(), saved);
});
for (const reverse of [false, true])
test("a damaged third entry cannot displace the stored review on copy · reverse " + reverse, () => {
    const w = world();
    w.load([file(draft("psu"))]);
    review(w.project("psu"));
    w.col.suites[0].name = "Bench";
    const saved = w.file();
    const entries = [draft("psu", (d) => d.tests[0].configuration = "Revised"),
        draft("psu"), { ...draft("psu"), tests: null }];
    if (reverse) entries.reverse();
    const data = files.open(Buffer.from(JSON.stringify({
        ...saved, suites: [{ id: "psu", name: "Lab" }], entries,
    }))).data;
    const copy = world();
    const filled = C.fill(data, w.col, w.projects);
    const result = copy.load([file(filled.data, "peer.json", "collection")]);
    assert.deepEqual(approvedSuites(copy), ["Bench"]);
    assert.deepEqual(result.without, []);
    assert.deepEqual(filled.carried, ["Bench"]);
    assert.equal(result.problems.length, 2);
    assert.deepEqual(w.file(), saved);
});
for (const backup of [false, true])
for (const reverse of [false, true])
test("a readable collector entry beside a damaged one fills just one suite · backup " + backup + " reverse " + reverse, () => {
    const w = world();
    w.load([file(draft("psu"))]);
    review(w.project("psu"));
    w.col.suites[0].name = "Bench";
    const saved = w.file();
    const entries = [{ ...M.record(w.project("Bench")), ...(!backup && { level: 99 }) },
        { ...draft("psu"), ...(backup && { tests: null }) }];
    if (reverse) entries.reverse();
    const open = () => files.open(Buffer.from(JSON.stringify({
        ...saved, suites: [{ id: "psu", name: "Lab" }], entries,
    }))).data;
    const input = (data) => file(data, "peer.json", "collection");
    const copy = world();
    const copied = copy.load([input(C.fill(open(), w.col, w.projects).data)]);
    assert.equal(copied.problems.length, 1);
    assert.deepEqual(copied.without, []);
    assert.deepEqual(copy.col.suites.map((s) => s.key), ["psu"]);
    assert.equal(approvedSuites(copy).length, backup ? 1 : 0);
    assert.deepEqual(w.file(), saved);
    const result = w.load([input(open())]);
    assert.equal(result.problems.length, 1);
    assert.deepEqual(result.without, []);
    assert.deepEqual(approvedSuites(w), ["Bench"]);
    assert.deepEqual(w.col.suites.map((s) => s.id), [saved.suites[0].id]);
});
for (const backup of [false, true])
for (const collision of ["single", "damaged", "competing"])
test("a collector listing can be retried · " + collision + " backup " + backup, () => {
    const w = world();
    w.load([file(draft("psu"))]);
    review(w.project("psu"));
    w.col.suites[0].name = "Bench";
    const saved = w.file(), suites = [{ id: "psu", name: "Lab" }];
    const revised = structuredClone(w.project("Bench"));
    M.apply(revised, { type: "reopen", id: 1 });
    const open = (bad) => {
        if (bad && collision !== "single") {
            const damaged = collision === "damaged";
            const entries = [{ ...M.record(revised), ...(damaged && { level: 99 }) },
                { ...draft("psu"), ...(damaged && { tests: null }) }];
            if (backup) entries.reverse();
            return files.open(Buffer.from(JSON.stringify({ ...saved, suites, entries }))).data;
        }
        const entry = backup ? { ...M.record(revised), ...(bad && { level: 99 }) } :
            draft("psu", (d) => bad ? d.tests = null : d.tests[0].configuration = "Revised");
        return files.open(Buffer.from(JSON.stringify({ ...saved, suites, entries: [entry] }))).data;
    };
    const input = (data) => file(data, "peer.json", "collection");
    const copy = world();
    const copied = copy.load([input(C.fill(open(true), w.col, w.projects).data)]);
    assert.equal(copied.problems.length, collision === "damaged" ? 2 : 1);
    assert.deepEqual(copied.without, []);
    assert.deepEqual(approvedSuites(copy), ["Bench"]);
    const refused = w.load([input(open(true))]);
    assert.equal(refused.problems.length, collision === "damaged" ? 2 : 1);
    assert.deepEqual(refused.without, []);
    assert.deepEqual(w.file(), saved);
    const accepted = w.load([input(open(false))]);
    assert.deepEqual(accepted.problems, []);
    assert.deepEqual(actions(accepted), ["Bench updated"]);
    assert.deepEqual(approvedSuites(w), []);
    assert.deepEqual(w.col.suites.map((s) => s.id), [saved.suites[0].id]);
});
for (const kind of ["draft", "backup", "manual", "manual first draft", "unsupported", "fork", "misfiled", "damaged", "unplaced", "competing"])
test("a remembered loose listing applies a peer name only on acceptance · " + kind, () => {
    const manual = kind.startsWith("manual");
    const direct = ["draft", "backup", "unsupported", "fork"].includes(kind);
    for (const collected of manual ? [false] : [false, true])
    for (const listing of !collected && direct ? ["ext-1", "psu"] : ["ext-1"])
    for (const newer of [false, true])
    for (const named of [false, true]) for (const reverse of [false, true]) {
        const w = world();
        if (manual) w.load([manualBackup(signedManual("Power Supply"))]);
        else {
            const initial = file(draft("psu"));
            w.load([collected ? file(C.pack("Rack", [initial]), "collected.json", "collection") : initial]);
            review(w.project("psu"));
        }
        const [owner] = w.col.suites;
        if (collected) assert.equal(owner.id, "psu");
        owner.name = "DC supply";
        w.load([file(draft("meter"))]);
        const saved = w.file(), signed = w.project(owner.name), revised = structuredClone(signed);
        M.apply(revised, { type: "reopen", id: 1 });
        if (kind === "manual first draft") M.apply(revised, { type: "import", data: draft("psu") });
        const initialEdit = newer ? new Date(Date.parse(saved.edited) + 500).toISOString() : saved.edited;
        const changed = draft("psu", (d) => d.tests[0].configuration = "Revised");
        const name = kind === "unplaced" ? "psu" : "Lab supply";
        const edited = new Date(Date.parse(saved.edited) + 2000).toISOString();
        const load = (first, bad, copy) => {
            const label = first ? "DC Supply" : name;
            const suites = [{ id: listing, name: label }, { id: saved.suites[1].id, name: "meter" }];
            if (reverse) suites.reverse();
            const item = first ? (kind === "draft" ? draft("psu") : M.record(signed)) : bad && kind === "fork" ? M.record(forkManual(signed))
                : manual || ["backup", "fork"].includes(kind) ? M.record(revised) : changed;
            const entries = bad && kind === "unsupported" ? [{ ...M.record(revised), level: 99 }] :
                bad && kind === "competing" ? [changed, draft("psu")] :
                bad && kind !== "fork" ? { "meter.json": kind === "damaged" ? { ...changed, tests: null } : changed } :
                named ? { [label + ".json"]: item } : [item];
            const data = { ...saved, suites, entries, edited: first ? initialEdit : edited };
            const opened = files.open(Buffer.from(JSON.stringify(data)));
            if (!copy) return w.load([{ file: "peer.json", ...opened }]);
            const filled = C.fill(opened.data, w.col, w.projects);
            return copy.load([file(filled.data, "peer.json", "collection")]);
        };
        assert.deepEqual(load(true, false).problems, []);
        assert.deepEqual(approvedSuites(w), ["DC supply"]);
        assert.deepEqual(w.file().suites, saved.suites);
        w.col.suites[0].name = "Bench supply";
        w.col.edited = new Date(Date.parse(saved.edited) + 1000).toISOString();
        const before = w.file();
        assert.deepEqual(load(true, false).without, []);
        assert.deepEqual(w.file(), before);
        if (manual || ["draft", "backup"].includes(kind)) {
            const copy = world();
            const separate = load(false, false, copy);
            assert.deepEqual(separate.problems, []);
            assert.deepEqual(separate.without, []);
            assert.deepEqual(approvedSuites(copy), []);
            assert.equal(copy.col.suites.length, 2);
            if (kind === "draft") assert.equal(copy.project(name).tests[0].config, "Revised");
            else assert.deepEqual(copy.project(name).events, revised.events);
            assert.deepEqual(copy.project("meter").events, w.project("meter").events);
            assert.deepEqual(w.file(), before);
        } else {
            const copy = world();
            const separate = load(false, true, copy);
            // A separate copy can open a different review of the same
            // draft without merging either review into the other.
            assert.deepEqual(separate.without, []);
            if (kind === "fork") {
                assert.deepEqual(separate.problems, []);
                assert.deepEqual(approvedSuites(copy), []);
                assert.equal(copy.project(name).events.at(-1).cmd.actor, "Lee");
            } else {
                assert.equal(separate.problems.length, 1);
                assert.deepEqual(approvedSuites(copy), ["Bench supply"]);
            }
            assert.deepEqual(copy.project("meter").events, w.project("meter").events);
            assert.deepEqual(w.file(), before);
            const refused = load(false, true);
            assert.equal(refused.problems.length, 1);
            if (kind === "unsupported") assert.match(refused.problems[0].message, /needs version 99/);
            if (kind === "competing") assert.match(refused.problems[0].message, /more than one draft or backup.*psu/);
            assert.deepEqual(refused.without, []);
            assert.deepEqual(w.file().suites, before.suites);
            assert.deepEqual(approvedSuites(w), ["Bench supply"]);
            assert.deepEqual(w.col.suites[0].pendingName, { name, edited });
        }
        w.col = JSON.parse(JSON.stringify(w.col));
        const accepted = load(false, false);
        assert.deepEqual(accepted.problems, []);
        assert.deepEqual(accepted.without, []);
        assert.deepEqual(actions(accepted), [name + " updated"]);
        assert.deepEqual(approvedSuites(w), []);
        assert.equal(w.col.suites[0].id, owner.id);
        assert.deepEqual(w.file().suites[1], saved.suites[1]);
        const restored = world();
        assert.deepEqual(restored.load([file(w.file(), "saved.json", "collection")]).problems, []);
        assert.deepEqual(restored.file().suites, w.file().suites);
    }
});
test("malformed excerpt entries report their validation path", () => {
    for (const bad of ["x", 4, []]) {
        const input = draft("psu", (d) => {
            d.tests = d.tests.slice(0, 1);
            d.tests[0].excerpts = [bad];
        });
        const result = world().load([{ file: "bad.json", ...files.open(Buffer.from(JSON.stringify(input))) }]);
        assert.match(result.problems[0].message, /tests\[0\].excerpts\[0\].*Expected an object/);
    }
});
for (const kind of ["draft", "backup", "fork"])
test("a separate packed " + kind + " must be accepted before its owner's rename", () => {
    for (const reverse of [false, true]) {
        const w = world();
        w.load([file(draft("psu"))]);
        review(w.project("psu"));
        const [suite] = w.col.suites;
        suite.name = "PSU original";
        const saved = w.file(), name = "DC supply";
        const edited = new Date(Date.parse(w.col.edited) + 1000).toISOString();
        const revised = structuredClone(w.project(suite.name));
        M.apply(revised, { type: "reopen", id: 1 });
        const revision = draft("psu", (d) => d.tests[0].configuration = "Revised");
        const open = (valid) => {
            const packed = kind === "draft" ? { draft: valid ? revision : { ...revision, tests: null } }
                : { project: valid ? M.record(revised) : kind === "fork" ? M.record(forkManual(w.project(suite.name)))
                    : { ...M.record(revised), level: 99 } };
            const suites = [{ id: suite.id, name }, { id: "other", name: suite.name, ...packed }];
            if (reverse) suites.reverse();
            return files.open(Buffer.from(JSON.stringify({ ...saved, edited, suites }))).data;
        };
        const refused = w.load([file(open(false), "rack.json", "collection")]);
        assert.equal(refused.problems.length, 1);
        assert.deepEqual(w.file().suites, saved.suites);
        assert.deepEqual(approvedSuites(w), [suite.name]);
        assert.deepEqual(w.col.suites[0].pendingName, { name, edited });
        const restored = world();
        assert.deepEqual(restored.load([file(w.file(), "saved.json", "collection")]).problems, []);
        assert.deepEqual(approvedSuites(restored), [suite.name]);
        const retry = w.load([file(open(true), "rack.json", "collection")]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(actions(retry), [name + " updated"]);
        assert.deepEqual(approvedSuites(w), []);
        // The browser stores the accepted pairing with the collection.
        // A second import must not interpret the bare row as a new suite.
        w.col = JSON.parse(JSON.stringify(w.col));
        const accepted = w.file();
        const repeated = w.load([file(open(true), "rack.json", "collection")]);
        assert.deepEqual(repeated.without, []);
        assert.deepEqual(repeated.problems, []);
        assert.deepEqual(w.file(), accepted);
        assert.deepEqual(approvedSuites(w), []);
        repeatAfterRename(w, () => w.load([file(open(true), "rack.json", "collection")]));
    }
});
for (const kind of ["draft", "backup"]) for (const damaged of [false, true])
test("independent empty and packed rows resolve together · " + kind + " damaged " + damaged, () => {
    for (const reverse of [false, true]) for (const proposed of ["DC supply", "DC Supply"]) {
        const w = world();
        w.load([file(draft("psu"))]);
        review(w.project("psu"));
        const [local] = w.col.suites;
        local.name = "DC supply";
        const saved = w.file(), edited = new Date(Date.parse(saved.edited) + 1000).toISOString();
        const revised = structuredClone(w.project(local.name));
        M.apply(revised, { type: "reopen", id: 1 });
        const replacement = draft("psu", (d) => d.tests[0].configuration = "Revised");
        const load = (bad) => {
            const packed = kind === "draft" ? { draft: bad ? { ...replacement, tests: null } : replacement }
                : { project: { ...M.record(revised), ...(bad && { level: 99 }) } };
            const suites = [{ id: "ext-1", name: proposed }, { id: "ext-2", name: "Replacement", ...packed }];
            if (reverse) suites.reverse();
            const data = { ...saved, edited, suites };
            return w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        };
        if (damaged) {
            const refused = load(true);
            assert.equal(refused.problems.length, 1);
            assert.match(refused.problems[0].message, kind === "draft" ? /tests/i : /needs version 99/);
            assert.deepEqual(refused.without, []);
            assert.deepEqual(w.file().suites, saved.suites);
            assert.deepEqual(approvedSuites(w), [local.name]);
            if (proposed !== local.name) assert.deepEqual(w.col.suites[0].pendingName, { name: proposed, edited });
        }
        for (let i = 0; i < 2; i++) {
            const accepted = load(false);
            assert.deepEqual(accepted.problems, []);
            assert.deepEqual(accepted.without, []);
            assert.deepEqual(w.col.suites.map((s) => [s.id, s.name]), [[local.id, proposed]]);
            assert.deepEqual(approvedSuites(w), []);
            if (kind === "backup") assert.deepEqual(w.project(proposed).events, revised.events);
            else assert.equal(w.project(proposed).tests[0].config, "Revised");
            const restored = world();
            assert.deepEqual(restored.load([file(w.file(), "saved.json", "collection")]).problems, []);
            assert.deepEqual(approvedSuites(restored), []);
        }
        repeatAfterRename(w, () => load(false));
    }
});
test("a separate copy keeps its signed review when a loose file has a name conflict", () => {
    const w = world(C.expect(C.create("Rack"), ["Power Supply", "signals"]));
    w.load([file(draft("power-supply"))]);
    review(w.project("Power Supply"));
    const saved = w.file();
    for (const reverse of [true, false]) for (const loose of [draft("power-supply"), saved.suites[0].project]) {
        const suites = saved.suites.map(({ id, name }) => ({ id, name }));
        if (reverse) suites.reverse();
        const data = { ...saved, suites, entries: { "signals.json": loose } };
        const opened = files.open(Buffer.from(JSON.stringify(data))).data;
        const filled = C.fill(opened, w.col, w.projects);
        assert.deepEqual(filled.carried, ["Power Supply"]);
        const copy = world({ ...C.read(opened), id: "copy" });
        const result = copy.load([file(filled.data, "rack.json", "collection")]);
        assert.deepEqual(result.without, ["signals"]);
        assert.deepEqual(approvedSuites(copy), ["Power Supply"]);
        assert.deepEqual(copy.project("Power Supply").events, w.project("Power Supply").events);
        assert.equal(result.problems.length, 1);
        assert.equal(result.problems[0].file, "signals.json");
        assert.match(result.problems[0].message, /fits “signals” but its contents fit “Power Supply”/);
    }
});
for (const kind of ["draft", "backup", "invalid", "competing"])
test("a separate copy keeps a renamed signed owner beside a refused loose entry · " + kind, () => {
    const w = world(C.expect(C.create("Rack"), ["Power Supply", "Meter"]));
    const revision = draft("power-supply");
    w.load([file(revision)]);
    review(w.project("Power Supply"));
    w.col.suites[0].name = "DC supply";
    const saved = w.file(), backup = saved.suites[0].project;
    const entries = kind === "invalid" ? { "other.json": { ...revision, tests: null } }
        : kind === "competing" ? [revision, backup] : { "Meter.json": kind === "backup" ? backup : revision };
    for (const reverse of [false, true]) for (const proposed of ["DC supply", "New label"]) {
        const suites = saved.suites.map(({ id, name }) => ({ id, name }));
        suites[0].name = proposed;
        if (reverse) suites.reverse();
        const opened = files.open(Buffer.from(JSON.stringify({ ...saved, suites, entries }))).data;
        const filled = C.fill(opened, w.col, w.projects);
        assert.deepEqual(filled.carried, ["DC supply"]);
        const copy = world({ ...C.read(opened), id: "copy" });
        const result = copy.load([file(filled.data, "rack.json", "collection")]);
        assert.deepEqual(result.without, ["Meter"]);
        assert.deepEqual(approvedSuites(copy), ["DC supply"]);
        assert.deepEqual(copy.project("DC supply").events, w.project("DC supply").events);
        assert.equal(result.problems.length, 1);
        const [problem] = result.problems;
        assert.equal(problem.file, kind === "invalid" ? "other.json" : kind === "competing" ? "rack.json" : "Meter.json");
        assert.match(problem.message, kind === "invalid" ? /tests/i : kind === "competing" ? /more than one draft/
            : /fits “Meter” but its contents fit “DC supply”/);
        const restored = world();
        assert.deepEqual(restored.load([file(copy.file(), "copy.json", "collection")]).problems, []);
        assert.deepEqual(approvedSuites(restored), ["DC supply"]);
        assert.deepEqual(w.file(), saved);
    }
});
test("swapped loose backups cannot trade reviewer credits when opening a separate copy", () => {
    const w = world(C.expect(C.create("Rack"), ["Power Supply", "Meter"]));
    w.load([file(draft("power-supply")), file(draft("meter"))]);
    review(w.project("Power Supply"));
    review(w.project("Meter"), 1, "Lee");
    w.col.suites[0].name = "DC supply";
    w.col.suites[1].name = "DMM";
    const saved = w.file(), entries = { "DMM.json": saved.suites[0].project, "DC supply.json": saved.suites[1].project };
    for (const reverse of [false, true]) for (const spare of [false, true]) {
        const suites = saved.suites.map(({ id, name }) => ({ id, name }));
        if (reverse) suites.reverse();
        const names = suites.map((s) => s.name);
        if (spare) suites.push({ id: "spare", name: "Spare" });
        const opened = files.open(Buffer.from(JSON.stringify({ ...saved, suites, entries }))).data;
        const filled = C.fill(opened, w.col, w.projects);
        assert.deepEqual(filled.carried, names);
        const copy = world({ ...C.read(opened), id: "copy" });
        const result = copy.load([file(filled.data, "rack.json", "collection")]);
        assert.deepEqual(result.without, spare ? ["Spare"] : []);
        assert.deepEqual(result.problems.map((p) => p.file).sort(), ["DC supply.json", "DMM.json"]);
        assert.deepEqual(approvedSuites(copy), ["DC supply"]);
        assert.deepEqual(copy.file().suites.slice(0, 2), reverse ? saved.suites.toReversed() : saved.suites);
        assert.deepEqual(w.file(), saved);
    }
});
for (const kind of ["misfiled", "redirected", "competing"])
test("a separate copy preserves reviews on rows vacated by loose files · " + kind, () => {
    const w = world(C.expect(C.create("Rack"), ["DC supply", "Meter"]));
    const moved = kind === "redirected", key = moved ? "meter" : "power-supply";
    w.load([file(draft(key))], 0);
    w.load([file(draft("meter-2"))], 1);
    review(w.project("DC supply"));
    review(w.project("Meter"));
    const saved = w.file();
    const revision = draft(key, (d) => d.tests[0].configuration = "Revised");
    const entries = moved ? [revision] : kind === "misfiled" ? { "Meter.json": revision }
        : { "DC supply.json": revision, "other.json": saved.suites[0].project };
    for (const reverse of [false, true]) {
        const suites = saved.suites.map(({ id, name }) => ({ id, name }));
        if (reverse) suites.reverse();
        const opened = files.open(Buffer.from(JSON.stringify({ ...saved, suites, entries }))).data;
        const filled = C.fill(opened, w.col, w.projects);
        const expected = moved ? ["Meter"] : suites.map((s) => s.name);
        assert.deepEqual(filled.carried, expected);
        const copy = world({ ...C.read(opened), id: "copy" });
        const result = copy.load([file(filled.data, "rack.json", "collection")]);
        assert.deepEqual(result.without, []);
        assert.equal(result.problems.length, moved ? 0 : 1);
        if (!moved) assert.match(result.problems[0].message, kind === "misfiled" ? /fits “Meter”/ : /more than one draft/);
        else assert.equal(copy.project("DC supply").tests[0].config, "Revised");
        assert.deepEqual(approvedSuites(copy), expected);
        for (const name of expected) assert.deepEqual(copy.project(name).events, w.project(name).events);
        const restored = world();
        assert.deepEqual(restored.load([file(copy.file(), "copy.json", "collection")]).problems, []);
        assert.deepEqual(approvedSuites(restored), expected);
        assert.deepEqual(w.file(), saved);
    }
});
for (const kind of ["draft", "backup", "direct backup"])
test("a separate copy restores a signed listing after rejecting its matching loose " + kind, () => {
    for (const other of [false, true]) {
        const w = world(C.expect(C.create("Rack"), other ? ["Supply", "Meter"] : ["Supply"]));
        const key = kind === "direct backup" ? w.col.suites[0].id : "supply";
        w.load([file(draft(key))], 0);
        review(w.project("Supply"));
        w.col.suites[0].name = "DC supply";
        const saved = w.file();
        const suites = saved.suites.map(({ id, name }) => ({ id, name }));
        const damaged = kind === "draft" ? { ...draft(key), tests: null } : { ...saved.suites[0].project, level: 99 };
        const entries = { "DC supply.json": damaged };
        const opened = files.open(Buffer.from(JSON.stringify({ ...saved, suites, entries }))).data;
        const filled = C.fill(opened, w.col, w.projects);
        assert.deepEqual(filled.carried, ["DC supply"]);
        const copy = world({ ...C.read(opened), id: "copy" });
        const result = copy.load([file(filled.data, "rack.json", "collection")]);
        assert.deepEqual(result.without, other ? ["Meter"] : []);
        assert.equal(result.problems.length, 1);
        assert.match(result.problems[0].message, kind === "draft" ? /tests/i : /needs version 99/);
        assert.deepEqual(approvedSuites(copy), ["DC supply"]);
        assert.deepEqual(copy.file().suites, saved.suites);
        assert.deepEqual(w.file(), saved);
    }
});
for (const kind of ["draft", "backup"])
test("only a readable packed " + kind + " can reserve another listing's project in a copy", () => {
    const w = world();
    w.load([file(draft("psu"))]);
    review(w.project("psu"));
    const saved = w.file(), [{ id, name }] = saved.suites;
    const revised = structuredClone(w.project(name));
    M.apply(revised, { type: "reopen", id: 1 });
    for (const damaged of [true, false]) for (const reverse of [false, true])
    for (const proposed of [name, "DC supply"]) {
        const replacement = kind === "draft" ? { draft: { ...draft("psu"), ...(damaged && { tests: null }) } }
            : { project: { ...M.record(revised), ...(damaged && { level: 99 }) } };
        const suites = [{ id, name: proposed }, { id: "other", name: "Replacement", ...replacement }];
        if (reverse) suites.reverse();
        const opened = files.open(Buffer.from(JSON.stringify({ ...saved, suites }))).data;
        const filled = C.fill(opened, w.col, w.projects);
        assert.deepEqual(filled.carried, damaged ? [name] : []);
        const copy = world({ ...C.read(opened), id: "copy" });
        const result = copy.load([file(filled.data, "rack.json", "collection")]);
        assert.deepEqual(result.without, damaged ? ["Replacement"] : [proposed]);
        assert.equal(result.problems.length, damaged ? 1 : 0);
        if (damaged) assert.match(result.problems[0].message, kind === "draft" ? /tests/i : /needs version 99/);
        assert.deepEqual(approvedSuites(copy), damaged ? [name] : []);
        const restored = world();
        const again = restored.load([file(copy.file(), "copy.json", "collection")]);
        assert.deepEqual(again.problems, []);
        assert.deepEqual(again.without, result.without);
        assert.deepEqual(approvedSuites(restored), damaged ? [name] : []);
        assert.deepEqual(w.file(), saved);
    }
});
test("a separate copy uses a valid loose draft for its listed owner after a rename", () => {
    const w = world(C.expect(C.create("Rack"), ["Power Supply", "Meter"]));
    w.load([file(draft("power-supply"))]);
    review(w.project("Power Supply"));
    w.col.suites[0].name = "DC supply";
    const saved = w.file();
    const suites = saved.suites.map(({ id, name }) => ({ id, name }));
    const revision = draft("power-supply", (d) => d.tests[0].configuration = "Revised");
    for (const entries of [[revision], { "other.json": revision }, { "DC supply.json": revision }]) {
        const opened = files.open(Buffer.from(JSON.stringify({ ...saved, suites, entries }))).data;
        const filled = C.fill(opened, w.col, w.projects);
        assert.deepEqual(filled.carried, []);
        const copy = world({ ...C.read(opened), id: "copy" });
        const result = copy.load([file(filled.data, "rack.json", "collection")]);
        assert.deepEqual(result.problems, []);
        assert.deepEqual(result.without, ["Meter"]);
        assert.deepEqual(approvedSuites(copy), []);
        assert.equal(copy.project("DC supply").tests[0].config, "Revised");
        assert.deepEqual(w.file(), saved);
    }
});
test("JSON in a suite name survives export and reopening as text", () => {
    for (const format of ["procedure-review/1", "hardwaretest-review/1"]) {
        const w = world();
        w.load([file(draft("psu"))]);
        review(w.project("psu"));
        const name = JSON.stringify({ format });
        w.col.suites[0].name = C.suiteName(name);
        const empty = JSON.stringify({ format, empty: true });
        w.col = C.expect(w.col, [empty]);
        const data = w.file();
        const restored = world();
        const result = restored.load([{ file: "saved.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        assert.deepEqual(result.problems, []);
        assert.deepEqual(result.without, [empty]);
        assert.deepEqual(approvedSuites(restored), [name]);
        assert.deepEqual(restored.file().suites, data.suites);
    }
});
test("a suite name with a dot is not taken for a file ending", () => {
    for (const [name, ending] of [["DMM.A", ".review.json"], ["DMM.A", ".json"], ["DMM.Backup", ".json"], ["DMM.Backup", ".project.json"]]) {
        const col = C.expect(C.create("Audit"), ["DMM", name]);
        const w = world(structuredClone(col));
        w.load([file(draft("x"), name + ending)]);
        assert.deepEqual(w.col.suites.map((s) => !!s.project), [false, true], name + ending);
        // The same file inside a collection file, beside the suites it lists.
        const data = { ...world(col).file(), drafts: { [name + ending]: draft("y") } };
        const v = world();
        v.load([file(files.open(Buffer.from(JSON.stringify(data))).data, "all.json", "collection")]);
        assert.deepEqual(v.col.suites.map((s) => [s.name, !!s.project]), [["DMM", false], [name, true]]);
    }
    const w = world(C.expect(C.create("Audit"), ["DMM", "Scope"]));
    w.load([file(draft("x"), "DMM.A.review.json"), file(draft("y"), "scope.review.json")]);
    assert.deepEqual(w.col.suites.map((s) => [s.name, !!s.project]), [["DMM", false], ["Scope", true], ["x", true]]);
});
test("only a changed name or note makes a copy newer", () => {
    const old = { ...C.expect(C.create("Audit", "Mel", "Line 1\nLine 2"), ["a", "b"]), edited: "2026-01-01T00:00:00.000Z" };
    const same = { ...structuredClone(old), ...C.details("Audit ", "Mel", "Line 1\r\nLine 2\r\n") };
    assert.equal(C.stamp(same, old).edited, old.edited);
    assert.equal(C.stamp({ ...old, suites: old.suites.slice(1) }, old).edited, old.edited);
    assert.equal(C.stamp(C.expect(old, ["c"]), old).edited, old.edited);
    const renamed = structuredClone(old);
    renamed.suites[1].name = "c";
    for (const next of [renamed, { ...old, summary: "Other" }, { ...old, auditor: "" }, { ...old, name: "Rack" }])
        assert.ok(C.stamp(next, old).edited > old.edited);
    // The reviewer who only looked at the notes does not undo the one who changed them.
    const looked = world(C.stamp(same, old)),
        wrote = world(C.stamp({ ...old, summary: "Accepted" }, old));
    wrote.load([file(looked.file(), "c.json", "collection")]);
    assert.equal(wrote.col.summary, "Accepted");
    looked.load([file(wrote.file(), "c.json", "collection")]);
    assert.equal(looked.col.summary, "Accepted");
});
test("edits outrank an imported collection even when the local clock is behind", () => {
    for (const edited of [new Date(Date.now() + 3600000).toISOString(), "9999-12-31T23:59:59.999Z"]) {
        const other = world(C.expect(C.create("Rack", "Lee", "Original", "rack", edited), ["Supply"]));
        const old = other.file(), next = structuredClone(other.col);
        Object.assign(next, { name: "Revised", auditor: "Mel", summary: "Accepted" });
        next.suites[0].name = "Bench";
        const local = world(C.stamp(next, other.col));
        assert.ok(Date.parse(local.col.edited) > Date.parse(edited));
        assert.equal(C.stamp(local.col, local.col).edited, local.col.edited);
        const expected = local.file();
        assert.deepEqual(local.load([file(old, "old.json", "collection")]).problems, []);
        assert.deepEqual(local.file(), expected);
        assert.deepEqual(other.load([file(expected, "latest.json", "collection")]).problems, []);
        assert.deepEqual(other.file(), expected);
        const rows = C.sheets(other.col, [{ name: "Bench" }])[0].rows.flat();
        for (const text of ["Mel", "Accepted", "Bench"]) assert.ok(rows.includes(text));
    }
});
function approvedSuites(w) {
    const listed = w.col.suites.map((s) => ({ name: s.name, project: w.projects.get(s.project) }));
    const rows = C.sheets(w.col, listed).find((s) => s.name === "Tests").rows;
    return rows.filter((r) => r.includes("Mel")).map((r) => r[0]);
}
test("a rejected draft or backup cannot rename an existing review", () => {
    const start = C.expect(C.create("Audit"), ["Bench", "Spare"]);
    const here = world(structuredClone(start));
    here.load([file(draft("psu-a"))], 0);
    review(here.project("Bench"));
    here.col.suites[0].name = "Rail A";
    const other = world(structuredClone(start));
    other.load([file(draft("psu-b"))], 0);
    other.col.suites[0].name = "Rail B";
    other.col.suites[1].name = "Scope";
    const packed = other.file().suites[0];
    const { project, ...label } = packed;
    for (const entry of [packed, { ...label, draft: draft("psu-b") }, { ...label, project: { ...project, events: [{}] } }, { ...label, unread: ["lost"] }]) {
        const newer = { ...other.file(), edited: new Date(Date.parse(here.col.edited) + 1000).toISOString() };
        newer.suites[0] = entry;
        const result = here.load([file(newer, "there.json", "collection")]);
        assert.equal(result.problems.length, 1);
        assert.deepEqual(here.col.suites.map((s) => s.name), ["Rail A", "Scope"]);
        const reopened = world();
        assert.deepEqual(reopened.load([file(here.file(), "saved.json", "collection")]).problems, []);
        assert.deepEqual(approvedSuites(reopened), ["Rail A"]);
    }
    const good = here.file();
    good.edited = new Date(Date.parse(good.edited) + 1000).toISOString();
    good.suites[0].name = "New name";
    assert.deepEqual(here.load([file(good, "update.json", "collection")]).problems, []);
    assert.deepEqual(approvedSuites(here), ["New name"]);
});
for (const [id, peerId, name] of [
    ["s1", "s1", "PSU rev B"], ["s1", "peer-s1", "PSU"], ["psu", "peer-s1", "PSU"],
    ["s1", "s1", "DC supply"], ["s1", "peer-s1", "DC supply"], ["psu", "peer-s1", "DC supply"],
]) test("a paired rename waits for its review and can be retried after rejection · " + id + " / " + peerId + " / " + name, () => {
    const suite = { id, name: "PSU original" };
    const renamed = { id, name };
    const signed = M.project("psu");
    M.apply(signed, { type: "import", data: draft("psu") });
    review(signed);
    const findings = (p, text) => {
        const copy = structuredClone(p);
        M.apply(copy, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text });
        return copy;
    };
    const local = findings(signed, "Local");
    const peer = (p) => manualCollection("peer", { id: peerId, name: "PSU rev B", project: M.record(p) });
    for (const reverse of [false, true]) for (const changed of [false, true]) {
        const w = world();
        w.load([manualCollection("original", { ...suite, project: M.record(local) })]);
        const revision = draft("psu");
        if (changed) revision.tests[0].configuration = "Revised";
        const data = { ...w.file(), edited: new Date(Date.parse(w.col.edited) + 1000).toISOString(),
            suites: [renamed], drafts: { "PSU rev B.json": revision } };
        const load = (p) => {
            const entry = { file: "next.json", ...files.open(Buffer.from(JSON.stringify(data))) };
            return w.load(reverse ? [entry, peer(p)] : [peer(p), entry]);
        };
        const check = (name, approved) => {
            assert.deepEqual(w.col.suites.map((s) => s.name), [name]);
            assert.deepEqual(approvedSuites(w), approved);
            const restored = world();
            assert.deepEqual(restored.load([file(w.file(), "saved.json", "collection")]).problems, []);
            assert.deepEqual(approvedSuites(restored), approved);
            assert.deepEqual(restored.project(name).events, w.project(name).events);
        };
        const rejected = load(findings(signed, "Divergent"));
        assert.equal(rejected.problems.length, 2);
        assert.ok(rejected.problems.some((x) => x.message.includes("matching backup")));
        check(suite.name, [suite.name]);
        assert.deepEqual(w.col.suites[0].pendingName, { name, edited: data.edited });
        assert.deepEqual(w.project(suite.name).events, local.events);
        const accepted = load(findings(local, "Continuation"));
        assert.deepEqual(accepted.problems, []);
        assert.equal(accepted.changes[0].name, renamed.name);
        check(renamed.name, changed ? [] : [renamed.name]);
        assert.equal(w.col.suites[0].pendingName, undefined);
    }
});
test("competing paired revisions defer a separate local rename in every file order", () => {
    const signed = M.project("psu");
    M.apply(signed, { type: "import", data: draft("psu") });
    review(signed);
    const findings = (p, text) => {
        const copy = structuredClone(p);
        M.apply(copy, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text });
        return copy;
    };
    const local = findings(signed, "Local");
    const peer = (p) => manualCollection("peer", { id: "peer-s1", name: "PSU", project: M.record(p) });
    const original = "PSU original", name = "DC supply";
    for (const order of ["012", "021", "102", "120", "201", "210"]) {
        const w = world();
        w.load([manualCollection("original", { id: "s1", name: original, project: M.record(local) })]);
        const edited = new Date(Date.parse(w.col.edited) + 1000).toISOString();
        const manifest = (file, data, suites) => ({ file, ...files.open(Buffer.from(JSON.stringify({
            ...data, edited, suites, entries: { "PSU.json": draft("psu") },
        }))) });
        const entry = manifest("local.json", w.file(), [{ id: "s1", name }]);
        const inputs = [peer(findings(signed, "Divergent")), entry, manifest("extra.json", world().file(), [])];
        const rejected = w.load([...order].map((i) => inputs[i]));
        assert.ok(rejected.problems.some((x) => /Same suite/.test(x.message)));
        assert.deepEqual(approvedSuites(w), [original]);
        assert.deepEqual(w.col.suites[0].pendingName, { name, edited });
        assert.deepEqual(w.project(original).events, local.events);
        const accepted = w.load([entry, peer(findings(local, "Continuation"))]);
        assert.deepEqual(accepted.problems, []);
        assert.deepEqual(approvedSuites(w), [name]);
        assert.equal(w.col.suites[0].pendingName, undefined);
    }
});
test("a newer name refused with a duplicate can be applied on retry", () => {
    const start = C.expect(C.create("Audit", "", "", "rack", "2026-01-01T00:00:00Z"), ["Bench"]);
    const src = world(structuredClone(start));
    src.load([file(draft("rails"))], 0);
    review(src.project("Bench"));
    const old = src.file(), newer = src.file();
    newer.edited = "2026-01-02T00:00:00Z";
    newer.suites[0].name = "Rail A";
    const a = file(old, "old.json", "collection"), b = file(newer, "new.json", "collection");
    for (const pair of [[a, b], [b, a]]) {
        const w = world(structuredClone(start));
        assert.equal(w.load(pair).problems.length, 1);
        assert.deepEqual(w.load([b]).problems, []);
        assert.deepEqual(approvedSuites(w), ["Rail A"]);
    }
});
test("copies that gave one suite different drafts never mix them", () => {
    const start = C.expect(C.create("Audit"), ["Bench"]);
    const [here, there] = ["psu-a", "psu-b"].map((id) => {
        const w = world(structuredClone(start));
        w.load([file(draft(id))], 0);
        return w;
    });
    const unread = structuredClone(there.file());
    unread.suites[0] = { id: unread.suites[0].id, name: "Bench", draft: draft("psu-b") };
    review(there.project("Bench"));
    for (const data of [there.file(), unread]) {
        const before = here.file();
        const r = here.load([file(data, "all.json", "collection")]);
        assert.match(r.problems[0].message, /project ID psu-a here and psu-b in the file/);
        assert.deepEqual(here.file().suites, before.suites);
    }
    // The other draft may already be loaded under another suite.
    const both = world(C.expect(C.create("Audit"), ["First", "Second"]));
    both.load([file(draft("psu-a"))], 0);
    const copy = both.file();
    copy.suites = [{ ...copy.suites[1], draft: draft("psu-a") }];
    assert.match(both.load([file(copy, "all.json", "collection")]).problems[0].message, /“First” already uses/);
});
test("an earlier backup never replaces a newer draft or keeps its approvals", () => {
    const old = world();
    old.load([file(draft("psu"))]);
    const plain = structuredClone(M.record(old.project("psu")));
    review(old.project("psu"));
    const w = world();
    w.load([file(draft("psu"))]);
    w.load([file(draft("psu", (d) => (d.tests[0].configuration = "new load")))]);
    assert.deepEqual(actions(w.load([file(plain, "plain.json", "backup")])), ["psu unchanged"]);
    assert.equal(w.project("psu").tests[0].config, "new load");
    w.load([file(M.record(old.project("psu")), "reviewed.json", "backup")]);
    assert.equal(w.project("psu").tests[0].config, "new load");
    assert.equal(w.project("psu").tests[0].review, null);
});
test("adding saved projects never drops one that shares an ID or name", () => {
    const make = (name, id) => {
        const p = M.project(name);
        if (id) M.apply(p, { type: "import", data: draft(id) });
        return p;
    };
    const add = (...list) => C.attach(C.create("Audit"), new Map(), list.map((p, i) => ["p" + i, p]));
    assert.throws(() => add(make("One", "psu"), make("One (copy)", "psu")), /already uses the project ID/);
    assert.deepEqual(add(make("Same"), make("Same")).suites.map((s) => s.project), ["p0", "p1"]);
});
test("a saved project never takes a suite with a similar name from the one it fits", () => {
    const make = (name, id) => {
        const p = M.project(name);
        M.apply(p, { type: "import", data: draft(id) });
        return p;
    };
    const suites = (col) => col.suites.map((s) => [s.name, s.project]);
    // The suite with exactly this name holds another review.
    const w = world(C.expect(C.create("Audit"), ["Rail A", "Other"]));
    w.load([file(draft("rails"))], 0);
    w.col.suites[1].name = "Rail-A";
    const psu = make("Rail A", "psu");
    review(psu);
    const next = C.attach(w.col, w.projects, [["saved", psu]]);
    assert.deepEqual(suites(next), [["Rail A", "p0"], ["Rail-A", null], ["Rail A", "saved"]]);
    // Each chosen project gets the suite with its own name, in either order.
    const [exact, near, other] = [["exact", make("Rail A", "a")], ["near", make("Rail-A", "b")], ["other", make("Rail.A", "c")]];
    const listed = C.expect(C.create("Audit"), ["Rail A"]);
    for (const chosen of [[exact, near], [near, exact]])
        assert.deepEqual(suites(C.attach(listed, new Map(), chosen)), [["Rail A", "exact"], ["Rail-A", "near"]]);
    // A similar name is enough for one project, and never decides between two.
    assert.deepEqual(suites(C.attach(listed, new Map(), [near])), [["Rail A", "near"]]);
    assert.deepEqual(suites(C.attach(listed, new Map(), [near, other])), [["Rail A", null], ["Rail-A", "near"], ["Rail.A", "other"]]);
});
test("two suites with the same name both survive a collection file", () => {
    for (const first of ["draft", "empty"]) {
        const w = world(C.expect(C.create("Audit"), first === "empty" ? ["Same"] : []));
        if (first === "draft") w.load([file(draft("one"))]);
        w.load([file(draft("two"))]);
        review(w.project("two"));
        const two = w.col.suites.findIndex((s) => s.name === "two");
        for (const s of w.col.suites) s.name = "Same";
        const other = world();
        const r = other.load([file(w.file(), "all.json", "collection")]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(other.col.suites.map((s) => [s.name, s.key]), w.col.suites.map((s) => [s.name, s.key]));
        assert.equal(other.projects.get(other.col.suites[two].project).tests[0].review.actor, "Mel");
    }
});
test("suites whose names differ only in punctuation stay separate", () => {
    const w = world();
    assert.deepEqual(actions(w.load([file(draft("rack-1")), file(draft("rack1"))])), ["rack-1 new", "rack1 new"]);
    review(w.project("rack-1"));
    review(w.project("rack1"), 2);
    const all = file(w.file(), "all.json", "collection");
    for (const start of [C.create("Audit"), C.expect(C.create("Audit"), ["rack1"])]) {
        const other = world(start);
        const r = other.load([structuredClone(all)]);
        assert.deepEqual(r.problems, []);
        for (const name of ["rack-1", "rack1"]) {
            assert.equal(other.col.suites.find((s) => s.name === name).key, name);
            assert.deepEqual(other.project(name).events, w.project(name).events);
        }
    }
});
test("the workbook lists only what an earlier sign-off showed", () => {
    const col = C.create("Audit"),
        d = draft("psu");
    d.tests[1].excerpts.push({ ...d.tests[0].excerpts.find((e) => e.id === "port"), id: "loaded" });
    const p = M.project("psu");
    M.apply(p, { type: "import", data: d });
    const row = () => {
        const rows = C.sheets(col, [{ name: "psu", project: p }]).find((s) => s.name === "Tests").rows;
        return rows.find((r) => r.includes(p.tests[1].name)).filter((x) => / L\d/.test(x));
    };
    assert.match(row()[1], /\n/);
    review(p, 2);
    assert.equal(row().length, 2);
    for (const cell of row()) assert.doesNotMatch(cell, /\n/);
    // A current sign-off names every excerpt and the workbook lists them all.
    M.apply(p, { type: "reopen", id: 2 });
    const excerpts = [M.primary, M.target].flatMap((side) => M.covered(p.tests[1], side)).map((e) => e.id);
    while (p.tests[1].questions.some((q) => !q.answer))
        M.apply(p, {
            type: "resolve",
            id: 2,
            index: p.tests[1].questions.findIndex((q) => !q.answer),
            actor: "Mel",
            answer: "CR-1",
        });
    M.apply(p, { type: "review", id: 2, actor: "Mel", excerpts });
    assert.match(row()[1], /\n/);
});
test("a collection saved before files had a version opens with its reviews", () => {
    const saved = require("./earlier.collection.json");
    assert.equal(saved.level, undefined);
    const w = world(C.read(saved));
    const r = w.load([file(structuredClone(saved), "earlier.json", "collection")]);
    assert.deepEqual(r.problems, []);
    assert.deepEqual(r.without, ["Calibration"]);
    const p = w.project("Power supply");
    assert.deepEqual(p.events, saved.suites.find((s) => s.project).project.events);
    assert.equal(C.stats(p).reviewed, 2);
    assert.equal(C.stats(p).findings.length, 1);
});
test("a 30 MB collection of 14 suites survives saving, reopening and copying", () => {
    const w = world();
    const big = (n) =>
        draft("suite-" + n, (d) => {
            // Each test keeps its notes and carries one more long excerpt.
            d.tests = Array.from({ length: 90 }, (_, i) => {
                const t = structuredClone(d.tests[0]);
                const long = { ...t.excerpts.find((e) => e.id === "caller"), id: "long", from: 1000 + i, to: 1000 + i };
                // Different in each test, since code that repeats is saved only once.
                t.excerpts.push({ ...long, text: String(i).padEnd(24000, "x") });
                return { ...t, id: "t" + i, name: "Test " + i };
            });
        });
    assert.deepEqual(w.load(Array.from({ length: 14 }, (_, n) => file(big(n + 1)))).problems, []);
    assert.equal(w.col.suites.length, 14);
    review(w.project("suite-1"));
    const text = Buffer.from(JSON.stringify(w.file()));
    assert.ok(text.length > 30e6, text.length + " bytes");
    const opened = files.open(new Uint8Array(text));
    const other = world(C.read(opened.data));
    assert.deepEqual(other.load([{ file: "all.json", ...opened }]).problems, []);
    assert.deepEqual(other.file(), w.file());
    assert.ok(workbook.build(C.sheets(other.col, other.col.suites.map((s) => ({ name: s.name, project: other.projects.get(s.project) })))).length);
});
test("drafts with repeated code are packed small and match their older form", () => {
    const wide = (id) =>
        draft(id, (d) => {
            const [first] = d.tests;
            d.tests = Array.from({ length: 40 }, (_, i) => ({ ...structuredClone(first), id: "t" + i, name: "Test " + i }));
        });
    // As written by an extractor that repeats the code in every test.
    const old = (id) => validate(wide(id), schema, true);
    const one = C.pack("Audit", ["a", "b"].map((id) => ({ file: id + ".json", kind: "draft", data: old(id) })));
    assert.ok(M.size(one) < M.size({ ...one, suites: one.suites.map((s) => ({ ...s, draft: old(s.id) })) }));
    const w = world(C.expect(C.create("Audit", "Mel"), []));
    assert.deepEqual(w.load([file(one, "all.json", "collection")]).problems, []);
    review(w.project("a"));
    // The older form of a draft is the same draft, so no review reopens.
    assert.deepEqual(actions(w.load([file(old("a")), file(old("b"))])), ["a unchanged", "b unchanged"]);
    assert.ok(w.project("a").tests[0].review);
});
// Two tests that cite the same code, which a saved review holds once.
const repeated = (id, change = () => {}) =>
    draft(id, (d) => {
        const [first] = d.tests;
        d.tests = ["a", "b"].map((t) => ({ ...structuredClone(first), id: t, name: "Test " + t, notes: [] }));
        change(d);
    });
// A backup as version 5 wrote it, with the code repeated in every test.
const version5 = (p) => {
    const old = { ...structuredClone(M.record(p)), level: 5 };
    for (const { cmd } of old.events) if (cmd.type === "import") cmd.data = validate.expand(cmd.data);
    assert.ok(M.size(old) > M.size(M.record(p)));
    return old;
};
test("a backup from version 5 keeps its reviews over a packed copy and when it is packed", () => {
    const p = M.project("psu");
    M.apply(p, { type: "import", data: repeated("psu") });
    review(p);
    const old = version5(p);
    assert.deepEqual(M.replay(old), p);
    const reviewed = (w) => assert.equal(w.project("psu").tests[0].review.actor, "Mel");
    const alone = world();
    assert.deepEqual(actions(alone.load([file(structuredClone(old), "old.json", "backup")])), ["psu new"]);
    reviewed(alone);
    // The same history in both forms.
    for (const next of [old, M.record(p)])
        assert.deepEqual(actions(alone.load([file(structuredClone(next), "again.json", "backup")])), ["psu unchanged"]);
    reviewed(alone);
    const one = C.pack("Audit", [{ file: "old.json", kind: "backup", data: old }]);
    assert.deepEqual(one.suites[0].project, M.record(p));
    const opened = world();
    assert.deepEqual(opened.load([file(one, "all.json", "collection")]).problems, []);
    reviewed(opened);
});
// The same with every piece of code in the list, as another packing rule could write it.
const otherwise = (p) => {
    const file = version5(p);
    for (const { cmd } of file.events) if (cmd.type === "import") {
        const texts = [...new Set(cmd.data.tests.flatMap((t) => t.excerpts.map((e) => e.text)))].reverse();
        for (const t of cmd.data.tests) t.excerpts = t.excerpts.map(({ text, ...e }) => ({ ...e, shared: texts.indexOf(text) }));
        cmd.data.texts = texts;
    }
    assert.notDeepEqual(file.events, p.events);
    return file;
};
test("a file from version 5 with moved labels finds the same boards", () => {
    const at = (s) => new Date(Date.UTC(2030, 0, 1, 0, 0, s)).toISOString();
    const board = (name, key) => {
        const p = M.project(name);
        M.apply(p, { type: "add", names: ["Measure"], group: "Base" }, at(1));
        if (key) M.apply(p, { type: "import", data: repeated(key) }, at(2));
        return p;
    };
    const boards = [board("Rack A"), board("Rack B"), board("Rack C", "supply")];
    for (const record of [M.record, version5, otherwise]) {
        const w = world(C.attach(C.create("Mine"), new Map(), boards.map((p, i) => ["p" + i, p])));
        w.projects = new Map(boards.map((p, i) => ["p" + i, structuredClone(p)]));
        const ids = w.col.suites.map((s) => s.id), [a, b] = boards.map(M.record), c = record(boards[2]);
        const peer = { ...world().file(), id: "peer", suites: [
            { id: ids[2], name: "Rack C", project: c }, { id: ids[1], name: "Rack C", project: b }, { id: ids[0], name: "Rack B", project: a },
        ] };
        const r = w.load([file(structuredClone(peer), "peer.json", "collection")]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(actions(r).sort(), ["Rack A unchanged", "Rack B unchanged", "Rack C unchanged"], record.name);
        assert.equal(w.col.suites.length, 3);
    }
});
test("a collection with a draft that another tool packed opens again", () => {
    const limit = 4 * 1024 * 1024;
    const crowded = (line, tests) => {
        const d = draft("psu"), e = { ...d.tests[0].excerpts[0], from: 1, to: 1, file: "a", symbol: "a" };
        delete e.text;
        return { ...d, texts: [line], tests: Array.from({ length: tests }, (_, i) => ({
            ...d.tests[0], id: "t" + i, notes: [], excerpts: Array.from({ length: 50 }, (_, n) => ({ ...e, id: "e" + n, shared: 0 })),
        })) };
    };
    const big = crowded("x".repeat(80), 400), cut = (d, to) => ({ ...d, tests: d.tests.slice(0, to) });
    assert.ok(M.size(big) < limit);
    const w = world();
    w.load([file(draft("psu")), file(draft("other"))]);
    review(w.project("psu"));
    assert.deepEqual(actions(w.load([file(big)])), ["psu updated"]);
    for (const again of [w.file(), C.pack("Audit", [file(M.record(w.project("psu")), "psu.json", "backup")])]) {
        const opened = world(), r = opened.load([file(again, "all.json", "collection")]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(opened.project("psu"), w.project("psu"));
    }
    // Three characters take less room than their place in the list, so this one grows in the form that is kept.
    const most = crowded("xyz", 1000), { length } = most.tests;
    const fits = Math.floor((length * limit) / M.size(most)) - 1;
    assert.ok(M.size(cut(most, fits)) < limit);
    const before = JSON.stringify(w.file()), refused = w.load([file(cut(most, fits), "most.json")]);
    assert.match(JSON.stringify(refused.problems), /most\.json[^]*Review exceeds 4 MiB/);
    assert.equal(JSON.stringify(w.file()), before);
    // Packing a folder refuses what the app refuses, with the same words.
    const pack = (d) => C.pack("Agent", [file(d, "most.json")]);
    assert.throws(() => pack(cut(most, fits)), /exceeds 4 MiB in the form that this app keeps.*extract\.cjs/);
    // One helper is shared and another one is not, so the file is too large and its small form would fit.
    const helper = "y".repeat(29000), half = (tests) => {
        const d = crowded("x".repeat(81), tests);
        for (const t of d.tests) {
            const { shared, ...e } = t.excerpts[1];
            t.excerpts = [t.excerpts[0], { ...e, text: helper, file: "b" }];
        }
        return d;
    };
    assert.ok(M.size(half(146)) > limit && M.size(M.compact(half(146))) < limit / 10);
    assert.throws(() => M.apply(M.project("x"), { type: "import", data: half(146) }), /Review exceeds 4 MiB\.$/);
    assert.throws(() => pack(half(146)), /Review exceeds 4 MiB\.$/);
    const opened = world();
    assert.deepEqual(actions(opened.load([file(pack(half(140)), "all.json", "collection")])), ["psu new"]);
    assert.deepEqual(opened.project("psu").tests.at(-1).refs.map((r) => r.text.length).sort(), [29000, 81]);
});
test("a backup that grows past the project limit does not keep the others out", () => {
    const d = draft("psu"), { text, ...e } = { ...d.tests[0].excerpts[0], from: 1, to: 1, file: "a", symbol: "a" };
    // Another tool shared a line of 80 characters. The app writes it out in each test, because each draft still fits.
    const backup = (times) => ({ ...M.record(M.project("Psu")), events: Array.from({ length: times }, (_, n) => ({ at: new Date(1e12 + n).toISOString(), cmd: { type: "import", data: {
        ...d, generator: "tool " + n, texts: ["x".repeat(80)],
        tests: Array.from({ length: 300 }, (_, i) => ({ ...d.tests[0], id: "t" + i, notes: [], excerpts: Array.from({ length: 50 }, (_, k) => ({ ...e, id: "e" + k, shared: 0 })) })),
    } } })) });
    const kept = (times) => M.size(M.compact(backup(times).events[0].cmd.data)) * times;
    let times = 1;
    while (kept(times) < M.maxBytes) times++;
    assert.ok(M.size(backup(times)) < M.maxBytes && kept(1) < 4 * 1024 * 1024, "the file and each of its drafts fit");
    assert.throws(() => M.replay(backup(times)), /backup exceeds 24 MiB in the form that this app keeps/);
    assert.throws(() => C.pack("All", [file(draft("other")), file(backup(times), "psu.json", "backup")]), /^Error: psu\.json · .*exceeds 24 MiB/);
    const w = world(), r = w.load([file(backup(times), "psu.json", "backup"), file(draft("other"))]);
    assert.deepEqual(actions(r), ["other new"]);
    assert.match(JSON.stringify(r.problems), /psu\.json[^]*exceeds 24 MiB/);
    // Here every line stays shared. The tool gave the most frequent one the number 0, and the app counts by first use.
    const lines = Array.from({ length: 101 }, (_, i) => ("line " + i + " ").padEnd(90, "x"));
    const numbered = (tests) => ({ ...d, texts: lines, tests: Array.from({ length: tests }, (_, i) => ({ ...d.tests[0], id: "t" + i, notes: [],
        excerpts: Array.from({ length: 50 }, (_, k) => (i < 4 ? (i % 2) * 50 + k + 1 : 0)).map((shared, k) => ({ ...e, id: "e" + k, file: "f" + shared, shared })) })) });
    const grown = (tests) => M.size(M.compact(numbered(tests))), each = (grown(300) - grown(200)) / 100;
    const whole = 200 + Math.floor((4 * 1024 * 1024 - grown(200)) / each) - 1, count = Math.floor(M.maxBytes / grown(whole));
    const last = 200 + Math.ceil((M.maxBytes - count * grown(whole) - grown(200)) / each) + 1;
    const order = { ...M.record(M.project("Psu")), events: Array.from({ length: count + 1 }, (_, n) => ({ at: new Date(1e12 + n).toISOString(),
        cmd: { type: "import", data: { ...numbered(n < count ? whole : last), generator: "tool " + n } } })) };
    assert.ok(grown(whole) <= 4 * 1024 * 1024 && last > 4 && M.size(order) < M.maxBytes, [whole, count, last, M.size(order)].join());
    assert.throws(() => M.replay(order), /backup exceeds 24 MiB in the form that this app keeps/);
    assert.deepEqual(actions(world().load([file(order, "psu.json", "backup"), file(draft("other"))])), ["other new"]);
    const fits = M.replay(backup(times - 2));
    assert.deepEqual(M.replay(M.record(fits)), fits);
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
for (const shape of ["filename", "path", "description", "status", "source", "path map", "json metadata"])
test("healthy legacy drafts still match by name through refresh · " + shape, () => {
    const w = world(), peer = w.file(), name = "Power Supply";
    const extra = { filename: { draft: "power-supply.json" }, path: { draft: "drafts/power-supply.json" },
        description: { project: "Rack 4 port" }, status: {}, source: { source: { path: "tests/psu.py", revision: "r4" } },
        "json metadata": { source: JSON.stringify({ path: "tests/psu.py" }) } }[shape];
    const suites = [{ id: "s0", name, ...extra }, { id: "s1", name: "Signals" }];
    const input = (changed) => {
        const psu = draft("power-supply", (d) => { if (changed) d.tests[0].configuration = "Changed"; });
        const drafts = shape === "path" ? { "power-supply.json": psu, "signals.json": draft("signals") } : [psu, draft("signals")];
        const status = shape === "status" ? { s0: "ready" } : {};
        const fields = shape === "path map" ? { drafts: { s0: "power-supply.json" }, files: drafts } : { drafts };
        return { file: "rack.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, suites, ...fields, status }))) };
    };
    for (const changed of [false, true]) {
        const r = w.load([input(changed)]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(r.without, []);
        assert.deepEqual(w.col.suites.map((s) => s.key), ["power-supply", "signals"]);
        assert.deepEqual(approvedSuites(w), []);
        if (!changed) review(w.project(name));
    }
    assert.equal(w.project(name).tests[0].config, "Changed");
});
for (const route of ["inline", "backup", "loose"])
test("legacy source paths and descriptive fields do not compete with healthy work · " + route, () => {
    const extras = [{ source: ["a.bas", "b.c"] }, { source: "[Rev C] station.py" }, { notes: "{TBD}" }];
    extras.push({ provenance: { generator: "agent/1", sources: ["legacy/psu.py"] } },
        { coverage: { tests: ["Check range"] } }, { meta: { events: ["Bench booked"] } },
        { coverage: { tests: ["[HV] Check range", "{TBD} range"] } }, { meta: { events: ["[Lee] Bench booked"] } },
        { coverage: { tests: "[HV] Check range" } }, { meta: { events: "{TBD} Book bench" } },
        { info: { project: "Rack 4", owner: "Lee", sources: [{ path: "a.bas" }] } });
    extras.push({ notes: "[Lee, tests: 12 of 14 done]" }, { notes: "{project: Rack 4} check wiring" });
    extras.push({ status: { project: "power-supply", tests: 12 } }, { notes: [{ name: "Power Supply", events: 3 }] },
        { status: { project: "power-supply", tests: ["[HV] Check range"] } },
        { comments: { name: "Power Supply", events: ["[Lee] Bench booked"] } },
        { status: { project: "power-supply", tests: "12/14" } }, { status: { name: "Power Supply", events: { passed: 12, failed: 2 } } },
        { status: { name: "Power Supply", events: "none" } }, { comments: { project: "Rack 4", tests: "Checked" } },
        { status: { project: "power-supply", tests: { passed: 12, state: "done" } } },
        { notes: [{ name: "Power Supply", events: "[Lee] check range" }] },
        { meta: { last: { project: "Rack 4", tests: 12 } } }, { status: { name: "Rack 4", events: "0" } });
    if (route !== "loose") extras.push({ project: {} }, { project: { number: "4711" } }, { backup: [] });
    for (const extra of extras) {
        const w = world(), p = M.project("Power Supply"), peer = w.file();
        for (const changed of [false, true]) {
            const d = draft("power-supply", (d) => { if (changed) d.tests[0].configuration = "New"; });
            M.apply(p, { type: "import", data: d });
            if (!changed && route === "backup") review(p);
            const row = { id: "s0", name: p.name, ...extra };
            if (route !== "loose") row.record = route === "backup" ? M.record(p) : d;
            const data = { ...peer, suites: [row], ...(route === "loose" && { drafts: [d] }) };
            const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(r.without, []);
            assert.deepEqual(w.col.suites.map((s) => s.key), ["power-supply"]);
            if (!changed && route !== "backup") review(w.project(p.name));
            assert.deepEqual(approvedSuites(w), changed ? [] : [p.name]);
        }
        assert.equal(w.project(p.name).tests[0].config, "New");
    }
});
test("broken record lists in descriptive fields still compete with an inline draft", () => {
    for (const list of [[], [""], [{}], ['{"id":1}'], ['{"id":']])
    for (const extra of [{ status: { project: "power-supply", tests: list } }, { comments: { name: "Power Supply", events: list } }]) {
        const w = world(), row = { id: "s0", name: "Power Supply", draft: draft("power-supply"), ...extra };
        const data = { ...w.file(), suites: [row] };
        const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        assert.match(r.problems[0].message, /more than one draft or backup/);
        assert.deepEqual(r.without, [row.name]);
    }
});
test("descriptive strings cannot redirect a signed project by ID or entry key", () => {
    const p = M.project("Supply");
    M.apply(p, { type: "import", data: draft("psu") });
    review(p);
    for (const field of ["notes", "description", "status", "custom", "draft", "source"])
    for (const key of ["psu", "batch-a.json"]) for (const reverse of [true, false]) {
        const w = world(), first = { id: "t", name: "Thermal", [field]: key }, second = { id: "s", name: "Supply" };
        const data = { ...w.file(), suites: reverse ? [first, second] : [second, first], entries: { "batch-a.json": M.record(p) } };
        const r = w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        const explicit = field === "draft" || field === "source";
        assert.deepEqual(approvedSuites(w), [explicit ? "Thermal" : "Supply"]);
        assert.deepEqual(r.without, [explicit ? "Supply" : "Thermal"]);
        assert.equal(r.changes[0].confirmMatch, explicit ? "Thermal" : undefined);
    }
});
test("empty metadata cells and a rack label leave loose drafts available on import and refresh", () => {
    for (const field of ["comments", "owners", "paths", "annotations", "rack", "assignments", "counts", "location"])
    for (const empty of ["", null, {}]) {
        const w = world(), peer = w.file(), name = "Power Supply";
        const direct = field === "rack" || field === "location";
        const suites = [{ id: direct ? field : "s0", name }, { id: "s1", name: "Signals" }];
        const metadata = { rack: "Rack 4", location: { location: "Lab 4" }, counts: { s0: 12, s1: 0 },
            assignments: { s0: { owner: "Lee" }, s1: { owner: "Pat" } } }[field] ??
            { s0: empty, s1: field === "paths" ? "src/a.bas" : "Check range" };
        for (const changed of [false, true]) {
            const psu = draft("power-supply", (d) => { if (changed) d.tests[0].configuration = "Changed"; });
            const data = { ...peer, suites, [field]: metadata, drafts: [psu, draft("signals")] };
            const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(w.col.suites.map((s) => s.key), ["power-supply", "signals"]);
            assert.deepEqual(approvedSuites(w), []);
            if (!changed) review(w.project(name));
        }
        assert.equal(w.project(name).tests[0].config, "Changed");
    }
});
test("descriptive fields do not reserve healthy suites by ID or name on import and refresh", () => {
    const name = "Power Supply";
    for (const key of ["s0", name]) for (const [field, value] of [
        ["comments", "[Lee] Check range"], ["comments", "{TBD} range"], ["paths", "[Rev C] station.py"],
        ["comments", "[Lee, tests: 12 of 14 done]"], ["comments", "{project: Rack 4} check wiring"],
        ["owners", { name: "Lee", project: "Rack 4" }], ["status", { tests: 12, reviewed: 3 }],
        ["status", { events: 3 }], ["notes", "[x] wired"],
        ["status", { project: "power-supply", tests: 12, reviewed: 3 }], ["status", { name, events: 3 }],
        ["status", { project: "power-supply", tests: ["[HV] Check range"] }], ["comments", { name, events: ["[Lee] Bench booked"] }],
        ["owners", { name, events: "3" }], ["counts", { project: "power-supply", tests: 0 }],
        ["assignments", { owner: "Lee", project: "Rack 4" }], ["owners", { name: "Lee", events: 3 }],
        ["assignments", { name: "Lee", project: "Rack 4" }], ["assignments", { project: "psu", revision: "B" }],
        ["info", { project: "Rack 4", owner: "Lee", sources: ["a.bas"] }],
        ["info", { project: "Rack 4", owner: "Lee", sources: [{ path: "a.bas" }] }],
        ["info", { generator: "agent/1", sources: ["legacy/psu.py"] }],
        ["coverage", { tests: ["Check range"] }], ["meta", { events: ["Bench booked"] }],
        ["coverage", { tests: ["[HV] Check range"] }], ["meta", { events: ["[Lee] Bench booked"] }],
        ["info", { events: "{TBD} Book bench" }],
        ["counts", JSON.stringify({ project: "power-supply", tests: 12 })],
        ["assignments", JSON.stringify({ project: "Rack 4", owner: "Lee" })],
        ["status", { project: "power-supply", tests: "12/14" }], ["status", { project: "power-supply", tests: { passed: 12, failed: 2 } }],
        ["status", { name, events: "none" }], ["comments", { name, events: "Checked" }],
        ["status", { name, events: "" }], ["owners", { name, events: null }], ["paths", { project: name, tests: "[Rev C] other.json" }],
        ["status", { last: { project: "power-supply", tests: 12 } }],
    ]) {
        const w = world(), peer = w.file();
        const suites = [{ id: "s0", name }, { id: "s1", name: "Signals" }];
        for (const changed of [false, true]) {
            const psu = draft("power-supply", (d) => { if (changed) d.tests[0].configuration = "Changed"; });
            const data = { ...peer, suites, [field]: field === "notes" ? [value] : { [key]: value }, drafts: [psu, draft("signals")] };
            const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(w.col.suites.map((s) => s.key), ["power-supply", "signals"]);
            assert.deepEqual(approvedSuites(w), []);
            if (!changed) review(w.project(name));
        }
        assert.equal(w.project(name).tests[0].config, "Changed");
    }
});
test("descriptive tables can use literal field names without claiming reviews", () => {
    const w = world(), name = "Power Supply";
    const peer = { ...w.file(), suites: [{ id: "project", name }, { id: "tests", name: "Other" }],
        paths: { project: "suites/psu.json", tests: "[Rev C] other.json" },
        status: { name, events: null }, comments: { name, events: "[Lee] Check range" } };
    for (const changed of [false, true]) {
        const psu = draft("power-supply", (d) => { if (changed) d.tests[0].configuration = "Changed"; });
        const data = { ...peer, drafts: [psu, draft("other")] };
        const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(w.col.suites.map((s) => s.key), ["power-supply", "other"]);
        assert.deepEqual(approvedSuites(w), []);
        if (!changed) review(w.project(name));
    }
    assert.equal(w.project(name).tests[0].config, "Changed");
});
test("metadata tables keyed by reference leave a healthy draft available", () => {
    for (const hint of ["power-supply", "drafts/power-supply.json"]) {
        const w = world(), name = "Power Supply";
        const tables = hint === "power-supply" ? { paths: { [hint]: "drafts/psu.json" } } :
            { checksums: { [hint]: "ab12" }, lengths: { [hint]: 84 }, status: { [hint]: { ready: true } } };
        const data = { ...w.file(), suites: [{ id: "s0", name, draft: hint }], ...tables, drafts: [draft("power-supply")],
            description: "{TBD} Rack audit", files: { "Power Supply.json": { sha256: "abc" } } };
        const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(w.col.suites.map((s) => s.key), ["power-supply"]);
    }
});
test("amending the name and text survives identical display strings, replay and workbook export", () => {
    const p = M.project("Supply"), actor = "Alex · QA", text = "Checked";
    M.apply(p, { type: "import", data: draft("core") });
    const t = p.tests[0], index = t.questions.length;
    M.apply(p, { type: "flag", id: 1, owner: actor, text });
    M.apply(p, { type: "resolve", id: 1, index: 0, actor, answer: text });
    for (const kind of ["Finding", "Response"]) M.apply(p, { type: "evidence", id: 1, kind, actor, text, note: 1 });
    for (const [item, i] of [["question", index], ["answer", 0], ["evidence", 0], ["evidence", 1]]) {
        const cmd = { type: "amend", id: 1, item, index: i, actor: "Lee", name: "Alex", text: "QA · Checked" };
        assert.equal(M.apply(p, cmd), true);
        assert.match(t.history.at(-1).message, /"Alex · QA".*"Checked".*"Alex".*"QA · Checked"/);
        const count = p.events.length;
        assert.equal(M.apply(p, cmd), false);
        assert.equal(p.events.length, count);
    }
    const project = M.replay(JSON.parse(JSON.stringify(M.record(p))));
    assert.deepEqual(project.tests[0], t);
    assert.deepEqual(t.questions[0].said, { name: "Alex", answer: "QA · Checked" });
    assert.equal(t.questions[0].answer, "Alex · QA · Checked");
    const sheets = C.sheets(C.create("Rack"), [{ name: "Supply", project }]);
    const rows = (name) => sheets.find((s) => s.name === name).rows.slice(1);
    assert.deepEqual(rows("Questions")[index].slice(5, 7), ["Alex", "QA · Checked"]);
    assert.deepEqual(rows("Findings and evidence").map((r) => r.slice(3, 6)),
        [["Finding", "QA · Checked", "Alex"], ["Response", "QA · Checked", "Alex"]]);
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
        [() => ({}), { psu: JSON.stringify(drafts[0]), bus: JSON.stringify(drafts[1]) }],
        [() => ({}), { drafts: { "signals.json": drafts[1], "power-supply.json": drafts[0] } }],
        [() => ({}), { projects: backups }],
        [(i) => ({ project: ["signals", "power-supply"][i] }), { drafts }],
    ]) {
        const r = load(suites, extra);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(actions(r).sort(), both);
        assert.equal(r.next.suites.length, 2);
    }
    // A value is part of the name, and nothing is guessed between similar ones.
    const place = (listed, ...ids) => {
        const data = {
            ...{ format: "hardwaretest-review-collection/1", id: "hand", edited: new Date(0).toISOString() },
            ...{ name: "Hand", suites: listed.map((name, i) => ({ id: "s" + i, name })), drafts: ids.map((id) => draft(id)) },
        };
        const { data: opened } = files.open(Buffer.from(JSON.stringify(data)));
        return opened.suites.map((s) => [s.name ?? null, s.draft?.project ?? null]);
    };
    for (const listed of [["PSU 1.5V", "PSU 15V"], ["PSU 15V", "PSU 1.5V"]])
        for (const ids of [["psu-15v", "psu-1.5v"], ["psu-1.5v", "psu-15v"]])
            assert.deepEqual(
                place(listed, ...ids),
                listed.map((name) => [name, name === "PSU 15V" ? "psu-15v" : "psu-1.5v"]),
            );
    assert.deepEqual(place(["PSU -15V", "PSU 15V"], "psu-15v"), [["PSU -15V", null], ["PSU 15V", "psu-15v"]]);
    assert.deepEqual(place(["PSU", "P.S.U"], "p-s-u"), [["PSU", null], ["P.S.U", null], ["p-s-u", "p-s-u"]]);
    assert.deepEqual(place(["Psu"], "p-su", "psu"), [["Psu", null], ["p-su", "p-su"], ["psu", "psu"]]);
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
test("a legacy backup at the history limit has room for its version on export", () => {
    const signed = signedManual("PSU");
    const { level, ...legacy } = M.record(signed);
    const restored = M.replay(legacy);
    const marker = C.projectSize(restored) - M.size(legacy);
    assert.equal(marker, Buffer.byteLength(',"level":' + level));
    assert.equal(M.maxBytes - marker, 24 * 1024 * 1024);
    const rack = manualCollection("legacy", { id: "a", name: legacy.name, project: legacy },
        { id: "b", name: "Meter", draft: draft("meter") });
    delete rack.data.level;
    const w = world();
    assert.deepEqual(w.load([rack]).problems, []);
    const saved = w.file();
    assert.equal(saved.suites[0].project.level, level);
    assert.equal(C.maxBytes - 201 * marker, 200 * 1024 * 1024);
    const copy = world();
    assert.deepEqual(copy.load([file(saved, "saved.json", "collection")]).problems, []);
    assert.deepEqual(copy.file().suites, saved.suites);
    assert.deepEqual(approvedSuites(copy), ["PSU"]);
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
test("a newer backup level refuses the whole input before loading siblings or details", () => {
    const w = world();
    w.load([file(draft("psu"))]);
    review(w.project("psu"));
    const saved = w.file(), [row] = saved.suites;
    const sibling = { id: "meter", name: "Meter", draft: draft("meter") };
    const slot = { id: row.id, name: row.name };
    const open = (level, suite, extra = {}) => {
        const data = { ...saved, level, summary: "Later", suites: [suite, sibling], ...extra };
        return { file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) };
    };
    for (const level of [undefined, 2, M.level]) for (const record of [row.project, saved]) {
        const newer = { ...record, level: M.level + 1 };
        for (const item of [newer, JSON.stringify(newer), { data: newer }, [draft("a"), newer], JSON.stringify({ data: newer })]) {
            for (const [suite, extra] of [[{ ...slot, project: item }], [slot, { backups: [item] }],
                [slot, { entries: { psu: item } }], [slot, { status: { psu: item } }]]) {
                assert.throws(() => w.load([open(level, suite, extra)]), new RegExp("needs version " + (M.level + 1)));
                assert.deepEqual(w.file(), saved);
                assert.deepEqual(approvedSuites(w), ["psu"]);
            }
        }
    }
    const damaged = { ...row, project: { ...row.project, level: null } };
    const r = w.load([open(M.level, damaged)]);
    assert.match(r.problems[0].message, /Invalid version/);
    assert.deepEqual(w.col.suites.map((s) => s.key), ["psu", "meter"]);
    assert.deepEqual(approvedSuites(w), ["psu"]);
});
for (const format of ["procedure-review/2", "hardwaretest-review/2", "hardwaretest-review-collection/12"])
test("a newer nested format cannot silently relabel an approval · " + format, () => {
    const w = world();
    w.load([file(draft("psu"))]);
    review(w.project("psu"));
    const [owner] = w.col.suites;
    owner.name = "PSU";
    const saved = w.file(), revised = structuredClone(w.project(owner.name));
    M.apply(revised, { type: "reopen", id: 1 });
    const edited = new Date(Date.parse(saved.edited) + 1000).toISOString();
    const slot = { id: owner.id, name: "DC supply" };
    const sibling = { id: "spare", name: "Meter", draft: draft("meter") };
    const open = (row, entries) => {
        const data = { ...saved, edited, suites: [sibling, row], entries };
        return { file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) };
    };
    const incoming = format.startsWith("procedure-") ? draft("psu") : M.record(revised);
    const future = { ...incoming, format };
    // The outer backup and collection can both have current markers
    // even though an import in the history needs a newer reader.
    const backup = structuredClone(M.record(revised));
    backup.events.find((e) => e.cmd.type === "import").cmd.data.format = format;
    assert.throws(() => files.open(Buffer.from(JSON.stringify(backup)), M.readable), /newer version/);
    for (const item of [backup, JSON.stringify(backup)]) {
        for (const [row, entries] of [[{ ...slot, project: item }], [slot, [item]], [slot, { bad: { data: item } }]]) {
            assert.throws(() => w.load([open(row, entries)]), /newer version of Procedure Review/);
            assert.deepEqual(w.file(), saved);
            assert.deepEqual(approvedSuites(w), ["PSU"]);
        }
    }
    for (const nested of [future, JSON.stringify(future)])
    for (const record of [{ data: nested }, { draft: nested }, { backup: nested }, { project: nested },
        { data: [{ backup: nested }] }, [draft("psu"), nested]]) for (const wrapped of [record, JSON.stringify(record)]) {
        for (const extra of [{ records: { [slot.id]: wrapped } }, { [slot.id]: wrapped }, { batch: { [slot.id]: wrapped } },
            { entries: { [slot.id]: wrapped } }]) {
            const data = { ...saved, edited, suites: [slot], ...extra };
            assert.throws(() => files.open(Buffer.from(JSON.stringify(data)), M.readable), /newer version/);
        }
        assert.throws(() => open({ ...slot, draft: wrapped }), /newer version/);
    }
    for (const item of [future, JSON.stringify(future)]) {
        for (const [row, entries] of [
            [slot, item], [slot, [item]], [slot, { "DC supply.json": item }],
            [slot, { [slot.id]: [draft("psu"), future] }], [slot, { [slot.id]: { data: future } }],
            [{ ...slot, backup: item }], [{ ...slot, project: M.record(revised), other: item }],
        ]) {
            assert.throws(() => w.load([open(row, entries)]), /newer version of Procedure Review/);
            assert.deepEqual(w.file(), saved);
            assert.deepEqual(approvedSuites(w), ["PSU"]);
        }
    }
    const retry = w.load([open({ ...slot, project: M.record(revised) })]);
    assert.deepEqual(retry.problems, []);
    assert.deepEqual(retry.without, []);
    assert.deepEqual(w.col.suites.map((s) => s.name), ["DC supply", "Meter"]);
    assert.deepEqual(w.project("DC supply").events, revised.events);
    assert.deepEqual(approvedSuites(w), []);
});
test("a malformed suite cannot claim a loose file or mask a version error", () => {
    const open = (data) => files.open(Buffer.from(JSON.stringify(data)));
    for (const value of ["s1", 1, true, null, false, []])
        for (const extra of [M.record(M.project("Manual")), { format: "procedure-review/1" }]) {
            const data = { ...world().file(), suites: [value], extra };
            const newer = { ...data, level: M.level + 1 };
            assert.throws(() => files.open(Buffer.from(JSON.stringify(newer)), M.readable), /needs version/);
            assert.throws(() => C.read(open(newer).data), /needs version/);
            const damaged = { ...open(data), file: "damaged.json" };
            const good = file(draft("good"));
            for (const inputs of [[damaged, good], [good, damaged]]) {
                const w = world();
                const r = w.load(inputs);
                assert.deepEqual(actions(r), ["good new"]);
                assert.deepEqual(r.problems, [{ file: "damaged.json", message: "Invalid suite ID in the collection file." }]);
            }
        }
});
test("unknown suite fields are reported even when their names match inherited properties", () => {
    for (const key of ["toString", "constructor", "valueOf", "__proto__"]) {
        const data = { ...world().file(), suites: [{ id: "s1", name: "Power", [key]: "unreadable" }] };
        const input = files.open(Buffer.from(JSON.stringify(data)));
        assert.deepEqual(input.data.suites[0].unread, [key]);
        assert.ok(world().load([{ ...input, file: "audit.json" }]).problems[0].message.includes(key));
    }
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
test("a copy never fills a missing suite from another one with its name", () => {
    const w = world();
    w.load([file(draft("two"))]);
    review(w.project("two"));
    w.col.suites.unshift({ id: "empty", name: "two", key: null, project: null });
    const bare = w.file();
    const copied = (data) => {
        const filled = C.fill(data, w.col, w.projects);
        const copy = world({ ...C.read(filled.data), id: "copy" });
        copy.load([file(filled.data, "c.json", "collection")]);
        return copy.col.suites.map((s) => copy.projects.get(s.project)?.tests[0].review?.actor ?? null);
    };
    assert.deepEqual(copied(bare), [null, "Mel"]);
    // Neither does a list without drafts, whatever IDs it uses.
    const names = structuredClone(bare);
    for (const s of names.suites) delete s.project;
    assert.deepEqual(copied(names), [null, "Mel"]);
    names.suites.forEach((s, i) => (s.id = "new" + i));
    // Both have the name of the reviewed suite, so neither takes its approval.
    assert.deepEqual(copied(names), [null, null]);
    names.suites.shift();
    assert.deepEqual(copied(names), ["Mel"]);
    // One project in two suites of a file would approve the same tests twice.
    const twice = structuredClone(bare);
    twice.suites[0].project = twice.suites[1].project;
    const r = world({ ...C.read(twice), id: "copy" }).load([file(twice, "c.json", "collection")]);
    assert.equal(r.changes.length, 1);
    assert.match(r.problems[0].message, /already uses the project ID two/);
});
test("a copy gives a review only to the suite with its exact name, in any order", () => {
    const w = world(C.expect(C.create("Audit"), ["Power Supply"]));
    w.load([file(draft("power-supply"))]);
    review(w.project("Power Supply"));
    for (const [names, exact] of [
        [["Power-Supply", "Power Supply"], 1],
        [["Power Supply", "Power-Supply"], 0],
        [["Power-Supply", "Power_Supply"], -1],
        [["Power-Supply"], 0],
    ])
        for (const own of [false, true]) {
            const suites = names.map((name, i) => ({ id: "new" + i, name }));
            // The suite with the exact name can also bring a draft of its own.
            if (own && names.length > 1 && exact >= 0) suites[exact].draft = draft("other");
            const { data } = C.fill({ ...w.file(), suites }, w.col, w.projects);
            const copy = world({ ...C.read(data), id: "copy" });
            assert.deepEqual(copy.load([file(data, "c.json", "collection")]).problems, []);
            const listed = copy.col.suites.map((s) => ({ ...s, project: copy.projects.get(s.project) }));
            const wanted = names.map((_, i) => (i === exact && !suites[i].draft ? 1 : 0));
            assert.deepEqual(listed.map((s) => s.project?.tests.filter((t) => t.review).length ?? 0), wanted);
            // The workbook shows the approval beside that suite only.
            const tests = C.sheets(copy.col, listed).find((s) => s.name === "Tests").rows;
            const approved = tests.filter((r) => r.includes("Mel")).map((r) => r[0]);
            assert.deepEqual(approved, names.filter((_, i) => wanted[i]));
        }
});
test("a backup goes by the name inside it, not by the file name it was saved under", () => {
    const backup = (name, as = files.saved(name)) => {
        const w = world(C.expect(C.create("Audit"), [name]));
        w.load([file(draft("rail"), name + ".json")], 0);
        review(w.project(name));
        return file({ ...M.record(w.project(name)), name }, as + ".project.json", "backup");
    };
    const reviewed = (w) => w.col.suites.map((s) => [s.name, !!s.project && C.stats(w.projects.get(s.project)).reviewed]);
    for (const [name, other] of [["+5 V rail", "5 V rail"], ["±5 V", "5 V"], ["/CS low", "CS low"], ["CH 1.2", "CH 1-2"], ["10 mΩ", "10 m"]]) {
        let w = world(C.expect(C.create("Audit"), [other]));
        assert.deepEqual(w.load([backup(name)]).problems, []);
        assert.deepEqual(reviewed(w), [[other, false], [name, 1]]);
        w = world(C.expect(C.create("Audit"), [other, name]));
        assert.deepEqual(w.load([backup(name)]).problems, []);
        assert.deepEqual(reviewed(w), [[other, false], [name, 1]]);
        // Somebody can also give the file the other suite's name.
        w = world(C.expect(C.create("Audit"), [other]));
        w.load([backup(name, other)]);
        assert.equal(reviewed(w)[0][1], false);
        w = world(C.expect(C.create("Audit"), [other, name]));
        assert.match(w.load([backup(name, other)]).problems[0]?.message ?? "", /fits “.*” but its contents fit “/);
        // The same inside a collection file that keeps its backups elsewhere.
        const data = { ...world().file(), suites: [{ id: "s0", name: other }], drafts: { [files.saved(name)]: backup(name).data } };
        const read = files.open(Buffer.from(JSON.stringify(data))).data;
        assert.equal(read.suites.find((s) => s.name === other).project, undefined);
    }
});
test("a suite ID is not an alternate name for matching a loose review", () => {
    for (const [id, name, other] of [["5-V-rail", "+5 V rail", "5 V rail"], ["CS-low", "/CS low", "CS low"], ["10mhz", "10 mHz", "10 MHz"]]) {
        const p = M.project(other);
        M.apply(p, { type: "import", data: draft("p1") });
        review(p);
        for (const projects of [[M.record(p)], { [files.saved(other) + ".project.json"]: M.record(p) }]) {
            const raw = { ...world().file(), suites: [{ id, name }], projects };
            const w = world();
            const r = w.load([{ ...files.open(Buffer.from(JSON.stringify(raw))), file: "rack.json" }]);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(w.col.suites.map((s) => s.key), [null, "p1"]);
            assert.deepEqual(approvedSuites(w), [other]);
        }
    }
});
test("a leading M in a title or model number need not be a unit", () => {
    for (const name of ["Fixture MK2", "My Board", "MC Power", "Main", "Motor Control", "MR Sensor", "MP Output", "MD Module", "MPAC Bus",
        "MOSFETs", "MCUs", "MAP Sensor", "Map Check", "Pin Map", "Register Map", "Memory Map",
        "MVP Board", "5 MP Camera", "Channel 2 Motor", "Rev 3 Main", "MLX90614 Sensor", "MSR Reader", "MCD Board"]) {
        const key = name.toLowerCase().replaceAll(" ", "-");
        const packed = { ...world().file(), suites: [{ id: "s1", name: key, draft: draft(key) }] };
        for (const input of [file(draft(key)), file(packed, "pack.json", "collection")]) {
            const w = world(C.expect(C.create("Audit"), [name]));
            assert.deepEqual(w.load([input]).problems, []);
            assert.deepEqual(w.col.suites.map((s) => [s.name, s.key]), [[name, key]]);
        }
    }
});
test("ordinary hardware names with S still match their draft IDs and manual backups", () => {
    const names = ["I2S Bus", "4S Battery", "Phase R", "Phase S", "Phase T"];
    for (const order of [names, names.toReversed()]) {
        const w = world(C.expect(C.create("Audit"), names));
        const r = w.load(order.map((name) => file(draft(name.toLowerCase().replaceAll(" ", "-")))));
        assert.deepEqual(r.problems, []);
        assert.deepEqual(r.without, []);
        assert.deepEqual(w.col.suites.map((s) => s.name), names);
    }
    for (const name of ["Phase-S", "Phase (S)"]) {
        const w = world(C.expect(C.create("Audit"), names));
        assert.deepEqual(actions(w.load([manualBackup(signedManual(name))])), ["Phase S new"]);
        assert.deepEqual(approvedSuites(w), ["Phase S"]);
    }
    assert.equal(files.plain("100 S"), files.plain("100-S"));
    assert.notEqual(files.plain("100 S"), files.plain("100 s"));
});
test("compound units preserve prefix case through sign-off and export", () => {
    const units = ["Wh", "Ah", "VA", "VDC", "VAC", "Arms", "Wpeak", "Vpp", "Hz", "F", "H", "S", "Ω", "VArh", "Nm",
        "Vp", "Vpk", "Wmin", "J", "T", "bar", "Pa", "Wb", "mol", "rad", "s", "g", "m", "N", "C", "K"];
    const pairs = units.flatMap((unit) => [
        ["10 m" + unit, "10 M" + unit],
        ["m" + unit + " range", "M" + unit + " range"],
    ]);
    pairs.push(["10 mRad dose", "10 MRad dose"], ["mPa", "MPA"], ["mBar", "MBar"], ["mVolt", "MVolt"], ["mTorr", "MTorr"]);
    for (const scale of ["", "n", "u", "µ", "μ", "k", "p"])
        pairs.push(["100 " + scale + "S range", "100 " + scale + "s range"]);
    pairs.push(["10 mS", "10 ms"], ["10 MS", "10 Ms"], ["mS range", "ms range"], ["MS range", "Ms range"]);
    pairs.push(["DMM mΩ range", "DMM MΩ range"], ["DMM mΩ range", "DMM MΩ range"]);
    for (const prefix of ["m", "M"])
        assert.equal(files.plain(prefix + "Ω range"), files.plain(prefix + "Ω range"));
    for (const pair of pairs) {
        for (const [name, other] of [pair, pair.toReversed()]) {
            assert.deepEqual(C.expect(C.create("Audit"), [name, other]).suites.map((s) => s.name), [name, other]);
            const p = M.project(name);
            M.apply(p, { type: "import", data: draft("meter") });
            review(p);
            const backup = file(M.record(p), files.saved(name) + ".project.json", "backup");
            const packed = file({ ...world().file(), suites: [{ id: "s1", name, project: backup.data }] }, "all.json", "collection");
            const listed = C.expect(C.create("Audit"), [other]);
            for (const input of [backup, packed, null]) {
                const w = world(listed);
                if (input) assert.deepEqual(w.load([input]).problems, []);
                else {
                    w.col = C.attach(w.col, w.projects, [["saved", p]]);
                    w.projects.set("saved", p);
                }
                assert.deepEqual(w.col.suites.map((s) => s.key), [null, "meter"], name);
                assert.deepEqual(approvedSuites(w), [name]);
            }
        }
    }
});
test("a backup's project ID can identify a holder but is not a second suite name", () => {
    for (const [name, other, key] of [["+5 V rail", "5 V rail", "5-V-rail"], ["/CS low", "CS low", "CS-low"], ["10 mHz", "10 MHz", "10mhz"]]) {
        const p = M.project(name);
        M.apply(p, { type: "import", data: draft(key) });
        review(p);
        const backup = file(M.record(p), files.saved(name) + ".project.json", "backup");
        for (const names of [[other], [other, name], [name, other]]) {
            const suites = names.map((name, i) => ({ id: "s" + i, name }));
            const data = { ...world().file(), suites, entries: { [backup.file]: backup.data } };
            const loose = { ...files.open(Buffer.from(JSON.stringify(data))), file: "pack.json" };
            const packed = file({ ...world().file(), suites: [{ id: "p", name, project: backup.data }] }, "all.json", "collection");
            const saved = world(C.expect(C.create("Audit"), names));
            saved.col = C.attach(saved.col, saved.projects, [["saved", p]]);
            saved.projects.set("saved", p);
            const load = (input) => {
                const w = world(C.expect(C.create("Audit"), input === loose ? [] : names));
                assert.deepEqual(w.load([input]).problems, []);
                return w;
            };
            for (const w of [load(backup), load(loose), load(packed), saved]) {
                assert.equal(w.col.suites.length, 2);
                assert.equal(w.project(other), undefined);
                assert.deepEqual(w.project(name).tests[0].review, p.tests[0].review);
                assert.deepEqual(approvedSuites(w), [name]);
            }
        }
        const sibling = file(draft("other"), other + ".json");
        for (const pair of [[sibling, backup], [backup, sibling]]) {
            const w = world(C.expect(C.create("Audit"), [other]));
            assert.deepEqual(w.load(pair).problems, []);
            assert.deepEqual(w.col.suites.map((s) => [s.name, s.key]), [[other, "other"], [name, key]]);
        }
        const held = world(C.expect(C.create("Audit"), ["Assigned", name]));
        held.load([file(draft(key))], 0);
        assert.deepEqual(held.load([backup]).problems, []);
        assert.deepEqual(held.project("Assigned").tests[0].review, p.tests[0].review);
        assert.equal(held.project(name), undefined);
    }
});
test("an expected suite waits for the file with its exact name, in any order", () => {
    const named = (name, key) => file({ ...M.record(M.project(name)), events: imported(key) }, key + ".project.json", "backup");
    const imported = (key) => {
        const w = world();
        w.load([file(draft(key))]);
        return M.record(w.project(key)).events;
    };
    const both = [named("Power-Supply", "a"), named("Power Supply", "b")];
    for (const inputs of [both, both.toReversed()]) {
        const w = world(C.expect(C.create("Audit"), ["Power Supply"]));
        assert.deepEqual(w.load(inputs).problems, []);
        assert.deepEqual(w.col.suites.map((s) => [s.name, s.key]), [["Power Supply", "b"], ["Power-Supply", "a"]]);
    }
});
test("a copy does not take a suite whose later draft the file holds elsewhere", () => {
    const w = world();
    w.load([file(draft("a"))]);
    M.apply(w.project("a"), { type: "import", data: draft("b") });
    const names = w.file();
    delete names.suites[0].project;
    assert.deepEqual(C.fill(names, w.col, w.projects).carried, ["a"]);
    names.suites.unshift({ id: "other", name: "Other", draft: draft("b") });
    const { data, carried } = C.fill(names, w.col, w.projects);
    assert.deepEqual(carried, []);
    const copy = world({ ...C.read(data), id: "copy" });
    assert.deepEqual(copy.load([file(data, "c.json", "collection")]).problems, []);
    assert.deepEqual(copy.col.suites.map((s) => [s.name, !!s.project]), [["Other", true], ["a", false]]);
});
test("a draft loaded inside an open suite follows the same rules as the overview", () => {
    const w = world(C.expect(C.create("Audit"), ["Manual"]));
    w.load([file(draft("psu"))]);
    const manual = M.project("Manual");
    w.projects.set("m", manual);
    w.col.suites[0].project = "m";
    assert.throws(() => C.accepts(w.col, w.projects, "m", manual, "psu"), /“psu” already uses the project ID psu/);
    C.accepts(w.col, w.projects, "m", manual, "signals");
    M.apply(manual, { type: "import", data: draft("signals") });
    C.accepts(w.col, w.projects, "m", manual, "signals");
    assert.throws(() => C.accepts(w.col, w.projects, "m", manual, "other"), /the suite uses signals/);
    C.accepts(w.col, w.projects, "elsewhere", M.project("x"), "psu");
    // A project that already holds two drafts keeps both, and neither starts a new suite.
    M.apply(manual, { type: "import", data: draft("other") });
    w.col.suites[0].key = C.keyOf(manual);
    const changed = (text) => file(draft("other", (d) => (d.tests[0].name = text)), "other.json");
    assert.deepEqual(actions(w.load([changed("Changed")])), ["Manual updated"]);
    assert.deepEqual(actions(w.load([changed("Again")], 0)), ["Manual updated"]);
    assert.deepEqual(w.col.suites.map((s) => s.key), ["signals", "psu"]);
    assert.ok(manual.events.length + 2 === w.project("Manual").events.length);
    assert.match(w.load([file(draft("else"))], 0).problems[0].message, /the suite uses signals/);
    // Both at once would need two changes to one suite.
    const r = w.load([file(draft("signals"), "signals.json"), changed("Once more")]);
    assert.match(r.problems[0].message, /“Manual” holds this draft and signals.json/);
    // The same holds inside a collection file, in either order.
    const pack = (...ids) => file(C.pack("From agent", ids.map((id) => ({ kind: "draft",
        data: draft(id, (d) => (d.tests[0].name = "Packed " + id)) }))), "pack.json", "collection");
    assert.deepEqual(actions(w.load([pack("other")])), ["Manual updated"]);
    assert.equal(w.project("Manual").tests.find((t) => t.name === "Packed other")?.name, "Packed other");
    for (const ids of [["signals", "other"], ["other", "signals"]])
        assert.match(w.load([pack(...ids)]).problems[0].message, /“Manual” holds this draft and /);
    assert.deepEqual(w.col.suites.map((s) => s.key), ["signals", "psu"]);
});
test("a slash in a collection label is part of the suite name, not a path", () => {
    for (const [name, other] of [["/CS low", "CS low"], ["5V / 12V", "12V"]]) {
        const p = M.project(name);
        M.apply(p, { type: "import", data: draft("p1") });
        review(p);
        for (const value of [draft("p1"), M.record(p)]) {
            const suites = [{ id: "s0", name }, { id: "s1", name: other }];
            const data = { ...world().file(), suites, entries: { [name]: value } };
            const w = world();
            const r = w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(w.col.suites.map((s) => s.key), ["p1", null]);
            if (value.events) assert.deepEqual(w.project(name).tests[0].review, p.tests[0].review);
        }
    }
});
test("slashes in loose collection labels survive manual history comparisons and replay", () => {
    for (const [name, other] of [["/CS low", "CS low"], ["5V / 12V", "12V"]]) {
        const p = signedManual(name);
        for (const order of [[name, other], [other, name]]) {
            const suites = order.map((label, i) => ({ id: "s" + i, name: label }));
            const data = { ...world().file(), suites, entries: { [name]: M.record(p) } };
            const w = world();
            const r = w.load([{ file: "folder/rack.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(r.without, [other]);
            assert.deepEqual(approvedSuites(w), [name]);
            const reopened = world();
            assert.deepEqual(reopened.load([file(w.file(), "again.json", "collection")]).problems, []);
            assert.deepEqual(approvedSuites(reopened), [name]);
            assert.deepEqual(reopened.project(name).events, p.events);
        }
    }
});
test("a file with an exact file name leaves a similar suite to another draft", () => {
    const exact = file(draft("Rail.A"), "rack/Rail A.json");
    const near = file(draft("Rail_A"), "other.json");
    for (const taken of [true, false])
        for (const inputs of [[exact, near], [near, exact]]) {
            const w = world(C.expect(C.create("Audit"), ["Rail A", "Other"]));
            if (taken) w.load([file(draft("rails"))], 0);
            w.col.suites[1].name = "Rail-A";
            const { problems } = w.load(inputs);
            assert.deepEqual(w.col.suites.map((s) => s.key), [taken ? "rails" : "Rail.A", "Rail_A"]);
            assert.deepEqual(problems.map((p) => p.file), taken ? [exact.file] : []);
            if (taken) assert.match(problems[0].message, /already holds something else/);
        }
});
test("millihertz and megahertz stay with their own suites across review workflows", () => {
    for (const sep of ["-", "_"]) {
        const id = "10" + sep + "mHz", other = "10" + sep + "MHz";
        const data = draft(id);
        const p = M.project(id);
        M.apply(p, { type: "import", data });
        review(p);
        const backup = M.record(p);
        const packed = { ...world().file(), suites: [{ id: "s1", name: id, project: backup }] };
        const inputs = [
            file(data, id + ".review.json"),
            file(backup, id + ".project.json", "backup"),
            file(packed, "pack.json", "collection"),
        ];
        for (const names of [["10 mHz", "10 MHz"], ["10 MHz", "10 mHz"]]) {
            const listed = C.expect(C.create("Audit"), names);
            for (const input of inputs) {
                const w = world(listed);
                assert.deepEqual(w.load([input]).problems, []);
                assert.deepEqual(w.col.suites.map((s) => s.key), names.map((n) => n === "10 mHz" ? id : null));
                if (input.kind !== "draft") assert.deepEqual(w.project("10 mHz").tests[0].review, p.tests[0].review);
            }
            const attached = C.attach(listed, new Map(), [["saved", p]]);
            assert.deepEqual(attached.suites.map((s) => s.project), names.map((n) => n === "10 mHz" ? "saved" : null));
            const w = world(listed);
            w.load([inputs[0], file(draft(other), other + ".review.json")]);
            assert.deepEqual(w.col.suites.map((s) => s.key), names.map((n) => n === "10 mHz" ? id : other));
        }
    }
});
test("two numbers in a suite name never become one", () => {
    const pairs = [["CH 1 & 2", "CH 12"], ["CH 1–4", "CH 14"], ["Rev 1 (2)", "Rev 12"], ["PSU[-15V]", "PSU 15V"],
        ["PSU 1, 5", "PSU 1,5"], ["PSU 1 .5", "PSU 1.5"], ["Load 10% 5", "Load 10 5"], ["PSU=-5V", "PSU=5V"],
        ["Load 10 mΩ", "Load 10 MΩ"], ["Load 10mV", "Load 10MV"], ["5 mohm", "5 Mohm"], ["Load 1E-3 A", "Load 1E3 A"],
        ["10 mHz", "10 MHz"], ["DMM mΩ range", "DMM MΩ range"],
        ...["Hz", "V", "A", "W", "Ω"].flatMap((unit) =>
            [" ", "-", "_", "."].map((sep) => ["Clock" + sep + "m" + unit + sep + "range", "Clock M" + unit + " range"]))];
    for (const pair of pairs)
        for (const names of [pair, pair.toReversed()])
            assert.deepEqual(C.expect(C.create("Audit"), names).suites.map((s) => s.name), names);
    assert.equal(C.expect(C.create("Audit"), ["CH 1-4", "CH 1–4", "ch_1 — 4", "CH 1- 4", "CH 1 - 4"]).suites.length, 1);
    assert.equal(C.expect(C.create("Audit"), ["Load 10 \u00b5A", "Load 10 \u03bcA"]).suites.length, 1);
    assert.equal(C.expect(C.create("Audit"), ["10 MHz", "10mhz", "CH 1 Main", "ch 1 main", "CH 1 MAIN"]).suites.length, 2);
    const clocks = world(C.expect(C.create("Audit"), ["Clock MHz range"]));
    clocks.load([file(draft("Clock-mHz-range"), "Clock-mHz-range.json")]);
    assert.deepEqual(clocks.col.suites.map((s) => s.key), [null, "Clock-mHz-range"]);
    const w = world(C.expect(C.create("Audit"), ["CH 1 & 2"]));
    w.load([file(draft("ch-12"), "ch-12.json")]);
    assert.deepEqual(w.col.suites.map((s) => [s.name, !!s.project]), [["CH 1 & 2", false], ["ch-12", true]]);
    for (const names of [["PSU -15V", "PSU 15V"], ["PSU 15V", "PSU -15V"]]) {
        const v = world(C.expect(C.create("Audit"), names));
        v.load([file(draft("rail-neg"), "PSU[-15V].json")]);
        assert.deepEqual(v.col.suites.filter((s) => s.project).map((s) => s.name), ["PSU -15V"]);
        const loose = { ...world().file(), drafts: { "PSU[-15V]": draft("rail-neg") }, suites: names.map((name, i) => ({ id: "s" + i, name })) };
        const read = files.open(Buffer.from(JSON.stringify(loose))).data;
        assert.deepEqual(read.suites.filter((s) => s.draft).map((s) => s.name), ["PSU -15V"]);
    }
});
test("a file whose name and contents fit different suites is reported, not guessed", () => {
    const expected = () => world(C.expect(C.create("Audit"), ["Power Supply", "signals"]));
    let w = expected();
    const r = w.load([file(draft("power-supply"), "signals.json"), file(draft("other"), "Other.json")]);
    assert.match(r.problems[0].message, /file name fits “signals” but its contents fit “Power Supply”/);
    assert.deepEqual(w.col.suites.filter((s) => s.project).map((s) => s.name), ["other"]);
    w = expected();
    w.load([file(draft("power-supply"), "rack.json"), file(draft("dmm-2"), "Signals.json")]);
    assert.deepEqual(w.col.suites.map((s) => s.key), ["power-supply", "dmm-2"]);
});
for (const kind of ["draft", "backup", "secondary draft"])
test("a returning file named for another suite needs an explicit destination · " + kind, () => {
    const w = world();
    w.load([file(draft("PSU")), file(draft("Meter"))]);
    const psu = w.project("PSU");
    const secondary = kind === "secondary draft";
    if (secondary) M.apply(psu, { type: "import", data: draft("Rail") });
    const id = secondary ? packet.tests.length + 1 : 1;
    review(psu, id);
    const withdrawn = structuredClone(psu);
    M.apply(withdrawn, { type: "reopen", id });
    const incoming = kind === "backup" ? file(M.record(withdrawn), "rack/Meter.project.json", "backup") :
        file(draft(secondary ? "Rail" : "PSU", (d) => d.tests[0].configuration = "new load"), "rack/Meter.json");
    const before = w.file().suites;
    for (const reverse of [false, true]) {
        const pair = [incoming, file(draft("Meter"), "Meter.draft.json")];
        const r = w.load(reverse ? pair.reverse() : pair);
        assert.deepEqual(r.problems.map((x) => x.file), [incoming.file]);
        assert.match(r.problems[0].message, /file name fits “Meter” but its contents fit “PSU”/);
        assert.deepEqual(w.file().suites, before);
    }
    assert.equal(w.load([incoming], 1).problems.length, 1);
    assert.deepEqual(w.file().suites, before);
    assert.deepEqual(w.load([incoming], 0).problems, []);
    assert.equal(w.project("PSU").tests[id - 1].review, null);
    assert.deepEqual(w.file().suites[1], before[1]);
});
for (const kind of ["draft", "backup"])
test("a returning file cannot borrow a suite name from a simultaneous collection · " + kind, () => {
    for (const repeat of [false, true]) for (const reverse of [false, true]) {
        const w = world();
        w.load([file(draft("PSU"))]);
        review(w.project("PSU"));
        const saved = w.file();
        const withdrawn = structuredClone(w.project("PSU"));
        M.apply(withdrawn, { type: "reopen", id: 1 });
        const incoming = kind === "backup" ? file(M.record(withdrawn), "Meter.project.json", kind) :
            file(draft("PSU", (d) => d.tests[0].configuration = "new load"), "Meter.json");
        const suites = repeat ? [...saved.suites] : [];
        suites.push({ id: "m", name: "Meter", draft: draft("Meter") });
        const pair = [incoming, file({ ...saved, suites }, "rack.json", "collection")];
        const r = w.load(reverse ? pair.reverse() : pair);
        assert.deepEqual(r.problems.map((x) => x.file), [incoming.file]);
        assert.match(r.problems[0].message, /file name fits “Meter” but its contents fit “PSU”/);
        assert.deepEqual(w.project("PSU").events, saved.suites[0].project.events);
        assert.equal(w.col.suites.length, 2);
        assert.equal(w.col.suites[1].key, "Meter");
    }
});
for (const kind of ["draft", "backup"])
test("a skipped file leaves an expected slot free in a mixed batch · " + kind, () => {
    for (const valid of [false, true]) for (const reverse of [false, true]) {
        const w = world(C.expect(C.create("Rack"), ["PSU"]));
        const signed = world();
        signed.load([file(draft("PSU"))]);
        review(signed.project("PSU"));
        const incoming = kind === "backup" ? file(M.record(signed.project("PSU")), "Meter.project.json", kind) :
            file(draft("PSU"), "Meter.json");
        const batch = [file({ ...w.file(), suites: [{ id: "m", name: "Meter", draft: draft("Meter") }] },
            "rack.json", "collection"), incoming];
        if (valid) batch.push(file(draft("supply"), "PSU.json"));
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(r.problems.map((x) => x.file), [incoming.file]);
        assert.match(r.problems[0].message, /file name fits “Meter” but its contents fit “PSU”/);
        assert.deepEqual(w.col.suites.map((s) => [s.name, s.key]), [["PSU", valid ? "supply" : null], ["Meter", "Meter"]]);
    }
});
for (const kind of ["draft", "backup"])
test("both names of a simultaneous suite rename can expose a conflicting download · " + kind, () => {
    for (const bare of [false, true]) for (const reverse of [false, true]) for (const label of ["Load", "Meter"]) {
        const w = world();
        w.load([file(draft("PSU")), file(draft("Load"))]);
        review(w.project("PSU"));
        const before = w.file();
        const renamed = { ...before.suites[1], name: "Meter" };
        if (bare) delete renamed.project;
        const newer = { ...before, suites: [renamed], edited: new Date(Date.parse(before.edited) + 500).toISOString() };
        const withdrawn = structuredClone(w.project("PSU"));
        M.apply(withdrawn, { type: "reopen", id: 1 });
        const incoming = kind === "backup" ? file(M.record(withdrawn), label + ".project.json", kind) :
            file(draft("PSU", (d) => d.tests[0].configuration = "new load"), label + ".json");
        const batch = [incoming, file(newer, "rack.json", "collection")];
        const result = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(result.problems.map((x) => x.file), [incoming.file]);
        assert.ok(result.problems[0].message.includes("file name fits “" + label + "” but its contents fit “PSU”"));
        assert.deepEqual(w.file().suites[0], before.suites[0]);
        assert.deepEqual(w.col.suites.map((s) => [s.name, s.key]), [["PSU", "PSU"], ["Meter", "Load"]]);
        assert.deepEqual(w.load([incoming], 0).problems, []);
        assert.equal(w.project("PSU").tests[0].review, null);
    }
});
for (const kind of ["draft", "backup", "ID-named draft", "original backup"])
test("a vacated name cannot excuse a download after another suite claims it · " + kind, () => {
    for (const bare of [true, false]) for (const add of [true, false]) for (const reverse of [false, true]) {
        const w = world();
        w.load([file(draft("psu")), file(draft("load"))]);
        w.col.suites[0].name = "PSU";
        review(w.project("PSU"));
        const rack = w.file(), saved = rack.suites[0].project.events;
        rack.edited = new Date(Date.parse(rack.edited) + 500).toISOString();
        rack.suites[0].name = "PSU legacy";
        if (bare) delete rack.suites[0].project;
        if (add) rack.suites[1] = { id: "new", name: "PSU", draft: draft("psu-new") };
        else rack.suites[1].name = "PSU";
        const withdrawn = structuredClone(w.project("PSU"));
        M.apply(withdrawn, { type: "reopen", id: 1 });
        const original = kind === "original backup";
        const loose = original || kind === "backup"
            ? file({ ...M.record(withdrawn), name: original ? "PSU" : "Template" }, "PSU.project.json", "backup")
            : file(draft("psu", (d) => d.tests[0].configuration = "new load"), kind === "draft" ? "PSU.json" : "psu.json");
        const batch = [loose, file(rack, "rack.json", "collection")];
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.equal(w.project("PSU legacy").tests.length, withdrawn.tests.length);
        assert.equal(w.col.suites.find((s) => s.name === "PSU").key, add ? "psu-new" : "load");
        if (bare && (original || kind === "ID-named draft")) {
            assert.deepEqual(r.problems, []);
            const c = r.changes.find((c) => c.name === "PSU legacy");
            assert.deepEqual([c.confirmMatch, original ? c.inferredSuite : c.draftSuite, c.reopened], ["PSU legacy", "PSU", 1]);
        } else {
            assert.deepEqual(r.problems.map((x) => x.file), [loose.file]);
            assert.match(r.problems[0].message, original ? /backup name fits “PSU” but a draft ID belongs to “PSU legacy”/ :
                /file name fits “PSU” but its contents fit “PSU legacy”/);
            assert.deepEqual(w.project("PSU legacy").events, saved);
        }
    }
});
test("a pending rename cannot excuse a loose file that prevents that rename", () => {
    for (const reverse of [true, false]) {
        const w = world();
        w.load([file(draft("psu")), file(draft("Meter"))]);
        review(w.project("psu"));
        const rack = w.file();
        rack.edited = new Date(Date.parse(rack.edited) + 500).toISOString();
        rack.suites = [{ ...rack.suites[0], name: "Meter" }];
        const batch = [file(draft("psu", (d) => d.tests[0].configuration = "new"), "Meter.json"),
            file(rack, "rack.json", "collection")];
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(r.problems.map((x) => x.file), ["Meter.json"]);
        assert.match(r.problems[0].message, /file name fits “Meter” but its contents fit “psu”/);
        assert.deepEqual(w.file().suites[0].project.events, rack.suites[0].project.events);
    }
});
for (const shorter of [false, true])
test("a draft ID ending in .draft stays intact when a packed listing identifies the filename · shorter peer " + shorter, () => {
    const w = world();
    w.load([file(draft("psu.draft"))]);
    w.col.suites[0].name = "PSU legacy";
    if (shorter) w.col = C.expect(w.col, ["PSU"]);
    review(w.project("PSU legacy"));
    const rack = { ...w.file(), suites: [{ id: "new", name: "PSU.draft", draft: draft("new") }] };
    const r = w.load([file(draft("psu.draft", (d) => d.tests[0].configuration = "new load"), "psu.draft.json"),
        file(rack, "rack.json", "collection")]);
    assert.deepEqual(r.problems, []);
    assert.deepEqual([r.changes[0].confirmMatch, r.changes[0].draftSuite], ["PSU legacy", "PSU.draft"]);
});
for (const kind of ["draft", "backup"])
test("an exact incoming label outranks a similar saved owner · " + kind, () => {
    for (const mode of ["rename", "new", "reuse"]) for (const reverse of [false, true]) {
        const w = world();
        const original = mode === "reuse" ? "Power Supply" : "Power-Supply";
        w.load([file(draft("psu")), file(draft("load"))]);
        w.col.suites[0].name = original;
        review(w.project(original));
        const rack = w.file(), events = rack.suites[0].project.events;
        rack.edited = new Date(Date.parse(rack.edited) + 500).toISOString();
        rack.suites = mode === "rename" ? [{ ...rack.suites[1], name: "Power Supply" }]
            : [{ id: "new", name: "Power Supply", draft: draft("psu-new") }];
        if (mode === "reuse") rack.suites.unshift({ id: w.col.suites[0].id, name: "Power-Supply" });
        const withdrawn = structuredClone(w.project(original));
        M.apply(withdrawn, { type: "reopen", id: 1 });
        const loose = kind === "backup"
            ? file({ ...M.record(withdrawn), name: "Template" }, "Power Supply.project.json", kind)
            : file(draft("psu", (d) => d.tests[0].configuration = "new load"), "Power Supply.json");
        const batch = [loose, file(rack, "rack.json", "collection")];
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(r.problems.map((x) => x.file), [loose.file]);
        assert.match(r.problems[0].message, /file name fits “Power Supply” but its contents fit “Power-Supply”/);
        assert.deepEqual(w.project("Power-Supply").events, events);
        assert.equal(w.col.suites.find((s) => s.name === "Power Supply").key, mode === "rename" ? "load" : "psu-new");
        assert.deepEqual(w.load([loose], 0).problems, []);
        assert.equal(w.project("Power-Supply").tests[0].review, null);
    }
});
for (const kind of ["draft", "backup"]) for (const rename of [false, true])
test("a packed sign-off protects an empty row when another takes the filename · " + kind + " · rename " + rename, () => {
    for (const reverse of [false, true]) {
        const name = rename ? "PSU legacy" : "Power-Supply";
        const w = world(C.expect(C.create("Rack"), [rename ? "Power Supply" : name]));
        const signed = world();
        signed.load([file(draft("psu"))]);
        review(signed.project("psu"));
        const project = { ...M.record(signed.project("psu")), name };
        const rack = w.file();
        rack.edited = new Date(Date.parse(rack.edited) + 500).toISOString();
        rack.suites = [{ id: rack.suites[0].id, name, project },
            { id: "new", name: "Power Supply", draft: draft("psu-new") }];
        const peer = M.project("Template");
        for (const project of ["old-psu", "psu"]) M.apply(peer, { type: "import", data: draft(project) });
        const loose = kind === "backup" ? file(M.record(peer), "Power Supply.project.json", kind)
            : file(draft("psu", (d) => d.tests[0].configuration = "new load"), "Power Supply.json");
        const batch = [loose, file(rack, "rack.json", "collection")];
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(r.problems.map((x) => x.file), [loose.file]);
        assert.ok(r.problems[0].message.includes("file name fits “Power Supply” but its contents fit “" + name + "”"));
        assert.deepEqual(w.col.suites.map((s) => [s.name, s.key]), [[name, "psu"], ["Power Supply", "psu-new"]]);
        assert.deepEqual(w.project(name).events, project.events);
    }
});
for (const kind of ["draft", "backup", "secondary draft ID"])
test("an incoming signed suite identifies a misfiled download by draft ID · " + kind, () => {
    for (const names of [[], ["Power Supply"], ["Meter"]]) for (const reverse of [false, true]) {
        const w = world(C.expect(C.create("Rack"), names));
        const signed = world();
        signed.load([file(draft("psu"))]);
        const p = signed.project("psu");
        review(p);
        const suites = [{ id: "p1", name: "Power Supply", project: M.record({ ...p, name: "Power Supply" }) }];
        if (!names.includes("Meter")) suites.push({ id: "m1", name: "Meter", draft: draft("meter") });
        let withdrawn = structuredClone(p);
        M.apply(withdrawn, { type: "reopen", id: 1 });
        if (kind === "secondary draft ID") {
            withdrawn = M.project("Template");
            for (const project of ["old-psu", "psu"]) M.apply(withdrawn, { type: "import", data: draft(project) });
        }
        const incoming = kind !== "draft" ? file(M.record({ ...withdrawn, name: "Template" }), "Meter.project.json", "backup") :
            file(draft("psu", (d) => d.tests[0].configuration = "new load"), "Meter.json");
        const batch = [incoming, file({ ...w.file(), suites }, "rack.json", "collection")];
        const result = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(result.problems.map((x) => x.file), [incoming.file]);
        assert.match(result.problems[0].message, /file name fits “Meter” but its contents fit “Power Supply”/);
        assert.equal(w.col.suites.length, 2);
        assert.deepEqual(w.project("Power Supply").events, p.events);
        assert.equal(w.col.suites.find((s) => s.name === "Meter").key, names.includes("Meter") ? null : "meter");
    }
});
for (const kind of ["draft", "backup"])
test("a duplicate matching the incoming name is reported even when a local name competes · " + kind, () => {
    for (const rename of [true, false]) for (const reverse of [false, true]) {
        const w = world(), source = world();
        const old = rename ? "Load" : "Rail-A", label = rename ? "Load" : "Rail_A";
        w.load([file(draft(old))]);
        review(w.project(old));
        const updated = w.file();
        const saved = updated.suites[0].project;
        updated.edited = new Date(Date.parse(updated.edited) + 500).toISOString();
        if (rename) updated.suites[0].name = "Meter";
        else updated.suites = [];
        updated.suites.push({ id: "new", name: label, draft: draft("load-2") });
        source.load([file(draft("load-2"))]);
        review(source.project("load-2"));
        const loose = kind === "backup"
            ? file({ ...M.record(source.project("load-2")), name: label }, label + ".project.json", kind)
            : file(draft("load-2", (d) => d.tests[0].configuration = "new load"), label + ".json");
        const packed = file(updated, "rack.json", "collection");
        const result = w.load(reverse ? [loose, packed] : [packed, loose]);
        assert.equal(result.problems.length, 1);
        assert.equal(result.problems[0].message, "Same suite as " + (reverse ? loose.file : label) +
            ". Import the newer " + kind + " on its own.");
        assert.deepEqual(w.col.suites.map((s) => s.key), [old, "load-2"]);
        assert.deepEqual(w.file().suites[0].project.events, saved.events);
        const incoming = w.projects.get(w.col.suites[1].project).tests[0];
        assert.equal(kind === "backup" ? !!incoming.review : incoming.config === "new load", reverse);
        assert.deepEqual(w.load([loose], 1).problems, []);
        assert.deepEqual(w.file().suites[0].project.events, saved.events);
    }
});
test("a filename repeating the saved draft ID can be confirmed after a suite rename", () => {
    for (const [key, owner, other] of [["psu", "PSU legacy", "PSU"], ["5-V-rail", "+5 V rail", "5 V rail"]])
    for (const filled of [false, true]) for (const reverse of [false, true]) {
        const w = world();
        w.load([file(draft(key))]);
        const [s] = w.col.suites;
        C.renameSuite(s, owner, w.projects.get(s.project));
        w.col = C.expect(w.col, [other]);
        if (filled) w.load([file(draft("different"), other + ".json")], 1);
        const before = w.file().suites[1];
        review(w.project(owner));
        const update = file(draft(key, (d) => d.tests[0].configuration = "new load"), "rack/" + key + ".json");
        const batch = [update, file(draft("independent"))];
        const result = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(result.problems, []);
        const change = result.changes.find((x) => x.name === owner);
        assert.deepEqual([change.confirmMatch, change.draftSuite, change.reopened], [owner, other, 1]);
        assert.deepEqual(w.file().suites[1], before);
        assert.equal(w.load([update]).changes[0].confirmMatch, undefined);
    }
});
for (const source of ["saved", "incoming", "embedded"])
test("a backup suffix cannot hide a longer suite name · " + source, () => {
    for (const suffix of ["draft", "review", "project", "plan", "collection", "backup", "review.draft"])
    for (const reverse of [false, true]) {
        const other = "Load." + suffix;
        const w = world(C.expect(C.create("Rack"), ["Load"]));
        w.load([file(draft("load"))], 0);
        review(w.project("Load"));
        const before = w.file().suites[0].project.events;
        const withdrawn = structuredClone(w.project("Load"));
        M.apply(withdrawn, { type: "reopen", id: 1 });
        const name = other + (reverse ? ".project (1).json" : ".project.json");
        const backup = file({ ...M.record(withdrawn), name: "Load" }, name, "backup");
        const batch = [backup];
        if (source === "incoming") {
            batch.push(file({ ...w.file(), suites: [{ id: "new", name: other, draft: draft("new") }] }, "rack.json", "collection"));
        } else {
            w.col = C.expect(w.col, [other]);
            if (source === "embedded") {
                const rack = w.file();
                delete rack.suites[0].project;
                rack.entries = { [name]: backup.data };
                batch[0] = { ...files.open(Buffer.from(JSON.stringify(rack)), M.readable), file: "rack.json" };
            }
        }
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.ok(r.problems.some((x) => x.message.includes(other) && x.message.includes("“Load”")),
            JSON.stringify({ name, source, problems: r.problems }));
        assert.deepEqual(w.project("Load").events, before);
        assert.deepEqual(w.load([backup], 0).problems, []);
        assert.equal(w.project("Load").tests[0].review, null);
    }
});
for (const source of ["saved", "incoming", "embedded"])
test("custom backup filenames that resemble sanitized project names still warn · " + source, () => {
    for (const [name, other] of [["PSU+5V", "PSU_5V"], ["Rail A", "Rail_A"], ["Load.1", "Load_1"]])
    for (const suffix of [".json", ".backup.json", ".review.project.json", ".project.json", ".project (1).json"])
    for (const reverse of [false, true]) {
        const w = world(C.expect(C.create("Rack"), [name]));
        w.load([file(draft("plus5"))], 0);
        review(w.project(name));
        const signed = w.file().suites[0].project.events;
        const withdrawn = structuredClone(w.project(name));
        M.apply(withdrawn, { type: "reopen", id: 1 });
        const loose = file({ ...M.record(withdrawn), name }, other + suffix, "backup");
        const batch = [loose];
        if (source === "incoming") {
            batch.push(file({ ...w.file(), suites: [{ id: "new", name: other, draft: draft("other") }] }, "rack.json", "collection"));
        } else {
            w.col = C.expect(w.col, ["Other"]);
            w.col.suites[1].name = other;
            if (source === "embedded") {
                const rack = w.file();
                delete rack.suites[0].project;
                rack.entries = { [loose.file]: loose.data };
                batch[0] = { ...files.open(Buffer.from(JSON.stringify(rack)), M.readable), file: "rack.json" };
            }
        }
        const result = w.load(reverse ? batch.reverse() : batch);
        const context = JSON.stringify({ source, name, suffix, reverse, problems: result.problems });
        if (suffix.startsWith(".project")) {
            assert.deepEqual(result.problems, [], context);
        } else {
            assert.ok(result.problems.some((x) => x.message.includes(other) && x.message.includes(name)), context);
            assert.deepEqual(w.project(name).events, signed, context);
            assert.deepEqual(w.load([loose], 0).problems, []);
        }
        assert.equal(w.project(name).tests[0].review, null, context);
    }
});
function signedRack() {
    const w = world(C.expect(C.create("Rack"), ["Load", "Meter"]));
    w.load([file(draft("load"))], 0);
    review(w.project("Load"));
    w.load([file(draft("meter"))], 1);
    return w;
}
function meterDownload(w) {
    const p = structuredClone(w.project("Load"));
    M.apply(p, { type: "reopen", id: 1 });
    return file({ ...M.record(p), name: "Meter" }, "Meter.project.json", "backup");
}
test("a backup named for another board checks the saved destination before withdrawing a review", () => {
    for (const source of ["download", "renamed", "dictionary", "array"]) for (const filled of [false, true]) {
        const w = signedRack();
        if (!filled) Object.assign(w.col.suites[1], { key: null, project: null });
        const saved = w.file();
        const backup = meterDownload(w);
        let input = backup;
        if (source === "renamed") input = { ...backup, file: "June.json" };
        if (source === "dictionary" || source === "array") {
            const rack = w.file();
            for (const s of rack.suites) delete s.project;
            rack.entries = source === "array" ? [backup.data] : { [backup.file]: backup.data };
            input = { ...files.open(Buffer.from(JSON.stringify(rack)), M.readable), file: "rack.json" };
        }
        const planned = C.plan(w.col, w.projects, [input]);
        assert.deepEqual(planned.problems, []);
        const [change] = planned.changes;
        assert.deepEqual([change.confirmMatch, change.inferredSuite, change.reopened], ["Load", "Meter", 1]);
        assert.deepEqual(w.file(), saved);
        const retry = w.load([backup], 0);
        assert.deepEqual(retry.problems, []);
        assert.equal(retry.changes[0].confirmMatch, undefined);
        assert.equal(w.project("Load").tests[0].review, null);
        assert.deepEqual(w.file().suites[1], saved.suites[1]);
        assert.equal(w.load([backup]).changes[0].confirmMatch, undefined);
    }
});
test("a backup named for another board checks a reused name after a suite rename", () => {
    const w = world(C.expect(C.create("Rack"), ["Meter"]));
    w.load([file(draft("Meter"))], 0);
    review(w.project("Meter"));
    C.renameSuite(w.col.suites[0], "Load", w.project("Meter"));
    w.col = C.expect(w.col, ["Meter"]);
    const [change] = C.plan(w.col, w.projects, [meterDownload(w)]).changes;
    assert.deepEqual([change.confirmMatch, change.inferredSuite, change.reopened], ["Load", "Meter", 1]);
    assert.deepEqual(approvedSuites(w), ["Load"]);
});
test("a backup named for another board cannot preempt a packed sign-off through any draft ID", () => {
    for (const secondary of [false, true]) for (const reverse of [false, true]) {
        const source = signedRack(), w = world();
        const backup = meterDownload(source);
        if (secondary) {
            const p = M.project("Meter");
            for (const project of ["old-load", "load"]) M.apply(p, { type: "import", data: draft(project) });
            backup.data = M.record(p);
        }
        const batch = [backup, file(source.file(), "rack.json", "collection")];
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(r.problems.map((p) => p.file), [backup.file]);
        assert.match(r.problems[0].message, /backup name fits “Meter” but a draft ID belongs to “Load”/);
        assert.deepEqual(approvedSuites(w), ["Load"]);
        for (const name of ["Load", "Meter"]) assert.deepEqual(w.project(name).events, source.project(name).events);
    }
});
test("a genuine project download keeps its owner beside a suite named after its suffix", () => {
    for (const name of ["Load.project.json", "Load.project (1).json", "Load.project (1) (2).json"]) {
        const w = world(C.expect(C.create("Rack"), ["Load", "Load.project"]));
        w.load([file(draft("load"))], 0);
        const signed = structuredClone(w.project("Load"));
        review(signed);
        assert.deepEqual(w.load([file({ ...M.record(signed), name: "Load" }, name, "backup")]).problems, []);
        assert.deepEqual(w.project("Load").events, signed.events);
        assert.equal(w.col.suites[1].project, null);
    }
});
test("a draft download counter can also be the number of a listed suite", () => {
    const w = world();
    w.load([file(draft("PSU")), file(draft("PSU-1"))]);
    w.col.suites[1].name = "PSU 1";
    const load = (key) => w.load([file(draft(key), "PSU (1).json")]);
    assert.match(load("PSU").problems[0].message, /file name fits “PSU 1” but its contents fit “PSU”/);
    assert.deepEqual(actions(load("PSU-1")), ["PSU 1 unchanged"]);
});
test("a file for a suite that has its draft already does not land in another one", () => {
    const w = world(C.expect(C.create("Audit"), ["Power Supply", "Signals"]));
    w.load([file(draft("rails"), "Power Supply.json")]);
    const reviewed = world();
    reviewed.load([file(draft("power-supply"))]);
    review(reviewed.project("power-supply"));
    const project = { ...M.record(reviewed.project("power-supply")), name: "Power Supply" };
    const before = structuredClone(w.col);
    for (const input of [file(project, "signals.project.json", "backup"), file(draft("power-supply"), "signals.json")]) {
        assert.match(w.load([input, file(draft("rails"), "rails.json")]).problems[0].message, /fits “Signals” but its contents fit “Power Supply”/);
        assert.deepEqual(w.col, before);
    }
    // Two suites can have names that differ only in punctuation.
    const near = world(C.expect(C.create("Audit"), ["Rail-A"]));
    near.load([file(draft("rails"), "rails.json")]);
    near.col.suites[1].name = "Rail A";
    assert.match(near.load([file({ ...project, name: "Rail A" }, "Rail-A.json", "backup")]).problems[0].message, /fits “Rail-A” but its contents fit “Rail A”/);
    // The same inside a collection file that keeps its drafts elsewhere.
    const suites = [{ id: "s0", name: "Power Supply", draft: draft("rails") }, { id: "s1", name: "Signals" }];
    const loose = { ...world().file(), suites, drafts: { signals: draft("power-supply") } };
    const read = files.open(Buffer.from(JSON.stringify(loose))).data;
    assert.deepEqual(read.clashes, [{ file: "signals", filed: "Signals", meant: "Power Supply" }]);
    assert.deepEqual(read.suites.map((s) => [s.name, s.draft?.project]), [["Power Supply", "rails"], ["Signals", undefined]]);
    const twins = { ...loose, suites: [{ id: "s0", name: "Rail A", draft: draft("rails") }, { id: "s1", name: "Rail-A" }], drafts: { "Rail-A": { ...project, name: "Rail A" } } };
    assert.deepEqual(files.open(Buffer.from(JSON.stringify(twins))).data.clashes, [{ file: "Rail-A", filed: "Rail-A", meant: "Rail A" }]);
});
test("display-equivalent names never silently claim a signed project on the strength of spacing or encoding", () => {
    for (const [a, b] of [["10 Ω", "10 Ω"], ["Mètre A", "Me\u0300tre A"],
        ["Load 10 µA", "Load 10 μA"], ["Load 10 V", "Load 10\u00a0V"], ["Load 10 V", "Load 10\u202fV"],
        ["Power Supply", "Power  Supply"], ["Power Supply", "Power\tSupply"]]) {
        for (const reverse of [false, true]) for (const drafted of [false, true]) {
            const w = world(C.expect(C.create("Rack"), [a, "Spare"]));
            const other = w.col.suites[1];
            C.renameSuite(other, b);
            if (reverse) w.col.suites.reverse();
            const p = signedManual(a);
            if (drafted) M.apply(p, { type: "import", data: draft("k") });
            const loose = C.plan(w.col, w.projects, [manualBackup(p)]);
            assert.deepEqual(loose.changes, []);
            assert.match(loose.problems[0].message, /More than one suite/);
            assert.throws(() => C.attach(w.col, w.projects, [["p", p]]), /More than one suite/);
            const packed = { ...w.file(), entries: [M.record(p)] };
            const manifest = files.open(Buffer.from(JSON.stringify(packed)), M.readable).data;
            assert.deepEqual(manifest.suites.map((s) => [!!s.project, !!s.needsDraft]),
                [[false, true], [false, true], [true, false]]);
            const plan = C.plan(w.col, w.projects, [file(manifest, "rack.json", "collection")]);
            assert.deepEqual(plan.changes.map((c) => c.suite), [2]);
            assert.equal(plan.changes[0].confirmMatch, undefined);
            const own = M.project(b);
            M.apply(own, { type: "add", names: ["Other"], group: "Old" });
            w.load([manualBackup(own)], reverse ? 0 : 1);
            const next = C.plan(w.col, w.projects, [manualBackup(p)]);
            if (drafted) {
                assert.equal(next.changes[0].suite, reverse ? 1 : 0);
                assert.equal(next.changes[0].confirmMatch, a);
                assert.deepEqual(next.changes[0].sameNameIds, [other.id]);
            } else {
                assert.deepEqual(next.changes, []);
                assert.match(next.problems[0].message, /More than one suite/);
            }
        }
    }
});
test("canonical exact names reserve occupied suites before similar spellings", () => {
    const project = M.project("Meter");
    M.apply(project, { type: "import", data: draft("k2") });
    review(project);
    const pairs = [["Mètre A", "Me\u0300tre A", "Mètre-A"], ["Load 10 µA", "Load 10 μA", "Load-10 µA"],
        ["Load 10 V", "Load 10\u00a0V", "Load-10 V"]];
    for (const [a, b, sibling] of pairs) for (const [label, name] of [[a, b], [b, a]]) for (const reverse of [false, true]) {
        const w = world();
        w.load([file(draft("k1"))]);
        w.col = C.expect(w.col, [sibling]);
        w.col.suites[0].name = label;
        if (reverse) w.col.suites.reverse();
        const saved = w.file();
        const backup = { ...M.record(project), name };
        const attached = C.attach(w.col, w.projects, [["p2", M.replay(backup)]]);
        assert.equal(attached.suites.find((s) => s.name === sibling).project, null);
        assert.equal(attached.suites[2].project, "p2");
        for (const input of [file(backup, files.saved(name) + ".project.json", "backup"), file(draft("k2"), name + ".json")]) {
            const plan = C.plan(w.col, w.projects, [input]);
            assert.deepEqual(plan.changes, []);
            assert.match(plan.problems[0].message, /already holds something else.*only has a similar name/);
            assert.deepEqual(w.file(), saved);
        }
        for (const entry of [{ backups: [backup] }, { drafts: { [name + ".json"]: draft("k2") } }]) {
            const suites = saved.suites.map((s) => s.project ? { id: s.id, name: label, draft: draft("k1") } : s);
            const read = files.open(Buffer.from(JSON.stringify({ ...saved, suites, ...entry }))).data;
            const similar = read.suites.find((s) => s.name === sibling);
            assert.ok(!similar.project && !similar.draft);
            assert.equal(read.suites.length, 3);
        }
    }
});
test("canonical accents do not let filenames override a voltage sign", () => {
    for (const meter of ["Mètre", "Me\u0300tre"]) {
        const name = meter + " +5 V";
        const other = (meter === "Mètre" ? "Me\u0300tre" : "Mètre") + " 5 V";
        const p = M.project(name);
        M.apply(p, { type: "import", data: draft("k2") });
        review(p);
        const w = world(C.expect(C.create("Rack"), [meter + " 5 V"]));
        const filename = other + ".project.json";
        const result = C.plan(w.col, w.projects, [file(M.record(p), filename, "backup")]);
        assert.deepEqual(result.problems, []);
        assert.deepEqual(actions(result), [name + " new"]);
        const entry = { ...w.file(), backups: { [filename]: M.record(p) } };
        const read = files.open(Buffer.from(JSON.stringify(entry))).data;
        assert.equal(read.suites[0].project, undefined);
        assert.equal(read.suites[1].name, name);
    }
});
test("a review never lands in a similarly named suite when its own is taken", () => {
    const made = world();
    made.load([file(draft("psu"))]);
    review(made.project("psu"));
    const backup = { ...M.record(made.project("psu")), name: "Rail A" };
    const held = (w) => w.col.suites.map((s) => [s.name, s.key]);
    for (const names of [["Rail A", "Rail-A"], ["Rail-A", "Rail A"]]) {
        const start = () => {
            const w = world();
            w.load([file(draft("rails"), "rails.json")]);
            w.col = C.expect(w.col, ["Rail-A"]);
            w.col.suites[0].name = "Rail A";
            w.col.suites.sort((a, b) => names.indexOf(a.name) - names.indexOf(b.name));
            return w;
        };
        const before = held(start());
        // The file name is the one this app gives the backup, so it says nothing more.
        let w = start();
        const [problem] = w.load([file(backup, "Rail_A.project.json", "backup")]).problems;
        assert.match(problem.message, /“Rail A” already holds something else, and “Rail-A” only has a similar name/);
        assert.deepEqual(held(w), before);
        assert.equal(C.sheets(w.col, w.col.suites.map((s) => ({ name: s.name, project: w.projects.get(s.project) }))).some((sheet) => JSON.stringify(sheet).includes("CR-1")), false);
        // The reviewer can still choose that suite, and an exact name still counts.
        w = start();
        assert.deepEqual(w.load([file(backup, "Rail_A.project.json", "backup")], names.indexOf("Rail-A")).problems, []);
        assert.equal(w.col.suites.find((s) => s.name === "Rail-A").key, "psu");
        w = start();
        assert.deepEqual(actions(w.load([file({ ...backup, name: "Rail-A" }, "Rail-A.project.json", "backup")])), ["Rail-A new"]);
        // The name of a file is worth no more than the name inside it.
        w = start();
        assert.match(w.load([file(draft("other"), "Rail A.json")]).problems[0].message, /only has a similar name/);
        assert.deepEqual(held(w), before);
        // In a collection file the review stays a suite of its own.
        w = start();
        const suites = [{ id: "p", name: "Rail A", project: backup }];
        assert.deepEqual(w.load([file({ ...world().file(), id: "other", suites }, "rack.json", "collection")]).problems, []);
        assert.deepEqual(held(w), [...before, ["Rail A", "psu"]]);
        // So does a loose one beside suites with those names.
        const loose = { ...world().file(), suites: names.map((name) => ({ id: name + "!", name, ...(name === "Rail A" ? { draft: draft("rails") } : {}) })), backups: { Rail_A: backup } };
        const read = files.open(Buffer.from(JSON.stringify(loose))).data;
        assert.deepEqual(read.suites.map((s) => [s.name, !!s.project, !!s.draft]), [...names.map((name) => [name, false, name === "Rail A"]), ["Rail A", true, false]]);
        // A separate copy does not borrow the review of a similar name either.
        const data = { ...world().file(), suites: [{ id: "n", name: "Rail-A" }, { id: "m", name: "Other", draft: draft("other") }] };
        const stored = world();
        stored.load([file(draft("other"), "other.json"), file(draft("psu"), "psu.json")]);
        stored.col.suites[0].name = "Rail-A";
        stored.col.suites[1].name = "Rail A";
        assert.deepEqual(C.fill(data, stored.col, stored.projects).carried, []);
    }
});
test("the backup of a suite made by hand updates that suite and no other", () => {
    const start = (...others) => {
        const w = world(C.expect(C.create("Audit"), ["Manual Suite", "Second"]));
        const manual = M.project("Manual Suite");
        M.apply(manual, { type: "add", names: ["By hand"], group: "Own" }, "2026-01-01T00:00:00.000Z");
        w.projects.set("m", manual);
        w.col.suites[0].project = "m";
        w.col.suites.push(...w.col.suites.splice(1).map((s, i) => ({ ...s, name: others[i] })).filter((s) => s.name));
        return w;
    };
    const newer = M.replay(M.record(start().project("Manual Suite")));
    M.apply(newer, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Checked" });
    const input = file(M.record(newer), files.saved("Manual Suite") + ".project.json", "backup");
    for (const turn of [(w) => w, (w) => (w.col.suites.reverse(), w)]) {
        const w = turn(start("Manual-Suite"));
        assert.deepEqual(actions(w.load([input])), ["Manual Suite updated"]);
        assert.deepEqual(w.col.suites.map((s) => [s.name, !!s.project]).sort(), [["Manual Suite", true], ["Manual-Suite", false]]);
        // With two suites of that name nobody can tell which one it is.
        const twins = turn(start("Manual Suite"));
        assert.match(twins.load([input]).problems[0].message, /More than one suite here has a name like this/);
        assert.equal(twins.col.suites.filter((s) => s.project).length, 1);
    }
});
test("a hand-made backup updates by full project name even when the suite label is shorter", () => {
    const manual = (name) => {
        const p = M.project(name);
        M.apply(p, { type: "add", names: ["By hand"], group: "Own" });
        return p;
    };
    const backup = (p) => file(M.record(p), files.saved(p.name) + ".project.json", "backup");
    const prefix = "x".repeat(160);
    for (const name of [prefix, prefix + "A", prefix + "B".repeat(20), prefix.slice(1) + "🔋"]) {
        const w = world();
        const p = manual(name);
        assert.equal(w.load([backup(p)]).changes[0].action, "new");
        assert.equal(w.load([backup(p)]).changes[0].action, "unchanged");
        M.apply(p, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Checked" });
        assert.equal(w.load([backup(p)]).changes[0].action, "updated");
        assert.deepEqual(w.file().suites.map((s) => s.project), [M.record(p)]);
    }
    const a = manual(prefix + "A"), b = manual(prefix + "B");
    const w = world();
    w.load([backup(a)]);
    const before = w.file();
    assert.match(w.load([backup(b)]).problems[0].message, /shortened name/);
    assert.deepEqual(w.file(), before);
    const loose = (p) => {
        const data = { ...world().file(), projects: [M.record(p)] };
        return { ...files.open(Buffer.from(JSON.stringify(data))), file: "rack.json" };
    };
    assert.match(w.load([loose(b)]).problems[0].message, /shortened name/);
    assert.deepEqual(w.file(), before);
    const both = world();
    both.col = C.attach(both.col, both.projects, [["a", structuredClone(a)], ["b", b]]);
    both.projects = new Map([["a", structuredClone(a)], ["b", b]]);
    M.apply(a, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "A only" });
    assert.deepEqual(actions(both.load([backup(a)])), [prefix + " updated"]);
    assert.deepEqual(actions(both.load([loose(a)])), [prefix + " unchanged"]);
    assert.deepEqual(both.file().suites.map((s) => s.project), [M.record(a), M.record(b)]);
});
test("a manual backup named by the suite refreshes a unique label but never chooses between twins", () => {
    const label = "x".repeat(160);
    for (const name of [label, "Renamed"]) {
        const w = world();
        const p = M.project(label + "A");
        M.apply(p, { type: "add", names: ["By hand"], group: "Own" });
        w.col = C.attach(w.col, w.projects, [["manual", p]]);
        w.col.suites[0].name = name;
        w.projects.set("manual", p);
        const alias = M.replay({ ...M.record(p), name });
        const backup = () => file(M.record(alias), files.saved(name) + ".project.json", "backup");
        assert.deepEqual(actions(w.load([backup()])), [name + " unchanged"]);
        M.apply(alias, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Checked" });
        assert.deepEqual(actions(w.load([backup()])), [name + " updated"]);
        assert.equal(w.col.suites.length, 1);
        if (name === label) {
            assert.equal(w.project(name).name, p.name);
            assert.deepEqual(actions(w.load([manualBackup({ ...alias, name: p.name })])), [name + " unchanged"]);
        }
    }
    const w = world();
    const pair = [["short", M.project(label)], ["long", M.project(label + "A")]];
    w.col = C.attach(w.col, w.projects, pair);
    w.projects = new Map(pair);
    const saved = w.file();
    const legacy = M.project(label);
    M.apply(legacy, { type: "add", names: ["By hand"], group: "Own" });
    const r = w.load([file(M.record(legacy), files.saved(label) + ".project.json", "backup")]);
    assert.equal(r.problems.length, 1);
    assert.deepEqual(w.file(), saved);
});
const manualBackup = (p) => file(M.record(p), files.saved(p.name) + ".project.json", "backup");
const looseManual = (...projects) => {
    const data = { ...world().file(), projects: projects.map((p) => M.record(p)) };
    return { ...files.open(Buffer.from(JSON.stringify(data))), file: "rack.json" };
};
test("a longer setup alone does not imply a shared decision", () => {
    const w = world(), q = signedManual("Template");
    const base = { ...M.record(q), events: q.events.slice(0, -1) };
    const a = { id: "a", name: "Board A", project: base };
    const b = { id: "b", name: "Board B", project: { ...base, events: base.events.slice(0, 1) } };
    const input = (suites) => file({ ...w.file(), suites }, "boards.json", "collection");
    assert.deepEqual(w.load([input([a, b])]).problems, []);
    const saved = w.file();
    const r = w.load([input([{ ...b, project: M.record(q) }])]);
    assert.match(r.problems[0].message, /more of its setup with “Board A”.*intended suite/);
    assert.deepEqual(w.file().suites, saved.suites);
});
for (const action of ["sign", "withdraw", "finding", "independent"])
test("a project download remains distinct from a different saved board in the batch · " + action, () => {
    for (const reverse of [false, true]) for (const layout of ["listed", "downloads", "filename", "unlabelled"]) {
        const w = world(), signed = signedManual("Template");
        const base = action === "withdraw" ? signed : M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const input = (data, file = "boards.json") => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file });
        const rows = [{ id: "a", name: "Board A" }, { id: "b", name: "Board B" }];
        const suites = rows.map((row) => ({ ...row, project: M.record(base) }));
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        const saved = w.file(), first = structuredClone(base);
        const finding = (p, text) => M.apply(p, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text });
        first.name = "Board A";
        finding(first, "Board A only");
        const next = structuredClone(action === "independent" ? base : first);
        next.name = "Board B";
        if (action === "sign" || action === "independent") review(next);
        if (action === "withdraw") M.apply(next, { type: "reopen", id: 1 });
        if (action === "finding") finding(next, "Check again");
        const a = input(M.record(first), "Board A.project.json");
        const b = { ...rows[1], project: M.record(next) };
        const both = reverse ? [b, rows[0]] : [rows[0], b];
        const inputs = layout === "filename" || layout === "unlabelled" ?
            [input({ ...saved, suites: both, files: { [layout === "filename" ? "Board A.json" : "manual.json"]: M.record(first) } })] :
            [a, layout === "downloads" ? input(M.record(next), "Board B.project.json") :
                input({ ...saved, suites: [b] })];
        if (reverse) inputs.reverse();
        const plan = C.plan(w.col, w.projects, inputs);
        assert.deepEqual(w.file(), saved);
        assert.ok(!plan.problems.some((x) => /predates/.test(x.message)));
        if (layout === "filename" || layout === "unlabelled") {
            // A fork still requires separate imports. When the filename
            // agrees with the project, identify the shared new finding
            // on both boards just as for a neutral filename.
            assert.deepEqual(plan.changes, []);
            assert.equal(plan.problems.length, 2);
            if (action === "independent") {
                for (const problem of plan.problems) assert.match(problem.message, /Several entries fit.*one at a time/);
            } else {
                const messages = new Map(plan.problems.map((p) => [p.file, p.message]));
                assert.match(messages.get("Board A"), /more review history with “Board B”.*intended suite/);
                assert.match(messages.get("Board B"), /more review history with “Board A”.*intended suite/);
                assert.deepEqual(w.load(inputs).changes, []);
                assert.deepEqual(w.file().suites, saved.suites);
            }
            continue;
        }
        if (action === "independent") {
            assert.deepEqual(plan.problems, []);
            w.load(inputs);
            assert.deepEqual(w.project("Board A").events, first.events);
            assert.deepEqual(w.project("Board B").events, next.events);
            assert.deepEqual(approvedSuites(w), ["Board B"]);
        } else {
            assert.ok(plan.problems.some((x) => /more review history with “Board A”/.test(x.message)));
            assert.ok(!plan.changes.some((x) => x.name === "Board B"));
            w.load(inputs);
            assert.deepEqual(w.project("Board B").events, base.events);
            assert.equal(approvedSuites(w).includes("Board B"), action === "withdraw");
        }
    }
});
for (const template of ["Template", "Board A"]) for (const action of ["sign", "withdraw", "finding"])
test("an unfilled or diverged board's download still identifies shared work · " + template + " · " + action, () => {
    const signed = signedManual(template);
    const base = action === "withdraw" ? signed : M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
    const finding = (p, text) => M.apply(p, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text });
    const first = { ...structuredClone(base), name: "Board A" };
    finding(first, "Board A only");
    const next = { ...structuredClone(first), name: "Board B" };
    if (action === "sign") review(next);
    if (action === "withdraw") M.apply(next, { type: "reopen", id: 1 });
    if (action === "finding") finding(next, "Check again");
    const local = structuredClone(base);
    finding(local, "Unsynced");
    const input = (data, file = "boards.json") => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file });
    for (const state of ["empty", "blank", "diverged", "both empty", "both blank", "missing", "renamed"])
        for (const reverse of [true, false]) for (const listed of [true, false]) for (const file of ["Board_A.project.json", "Board A.project.json"]) {
            // With no competing listing, the old label still identifies
            // the only saved board after a genuine rename.
            if (template === "Board A" && state === "missing") continue;
            const w = world(), a = { id: "a", name: first.name }, b = { id: "b", name: next.name };
            if (state === "blank" || state === "both blank") a.project = M.record(M.project("Template"));
            if (state === "diverged") a.project = M.record(local);
            if (state === "renamed") Object.assign(a, { name: "Bench A", project: M.record(base) });
            const before = state === "both blank" ? M.project("Template") : base;
            const suites = state === "both empty" ? [a, b] :
                [...(state === "missing" ? [] : [a]), { ...b, project: M.record(before) }];
            assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
            const saved = w.file();
            const inputs = [input(M.record(first), file), listed ?
                input({ ...saved, suites: [{ ...b, project: M.record(next) }] }) : input(M.record(next), "Board_B.project.json")];
            if (reverse) inputs.reverse();
            const plan = C.plan(w.col, w.projects, inputs);
            assert.deepEqual(w.file(), saved);
            assert.ok(!plan.problems.some((x) => /predates/.test(x.message)));
            if (state === "both empty" || state === "both blank") {
                const change = plan.changes.find((x) => x.name === b.name);
                assert.equal(change.confirmMatch, b.name);
                assert.deepEqual(change.related, [a.name]);
                assert.equal(change.sharedSetups, undefined);
            } else {
                assert.ok(plan.problems.some((x) => /more review history with “Board A”/.test(x.message)));
                assert.deepEqual(plan.changes, []);
                w.load(inputs);
                assert.deepEqual(w.file().suites, saved.suites);
                assert.equal(approvedSuites(w).includes(b.name), action === "withdraw");
            }
        }
});
test("a blank snapshot cannot reserve the suite named inside a manual download", () => {
    const input = (data, file) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file });
    for (const source of ["local", "copy", "renumbered", "previous name"])
    for (const custom of [false, true]) for (const reverse of [false, true]) {
        const w = world(), name = source === "previous name" ? "Earlier" : "Board A";
        w.load([manualCollection("local", { id: "a", name, project: M.record(M.project("Template")) })]);
        const snapshot = w.file(), original = w.col.suites[0].project;
        if (source === "copy" || source === "renumbered") snapshot.id = "peer";
        if (source === "renumbered") snapshot.suites[0].id = "external";
        if (source === "previous name") {
            C.renameSuite(w.col.suites[0], "Board A", w.project(name));
            snapshot.edited = "2020-01-01T00:00:00.000Z";
        }
        const signed = signedManual(custom ? "Template" : "Board A");
        const batch = [input(snapshot, "collection.json"),
            input(M.record(signed), custom ? "Board A.json" : "Board_A.project.json")];
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(actions(r), ["Board A updated"]);
        assert.equal(r.changes[0].confirmMatch, custom ? "Board A" : undefined);
        assert.equal(w.col.suites.length, 1);
        assert.equal(w.col.suites[0].project, original);
        assert.deepEqual(w.project("Board A").events, signed.events);
        assert.deepEqual(approvedSuites(w), ["Board A"]);
    }
});
test("a blank template and a later download share one expected or newly imported board", () => {
    for (const state of ["expected", "fresh", "foreign", "renumbered"])
    for (const custom of [false, true]) for (const reverse of [false, true]) {
        const w = world(), row = { id: "a", name: "Board A" };
        if (state !== "fresh") w.load([manualCollection("local", row)]);
        const snapshot = w.file();
        if (state === "foreign" || state === "renumbered") snapshot.id = "peer";
        snapshot.suites = [{ ...row, id: state === "renumbered" ? "external" : row.id,
            project: M.record(M.project("Template")) }];
        const signed = signedManual(custom ? "Template" : row.name);
        const download = manualBackup(signed);
        if (custom) download.file = "Board A.json";
        const batch = [file(snapshot, "snapshot.json", "collection"), download];
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(actions(r), ["Board A new"]);
        assert.equal(r.changes[0].confirmMatch, custom ? row.name : undefined);
        assert.deepEqual(w.col.suites.map((s) => s.id), [row.id]);
        assert.deepEqual(w.project(row.name).events, signed.events);
        assert.deepEqual(approvedSuites(w), [row.name]);
    }
});
test("an imported draft or signed backup fills a blank slot without losing the suite ID", () => {
    for (const kind of ["draft", "draft first", "manual first"])
    for (const state of ["expected", "fresh", "foreign", "renumbered", "blank", "blank alone", "loose"])
    for (const differs of [false, true]) for (const reverse of [false, true]) {
        const w = world(), row = { id: "a", name: "Board A" };
        const saved = state.startsWith("blank"), template = M.record(M.project("Template"));
        if (state !== "fresh") w.load([manualCollection("saved", { ...row, project: saved ? template : null })]);
        const project = w.col.suites[0]?.project;
        const snapshot = w.file();
        if (state === "foreign" || state === "renumbered") snapshot.id = "peer";
        snapshot.suites = [{ ...row, id: state === "renumbered" ? "external" : row.id, project: template }];
        const name = differs ? "Board-A" : row.name;
        const q = kind === "manual first" ? signedManual(name) : M.project(name);
        const data = draft("board-a");
        M.apply(q, { type: "import", data });
        if (kind === "draft first") review(q);
        const batch = [kind === "draft" ? file(data, "board-a.json") : manualBackup(q)];
        if (state === "loose") batch.push(manualBackup(M.project(kind === "draft" ? data.project : name)));
        else if (state !== "blank alone") batch.push(file(snapshot, "snapshot.json", "collection"));
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(actions(r), ["Board A " + (saved ? "updated" : "new")]);
        assert.deepEqual(w.col.suites.map((s) => [s.id, s.key]), [["a", "board-a"]]);
        if (saved) assert.equal(w.col.suites[0].project, project);
        if (kind !== "draft") {
            assert.equal(r.changes[0].confirmMatch, differs ? row.name : undefined);
            assert.deepEqual(w.project(row.name).events, q.events);
            assert.deepEqual(approvedSuites(w), [row.name]);
        }
    }
});
test("a loose blank gives way to the actual placement even when file and project labels differ", () => {
    for (const kind of ["raw", "draft first", "manual first", "manual", "custom"])
    for (const state of ["expected", "blank", "distinct"]) for (const reverse of [false, true]) {
        const w = world(), separate = state === "distinct", custom = kind === "custom";
        const board = custom ? "Board B" : "Board-A";
        const a = { id: "a", name: "Board A", project: state === "blank" ? M.record(M.project("Template")) : null };
        w.load([manualCollection("saved", a, ...(separate ? [{ id: "b", name: board }] : []))]);
        const raw = draft("Board-A");
        const q = kind === "draft first" ? M.project(board) : signedManual(custom ? "Template" : board);
        if (kind.endsWith("first")) M.apply(q, { type: "import", data: raw });
        if (kind === "draft first") review(q);
        const download = kind === "raw" ? file(raw, "Board-A.json") : manualBackup(q);
        if (custom) download.file = (separate ? board : a.name) + ".json";
        const empty = manualBackup(M.project(a.name));
        const r = w.load(reverse ? [download, empty] : [empty, download]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(w.col.suites.map((s) => s.id), separate ? ["a", "b"] : ["a"]);
        const destination = separate ? board : a.name;
        const change = r.changes.find((c) => c.name === destination);
        assert.equal(change.confirmMatch, kind !== "raw" && (!separate || custom) ? destination : undefined);
        if (separate) assert.deepEqual(w.project(a.name).events, []);
        if (kind !== "raw") assert.deepEqual(w.project(destination).events, q.events);
        else assert.equal(C.keyOf(w.project(destination)), raw.project);
        assert.deepEqual(approvedSuites(w), kind === "raw" ? [] : [destination]);
    }
});
test("a blank download cannot duplicate a freshly packed board under its suite label", () => {
    for (const sibling of [null, "Board-A", "Template"]) for (const reverse of [false, true])
    for (const custom of [false, true]) {
        const w = world(), p = signedManual("Template");
        const a = { id: "a", name: "Board A", project: M.record(p) };
        const packed = manualCollection("saved", a, ...(sibling ? [{ id: "b", name: sibling }] : []));
        const blank = custom ? file(M.record(M.project("Unassigned")), "Board A.json", "backup") :
            manualBackup(M.project(a.name));
        const r = w.load(reverse ? [packed, blank] : [blank, packed]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(actions(r), ["Board A new"]);
        assert.deepEqual(w.col.suites.map((s) => s.id), sibling ? ["a", "b"] : ["a"]);
        assert.deepEqual(r.without, sibling ? [sibling] : []);
        assert.deepEqual(approvedSuites(w), [a.name]);
        const later = { ...structuredClone(p), name: a.name };
        M.apply(later, { type: "reopen", id: 1 });
        const update = w.load([manualBackup(later)]);
        assert.deepEqual(update.problems, []);
        assert.deepEqual(actions(update), ["Board A updated"]);
        assert.deepEqual(approvedSuites(w), []);
        assert.deepEqual(w.project(a.name).events, later.events);
    }
});
test("a blank download yields to a new packed draft even when its ID differs from the label", () => {
    for (const raw of [false, true]) for (const reverse of [false, true]) {
        const w = world(), data = draft("board-a"), p = M.project(data.project);
        M.apply(p, { type: "import", data });
        review(p);
        const batch = [manualCollection("peer", { id: "a", name: "Board A",
            ...(raw ? { draft: data } : { project: M.record(p) }) }), manualBackup(M.project("Board A"))];
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(w.col.suites.map((s) => [s.id, s.name, s.key]), [["a", "Board A", data.project]]);
        assert.deepEqual(approvedSuites(w), raw ? [] : ["Board A"]);
    }
});
test("a missing project leaves its suite available without restoring another collection's link", () => {
    for (const packed of [false, true]) for (const raw of [false, true]) {
        const w = world(C.expect(C.create("Bench"), ["Board A"]));
        const [slot] = w.col.suites;
        slot.project = "gone";
        const other = structuredClone(w.col);
        const input = raw ? file(draft("board-a")) : manualBackup(signedManual(slot.name));
        const peer = manualCollection("saved", { id: "external", name: slot.name,
            ...(raw ? { draft: input.data } : { project: input.data }) });
        const r = w.load([packed ? peer : input]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(r.without, []);
        assert.deepEqual(w.col.suites.map((s) => s.id), [slot.id]);
        assert.notEqual(w.col.suites[0].project, slot.project);
        assert.ok(w.project(slot.name).events.length);
        assert.deepEqual(approvedSuites(w), raw ? [] : [slot.name]);
        assert.equal(C.record(other, w.projects).suites[0].project, undefined);
    }
});
test("packed drafts and keyed backups fill saved blank projects just like standalone files", () => {
    for (const kind of ["draft", "draft first", "manual first"])
    for (const collector of [false, true]) for (const differs of [false, true]) {
        const w = world(), name = differs ? "Board-A" : "Board A";
        const p = kind === "manual first" ? signedManual(name) : M.project(name);
        const data = draft("board-a");
        M.apply(p, { type: "import", data });
        if (kind === "draft first") review(p);
        w.load([manualCollection("saved", { id: "a", name: "Board A", project: M.record(M.project("Template")) })]);
        const original = w.col.suites[0].project;
        const raw = kind === "draft";
        const peer = manualCollection("peer", { id: "other", name, ...(raw ? { draft: data } : { project: M.record(p) }) });
        const collected = C.pack("Collector", [raw ? file(data) : manualBackup(p)]);
        const r = w.load([collector ? file(collected, "collected.json", "collection") : peer]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(actions(r), ["Board A updated"]);
        assert.deepEqual(w.col.suites.map((s) => [s.id, s.project, s.key]), [["a", original, data.project]]);
        assert.equal(r.changes[0].confirmMatch, differs && !(raw && collector) ? "Board A" : undefined);
        if (!raw) assert.deepEqual(w.project("Board A").events, p.events);
        assert.deepEqual(approvedSuites(w), raw ? [] : ["Board A"]);
    }
});
test("an existing draft owner takes precedence over a blank with the download name", () => {
    for (const reverse of [false, true]) {
        const w = world(), p = M.project("Saved");
        M.apply(p, { type: "import", data: draft("board-a") });
        w.load([manualCollection("saved", { id: "a", name: "Board A" },
            { id: "b", name: "Saved", project: M.record(p) })]);
        const snapshot = w.file();
        snapshot.suites = [{ id: "a", name: "Board A", project: M.record(M.project("Template")) }];
        review(p);
        const batch = [file(snapshot, "snapshot.json", "collection"), manualBackup({ ...p, name: "Board A" })];
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(w.col.suites.map((s) => [s.id, s.key]), [["a", null], ["b", "board-a"]]);
        assert.deepEqual(w.project("Board A").events, []);
        assert.deepEqual(approvedSuites(w), ["Saved"]);
    }
});
test("an event-free backup never blocks a withdrawal from the same board", () => {
    for (const source of ["packed", "loose", "two collections", "peer", "former name", "proposed rename"])
    for (const reverse of [false, true]) {
        const w = world(), p = signedManual("Board A");
        w.load([manualCollection("saved", { id: "a", name: p.name, project: M.record(p) })]);
        const original = w.col.suites[0].project;
        const first = w.file(), blank = M.project(p.name);
        first.suites[0].project = M.record(blank);
        if (source === "proposed rename") {
            first.edited = "2099-01-01T00:00:00.000Z";
            first.suites[0].name = "Bench A";
        }
        if (source === "former name") {
            first.edited = "2000-01-01T00:00:00.000Z";
            C.renameSuite(w.col.suites[0], "New Board", w.project(p.name));
        }
        if (source === "peer") {
            first.id = "peer";
            first.suites[0].id = "other";
        }
        const before = source === "loose" ? { ...manualBackup(blank), file: "early/Board_A.project.json" } :
            file(first, "early.json", "collection");
        M.apply(p, { type: "reopen", id: 1 });
        const last = w.file();
        last.suites[0].project = M.record(p);
        const after = source === "two collections" ? file(last, "later.json", "collection") :
            { ...manualBackup(p), file: "later/Board_A.project.json" };
        const r = w.load(reverse ? [after, before] : [before, after]);
        const destination = source === "former name" ? "New Board" : p.name;
        assert.deepEqual(actions(r), [destination + " updated"]);
        if (source === "proposed rename") {
            assert.equal(r.problems.length, 1);
            assert.match(r.problems[0].message, /Import the collection separately.*rename to “Bench A”/);
            assert.deepEqual(actions(w.load([before])), ["Bench A unchanged"]);
        } else assert.deepEqual(r.problems, []);
        assert.equal(r.changes[0].reopened, 1);
        assert.deepEqual(w.col.suites.map((s) => s.project), [original]);
        assert.deepEqual(w.projects.get(original).events, p.events);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("a refused download preserves the incoming blank template through a rename or conflict", () => {
    for (const mode of ["rename", "former label", "ambiguous", "misfiled"])
    for (const reverse of [false, true]) {
        const w = world(), rename = mode === "rename" || mode === "former label";
        if (rename) w.load([manualCollection("saved", { id: "a", name: "Earlier" })]);
        const project = M.record(M.project("Template"));
        const rows = [{ id: "a", name: "Board A", project }];
        if (!rename) rows.push({ id: "b", name: mode === "ambiguous" ? "Board A" : "Board B", project });
        const snapshot = { ...w.file(), suites: rows, edited: "2099-01-01T00:00:00.000Z" };
        const download = manualBackup(signedManual(mode === "former label" ? "Earlier" : "Board A"));
        if (mode === "misfiled") download.file = "Board_B.project.json";
        const batch = [file(snapshot, "snapshot.json", "collection"), download];
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, rename ? /renames.*intended suite/ :
            mode === "ambiguous" ? /More than one suite/ : /file name fits/);
        assert.deepEqual(w.file().suites.map(({ id, name, project }) => ({ id, name, project })), rows);
        assert.deepEqual(approvedSuites(w), []);
        if (rename) {
            assert.deepEqual(actions(w.load([download], 0)), ["Board A updated"]);
            assert.deepEqual(approvedSuites(w), ["Board A"]);
        }
    }
});
test("shared downloads fill empty or differently named templates only after confirmation", () => {
    const b = signedManual("Board B");
    const a = M.replay({ ...M.record(b), name: "Board A", events: b.events.slice(0, -1) });
    M.apply(a, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Board A only" });
    const signed = { ...structuredClone(a), name: b.name };
    review(signed);
    for (const local of ["empty", "template", "named"]) for (const named of [false, true])
    for (const source of ["local", "peer", "renumbered"]) for (const reverse of [false, true]) {
        const w = world(C.expect(C.create("Bench"), [a.name, b.name]));
        if (local !== "empty") for (const s of w.col.suites) {
            s.project = s.id;
            w.projects.set(s.project, M.project(local === "template" ? "Template" : s.name));
        }
        const ids = w.col.suites.map((s) => s.id);
        const snapshot = w.file();
        if (source !== "local") snapshot.id = "peer";
        for (const [i, s] of snapshot.suites.entries()) {
            if (source === "renumbered") s.id = "external" + i;
            s.project = M.record(M.project(named ? s.name : "Template"));
        }
        const batch = [file(snapshot, "snapshot.json", "collection"), manualBackup(a), manualBackup(signed)];
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(w.col.suites.map((s) => s.id), ids);
        assert.equal(r.changes.length, 2);
        for (const change of r.changes) {
            assert.equal(change.confirmMatch, change.name);
            assert.deepEqual(change.related, [change.name === a.name ? b.name : a.name]);
        }
        assert.deepEqual(approvedSuites(w), [b.name]);
    }
});
test("a fresh collection keeps two listed downloads separate before deciding which history is older", () => {
    for (const normalized of [false, true])
    for (const blank of [false, true]) for (const withdraw of [false, true]) for (const reverse of [false, true]) {
        const w = world(), signed = signedManual("Board A");
        const a = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        M.apply(a, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "On A" });
        if (withdraw) review(a);
        const b = { ...structuredClone(a), name: "Board B" };
        if (withdraw) M.apply(b, { type: "reopen", id: 1 });
        else review(b);
        const label = (p) => normalized ? p.name.replace(" ", "-") : p.name;
        const snapshot = manualCollection("snapshot", ...[a, b].map((p, i) => ({
            id: "s" + i, name: label(p), project: blank ? M.record(M.project("Template")) : null,
        })));
        const batch = [snapshot, manualBackup(a), manualBackup(b)];
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(w.col.suites.map((s) => s.id), ["s0", "s1"]);
        assert.equal(r.changes.length, 2);
        for (const change of r.changes) {
            assert.equal(change.confirmMatch, change.name);
            assert.deepEqual(change.related, [change.name === label(a) ? b.name : a.name]);
        }
        assert.deepEqual(w.project(label(a)).events, a.events);
        assert.deepEqual(w.project(label(b)).events, b.events);
        assert.deepEqual(approvedSuites(w), [label(withdraw ? a : b)]);
    }
});
test("loose blanks cannot suppress shared history on two differently spelled board downloads", () => {
    for (const withdraw of [false, true]) for (const reverse of [false, true]) {
        const w = world(C.expect(C.create("Bench"), ["Board A", "Board B"]));
        const ids = w.col.suites.map((s) => s.id);
        const signed = signedManual("Board-A");
        const a = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        M.apply(a, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "On A" });
        if (withdraw) review(a);
        const b = { ...structuredClone(a), name: "Board-B" };
        if (withdraw) M.apply(b, { type: "reopen", id: 1 });
        else review(b);
        const batch = [...w.col.suites.map((s) => manualBackup(M.project(s.name))), manualBackup(a), manualBackup(b)];
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(w.col.suites.map((s) => s.id), ids);
        assert.equal(r.changes.length, 2);
        for (const c of r.changes) {
            assert.equal(c.confirmMatch, c.name);
            assert.deepEqual(c.related, [c.name === "Board A" ? b.name : a.name]);
        }
        assert.deepEqual(w.project("Board A").events, a.events);
        assert.deepEqual(w.project("Board B").events, b.events);
        assert.deepEqual(approvedSuites(w), [withdraw ? "Board A" : "Board B"]);
    }
});
function sharedBoards(decision) {
    const signed = signedManual("Board A");
    const a = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
    M.apply(a, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "On A" });
    if (decision === "withdraw" || decision === "identical") review(a);
    const b = { ...structuredClone(a), name: "Board B" };
    if (decision === "A newer") review(a);
    if (decision === "sign") review(b);
    if (decision === "withdraw") M.apply(b, { type: "reopen", id: 1 });
    return [a, b];
}
test("a loose entry inside one manifest keeps its own board's decisions beside an inline review", () => {
    for (const key of ["", "Board_B.project.json", "review.json", "Board B.json", "Board-B.json", "Board B.project.json"])
    for (const mode of ["fresh", "open", "copy", "normalized"])
    for (const decision of ["sign", "withdraw", "A newer", "identical"]) for (const reverse of [false, true]) {
        const [a, b] = sharedBoards(decision);
        const rows = [packedManual("s0", a), { id: "s1", name: b.name }];
        const data = { ...world().file(), suites: reverse ? rows.reverse() : rows,
            entries: key ? { [key]: M.record(b) } : [M.record(b)] };
        const input = { ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "bench.json" };
        const local = mode === "normalized";
        const w = world(local ? C.expect(C.create("Bench"), ["Board-A", "Board-B"]) :
            mode === "fresh" ? C.create("Bench") : C.read(input.data));
        if (mode === "copy") {
            input.data = C.fill(input.data, w.col, w.projects).data;
            w.col.id = "copy";
        }
        const r = w.load([input]);
        const [left, right] = local ? ["Board-A", "Board-B"] : [a.name, b.name];
        assert.deepEqual(r.problems, []);
        assert.equal(w.col.suites.length, 2);
        assert.deepEqual(w.project(left).events, a.events);
        assert.deepEqual(w.project(right).events, b.events);
        const change = r.changes.find((c) => c.name === right);
        assert.equal(change.confirmMatch, right);
        assert.deepEqual(change.related, [a.name]);
        assert.deepEqual(approvedSuites(w).sort(), decision === "identical" ? [left, right] :
            [decision === "sign" ? right : left]);
    }
});
test("a named backup beside a packed withdrawal keeps both boards and confirms the shared approval", () => {
    for (const key of ["Board B.json", "Board-B.json", "Board_B.project.json", "review.json"])
    for (const standalone of [false, true]) for (const reverse of [false, true]) {
        const [a, b] = sharedBoards("identical");
        const w = world();
        w.load([manualCollection("saved", packedManual("s0", a), { id: "s1", name: b.name })]);
        const id = w.col.suites[0].project;
        M.apply(a, { type: "reopen", id: 1 });
        const rows = [packedManual("s0", a), { id: "s1", name: b.name }];
        const data = { ...w.file(), suites: reverse ? rows.reverse() : rows };
        if (!standalone) data.entries = { [key]: M.record(b) };
        const batch = [{ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "bench.json" }];
        if (standalone) batch.push(file(M.record(b), key, "backup"));
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(w.col.suites.map((s) => s.id), ["s0", "s1"]);
        assert.equal(w.col.suites[0].project, id);
        assert.deepEqual(w.project(a.name).events, a.events);
        assert.deepEqual(w.project(b.name).events, b.events);
        const change = r.changes.find((c) => c.name === b.name);
        assert.equal(change.confirmMatch, b.name);
        assert.deepEqual(change.related, [a.name]);
        assert.deepEqual(approvedSuites(w), [b.name]);
    }
});
test("a sibling filename cannot relabel an approval that names the inline board", () => {
    for (const key of ["Board B.json", "Board-B.json"]) for (const standalone of [false, true]) {
        const [a, b] = sharedBoards("sign"), w = world();
        const data = { ...w.file(), suites: [packedManual("s0", a), { id: "s1", name: b.name }] };
        const wrong = M.record({ ...b, name: a.name });
        if (!standalone) data.entries = { [key]: wrong };
        const batch = [{ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "bench.json" }];
        if (standalone) batch.push(file(wrong, key, "backup"));
        const r = w.load(batch);
        assert.ok(r.problems.some((p) => p.file === key && /Several entries|contents fit/.test(p.message)));
        assert.equal(w.project(b.name), undefined);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("a separate copy checks both saved owners before merging reviews from a common template", () => {
    for (const key of ["", "Board_B.project.json"]) for (const renumber of [false, true])
    for (const decision of ["sign", "withdraw", "A newer", "identical"]) for (const reverse of [false, true]) {
        const [a, b] = sharedBoards(decision);
        const base = decision === "A newer" ? b : a;
        const saved = world(), project = M.record({ ...base, name: "Template" });
        saved.load([manualCollection("saved", ...[a, b].map((p, i) => ({ id: "s" + i, name: p.name, project })))]);
        const original = saved.file();
        const rows = original.suites.map(({ id, name }, i) => ({ id: renumber ? "new" + i : id, name }));
        rows[0].project = M.record({ ...a, name: "Template" });
        const data = { ...original, suites: reverse ? rows.reverse() : rows,
            entries: key ? { [key]: M.record(b) } : [M.record(b)] };
        const input = { ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "bench.json" };
        const w = world({ ...C.read(input.data), id: "copy" });
        input.data = C.fill(input.data, saved.col, saved.projects).data;
        const r = w.load([input]);
        assert.deepEqual(saved.file(), original);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(w.col.suites.map((s) => s.id), rows.map((s) => s.id));
        assert.deepEqual(w.project(a.name).events, a.events);
        assert.deepEqual(w.project(b.name).events, b.events);
        const change = r.changes.find((c) => c.name === b.name);
        assert.equal(change.confirmMatch, b.name);
        assert.deepEqual(change.related, [a.name]);
        assert.deepEqual(approvedSuites(w).sort(), decision === "identical" ? [a.name, b.name] :
            [decision === "sign" ? b.name : a.name]);
    }
});
test("confirm a continuation when the inferred board and the inline owner share a project name", () => {
    for (const key of ["", "Board_B.project.json", "review.json"])
    for (const mode of ["new", "open", "copy", "saved"])
    for (const decision of ["sign", "withdraw"]) for (const reverse of [false, true]) {
        const [a, b] = sharedBoards(decision);
        const inline = { id: "a", name: a.name, project: { ...M.record(a), name: b.name } };
        const rows = [inline, { id: "b", name: b.name }];
        const data = { ...world().file(), suites: reverse ? rows.reverse() : rows,
            entries: key ? { [key]: M.record(b) } : [M.record(b)] };
        const input = { ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "bench.json" };
        const w = world(mode === "open" || mode === "copy" ? C.read(input.data) : C.create("Bench"));
        if (mode === "copy") {
            input.data = C.fill(input.data, w.col, w.projects).data;
            w.col.id = "copy";
        }
        if (mode === "saved") w.load([manualCollection("saved", inline)]);
        const r = w.load([input]);
        assert.deepEqual(r.without, [b.name]);
        assert.equal(r.changes.length, 1);
        assert.equal(r.changes[0].confirmMatch, a.name);
        assert.equal(r.changes[0].inferredSuite, b.name);
        assert.deepEqual(w.project(a.name).events, b.events);
        assert.deepEqual(approvedSuites(w), decision === "sign" ? [a.name] : []);
    }
});
test("a partially filled manifest keeps both boards when a separate review shares their finding", () => {
    for (const source of ["download", "custom", "earlier peer", "later peer", "Board B.json", "Board-B.json", "Board B.project.json"])
    for (const normalized of [false, true]) for (const blank of [false, true])
    for (const decision of ["sign", "withdraw", "A newer", "identical"]) for (const reverse of [false, true]) {
        const w = world(normalized ? C.expect(C.create("Bench"), ["Board-A", "Board-B"]) : C.create("Bench"));
        const ids = w.col.suites.map((s) => s.id);
        const [a, b] = sharedBoards(decision);
        const snapshot = manualCollection("snapshot", packedManual("s0", a),
            { id: "s1", name: b.name, project: blank ? M.record(M.project("Template")) : null });
        snapshot.data.id = "snapshot";
        const other = source.endsWith("peer") ? manualCollection("peer", packedManual("p1", b)) : manualBackup(b);
        if (source.endsWith("peer")) other.data.id = source === "earlier peer" ? "first" : "z";
        if (source === "custom") other.file = "folder/review.json";
        if (source.endsWith(".json")) other.file = source;
        const r = w.load(reverse ? [other, snapshot] : [snapshot, other]);
        assert.deepEqual(r.problems, []);
        assert.equal(w.col.suites.length, 2);
        if (normalized) assert.deepEqual(w.col.suites.map((s) => s.id), ids);
        const [left, right] = normalized ? ["Board-A", "Board-B"] : [a.name, b.name];
        const change = r.changes.find((c) => c.name === right);
        assert.equal(change.confirmMatch, right);
        assert.deepEqual(change.related, [a.name]);
        assert.deepEqual(w.project(left).events, a.events);
        assert.deepEqual(w.project(right).events, b.events);
        assert.deepEqual(approvedSuites(w).sort(), decision === "identical" ? [left, right] :
            [decision === "sign" ? right : left]);
    }
});
test("a renumbered peer and a blank export preserve the listed boards and shared-work prompt", () => {
    for (const state of ["empty", "stored", "fresh"]) for (const reverse of [false, true])
    for (const peerBlank of [false, true]) {
        const w = world(), signed = signedManual("Board B");
        const a = M.replay({ ...M.record(signed), name: "Board A", events: signed.events.slice(0, -1) });
        M.apply(a, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "On A" });
        const b = { ...structuredClone(a), name: "Board B" };
        review(b);
        const rows = (peer, blank) => [a, b].map((p, i) => ({
            id: (peer ? "peer" : "own") + i, name: p.name,
            project: M.record(blank ? M.project("Template") : p),
        }));
        if (state !== "fresh") w.load([manualCollection("saved", ...rows(false, true).map((s) =>
            state === "stored" ? s : { ...s, project: null }))]);
        const saved = w.col.suites.map((s) => s.project);
        const batch = [file({ ...w.file(), suites: rows(false, !peerBlank) }, "own.json", "collection"),
            manualCollection("peer", ...rows(true, peerBlank))];
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(r.problems, []);
        assert.equal(w.col.suites.length, 2);
        if (state !== "fresh") assert.deepEqual(w.col.suites.map((s) => s.id), ["own0", "own1"]);
        if (state === "stored") assert.deepEqual(w.col.suites.map((s) => s.project), saved);
        assert.equal(r.changes.length, 2);
        for (const change of r.changes) {
            assert.equal(change.confirmMatch, change.name);
            assert.deepEqual(change.related, [change.name === a.name ? b.name : a.name]);
        }
        assert.deepEqual(approvedSuites(w), ["Board B"]);
    }
});
test("a blank peer cannot add a second board beside a packed withdrawal", () => {
    for (const reverse of [false, true]) {
        const w = world(), p = signedManual("Board A");
        w.load([manualCollection("local", packedManual("a", p))]);
        const blank = manualCollection("peer", packedManual("other", M.project(p.name)));
        M.apply(p, { type: "reopen", id: 1 });
        const own = file({ ...w.file(), suites: [packedManual("a", p)] }, "new.json", "collection");
        const r = w.load(reverse ? [own, blank] : [blank, own]);
        assert.deepEqual(actions(r), ["Board A updated"]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(w.col.suites.map((s) => s.id), ["a"]);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("a custom filename cannot bypass a rename beside a blank template", () => {
    for (const stored of [false, true]) for (const title of ["Template", "Bench"])
    for (const name of ["Board A", "Board-A", "Earlier"]) for (const reverse of [false, true]) {
        const w = world(), project = M.record(M.project("Template"));
        w.load([manualCollection("saved", { id: "a", name: "Earlier", project: stored ? project : null })]);
        const snapshot = { ...w.file(), edited: "2099-01-01T00:00:00.000Z", suites: [{ id: "a", name: "Board A", project }] };
        const batch = [file(snapshot, "snapshot.json", "collection"), file(M.record(signedManual(title)), name + ".json", "backup")];
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /renames.*Import the collection first.*intended suite/);
        assert.deepEqual(w.col.suites.map((s) => [s.id, s.name]), [["a", "Board A"]]);
        assert.deepEqual(w.project("Board A").events, []);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("a blank snapshot keeps the shared-history and differing-label prompts on the original suites", () => {
    const signed = signedManual("Board B");
    const a = M.replay({ ...M.record(signed), name: "Board A", events: signed.events.slice(0, -1) });
    M.apply(a, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Shared finding" });
    const b = { ...structuredClone(a), name: "Board B" };
    review(b);
    for (const mode of ["both", "one", "similar"]) for (const reverse of [true, false]) {
        const w = world(), similar = mode === "similar";
        const names = similar ? ["Board A"] : ["Board A", "Board B"];
        w.load([manualCollection("saved", ...names.map((name, i) => ({
            id: "s" + i, name, project: M.record(M.project(similar ? name : "Template")),
        })))]);
        const before = structuredClone(w.col.suites);
        const batch = [file(w.file(), "snapshot.json", "collection")];
        if (mode === "both") batch.push(manualBackup(a));
        batch.push(similar ? { ...manualBackup({ ...b, name: "Board-A" }), file: "Board A.json" } : manualBackup(b));
        const r = w.load(reverse ? batch.reverse() : batch);
        const board = similar ? "Board A" : "Board B";
        assert.deepEqual(r.problems, []);
        assert.deepEqual(w.col.suites.map((s) => s.project), before.map((s) => s.project));
        const change = r.changes.find((c) => c.name === board);
        assert.equal(change.action, "updated");
        assert.equal(change.confirmMatch, mode === "one" ? undefined : board);
        assert.deepEqual(change.related, mode === "both" ? ["Board A"] : undefined);
        assert.deepEqual(approvedSuites(w), [board]);
    }
});
test("a dated project filename explains a name mismatch on a suite with no history", () => {
    const w = world(C.expect(C.create("Bench"), ["PSU"])), p = signedManual("PSU");
    const batch = [{ ...manualBackup(p), file: "PSU 2026-12-01.project.json" }];
    const r = w.load(batch);
    assert.deepEqual(actions(r), []);
    assert.match(r.problems[0].message, /filename .*does not match the listed suite “PSU”.*intended suite/);
    assert.doesNotMatch(r.problems[0].message, /shares history/);
    assert.deepEqual(actions(w.load(batch, 0)), ["PSU new"]);
    assert.deepEqual(approvedSuites(w), ["PSU"]);
});
test("standalone filenames distinguish listed boards sharing a template and a finding", () => {
    const signed = signedManual("Template");
    const first = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
    M.apply(first, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Board A only" });
    for (const board of ["Board B", "Board-A"]) for (const blank of [false, "template", "named"])
    for (const action of ["sign", "finding", "duplicate"])
    for (const snapshot of ["none", "first", "last"]) for (const reverse of [false, true]) {
        const w = world();
        w.load([manualCollection("local", ...["Board A", board].map((name, i) => ({
            id: "s" + i, name, ...(blank ? { project: M.record(M.project(blank === "named" ? name : "Template")) } : {}),
        })))]);
        const last = structuredClone(first);
        if (action === "sign") review(last);
        if (action === "finding") M.apply(last, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "B" });
        const a = { ...manualBackup(first), file: "Board A.json" };
        const b = { ...manualBackup(last), file: board + ".json" };
        const batch = reverse ? [b, a] : [a, b];
        const own = file(w.file(), "local.json", "collection");
        if (snapshot === "first") batch.unshift(own);
        if (snapshot === "last") batch.push(own);
        const result = w.load(batch);
        const keepA = action === "duplicate" && !reverse;
        const [kept, other] = keepA ? ["Board A", board] : [board, "Board A"];
        const expected = [kept + (blank ? " updated" : " new")];
        if (blank === "named" && snapshot !== "none") expected.push(other + " unchanged");
        assert.deepEqual(actions(result).sort(), expected.sort());
        const change = result.changes.find((c) => c.name === kept);
        assert.equal(change.confirmMatch, kept);
        assert.deepEqual(change.related, [other]);
        assert.equal(result.problems.length, 1);
        assert.equal(result.problems[0].file, other + ".json");
        assert.match(result.problems[0].message, /shares history with .*intended suite/);
        assert.doesNotMatch(result.problems[0].message, /predates/);
        assert.deepEqual(w.project(kept).events, last.events);
        assert.equal(w.project(other)?.events.length ?? 0, 0);
        assert.deepEqual(w.load([keepA ? b : a], keepA ? 1 : 0).problems, []);
        assert.deepEqual(w.project(other).events, first.events);
        assert.deepEqual(w.project(kept).events, last.events);
    }
});
test("refusing a download still leaves its findings available for comparison", () => {
    const signed = signedManual("Template");
    const base = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
    const a = { ...structuredClone(base), name: "Board A" };
    M.apply(a, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text: "Board A only" });
    for (const conflict of ["filename", "third listing", "same project name", "template name", "missing listing", "loose entry", "independent"])
    for (const reverse of [false, true]) {
        const w = world(), b = structuredClone(conflict === "independent" ? base : a);
        if (conflict !== "same project name") b.name = "Board B";
        review(b);
        const rows = ["Board A", "Board B", "Board C"].map((name, i) => ({ name, id: "s" + i }));
        const input = (data, file) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file });
        const suites = rows.map((s, i) => i === 1 ? { ...s, project: M.record(base) } : s);
        if (conflict === "loose entry" || conflict === "missing listing") suites.shift();
        assert.deepEqual(w.load([input({ ...w.file(), suites }, "saved.json")]).problems, []);
        const returned = [{ ...rows[1], project: M.record(b) }];
        if (conflict === "third listing") returned.push({ ...rows[2], project: M.record({ ...base, name: "Board C" }) });
        const templated = conflict === "template name" || conflict === "missing listing";
        const download = templated ? { ...a, name: "Template" } : a;
        const name = conflict === "filename" ? "Board C.json" : "Board A.project.json";
        const manifest = { ...w.file(), suites: returned };
        const inputs = conflict === "loose entry" ?
            [input({ ...manifest, files: { "Board A.json": M.record(a) } }, "boards.json")] :
            [input(M.record(download), name), input(manifest, "boards.json")];
        const r = w.load(reverse ? inputs.reverse() : inputs);
        assert.ok(!r.problems.some((x) => /predates/.test(x.message)));
        if (conflict === "independent") {
            assert.deepEqual(w.project("Board B").events, b.events);
            assert.deepEqual(approvedSuites(w), ["Board B"]);
            continue;
        }
        const source = conflict === "missing listing" ? "Template" : "Board A";
        assert.ok(r.problems.some((x) => x.message.includes("more review history with “" + source + "”")));
        assert.deepEqual(w.project("Board B").events, base.events);
        assert.deepEqual(approvedSuites(w), []);
    }
});
for (const action of ["sign", "withdraw", "finding"])
test("a peer ID or a shared template name cannot conceal another board's findings · " + action, () => {
    const signed = signedManual("Template");
    const base = action === "withdraw" ? signed : M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
    const finding = (p, text) => M.apply(p, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text });
    const input = (data, file) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file });
    for (const layout of ["peer", "peer distinct", "peer pair", "peer + download", "peer original", "peer original template",
        "Board A.project.json", "Board_A.project.json", "loose"]) {
        const peer = layout.startsWith("peer");
        const template = layout.endsWith("template");
        const first = { ...structuredClone(base), name: peer && !template ? "Board A" : "Template" };
        finding(first, "Board A only");
        const next = { ...structuredClone(first), name: peer && !template ? "Board B" : "Template" };
        if (action === "sign") review(next);
        if (action === "withdraw") M.apply(next, { type: "reopen", id: 1 });
        if (action === "finding") finding(next, "Check again");
        for (const state of ["empty", "blank", "diverged", "missing", "renamed", "both empty", "both blank"])
        for (const reverse of [false, true]) {
            if (!peer && (state === "missing" || state === "renamed")) continue;
            const w = world(), a = { id: "a", name: "Board A" }, b = { id: "b", name: peer ? "Board B" : next.name };
            const empty = state.startsWith("both");
            if (state.endsWith("blank")) a.project = M.record(M.project("Template"));
            if (state === "diverged") {
                const local = structuredClone(base);
                finding(local, "Unsynced");
                a.project = M.record(local);
            }
            if (state === "renamed") Object.assign(a, { name: "Bench A", project: M.record(base) });
            const savedB = empty ? state === "both blank" ? { ...b, project: M.record(M.project(b.name)) } : b :
                { ...b, project: M.record(base) };
            const suites = state === "missing" ? [savedB] : [a, savedB];
            assert.deepEqual(w.load([input({ ...w.file(), suites }, "saved.json")]).problems, []);
            const original = { ...w.file(), suites: [{ ...b, project: M.record(next) }] };
            const other = { ...w.file(), id: "peer", suites: [{ id: b.id, name: "Board A", project: M.record(first) }] };
            if (layout === "peer distinct" || layout === "peer pair") other.suites[0].id = "p1";
            if (layout.startsWith("peer original")) {
                other.id = original.id;
                other.suites[0].id = a.id;
            }
            if (layout === "peer pair") {
                original.id = "second-peer";
                original.suites[0].id = "p2";
            }
            const inputs = layout === "loose" ?
                [input({ ...original, files: { "Board A.json": M.record(first) } }, "original.json")] :
                [peer ? input(other, "peer.json") : input(M.record(first), layout),
                    layout === "peer + download" ? input(M.record(next), "Board_B.project.json") : input(original, "original.json")];
            const r = C.plan(w.col, w.projects, reverse ? inputs.reverse() : inputs);
            const context = JSON.stringify({ layout, state, reverse, problems: r.problems, changes: actions(r) });
            assert.ok(!r.problems.some((x) => /predates/.test(x.message)), context);
            const change = r.changes.find((x) => x.name === b.name);
            if (change) {
                assert.ok(empty, context);
                assert.equal(change.confirmMatch, b.name, context);
                assert.ok(change.related.includes("Board A"), context);
                assert.equal(r.next.suites.filter((x) => x.name === b.name).length, 1, context);
            } else {
                assert.ok(r.problems.some((x) => /more review history with “Board A”|Several entries fit/.test(x.message)), context);
                w.load(inputs);
                assert.deepEqual(w.project(b.name)?.events, savedB.project?.events, context);
                assert.equal(approvedSuites(w).includes(b.name), !empty && action === "withdraw");
            }
        }
    }
});
for (const action of ["sign", "withdraw", "duplicate"])
test("a filename can distinguish a missing board even with identical template names · " + action, () => {
    const signed = signedManual("Template");
    const base = action === "withdraw" ? signed : M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
    const first = structuredClone(base);
    M.apply(first, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text: "Board A only" });
    const latest = structuredClone(first);
    if (action === "withdraw") M.apply(latest, { type: "reopen", id: 1 });
    if (action === "sign") review(latest);
    const input = (data, file) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file });
    for (const state of ["listed", "renamed", "original", "same", "copied", "empty", "blank"])
    for (const loose of [true, false]) for (const reverse of [true, false]) {
        const w = world(), b = { name: ["renamed", "original"].includes(state) ? "Template" : "Board B", id: "b" };
        const empty = state === "empty" || state === "blank";
        const name = empty || state === "copied" ? "Board A" : state === "same" ? "Board B" : "Template";
        const local = empty ? M.project("Template") : { ...base, name: state === "same" ? name : base.name };
        w.load([manualCollection("saved", state === "empty" ? b : { ...b, project: M.record(local) })]);
        if (state === "renamed") {
            b.name = "Board B";
            C.renameSuite(w.col.suites[0], b.name, w.project("Template"));
        }
        const original = { ...w.file(), suites: [{ ...b, project: M.record({ ...latest, name }) }] };
        const download = M.record({ ...first, name });
        const files = loose ? [input({ ...original, files: { "Board A.json": download } }, "reviews.json")] :
            [input(download, "Board_A.project.json"), input(original, "reviews.json")];
        const r = w.load(reverse ? files.reverse() : files);
        const context = JSON.stringify({ state, loose, reverse, problems: r.problems, changes: actions(r) });
        assert.ok(!r.problems.some((x) => /predates|already included|Kept the listed suite/.test(x.message)), context);
        if (empty) {
            const change = r.changes.find((x) => x.name === b.name);
            assert.equal(change?.confirmMatch, b.name, context);
            assert.deepEqual(change.related, ["Board A"], context);
            continue;
        }
        assert.ok(r.problems.some((x) => /more review history/.test(x.message)), context);
        assert.deepEqual(w.project(b.name).events, base.events);
        assert.equal(approvedSuites(w).includes(b.name), action === "withdraw");
    }
});
for (const action of ["sign", "withdraw"])
test("a saved listing still identifies a renamed board across snapshots · " + action, () => {
    const signed = signedManual("Template");
    const base = action === "withdraw" ? signed : M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
    const input = (data, file) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file });
    for (const mode of ["peer", "incoming rename", "download", "loose", "numbered", "same label"])
    for (const state of ["saved", "empty", "blank"]) for (const reverse of [false, true]) {
        const w = world(), same = mode === "same label", template = mode === "loose" || mode === "numbered";
        const b = { id: "b", name: same || template ? "Template" : "Board B" };
        if (state !== "empty") b.project = M.record(state === "blank" ? M.project("Template") : base);
        w.load([input({ ...w.file(), suites: [b] }, "saved.json")]);
        const row = w.col.suites[0];
        if (!same && mode !== "incoming rename")
            C.renameSuite(row, template ? "Board B" : "Bench 2", w.projects.get(row.project));
        const saved = w.file(), first = { ...structuredClone(base), name: same || template ? "Template" : "Board A" };
        M.apply(first, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Board A only" });
        const next = { ...structuredClone(first), name: same || mode === "download" ? first.name : "Board B" };
        if (action === "sign") review(next);
        else M.apply(next, { type: "reopen", id: 1 });
        const name = same ? "Template" : mode === "incoming rename" ? "Bench 2" : "Board B";
        const original = { ...saved, suites: [{ id: "b", name, project: M.record(next) }] };
        const batch = [];
        if (mode === "loose") original.files = { "Board A.json": M.record(first) };
        else if (mode === "download" || mode === "numbered")
            batch.push(input(M.record(first), template ? "Board_A.project (1).json" : "Board_A.project.json"));
        else batch.push(input({ ...saved, id: same ? saved.id : "peer", suites: [
            { id: "a", name: first.name, project: M.record(first) },
        ] }, "other.json"));
        batch.push(input(original, "original.json"));
        const r = C.plan(w.col, w.projects, reverse ? batch.reverse() : batch);
        const context = JSON.stringify({ mode, state, reverse, problems: r.problems, changes: actions(r) });
        const change = r.changes.find((x) => x.name === row.name);
        assert.deepEqual(w.file(), saved);
        if (same || state === "saved") {
            assert.equal(change, undefined, context);
            assert.ok(r.problems.some((x) => (same ? /Different suite IDs/ : /more review history/).test(x.message)), context);
            w.load(batch);
            assert.deepEqual(w.project(row.name)?.events, b.project?.events, context);
            assert.equal(approvedSuites(w).includes(row.name), state === "saved" && action === "withdraw", context);
        } else {
            assert.equal(change?.confirmMatch, row.name, context);
            assert.deepEqual(change.related, [first.name], context);
        }
    }
});
test("an earlier download of the same board still yields to its newer collection backup", () => {
    const w = world(), signed = signedManual("Board A");
    const base = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
    const a = { id: "a", name: signed.name };
    w.load([manualCollection(w.col.id, a, { id: "b", name: "Board B" })]);
    const result = w.load([{ ...manualBackup(base), file: "Board_A.project.json" },
        manualCollection(w.col.id, { ...a, project: M.record(signed) })]);
    assert.equal(result.problems.length, 1);
    assert.match(result.problems[0].message, /predates/);
    assert.deepEqual(approvedSuites(w), [a.name]);
});
test("a new board copied from a returning review leaves the original recoverable", () => {
    for (const extra of ["neither", "original", "copy"]) {
        const w = world(), a = signedManual("Board A");
        const base = { ...M.record(a), events: a.events.slice(0, -1) };
        const input = (suites) => file({ ...w.file(), suites }, "returned.json", "collection");
        const row = { id: "a", name: "Board A" };
        w.load([input([{ ...row, project: base }])]);
        const c = structuredClone(a);
        if (extra !== "neither") M.apply(extra === "original" ? a : c,
            { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text: extra });
        const returned = input([{ ...row, project: M.record(a) },
            { id: "c", name: "Board C", project: M.record(c) }]);
        const result = w.load([returned]);
        assert.match(result.problems[0].message, /more review history with “Board C”/);
        assert.deepEqual(approvedSuites(w), ["Board C"]);
        assert.deepEqual(w.project("Board A").events, base.events);
        assert.deepEqual(w.load([manualBackup(a)], 0).problems, []);
        assert.deepEqual(w.project("Board A").events, a.events);
        assert.deepEqual(w.project("Board C").events, c.events);
    }
});
for (const layout of ["inline", "key", "reference"])
test("an incoming finding supersedes the stored setup in an empty-board prompt · " + layout, () => {
    for (const blank of [true, false]) for (const reverse of [true, false]) {
        const w = world(), signed = signedManual("Template");
        const p = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "boards.json" });
        const a = { id: "a", name: "Board A" }, b = { id: "b", name: "Board B" };
        const suites = [{ ...a, project: M.record(p) }, blank ? { ...b, project: M.record(M.project("Template")) } : b];
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        M.apply(p, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text: "Board A only" });
        const q = structuredClone(p);
        review(q);
        const saved = w.file(), rows = [a, b];
        const data = { ...saved, suites: reverse ? rows.reverse() : rows };
        for (const row of rows) {
            const project = M.record(row === a ? p : q);
            if (layout === "inline") row.project = project;
            else {
                if (layout === "reference") row.file = row.id + "17.json";
                (data.files ??= {})[row.file ?? row.id] = project;
            }
        }
        const plan = C.plan(w.col, w.projects, [input(data)]);
        const change = plan.changes.find((c) => c.name === "Board B");
        assert.equal(change.confirmMatch, "Board B");
        assert.deepEqual(change.related, ["Board A"]);
        assert.equal(change.sharedSetups, undefined);
        assert.deepEqual(w.file(), saved);
    }
});
for (const state of ["empty", "blank", "new sibling", "fresh"])
test("compare incoming siblings before assigning an empty board · " + state, () => {
    for (const reverse of [true, false]) for (const peer of [false, true])
    for (const name of ["Template", "Board A", "Board B"]) for (const finding of [false, true]) {
        const w = world(), signed = signedManual("Template");
        const p = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "boards.json" });
        const a = { id: "a", name: "Board A" }, b = { id: "b", name: "Board B" };
        if (state === "blank") b.project = M.record(M.project("Template"));
        if (state !== "fresh") {
            const suites = state === "new sibling" ? [b] : [a, b];
            assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        }
        if (finding) M.apply(p, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text: "Board A only" });
        const q = structuredClone(p);
        review(q);
        const rows = [{ ...a, project: M.record(p) }, { ...b, project: M.record({ ...q, name }) }];
        const saved = w.file();
        const data = input({ ...saved, id: peer ? "peer" : saved.id, suites: reverse ? rows.reverse() : rows });
        const plan = C.plan(w.col, w.projects, [data]);
        assert.deepEqual(w.file(), saved);
        assert.deepEqual(plan.problems, []);
        const change = plan.changes.find((c) => c.name === "Board B");
        if (state === "fresh") assert.equal(change.confirmMatch, undefined);
        else {
            assert.equal(change.confirmMatch, "Board B");
            assert.deepEqual(change.related, ["Board A"]);
            assert.deepEqual(change.sharedSetups, finding ? undefined : ["Board A"]);
        }
        assert.deepEqual(approvedSuites(w), []);
    }
});
for (const action of ["sign", "withdraw", "finding"])
test("compare listed histories from the same import before updating a shorter board · " + action, () => {
    for (const state of ["absent", "empty", "behind"]) for (const reverse of [true, false])
    for (const label of ["Board A", "Template", "Board B"]) for (const peer of [false, true]) {
        const w = world(), signed = signedManual("Template");
        const base = action === "withdraw" ? signed : M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const a = { id: "a", name: "Board A" }, b = { id: "b", name: "Board B", project: M.record(base) };
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "boards.json" });
        const suites = [b];
        if (state !== "absent") suites.push(state === "empty" ? a : { ...a, project: M.record(base) });
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        const saved = w.file(), first = structuredClone(base);
        const finding = (p, text) => M.apply(p, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text });
        finding(first, "Board A only");
        const next = structuredClone(first);
        if (action === "sign") review(next);
        if (action === "withdraw") M.apply(next, { type: "reopen", id: 1 });
        if (action === "finding") finding(next, "Check again");
        const rows = [{ ...a, project: M.record(first) }, { ...b, project: M.record({ ...next, name: label }) }];
        if (reverse) rows.reverse();
        const incoming = input({ ...saved, id: peer ? "peer" : saved.id, suites: rows });
        const plan = C.plan(w.col, w.projects, [incoming]);
        assert.deepEqual(w.file(), saved);
        assert.ok(plan.problems.some((x) => /more review history with “Board A”/.test(x.message)));
        assert.ok(!plan.changes.some((c) => c.name === "Board B"));
        w.load([incoming]);
        assert.deepEqual(w.project("Board B").events, base.events);
        assert.equal(approvedSuites(w).includes("Board B"), action === "withdraw");
    }
});
test("a setup-only namesake cannot hide a shared finding", () => {
    for (const reverse of [false, true]) {
        const w = world(), q = signedManual("Template");
        const base = M.replay({ ...M.record(q), events: q.events.slice(0, -1) });
        const reviewed = structuredClone(base);
        M.apply(reviewed, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text: "A1" });
        const input = (rows) => file({ ...w.file(), suites: rows }, "boards.json", "collection");
        const rows = [{ id: "a", name: "First", project: M.record(base) },
            { id: "b", name: "Second", project: M.record(reviewed) }];
        const d = { id: "d", name: "Board D" };
        if (reverse) rows.reverse();
        assert.deepEqual(w.load([input([...rows, d])]).problems, []);
        w.col.suites[0].name = w.col.suites[1].name = "Bench";
        const p = structuredClone(reviewed);
        review(p);
        const plan = C.plan(w.col, w.projects, [input([{ ...d, project: M.record(p) }])]);
        assert.deepEqual(plan.problems, []);
        assert.deepEqual(plan.changes[0].related, ["Bench"]);
        assert.equal(plan.changes[0].sharedSetups, undefined);
        assert.equal(plan.changes[0].confirmMatch, "Board D");
    }
});
for (const label of ["Board A", "Template", "Board B"])
for (const action of ["sign", "withdraw", "finding"])
test("an original inline listing checks competing manual work · " + label + " · " + action, () => {
    for (const deeper of [false, true]) for (const both of [false, true]) {
        const w = world(), signed = signedManual("Template");
        const base = action === "withdraw" ? signed : M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const a = structuredClone(base);
        const finding = (p, text) => M.apply(p, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text });
        if (deeper) finding(a, "Board A only");
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "original.json" });
        const suites = [{ id: "a", name: "Board A", project: M.record(a) },
            { id: "b", name: "Board B", project: M.record(base) }];
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        const saved = w.file(), incoming = structuredClone(a);
        incoming.name = label;
        if (action === "sign") review(incoming);
        if (action === "withdraw") M.apply(incoming, { type: "reopen", id: 1 });
        if (action === "finding") finding(incoming, "Check again");
        const row = { ...suites[1], project: M.record(incoming) };
        const backup = input({ ...saved, suites: both ? [row, suites[0]] : [row] });
        const plan = C.plan(w.col, w.projects, [backup]);
        assert.deepEqual(w.file(), saved);
        if (deeper) {
            assert.equal(plan.problems.length, 1);
            assert.match(plan.problems[0].message, /more review history with “Board A”.*intended suite/);
            assert.ok(w.load([backup]).changes.every((x) => x.action === "unchanged"));
            assert.deepEqual(w.file().suites, saved.suites);
            assert.deepEqual(approvedSuites(w), action === "withdraw" ? ["Board A", "Board B"] : []);
            continue;
        }
        assert.deepEqual(plan.problems, []);
        const change = plan.changes.find((x) => x.name === "Board B");
        if (label === "Board B") assert.equal(change.confirmMatch, undefined);
        else {
            assert.equal(change.confirmMatch, "Board B");
            assert.deepEqual(change.sharedSuites, ["Board A"]);
            assert.deepEqual(change.sharedSetups, action !== "withdraw" ? ["Board A"] : undefined);
        }
        assert.deepEqual(w.load([backup]).problems, []);
        assert.deepEqual(w.project("Board A").events, a.events);
        assert.deepEqual(w.project("Board B").events, incoming.events);
        assert.deepEqual(approvedSuites(w), action === "sign" ? ["Board B"] : action === "withdraw" ? ["Board A"] : []);
        assert.ok(w.load([backup]).changes.every((x) => !x.confirmMatch && x.action === "unchanged"));
    }
});
for (const action of ["sign", "withdraw"])
test("a renamed project download cannot silently extend a shorter template · " + action, () => {
    for (const mode of ["standalone", "loose", "peer", "relisted", "keyed", "template", "original"])
    for (const state of ["same", "local", "longer", "fork"]) {
        const w = world(), signed = signedManual("Template");
        const base = action === "sign" ? M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) }) : signed;
        const p = structuredClone(base);
        const finding = (project, text) => M.apply(project, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text });
        const stronger = state === "longer" || state === "fork";
        if (stronger) finding(p, "Board A only");
        const a = structuredClone(p);
        if (state === "fork" || state === "local") finding(a, "Local change");
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file: "peer.json" });
        const suites = [{ id: "s1", name: "Board A", project: M.record(a) },
            { id: "s2", name: "Board B", project: M.record(base) }];
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        const saved = w.file();
        if (action === "sign") review(p);
        else M.apply(p, { type: "reopen", id: 1 });
        if (mode === "peer") {
            // The label and the longer history identify A even if
            // the peer has reused B's ID and omitted the other row.
            if (state !== "fork") continue;
            const row = { id: "s2", name: "Board A", project: M.record(p) };
            const r = w.load([input({ ...saved, id: "copy", suites: [row] })]);
            assert.equal(r.problems.length, 1);
            assert.match(r.problems[0].message, /Both copies.*review work/);
            assert.deepEqual(w.file(), saved);
            continue;
        }
        if (mode !== "template") p.name = "Board B";
        const row = { id: mode === "original" ? "s2" : "new-b", name: "Board B" };
        const returned = { ...saved, suites: [row] };
        if (mode === "keyed") returned.entries = { [row.id]: M.record(p) };
        else row.project = M.record(p);
        const backup = mode === "standalone" ? manualBackup(p) : mode === "loose" ? looseManual(p) : input(returned);
        const plan = C.plan(w.col, w.projects, [backup]);
        assert.deepEqual(w.file(), saved);
        if (mode === "original" && !stronger) {
            assert.deepEqual(plan.problems, []);
            assert.equal(plan.changes[0].confirmMatch, undefined);
            assert.equal(plan.changes[0].name, "Board B");
            continue;
        }
        if (stronger) {
            assert.equal(plan.problems.length, 1);
            assert.match(plan.problems[0].message, /more review history with “Board A”.*intended suite/);
            assert.deepEqual(plan.changes, []);
            assert.deepEqual(w.load([backup]).changes, []);
            assert.deepEqual(w.file().suites, saved.suites);
            if (state === "fork") continue;
            const direct = w.load([manualBackup(p)], 0);
            assert.deepEqual(direct.problems, []);
            assert.deepEqual(w.project("Board A").events, p.events);
            assert.deepEqual(w.project("Board B").events, base.events);
        } else {
            assert.deepEqual(plan.problems, []);
            assert.equal(plan.changes[0].confirmMatch, "Board B");
            assert.deepEqual(plan.changes[0].sharedSuites, ["Board A"]);
            assert.deepEqual(w.load([backup]).problems, []);
            assert.deepEqual(w.project("Board A").events, a.events);
            assert.deepEqual(w.project("Board B").events, p.events);
        }
        const restored = world();
        assert.deepEqual(restored.load([input(w.file())]).problems, []);
        assert.deepEqual(approvedSuites(restored), [stronger === (action === "sign") ? "Board A" : "Board B"]);
    }
});
function signedManual(name, at) {
    const p = M.project(name);
    M.apply(p, { type: "add", names: ["Meter"], group: "Own" }, at);
    const legacy = { file: "meter.py", revision: "v3", text: "read()", from: 1 };
    M.apply(p, { type: "edit", id: 1, name: "Meter", group: "Own", intent: "Read", config: "",
        depends: [], legacy, target: { ...legacy, file: "Meter.cs" } });
    review(p);
    return p;
}
function forkManual(signed) {
    const fork = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
    M.apply(fork, { type: "review", id: 1, actor: "Lee" });
    return fork;
}
for (const kind of ["draft", "backup", "manual"])
test("a former name beside a renamed suite cannot displace a resolved copy entry · " + kind, () => {
    const w = world();
    const former = kind === "manual" ? "PSU" : "Power Supply";
    const p = kind === "manual" ? signedManual(former) : M.project(former);
    if (kind !== "manual") {
        M.apply(p, { type: "import", data: draft("power-supply") });
        review(p);
    }
    w.load([manualBackup(p)]);
    const [local] = w.col.suites;
    local.name = "DC supply";
    w.col = C.expect(w.col, [former]);
    const saved = w.file();
    const revised = structuredClone(p);
    M.apply(revised, { type: "reopen", id: 1 });
    const value = kind === "draft" ? draft("power-supply", (d) => d.tests[0].configuration = "Revised") : M.record(revised);
    for (const reverse of [false, true]) for (const newIds of [false, true])
    for (const omit of [false, true])
    for (const source of ["DC supply.json", "other.json", "array", ...(kind === "draft" ? [] : [files.saved(former) + ".json"])]) {
        const signed = source !== "DC supply.json" && kind !== "draft";
        const supplied = signed ? M.record(p) : value;
        const entries = source === "array" ? [supplied] : { [source]: supplied };
        const suites = saved.suites.map(({ id, name }) => ({ id, name }));
        if (omit) suites.pop();
        if (newIds) suites.forEach((s, i) => s.id = "independent-" + i);
        if (reverse) suites.reverse();
        const data = { ...saved, suites, entries };
        const opened = files.open(Buffer.from(JSON.stringify(data))).data;
        const filled = C.fill(opened, w.col, w.projects);
        const copy = world({ ...C.read(opened), id: "copy" });
        const result = copy.load([file(filled.data, "rack.json", "collection")]);
        assert.deepEqual(result.problems, []);
        assert.deepEqual(result.without, omit ? [] : [former]);
        assert.deepEqual(filled.carried, []);
        assert.deepEqual(approvedSuites(copy), signed ? [local.name] : []);
        if (kind === "draft") assert.equal(copy.project(local.name).tests[0].config, "Revised");
        else assert.deepEqual(copy.project(local.name).events, signed ? p.events : revised.events);
        const restored = world();
        assert.deepEqual(restored.load([file(copy.file(), "copy.json", "collection")]).problems, []);
        assert.deepEqual(approvedSuites(restored), signed ? [local.name] : []);
        assert.deepEqual(restored.project(local.name).events, copy.project(local.name).events);
        assert.deepEqual(w.file(), saved);
    }
});
for (const kind of ["draft", "backup", "manual"])
test("an independent row cannot change the stored label on update · " + kind, () => {
    const former = "Power Supply", name = "DC supply";
    const p = kind === "manual" ? signedManual(former) : M.project(former);
    if (kind !== "manual") {
        M.apply(p, { type: "import", data: draft("power-supply") });
        review(p);
    }
    for (const reverse of [false, true]) for (const array of [true, false]) for (const omit of [false, true]) {
        const w = world();
        w.load([manualBackup(p)]);
        w.col.suites[0].name = name;
        w.col = C.expect(w.col, [former]);
        const before = w.file();
        const suites = before.suites.map(({ name }, i) => ({ id: "external-" + i, name }));
        if (omit) suites.shift();
        if (reverse) suites.reverse();
        const value = kind === "draft" ? draft("power-supply") : M.record(p);
        const entries = array ? [value] : { "other.json": value };
        const edited = new Date(Date.parse(w.col.edited) + 1000).toISOString();
        const data = { ...before, suites, entries, edited, summary: "Updated notes" };
        const result = w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        assert.deepEqual(result.problems, []);
        assert.deepEqual(approvedSuites(w), [name]);
        assert.deepEqual(result.without, [former]);
        assert.equal(w.col.summary, data.summary);
        assert.deepEqual(w.file().suites, before.suites);
        const restored = world();
        assert.deepEqual(restored.load([file(w.file(), "saved.json", "collection")]).problems, []);
        assert.deepEqual(approvedSuites(restored), [name]);
    }
});
test("an unrelated packed namesake leaves the loose review available on both routes", () => {
    for (const copy of [true, false]) {
        const w = world();
        w.load([file(draft("psu"))]);
        w.col.suites[0].name = "PSU";
        review(w.project("PSU"));
        const saved = w.file();
        const suites = [{ id: "external", name: "PSU", draft: draft("psu-v2") }];
        const data = { ...saved, suites, entries: [saved.suites[0].project] };
        const opened = files.open(Buffer.from(JSON.stringify(data))).data;
        const dest = copy ? world({ ...C.read(opened), id: "copy" }) : w;
        const input = copy ? C.fill(opened, w.col, w.projects).data : opened;
        const result = dest.load([file(input, "rack.json", "collection")]);
        assert.deepEqual(result.problems, []);
        assert.deepEqual(dest.col.suites.map((s) => s.key).sort(), ["psu", "psu-v2"]);
        const reviewed = dest.col.suites.filter((s) => dest.projects.get(s.project).tests[0].review);
        assert.deepEqual(reviewed.map((s) => s.key), ["psu"]);
    }
});
test("an older loose ancestor cannot block a packed reopening", () => {
    const signed = signedManual("PSU"), revised = structuredClone(signed);
    M.apply(revised, { type: "reopen", id: 1 });
    for (const stored of [true, false]) for (const reverse of [true, false]) {
        const w = world();
        if (stored) w.load([manualBackup(signed)]);
        const id = w.col.suites[0]?.id ?? "s1";
        const suites = [{ id, name: "PSU", project: M.record(revised) }, { id: "s2", name: "Meter" }];
        if (reverse) suites.reverse();
        const data = { ...w.file(), suites, entries: [M.record(signed)] };
        const result = w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        assert.equal(result.problems.length, 1);
        assert.match(result.problems[0].message, /predates/);
        assert.deepEqual(w.project("PSU").events, revised.events);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("a copy follows two manual histories when the labels trade places", () => {
    const supply = signedManual("Power Supply", "2026-01-01T00:00:00.000Z"), meter = signedManual("Meter");
    const w = world();
    w.load([manualCollection("source", { id: "a", name: "Meter", project: M.record(supply) },
        { id: "b", name: "Power Supply", project: M.record(meter) })]);
    const saved = w.file();
    for (const reverse of [false, true]) {
        const suites = saved.suites.map(({ name }, i) => ({ id: "independent-" + i, name }));
        const entries = [M.record(supply), M.record(meter)];
        if (reverse) entries.reverse();
        const opened = files.open(Buffer.from(JSON.stringify({ ...saved, suites, entries }))).data;
        const filled = C.fill(opened, w.col, w.projects);
        const copy = world({ ...C.read(opened), id: "copy" });
        const result = copy.load([file(filled.data, "rack.json", "collection")]);
        assert.deepEqual(result.problems, []);
        assert.deepEqual(result.without, []);
        assert.equal(copy.project("Meter").name, supply.name);
        assert.equal(copy.project("Power Supply").name, meter.name);
        assert.deepEqual(w.file(), saved);
    }
});
test("an ambiguous copy owner cannot give a signed backup to the former name", () => {
    const w = world();
    w.load([file(draft("psu"))]);
    review(w.project("psu"));
    w.col.suites[0].name = "DC supply";
    const saved = w.file();
    const suites = ["PSU", "DC supply", "DC supply"].map((name, index) => ({ name, id: "row-" + index }));
    const data = { ...saved, suites, entries: [saved.suites[0].project] };
    const opened = files.open(Buffer.from(JSON.stringify(data))).data;
    const filled = C.fill(opened, w.col, w.projects);
    const copy = world({ ...C.read(opened), id: "copy" });
    const result = copy.load([file(filled.data, "rack.json", "collection")]);
    assert.deepEqual(approvedSuites(copy), []);
    assert.equal(result.problems.length, 1);
    assert.deepEqual(result.without, suites.map((s) => s.name));
    assert.deepEqual(w.file(), saved);
});
test("a competing copy listing stays visible when its ID is independent", () => {
    const w = world();
    w.load([file(draft("psu"))]);
    review(w.project("psu"));
    w.col.suites[0].name = "PSU rev B";
    const saved = w.file();
    for (const name of ["PSU", "PSU rev B"]) {
        const suites = [{ id: "independent", name }];
        const entries = { [name + ".json"]: draft("psu"), "other.json": draft("psu") };
        const opened = files.open(Buffer.from(JSON.stringify({ ...saved, suites, entries }))).data;
        const filled = C.fill(opened, w.col, w.projects);
        const copy = world({ ...C.read(opened), id: "copy" });
        const result = copy.load([file(filled.data, "rack.json", "collection")]);
        assert.deepEqual(copy.col.suites.map(({ id, name }) => ({ id, name })), suites);
        assert.equal(result.problems.length, 1);
        assert.deepEqual(result.without, name === "PSU" ? [name] : []);
        assert.deepEqual(approvedSuites(copy), name === "PSU" ? [] : [name]);
        assert.deepEqual(w.file(), saved);
    }
});
for (const kind of ["draft", "backup"])
test("a refused packed " + kind + " with an independent ID still carries the matching review", () => {
    const w = world();
    w.load([file(draft("psu"))]);
    review(w.project("psu"));
    w.col.suites[0].name = "PSU";
    const saved = w.file(), project = saved.suites[0].project;
    const packed = kind === "draft" ? { draft: draft("psu") } : { project };
    for (const extra of [draft("psu"), project]) for (const array of [false, true]) {
        const suites = [{ id: "ext", name: "PSU", ...packed }];
        const entries = array ? [extra] : { "Meter.json": extra };
        if (!array) suites.push({ id: "meter", name: "Meter" });
        const opened = files.open(Buffer.from(JSON.stringify({ ...saved, suites, entries }))).data;
        const filled = C.fill(opened, w.col, w.projects);
        assert.deepEqual(filled.carried, ["PSU"]);
        const copy = world({ ...C.read(opened), id: "copy" });
        const result = copy.load([file(filled.data, "rack.json", "collection")]);
        assert.equal(result.problems.length, 1);
        assert.deepEqual(result.without, array ? [] : ["Meter"]);
        assert.deepEqual(approvedSuites(copy), ["PSU"]);
        assert.deepEqual(copy.file().suites[0], { ...saved.suites[0], id: "ext" });
        assert.deepEqual(w.file(), saved);
    }
});
test("an unlisted manual owner keeps its approval when a fork is filed under another suite", () => {
    const signed = signedManual("PSU"), revised = structuredClone(signed);
    M.apply(revised, { type: "reopen", id: 1 });
    for (const label of [null, "DC supply", "PSU"]) for (const reverse of [false, true]) {
        const w = world();
        w.load([manualBackup(signed)]);
        w.col.suites[0].name = "PSU original";
        const saved = w.file();
        const suites = [{ id: "s2", name: "Meter" }];
        if (label) suites.push({ id: "independent", name: label });
        const pair = [["one.json", M.record(revised)], ["Meter.json", M.record(forkManual(signed))]];
        if (reverse) pair.reverse();
        const data = { ...saved, suites, entries: Object.fromEntries(pair) };
        const opened = files.open(Buffer.from(JSON.stringify(data))).data;
        const result = w.load([file(opened, "rack.json", "collection")]);
        assert.deepEqual(approvedSuites(w), ["PSU original"]);
        assert.deepEqual(w.file().suites[0], saved.suites[0]);
        assert.equal(result.problems.length, 2);
        assert.deepEqual(w.load([manualBackup(revised)]).problems, []);
        assert.deepEqual(w.project("PSU original").events, revised.events);
        assert.deepEqual(approvedSuites(w), []);
    }
});
for (const shape of ["packed", "independent", "omitted", "empty"])
test("detect manual conflicts before discarding a filename · " + shape, () => {
    const signed = signedManual("PSU"), revised = structuredClone(signed);
    M.apply(revised, { type: "reopen", id: 1 });
    for (const misfiled of [false, true]) for (const reverse of [false, true]) {
        if (shape === "empty" && misfiled) continue;
        const w = world();
        w.load([manualBackup(signed)]);
        const [local] = w.col.suites;
        local.name = "PSU original";
        const saved = w.file(), name = "DC supply";
        const edited = new Date(Date.parse(w.col.edited) + 1000).toISOString();
        const suites = shape === "empty" ? [] : [{ id: "s2", name: "Meter" }];
        const pair = [[misfiled ? "Meter.json" : "other.json", M.record(misfiled ? signed : forkManual(signed))]];
        if (shape === "packed") suites.unshift({ id: local.id, name, project: M.record(revised) });
        else {
            if (shape === "independent") suites.unshift({ id: "independent", name });
            pair.unshift(["one.json", M.record(revised)]);
        }
        if (reverse) {
            pair.reverse();
            suites.reverse();
        }
        const open = (entries) => files.open(Buffer.from(JSON.stringify({ ...saved, edited, suites, entries }))).data;
        const input = open(Object.fromEntries(pair));
        const result = w.load([file(input, "rack.json", "collection")]);
        assert.deepEqual(approvedSuites(w), ["PSU original"]);
        assert.deepEqual(w.file().suites[0], saved.suites[0]);
        assert.equal(result.problems.length, 2);
        if (shape === "packed") {
            assert.deepEqual(w.col.suites[0].pendingName, { name, edited });
            const retry = w.load([file(open({}), "rack.json", "collection")]);
            assert.deepEqual(retry.problems, []);
            assert.deepEqual(w.project(name).events, revised.events);
            assert.deepEqual(approvedSuites(w), []);
        }
    }
});
for (const shape of ["continuation", "fork", "independent"])
test("a competing branch downloaded under a former label still protects the signed review · " + shape, () => {
    const signed = signedManual("PSU"), revised = structuredClone(signed);
    M.apply(revised, { type: "reopen", id: 1 });
    const fork = shape === "continuation" ? { ...structuredClone(signed), name: "Old PSU" } : forkManual(signed);
    if (shape === "independent") fork.name = "PSU original";
    if (shape === "fork") revised.name = "PSU original";
    if (shape === "continuation") M.apply(fork, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Other branch" });
    for (const copy of [false, true]) for (const reverse of [false, true]) {
        const w = world();
        w.load([manualBackup(signed)]);
        w.col.suites[0].name = "PSU original";
        const saved = w.file(), name = "DC supply";
        const edited = new Date(Date.parse(w.col.edited) + 1000).toISOString();
        const id = shape === "independent" ? "independent-1" : saved.suites[0].id;
        const suites = [{ id, name, project: M.record(revised) }, { id: "meter", name: "Meter" }];
        if (shape !== "independent") suites.push({ id: "old", name: fork.name });
        if (reverse) suites.reverse();
        const open = (entries) => files.open(Buffer.from(JSON.stringify({ ...saved, edited, suites, entries }))).data;
        const opened = open({ "Meter.json": M.record(fork) });
        const target = copy ? world({ ...C.read(opened), id: "copy" }) : w;
        const data = copy ? C.fill(opened, w.col, w.projects).data : opened;
        const result = target.load([file(data, "rack.json", "collection")]);
        assert.deepEqual(approvedSuites(target), ["PSU original"]);
        assert.equal(result.problems.length, 2);
        assert.deepEqual(target.project("PSU original").events, signed.events);
        assert.deepEqual(w.file().suites[0], saved.suites[0]);
        if (!copy) {
            assert.deepEqual(w.col.suites[0].pendingName, { name, edited });
            const retry = w.load([file(open({}), "rack.json", "collection")]);
            assert.deepEqual(retry.problems, []);
            assert.deepEqual(w.project(name).events, revised.events);
            assert.deepEqual(approvedSuites(w), []);
        } else assert.deepEqual(w.file(), saved);
    }
});
for (const route of ["update", "copy", "fresh"])
test("two former download labels cannot conceal a competing manual fork · " + route, () => {
    const signed = signedManual("Power Supply");
    const revised = { ...structuredClone(signed), name: "PSU v1" };
    M.apply(revised, { type: "reopen", id: 1 });
    const fork = { ...forkManual(signed), name: "Old PSU" };
    for (const reverse of [false, true]) for (const short of [false, true]) {
        if (short && route === "fresh") continue; // One shared action alone cannot identify an owner.
        const w = world();
        if (route !== "fresh") {
            w.load([manualBackup(signed)]);
            w.col.suites[0].name = "DC supply";
        }
        const saved = w.file();
        const suites = [{ id: "independent-1", name: "DC supply", project: M.record(revised) },
            { id: "meter", name: "Meter" }, { id: "old", name: fork.name }];
        if (reverse) suites.reverse();
        const other = structuredClone(M.record(fork));
        if (short) other.events[1].at = new Date(Date.parse(other.events[1].at) + 1).toISOString();
        const entries = { "Meter.json": other };
        const opened = files.open(Buffer.from(JSON.stringify({ ...saved, suites, entries }))).data;
        const target = route === "copy" ? world({ ...C.read(opened), id: "copy" }) : w;
        const data = route === "copy" ? C.fill(opened, w.col, w.projects).data : opened;
        const result = target.load([file(data, "rack.json", "collection")]);
        assert.equal(result.problems.length, 2);
        assert.ok(result.problems.every((x) => /Several entries/.test(x.message)));
        assert.deepEqual(approvedSuites(target), route === "fresh" ? [] : ["DC supply"]);
        if (route === "fresh") assert.equal(target.projects.size, 0);
        else assert.deepEqual(target.project("DC supply").events, signed.events);
        if (route === "copy") assert.deepEqual(w.file(), saved);
    }
});
for (const kind of ["manual", "first draft", "fork", "fork with draft"])
test("an empty owner listing cannot hide a packed manual history · " + kind, () => {
    const p = signedManual("Power Supply"), fork = kind.startsWith("fork");
    const revised = fork ? forkManual(p) : structuredClone(p);
    if (kind.includes("draft")) M.apply(revised, { type: "import", data: draft("power-supply") });
    if (!fork) M.apply(revised, { type: "reopen", id: 1 });
    for (const independent of [false, true]) for (const reverse of [false, true])
    for (const copy of fork ? [false, true] : [false]) {
        const w = world();
        w.load([manualBackup(p)]);
        w.col.suites[0].name = "DC supply";
        const saved = w.file(), id = independent ? "ext-1" : saved.suites[0].id;
        const suites = [{ id, name: "DC supply" }, { id: "ext-2", name: p.name, project: M.record(revised) }];
        if (reverse) suites.reverse();
        const opened = files.open(Buffer.from(JSON.stringify({ ...saved, suites }))).data;
        const target = copy ? world({ ...C.read(opened), id: "copy" }) : w;
        const data = copy ? C.fill(opened, w.col, w.projects).data : opened;
        const result = target.load([file(data, "rack.json", "collection")]);
        assert.equal(result.problems.length, fork ? 1 : 0);
        if (fork) assert.match(result.problems[0].message, /different review work|shares review history/);
        assert.equal(target.col.suites.length, 1);
        assert.deepEqual(result.without, []);
        assert.deepEqual(approvedSuites(target), fork ? ["DC supply"] : []);
        assert.deepEqual(target.project("DC supply").events, fork ? p.events : revised.events);
        const restored = world();
        assert.deepEqual(restored.load([file(target.file(), "copy.json", "collection")]).problems, []);
        assert.deepEqual(approvedSuites(restored), fork ? ["DC supply"] : []);
        if (copy) assert.deepEqual(w.file(), saved);
    }
});
for (const kind of ["ancestor", "original", "named", "unread"]) for (const copy of [false, true])
test("a vacated manual listing cannot keep a stale approval · " + kind + (copy ? " copy" : " update"), () => {
    const p = signedManual("Power Supply");
    for (const transition of [false, true]) for (const independent of [false, true]) for (const reverse of [false, true]) {
        const w = world(), revised = structuredClone(p);
        if (transition) M.apply(revised, { type: "import", data: draft("power-supply") });
        M.apply(revised, { type: "reopen", id: 1 });
        w.load([manualBackup(p)]);
        w.col.suites[0].name = "DC supply";
        const saved = w.file(), id = independent ? "ext-1" : saved.suites[0].id;
        const slot = { id, name: "DC supply" }, suites = [slot, { id: "ext-2", name: p.name, project: M.record(revised) }];
        if (reverse) suites.reverse();
        const incoming = { ...saved, suites };
        if (kind === "ancestor") incoming.entries = [{ ...M.record(p), name: slot.name }];
        else if (kind === "original") incoming.entries = [M.record(p)];
        else if (kind === "named") incoming.entries = { "other.json": M.record(p) };
        else slot.source = "missing.json";
        const opened = files.open(Buffer.from(JSON.stringify(incoming))).data;
        const target = copy ? world({ ...C.read(opened), id: "copy" }) : w;
        const data = copy ? C.fill(opened, w.col, w.projects).data : opened;
        const r = target.load([file(data, "rack.json", "collection")]);
        assert.deepEqual(approvedSuites(target), []);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, kind === "unread" ? /source/ : /predates/);
        assert.deepEqual(r.without, copy ? [slot.name] : []);
        assert.deepEqual(target.project(copy ? p.name : slot.name).events, revised.events);
        if (copy) assert.deepEqual(w.file(), saved);
        else assert.deepEqual(target.col.suites.map((s) => s.id), [saved.suites[0].id]);
        const restored = world();
        assert.deepEqual(restored.load([file(target.file(), "copy.json", "collection")]).problems, []);
        assert.deepEqual(approvedSuites(restored), []);
    }
});
for (const damaged of [false, true])
test("a manual backup on another loaded suite cannot rename its owner · damaged " + damaged, () => {
    for (const reverse of [false, true]) {
        const p = signedManual("Power Supply"), w = world();
        w.load([manualBackup(p)]);
        w.col.suites[0].name = "DC supply";
        w.load([file(draft("meter"))]);
        const saved = w.file(), name = "Bench supply";
        const edited = new Date(Date.parse(saved.edited) + 1000).toISOString();
        const revised = structuredClone(p);
        M.apply(revised, { type: "reopen", id: 1 });
        const load = (valid) => {
            const suites = [{ id: saved.suites[0].id, name },
                { id: valid ? "other" : saved.suites[1].id, name: "meter",
                    project: { ...M.record(revised), ...(!valid && damaged && { level: 99 }) } }];
            if (reverse) suites.reverse();
            return w.load([file({ ...saved, edited, suites }, "rack.json", "collection")]);
        };
        const refused = load(false);
        assert.equal(refused.problems.length, 1);
        assert.match(refused.problems[0].message, damaged ? /version 99/ : /project ID/);
        assert.deepEqual(approvedSuites(w), ["DC supply"]);
        assert.deepEqual(w.file().suites, saved.suites);
        assert.deepEqual(w.col.suites[0].pendingName, { name, edited });
        const retry = load(true);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, []);
        assert.deepEqual(w.project(name).events, revised.events);
        assert.deepEqual(w.file().suites[1], saved.suites[1]);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("a separately packed unreadable manual history cannot authorize an owner's rename", () => {
    for (const reverse of [false, true]) for (const copy of [false, true]) {
        const p = signedManual("Power Supply"), w = world();
        w.load([manualBackup(p)]);
        w.col.suites[0].name = "DC supply";
        const saved = w.file(), name = "Bench supply";
        const edited = new Date(Date.parse(saved.edited) + 1000).toISOString();
        const revised = structuredClone(p);
        M.apply(revised, { type: "reopen", id: 1 });
        const read = (project) => {
            const suites = [{ id: saved.suites[0].id, name }, { id: "other", name: p.name, project }];
            if (reverse) suites.reverse();
            return files.open(Buffer.from(JSON.stringify({ ...saved, edited, suites }))).data;
        };
        const opened = read({ ...M.record(revised), level: 99 });
        const target = copy ? world({ ...C.read(opened), id: "copy" }) : w;
        const data = copy ? C.fill(opened, w.col, w.projects).data : opened;
        const result = target.load([file(data, "rack.json", "collection")]);
        assert.equal(result.problems.length, 1);
        assert.match(result.problems[0].message, /needs version 99/);
        assert.deepEqual(approvedSuites(target), ["DC supply"]);
        if (copy) assert.deepEqual(w.file(), saved);
        else {
            assert.deepEqual(result.without, []);
            assert.deepEqual(w.file().suites, saved.suites);
            assert.deepEqual(w.col.suites[0].pendingName, { name, edited });
            const retry = w.load([file(read(M.record(revised)), "rack.json", "collection")]);
            assert.deepEqual(retry.problems, []);
            assert.deepEqual(retry.without, []);
            assert.equal(w.col.suites.length, 1);
            assert.deepEqual(w.project(name).events, revised.events);
            assert.deepEqual(approvedSuites(w), []);
        }
    }
});
for (const copy of [false, true])
test("a better matching stored manual suite outranks a shared start · " + (copy ? "copy" : "update"), () => {
    const signed = signedManual("Power Supply");
    const before = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
    for (const originalIds of [false, true]) for (const reverse of [false, true]) for (const diverged of [false, true]) {
        const w = world();
        const dc = { ...structuredClone(before), name: "DC supply" };
        if (diverged) M.apply(dc, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Separate work" });
        const pair = [["a", dc], ["b", structuredClone(before)]];
        w.col = C.attach(w.col, w.projects, pair);
        w.projects = new Map(pair);
        const saved = w.file();
        const suites = [{ id: originalIds ? saved.suites[0].id : "one", name: dc.name },
            { id: originalIds ? saved.suites[1].id : "two", name: signed.name, project: M.record(signed) }];
        if (reverse) suites.reverse();
        const opened = files.open(Buffer.from(JSON.stringify({ ...saved, suites }))).data;
        const target = copy ? world({ ...C.read(opened), id: "copy" }) : w;
        const data = copy ? C.fill(opened, w.col, w.projects).data : opened;
        const result = target.load([file(data, "rack.json", "collection")]);
        assert.deepEqual(result.problems, []);
        assert.deepEqual(result.without, []);
        assert.deepEqual(approvedSuites(target), [signed.name]);
        assert.deepEqual(target.project(dc.name).events, dc.events);
        assert.deepEqual(target.project(signed.name).events, signed.events);
        const restored = world();
        assert.deepEqual(restored.load([file(target.file(), "copy.json", "collection")]).problems, []);
        assert.deepEqual(approvedSuites(restored), [signed.name]);
        if (copy) assert.deepEqual(w.file(), saved);
    }
});
test("a partial manifest cannot select one of two owners of the same manual history", () => {
    const signed = signedManual("Power Supply");
    for (const reverse of [true, false]) for (const exact of [true, false]) for (const reopen of [true, false]) {
        const w = world();
        const original = reopen ? signed : M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const revised = structuredClone(signed);
        if (reopen) M.apply(revised, { type: "reopen", id: 1 });
        const pair = [["a", original], ["b", structuredClone(original)]];
        w.col = C.attach(w.col, w.projects, pair);
        w.projects = new Map(pair);
        w.col.suites[0].name = "Supply 0";
        w.col.suites[1].name = exact ? signed.name : "Supply 1";
        const saved = w.file(), edited = new Date(Date.parse(saved.edited) + 1000).toISOString();
        const suites = [{ id: saved.suites[0].id, name: "New supply" },
            { id: "other", name: revised.name, project: M.record(revised) }];
        if (reverse) suites.reverse();
        const opened = files.open(Buffer.from(JSON.stringify({ ...saved, edited, suites }))).data;
        const before = approvedSuites(w);
        const result = w.load([file(opened, "rack.json", "collection")]);
        assert.equal(result.problems.length, 1);
        assert.match(result.problems[0].message, /Several|More than one/);
        assert.deepEqual(approvedSuites(w), before);
        assert.deepEqual(w.file().suites, saved.suites);
        assert.deepEqual(w.col.suites[0].pendingName, { name: "New supply", edited });
    }
});
test("two omitted owners cannot both claim a single manual continuation", () => {
    const original = signedManual("Power Supply"), revised = structuredClone(original);
    M.apply(revised, { type: "reopen", id: 1 });
    for (const reverse of [true, false]) for (const copy of [true, false]) {
        const w = world();
        const pair = [["a", original], ["b", structuredClone(original)]];
        w.col = C.attach(w.col, w.projects, pair);
        w.projects = new Map(pair);
        w.col.suites.forEach((s, i) => s.name = "Supply " + i);
        const saved = w.file();
        const suites = saved.suites.map(({ id, name }) => ({ id, name }));
        suites.push({ id: "other", name: revised.name, project: M.record(revised) });
        if (reverse) suites.reverse();
        const opened = files.open(Buffer.from(JSON.stringify({ ...saved, suites }))).data;
        const target = copy ? world({ ...C.read(opened), id: "copy" }) : w;
        const data = copy ? C.fill(opened, w.col, w.projects).data : opened;
        const result = target.load([file(data, "rack.json", "collection")]);
        assert.equal(result.problems.length, 1);
        assert.match(result.problems[0].message, /Several|More than one/);
        assert.deepEqual(approvedSuites(target).sort(), ["Supply 0", "Supply 1"]);
        assert.deepEqual(w.file(), saved);
    }
});
for (const transition of [false, true])
test("copying a manual continuation leaves the previous approval behind · first draft " + transition, () => {
    const w = world(), p = signedManual("Power Supply");
    w.load([manualBackup(p)]);
    w.col.suites[0].name = "DC supply";
    const saved = w.file(), revised = structuredClone(p);
    if (transition) M.apply(revised, { type: "import", data: draft("power-supply") });
    M.apply(revised, { type: "reopen", id: 1 });
    for (const independent of [false, true]) for (const reverse of [false, true]) {
        const id = independent ? "ext-1" : saved.suites[0].id;
        const suites = [{ id, name: "DC supply" }, { id: "ext-2", name: p.name, project: M.record(revised) }];
        if (reverse) suites.reverse();
        const opened = files.open(Buffer.from(JSON.stringify({ ...saved, suites }))).data;
        const filled = C.fill(opened, w.col, w.projects);
        assert.deepEqual(filled.carried, []);
        const copy = world({ ...C.read(opened), id: "copy" });
        const result = copy.load([file(filled.data, "rack.json", "collection")]);
        assert.deepEqual(result.problems, []);
        assert.deepEqual(result.without, ["DC supply"]);
        assert.deepEqual(copy.project(p.name).events, revised.events);
        assert.deepEqual(approvedSuites(copy), []);
        const restored = world();
        const again = restored.load([file(copy.file(), "copy.json", "collection")]);
        assert.deepEqual(again.problems, []);
        assert.deepEqual(again.without, ["DC supply"]);
        assert.deepEqual(approvedSuites(restored), []);
        assert.deepEqual(w.file(), saved);
    }
});
test("carrying a manual review ignores unreadable histories and keeps deliberate copies separate", () => {
    const w = world(), p = signedManual("Power Supply");
    w.load([manualBackup(p)]);
    const saved = w.file(), { id, name } = saved.suites[0];
    const revised = structuredClone(p);
    M.apply(revised, { type: "reopen", id: 1 });
    for (const damaged of [false, true]) {
        const project = M.record(revised);
        if (damaged) project.level = 99;
        else project.name += " (copy)";
        const suites = [{ id, name }, { id: "other", name: damaged ? "Damaged" : project.name, project }];
        const opened = files.open(Buffer.from(JSON.stringify({ ...saved, suites }))).data;
        const filled = C.fill(opened, w.col, w.projects);
        assert.deepEqual(filled.carried, [name]);
        const copy = world({ ...C.read(opened), id: "copy" });
        const result = copy.load([file(filled.data, "rack.json", "collection")]);
        assert.deepEqual(approvedSuites(copy), [name]);
        assert.equal(result.problems.length, damaged ? 1 : 0);
        if (damaged) assert.match(result.problems[0].message, /needs version 99/);
        else assert.deepEqual(copy.project(project.name).events, revised.events);
        assert.deepEqual(w.file(), saved);
    }
});
test("a misplaced loose continuation cannot authorize the earlier packed rename", () => {
    const w = world(), signed = signedManual("PSU"), revised = structuredClone(signed);
    M.apply(revised, { type: "reopen", id: 1 });
    w.load([manualBackup(signed)]);
    const original = w.file(), name = "DC supply";
    const edited = new Date(Date.parse(w.col.edited) + 1000).toISOString();
    const suites = [{ ...original.suites[0], name }, { id: "s2", name: "Meter" }];
    const data = { ...original, suites, edited, entries: { "Meter.json": M.record(revised) } };
    const r = w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
    assert.deepEqual(approvedSuites(w), ["PSU"]);
    assert.deepEqual(w.col.suites[0].pendingName, { name, edited });
    assert.equal(r.problems.length, 2);
});
test("a separate copy keeps the stored manual review when a packed update competes with a loose fork", () => {
    const w = world(), signed = signedManual("PSU"), revised = structuredClone(signed);
    M.apply(revised, { type: "reopen", id: 1 });
    w.load([manualBackup(signed)]);
    w.col.suites[0].name = "PSU original";
    const saved = w.file();
    const suites = [{ id: saved.suites[0].id, name: "DC supply", project: M.record(revised) }];
    const fork = M.record(forkManual(signed));
    for (const entries of [[fork], { "other.json": fork }]) {
        const opened = files.open(Buffer.from(JSON.stringify({ ...saved, suites, entries }))).data;
        const filled = C.fill(opened, w.col, w.projects);
        const copy = world({ ...C.read(opened), id: "copy" });
        const r = copy.load([file(filled.data, "rack.json", "collection")]);
        assert.deepEqual(filled.carried, ["PSU original"]);
        assert.deepEqual(r.without, []);
        assert.equal(r.problems.length, 2);
        assert.deepEqual(approvedSuites(copy), ["PSU original"]);
        assert.deepEqual(copy.file().suites, saved.suites);
        assert.deepEqual(w.file(), saved);
    }
});
test("a misfiled fork in a fresh collection cannot leave the other branch approved", () => {
    const signed = signedManual("PSU");
    for (const reverse of [true, false]) {
        const suites = [{ id: "s1", name: "PSU" }, { id: "s2", name: "Meter" }];
        const pair = [["PSU.json", M.record(signed)], ["Meter.json", M.record(forkManual(signed))]];
        if (reverse) pair.reverse();
        const data = { ...world().file(), suites, entries: Object.fromEntries(pair) };
        const w = world();
        const r = w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        assert.deepEqual(approvedSuites(w), []);
        assert.deepEqual(r.without, ["PSU", "Meter"]);
        assert.equal(r.problems.length, 2);
    }
});
for (const kind of ["fork", "misfiled", "array"]) for (const separate of [false, true])
test("competing manual files cannot displace a signed review · " + kind + (separate ? " copy" : " update"), () => {
    const signed = signedManual("PSU"), revised = structuredClone(signed);
    M.apply(revised, { type: "reopen", id: 1 });
    const other = M.record(kind === "misfiled" ? signed : forkManual(signed));
    for (const reverse of [false, true]) for (const newId of separate ? [false, true] : [false]) {
        const w = world();
        w.load([manualBackup(signed)]);
        const [suite] = w.col.suites;
        suite.name = separate ? "DC supply" : "PSU original";
        const saved = w.file(), name = "DC supply";
        const edited = new Date(Date.parse(w.col.edited) + 1000).toISOString();
        const id = newId ? "independent" : suite.id;
        const suites = [{ id, name }, { id: "s2", name: "Meter" }];
        const pair = [["one.json", M.record(revised)], [kind === "misfiled" ? "Meter.json" : "two.json", other]];
        if (reverse) pair.reverse();
        const open = (entries) => files.open(Buffer.from(JSON.stringify({ ...saved, edited, suites, entries }))).data;
        const opened = open(kind === "array" ? pair.map(([, value]) => value) : Object.fromEntries(pair));
        const filled = separate && C.fill(opened, w.col, w.projects);
        const target = separate ? world({ ...C.read(opened), id: "copy" }) : w;
        const result = target.load([file(separate ? filled.data : opened, "rack.json", "collection")]);
        assert.deepEqual(approvedSuites(target), [suite.name]);
        assert.deepEqual(result.without, ["Meter"]);
        assert.deepEqual(target.file().suites[0], { ...saved.suites[0], id });
        assert.equal(result.problems.length, 2);
        if (separate) {
            assert.deepEqual(filled.carried, [suite.name]);
            assert.deepEqual(w.file(), saved);
        } else {
            assert.deepEqual(w.col.suites[0].pendingName, { name, edited });
            const retry = w.load([file(open([M.record(revised)]), "rack.json", "collection")]);
            assert.deepEqual(retry.problems, []);
            assert.deepEqual(w.project(name).events, revised.events);
            assert.deepEqual(approvedSuites(w), []);
        }
    }
});
for (const reason of ["misfiled", "unreadable", "diverged", "competing"])
test("protect a manual review from a refused rename · " + reason, () => {
    const signed = signedManual("PSU");
    const revised = structuredClone(signed);
    M.apply(revised, { type: "reopen", id: 1 });
    const rejected = reason === "diverged" ? M.record(forkManual(signed)) : M.record(revised);
    if (reason === "unreadable") rejected.level = 99;
    for (const reverse of [false, true]) for (const named of reason === "misfiled" ? [true] : [false, true]) {
        const w = world();
        w.load([manualBackup(signed)]);
        const [local] = w.col.suites;
        local.name = "PSU original";
        const before = w.file().suites[0];
        const name = "DC supply", edited = new Date(Date.parse(w.col.edited) + 1000).toISOString();
        const suites = [{ id: local.id, name }, { id: "s2", name: "Meter" }];
        if (reverse) suites.reverse();
        const load = (entries) => {
            const data = { ...w.file(), edited, suites, entries };
            return w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        };
        const result = load(reason === "competing" ? (named
            ? { "one.json": M.record(signed), "two.json": rejected } : [M.record(signed), rejected])
            : named ? { [reason === "misfiled" ? "Meter.json" : "PSU.json"]: rejected } : [rejected]);
        assert.equal(result.problems.length, reason === "competing" ? 2 : 1);
        assert.match(result.problems[0].message, reason === "misfiled" ? /fits “Meter”/ :
            reason === "competing" ? /Several entries/ : reason === "unreadable" ? /needs version 99/ : /different review work|contain review work/);
        assert.deepEqual(result.changes, []);
        assert.deepEqual(approvedSuites(w), [before.name]);
        assert.deepEqual(w.file().suites[0], before);
        assert.deepEqual(w.col.suites[0].pendingName, { name, edited });
        const reopened = world();
        const saved = { file: "saved.json", ...files.open(Buffer.from(JSON.stringify(w.file()))) };
        assert.deepEqual(reopened.load([saved]).problems, []);
        assert.deepEqual(approvedSuites(reopened), [before.name]);
        // A tab reload restores local metadata, including the pending name.
        w.col = structuredClone(w.col);
        w.projects = structuredClone(w.projects);
        const retry = load([M.record(revised)]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(actions(retry), [name + " updated"]);
        assert.deepEqual(approvedSuites(w), []);
        assert.deepEqual(w.project(name).events, revised.events);
        assert.equal(w.col.suites[0].pendingName, undefined);
    }
});
test("a separate copy preserves its manual review beside a divergent loose backup", () => {
    const signed = signedManual("PSU");
    const w = world();
    w.load([manualBackup(signed)]);
    const [suite] = w.col.suites;
    suite.name = "DC supply";
    const fork = M.record(forkManual(signed));
    const saved = w.file();
    for (const other of [false, true]) for (const entries of [[fork], { "PSU.json": fork }, { "DC supply.json": fork }]) {
        const suites = [{ id: suite.id, name: suite.name }];
        if (other) suites.push({ id: "s2", name: "Meter" });
        const data = { ...saved, suites, entries };
        const opened = files.open(Buffer.from(JSON.stringify(data))).data;
        const filled = C.fill(opened, w.col, w.projects);
        assert.deepEqual(filled.carried, [suite.name]);
        const copy = world({ ...C.read(opened), id: "copy" });
        const result = copy.load([file(filled.data, "rack.json", "collection")]);
        assert.deepEqual(result.without, other ? ["Meter"] : []);
        assert.equal(result.problems.length, 1);
        assert.deepEqual(approvedSuites(copy), [suite.name]);
        assert.deepEqual(copy.file().suites[0], saved.suites[0]);
        const restored = world();
        assert.deepEqual(restored.load([file(copy.file(), "copy.json", "collection")]).problems, []);
        assert.deepEqual(approvedSuites(restored), [suite.name]);
        assert.deepEqual(restored.project(suite.name).events, signed.events);
        assert.deepEqual(w.file(), saved);
    }
});
test("a continuing manual history follows its renamed suite ahead of an empty name match", () => {
    for (const name of ["Meter", "Meter " + "x".repeat(170)]) {
        const signed = signedManual(name);
        const before = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        for (const input of [manualBackup(signed), looseManual(signed)])
            for (const listed of [false, true]) {
                const w = world();
                w.load([manualBackup(before)]);
                w.col.suites[0].name = "Load meter";
                if (listed) w.col = C.expect(w.col, [files.suiteLabel(name)]);
                const result = w.load([structuredClone(input)]);
                assert.deepEqual(result.problems, []);
                assert.deepEqual(actions(result), ["Load meter updated"]);
                assert.deepEqual(approvedSuites(w), ["Load meter"]);
                assert.deepEqual(result.without, listed ? [files.suiteLabel(name)] : []);
                const [change] = result.changes;
                // A foreign collection already prompts for its different
                // label. Only a listed alternative gets the extra warning.
                assert.equal(change.confirmMatch, listed || input.kind === "collection" ? "Load meter" : undefined);
                assert.equal(change.inferredSuite, listed ? files.suiteLabel(name) : undefined);
                assert.deepEqual(actions(w.load([manualBackup(before)])), ["Load meter unchanged"]);
            }
        const ambiguous = world();
        const pair = [["a", before], ["b", structuredClone(before)]];
        ambiguous.col = C.attach(ambiguous.col, ambiguous.projects, pair);
        ambiguous.projects = new Map(pair);
        ambiguous.col.suites.forEach((s, i) => (s.name = "Meter " + i));
        const snapshot = ambiguous.file();
        assert.equal(ambiguous.load([manualBackup(signed)]).problems.length, 1);
        assert.deepEqual(ambiguous.file(), snapshot);
    }
});
test("the first draft on a manual continuation needs confirmation beside an empty namesake", () => {
    for (const key of ["Meter", "meter-draft"]) for (const listed of [false, true])
    for (const withdraw of [false, true]) for (const entry of [false, true]) {
        const signed = signedManual("Meter");
        const before = withdraw ? structuredClone(signed) :
            M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const w = world();
        w.load([manualBackup(before)]);
        w.col.suites[0].name = "Load meter";
        if (listed) w.col = C.expect(w.col, ["Meter"]);
        const saved = w.file();
        M.apply(signed, { type: "import", data: draft(key) });
        if (withdraw) M.apply(signed, { type: "reopen", id: 1 });
        else review(signed, 2);
        const batch = [entry ? looseManual(signed) : manualBackup(signed)];
        const planned = C.plan(w.col, w.projects, batch);
        assert.deepEqual(w.file(), saved);
        assert.deepEqual(planned.problems, []);
        assert.deepEqual(actions(planned), ["Load meter updated"]);
        const [change] = planned.changes;
        assert.equal(change.confirmMatch, listed || entry ? "Load meter" : undefined);
        assert.equal(change.inferredSuite, listed ? "Meter" : undefined);
        const r = w.load(batch);
        assert.deepEqual(r.without, listed ? ["Meter"] : []);
        assert.deepEqual(w.project("Load meter").events, signed.events);
        assert.equal(w.col.suites[0].key, key);
        // A later continuation uses the ID already accepted here.
        if (withdraw) review(signed);
        else M.apply(signed, { type: "reopen", id: 2 });
        const later = w.load([manualBackup(signed)]);
        assert.deepEqual(actions(later), ["Load meter updated"]);
        assert.equal(later.changes[0].confirmMatch, undefined);
        assert.equal(later.changes[0].inferredSuite, undefined);
    }
});
test("a bound manual backup checks another board changing its name in the same batch", () => {
    for (const [from, to] of [["Load", "Meter"], ["Meter", "Load"]])
    for (const filled of ["existing", "incoming", "empty"]) for (const reverse of [true, false]) {
        const w = world(), p = signedManual("Meter");
        M.apply(p, { type: "import", data: draft("psu") });
        w.load([manualBackup(p)]);
        w.col.suites[0].name = "Legacy";
        w.col = C.expect(w.col, [from]);
        if (filled === "existing") w.load([file(draft("load"))], 1);
        const saved = w.file(), rack = w.file();
        rack.edited = new Date(Date.parse(rack.edited) + 500).toISOString();
        rack.suites = [{ ...rack.suites[1], name: to }];
        if (filled === "incoming") rack.suites[0].draft = draft("load");
        M.apply(p, { type: "reopen", id: 1 });
        const batch = [manualBackup(p), file(rack, "rack.json", "collection")];
        const r = C.plan(w.col, w.projects, reverse ? batch.reverse() : batch);
        assert.deepEqual(r.problems, []);
        const c = r.changes.find((x) => x.name === "Legacy");
        const prompt = filled !== "empty" || to === "Meter";
        assert.deepEqual([c.confirmMatch, c.inferredSuite, c.reopened],
            [prompt ? "Legacy" : undefined, prompt ? "Meter" : undefined, 1]);
        assert.deepEqual(w.file(), saved);
    }
});
test("a separate copy checks an embedded withdrawal after another suite takes the backup name", () => {
    for (const source of ["dictionary", "array", "inline"]) for (const peer of ["new", "carried", "empty"]) {
        const w = signedRack();
        review(w.project("Meter"));
        const saved = w.file(), rack = w.file();
        rack.edited = new Date(Date.parse(rack.edited) + 500).toISOString();
        rack.suites = [{ id: rack.suites[0].id, name: "Load legacy" },
            { id: peer === "carried" ? rack.suites[1].id : "new", name: "Load" }];
        if (peer === "new") rack.suites[1].draft = draft("new-load");
        const withdrawn = { ...meterDownload(w).data, name: "Load" };
        if (source === "inline") rack.suites[0].project = withdrawn;
        else rack.entries = source === "array" ? [withdrawn] : { "Load.project.json": withdrawn };
        const opened = files.open(Buffer.from(JSON.stringify(rack)), M.readable).data;
        const filled = C.fill(opened, w.col, w.projects);
        const copy = world({ ...C.read(opened), id: "copy" });
        const r = copy.load([file(filled.data, "rack.json", "collection")]);
        assert.deepEqual(r.problems, []);
        const change = r.changes.find((c) => c.name === "Load legacy");
        assert.deepEqual([change.confirmMatch, change.inferredSuite], ["Load legacy", "Load"], source + peer);
        assert.deepEqual(approvedSuites(copy), peer === "carried" ? ["Load"] : []);
        assert.deepEqual(w.file(), saved);
    }
});
test("a later draft in a separate copy warns about a reused name without choosing the destination", () => {
    for (const carried of [false, true]) for (const id of ["old", "new"]) {
        const w = world();
        w.load([file(draft("load-v2")), file(draft("meter"))]);
        w.col.suites[0].name = "Load";
        review(w.project("Load"));
        review(w.project("meter"));
        const before = w.file(), rack = w.file(), p = M.project("Load");
        M.apply(p, { type: "import", data: draft("load-v1") });
        M.apply(p, { type: "import", data: draft("load-v2") });
        review(p);
        M.apply(p, { type: "reopen", id: 1 });
        if (id === "new") rack.suites[0].id = "new-suite";
        rack.suites[0].name = "Load legacy";
        rack.suites[0].project = M.record(p);
        rack.suites[1].name = "Load";
        if (carried) delete rack.suites[1].project;
        const data = files.open(Buffer.from(JSON.stringify(rack)), M.readable).data;
        const copy = world({ ...C.read(data), id: "copy" });
        const result = copy.load([file(C.fill(data, w.col, w.projects).data, "rack.json", "collection")]);
        assert.deepEqual(result.problems, []);
        const change = result.changes.find((c) => c.name === "Load legacy");
        assert.deepEqual([change.confirmMatch, change.inferredSuite], ["Load legacy", "Load"]);
        assert.equal(copy.col.suites[change.suite].id, rack.suites[0].id);
        assert.equal(copy.col.suites[change.suite].key, "load-v1");
        assert.deepEqual(approvedSuites(copy), ["Load"]);
        assert.deepEqual(w.file(), before);
    }
});
test("a separate copy checks a manual continuation against the empty suite beside it", () => {
    for (const inline of [false, true]) for (const renumber of [false, true])
    for (const mode of ["sign", "withdraw", "unchanged", "bound"]) for (const draftId of [null, "meter-draft"]) {
        if (!draftId && mode === "bound") continue;
        const incoming = signedManual("Meter");
        if (mode === "bound") M.apply(incoming, { type: "import", data: draft(draftId) });
        const before = mode === "sign" ? M.replay({ ...M.record(incoming), events: incoming.events.slice(0, -1) }) :
            structuredClone(incoming);
        if (draftId && mode !== "bound" && mode !== "unchanged")
            M.apply(incoming, { type: "import", data: draft(draftId) });
        if (mode === "withdraw" || mode === "bound") M.apply(incoming, { type: "reopen", id: 1 });
        const w = world();
        w.load([manualBackup(before)]);
        w.col.suites[0].name = "Load meter";
        w.col = C.expect(w.col, ["Meter"]);
        const saved = w.file();
        const body = { ...saved, suites: saved.suites.map(({ id, name }, i) => ({ id: renumber ? "row" + i : id, name })) };
        if (inline) body.suites[0].project = M.record(incoming);
        else body.entries = [M.record(incoming)];
        const data = files.open(Buffer.from(JSON.stringify(body)), M.readable).data;
        const copy = world({ ...C.read(data), id: "other", name: "Audit (copy)" });
        const r = copy.load([file(C.fill(data, w.col, w.projects).data, "audit.json", "collection")]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(actions(r), ["Load meter new"]);
        const confirm = mode === "sign" || mode === "withdraw";
        assert.equal(r.changes[0].confirmMatch, confirm ? "Load meter" : undefined);
        assert.equal(r.changes[0].inferredSuite, confirm ? "Meter" : undefined);
        assert.deepEqual(r.without, ["Meter"]);
        assert.deepEqual(copy.project("Load meter").events, incoming.events);
        assert.deepEqual(w.file(), saved);
    }
});
test("manual withdrawals show the final destination when a peer takes the original name", () => {
    for (const firstDraft of [true, false]) for (const filled of [true, false])
    for (const kind of ["inline", "array", "dictionary"]) for (const separate of [true, false]) {
        const w = world(), p = signedManual("Load");
        w.load([manualBackup(p)]);
        w.col = C.expect(w.col, ["Meter"]);
        if (filled) {
            w.load([file(draft("meter"))], 1);
            review(w.project("Meter"));
        }
        const before = w.file(), rack = w.file();
        rack.edited = new Date(Date.parse(rack.edited) + 500).toISOString();
        rack.suites = rack.suites.map(({ id }, i) => ({ id, name: i ? "Load" : "Load legacy" }));
        if (firstDraft) M.apply(p, { type: "import", data: draft("load-id") });
        M.apply(p, { type: "reopen", id: 1 });
        if (kind === "inline") rack.suites[0].project = M.record(p);
        else rack.entries = kind === "array" ? [M.record(p)] : { "Load.project.json": M.record(p) };
        const data = files.open(Buffer.from(JSON.stringify(rack)), M.readable).data;
        const base = separate ? world({ ...C.read(data), id: "copy" }) : w;
        const input = separate ? C.fill(data, w.col, w.projects).data : data;
        const plan = C.plan(base.col, base.projects, [file(input, "rack.json", "collection")]);
        assert.deepEqual(plan.problems, []);
        const c = plan.changes.find((change) => change.name === "Load legacy");
        assert.deepEqual([c.confirmMatch, c.inferredSuite], ["Load legacy", "Load"]);
        assert.equal(plan.next.suites[c.suite].id, rack.suites[0].id);
        assert.deepEqual(w.file(), before);
    }
});
test("a manual fork in a copy checks the new name of a populated peer", () => {
    for (const complete of [false, true]) for (const first of [false, true]) {
        const w = world(), p = signedManual("Load");
        w.load([manualBackup(p), file(draft("meter"))]);
        review(w.project("meter"));
        const rack = w.file();
        M.apply(w.project("Load"), { type: "evidence", kind: "Finding", id: 1, actor: "Kim", text: "Local" });
        const saved = w.file();
        if (first) M.apply(p, { type: "import", data: draft("load-id") });
        M.apply(p, { type: "reopen", id: 1 });
        rack.suites[0].name = "Load legacy";
        rack.suites[0].project = M.record(p);
        rack.suites[1].name = "Load";
        if (!complete) delete rack.suites[1].project;
        const data = files.open(Buffer.from(JSON.stringify(rack)), M.readable).data;
        const copy = world({ ...C.read(data), id: "copy" });
        const r = copy.load([file(C.fill(data, w.col, w.projects).data, "rack.json", "collection")]);
        assert.deepEqual(r.problems, []);
        const c = r.changes.find((change) => change.name === "Load legacy");
        assert.deepEqual([c.confirmMatch, c.inferredSuite], ["Load legacy", "Load"]);
        assert.deepEqual(copy.project("Load legacy").events, p.events);
        assert.deepEqual(approvedSuites(copy), ["Load"]);
        assert.deepEqual(w.file(), saved);
    }
});
test("a first draft checks a packed blank by its final name on update and complete copy", () => {
    for (const separate of [false, true]) for (const fork of [false, true])
    for (const original of ["Other", "Meter"]) for (const reverse of [true, false]) {
        if (fork && !separate) continue;
        const w = world(), p = signedManual("Load meter");
        w.load([manualBackup(p)]);
        w.col = C.expect(w.col, [original]);
        w.col.suites[1].project = "peer";
        w.projects.set("peer", M.project(original));
        const rack = w.file();
        if (fork) M.apply(w.project("Load meter"), { type: "evidence", kind: "Finding", id: 1, actor: "Kim", text: "Local" });
        const saved = w.file();
        M.apply(p, { type: "import", data: draft("meter") });
        review(p, 2);
        rack.edited = new Date(Date.parse(rack.edited) + 500).toISOString();
        rack.suites[0].project = M.record(p);
        rack.suites[1].name = "Meter";
        if (reverse) rack.suites.reverse();
        const data = files.open(Buffer.from(JSON.stringify(rack)), M.readable).data;
        assert.equal(C.needsFill(data), false);
        const base = separate ? world({ ...C.read(data), id: "copy" }) : w;
        const input = separate ? C.fill(data, w.col, w.projects).data : data;
        const plan = C.plan(base.col, base.projects, [file(input, "rack.json", "collection")]);
        assert.deepEqual(plan.problems, []);
        const c = plan.changes.find((change) => change.name === "Load meter");
        assert.deepEqual([c.confirmMatch, c.draftSuite], ["Load meter", "Meter"]);
        assert.equal(plan.next.suites[c.suite].key, "meter");
        assert.deepEqual(w.file(), saved);
    }
});
test("a packed blank that still matches after a rename shows the final spelling", () => {
    for (const [from, to] of [["Power-Supply", "Power Supply"], ["Power Supply", "power-supply"],
        ["Power-Supply", "Other"]]) for (const reverse of [true, false]) for (const first of [false, true]) {
        const w = world(), p = signedManual("Power Supply");
        w.load([manualBackup(p)]);
        w.col.suites[0].name = "Load meter";
        w.col = C.expect(w.col, [from]);
        w.col.suites[1].project = "peer";
        w.projects.set("peer", M.project(from));
        const saved = w.file(), rack = w.file();
        if (first) M.apply(p, { type: "import", data: draft("power-supply") });
        M.apply(p, { type: "reopen", id: 1 });
        rack.edited = new Date(Date.parse(rack.edited) + 500).toISOString();
        rack.suites[0].project = M.record(p);
        rack.suites[1].name = to;
        if (reverse) rack.suites.reverse();
        const data = files.open(Buffer.from(JSON.stringify(rack)), M.readable).data;
        const plan = C.plan(w.col, w.projects, [file(data, "rack.json", "collection")]);
        assert.deepEqual(plan.problems, []);
        const c = plan.changes.find((change) => change.name === "Load meter");
        assert.deepEqual([c.confirmMatch, c.inferredSuite, c.reopened], ["Load meter", to === "Other" ? from : to, 1]);
        assert.equal(c.draftSuite, undefined);
        assert.equal(plan.next.suites[1].name, to);
        assert.deepEqual(w.file(), saved);
    }
});
test("a packed blank still counts as an empty alternative for a manual continuation", () => {
    for (const inline of [false, true]) for (const reverse of [false, true])
    for (const byId of [false, true]) for (const occupied of [false, "manual", "draft"]) {
        const w = world();
        const p = signedManual(byId ? "Load meter" : "Meter");
        w.load([manualBackup(p)]);
        w.col.suites[0].name = "Load meter";
        w.col = C.expect(w.col, ["Meter"]);
        const other = M.project("Meter");
        if (occupied === "manual") M.apply(other, { type: "add", names: ["Peer"], group: "Bench" });
        if (occupied === "draft") {
            M.apply(other, { type: "import", data: draft("meter-other") });
            w.col.suites[1].key = "meter-other";
        }
        w.projects.set("peer", other);
        w.col.suites[1].project = "peer";
        const saved = w.file();
        if (byId) {
            M.apply(p, { type: "import", data: draft("meter") });
            review(p, 2);
        } else M.apply(p, { type: "reopen", id: 1 });
        const body = { ...saved, suites: saved.suites.map(({ id, name }) => ({ id, name })) };
        if (inline) body.suites[0].project = M.record(p);
        else body.entries = [M.record(p)];
        if (reverse) body.suites.reverse();
        const data = files.open(Buffer.from(JSON.stringify(body)), M.readable).data;
        const copy = world({ ...C.read(data), id: "other", name: "Audit (copy)" });
        const r = copy.load([file(C.fill(data, w.col, w.projects).data, "audit.json", "collection")]);
        assert.deepEqual(r.problems, []);
        const change = r.changes.find((c) => c.name === "Load meter");
        assert.equal(change.confirmMatch, occupied && byId ? undefined : "Load meter");
        assert.equal(change.inferredSuite, !byId ? "Meter" : undefined);
        assert.equal(change.draftSuite, !occupied && byId ? "Meter" : undefined);
        assert.deepEqual(copy.project("Load meter").events, p.events);
        assert.deepEqual(copy.project("Meter").events, other.events);
        assert.deepEqual(w.file(), saved);
    }
});
test("a copy checks the final loose continuation after replacing an embedded ancestor", () => {
    for (const byId of [false, true]) for (const needsDraft of [false, true])
    for (const mode of ["sign", "withdraw", "unchanged"]) {
        const w = world();
        const p = signedManual(byId ? "Load meter" : "Meter");
        w.load([manualBackup(p)]);
        w.col.suites[0].name = "Load meter";
        const alternative = byId ? "Power Supply" : "Meter";
        w.col = C.expect(w.col, [alternative]);
        const saved = w.file();
        const body = w.file();
        if (needsDraft) body.suites[1].needsDraft = true;
        if (mode !== "unchanged") M.apply(p, { type: "import", data: draft("power-supply") });
        if (mode === "sign") review(p, 2);
        if (mode === "withdraw") M.apply(p, { type: "reopen", id: 1 });
        body.entries = [M.record(p)];
        const data = files.open(Buffer.from(JSON.stringify(body)), M.readable).data;
        const copy = world({ ...C.read(data), id: "other", name: "Audit (copy)" });
        const r = copy.load([file(C.fill(data, w.col, w.projects).data, "audit.json", "collection")]);
        assert.deepEqual(actions(r), ["Load meter new"]);
        const confirm = mode !== "unchanged";
        const [change] = r.changes;
        assert.equal(change.confirmMatch, confirm ? "Load meter" : undefined);
        assert.equal(change.inferredSuite, confirm && !byId ? alternative : undefined);
        assert.equal(change.draftSuite, confirm && byId ? alternative : undefined);
        assert.deepEqual(copy.project("Load meter").events, p.events);
        assert.deepEqual(r.without, [alternative]);
        assert.deepEqual(w.file(), saved);
    }
});
test("exact names on populated rows do not hide empty alternatives to a manual continuation", () => {
    for (const peer of [false, true]) for (const reverse of [false, true])
    for (const key of [null, "Power-Supply", "meter-draft"]) for (const copy of [false, true]) {
        const w = world(), p = signedManual("Power Supply");
        w.load([manualBackup(p)]);
        const row = w.col.suites[0];
        C.renameSuite(row, "DC supply", w.projects.get(row.project));
        w.col = C.expect(w.col, ["power-supply"]);
        if (peer) {
            w.load([file(draft("other-psu"))]);
            C.renameSuite(w.col.suites[2], "Power Supply");
        } else C.renameSuite(w.col.suites[0], "Power Supply", w.projects.get(row.project));
        if (reverse) w.col.suites.reverse();
        const saved = w.file();
        if (key) M.apply(p, { type: "import", data: draft(key) });
        M.apply(p, { type: "reopen", id: 1 });
        const body = { ...saved, suites: saved.suites.map((s) =>
            s.id === row.id ? { ...s, project: M.record(p) } : s) };
        const data = files.open(Buffer.from(JSON.stringify(body)), M.readable).data;
        const r = copy ? world({ ...C.read(data), id: "copy" }).load([
            file(C.fill(data, w.col, w.projects).data, "copy.json", "collection"),
        ]) : C.plan(w.col, w.projects, [manualBackup(p)]);
        assert.deepEqual(r.problems, []);
        const change = r.changes.find((c) => c.project?.name === p.name);
        assert.equal(change.confirmMatch, peer ? "DC supply" : "Power Supply");
        assert.equal(change.inferredSuite, "power-supply");
        assert.deepEqual(w.file(), saved);
    }
});
test("canonical names identify one expected suite and its differently encoded filename", () => {
    for (const name of ["Mètre A", "Me\u0300tre A"]) {
        const other = name === "Mètre A" ? "Me\u0300tre A" : "Mètre A";
        const skipped = [];
        const w = world(C.expect(C.create("Rack"), [name, other], skipped));
        assert.deepEqual(skipped, [[other, name]]);
        for (const input of [
            file(draft("rack-a"), other + ".review.json"),
            { ...files.open(Buffer.from(JSON.stringify({ ...w.file(), drafts: { [other + ".review.json"]: draft("rack-a") } }))),
                file: "rack.json" },
        ]) {
            const plan = C.plan(w.col, w.projects, [input]);
            assert.deepEqual(plan.problems, []);
            assert.equal(plan.next.suites.length, 1);
            assert.equal(plan.next.suites[0].name, name);
            assert.equal(plan.changes[0].confirmMatch, name);
        }
    }
});
test("canonical spellings of a manual review need the same placement check in either order", () => {
    for (const reverse of [false, true]) for (const key of [null, "core"])
    for (const name of ["Mètre A", "Me\u0300tre A"]) {
        const other = name === "Mètre A" ? "Me\u0300tre A" : "Mètre A";
        const p = signedManual(name), w = world();
        w.load([manualBackup(p)]);
        w.col = C.expect(w.col, ["Spare"]);
        C.renameSuite(w.col.suites[1], other);
        const id = w.col.suites[1].id;
        if (reverse) w.col.suites.reverse();
        const saved = w.file();
        if (key) M.apply(p, { type: "import", data: draft(key) });
        M.apply(p, { type: "reopen", id: 1 });
        const r = C.plan(w.col, w.projects, [manualBackup(p)]);
        assert.deepEqual(r.problems, []);
        assert.equal(r.changes[0].suite, reverse ? 1 : 0);
        assert.equal(r.changes[0].confirmMatch, name);
        assert.deepEqual(r.changes[0].sameNameIds, [id]);
        assert.deepEqual(w.file(), saved);
    }
});
test("duplicate row labels include spacing and Unicode variants that look alike", () => {
    const suites = [{ id: "a", name: "Mètre A" }, { id: "b", name: "Me\u0300tre  A" },
        { id: "c", name: "Mètre\tA" }, { id: "d", name: "Mètre B" }];
    assert.deepEqual(C.sameNameIds(suites, suites[0]), ["b", "c"]);
    assert.equal(C.sameNameIds(suites, suites[3]), undefined);
});
test("confirmation identifies the destination when both same-name suites share a setup", () => {
    for (const target of [0, 1]) for (const reverse of [false, true]) for (const withdraw of [false, true]) {
        const incoming = signedManual("Template");
        const base = withdraw ? structuredClone(incoming) :
            M.replay({ ...M.record(incoming), events: incoming.events.slice(0, -1) });
        const w = world();
        const pair = [["a", base], ["b", structuredClone(base)]];
        w.col = C.attach(w.col, w.projects, pair);
        w.projects = new Map(pair);
        for (const s of w.col.suites) C.renameSuite(s, "Meter", w.projects.get(s.project));
        M.apply(incoming, { type: "import", data: draft("core") });
        if (withdraw) M.apply(incoming, { type: "reopen", id: 1 });
        else review(incoming, 2, "Lee");
        const ids = w.col.suites.map((s) => s.id);
        if (reverse) w.col.suites.reverse();
        const peer = { ...w.file(), id: "peer", suites: [{ id: ids[target], name: "Meter", project: M.record(incoming) }] };
        const result = w.load([file(peer, "peer.json", "collection")]);
        assert.deepEqual(result.problems, []);
        const [change] = result.changes;
        assert.equal(change.confirmMatch, "Meter");
        assert.equal(change.suite, reverse ? 1 - target : target);
        assert.deepEqual(change.sameNameIds, [ids[1 - target]]);
        assert.deepEqual(w.projects.get(pair[target][0]).events, incoming.events);
        assert.deepEqual(w.projects.get(pair[1 - target][0]).events, base.events);
    }
});
test("identical suite names require an explicit choice for the first manual draft", () => {
    for (const key of ["Meter", "meter-draft"]) for (const withdraw of [false, true])
    for (const target of [0, 1]) for (const reverse of [false, true]) {
        const p = signedManual("Meter");
        const w = world();
        w.load([manualBackup(p)]);
        w.col = C.expect(w.col, ["Spare"]);
        C.renameSuite(w.col.suites[1], "Meter");
        if (reverse) w.col.suites.reverse();
        const saved = w.file();
        M.apply(p, { type: "import", data: draft(key) });
        if (withdraw) M.apply(p, { type: "reopen", id: 1 });
        else review(p, 2);
        const r = C.plan(w.col, w.projects, [manualBackup(p)]);
        assert.deepEqual(r.problems, []);
        assert.equal(r.changes[0].confirmMatch, "Meter");
        assert.equal(r.changes[0].suite, reverse ? 1 : 0);
        assert.deepEqual(r.changes[0].sameNameIds, [w.col.suites[reverse ? 0 : 1].id]);
        assert.deepEqual(w.file(), saved);
        const chosen = w.load([manualBackup(p)], target);
        assert.deepEqual(chosen.problems, []);
        assert.equal(chosen.changes[0].suite, target);
        assert.equal(w.col.suites[target].key, key);
        assert.deepEqual(w.projects.get(w.col.suites[target].project).events, p.events);
        assert.equal(w.col.suites[1 - target].key, null);
    }
});
test("a sibling draft in the same batch cannot hide a competing manual name by arriving first", () => {
    for (const reverse of [false, true]) for (const firstDraft of [false, true]) {
        const p = signedManual("Meter");
        const w = world();
        w.load([manualBackup(p)]);
        w.col.suites[0].name = "Load meter";
        w.col = C.expect(w.col, ["Meter"]);
        if (firstDraft) M.apply(p, { type: "import", data: draft("power-supply") });
        M.apply(p, { type: "reopen", id: 1 });
        const pair = [manualBackup(p), file(draft("Meter"), "Meter.json")];
        if (reverse) pair.reverse();
        const r = w.load(pair);
        assert.deepEqual(r.problems, []);
        const change = r.changes.find((c) => c.name === "Load meter");
        assert.equal(change.confirmMatch, "Load meter");
        assert.equal(change.inferredSuite, "Meter");
        assert.deepEqual(w.project("Load meter").events, p.events);
        assert.equal(w.col.suites[1].key, "Meter");
    }
});
test("a copy trusts only draft IDs already accepted for the final manual backup", () => {
    for (const accepted of ["meter-other", "power-supply"]) for (const incoming of ["sign", "withdraw", "manual"]) {
        const w = world();
        const manual = incoming === "manual";
        const p = signedManual(manual ? "Meter" : "Load meter");
        w.load([manualBackup(p)]);
        w.col.suites[0].name = "Load meter";
        const alternative = manual ? "Meter" : "Power Supply";
        w.col = C.expect(w.col, [alternative]);
        const body = w.file();
        if (manual) body.suites[1].needsDraft = true;
        M.apply(w.project("Load meter"), { type: "import", data: draft(accepted) });
        w.col.suites[0].key = accepted;
        const saved = w.file();
        if (!manual) M.apply(p, { type: "import", data: draft("power-supply") });
        if (incoming === "sign") review(p, 2);
        else M.apply(p, { type: "reopen", id: 1 });
        body.entries = [M.record(p)];
        const data = files.open(Buffer.from(JSON.stringify(body)), M.readable).data;
        const copy = world({ ...C.read(data), id: "other", name: "Audit (copy)" });
        const r = copy.load([file(C.fill(data, w.col, w.projects).data, "audit.json", "collection")]);
        assert.deepEqual(actions(r), ["Load meter new"]);
        const [change] = r.changes;
        const confirm = manual || accepted !== "power-supply";
        assert.equal(change.confirmMatch, confirm ? "Load meter" : undefined);
        assert.equal(change.inferredSuite, manual ? alternative : undefined);
        assert.equal(change.draftSuite, !manual && confirm ? alternative : undefined);
        assert.deepEqual(copy.project("Load meter").events, p.events);
        assert.deepEqual(r.without, [alternative]);
        assert.deepEqual(w.file(), saved);
    }
});
test("diverging manual histories in a partial copy disclose competing empty suites", () => {
    for (const inline of [true, false]) for (const manual of [false, true])
    for (const accepted of ["meter-other", "power-supply", null]) {
        // An unkeyed loose fork with no separate ownership is refused.
        if (!inline && (manual || !accepted)) continue;
        const w = world();
        const p = signedManual(manual ? "Meter" : "Load meter");
        w.load([manualBackup(p)]);
        w.col.suites[0].name = "Load meter";
        const alternative = manual ? "Meter" : "Power Supply";
        w.col = C.expect(w.col, [alternative]);
        const body = w.file();
        const here = w.project("Load meter");
        if (accepted) M.apply(here, { type: "import", data: draft(accepted) });
        else M.apply(here, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Local" });
        w.col.suites[0].key = accepted;
        const saved = w.file();
        if (manual) M.apply(p, { type: "reopen", id: 1 });
        else {
            M.apply(p, { type: "import", data: draft("power-supply") });
            review(p, 2);
        }
        if (inline) body.suites[0].project = M.record(p);
        else {
            delete body.suites[0].project;
            body.entries = [M.record(p)];
        }
        const data = files.open(Buffer.from(JSON.stringify(body)), M.readable).data;
        const copy = world({ ...C.read(data), id: "other", name: "Audit (copy)" });
        const r = copy.load([file(C.fill(data, w.col, w.projects).data, "audit.json", "collection")]);
        assert.deepEqual(r.problems, []);
        const [change] = r.changes;
        const confirm = manual || accepted !== "power-supply";
        assert.equal(change.confirmMatch, confirm ? "Load meter" : undefined);
        assert.equal(change.inferredSuite, manual ? alternative : undefined);
        assert.equal(change.draftSuite, !manual && confirm ? alternative : undefined);
        assert.deepEqual(copy.project("Load meter").events, p.events);
        assert.deepEqual(r.without, [alternative]);
        assert.deepEqual(w.file(), saved);
    }
});
test("a fresh import checks the first draft of a loose continuation against the other listings", () => {
    for (const listed of [false, true]) for (const reverse of [false, true]) for (const withdraw of [false, true]) {
        const p = signedManual("Load meter");
        const w = world();
        w.load([manualBackup(p)]);
        w.col = C.expect(w.col, ["Power Supply"]);
        const older = w.file();
        M.apply(p, { type: "import", data: draft("power-supply") });
        if (withdraw) M.apply(p, { type: "reopen", id: 1 });
        else review(p, 2);
        const fresh = world();
        if (listed) fresh.col = C.expect(fresh.col, ["Load meter", "Power Supply"]);
        const pair = [file(older, "earlier.json", "collection"), manualBackup(p)];
        if (reverse) pair.reverse();
        const r = fresh.load(pair);
        assert.deepEqual(actions(r), ["Load meter new"]);
        assert.equal(r.changes[0].confirmMatch, "Load meter");
        assert.equal(r.changes[0].draftSuite, "Power Supply");
        assert.deepEqual(fresh.project("Load meter").events, p.events);
        assert.deepEqual(r.without, ["Power Supply"]);
    }
});
test("a first draft ID can match a different empty suite from the manual project name", () => {
    for (const name of ["Load meter", "Bench"]) {
        const p = signedManual(name);
        const w = world();
        w.load([manualBackup(p)]);
        w.col.suites[0].name = "Load meter";
        w.col = C.expect(w.col, ["Bench", "Power supply"]);
        M.apply(p, { type: "import", data: draft("power-supply") });
        const [change] = w.load([manualBackup(p)]).changes;
        assert.equal(change.confirmMatch, "Load meter");
        assert.equal(change.inferredSuite, name === "Bench" ? "Bench" : undefined);
        assert.equal(change.draftSuite, "Power supply");
        M.apply(p, { type: "reopen", id: 1 });
        const [later] = w.load([manualBackup(p)]).changes;
        assert.equal(later.confirmMatch, undefined);
        assert.equal(later.draftSuite, undefined);
    }
});
test("manual continuations disclose the listed spelling without conflating ratings or polarity", () => {
    for (const [name, alternative, matches] of [
        ["Meter", "meter", true], ["Power Supply", "power-supply", true], ["Power Supply", "Power [Supply]", true],
        ["Mètre A", "Me\u0300tre-A", true],
        ["+5 V", "5 V", false], ["1 mV", "1 MV", false], ["CH 1 2", "CH 12", false],
    ]) for (const firstDraft of [false, true]) for (const withdraw of [false, true]) {
        const project = signedManual(name);
        const before = withdraw ? structuredClone(project) :
            M.replay({ ...M.record(project), events: project.events.slice(0, -1) });
        const w = world();
        w.load([manualBackup(before)]);
        w.col.suites[0].name = "Load meter";
        w.col = C.expect(w.col, [alternative]);
        if (firstDraft) M.apply(project, { type: "import", data: draft("meter-draft") });
        if (withdraw) M.apply(project, { type: "reopen", id: 1 });
        else if (firstDraft) review(project, 2);
        const r = w.load([manualBackup(project)]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(actions(r), ["Load meter updated"]);
        assert.equal(r.changes[0].confirmMatch, matches ? "Load meter" : undefined, name);
        assert.equal(r.changes[0].inferredSuite, matches ? alternative : undefined, name);
        assert.deepEqual(r.without, [alternative]);
    }
});
test("an older collection cannot hide a manual continuation's empty namesake", () => {
    for (const shape of ["download", "entries", "inline"]) for (const reverse of [false, true])
    for (const firstDraft of [false, true]) for (const withdraw of [false, true]) {
        const newer = signedManual("Meter");
        const before = withdraw ? structuredClone(newer) :
            M.replay({ ...M.record(newer), events: newer.events.slice(0, -1) });
        const w = world();
        w.load([manualBackup(before)]);
        const old = w.file();
        old.edited = "2024-01-01T00:00:00.000Z";
        w.col.suites[0].name = "Load meter";
        w.col = C.expect(w.col, ["Meter"]);
        const saved = w.file();
        if (firstDraft) M.apply(newer, { type: "import", data: draft("meter-draft") });
        if (withdraw) M.apply(newer, { type: "reopen", id: 1 });
        else if (firstDraft) review(newer, 2);
        if (shape === "inline") old.suites[0].project = M.record(newer);
        const batch = [{ ...files.open(Buffer.from(JSON.stringify(old)), M.readable), file: "original.json" }];
        if (shape !== "inline") batch.push(shape === "download" ? manualBackup(newer) : looseManual(newer));
        if (reverse) batch.reverse();
        const planned = C.plan(w.col, w.projects, batch);
        assert.deepEqual(w.file(), saved);
        assert.deepEqual(actions(planned), ["Load meter updated"]);
        assert.equal(planned.changes[0].confirmMatch, "Load meter");
        assert.equal(planned.changes[0].inferredSuite, "Meter");
        assert.equal(planned.changes[0].sourceFile, shape === "inline" ? "original.json" :
            shape === "download" ? "Meter.project.json" : "rack.json");
        const r = w.load(batch);
        assert.deepEqual(r.without, ["Meter"]);
        assert.deepEqual(w.project("Load meter").events, newer.events);
        assert.deepEqual(approvedSuites(w), withdraw ? [] : firstDraft ? ["Load meter", "Load meter"] : ["Load meter"]);
        assert.equal(w.col.suites[0].key, firstDraft ? "meter-draft" : null);
    }
});
test("a continuing manual review leaves the original name free for a separate draft", () => {
    const signed = signedManual("Meter");
    const before = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
    for (const backup of [manualBackup(signed), looseManual(signed)])
        for (const reverse of [false, true]) {
            const w = world();
            w.load([manualBackup(before)]);
            w.col.suites[0].name = "Load meter";
            w.col = C.expect(w.col, ["Meter"]);
            const spare = reverse ? Array.from({ length: 198 }, (_, i) => "Spare " + i) : [];
            w.col = C.expect(w.col, spare);
            const ids = w.col.suites.map((s) => s.id);
            const inputs = [structuredClone(backup), file(draft("Meter"))];
            const r = w.load(reverse ? inputs.reverse() : inputs);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(r.without, spare);
            assert.deepEqual(w.col.suites.map((s) => s.id), ids);
            assert.deepEqual(approvedSuites(w), ["Load meter"]);
            assert.equal(C.keyOf(w.project("Meter")), "Meter");
        }
});
test("collection ownership checks every distinct imported ID in a project history", () => {
    const w = world();
    w.load([file(draft("first")), file(draft("second"))]);
    const p = w.project("first");
    M.apply(p, { type: "import", data: draft("first", (d) => d.tests[0].configuration = "new") });
    assert.doesNotThrow(() => C.fits(w.col, w.projects, "Not saved."));
    M.apply(p, { type: "import", data: draft("second") });
    assert.throws(() => C.fits(w.col, w.projects, "Not saved."), /already uses the project ID second/);
});
test("backups follow a manual suite across its first draft in either direction", () => {
    const before = signedManual("DMM");
    const after = structuredClone(before);
    M.apply(after, { type: "import", data: draft("meter") });
    const fork = structuredClone(before);
    M.apply(fork, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Other review" });
    for (const [stored, incoming, action] of [[before, after, "updated"], [after, before, "unchanged"],
        [after, fork, "conflict"], [fork, after, "conflict"]])
        for (const renamed of [false, true])
            for (const route of ["backup", "loose", "packed", "target"]) {
                const w = world();
                w.load([manualBackup(stored)]);
                const s = w.col.suites[0];
                if (renamed) s.name = "Load meter";
                const snapshot = w.file();
                const packed = { ...snapshot, suites: [{ id: s.id, name: s.name, project: M.record(incoming) }] };
                const input = route === "packed" ? file(packed, "rack.json", "collection") :
                    route === "loose" ? looseManual(incoming) : manualBackup(incoming);
                const result = w.load([input], route === "target" ? 0 : null);
                if (action === "conflict") {
                    assert.equal(result.problems.length, 1);
                    assert.deepEqual(w.file(), snapshot);
                } else {
                    assert.deepEqual(result.problems, []);
                    assert.deepEqual(actions(result), [s.name + " " + action]);
                    assert.deepEqual(w.col.suites.map((x) => x.id), [s.id]);
                    assert.deepEqual(w.project(s.name).events, after.events);
                    assert.deepEqual(approvedSuites(w), [s.name]);
                }
            }
});
test("an existing manual suite gets one continuation when two packed entries span the first draft", () => {
    const before = signedManual("DMM");
    const after = structuredClone(before);
    M.apply(after, { type: "import", data: draft("meter") });
    M.apply(after, { type: "reopen", id: 1 });
    for (const pair of [[before, after], [after, before]])
        for (const [packed, existing] of [[false, before], [false, after], [true, before], [true, after]]) {
            const w = world();
            w.load([manualBackup(existing)]);
            const original = w.col.suites[0].id;
            const suites = pair.map((p, i) => ({ id: "s" + i, name: p.name, project: M.record(p) }));
            const inputs = packed ? [file({ ...world().file(), suites }, "two.json", "collection")] : pair.map(manualBackup);
            const r = w.load(inputs);
            assert.equal(r.problems.length, 1);
            assert.deepEqual(w.col.suites.map((s) => s.id), [original]);
            assert.deepEqual(approvedSuites(w), []);
            assert.deepEqual(w.project("DMM").events, after.events);
        }
});
test("manual history comparisons ignore JSON object key order and trim backup names", () => {
    const p = signedManual("DMM");
    const after = structuredClone(p);
    M.apply(after, { type: "import", data: draft("meter") });
    const backup = JSON.parse(M.canonical(M.record(after)));
    backup.name = " DMM ";
    const packed = file({ ...world().file(), suites: [{ id: "other", name: "DMM", project: backup }] },
        "rack.json", "collection");
    for (const input of [file(backup, "DMM.project.json", "backup"), packed]) {
        const w = world();
        w.load([manualBackup(p)]);
        w.col.suites[0].name = "Load meter";
        const r = w.load([structuredClone(input)]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(actions(r), ["Load meter updated"]);
        assert.deepEqual(approvedSuites(w), ["Load meter"]);
        assert.deepEqual(actions(w.load([manualBackup(p)])), ["Load meter unchanged"]);
    }
});
test("restored copies identify their original history after the first draft", () => {
    for (const name of ["Meter", "x".repeat(160), "x".repeat(170), "x".repeat(180)]) {
        const p = signedManual(name);
        const copy = M.replay({ ...M.record(p), name: files.copyName(name, 170) });
        M.apply(copy, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "From the copy" });
        M.apply(p, { type: "import", data: draft("meter") });
        for (const input of [manualBackup(copy), looseManual(copy)]) {
            const w = world();
            w.load([manualBackup(p)]);
            const saved = w.file();
            const r = w.load([input]);
            if (name.length < 160) {
                assert.deepEqual(r.problems, []);
                assert.deepEqual(r.changes[0].related, [name]);
            } else {
                assert.equal(r.problems.length, 1);
                assert.ok(r.problems[0].message.includes("shares review history with “" + files.suiteLabel(name) + "”"), JSON.stringify([name.length, input.kind, r.problems[0].message]));
                assert.deepEqual(w.file(), saved);
            }
        }
    }
});
test("renamed downloads spanning the first draft cannot revive a former approval", () => {
    const before = signedManual("DMM");
    const after = { ...structuredClone(before), name: "Load meter" };
    M.apply(after, { type: "import", data: draft("meter") });
    M.apply(after, { type: "reopen", id: 1 });
    for (const pair of [[before, after], [after, before]]) {
        for (const inputs of [pair.map(manualBackup), [looseManual(...pair)], [manualBackup(pair[0]), looseManual(pair[1])]]) {
            const w = world();
            const r = w.load(inputs);
            assert.deepEqual(actions(r), ["Load meter new"]);
            assert.equal(r.problems.length, 1);
            assert.match(r.problems[0].message, /DMM.*Load meter/);
            const restored = world();
            restored.load([file(w.file(), "roundtrip.json", "collection")]);
            assert.deepEqual(approvedSuites(restored), []);
            assert.deepEqual(restored.col.suites.map((s) => s.name), ["Load meter"]);
            const sheets = C.sheets(restored.col, [{ name: "Load meter", project: restored.project("Load meter") }]);
            assert.equal(sheets[0].rows.find((row) => row[0] === "Load meter")[3], 0);
            const tests = sheets.find((sheet) => sheet.name === "Tests").rows.slice(1);
            assert.ok(tests.length && tests.every((row) => row[0] === "Load meter" && !row[7]));
        }
        for (const input of [manualBackup(pair[1]), looseManual(pair[1])]) {
            const w = world();
            w.load([manualBackup(pair[0])]);
            const saved = w.file();
            const r = w.load([input]);
            assert.match(r.problems[0]?.message ?? "", /shares review history.*intended suite/);
            assert.deepEqual(w.file(), saved);
        }
    }
});
test("a renamed collection entry and a loose download share one history", () => {
    const before = signedManual("Load meter");
    const after = { ...structuredClone(before), name: "DMM" };
    M.apply(after, { type: "import", data: draft("meter") });
    M.apply(after, { type: "reopen", id: 1 });
    const packed = file({ ...world().file(), suites: [{ id: "s1", name: "Load meter", project: M.record(after) }] },
        "rack.json", "collection");
    for (const inputs of [[packed, manualBackup(before)], [manualBackup(before), packed]]) {
        const w = world();
        const r = w.load(structuredClone(inputs));
        assert.deepEqual(actions(r), ["Load meter new"]);
        assert.equal(r.problems.length, 1);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("manual snapshots keep the continuation without suggesting a draft ID", () => {
    const before = signedManual("DMM");
    for (const name of ["DMM", "Load meter"]) {
        const after = { ...structuredClone(before), name };
        M.apply(after, { type: "reopen", id: 1 });
        for (const pair of [[before, after], [after, before]]) {
            for (const inputs of [pair.map(manualBackup), [looseManual(...pair)]]) {
                const w = world();
                const r = w.load(inputs);
                assert.deepEqual(actions(r), [name + " new"]);
                assert.equal(r.problems.length, 1);
                assert.match(r.problems[0].message, /newer backup/);
                assert.doesNotMatch(r.problems[0].message, /project ID/);
                assert.deepEqual(approvedSuites(w), []);
            }
            if (name === before.name) continue;
            const w = world();
            w.load([manualBackup(pair[0])]);
            const saved = w.file();
            const r = w.load([manualBackup(pair[1])]);
            assert.match(r.problems[0]?.message ?? "", /shares review history.*intended suite/);
            assert.deepEqual(w.file(), saved);
        }
    }
    const r = world().load([manualBackup(before), manualBackup(before)]);
    assert.match(r.problems[0].message, /Same suite.*newer backup/);
    assert.doesNotMatch(r.problems[0].message, /project ID/);
});
test("a redundant download cannot remove explicit suites from a restored collection", () => {
    const before = signedManual("DMM");
    const after = structuredClone(before);
    M.apply(after, { type: "import", data: draft("meter") });
    M.apply(after, { type: "reopen", id: 1 });
    const pair = [["first", before], ["second", after]];
    const separate = world();
    separate.col = C.attach(separate.col, separate.projects, pair);
    separate.projects = new Map(pair);
    const packed = file(separate.file(), "two.json", "collection");
    const newer = structuredClone(after);
    M.apply(newer, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Later" });
    for (const p of [after, before, newer])
        for (const extra of [manualBackup(p), looseManual(p)])
            for (const inputs of [[extra, packed], [packed, extra]]) {
                const w = world();
                const r = w.load(structuredClone(inputs));
                assert.equal(w.col.suites.length, 2);
                assert.equal(r.problems.length, 1);
                assert.equal(r.problems[0].file, extra.file);
                assert.deepEqual(w.file().suites.map((s) => [s.id, s.project]), packed.data.suites.map((s) => [s.id, s.project]));
                const rows = w.col.suites.map((s) => ({ name: s.name, project: w.projects.get(s.project) }));
                const tests = C.sheets(w.col, rows).find((sheet) => sheet.name === "Tests").rows.slice(1);
                assert.deepEqual(tests.filter((row) => row[7]).map((row) => row[7]), [before.tests[0].review.actor]);
            }
});
test("manual copies arriving with the original identify their shared history", () => {
    for (const name of ["Meter", "x".repeat(170)]) {
        const p = signedManual(name);
        const copy = { ...structuredClone(p), name: files.copyName(name, 170) };
        M.apply(copy, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Copy" });
        M.apply(p, { type: "import", data: draft("meter") });
        M.apply(p, { type: "reopen", id: 1 });
        for (const pair of [[p, copy], [copy, p]])
            for (const inputs of [pair.map(manualBackup), [looseManual(...pair)]]) {
                const w = world();
                const r = w.load(inputs);
                if (name.length > 160) {
                    assert.equal(r.problems.length, 1);
                    assert.match(r.problems[0].message, /shares review history.*shortened name/);
                    assert.deepEqual(approvedSuites(w), []);
                    assert.equal(w.col.suites.length, 1);
                } else {
                    assert.deepEqual(r.problems, []);
                    assert.deepEqual(r.changes.find((c) => c.name === copy.name).related, [name]);
                    assert.equal(w.col.suites.length, 2);
                }
            }
    }
});
test("a previous label still identifies a shared history after another rename or a fork", () => {
    for (const drafted of [false, true])
        for (const [name, label, old, fork] of [
            ["DMM", "DMM", "Load meter", false],
            ["Load meter", "Load meter", "DMM", false],
            ["DMM", "USB meter", "Load meter", true],
        ]) {
            const here = signedManual(name);
            const backup = { ...structuredClone(here), name: old };
            if (fork) M.apply(backup, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Other branch" });
            if (drafted) M.apply(here, { type: "import", data: draft("meter") });
            M.apply(here, { type: "reopen", id: 1 });
            for (const input of [manualBackup(backup), looseManual(backup)]) {
                const w = world();
                w.load([manualBackup(here)]);
                w.col.suites[0].name = label;
                const saved = w.file();
                const r = w.load([input]);
                assert.equal(r.problems.length, 1);
                assert.ok(r.problems[0].message.includes("shares review history with “" + label + "”"));
                assert.match(r.problems[0].message, /intended suite/);
                assert.deepEqual(w.file(), saved);
                assert.deepEqual(approvedSuites(w), []);
            }
        }
});
test("a repeated listing with equivalent spelling keeps custom filenames distinct", () => {
    for (const [a, b] of [["Power Supply", "Power  Supply"], ["Power Supply", "Power Supply"],
        ["Mètre A", "Me\u0300tre A"], ["Load 10 µA", "Load 10 μA"]])
    for (const [local, listed] of [[a, b], [b, a]]) for (const reverse of [false, true]) {
        const w = world(C.expect(C.create("Rack"), [local, "Meter"]));
        const peer = w.file();
        peer.suites[0].name = listed;
        peer.edited = new Date(0).toISOString();
        const signed = signedManual("Template"), withdrawn = structuredClone(signed);
        M.apply(withdrawn, { type: "reopen", id: 1 });
        const inputs = [file(peer, "rack.json", "collection"), file(M.record(signed), local + ".json", "backup"),
            file(M.record(withdrawn), "Meter.json", "backup")];
        const plan = C.plan(w.col, w.projects, reverse ? inputs.reverse() : inputs);
        assert.equal(plan.problems.length, 1);
        assert.match(plan.problems[0].message, /shares history with “Meter”/);
        assert.deepEqual(plan.without, [local]);
        assert.equal(plan.changes[0].confirmMatch, "Meter");
        assert.deepEqual(plan.changes[0].related, [local]);
    }
});
test("a custom filename does not turn an earlier download into a second board", () => {
    const base = signedManual("Board A"), first = structuredClone(base);
    M.apply(first, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Drift" });
    const last = structuredClone(first);
    M.apply(last, { type: "reopen", id: 1 });
    for (const file of ["Monday/review.json", "Board A 2026-10-01.json"])
    for (const local of [base, first]) for (const packed of [false, true]) for (const reverse of [false, true]) {
        const w = world();
        w.load([manualBackup(local)]);
        const row = w.col.suites[0];
        const early = { ...manualBackup(first), file };
        const late = packed ? manualCollection(w.col.id, { id: row.id, name: row.name, project: M.record(last) }) :
            manualBackup(last);
        const r = w.load(reverse ? [late, early] : [early, late]);
        assert.deepEqual(actions(r), ["Board A updated"]);
        assert.equal(r.changes[0].confirmMatch, undefined);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /predates/);
        assert.deepEqual(w.project(row.name).events, last.events);
        assert.deepEqual(approvedSuites(w), []);
    }
});
for (const action of ["sign", "withdraw", "finding"])
test("two downloads of a manual update apply once to the saved board · " + action, () => {
    const signed = signedManual("Board A");
    const base = action === "withdraw" ? signed : M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
    const q = structuredClone(base);
    if (action === "sign") review(q);
    if (action === "withdraw") M.apply(q, { type: "reopen", id: 1 });
    if (action === "finding") M.apply(q, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Drift" });
    for (const reverse of [false, true]) for (const conflict of [false, true]) {
        const w = world();
        w.load([manualBackup(base)]);
        const second = { ...manualBackup(q), file: conflict ? "Board_B.project.json" : "Board_A.project (1).json" };
        const pair = [manualBackup(q), second];
        const r = w.load(reverse ? pair.reverse() : pair);
        assert.deepEqual(actions(r), conflict ? [] : ["Board A updated"]);
        if (conflict) assert.ok(r.problems.some((x) => /more review history with “Board_B”/.test(x.message)));
        else {
            assert.equal(r.problems.length, 1);
            assert.match(r.problems[0].message, /identical/);
            assert.equal(r.changes[0].confirmMatch, undefined);
        }
        assert.deepEqual(w.project("Board A").events, conflict ? base.events : q.events);
        assert.equal(approvedSuites(w).includes("Board A"), action === (conflict ? "withdraw" : "sign"));
    }
});
for (const action of ["sign", "withdraw"])
test("a different board's generated filename cannot win by length or file order · " + action, () => {
    const input = (data, file) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file });
    for (const name of ["Board A", "Template"]) {
        const signed = signedManual(name);
        const base = action === "withdraw" ? signed : M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const first = structuredClone(base), row = { id: "a", name: "Board A" };
        M.apply(first, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Drift" });
        const latest = structuredClone(first);
        if (action === "sign") review(latest);
        else M.apply(latest, { type: "reopen", id: 1 });
        for (const mode of ["earlier", "collection", "equal", "dated", "alone"])
        for (const loose of [false, true]) for (const reverse of [false, true]) {
            const w = world();
            w.load([manualCollection("saved", { ...row, project: M.record(base) })]);
            const other = reverse ? "Board_B.project (1).json" : "Board_B.project.json";
            const batch = [loose ? input({ ...world().file(), files: { [other]: M.record(latest) } }, "loose.json") :
                input(M.record(latest), other)];
            if (mode === "collection")
                batch.push(input({ ...w.file(), suites: [{ ...row, project: M.record(first) }] }, "origin.json"));
            else if (mode !== "alone")
                batch.push(input(M.record(mode === "earlier" ? first : latest),
                    mode === "dated" ? "Monday/review.json" : "Board_A.project.json"));
            const r = w.load(reverse ? batch.reverse() : batch);
            const context = JSON.stringify({ name, mode, loose, reverse, problems: r.problems });
            assert.deepEqual(actions(r), [], context);
            assert.ok(r.problems.some((p) => /“Board_B” shares history with “Board A”.*intended suite/.test(p.message)), context);
            if (mode !== "alone")
                assert.ok(r.problems.some((p) => /more review history with “(Board_B|Template)”/.test(p.message)), context);
            assert.deepEqual(w.project(row.name).events, base.events);
            assert.deepEqual(approvedSuites(w), action === "withdraw" ? [row.name] : []);
            if (mode === "alone" && !loose) {
                assert.deepEqual(actions(w.load(batch, 0)), ["Board A updated"]);
                assert.deepEqual(w.project(row.name).events, latest.events);
            }
        }
    }
});
for (const action of ["sign", "withdraw"])
test("a generated name can contradict a saved, blank or incoming board · " + action, () => {
    const input = (data, file) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file });
    for (const [name, other] of [["10 mV", "10_MV"], ["+5 V", "-5_V"], ["-5 V", "_5_V"],
        ["10 mΩ", "10_M_"], ["1.5 V", "15_V"], ["/CS", "CS"], ["CH 1-2", "CH_12"], ["Board A", "Board_B"]]) {
        const signed = signedManual(name);
        const base = action === "withdraw" ? signed : M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const first = structuredClone(base);
        M.apply(first, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Drift" });
        const last = structuredClone(first);
        if (action === "withdraw") M.apply(last, { type: "reopen", id: 1 });
        else review(last);
        for (const state of ["saved", "empty", "blank", "incoming"]) for (const reverse of [true, false])
        for (const mode of ["alone", "earlier", "dated", "loose", "collection"]) {
            const w = world(), row = { id: "a", name };
            const fresh = state === "incoming";
            if (!fresh) w.load([manualCollection("local", state === "empty" ? row :
                { ...row, project: M.record(state === "blank" ? M.project(name) : base) })]);
            const suffix = reverse ? ".project (1).json" : ".project.json";
            const template = fresh && mode === "collection" ? "Template" : name;
            const newer = M.record({ ...last, name: template });
            const batch = [mode === "loose" ?
                input({ ...world().file(), files: { [other + suffix]: newer } }, "loose.json") :
                input(newer, other + suffix)];
            if (fresh || mode === "collection")
                batch.push(input({ ...w.file(), suites: [{ ...row, project: M.record({ ...first, name: template }) }] }, "origin.json"));
            else if (mode === "earlier" || mode === "dated")
                batch.push(input(M.record(first), mode === "earlier" ? files.saved(name) + ".project.json" : "Monday/review.json"));
            const r = w.load(reverse ? batch.reverse() : batch);
            const context = JSON.stringify({ name, state, mode, reverse, problems: r.problems, actions: actions(r) });
            assert.ok(r.problems.some((p) => p.message.includes(other) && p.message.includes("intended suite")), context);
            assert.ok(!r.problems.some((p) => /predates/.test(p.message)), context);
            const events = w.project(name)?.events ?? [];
            if (state === "saved") assert.deepEqual(events, base.events, context);
            else if (fresh) assert.deepEqual(events, first.events, context);
            else assert.ok(!events.length || events.length === first.events.length, context);
            assert.equal(approvedSuites(w).includes(name), action === "withdraw" && events.length > 0, context);
            if (mode === "alone" && !fresh) {
                assert.deepEqual(w.load(batch, 0).problems, [], context);
                assert.deepEqual(w.project(name).events, last.events, context);
            }
        }
    }
});
for (const mode of ["previous label", "current label", "peer rename", "collection", "duplicate", "three downloads", "custom filename"])
test("an older download cannot block the same board's withdrawal after a rename · " + mode, () => {
    const before = signedManual("DMM"), peer = mode === "peer rename";
    const first = { ...structuredClone(before), name: peer ? "Load meter" : "DMM" };
    const finding = (p, text) => M.apply(p, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text });
    finding(first, "Meter drifts");
    const middle = structuredClone(first);
    if (mode === "three downloads") finding(middle, "Repeat tomorrow");
    const last = { ...structuredClone(middle), name: mode === "previous label" ? "DMM" : "Load meter" };
    M.apply(last, { type: "reopen", id: 1 });
    const input = (data, file) => ({ ...files.open(Buffer.from(JSON.stringify(data)), M.readable), file });
    const download = (p, day) => input(M.record(p), day + "/" + p.name.replaceAll(" ", "_") + ".project.json");
    for (const reverse of [true, false]) for (const upToDate of [true, false]) {
        const w = world();
        w.load([manualBackup(upToDate ? { ...first, name: before.name } : before)]);
        const row = w.col.suites[0];
        if (!peer) C.renameSuite(row, "Load meter", w.project("DMM"));
        const name = row.name;
        const packed = (p) => input({ ...w.file(), suites: [{ id: row.id, name: p.name, project: M.record(p) }] }, "review.json");
        const inputs = [mode === "custom filename" ? input(M.record(first), "Monday/review.json") : download(first, "Monday")];
        if (mode === "duplicate") inputs.push(packed(first));
        if (mode === "three downloads") inputs.push(download(middle, "Tuesday"));
        inputs.push(peer || mode === "collection" ? packed(last) : download(last, "Wednesday"));
        const result = w.load(reverse ? inputs.reverse() : inputs);
        assert.equal(result.problems.length, inputs.length - 1);
        assert.ok(result.problems.some((x) => /predates/.test(x.message)));
        assert.ok(result.problems.every((x) => /predates|already included|identical/.test(x.message)));
        assert.deepEqual(actions(result), [name + " updated"]);
        assert.equal(result.changes[0].sharedSuites, undefined);
        assert.equal(result.changes[0].confirmMatch, undefined);
        assert.deepEqual(w.project(name).events, last.events);
        const restored = world();
        assert.deepEqual(restored.load([input(w.file(), "saved.json")]).problems, []);
        assert.deepEqual(restored.project(name).events, last.events);
        assert.deepEqual(approvedSuites(restored), []);
    }
});
for (const restored of [false, true])
test("a renamed continuation survives an earlier download · " + (restored ? "numbered file" : "separate copy"), () => {
    const base = signedManual("DMM");
    const earlier = structuredClone(base);
    M.apply(earlier, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Drift" });
    const latest = structuredClone(earlier);
    M.apply(latest, { type: "reopen", id: 1 });
    for (const reverse of [false, true]) for (const equal of [false, true])
    for (const suffix of restored ? [" (1)", "(1)", " (4) (1)"] : [""]) {
        const w = world();
        const label = restored ? "Load meter" : "DMM";
        const row = { id: "s1", name: label, project: M.record(base) };
        w.load([manualCollection("local", row)]);
        const before = { ...manualBackup(equal ? base : earlier), file: "DMM.project" + suffix + ".json" };
        const after = restored ? { ...manualBackup({ ...latest, name: label }), file: "Load_meter.project.json" } :
            manualCollection("separate", { ...row, name: "Load meter", project: M.record(latest) });
        const r = w.load(reverse ? [after, before] : [before, after]);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /predates/);
        assert.deepEqual(actions(r), [label + " updated"]);
        assert.equal(r.changes[0].confirmMatch, restored ? undefined : label);
        assert.deepEqual(w.project(label).events, latest.events);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("numbered downloads use the suite label even when the stored project has a different name", () => {
    const base = signedManual("Template"), early = { ...structuredClone(base), name: "Board A" };
    M.apply(early, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Drift" });
    const latest = structuredClone(early);
    M.apply(latest, { type: "reopen", id: 1 });
    for (const rename of [true, false]) for (const duplicate of [true, false])
    for (const reverse of [true, false]) for (const conflict of [true, false]) {
        const w = world();
        w.load([manualCollection("saved", { id: "a", name: rename ? "Template" : "Board A", project: M.record(base) })]);
        if (rename) C.renameSuite(w.col.suites[0], "Board A", w.project("Template"));
        const second = { ...manualBackup(duplicate ? latest : early),
            file: conflict ? "Board_B.project (1).json" : "Board_A.project (1).json" };
        const inputs = [manualBackup(latest), second];
        const r = w.load(reverse ? inputs.reverse() : inputs);
        assert.deepEqual(actions(r), conflict ? [] : ["Board A updated"]);
        if (conflict) assert.ok(r.problems.some((x) => /more review history with “Board_B”/.test(x.message)));
        else {
            assert.equal(r.problems.length, 1);
            assert.match(r.problems[0].message, duplicate ? /identical/ : /predates/);
        }
        assert.deepEqual(w.project("Board A").events, conflict ? base.events : latest.events);
        assert.deepEqual(approvedSuites(w), conflict ? ["Board A"] : []);
    }
});
test("repeat downloads use the same board for comparison and placement", () => {
    const base = signedManual("Template"), last = structuredClone(base);
    M.apply(last, { type: "reopen", id: 1 });
    for (const state of ["empty", "blank", "saved"]) for (const reverse of [true, false])
    for (const name of state === "saved" ? ["Board A", "10 mΩ", "A + B"] : ["Board A"]) {
        const w = world(), row = { id: "a", name };
        if (state !== "empty") row.project = M.record(state === "saved" ? base : M.project("Template"));
        w.load([manualCollection("local", row)]);
        const pair = [".project.json", ".project (1).json"].map((suffix) => ({
            ...manualBackup(last), file: files.saved(name) + suffix,
        }));
        const r = w.load(reverse ? pair.reverse() : pair);
        assert.deepEqual(actions(r), [name + (state === "empty" ? " new" : " updated")]);
        assert.equal(r.changes[0].confirmMatch, state === "saved" ? undefined : name);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /identical/);
        assert.deepEqual(w.project(name).events, last.events);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("the generated filename of a spaced suite tracks its current and previous name", () => {
    const base = signedManual("Template"), first = structuredClone(base);
    M.apply(first, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text: "Power Supply only" });
    for (const rename of [true, false]) for (const packed of [true, false]) for (const reverse of [false, true]) {
        const w = world(), original = "Power Supply";
        w.load([manualCollection("local", { id: "s1", name: original, project: M.record(base) })]);
        const row = w.col.suites[0];
        if (rename) C.renameSuite(row, "DC supply", w.project(original));
        const last = { ...structuredClone(first), name: row.name };
        M.apply(last, { type: "reopen", id: 1 });
        const early = { ...manualBackup(first), file: "Monday/" + files.saved(original) + ".project.json" };
        const later = packed ? manualCollection(w.col.id, { id: row.id, name: row.name, project: M.record(last) }) :
            manualBackup(last);
        const r = w.load(reverse ? [later, early] : [early, later]);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /predates/);
        assert.deepEqual(w.project(row.name).events, last.events);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("a renamed destination receives the continuation in either order and refuses forks", () => {
    const before = signedManual("DMM");
    const after = { ...structuredClone(before), name: "Load meter" };
    M.apply(after, { type: "import", data: draft("meter") });
    M.apply(after, { type: "reopen", id: 1 });
    const fork = structuredClone(before);
    M.apply(fork, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Other branch" });
    for (const other of [before, fork])
        for (const pair of [[other, after], [after, other]])
            for (const inputs of [pair.map(manualBackup), [looseManual(...pair)]]) {
                const w = world();
                w.load([manualBackup(before)]);
                w.col.suites[0].name = after.name;
                const saved = w.file();
                const r = w.load(inputs);
                if (other === fork) {
                    assert.equal(r.problems.length, 2);
                    assert.deepEqual(w.file(), saved);
                } else {
                    assert.equal(r.problems.length, 1);
                    assert.deepEqual(actions(r), ["Load meter updated"]);
                    assert.deepEqual(w.project(after.name).events, after.events);
                    assert.deepEqual(approvedSuites(w), []);
                }
            }
});
test("an unrelated drafted namesake cannot hide the manual destination of two packed backups", () => {
    const before = signedManual("DMM");
    const after = structuredClone(before);
    M.apply(after, { type: "import", data: draft("meter") });
    M.apply(after, { type: "reopen", id: 1 });
    const other = M.project("DMM");
    M.apply(other, { type: "import", data: draft("other") });
    for (const pair of [[before, after], [after, before]])
        for (const reverse of [false, true]) {
            const w = world();
            const saved = [["manual", before], ["other", other]];
            if (reverse) saved.reverse();
            w.col = C.attach(w.col, w.projects, saved);
            w.projects = new Map(saved);
            const ids = w.col.suites.map((s) => s.id);
            const suites = pair.map((p, i) => ({ id: "s" + i, name: p.name, project: M.record(p) }));
            const r = w.load([file({ ...world().file(), suites }, "two.json", "collection")]);
            assert.equal(r.problems.length, 1);
            assert.deepEqual(actions(r), ["DMM updated"]);
            assert.deepEqual(w.col.suites.map((s) => s.id), ids);
            assert.deepEqual(w.projects.get("manual").events, after.events);
            assert.deepEqual(w.projects.get("other"), other);
            assert.deepEqual(approvedSuites(w), []);
        }
});
test("a collection rename survives a longer manual history in another file", () => {
    const before = signedManual("DMM");
    for (const drafted of [false, true]) {
        const after = structuredClone(before);
        if (drafted) M.apply(after, { type: "import", data: draft("meter") });
        M.apply(after, { type: "reopen", id: 1 });
        for (const reverse of [false, true])
            for (const kind of ["backup", "loose", "collection"]) {
                const w = world();
                w.load([manualBackup(before)]);
                const id = w.col.suites[0].id;
                const renamed = w.file(), continued = w.file();
                renamed.edited = new Date(Date.parse(renamed.edited) + 1000).toISOString();
                renamed.suites[0].name = "Load meter";
                continued.suites[0].project = M.record(after);
                const a = file(renamed, "renamed.json", "collection");
                const b = kind === "backup" ? manualBackup(after) : kind === "loose" ? looseManual(after) :
                    file(continued, "continued.json", "collection");
                const r = w.load(reverse ? [a, b] : [b, a]);
                assert.equal(r.problems.length, 1);
                assert.equal(r.changes[0].sourceFile, b.file);
                assert.deepEqual(approvedSuites(w), []);
                assert.deepEqual(w.load([a]).problems, []);
                assert.deepEqual(w.col.suites.map((s) => [s.id, s.name]), [[id, "Load meter"]]);
                assert.deepEqual(w.project("Load meter").events, after.events);
                assert.deepEqual(approvedSuites(w), []);
            }
    }
});
test("a newer suite label follows a retained reviewer and finding after retry and replay", () => {
    for (const reverse of [false, true])
        for (const kind of ["backup", "loose", "collection"]) {
            const w = world();
            const before = signedManual("DMM");
            w.load([manualBackup(before)]);
            const id = w.col.suites[0].id;
            const newer = w.file(), older = w.file();
            newer.edited = new Date(Date.parse(newer.edited) + 2000).toISOString();
            older.edited = new Date(Date.parse(older.edited) + 1000).toISOString();
            newer.suites[0].name = "Load meter";
            const after = structuredClone(before);
            M.apply(after, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Keep me" });
            older.suites[0].project = M.record(after);
            const a = file(newer, "renamed.json", "collection");
            after.name = "Load meter";
            const b = kind === "backup" ? manualBackup(after) : kind === "loose" ? looseManual(after) :
                file(older, "continued.json", "collection");
            assert.equal(w.load(reverse ? [a, b] : [b, a]).problems.length, 1);
            assert.deepEqual(w.load([a]).problems, []);
            assert.deepEqual(w.col.suites.map((s) => [s.id, s.name]), [[id, "Load meter"]]);
            const restored = world();
            restored.load([file(w.file(), "again.json", "collection")]);
            assert.deepEqual(restored.project("Load meter").events, after.events);
            assert.deepEqual(approvedSuites(restored), ["Load meter"]);
        }
});
test("an identical download under a new name defers to the explicit listing", () => {
    const p = signedManual("DMM");
    const alias = { ...structuredClone(p), name: "Load meter" };
    const listed = file({ ...world().file(), suites: [{ id: "s1", name: "DMM", project: M.record(p) }] },
        "explicit.json", "collection");
    for (const extra of [manualBackup(alias), looseManual(alias)])
        for (const inputs of [[extra, listed], [listed, extra]]) {
            const w = world();
            const r = w.load(structuredClone(inputs));
            assert.equal(r.problems.length, 1);
            assert.match(r.problems[0].message, /identical.*name/i);
            assert.deepEqual(approvedSuites(w), ["DMM"]);
            assert.equal(w.col.suites[0].id, "s1");
        }
});
test("a refused manual fork leaves its explicit listing visible as missing", () => {
    const p = signedManual("DMM");
    const other = structuredClone(p);
    M.apply(p, { type: "reopen", id: 1 });
    M.apply(other, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Fork" });
    const listed = file({ ...world().file(), suites: [{ id: "s1", name: "DMM", project: M.record(p) }] },
        "explicit.json", "collection");
    for (const inputs of [[manualBackup(other), listed], [listed, manualBackup(other)]]) {
        const w = world();
        const r = w.load(structuredClone(inputs));
        assert.equal(r.problems.length, 2);
        assert.deepEqual(r.without, ["DMM"]);
        assert.deepEqual(w.file().suites, [{ id: "s1", name: "DMM", needsDraft: true }]);
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        restored.load([manualBackup(signedManual("DMM"))]);
        assert.equal(restored.col.suites[0].project, null);
        assert.equal(restored.col.suites.length, 2);
    }
});
const packedManual = (id, p) => ({ id, name: files.suiteLabel(p.name), project: M.record(p) });
const manualCollection = (name, ...suites) => file({ ...world().file(), suites }, name + ".json", "collection");
test("two packed downloads follow the stored suite's current label in either order", () => {
    const original = signedManual("DMM");
    const before = { ...structuredClone(original), name: "Load meter" };
    for (const drafted of [false, true]) {
        const after = structuredClone(before);
        if (drafted) M.apply(after, { type: "import", data: draft("meter") });
        M.apply(after, { type: "reopen", id: 1 });
        for (const pair of [[before, after], [after, before]]) {
            const w = world();
            w.load([manualBackup(original)]);
            const id = w.col.suites[0].id;
            w.col.suites[0].name = before.name;
            const r = w.load([manualCollection("two", ...pair.map((p, i) => packedManual("s" + i, p)))]);
            assert.equal(r.problems.length, 1);
            assert.deepEqual(actions(r), ["Load meter updated"]);
            assert.deepEqual(w.col.suites.map((s) => s.id), [id]);
            assert.deepEqual(w.project(before.name).events, after.events);
            assert.deepEqual(approvedSuites(w), []);
            const summary = C.sheets(w.col, [{ name: before.name, project: w.project(before.name) }])[0].rows;
            assert.equal(summary.find((row) => row[0] === before.name)[3], 0);
        }
    }
});
test("separate collections cannot revive a superseded approval under independent suite IDs", () => {
    const before = signedManual("DMM");
    for (const drafted of [false, true])
        for (const name of ["DMM", "Load meter"]) {
            const after = { ...structuredClone(before), name };
            if (drafted) M.apply(after, { type: "import", data: draft("meter") });
            M.apply(after, { type: "reopen", id: 1 });
            const a = manualCollection("early", packedManual("s1", before));
            const b = manualCollection("late", packedManual("s2", after));
            for (const pair of [[a, b], [b, a]]) {
                const w = world();
                const r = w.load(structuredClone(pair));
                assert.equal(r.problems.length, 1);
                assert.equal(r.problems[0].file, a.file);
                assert.deepEqual(w.col.suites.map((s) => s.id), ["s2"]);
                assert.deepEqual(w.project(name).events, after.events);
                assert.deepEqual(approvedSuites(w), []);
            }
        }
});
test("separate collections with diverged manual histories report both branches", () => {
    const original = signedManual("DMM"), other = structuredClone(original);
    M.apply(original, { type: "reopen", id: 1 });
    M.apply(other, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Fork" });
    const a = manualCollection("one", packedManual("s1", original));
    const b = manualCollection("two", packedManual("s2", other));
    for (const pair of [[a, b], [b, a]]) {
        const w = world();
        const r = w.load(structuredClone(pair));
        assert.equal(r.problems.length, 2);
        assert.deepEqual(w.col.suites, []);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("a manual copy identifies its original even after both histories changed", () => {
    for (const name of ["Meter", "x".repeat(170)]) {
        const original = signedManual(name);
        const copy = { ...structuredClone(original), name: files.copyName(name, 170) };
        M.apply(copy, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Copy" });
        M.apply(original, { type: "reopen", id: 1 });
        for (const input of [manualBackup(copy), looseManual(copy)]) {
            const w = world();
            w.load([manualBackup(original)]);
            const saved = w.file();
            const r = w.load([input]);
            if (name.length <= 160) {
                assert.deepEqual(r.problems, []);
                assert.deepEqual(r.changes[0].related, [name]);
                assert.deepEqual(w.project(name).events, original.events);
            } else {
                assert.equal(r.problems.length, 1);
                assert.ok(r.problems[0].message.includes("shares review history with “" + files.suiteLabel(name) + "”"));
                assert.deepEqual(w.file(), saved);
            }
        }
    }
});
test("a loose continuation following two independent collection exports keeps one listing", () => {
    const before = signedManual("DMM");
    const next = structuredClone(before);
    M.apply(next, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Keep me" });
    const after = { ...structuredClone(next), name: "Load meter" };
    M.apply(after, { type: "reopen", id: 1 });
    const a = manualCollection("early", packedManual("s1", before));
    const b = manualCollection("later", packedManual("s2", next));
    for (const c of [manualBackup(after), looseManual(after)])
        for (const inputs of [[a, b, c], [b, a, c], [a, c, b], [b, c, a], [c, a, b], [c, b, a]]) {
            const w = world();
            const r = w.load(structuredClone(inputs));
            assert.equal(r.problems.length, 2);
            assert.deepEqual(w.col.suites.map((s) => s.id), ["s2"]);
            assert.deepEqual(w.project("DMM").events, after.events);
            assert.deepEqual(approvedSuites(w), []);
        }
});
test("identical independent exports count a reviewer once and a later reopen clears that review", () => {
    const before = signedManual("DMM");
    const after = structuredClone(before);
    M.apply(after, { type: "reopen", id: 1 });
    const a = manualCollection("first", packedManual("s1", before));
    const b = manualCollection("second", packedManual("s2", before));
    a.data.edited = "2026-01-01T00:00:00Z";
    b.data.edited = "2026-01-02T00:00:00Z";
    for (const label of ["Load meter", "DMM"]) {
        b.data.suites[0].name = label;
        for (const pair of [[a, b], [b, a]])
            for (const source of [a, b]) {
                const w = world();
                const r = w.load(structuredClone(pair));
                assert.equal(r.problems.length, 1);
                assert.match(r.problems[0].message, /identical/i);
                assert.equal(w.col.suites.length, 1);
                assert.deepEqual(approvedSuites(w), [label]);
                const update = structuredClone(source);
                update.data.suites[0].project = M.record(after);
                assert.deepEqual(actions(w.load([update])), [label + " updated"]);
                assert.equal(w.col.suites.length, 1);
                const restored = world();
                assert.deepEqual(restored.load([file(w.file(), "replay.json", "collection")]).problems, []);
                assert.equal(restored.col.suites.length, 1);
                assert.deepEqual(restored.project(label).events, after.events);
                assert.deepEqual(approvedSuites(restored), []);
                assert.deepEqual(approvedSuites(w), []);
            }
    }
    const both = manualCollection("together", ...[a, b].map((x) => x.data.suites[0]));
    const w = world();
    assert.deepEqual(w.load([both]).problems, []);
    assert.equal(w.col.suites.length, 2);
});
test("a refused snapshot cannot reserve a new ID ahead of the accepted review", () => {
    const before = signedManual("DMM");
    for (const drafted of [false, true]) {
        const after = structuredClone(before);
        if (drafted) M.apply(after, { type: "import", data: draft("meter") });
        M.apply(after, { type: "reopen", id: 1 });
        const a = manualCollection("early", packedManual("s1", before));
        const b = manualCollection("late", packedManual("s1", after));
        b.data.id = a.data.id;
        for (const inputs of [[a, b], [b, a]]) {
            const w = world();
            w.load([manualBackup(before)]);
            const [s] = w.col.suites;
            s.name = "Load meter";
            const r = w.load(structuredClone(inputs));
            assert.equal(r.problems.length, 1);
            assert.deepEqual(w.col.suites.map((x) => [x.id, x.name]), [[s.id, s.name]]);
            assert.deepEqual(approvedSuites(w), []);
            assert.deepEqual(w.project(s.name).events, after.events);
        }
        const fork = structuredClone(before);
        M.apply(fork, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Fork" });
        const w = world();
        w.load([manualBackup(before)]);
        w.col.suites[0].name = "Load meter";
        const saved = w.file();
        assert.equal(w.load([b, manualBackup(fork)]).problems.length, 2);
        assert.deepEqual(w.file(), saved);
    }
});
test("a fresh import uses the newest label of the same exported suite", () => {
    const before = signedManual("DMM"), after = structuredClone(before);
    M.apply(after, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Keep" });
    const a = manualCollection("early", packedManual("s1", before));
    const b = manualCollection("late", packedManual("s1", after));
    b.data.id = a.data.id;
    for (const [older, newer] of [[a, b], [b, a]]) {
        older.data.edited = "2026-01-01T00:00:00Z";
        newer.data.edited = "2026-01-02T00:00:00Z";
        older.data.suites[0].name = "DMM";
        newer.data.suites[0].name = "Load meter";
        for (const inputs of [[a, b], [b, a]]) {
            const w = world();
            const r = w.load(structuredClone(inputs));
            assert.equal(r.problems.length, 1);
            assert.deepEqual(approvedSuites(w), ["Load meter"]);
            assert.deepEqual(w.project("Load meter").events, after.events);
        }
    }
});
test("another listed suite does not hide a continuation in an independent export", () => {
    const first = signedManual("Supply A");
    const second = { ...structuredClone(first), name: "Supply B" };
    M.apply(second, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "B only" });
    const after = structuredClone(first);
    M.apply(after, { type: "reopen", id: 1 });
    const a = manualCollection("both", packedManual("s1", first), packedManual("s3", second));
    const b = manualCollection("continued", packedManual("s2", after));
    for (const inputs of [[a, b], [b, a]]) {
        const w = world();
        const r = w.load(structuredClone(inputs));
        assert.equal(r.problems.length, 1);
        assert.deepEqual(approvedSuites(w), ["Supply B"]);
        assert.deepEqual(w.project("Supply A").events, after.events);
        assert.deepEqual(w.project("Supply B").events, second.events);
    }
});
test("copies restored from a renamed download never change the listed original", () => {
    for (const label of ["Load meter", "x".repeat(160)])
        for (const variant of ["unchanged", "signed copy", "both edited"]) {
            const original = signedManual("DMM");
            M.apply(original, { type: "reopen", id: 1 });
            const copy = { ...structuredClone(original), name: files.copyName(label, 170) };
            if (variant !== "unchanged") review(copy);
            if (variant === "both edited")
                M.apply(original, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Original" });
            const col = manualCollection("listed", { ...packedManual("s1", original), name: label });
            for (const extra of [manualBackup(copy), looseManual(copy)])
                for (const pair of [[col, extra], [extra, col]]) {
                    const w = world();
                    const r = w.load(structuredClone(pair));
                    assert.deepEqual(w.project(label).events, original.events);
                    if (label.length === 160) {
                        assert.equal(r.problems.length, 1);
                        assert.ok(r.problems[0].message.includes("shares review history with “" + label + "”"));
                        assert.deepEqual(approvedSuites(w), []);
                        assert.equal(w.col.suites.length, 1);
                    } else {
                        assert.deepEqual(r.problems, []);
                        assert.deepEqual(w.project(copy.name).events, copy.events);
                        assert.deepEqual(r.changes.find((c) => c.name === copy.name).related, [label]);
                        assert.deepEqual(approvedSuites(w), variant === "unchanged" ? [] : [copy.name]);
                    }
                }
        }
});
test("a loose backup cannot bypass a filename conflict through a matching collection", () => {
    const before = signedManual("DMM");
    const after = structuredClone(before);
    M.apply(after, { type: "reopen", id: 1 });
    for (const p of [before, after])
        for (const reverse of [false, true]) {
            const w = world();
            w.load([manualBackup(before)]);
            w.col = C.expect(w.col, ["PSU"]);
            const saved = w.file();
            const col = file(w.file(), "rack.json", "collection");
            const loose = file(M.record(p), "PSU.review.json", "backup");
            const r = w.load(reverse ? [loose, col] : [col, loose]);
            assert.equal(r.problems.length, 1);
            assert.equal(r.problems[0].file, loose.file);
            assert.match(r.problems[0].message, /file name fits “PSU”.*contents fit “DMM”/);
            assert.deepEqual(w.file(), saved);
            const fresh = world();
            const first = fresh.load(reverse ? [loose, col] : [col, loose]);
            assert.equal(first.problems.length, 1);
            assert.equal(first.problems[0].file, loose.file);
            assert.match(first.problems[0].message, /file name fits “PSU”.*contents fit “DMM”/);
            assert.deepEqual(fresh.file().suites, saved.suites);
        }
});
test("the same listed suite stays one review after dropping the copy suffix", () => {
    const before = signedManual("DMM (copy)");
    for (const drafted of [false, true]) {
        const after = structuredClone(before);
        if (drafted) M.apply(after, { type: "import", data: draft("meter") });
        M.apply(after, { type: "reopen", id: 1 });
        const a = manualCollection("early", packedManual("s1", before));
        const b = manualCollection("later", { ...packedManual("s1", after), name: "DMM" });
        b.data.id = a.data.id;
        a.data.edited = "2026-01-01T00:00:00Z";
        b.data.edited = "2026-01-02T00:00:00Z";
        for (const inputs of [[a, b], [b, a]])
            for (const stored of [false, true]) {
                const w = stored ? world(C.read(a.data)) : world();
                if (stored) w.load([structuredClone(a)]);
                const r = w.load(structuredClone(inputs));
                assert.equal(r.problems.length, 1);
                assert.match(r.problems[0].message, /predates/);
                assert.deepEqual(w.col.suites.map((s) => [s.id, s.name]), [["s1", "DMM"]]);
                assert.deepEqual(w.project("DMM").events, after.events);
                assert.deepEqual(approvedSuites(w), []);
                assert.equal(r.changes[0].related, undefined);
            }
    }
});
test("a duplicate with a stored suite ID wins over a newer alias that cannot load", () => {
    const before = signedManual("DMM");
    const after = structuredClone(before);
    M.apply(after, { type: "reopen", id: 1 });
    const local = manualCollection("start", packedManual("s1", before));
    const a = manualCollection("known", { ...packedManual("s1", after), name: "Load meter" });
    const b = manualCollection("alias", packedManual("s2", { ...after, name: "Load meter" }));
    for (const [older, newer] of [[a, b], [b, a]]) {
        older.data.edited = "2026-01-01T00:00:00Z";
        newer.data.edited = "2026-01-02T00:00:00Z";
        for (const inputs of [[a, b], [b, a]]) {
            const w = world();
            w.load([structuredClone(local)]);
            const r = w.load(structuredClone(inputs));
            assert.equal(r.problems.length, 1);
            assert.equal(r.problems[0].file, b.file);
            assert.deepEqual(actions(r), ["DMM updated"]);
            assert.deepEqual(w.project("DMM").events, after.events);
            assert.deepEqual(approvedSuites(w), []);
        }
    }
});
test("equal-time renamed manual exports break ties by source instead of temporary IDs", (t) => {
    const p = signedManual("DMM");
    const a = manualCollection("first", packedManual("s1", p));
    const b = manualCollection("second", { ...packedManual("s1", p), name: "Load meter" });
    b.data.edited = a.data.edited;
    for (const inputs of [[a, b], [b, a]]) for (const reverse of [false, true]) {
        const w = world();
        let n = 0;
        const ids = t.mock.method(crypto, "randomUUID", () => "slot-" + (reverse ? 100 - ++n : ++n));
        const r = w.load(structuredClone(inputs));
        ids.mock.restore();
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /identical review.*first.json/);
        assert.deepEqual(r.without, []);
        assert.deepEqual(approvedSuites(w), ["DMM"]);
        for (const input of inputs) {
            const restored = world();
            restored.load([file(w.file(), "saved.json", "collection")]);
            assert.deepEqual(approvedSuites(restored), ["DMM"]);
            const next = structuredClone(p);
            M.apply(next, { type: "reopen", id: 1 });
            const updated = structuredClone(input);
            updated.data.suites[0].project = M.record(next);
            assert.deepEqual(actions(restored.load([updated])), ["DMM updated"]);
            assert.deepEqual(approvedSuites(restored), []);
            assert.equal(restored.col.suites.length, 1);
        }
    }
});
for (const separate of [false, true])
test("one draft and its renamed signed export share a listing across collections · " + (separate ? "different IDs" : "same ID"), () => {
    for (const id of ["psu", "s1"]) for (const name of ["Power supply", "PSU", "psu"])
    for (const earlier of [false, true]) for (const reverse of [false, true]) {
        const w = world();
        const signed = M.project(name);
        const raw = draft("psu");
        M.apply(signed, { type: "import", data: raw });
        review(signed);
        const a = manualCollection("draft", { id, name: "psu", draft: raw });
        const b = manualCollection("signed", packedManual(separate ? "local-power" : id, signed));
        a.data.id = earlier ? "A" : "Z";
        b.data.id = "B";
        const r = w.load(reverse ? [b, a] : [a, b]);
        assert.deepEqual(r.without, []);
        assert.equal(w.col.suites.length, 1);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /newer .*on its own/);
        assert.deepEqual(w.load([b]).problems, []);
        assert.equal(w.col.suites.length, 1);
        assert.deepEqual(approvedSuites(w), [w.col.suites[0].name]);
        assert.deepEqual(w.load([a, b]).without, []);
        assert.equal(w.col.suites.length, 1);
    }
});
test("two unlisted exports of the same project still use one destination", () => {
    for (const earlier of [false, true]) for (const reverse of [false, true]) {
        const w = world();
        const raw = draft("psu"), p = M.project("Power supply");
        M.apply(p, { type: "import", data: raw });
        review(p);
        const loose = (id, extra) => ({ file: id + ".json", ...files.open(Buffer.from(JSON.stringify({
            ...world().file(), id, suites: [], extra,
        }))) });
        const a = loose(earlier ? "A" : "Z", raw), b = loose("B", M.record(p));
        const r = w.load(reverse ? [b, a] : [a, b]);
        assert.deepEqual(r.without, []);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /newer .*on its own/);
        assert.deepEqual(w.load([loose("B", M.record(p))]).problems, []);
        assert.equal(w.col.suites.length, 1);
        assert.deepEqual(approvedSuites(w), [w.col.suites[0].name]);
    }
});
for (const standalone of ["draft", "backup", "multi"])
test("a standalone file and a collection share one project across retries · " + standalone, () => {
    for (const reverse of [false, true]) for (const listed of [false, true]) {
        const w = world(listed ? C.expect(C.create("Rack"), ["Calibration"]) : undefined);
        const raw = draft("psu");
        const p = M.project("Power supply");
        if (standalone === "multi") M.apply(p, { type: "import", data: draft("core") });
        M.apply(p, { type: "import", data: raw });
        const test = p.tests.find((t) => t.key.startsWith("psu/"));
        review(p, test.id);
        const single = standalone === "draft" ? file(raw, "psu.json") : file(M.record(p), "Power supply.project.json", "backup");
        const collector = (d) => file(C.pack("Collector", [file(d)]), "collector.json", "collection");
        const collection = standalone === "draft" ? manualCollection("signed", packedManual("s1", p)) : collector(raw);
        const expected = listed ? ["Calibration"] : [];
        const r = w.load(reverse ? [collection, single] : [single, collection]);
        assert.equal(r.problems.length, 1);
        assert.deepEqual(r.without, expected);
        assert.equal(w.col.suites.length, expected.length + 1);
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        const retry = standalone === "draft" ? collection : collector(draft("psu", (d) => d.tests[0].configuration = "Revised"));
        const update = restored.load([retry]);
        assert.deepEqual(update.problems, []);
        assert.deepEqual(update.without, expected);
        assert.equal(restored.col.suites.length, expected.length + 1);
        const suite = restored.col.suites.find((s) => s.project);
        assert.deepEqual(approvedSuites(restored), standalone === "draft" ? [suite.name] : []);
        if (standalone !== "draft") {
            const item = restored.project(suite.name).tests.find((t) => t.key.startsWith("psu/"));
            assert.equal(item.config, "Revised");
            assert.equal(item.review, null);
        }
    }
});
for (const standalone of ["draft", "backup", "multi"])
test("a third file cannot erase a reserved project destination · " + standalone, () => {
    for (const earlier of [true, false]) for (const reverse of [true, false]) for (const pos of [0, 1, 2]) {
        const raw = draft("psu"), p = M.project("Power supply");
        M.apply(p, { type: "import", data: raw });
        review(p);
        const a = file(C.pack(earlier ? "A" : "Z", [file(raw)]), "collector.json", "collection");
        const b = manualCollection("signed", packedManual("local-power", p));
        b.data.id = "B";
        const copy = structuredClone(p);
        if (standalone === "multi") M.apply(copy, { type: "import", data: draft("core") });
        const single = standalone === "draft" ? file(raw, "psu.json") : file(M.record(copy), "Power supply.json", "backup");
        const inputs = reverse ? [b, a] : [a, b];
        inputs.splice(pos, 0, single);
        const w = world();
        const r = w.load(inputs);
        assert.deepEqual(r.without, []);
        assert.equal(r.problems.length, 2);
        assert.equal(w.col.suites.length, 1);
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        const retry = restored.load([b]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, []);
        assert.equal(restored.col.suites.length, 1);
        assert.deepEqual(approvedSuites(restored), [restored.col.suites[0].name]);
    }
});
test("an expected name can settle a reservation after a standalone file", () => {
    const w = world(C.expect(C.create("Rack"), ["psu"]));
    const raw = draft("psu"), p = M.project("Power supply");
    M.apply(p, { type: "import", data: raw });
    review(p);
    const a = file(C.pack("A", [file(raw)]), "collector.json", "collection");
    const b = manualCollection("signed", packedManual("local-power", p));
    b.data.id = "B";
    const r = w.load([file(raw, "psu.json"), a, b]);
    assert.deepEqual(r.without, []);
    assert.equal(r.problems.length, 2);
    assert.equal(w.col.suites.length, 1);
    assert.deepEqual(w.load([b]).problems, []);
    assert.deepEqual(approvedSuites(w), ["psu"]);
});
for (const kind of ["draft", "backup"])
test("a matching entry in a loose array can retry beside a standalone file · " + kind, () => {
    for (const reverse of [true, false]) for (const dict of [true, false]) for (const packed of [false, true]) {
        const raw = draft("psu"), p = M.project("psu");
        M.apply(p, { type: "import", data: raw });
        review(p);
        const single = kind === "draft" ? file(raw, "psu.json") : file(M.record(p), "psu.review.json", "backup");
        const other = kind === "draft" ? M.record(p) : raw;
        const first = packed ? file(C.pack("A", [single]), "a.json", "collection") : single;
        const peer = { ...world().file(), id: packed && reverse ? "0" : "B", suites: [{ id: "s1", name: "psu" }],
            entries: dict ? { "psu.json": other } : [other] };
        const input = () => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(peer))) });
        const w = world();
        const r = w.load(reverse ? [input(), first] : [first, input()]);
        // A packed review and one named loose revision are deliberately paired.
        const paired = packed && dict && kind === "backup";
        assert.equal(r.problems.length, paired ? 0 : 1);
        assert.deepEqual(approvedSuites(w), paired || (reverse === (kind === "draft")) ? ["psu"] : []);
        assert.deepEqual(r.without, []);
        assert.equal(w.col.suites.length, 1);
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        const retry = restored.load([input()]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, []);
        assert.equal(restored.col.suites.length, 1);
        if (kind === "backup" && reverse && !paired)
            assert.deepEqual(restored.load([first]).problems, []);
        assert.deepEqual(approvedSuites(restored), ["psu"]);
    }
});
test("a normalized internal name can agree with a loose listing but a filename alone cannot", () => {
    for (const name of ["PSU", "Other"]) {
        const raw = draft("psu"), p = M.project("psu");
        M.apply(p, { type: "import", data: raw });
        review(p);
        const peer = { ...world().file(), suites: [{ id: "s1", name }],
            entries: { [name + ".json"]: M.record(p) } };
        const input = () => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(peer))) });
        const w = world();
        const r = w.load([file(raw, "psu.json"), input()]);
        assert.equal(r.problems.length, 1);
        assert.deepEqual(r.without, name === "Other" ? ["Other"] : []);
        assert.deepEqual(approvedSuites(w), []);
        const retry = w.load([input()]);
        assert.deepEqual(retry.without, r.without);
        assert.deepEqual(approvedSuites(w), name === "Other" ? [] : ["psu"]);
    }
});
for (const secondary of [false, true])
test("an earlier standalone file cannot hide co-listed suites sharing a draft ID · secondary " + secondary, () => {
    for (const reverse of [true, false]) for (const signed of [true, false]) {
        const raw = draft("psu");
        const p = M.project("Supply");
        M.apply(p, { type: "import", data: raw });
        review(p);
        const single = signed ? file(M.record(p), "Supply.json", "backup") : file(raw, "psu.json");
        const thermal = M.project("Thermal limits");
        M.apply(thermal, { type: "import", data: draft("thermal") });
        M.apply(thermal, { type: "import", data: raw });
        review(thermal);
        const pair = manualCollection("both", { id: "a", name: "Power supply", draft: raw },
            secondary ? packedManual("b", thermal) : { id: "b", name: thermal.name, draft: raw });
        const w = world();
        const r = w.load(reverse ? [pair, single] : [single, pair]);
        assert.equal(r.problems.length, 2);
        assert.deepEqual(r.without, ["Thermal limits"]);
        assert.deepEqual(w.col.suites.map((s) => s.name), ["Power supply", "Thermal limits"]);
        assert.deepEqual(approvedSuites(w), []);
        const restored = world();
        assert.deepEqual(restored.load([file(w.file(), "saved.json", "collection")]).without, ["Thermal limits"]);
        assert.deepEqual(restored.load([pair]).without, ["Thermal limits"]);
        const summary = C.sheets(restored.col, restored.file().suites.map((s, i) => ({
            ...s, project: restored.projects.get(restored.col.suites[i].project),
        }))).find((s) => s.name === "Summary").rows;
        assert.deepEqual(summary.find((r) => r[0] === "Thermal limits"), ["Thermal limits", "No draft yet"]);
    }
});
for (const kind of ["draft", "multi", "collection"])
test("co-listed reviews retain their labels when a secondary ID overlaps · " + kind, () => {
    for (const reverse of [false, true]) for (const both of [false, true]) {
        const raw = draft("core");
        const signed = (name, key) => {
            const p = M.project(name);
            M.apply(p, { type: "import", data: draft(key) });
            M.apply(p, { type: "import", data: raw });
            review(p);
            return p;
        };
        const power = packedManual("a", signed("Power supply", "psu"));
        const thermal = both ? packedManual("b", signed("Thermal limits", "meter"))
            : { id: "b", name: "Thermal limits", draft: raw };
        const pair = manualCollection("both", power, thermal);
        const listed = kind === "collection";
        const single = listed ? manualCollection("single", { id: "c", name: "core", draft: raw })
            : kind === "multi" ? file(M.record(signed("Supply", "supply")), "Supply.json", "backup")
            : file(raw, "core.json");
        const w = world();
        const r = w.load(reverse ? [pair, single] : [single, pair]);
        assert.equal(r.problems.length, 2);
        if (!listed && !reverse) assert.match(r.problems[0].message, /More than one listed suite uses the project ID core/);
        // A smaller collection brings its own explicit suite, unlike an unassigned file.
        const labels = ["Power supply", "Thermal limits"];
        const missing = listed ? labels : ["Thermal limits"];
        assert.deepEqual(r.without, missing);
        assert.deepEqual(w.col.suites.map((s) => s.name), listed ? ["core", ...labels] : labels);
        assert.deepEqual(approvedSuites(w), listed ? [] : ["Power supply"]);
        const restored = world();
        assert.deepEqual(restored.load([file(w.file(), "saved.json", "collection")]).without, missing);
        assert.deepEqual(restored.load([pair]).without, missing);
        assert.deepEqual(approvedSuites(restored), listed ? [] : ["Power supply"]);
    }
});
for (const secondary of [false, true])
for (const placement of ["listed", "standalone", "peer", "loose"])
test("a damaged sibling cannot stop an update to a stored draft · secondary " + secondary + " · " + placement, () => {
    for (const reverse of [false, true]) for (const backup of [false, true]) {
        const w = world(), p = M.project("Power supply");
        if (secondary) M.apply(p, { type: "import", data: draft("core") });
        M.apply(p, { type: "import", data: draft("psu") });
        const id = p.tests.find((t) => t.key.startsWith("psu/")).id;
        review(p, id);
        w.load([file(M.record(p), "Power supply.json", "backup")]);
        assert.deepEqual(approvedSuites(w), [p.name]);
        const broken = backup ? { project: { ...M.record(p), level: 99 } } : { draft: { ...draft("psu"), tests: null } };
        const bad = { id: "r1", name: "Broken rail", ...broken };
        const good = { id: "r2", name: secondary ? "PSU" : p.name,
            draft: draft("psu", (d) => d.tests[0].configuration = "Revised") };
        const brokenFile = manualCollection("broken", bad);
        const inputs = () => {
            if (placement === "listed") return [manualCollection("both", ...reverse ? [good, bad] : [bad, good])];
            if (placement === "loose") {
                const data = { ...brokenFile.data, entries: [good.draft] };
                return [{ file: "both.json", ...files.open(Buffer.from(JSON.stringify(data))) }];
            }
            const revision = placement === "peer" ? manualCollection("peer", good) : file(good.draft, "psu.json");
            return reverse ? [revision, brokenFile] : [brokenFile, revision];
        };
        const r = w.load(inputs());
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, backup ? /version 99/ : /tests/i);
        assert.deepEqual(r.without, [bad.name]);
        assert.deepEqual(w.col.suites.map((s) => s.name), [p.name, bad.name]);
        const updated = w.project(p.name).tests.find((t) => t.id === id);
        assert.equal(updated.config, "Revised");
        assert.equal(updated.review, null);
        assert.deepEqual(approvedSuites(w), []);
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        const fixed = { id: bad.id, name: bad.name, draft: draft("thermal") };
        const retry = restored.load([manualCollection("fixed", good, fixed)]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, []);
        assert.equal(restored.col.suites.length, 2);
        assert.deepEqual(approvedSuites(restored), []);
    }
});
for (const kind of ["draft", "backup", "shared history"])
test("a standalone draft beside a signed review with a conflicting sibling · " + kind, () => {
    for (const reverse of [false, true]) {
        const w = world(), p = M.project("psu"), q = M.project("Thermal");
        const raw = draft("psu"), shared = kind === "shared history";
        M.apply(p, { type: "import", data: raw });
        if (shared) M.apply(p, { type: "import", data: draft("core") });
        review(p);
        M.apply(q, { type: "import", data: draft("thermal") });
        M.apply(q, { type: "import", data: draft(shared ? "core" : "psu") });
        const a = packedManual("a", p);
        const b = kind === "draft" ? { id: "b", name: q.name, draft: { ...raw, tests: null } } : packedManual("b", q);
        if (kind === "backup") b.project.events[1].cmd.data.tests = null;
        const pair = manualCollection("both", a, b), single = file(draft("psu"), "psu.json");
        const r = w.load(reverse ? [pair, single] : [single, pair]);
        assert.equal(r.problems.length, 2);
        assert.deepEqual(r.without, [q.name]);
        assert.equal(w.col.suites.length, 2);
        assert.deepEqual(approvedSuites(w), shared || reverse ? [p.name] : []);
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        const fixed = manualCollection("both", a, { id: "b", name: q.name, draft: draft("thermal") });
        fixed.data.id = pair.data.id;
        const retry = restored.load([fixed]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, []);
        assert.equal(restored.col.suites.length, 2);
        assert.deepEqual(approvedSuites(restored), [p.name]);
    }
});
for (const kind of ["draft", "backup"])
test("the shortened suite label still identifies a duplicate loose backup by project ID · " + kind, () => {
    for (const length of [12, 160, 161, 180]) for (const reverse of [true, false]) {
        const p = M.project("P".repeat(length)), name = files.suiteLabel(p.name);
        M.apply(p, { type: "import", data: draft("psu") });
        review(p);
        const single = kind === "backup" ? file(M.record(p), "psu.review.json", "backup") : file(draft("psu"), "psu.json");
        const peer = { ...world().file(), suites: [{ id: "s1", name }], entries: { [name + ".json"]: M.record(p) } };
        const input = () => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(peer))) });
        const w = world();
        const r = w.load(reverse ? [input(), single] : [single, input()]);
        assert.equal(r.problems.length, 1);
        assert.deepEqual(r.without, []);
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        for (let retry = 0; retry < 2; retry++) {
            assert.deepEqual(restored.load([input()]).problems, []);
            assert.equal(restored.col.suites.length, 1);
            assert.deepEqual(approvedSuites(restored), [kind === "draft" && !reverse ? "psu" : name]);
        }
    }
});
for (const bad of ["draft", "backup", "named backup"])
test("fresh loose entries use the listed ID after rejecting a damaged competitor · " + bad, () => {
    for (const reverse of [false, true]) for (const secondary of [false, true]) {
        const w = world(), p = M.project("Supply");
        if (secondary) M.apply(p, { type: "import", data: draft("core") });
        M.apply(p, { type: "import", data: draft("psu") });
        review(p, p.tests.find((t) => t.key.startsWith("psu/")).id);
        const peer = { ...w.file(), suites: [{ id: "psu", name: "Bench" }] };
        const input = (entries) => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, entries }))) });
        const invalid = bad === "draft" ? { ...draft("psu"), tests: null }
            : { ...M.record(p), name: bad === "named backup" ? "Bench" : "Bad", events: [...p.events, {}] };
        const entries = [M.record(p), invalid];
        const r = w.load([input(reverse ? entries.reverse() : entries)]);
        assert.equal(r.problems.length, 1);
        assert.deepEqual(r.without, []);
        assert.deepEqual(w.col.suites.map((s) => [s.id, s.name]), [["psu", "Bench"]]);
        assert.deepEqual(approvedSuites(w), ["Bench"]);
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        assert.deepEqual(approvedSuites(restored), ["Bench"]);
        const retry = restored.load([input([draft("psu", (d) => d.tests[0].configuration = "Revised")])]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, []);
        assert.equal(restored.col.suites.length, 1);
        assert.deepEqual(approvedSuites(restored), []);
    }
});
for (const kind of ["name", "hint", "two names", "clash"])
test("a damaged loose entry cannot change the placement of a signed backup · " + kind, () => {
    for (const reverse of [false, true]) for (const secondary of [false, true]) {
        const p = M.project("Supply");
        if (secondary) M.apply(p, { type: "import", data: draft("core") });
        M.apply(p, { type: "import", data: draft("psu") });
        review(p, p.tests.find((t) => t.key.startsWith("psu/")).id);
        const hint = kind === "hint";
        const suites = hint ? [{ id: "slot", name: "Bench", source: "psu" }]
            : [{ id: "psu", name: "Bench" }, { id: "aux", name: "Supply" }];
        const peer = { ...world().file(), suites };
        const input = (entries) => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, entries }))) });
        const invalid = kind === "two names" ? { ...M.record(p), name: "Bench", events: [...p.events, {}] }
            : { ...draft("psu"), tests: null };
        const entries = [M.record(p), invalid];
        const payload = (items) => kind === "clash" ? Object.fromEntries(items.map((item) =>
            [item === invalid ? "Supply.json" : "Bench.json", item])) : items;
        const control = world(), w = world();
        const clean = control.load([input(payload([entries[0]]))]);
        const r = w.load([input(payload(reverse ? entries.reverse() : entries))]);
        assert.equal(r.problems.length, 1);
        assert.deepEqual(r.without, hint ? [] : ["Supply"]);
        assert.deepEqual(r.without, clean.without);
        assert.deepEqual(approvedSuites(w), ["Bench"]);
        assert.deepEqual(approvedSuites(w), approvedSuites(control));
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        assert.deepEqual(approvedSuites(restored), ["Bench"]);
        const retry = restored.load([input([draft("psu", (d) => d.tests[0].configuration = "Revised")])]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, r.without);
        assert.equal(restored.col.suites.length, suites.length);
        assert.deepEqual(approvedSuites(restored), []);
    }
});
for (const backup of [false, true])
test("a listed reference survives rejection of another dictionary entry · backup " + backup, () => {
    for (const reverse of [true, false]) for (const ref of ["psu", "entry.json", "Supply.project.json"]) {
        const w = world(), p = M.project("Supply");
        M.apply(p, { type: "import", data: draft("psu") });
        review(p);
        const input = (entries) => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify({
            ...w.file(), suites: [{ id: "r1", name: "Bench", draft: ref }], entries: Object.fromEntries(entries),
        }))) });
        const entries = [[ref, backup ? M.record(p) : draft("psu")], ["psu-old", { ...draft("psu"), tests: null }]];
        const r = w.load([input(reverse ? entries.reverse() : entries)]);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /tests/);
        assert.deepEqual(r.without, []);
        assert.deepEqual(w.col.suites.map((s) => [s.id, s.name]), [["r1", "Bench"]]);
        assert.deepEqual(approvedSuites(w), backup ? ["Bench"] : []);
        const retry = w.load([input([[ref, draft("psu", (d) => d.tests[0].configuration = "Revised")]])]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, []);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("a matching suite ID precedes a competing reference to a generated filename", () => {
    const p = M.project("Supply"), label = "Supply.project.json";
    M.apply(p, { type: "import", data: draft("psu") });
    review(p);
    for (const id of ["psu", label]) {
        const w = world(), suites = [{ id: "slot", name: "Bench", draft: label }, { id, name: "Hardware" }];
        const input = (entry) => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify({
            ...w.file(), suites, entries: { [label]: entry },
        }))) });
        const r = w.load([input(M.record(p))]);
        assert.deepEqual(r.without, ["Bench"]);
        assert.deepEqual(approvedSuites(w), ["Hardware"]);
        assert.deepEqual(r.problems.map((x) => x.file), ["Bench"]);
        const retry = w.load([input(draft("psu", (d) => d.tests[0].configuration = "Revised"))]);
        assert.deepEqual(retry.without, ["Bench"]);
        assert.deepEqual(retry.problems.map((x) => x.file), ["Bench"]);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("a signed backup with two different listed references remains independent", () => {
    const p = M.project("Bench");
    for (const key of ["core", "psu"]) M.apply(p, { type: "import", data: draft(key) });
    review(p);
    for (const reverse of [false, true]) {
        const w = world();
        const suites = [{ id: "a", name: "Control", draft: "core" }, { id: "b", name: "Supply", draft: "psu" }];
        if (reverse) suites.reverse();
        const data = { ...w.file(), suites, entries: [M.record(p)] };
        const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        assert.deepEqual(r.without.sort(), ["Control", "Supply"]);
        assert.deepEqual(approvedSuites(w), ["Bench"]);
    }
});
for (const kind of ["literal", "name", "array", "broken"])
test("an independent owner can return beside a differently identified peer listing · " + kind, () => {
    for (const empty of [true, false]) for (const reverse of [true, false]) for (const backup of [true, false]) {
        const w = world(), name = "Power supply", key = "power-supply";
        w.load([file(draft(key))]);
        review(w.project(key));
        if (empty) w.col.suites.unshift({ id: "local", name, key: null, project: null });
        const a = M.project(name), b = structuredClone(w.project(key));
        M.apply(a, { type: "import", data: draft("psu") });
        review(a);
        M.apply(b, { type: "reopen", id: 1 });
        const broken = kind === "broken", signed = kind === "literal" || kind === "array";
        const item = signed ? M.record(a) : { ...draft("psu"), ...(broken && { tests: null }) };
        const second = backup ? M.record(b) : draft(key, (d) => d.tests[0].configuration = "Changed");
        const values = [[kind === "literal" ? "slot" : "Power supply.json", item], ["second", second]];
        if (reverse) values.reverse();
        const entries = kind === "array" ? values.map(([, x]) => x) : Object.fromEntries(values);
        const peer = { ...world().file(), suites: [{ id: "slot", name }], entries };
        const input = () => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(peer))) });
        const filled = C.fill(input().data, w.col, w.projects);
        const copy = world({ ...C.read(filled.data), id: "copy" });
        for (const target of [copy, w]) {
            const result = target.load([target === copy ? file(filled.data, "copy.json", "collection") : input()]);
            assert.equal(result.problems.length, Number(broken), JSON.stringify(result.problems));
            assert.deepEqual(result.without, broken ? [name] : []);
            assert.deepEqual(target.col.suites.map((s) => [s.name, s.key]).sort(), [[name, broken ? null : "psu"], [key, key]]);
            assert.deepEqual(approvedSuites(target), signed ? [name] : []);
            if (backup) assert.deepEqual(target.project(key).events, b.events);
            else assert.equal(target.project(key).tests[0].config, "Changed");
        }
    }
});
test("a returning signed backup can reopen beside another backup occupying the listed name", () => {
    for (const array of [true, false]) for (const reverse of [true, false]) {
        const w = world(), name = "Power supply", key = "power-supply";
        const a = M.project(array ? name : "PSU"), b = M.project(key);
        M.apply(a, { type: "import", data: draft("psu") });
        M.apply(b, { type: "import", data: draft(key) });
        review(a);
        review(b);
        const peer = { ...w.file(), suites: [{ id: "slot", name }] };
        const load = () => {
            const values = [["slot", M.record(a)], ["second", M.record(b)]];
            if (reverse) values.reverse();
            const entries = array ? values.map(([, entry]) => entry) : Object.fromEntries(values);
            return w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, entries }))) }]);
        };
        assert.deepEqual(load().problems, []);
        assert.deepEqual(approvedSuites(w), [name, key]);
        M.apply(b, { type: "reopen", id: 1 });
        const r = load();
        assert.deepEqual(r.problems, []);
        assert.deepEqual(r.without, []);
        assert.deepEqual(approvedSuites(w), [name]);
    }
});
test("a loose draft with a misleading filename can be retried by its referenced ID", () => {
    const w = world();
    const suites = [{ id: "slot", name: "Bench", draft: "psu" }, { id: "aux", name: "PSU" }];
    const peer = { ...w.file(), suites };
    const input = (entries) => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, entries }))) });
    const conflict = w.load([input({ "Bench.json": draft("psu") })]);
    assert.match(conflict.problems[0].message, /file name fits “Bench” but its contents fit “PSU”/);
    assert.deepEqual(conflict.without, ["Bench", "PSU"]);
    const retry = w.load([input([draft("psu")])]);
    assert.deepEqual(retry.problems, []);
    assert.deepEqual(retry.without, ["PSU"]);
    assert.deepEqual(w.col.suites.map((s) => s.key), ["psu", null]);
});
for (const kind of ["array", "name", "stem"])
test("a damaged exact match keeps its listing ahead of a similar name · " + kind, () => {
    for (const reverse of [true, false]) {
        const p = M.project("Power supply"), w = world();
        M.apply(p, { type: "import", data: draft("psu") });
        review(p);
        const peer = { ...w.file(), suites: [{ id: kind === "stem" ? "psu" : "s1", name: p.name }] };
        const input = (broken) => {
            const item = kind === "name" ? { ...draft("psu"), ...(broken && { tests: null }) } :
                { ...M.record(p), ...(broken && { events: null }) };
            const values = [[kind === "stem" ? "psu.json" : "Power supply.json", item], ["second", draft("power-supply")]];
            if (reverse) values.reverse();
            const entries = kind === "array" ? values.map(([, x]) => x) : Object.fromEntries(values);
            return { file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, entries }))) };
        };
        for (const broken of [true, true, false, false]) {
            const r = w.load([input(broken)]);
            assert.deepEqual(r.without, broken ? [p.name] : []);
            assert.equal(r.problems.length, Number(broken), JSON.stringify(r.problems));
            assert.deepEqual(w.col.suites.map((s) => s.key), [broken ? null : "psu", "power-supply"]);
            assert.deepEqual(approvedSuites(w), broken || kind === "name" ? [] : [p.name]);
        }
    }
});
for (const field of ["files", "records", "batch"])
test("a damaged item keeps its key even when the healthy backup is in another dictionary · " + field, () => {
    for (const kind of ["draft", "backup", "null", "stem", "truncated", "empty", "wrapped", "list", "flag", "number", "events", "tests"])
    for (const reverse of [false, true]) for (const byId of [true, false]) {
        const p = M.project("Supply"), q = M.project("Intended"), w = world();
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        M.apply(q, { type: "import", data: draft("psu") });
        const suites = [byId ? { id: "intended", name: p.name } : { id: "slot", name: p.name, source: "intended" }];
        const peer = { ...w.file(), suites };
        const input = (broken) => {
            const value = kind === "backup" ? M.record(q) : draft("psu");
            if (broken) delete value.format;
            const invalid = { empty: {}, null: null, truncated: "{", wrapped: { data: draft("psu") },
                list: [draft("psu")], flag: false, number: 0, events: { events: [] }, tests: { tests: [] } };
            const intended = broken && Object.hasOwn(invalid, kind) ? invalid[kind] : reverse ? JSON.stringify(value) : value;
            const records = broken && kind === "stem" ? { "intended.json": null } : { intended }, backups = [M.record(p)];
            const extra = reverse ? { backups, [field]: records } : { [field]: records, backups };
            return { file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, ...extra }))) };
        };
        const r = w.load([input(true)]);
        assert.deepEqual(r.without, ["Supply"]);
        assert.match(r.problems[0].message, /cannot read/);
        if (byId) assert.ok(r.problems[0].message.includes(field + (kind === "stem" ? "[intended.json]" : "[intended]")));
        assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        const retry = restored.load([input(false)]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, []);
        assert.deepEqual(restored.col.suites.map((s) => s.key), ["psu", "core"]);
        assert.deepEqual(approvedSuites(restored), ["Supply [core]"]);
    }
});
test("unreadable containers keep their outer suite key on retry", () => {
    const fragment = '{"format":"procedure-review/1","project":"psu"';
    const intended = M.project("Other");
    M.apply(intended, { type: "import", data: draft("psu") });
    for (const entry of ["{'format': 'procedure-review/1', 'project': 'psu'}", "{project: 'psu', tests: []}",
        { data: "{'format': 'procedure-review/1'}" }, { data: fragment }, [fragment], { draft: draft("psu") }, { backup: M.record(intended) },
        { project: M.record(intended) }, { data: [{ draft: fragment }] }, { payload: draft("psu") },
        { data: JSON.stringify([JSON.stringify(draft("psu"))]).slice(0, -3) }])
    for (const table of [null, "batch"]) for (const byId of [false, true]) for (const reverse of [false, true]) {
        const w = world(), p = M.project("Supply");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const row = byId ? { id: "intended", name: p.name } : { id: "slot", name: p.name, source: "intended" };
        const peer = { ...w.file(), suites: [row] };
        for (const bad of [true, false]) {
            const raw = { intended: bad ? entry : draft("psu") };
            const fields = table ? { [table]: raw } : raw, backups = [M.record(p)];
            const extra = reverse ? { backups, ...fields } : { ...fields, backups };
            const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, ...extra }))) }]);
            assert.deepEqual(r.without, bad ? [p.name] : []);
            assert.equal(r.problems.length, Number(bad));
            assert.deepEqual(w.col.suites.map((s) => s.key), [bad ? null : "psu", "core"]);
            assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
        }
    }
});
test("a top-level record keeps its explicit key beside a signed namesake", () => {
    for (const start of ["healthy", "missing format", "", null, "{}", "{", false, { events: [] }, { tests: [] },
        { data: draft("psu") }, { data: draft("psu"), filename: "psu.json" }, [draft("psu")],
        { data: draft("psu"), note: "v1" }, [draft("psu"), draft("psu2")],
        { data: { project: "psu", tests: [] } }, [{ project: "psu", tests: [] }]])
    for (const reverse of [true, false]) for (const id of [true, false]) {
        const w = world(), p = M.project("Supply");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const row = id ? { id: "intended", name: p.name } : { id: "slot", name: p.name, source: "intended" };
        const peer = { ...w.file(), suites: [row] };
        let target = w;
        for (const bad of start === "healthy" ? [false] : [true, false]) {
            const intended = bad && start !== "missing format" ? start : draft("psu"), backups = [M.record(p)];
            if (bad && start === "missing format") delete intended.format;
            const fields = reverse ? { intended, backups } : { backups, intended };
            const r = target.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, ...fields }))) }]);
            assert.deepEqual(r.without, bad ? [p.name] : []);
            assert.equal(r.problems.length, Number(bad));
            assert.deepEqual(target.col.suites.map((s) => s.key), [bad ? null : "psu", "core"]);
            assert.deepEqual(approvedSuites(target), ["Supply [core]"]);
            if (bad) {
                target = world();
                target.load([file(w.file(), "saved.json", "collection")]);
                assert.deepEqual(approvedSuites(target), ["Supply [core]"]);
            }
        }
    }
});
for (const [first, second] of [["project", "tests"], ["name", "events"]])
test("literal " + first + " and " + second + " keys stay separate entries beside a signed namesake", () => {
    for (const table of ["entries", "batch"]) for (const reverse of [false, true]) for (const sibling of [false, true]) {
        const w = world(), p = M.project("Supply");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const suites = [{ id: first, name: "A" }, { id: second, name: sibling ? "B" : p.name }];
        const pairs = [[first, JSON.stringify(draft("a"))], [second, draft(sibling ? "b" : "psu")]];
        if (sibling) {
            suites.push({ id: "slot", name: p.name });
            pairs.push(["slot", draft("psu")]);
        }
        const peer = { ...w.file(), suites, backups: [M.record(p)] };
        const entries = Object.fromEntries(reverse ? pairs.reverse() : pairs);
        const open = (values) => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, [table]: values }))) });
        for (const [id] of pairs) assert.throws(() => open({ ...entries, [id]: { format: "procedure-review/2" } }), /newer/);
        assert.deepEqual(w.load([open(entries)]).problems, []);
        const saved = world();
        saved.load([file(w.file(), "saved.json", "collection")]);
        for (const target of [w, saved]) {
            assert.deepEqual(target.col.suites.map((s) => s.key), sibling ? ["a", "b", "psu", "core"] : ["a", "psu", "core"]);
            assert.deepEqual(approvedSuites(target), ["Supply [core]"]);
        }
    }
});
for (const [first, second] of [["project", "tests"], ["name", "events"]])
test("unreadable literal " + first + " and " + second + " keys reserve both listings through retry", () => {
    const cut = JSON.stringify(draft("a")).slice(0, -1);
    for (const table of ["entries", "batch"]) for (const reverse of [false, true])
    for (const [a, b] of [["", null], ["", ""], [cut, ""], [cut, [draft("psu")]],
        ["", { project: "psu", tests: 2 }], [JSON.stringify([draft("a")]), { data: draft("psu") }]]) {
        const w = world(), p = M.project("Supply");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const suites = [{ id: first, name: "A" }, { id: second, name: p.name }];
        const peer = { ...w.file(), suites, backups: [M.record(p)] };
        const open = (x, y) => {
            const pairs = [[first, x], [second, y]];
            const data = { ...peer, [table]: Object.fromEntries(reverse ? pairs.reverse() : pairs) };
            return { file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) };
        };
        const r = w.load([open(a, b)]);
        assert.deepEqual(r.without, ["A", p.name]);
        for (const [name, key] of [["A", first], [p.name, second]])
            assert.ok(r.problems.find((x) => x.file === name)?.message.includes(table + "[" + key + "]"));
        assert.deepEqual(w.col.suites.map((s) => s.key), [null, null, "core"]);
        assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
        const saved = world();
        saved.load([file(w.file(), "saved.json", "collection")]);
        assert.deepEqual(saved.load([open(JSON.stringify(draft("a")), draft("psu"))]).problems, []);
        assert.deepEqual(saved.col.suites.map((s) => s.key), ["a", "psu", "core"]);
        assert.deepEqual(approvedSuites(saved), ["Supply [core]"]);
    }
});
for (const [first, second] of [["project", "tests"], ["name", "events"]])
test("damaged cells using suite names " + first + " and " + second + " keep sign-offs separate", () => {
    for (const reverse of [false, true]) for (const truncated of [false, true]) {
        const w = world(), p = M.project(second);
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const suites = [{ id: "s1", name: first }, { id: "s2", name: second }];
        const peer = { ...w.file(), suites, backups: [M.record(p)] };
        const open = (broken) => {
            const pairs = [first, second].map((name) => [name, broken ?
                (truncated ? JSON.stringify(draft(name)).slice(0, -1) : "") : draft(name)]);
            const entries = Object.fromEntries(reverse ? pairs.reverse() : pairs);
            return { file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, entries }))) };
        };
        const r = w.load([open(true)]);
        assert.deepEqual(r.without, [first, second]);
        assert.deepEqual(approvedSuites(w), [second + " [core]"]);
        assert.deepEqual(w.load([open(false)]).problems, []);
        assert.deepEqual(w.col.suites.map((s) => s.key), [first, second, "core"]);
        assert.deepEqual(approvedSuites(w), [second + " [core]"]);
    }
});
test("a record missing its marker retains its own draft ID alongside literal field keys", () => {
    for (const reverse of [false, true])
    for (const backup of [false, true]) for (const key of [null, ...(backup ? ["events", "name"] : ["tests", "project"])]) {
        const w = world(), p = M.project("Supply"), intended = M.project("Intended");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        M.apply(intended, { type: "import", data: draft("psu") });
        const entries = backup ? M.record(intended) : draft("psu");
        delete entries.format;
        const suites = [{ id: "slot", name: p.name, source: "psu" }];
        if (key) suites.push({ id: key, name: "Other" });
        if (reverse) suites.reverse();
        const peer = { ...w.file(), suites, backups: [M.record(p)] };
        const open = (entries) => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, entries }))) });
        const r = w.load([open(entries)]);
        assert.deepEqual(r.without, suites.map((s) => s.name));
        assert.deepEqual(r.problems.map((x) => x.file), r.without);
        assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
        const copy = world();
        copy.load([file(w.file(), "saved.json", "collection")]);
        const corrected = { slot: draft("psu"), ...(key && { [key]: draft("other") }) };
        assert.deepEqual(copy.load([open(corrected)]).problems, []);
        assert.deepEqual(copy.col.suites.map((s) => s.key), [...suites.map((s) => s.id === "slot" ? "psu" : "other"), "core"]);
        assert.deepEqual(approvedSuites(copy), ["Supply [core]"]);
    }
});
test("a damaged top-level review keeps its literal key even when the key names a table", () => {
    const bad = draft("expected");
    delete bad.format;
    for (const field of ["entries", "drafts", "projects", "files", "records", "backups"])
    for (const byId of [true, false]) for (const reverse of [false, true])
    for (const item of [{ project: "expected", tests: 2 }, { data: bad }, bad]) {
        const w = world(), p = M.project("Supply");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const row = byId ? { id: field, name: p.name } : { id: "slot", name: p.name, draft: field };
        const suites = [row];
        if (item === bad) suites.push({ id: "tests", name: "Other" });
        if (reverse) suites.reverse();
        const peer = { ...w.file(), suites, signed: [M.record(p)] };
        const open = (value) => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, [field]: value }))) });
        const r = w.load([open(item)]);
        assert.ok(r.without.includes(p.name), field);
        assert.ok(r.problems.find((x) => x.file === p.name)?.message.includes(field));
        assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
        const copy = world();
        copy.load([file(w.file(), "saved.json", "collection")]);
        const retry = copy.load([open(draft("expected"))]);
        assert.deepEqual(retry.problems, []);
        assert.equal(copy.col.suites.find((s) => s.name === p.name).key, "expected");
        assert.deepEqual(approvedSuites(copy), ["Supply [core]"]);
    }
});
test("legacy custom tables with exact suite keys still load through a shared source or suite ID", () => {
    for (const shared of [false, true]) for (const reverse of [false, true])
    for (const shape of ["keys", "filenames", "array"]) {
        const w = world(), ref = shared ? { source: "batch" } : {};
        const suites = [{ id: "meter", name: "Meter", ...ref }, { id: "psu", name: "Supply", ...ref }];
        if (!shared) suites.push({ id: "batch", name: "Batch" });
        const peer = { ...w.file(), level: 2, suites, drafts: shared ? [] : [draft("batch")] };
        const load = (change) => {
            const cells = [["meter", draft("meter")], ["psu", draft("psu", change)]];
            if (reverse) cells.reverse();
            const batch = shape === "array" ? cells.map(([, value]) => value) :
                Object.fromEntries(cells.map(([id, value]) => [shape === "keys" ? id : id + ".json", value]));
            const data = files.open(Buffer.from(JSON.stringify({ ...peer, batch })), M.readable);
            const r = w.load([{ file: "older.json", ...data }]);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(r.without, []);
            assert.deepEqual(w.col.suites.map((s) => s.key), suites.map((s) => s.id));
        };
        load();
        review(w.project("Meter"));
        review(w.project("Supply"));
        load((d) => (d.tests[0].configuration = "new load"));
        assert.deepEqual(approvedSuites(w), ["Meter"]);
        const copy = world();
        assert.deepEqual(copy.load([file(w.file(), "saved.json", "collection")]).problems, []);
        assert.deepEqual(approvedSuites(copy), ["Meter"]);
        assert.equal(copy.project("Supply").tests[0].config, "new load");
    }
});
test("a custom source shared by ordinal suite IDs accepts direct drafts by name", () => {
    for (const shape of ["array", "names", "ids", "filenames"]) for (const reverse of [false, true]) {
        const w = world();
        const suites = [{ id: "s1", name: "Meter", source: "batch" }, { id: "s2", name: "PSU", source: "batch" }];
        const peer = { ...w.file(), level: 2, suites };
        const load = (change) => {
            const records = [draft("meter"), draft("psu", change)];
            if (reverse) records.reverse();
            const key = (id) => shape === "names" ? (id === "psu" ? "PSU" : "Meter") :
                shape === "filenames" ? id + ".json" : id;
            const batch = shape === "array" ? records : Object.fromEntries(records.map((x) => [key(x.project), x]));
            const opened = files.open(Buffer.from(JSON.stringify({ ...peer, batch })), M.readable);
            const r = w.load([{ file: "legacy.json", ...opened }]);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(r.without, []);
            assert.deepEqual(w.col.suites.map((s) => s.key), ["meter", "psu"]);
        };
        load();
        review(w.project("Meter"));
        review(w.project("PSU"));
        load((d) => (d.tests[0].configuration = "new load"));
        assert.deepEqual(approvedSuites(w), ["Meter"]);
    }
});
test("custom sources with one referring row accept identifiable records independently", () => {
    for (const shape of ["array", "filenames", "names", "keys"]) for (const ordinal of [false, true])
    for (const size of [1, 2]) for (const reverse of [false, true]) {
        const w = world(), ids = ["meter", "psu"].slice(0, size);
        const suites = ids.map((id, i) => ({ id: ordinal ? "s" + i : id,
            name: i ? "PSU" : "Meter", ...(!i && { source: "batch" }) }));
        const peer = { ...w.file(), level: 2, suites };
        const load = (change) => {
            const cells = ids.map((id, i) => [shape === "filenames" ? id + ".json" :
                shape === "names" ? suites[i].name : id, draft(id, i ? undefined : change)]);
            if (reverse) cells.reverse();
            const batch = shape === "array" ? cells.map(([, item]) => item) : Object.fromEntries(cells);
            const opened = files.open(Buffer.from(JSON.stringify({ ...peer, batch })), M.readable);
            const r = w.load([{ file: "older.json", ...opened }]);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(r.without, []);
            assert.deepEqual(w.col.suites.map((s) => s.key), ids);
        };
        load();
        review(w.project("Meter"));
        if (size > 1) review(w.project("PSU"));
        load((d) => (d.tests[0].configuration = "new load"));
        assert.equal(w.project("Meter").tests[0].config, "new load");
        assert.deepEqual(approvedSuites(w), size > 1 ? ["PSU"] : []);
    }
});
test("legacy tables recognize explicit project references independently of suite IDs and names", () => {
    for (const ref of ["draft", "source"]) for (const reverse of [false, true])
    for (const shape of ["array", "filename", "neutral", "single array", "single filename"]) {
        const w = world(), single = shape.startsWith("single");
        const suites = single ? [{ id: "s1", name: "Supply", source: "batch", draft: "psu" }] :
            [{ id: "s1", name: "Supply", [ref]: "psu" }, { id: "s2", name: "Meter", [ref]: "dmm" }];
        if (!single) suites.push({ id: "batch", name: "Batch" });
        const peer = { ...w.file(), level: 2, suites, drafts: single ? [] : [draft("batch")] };
        const load = (change) => {
            const items = [draft("psu", change)];
            if (!single) items.push(draft("dmm"));
            if (reverse) items.reverse();
            const batch = shape.endsWith("array") ? items : Object.fromEntries(items.map((item, i) =>
                [shape === "neutral" ? "ab"[i] : item.project + ".json", item]));
            const opened = files.open(Buffer.from(JSON.stringify({ ...peer, batch })), M.readable);
            const r = w.load([{ file: "legacy.json", ...opened }]);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(r.without, []);
            assert.deepEqual(w.col.suites.map((s) => s.key), single ? ["psu"] : ["psu", "dmm", "batch"]);
        };
        load();
        review(w.project("Supply"));
        if (!single) review(w.project("Meter"));
        load((d) => (d.tests[0].configuration = "revised"));
        assert.equal(w.project("Supply").tests[0].config, "revised");
        assert.deepEqual(approvedSuites(w), single ? [] : ["Meter"]);
    }
});
test("explicit cell references survive a custom table named after an unrelated suite", () => {
    for (const ref of ["source", "draft"]) for (const reverse of [false, true])
    for (const broken of [0, 1, 2]) {
        const w = world(), p = M.project("Meter");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const suites = [{ id: "s1", name: p.name, [ref]: "meter.json" },
            { id: "s2", name: "PSU", [ref]: "psu.json" }, { id: "batch", name: "Batch" }];
        const peer = { ...w.file(), level: 2, suites, drafts: [draft("batch")], signed: [M.record(p)] };
        const load = (target, bad, change) => {
            const pairs = [["meter.json", bad ? "{" : draft("meter")], ["psu.json", bad === 2 ? null : draft("psu", change)]];
            const batch = Object.fromEntries(reverse ? pairs.reverse() : pairs);
            const opened = files.open(Buffer.from(JSON.stringify({ ...peer, batch })), M.readable);
            const r = target.load([{ file: "older.json", ...opened }]);
            assert.deepEqual(target.col.suites.map((s) => s.key), [bad ? null : "meter", bad === 2 ? null : "psu", "batch", "core"]);
            assert.deepEqual(r.without, [p.name, "PSU"].slice(0, bad));
            assert.deepEqual(r.problems.map((x) => x.file), r.without);
            assert.deepEqual(approvedSuites(target), ["Meter [core]"]);
        };
        load(w, broken);
        const copy = world();
        assert.deepEqual(copy.load([file(w.file(), "saved.json", "collection")]).problems, []);
        assert.deepEqual(approvedSuites(copy), ["Meter [core]"]);
        if (broken !== 2) review(copy.project("PSU"));
        load(copy, 0, (d) => (d.tests[0].configuration = "new load"));
        assert.equal(copy.project("PSU").tests[0].config, "new load");
    }
});
test("a top-level reference is not also a reference to a wrapper property", () => {
    for (const key of ["data", "draft"]) for (const reverse of [false, true]) {
        const w = world(), p = M.project("Supply");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const suites = [{ id: "s1", name: p.name, source: "custom" }, { id: "s2", name: "Other", source: key }];
        const peer = { ...w.file(), suites, signed: [M.record(p)] };
        for (const broken of [true, false]) {
            const custom = broken ? { [key]: draft("psu") } : draft("psu");
            const fields = reverse ? { custom, [key]: draft("other") } : { [key]: draft("other"), custom };
            const opened = files.open(Buffer.from(JSON.stringify({ ...peer, ...fields })));
            const r = w.load([{ file: "wrapper.json", ...opened }]);
            assert.deepEqual(w.col.suites.map((s) => s.key), [broken ? null : "psu", "other", "core"]);
            assert.deepEqual(r.without, broken ? [p.name] : []);
            assert.deepEqual(r.problems.map((x) => x.file), r.without);
            assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
        }
    }
});
for (const keyed of [true, false])
test("custom table with an unrelated outer ID preserves " + (keyed ? "suite keys" : "referenced field names"), () => {
    const wrapped = draft("dmm-cal"), cut = JSON.stringify(wrapped).slice(0, -1);
    for (const keys of [["project", "tests"], ["name", "events"], ["s1", "s2"], ["meter", "psu"]])
    for (const reverse of [false, true]) for (const bad of [cut, "{", "", null, false,
        { data: wrapped }, [wrapped], { project: "rack", tests: 2, data: [wrapped] }]) {
        const w = world(), p = M.project("Meter");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const suites = keys.map((key, i) => ({ name: i ? "PSU" : p.name, ...(keyed ? { id: key } : { id: "row" + i, source: key }) }));
        suites.push({ id: "batch", name: "Batch" });
        const peer = { ...w.file(), level: 2, suites, drafts: [draft("batch")], signed: [M.record(p)] };
        const load = (target, broken, change) => {
            const pairs = [[keys[0], broken ? bad : draft("dmm-cal")], [keys[1], broken ? bad : draft("power-out", change)]];
            const batch = Object.fromEntries(reverse ? pairs.reverse() : pairs);
            const opened = files.open(Buffer.from(JSON.stringify({ ...peer, batch })), M.readable);
            const r = target.load([{ file: "older.json", ...opened }]);
            assert.deepEqual(target.col.suites.map((s) => s.key), [broken ? null : "dmm-cal", broken ? null : "power-out", "batch", "core"]);
            assert.deepEqual(r.without, broken ? [p.name, "PSU"] : []);
            assert.deepEqual(r.problems.map((x) => x.file), r.without);
            assert.deepEqual(approvedSuites(target), ["Meter [core]"]);
        };
        load(w, true);
        const copy = world();
        assert.deepEqual(copy.load([file(w.file(), "saved.json", "collection")]).problems, []);
        assert.deepEqual(approvedSuites(copy), ["Meter [core]"]);
        load(copy, false);
        review(copy.project("PSU"));
        load(copy, false, (d) => (d.tests[0].configuration = "revised"));
        assert.equal(copy.project("PSU").tests[0].config, "revised");
        load(world(), false);
    }
});
test("a draft fragment reserves its surviving project ID under an arbitrary key", () => {
    const d = draft("dmm-cal");
    for (const array of [true, false]) for (const reverse of [true, false]) for (const encoded of [true, false]) {
        const w = world(), p = M.project("Meter");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const peer = { ...w.file(), suites: [{ id: "s1", name: p.name, draft: d.project }] };
        for (const broken of [true, false]) {
            const item = broken ? { project: d.project, sources: d.sources, generator: d.generator } : d;
            const pair = [["one", encoded ? JSON.stringify(item) : item], ["two", M.record(p)]];
            if (reverse) pair.reverse();
            const entries = array ? pair.map(([, x]) => x) : Object.fromEntries(pair);
            const opened = files.open(Buffer.from(JSON.stringify({ ...peer, entries })), M.readable);
            const r = w.load([{ file: "legacy.json", ...opened }]);
            assert.deepEqual(approvedSuites(w), ["Meter [core]"]);
            assert.deepEqual(w.col.suites.map((s) => s.key), [broken ? null : "dmm-cal", "core"]);
            assert.deepEqual(r.without, broken ? [p.name] : []);
            assert.deepEqual(r.problems.map((x) => x.file), r.without);
        }
    }
});
test("a fragment beside a keyed draft keeps its place without sharing a sign-off", () => {
    const d = draft("dmm-cal");
    for (const fragment of [{ tests: d.tests }, { events: [] }, { project: d.project, sources: d.sources, generator: d.generator },
        { tests: [] }, { project: null, tests: [] }, JSON.stringify({ tests: d.tests }), { tests: null },
        { events: M.record(signedManual("Meter")).events }, { name: null, events: [] }, { events: null },
        { data: { tests: d.tests } }, [{ tests: null }], { draft: { events: [] } }, { data: '{"tests":null}' },
        { tests: JSON.stringify(d.tests) }, { events: ['{"cmd":'] }, { tests: ['{"id":"t1"}'] },
        { data: { project: d.project, sources: d.sources, generator: d.generator } }])
    for (const supplied of [true, false]) for (const reverse of [false, true]) {
        const w = world(), p = M.project("Meter");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const suites = [{ id: "s1", name: p.name }, { id: "s2", name: "PSU" }, { id: "batch", name: "Batch" }];
        const peer = { ...w.file(), suites, drafts: supplied ? [draft("batch")] : [], signed: [M.record(p)] };
        for (const broken of [true, false]) {
            const pairs = [["s1", broken ? fragment : d], ["s2", draft("power-out")]];
            const batch = Object.fromEntries(reverse ? pairs.reverse() : pairs);
            const opened = files.open(Buffer.from(JSON.stringify({ ...peer, batch })), M.readable);
            const r = w.load([{ file: "legacy.json", ...opened }]);
            assert.deepEqual(approvedSuites(w), ["Meter [core]"]);
            assert.deepEqual(w.col.suites.map((s) => s.key), [broken ? null : "dmm-cal", "power-out", supplied ? "batch" : null, "core"]);
            if (broken) assert.ok(r.problems.some((x) => x.file === p.name && x.message.includes("batch[s1]")));
        }
    }
});
test("a wrapped fragment under a literal suite key keeps a separate sign-off independent", () => {
    for (const fragment of [[{ tests: null }], { data: { tests: null } }, { data: ['{"events":[]}'] }]) {
        const w = world(), p = M.project("Meter");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const peer = { ...w.file(), suites: [{ id: "s1", name: p.name }], signed: [M.record(p)] };
        for (const broken of [true, false]) {
            const data = { ...peer, s1: broken ? fragment : draft("dmm-cal") };
            const r = w.load([{ file: "legacy.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) }]);
            assert.deepEqual(approvedSuites(w), ["Meter [core]"]);
            assert.deepEqual(w.col.suites.map((s) => s.key), [broken ? null : "dmm-cal", "core"]);
            assert.deepEqual(r.without, broken ? ["Meter"] : []);
            assert.deepEqual(r.problems.map((x) => x.file), r.without);
        }
    }
});
test("a blank beside a keyed draft cannot give its suite a signed namesake", () => {
    for (const supplied of [true, false]) for (const blank of [null, false, "", 0]) for (const reverse of [false, true]) {
        const w = world(), p = M.project("Meter");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const suites = [{ id: "s1", name: p.name }, { id: "s2", name: "PSU" }, { id: "batch", name: "Batch" }];
        const peer = { ...w.file(), suites, drafts: supplied ? [draft("batch")] : [], signed: [M.record(p)] };
        for (const broken of [true, false]) {
            const pairs = [["s1", broken ? blank : draft("dmm-cal")], ["s2", draft("power-out")]];
            const batch = Object.fromEntries(reverse ? pairs.reverse() : pairs);
            const opened = files.open(Buffer.from(JSON.stringify({ ...peer, batch })));
            const r = w.load([{ file: "legacy.json", ...opened }]);
            assert.deepEqual(approvedSuites(w), ["Meter [core]"]);
            assert.deepEqual(w.col.suites.map((s) => s.key), [
                broken ? null : "dmm-cal", broken && !supplied ? null : "power-out", supplied ? "batch" : null, "core",
            ]);
            assert.deepEqual(r.without, supplied ? (broken ? [p.name] : []) : (broken ? [p.name, "PSU", "Batch"] : ["Batch"]));
        }
    }
});
for (const shape of ["draft", "backup", "conflicting", "entry", "packed and loose", "two loose", "two referenced",
    "exact names", "similar names", "file names", "lowercase file names", "backup names"])
test("an invalid listed record cannot take separate decisions by name · " + shape, () => {
    const embedded = shape.endsWith(" names") ? ["inside", "shared", "shared reversed"] : [];
    for (const route of ["first", "last", "later", "reopened", "target", ...embedded]) {
        let w = world();
        const p = M.project("Meter");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const peer = w.file();
        const duplicateName = shape === "exact names" ? "Meter" : shape === "similar names" ? "meter" : null;
        const manifest = (broken) => {
            const d = draft("dmm-cal");
            const row = { id: shape === "two loose" ? d.project : "s1", name: "Meter" };
            const data = { ...peer, suites: [row] };
            if (!broken) row.draft = d;
            else if (shape === "draft") row.draft = { ...d, tests: [] };
            else if (shape === "backup") row.project = { ...M.record(p), events: [{}] };
            else if (shape === "conflicting") Object.assign(row, { draft: d, backup: draft("other") });
            else if (shape === "packed and loose") {
                row.draft = d;
                data.entries = { "update.json": d };
            } else if (shape === "two loose" || shape === "two referenced") {
                if (shape === "two referenced") row.source = d.project;
                data.entries = [d, d];
            } else if (shape === "file names") data.entries = { "Meter.json": d, "Meter.draft.json": d };
            else if (shape === "lowercase file names") data.entries = { "meter.json": d, "meter.draft.json": d };
            else if (shape === "backup names") {
                const other = M.project("meter");
                M.apply(other, { type: "import", data: d });
                data.entries = [M.record(other), M.record(other)];
            } else if (duplicateName) {
                const other = draft(duplicateName);
                data.entries = [other, other];
            } else data.entries = { s1: { ...d, tests: null } };
            if (route === "inside" && broken) data.backups = [M.record(p)];
            if (route.startsWith("shared") && broken) {
                row.source = "entries";
                const records = [...Object.entries(data.entries), ["Meter.project.json", M.record(p)]];
                if (route === "shared reversed") records.reverse();
                data.entries = Array.isArray(data.entries) ? records.map(([, item]) => item) : Object.fromEntries(records);
            }
            return { file: "legacy.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) };
        };
        const backup = file(M.record(p), "Meter.project.json", "backup");
        const r = w.load(route === "first" ? [backup, manifest(true)] :
            route === "last" ? [manifest(true), backup] : [manifest(true)]);
        assert.ok(r.problems.some((x) => x.file === p.name || x.file === "s1" ||
            x.message.includes("more than one draft or backup for project ID " + (duplicateName ?? "dmm-cal"))), JSON.stringify(r.problems));
        if (shape === "packed and loose" || shape === "two loose" || shape === "exact names" || shape === "file names")
            assert.ok(r.problems.some((x) => x.message.includes("“Meter”")));
        if (route === "target") {
            assert.deepEqual(w.load([backup], 0).problems, []);
            assert.deepEqual(approvedSuites(w), ["Meter"]);
            assert.equal(w.file().suites[0].needsDraft, undefined);
            continue;
        }
        if (route === "reopened" || route.startsWith("shared")) {
            const copy = world();
            copy.load([{ file: "saved.json", ...files.open(Buffer.from(JSON.stringify(w.file())), M.readable) }]);
            w = copy;
        }
        if (route === "reopened" || route === "later") w.load([backup]);
        assert.deepEqual(w.col.suites.map((s) => s.key), [null, "core"]);
        assert.deepEqual(approvedSuites(w), ["Meter [core]"]);
        assert.deepEqual(w.load([manifest(false)]).problems, []);
        assert.deepEqual(w.col.suites.map((s) => s.key), ["dmm-cal", "core"]);
        assert.deepEqual(approvedSuites(w), ["Meter [core]"]);
    }
});
test("a refused duplicate protects its other filename even after an explicit match", () => {
    const p = M.project("Thermal limits");
    M.apply(p, { type: "import", data: draft("core") });
    review(p);
    for (const inline of [true, false]) for (const reverse of [true, false]) {
        const w = world(), peer = w.file();
        for (const broken of [true, false]) {
            const a = { id: "s1", name: "Supply" }, b = { id: "s2", name: p.name };
            const pairs = [["Thermal_limits.json", draft(broken ? "psu" : "thermal")]];
            if (inline) a.draft = draft("psu");
            else pairs.push(["s1", draft("psu")]);
            const data = { ...peer, suites: [a, b], entries: Object.fromEntries(reverse ? pairs.reverse() : pairs) };
            if (broken) data.signed = [M.record(p)];
            const r = w.load([{ file: "old.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) }]);
            assert.deepEqual(r.without, broken ? [a.name, b.name] : []);
            if (broken) assert.ok(r.problems.some((x) => x.message.includes("“Supply”") && x.message.includes("“Thermal limits”")));
            else assert.deepEqual(r.problems, []);
            assert.deepEqual(approvedSuites(w), ["Thermal limits [core]"]);
        }
    }
});
test("a filled namesake or conflicting manual reviews cannot donate sign-offs to an empty listing", () => {
    const p = M.project("Supply");
    M.apply(p, { type: "import", data: draft("core") });
    review(p);
    for (const manual of [true, false]) for (const filled of [true, false]) for (const reverse of [true, false]) {
        const w = world(), peer = w.file(), q = signedManual("supply");
        const entries = manual ? [M.record(q), M.record(forkManual(q))] : [draft("supply"), draft("supply")];
        if (reverse) entries.reverse();
        for (const broken of [true, false]) {
            const slot = { id: "s1", name: p.name };
            const suites = filled ? [{ id: "s0", name: p.name, draft: draft("other") }, slot] : [slot];
            if (!broken) slot.draft = draft("expected");
            const data = { ...peer, suites, ...(broken && { entries, backups: [M.record(p)] }) };
            const r = w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) }]);
            assert.deepEqual(r.without, broken ? [p.name] : []);
            assert.equal(w.file().suites.find((s) => s.id === slot.id).needsDraft, broken ? true : undefined);
            assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
            if (!broken) assert.deepEqual(r.problems, []);
        }
    }
});
test("manual copies use their listed names without introducing false gaps", () => {
    const original = signedManual("Meter");
    const copy = { ...structuredClone(original), name: "Meter (copy)" };
    for (const layout of ["inline", "array", "table"]) for (const reverse of [true, false]) for (const count of [2, 200]) {
        const w = world(), suites = [{ id: "s1", name: original.name }, { id: "s2", name: copy.name }];
        for (let i = 2; i < count; i++) suites.push({ id: "other-" + i, name: "Other " + i });
        const projects = [M.record(copy)];
        if (layout === "inline") suites[0].project = M.record(original);
        else projects.push(M.record(original));
        if (reverse) projects.reverse();
        const data = { ...w.file(), suites, projects: layout === "table"
            ? Object.fromEntries(projects.map((p) => [files.saved(p.name) + ".project.json", p])) : projects };
        const r = w.load([{ file: "copy.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) }]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(r.without, suites.slice(2).map((s) => s.name));
        assert.equal(w.col.suites.length, count);
        assert.deepEqual(approvedSuites(w), [original.name, copy.name]);
        const saved = w.file(), reopened = world(C.read(saved));
        assert.ok(saved.suites.every((s) => !s.needsDraft));
        assert.deepEqual(reopened.load([file(saved, "saved.json", "collection")]).problems, []);
        const listed = reopened.col.suites.map((s) => ({ ...s, project: reopened.projects.get(s.project) }));
        const tests = C.sheets(reopened.col, listed).find((s) => s.name === "Tests").rows;
        assert.deepEqual(tests.filter((row) => row.includes("Mel")).map((row) => row[0]), [original.name, copy.name]);
    }
});
test("two manual histories listed under their own suite IDs survive a copy rename", () => {
    for (const present of [null, "s1", "s2"]) for (const empty of present ? [true, false] : [false])
    for (const reverse of [true, false]) for (const continued of [true, false]) for (const inline of [true, false]) {
        const w = world(), original = signedManual("Meter"), copy = { ...structuredClone(original), name: "PSU 2" };
        if (continued) M.apply(copy, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Check again" });
        const suites = [{ id: "s1", name: original.name }, { id: "s2", name: copy.name }];
        const entries = [["s2", M.record(copy)]];
        if (inline) suites[0].project = M.record(original);
        else entries.push(["s1", M.record(original)]);
        const data = { ...w.file(), suites, entries: Object.fromEntries(reverse ? entries.reverse() : entries) };
        if (present) {
            const partial = suites.flatMap(({ id, name }) => id === present
                ? [{ id, name, project: M.record(id === "s1" ? original : copy) }] : empty ? [{ id, name }] : []);
            assert.deepEqual(w.load([file({ ...w.file(), suites: partial }, "partial.json", "collection")]).problems, []);
        }
        const filled = C.fill(files.open(Buffer.from(JSON.stringify(data)), M.readable).data, w.col, w.projects);
        const separate = world({ ...C.read(filled.data), id: "copy" });
        const result = separate.load([file(filled.data, "copy.json", "collection")]);
        assert.deepEqual(result.problems, []);
        assert.deepEqual(result.without, []);
        const r = w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) }]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(r.without, []);
        const again = w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) }]);
        assert.deepEqual(again.problems, []);
        assert.deepEqual(again.without, []);
        const after = C.fill(files.open(Buffer.from(JSON.stringify(data)), M.readable).data, w.col, w.projects);
        const both = world({ ...C.read(after.data), id: "both" });
        assert.deepEqual(both.load([file(after.data, "both.json", "collection")]).problems, []);
        const reopened = world();
        assert.deepEqual(reopened.load([file(w.file(), "saved.json", "collection")]).problems, []);
        for (const target of [w, reopened, separate, both]) {
            assert.deepEqual(approvedSuites(target).sort(), [original.name, copy.name]);
            assert.deepEqual(target.col.suites.map((s) => [s.id, s.name]).sort(), [["s1", original.name], ["s2", copy.name]]);
            assert.deepEqual(target.project(original.name).events, original.events);
            assert.deepEqual(target.project(copy.name).events, copy.events);
        }
    }
});
test("explicit manual histories with matching names stay distinct on update and copy", () => {
    for (const route of ["keys", "top", "references"]) for (const sameLabel of [false, true]) {
        const w = world(), original = signedManual("Meter"), second = structuredClone(original);
        M.apply(second, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Second" });
        const suites = [{ id: "s1", name: "First" }, { id: "s2", name: sameLabel ? "First" : "Second" }];
        if (route === "references") for (const s of suites) s.source = "file-" + s.id;
        const records = { [suites[0].source ?? "s1"]: M.record(original), [suites[1].source ?? "s2"]: M.record(second) };
        const data = { ...w.file(), suites, ...(route === "top" ? records : { entries: records }) };
        const open = () => files.open(Buffer.from(JSON.stringify(data)), M.readable).data;
        const check = (target, input) => {
            const result = target.load([file(input, "meter.json", "collection")]);
            assert.deepEqual(result.problems, []);
            assert.deepEqual(result.without, []);
            assert.deepEqual(target.col.suites.map((s) => s.id), ["s1", "s2"]);
            assert.deepEqual(target.col.suites.map((s) => target.projects.get(s.project).events), [original.events, second.events]);
        };
        check(w, open());
        check(w, open());
        const filled = C.fill(open(), w.col, w.projects);
        check(world({ ...C.read(filled.data), id: "copy" }), filled.data);
    }
});
test("co-listed manual suites keep their own approvals when only one is saved", () => {
    for (const route of ["inline", "keys", "mixed", "references"]) for (const saved of ["s1", "s2"])
    for (const reverse of [false, true]) for (const same of [false, true]) for (const signed of [false, true]) {
        const w = world(), approved = signedManual("Meter");
        const original = M.replay({ ...M.record(approved), events: approved.events.slice(0, -1) });
        const suites = [{ id: "s1", name: "First", project: M.record(original) },
            { id: "s2", name: same ? "First" : "Second", project: M.record(signed ? approved : original) }];
        const partial = { ...w.file(), suites: suites.filter((s) => s.id === saved) };
        assert.deepEqual(w.load([file(partial, "partial.json", "collection")]).problems, []);
        const data = { ...w.file(), suites: structuredClone(suites) };
        if (reverse) data.suites.reverse();
        for (const s of data.suites) {
            if (route === "inline" || (route === "mixed" && s.id === saved)) continue;
            if (route === "references") s.source = "file-" + s.id;
            (data.entries ??= {})[s.source ?? s.id] = s.project;
            delete s.project;
        }
        const open = () => files.open(Buffer.from(JSON.stringify(data)), M.readable).data;
        const check = (target, input) => {
            const r = target.load([file(input, "meter.json", "collection")]);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(r.without, []);
            const rows = target.col.suites.map((s) => ({ ...s, project: target.projects.get(s.project) }));
            assert.deepEqual(rows.map((s) => s.id).sort(), ["s1", "s2"]);
            for (const row of suites)
                assert.deepEqual(rows.find((s) => s.id === row.id).project.events, row.project.events);
            const tests = C.sheets(target.col, rows).find((s) => s.name === "Tests").rows;
            assert.deepEqual(tests.filter((r) => r.includes("Mel")).map((r) => r[0]),
                signed ? [same ? "First [s2]" : "Second"] : []);
        };
        const filled = C.fill(open(), w.col, w.projects);
        check(world({ ...C.read(filled.data), id: "copy" }), filled.data);
        check(w, open());
        check(w, open());
        check(world(), w.file());
    }
});
test("co-listed missing or damaged records cannot claim a sibling's sign-off", () => {
    for (const route of ["inline", "keys", "top", "references"]) for (const reverse of [false, true])
    for (const mode of ["missing", "marked", "damaged", "several", "export"]) for (const same of [false, true])
    for (const fork of [false, true]) {
        if (mode === "several" && route !== "inline") continue;
        const w = world(), q = signedManual("Meter");
        const p = M.replay({ ...M.record(q), events: q.events.slice(0, -1) });
        const local = structuredClone(p);
        if (fork) M.apply(local, { type: "evidence", kind: "Finding", actor: "Lee", id: 1, text: "First only" });
        const a = { id: "s1", name: "First" }, b = { id: "s2", name: same ? "First" : "Second" };
        const initial = [{ ...a, project: M.record(local) }];
        if (mode === "missing") initial.push(b);
        const input = (data) => file(data, "meter.json", "collection");
        assert.deepEqual(w.load([input({ ...w.file(), suites: initial })]).problems, []);
        const source = (corrected) => {
            const first = { ...a, project: M.record(p) }, second = { ...b, project: M.record(q) };
            const data = { ...w.file(), suites: reverse ? [second, first] : [first, second] };
            if (!corrected) {
                if (mode === "missing" || mode === "marked") delete first.project;
                else if (mode === "several") first.backup = M.record(p);
                else delete first.project.format;
                if (mode === "marked") first.needsDraft = true;
            }
            if (route !== "inline") for (const s of data.suites) {
                if (!s.project) continue;
                if (route === "references") s.source = "file-" + s.id;
                const table = route === "top" ? data : (data.entries ??= {});
                table[s.source ?? s.id] = s.project;
                delete s.project;
            }
            const opened = files.open(Buffer.from(JSON.stringify(data)), M.readable).data;
            if (corrected || mode !== "export") return opened;
            const fresh = world();
            assert.equal(fresh.load([input(opened)]).problems.length, 1);
            const saved = fresh.file();
            assert.equal(saved.suites.find((s) => s.id === a.id).needsDraft, true);
            return { ...saved, id: data.id };
        };
        const check = (target, data, damaged) => {
            const r = target.load([input(data)]);
            assert.equal(r.problems.length, damaged ? 1 : 0);
            const rows = target.col.suites.map((s) => ({ ...s, project: target.projects.get(s.project) }));
            assert.deepEqual(rows.map((s) => s.id).sort(), ["s1", "s2"]);
            const first = rows.find((s) => s.id === a.id).project;
            const missing = damaged && target !== w;
            assert.deepEqual(r.without, missing ? [a.name] : []);
            assert.deepEqual(first?.events, missing ? undefined : local.events);
            assert.deepEqual(rows.find((s) => s.id === b.id).project.events, q.events);
            const tests = C.sheets(target.col, rows).find((s) => s.name === "Tests").rows;
            assert.deepEqual(tests.filter((r) => r.includes("Mel")).map((r) => r[0]), [same ? "First [s2]" : b.name]);
        };
        const damaged = mode === "damaged" || mode === "several";
        const filled = C.fill(source(false), w.col, w.projects);
        check(world({ ...C.read(filled.data), id: "copy" }), filled.data, damaged);
        check(w, source(false), damaged);
        check(w, source(true), false);
        check(world(), w.file(), false);
    }
});
test("a saved manual suite with a different ID keeps its own co-listed history", () => {
    for (const route of ["inline", "keys", "top", "references"]) for (const reverse of [false, true])
    for (const state of ["identical", "continued", "diverged", "damaged"]) for (const both of [false, true]) {
        const w = world(), approved = signedManual("Meter");
        const base = M.replay({ ...M.record(approved), events: approved.events.slice(0, -1) });
        const first = state === "diverged" ? forkManual(approved) : base;
        const second = state === "identical" ? base : approved;
        const local = [{ id: "u1", name: "First", project: M.record(base) }];
        if (both) local.push({ id: "u2", name: "Second", project: M.record(base) });
        const input = (d) => file(d, "peer.json", "collection");
        assert.deepEqual(w.load([input({ ...w.file(), suites: local })]).problems, []);
        const open = (broken) => {
            const data = { ...w.file(), id: "peer", suites: [
                { id: "s1", name: "First", project: M.record(first) },
                { id: "s2", name: "Second", project: M.record(second) }] };
            if (broken) delete data.suites[0].project.format;
            if (reverse) data.suites.reverse();
            if (route !== "inline") for (const s of data.suites) {
                if (route === "references") s.source = "file-" + s.id;
                const table = route === "top" ? data : (data.entries ??= {});
                table[s.source ?? s.id] = s.project;
                delete s.project;
            }
            return files.open(Buffer.from(JSON.stringify(data)), M.readable).data;
        };
        const check = (broken) => {
            const r = w.load([input(open(broken))]);
            assert.equal(r.problems.length, broken ? 1 : 0);
            assert.deepEqual(r.without, []);
            assert.deepEqual(w.col.suites.map((s) => s.id), ["u1", both ? "u2" : "s2"]);
            assert.deepEqual(w.project("First").events, first.events);
            assert.deepEqual(w.project("Second").events, second.events);
            assert.deepEqual(approvedSuites(w), state === "identical" ? [] : ["Second"]);
        };
        check(state === "damaged");
        check(false);
    }
});
test("manual approvals follow the peer's suite through similar names and independent lists", () => {
    for (const key of [true, false]) for (const reverse of [false, true])
    for (const name of ["First", "FIRST", "Fi-rst"]) for (const ids of [true, false])
    for (const mode of ["prefix", "marked", "damaged", "empty"]) {
        const w = world(), signed = signedManual("Meter");
        const prefix = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const local = [{ id: "u1", name: "First", project: M.record(prefix) }];
        if (mode === "empty") local.push({ id: "u2", name: "Second" });
        const input = (d) => file(d, "peer.json", "collection");
        assert.deepEqual(w.load([input({ ...w.file(), suites: local })]).problems, []);
        const peer = (fixed) => {
            const first = { id: ids ? "u1" : "s1", name };
            const second = { id: ids ? "u2" : "s2", name: "Second" };
            const data = { ...w.file(), id: "peer", suites: reverse ? [second, first] : [first, second] };
            const add = (s, project) => {
                if (key) (data.entries ??= {})[s.id] = project;
                else s.project = project;
            };
            if (fixed || mode === "prefix") add(first, M.record(prefix));
            else if (mode === "marked") first.needsDraft = true;
            else if (mode === "damaged") {
                const broken = M.record(prefix);
                delete broken.format;
                add(first, broken);
            }
            add(second, M.record(signed));
            return files.open(Buffer.from(JSON.stringify(data)), M.readable).data;
        };
        for (const fixed of [false, true]) {
            const r = w.load([input(peer(fixed))]);
            assert.equal(r.problems.length, !fixed && mode === "damaged" ? 1 : 0);
            assert.deepEqual(r.without, []);
            assert.deepEqual(w.col.suites.map((s) => s.id), ["u1", ids || mode === "empty" ? "u2" : "s2"]);
            assert.deepEqual(w.project("First").events, prefix.events);
            assert.deepEqual(w.project("Second").events, signed.events);
            assert.deepEqual(approvedSuites(w), ["Second"]);
        }
        const restored = world();
        assert.deepEqual(restored.load([input(w.file())]).problems, []);
        assert.deepEqual(approvedSuites(restored), ["Second"]);
    }
});
for (const kind of ["bare", "missing", "batch", "fork", "duplicate", "renamed"])
test("a peer sign-off stays on its own row beside a " + kind + " history", () => {
    const labels = kind === "renamed" ? ["Meter", "First — Bench"] : ["First"];
    for (const name of labels) for (const id of ["u1", "s1"]) for (const reverse of [false, true])
    for (const swap of ["batch", "bare"].includes(kind) ? [false, true] : [false]) {
        const w = world(), signed = signedManual("Meter");
        const base = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const edit = (actor) => {
            const p = structuredClone(base);
            M.apply(p, { type: "evidence", kind: "Finding", id: 1, actor, text: actor });
            return p;
        };
        const held = kind === "fork" ? edit("Lee") : base;
        const suites = [{ id, name, project: M.record(held) }];
        assert.deepEqual(w.load([file({ ...w.file(), suites }, "saved.json", "collection")]).problems, []);
        const saved = w.file(), later = structuredClone(held);
        review(later);
        const peer = (actor) => {
            const first = { id: "s1", name: "First" };
            const second = { id: "s2", name: "Second", project: M.record(later) };
            const data = { ...saved, id: "peer", suites: reverse ? [second, first] : [first, second] };
            if (kind === "bare") data.id = swap ? saved.id : "peer";
            else if (kind === "missing") first.source = "missing.json";
            else if (kind === "duplicate") data.entries = { s1: draft("other"), other: draft("other") };
            else first.project = M.record(kind === "renamed" ? base : edit(actor));
            return { file: actor + ".json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) };
        };
        const verify = (target, r) => {
            const messages = r.problems.map((p) => p.message).join(" ");
            if (kind === "renamed" || kind === "bare") assert.deepEqual(r.problems, []);
            else assert.match(messages, { missing: /source/, batch: /Several histories/, fork: /Both copies.*review work.*here was kept/,
                duplicate: /more than one draft/ }[kind]);
            assert.deepEqual(target.project(name).events, held.events);
            assert.deepEqual(target.project("Second").events, later.events);
            assert.deepEqual(approvedSuites(target), ["Second"]);
            const distinct = kind === "renamed" && id === "u1";
            assert.equal(target.col.suites.length, distinct ? 3 : 2);
            if (distinct) assert.deepEqual(target.project("First").events, base.events);
            const restored = world();
            assert.deepEqual(restored.load([file(target.file(), "copy.json", "collection")]).problems, []);
            assert.deepEqual(approvedSuites(restored), ["Second"]);
        };
        if (kind === "duplicate" || kind === "bare") {
            const data = peer("Pat").data, copy = world({ ...C.read(data), id: "copy" });
            verify(copy, copy.load([file(C.fill(data, w.col, w.projects).data, "peer.json", "collection")]));
            assert.deepEqual(w.file(), saved);
        }
        const inputs = kind === "batch" ? [peer("Pat"), peer("Lee")] : [peer("Pat")];
        verify(w, w.load(swap ? inputs.reverse() : inputs));
    }
});
for (const mode of ["same", "peer", "crossed", "renamed", "newer"])
test("a partial export of a manual review respects its own destination · " + mode, () => {
    for (const loaded of [true, false]) for (const keyed of [true, false]) for (const reverse of [true, false]) {
        const w = world(), signed = signedManual("Meter");
        const base = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const rename = mode === "renamed" || mode === "newer", label = rename ? "Old First" : "First";
        const first = { id: "s1", name: label, project: M.record(base) };
        const second = { id: rename ? "u2" : "s2", name: "Second", ...(loaded && { project: M.record(base) }) };
        const input = (data) => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) });
        assert.deepEqual(w.load([input({ ...w.file(), suites: [first, second] })]).problems, []);
        const saved = w.file(), row = { id: mode === "peer" ? "u2" : mode === "crossed" ? "s1" : "s2", name: "Second" };
        const suites = rename ? [{ id: "s1", name: "First" }, row] : [row];
        const data = { ...saved, id: mode === "same" || rename ? saved.id : "peer", suites: reverse ? suites.reverse() : suites };
        if (mode === "newer") data.edited = new Date(Date.parse(saved.edited) + 60000).toISOString();
        if (keyed) data.entries = { [row.id]: M.record(signed) };
        else row.project = M.record(signed);
        const check = (target, r) => {
            assert.deepEqual(r.problems, []);
            assert.deepEqual(r.without, []);
            assert.deepEqual(target.col.suites.map((s) => s.id), [first.id, second.id]);
            assert.deepEqual(target.project(mode === "newer" ? "First" : label).events, base.events);
            assert.deepEqual(target.project("Second").events, signed.events);
            assert.deepEqual(approvedSuites(target), ["Second"]);
        };
        const opened = input(data).data, copy = world({ ...C.read(opened), id: "copy" });
        const copied = copy.load([file(C.fill(opened, w.col, w.projects).data, "copy.json", "collection")]);
        assert.deepEqual(copied.problems, []);
        assert.deepEqual(copy.project("Second").events, signed.events);
        assert.deepEqual(approvedSuites(copy), ["Second"]);
        assert.deepEqual(w.file(), saved);
        check(w, w.load([input(data)]));
        check(w, w.load([input(data)]));
        const restored = world();
        check(restored, restored.load([input(w.file())]));
    }
});
for (const state of ["empty", "manual", "signed"])
test("a returning draft after a foreign ID collision reopens its owner's review · " + state, () => {
    for (const keyed of [true, false]) for (const backup of ["signed", "imports", "draft"]) {
        const w = world(), project = M.project("psu");
        M.apply(project, { type: "import", data: draft("psu") }, "2024-01-01T00:00:00.000Z");
        review(project);
        const spare = { id: "s1", name: "Power Supply" }, first = { id: "s2", name: "First", project: M.record(project) };
        if (state !== "empty") {
            spare.project = M.record(signedManual(spare.name));
            if (state === "manual") spare.project.events = spare.project.events.slice(0, -1);
        }
        const input = (data) => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) });
        w.load([input({ ...w.file(), suites: [spare, first] })]);
        const retained = state === "signed" ? [spare.name] : [];
        assert.deepEqual(approvedSuites(w), [...retained, "First"]);
        const changed = draft("psu", (d) => d.tests[0].configuration = "Revised");
        const peer = backup === "imports" ? M.project("psu") : project;
        M.apply(peer, { type: "import", data: changed });
        const item = backup === "draft" ? changed : M.record(peer);
        const row = { id: "s1", name: "First" }, data = { ...w.file(), id: "peer", suites: [row] };
        if (keyed) data.entries = { s1: item };
        else row[backup === "draft" ? "draft" : "project"] = item;
        const check = (target, r) => {
            assert.deepEqual(r.problems, []);
            assert.deepEqual(r.without, state === "empty" ? [spare.name] : []);
            assert.deepEqual(target.col.suites.map((s) => s.id), ["s1", "s2"]);
            assert.deepEqual(target.project(spare.name)?.events, spare.project?.events);
            assert.equal(target.project("First").tests[0].config, "Revised");
            assert.deepEqual(approvedSuites(target), retained);
        };
        const updated = w.load([input(data)]);
        check(w, updated);
        assert.equal(updated.changes[0].reopened, 1);
        check(w, w.load([input(data)]));
        const restored = world();
        check(restored, restored.load([input(w.file())]));
    }
});
test("a populated third suite cannot authorize moving a sign-off to a bare listing", () => {
    for (const same of [true, false]) for (const position of [0, 1, 2]) for (const reverse of [true, false])
    for (const state of ["base", "finding", "approved"]) {
        const w = world(), signed = signedManual("Meter");
        const base = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const other = structuredClone(base);
        if (state === "approved") review(other, 1, "Pat");
        if (state === "finding") M.apply(other, { type: "evidence", id: 1, actor: "Lee", kind: "Finding", text: "Third only" });
        const first = { id: "s1", name: "First" }, third = { id: "s3", name: "Third", project: M.record(other) };
        const local = [{ ...first, id: same ? "s1" : "u1", project: M.record(base) }, { ...third, id: same ? "s3" : "u3" }];
        const input = (data) => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) });
        assert.deepEqual(w.load([input({ ...w.file(), suites: local })]).problems, []);
        const saved = w.file(), suites = [first, { id: "s2", name: "Second", project: M.record(signed) }];
        if (reverse) suites.reverse();
        suites.splice(position, 0, third);
        const check = (target, result) => {
            assert.deepEqual(result.problems, []);
            assert.deepEqual(result.without, []);
            assert.equal(target.col.suites.length, 3);
            assert.deepEqual(target.project("First").events, base.events);
            assert.deepEqual(target.project("Second").events, signed.events);
            assert.deepEqual(target.project("Third").events, other.events);
            assert.deepEqual(approvedSuites(target), ["Second"]);
        };
        const data = input({ ...saved, suites }).data, copy = world({ ...C.read(data), id: "copy" });
        check(copy, copy.load([file(C.fill(data, w.col, w.projects).data, "copy.json", "collection")]));
        assert.deepEqual(w.file(), saved);
        check(w, w.load([input({ ...saved, suites })]));
        const restored = world();
        check(restored, restored.load([input(w.file())]));
    }
});
test("a returning manual review cannot consume an unrelated empty foreign ID", () => {
    for (const reverse of [true, false]) for (const keyed of [false, true]) {
        const w = world(), signed = signedManual("Meter");
        const base = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const gap = { id: "s1", name: "Power Supply" }, first = { id: "s2", name: "First", project: M.record(base) };
        const input = (data) => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) });
        assert.deepEqual(w.load([input({ ...w.file(), suites: [gap, first] })]).problems, []);
        const suites = [{ ...first, id: "s1" }, { id: "s3", name: "Second", project: M.record(signed) }];
        if (reverse) suites.reverse();
        const data = { ...w.file(), id: "peer", suites };
        if (keyed) for (const row of suites) {
            (data.entries ??= {})[row.id] = row.project;
            delete row.project;
        }
        const check = (target, r) => {
            assert.deepEqual(r.problems, []);
            assert.deepEqual(r.without, ["Power Supply"]);
            assert.deepEqual(target.col.suites.map((s) => s.id), ["s1", "s2", "s3"]);
            assert.equal(target.project("Power Supply"), undefined);
            assert.deepEqual(target.project("First").events, base.events);
            assert.deepEqual(target.project("Second").events, signed.events);
            assert.deepEqual(approvedSuites(target), ["Second"]);
        };
        check(w, w.load([input(data)]));
        check(w, w.load([input(data)]));
        const restored = world();
        check(restored, restored.load([input(w.file())]));
    }
});
for (const tail of ["sign", "same", "withdraw", "finding", "original"])
test("a reused peer ID cannot overrule the suite listed under the saved name · " + tail, () => {
    for (const keyed of [false, true]) for (const reverse of [false, true])
    for (const empty of [false, true]) for (const name of ["First", "FIRST"])
    for (const other of ["new", "empty", "loaded"]) {
        const w = world(), signed = signedManual(tail === "original" ? "First" : "Meter");
        const base = tail === "sign" || tail === "original" ? M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) }) :
            structuredClone(signed);
        if (tail === "withdraw") M.apply(signed, { type: "reopen", id: 1 });
        if (tail === "finding") M.apply(signed, { type: "evidence", id: 1, actor: "Pat", kind: "Finding", text: "Second only" });
        const local = { id: "s2", name: "First", project: M.record(base) };
        const suites = [local];
        if (other !== "new") suites.push({ id: "s1", name: "Second", ...(other === "loaded" && { project: M.record(base) }) });
        const input = (data) => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) });
        assert.deepEqual(w.load([input({ ...w.file(), suites })]).problems, []);
        const saved = w.file(), first = { id: "s1", name }, second = { id: "s2", name: "Second" };
        const data = { ...saved, id: "peer", suites: reverse ? [second, first] : [first, second] };
        if (!empty) first.project = M.record(base);
        if (keyed) data.entries = { s2: M.record(signed) };
        else second.project = M.record(signed);
        const check = (target, result) => {
            // With First inside a dictionary entry filed under Second,
            // the file itself signals a conflict. Preserve the saved
            // reviews and identify the conflict on every attempt.
            if (keyed && tail === "original") {
                assert.ok(result.problems.length);
                assert.ok(result.problems.every((x) => /Several entries fit|file name fits/.test(x.message)));
                assert.deepEqual(approvedSuites(target), []);
                assert.deepEqual(target.col.suites.map((s) => s.name.toLowerCase()).sort(), ["first", "second"]);
                const firstRow = target.col.suites.find((s) => s.name.toLowerCase() === "first");
                assert.deepEqual(target.project(firstRow.name).events, base.events);
                assert.deepEqual(result.without, other === "loaded" ? [] : ["Second"]);
                return;
            }
            assert.deepEqual(result.problems, []);
            assert.deepEqual(result.without, []);
            assert.equal(target.col.suites.length, 2);
            assert.deepEqual(target.project(target === copy ? name : "First").events, base.events);
            assert.deepEqual(target.project("Second").events, signed.events);
            const expected = [base.tests[0].review && (target === copy ? name : "First"), tail !== "withdraw" && "Second"];
            assert.deepEqual(approvedSuites(target).sort(), expected.filter(Boolean).sort());
        };
        const incoming = input(data), copy = world({ ...C.read(incoming.data), id: "copy" });
        const filled = C.fill(incoming.data, w.col, w.projects);
        check(copy, copy.load([file(filled.data, "copy.json", "collection")]));
        assert.deepEqual(w.file(), saved);
        check(w, w.load([input(data)]));
        const ids = w.col.suites.map((s) => s.id);
        assert.equal(ids[0], local.id);
        if (other !== "new") assert.equal(ids[1], "s1");
        check(w, w.load([input(data)]));
        assert.deepEqual(w.col.suites.map((s) => s.id), ids);
        const restored = world();
        const reopened = restored.load([input(w.file())]);
        if (keyed && tail === "original") {
            assert.deepEqual(reopened.problems, []);
            assert.deepEqual(restored.file().suites, w.file().suites);
            assert.deepEqual(approvedSuites(restored), approvedSuites(w));
        } else check(restored, reopened);
    }
});
for (const action of ["withdraw", "finding"])
test("a suite-label backup keeps its signed history beside a reused peer ID · " + action, () => {
    for (const reverse of [true, false]) for (const other of ["new", "empty", "loaded"]) {
        const w = world(), base = signedManual("Meter"), peer = structuredClone(base);
        const first = { id: "s2", name: "First", project: M.record(base) };
        const input = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data))), file: "peer.json" });
        const local = [first];
        if (other !== "new") local.push({ id: "s1", name: "Second", ...(other === "loaded" && { project: M.record(base) }) });
        assert.deepEqual(w.load([input({ ...w.file(), suites: local })]).problems, []);
        if (action === "withdraw") M.apply(peer, { type: "reopen", id: 1 });
        else M.apply(peer, { type: "evidence", id: 1, actor: "Pat", kind: "Finding", text: "Second only" });
        const suites = [{ id: "s1", name: "First", project: { ...M.record(base), name: "First" } },
            { id: "s2", name: "Second", project: M.record(peer) }];
        if (reverse) suites.reverse();
        const data = { ...w.file(), id: "peer", suites };
        const check = (target, result) => {
            assert.deepEqual(result.problems, []);
            assert.deepEqual(result.without, []);
            assert.deepEqual(target.col.suites.map((s) => s.name).sort(), ["First", "Second"]);
            assert.deepEqual(target.project("First").events, base.events);
            assert.deepEqual(target.project("Second").events, peer.events);
            assert.deepEqual(approvedSuites(target).sort(), action === "withdraw" ? ["First"] : ["First", "Second"]);
        };
        const incoming = input(data).data, copy = world({ ...C.read(incoming), id: "copy" });
        check(copy, copy.load([file(C.fill(incoming, w.col, w.projects).data, "copy.json", "collection")]));
        check(w, w.load([input(data)]));
        check(w, w.load([input(data)]));
        const restored = world();
        check(restored, restored.load([input(w.file())]));
    }
});
for (const match of ["neither", "draft", "project and draft"])
test("a first draft signed on a sibling cannot complete a bare listing · " + match, () => {
    for (const keyed of [false, true]) for (const reverse of [false, true])
    for (const id of ["u1", "s1"]) for (const signed of [false, true]) {
        const w = world(), original = signedManual(match === "project and draft" ? "First" : "Meter");
        const base = signed ? original : M.replay({ ...M.record(original), events: original.events.slice(0, -1) });
        const local = { id, name: "First", project: M.record(base) };
        const input = (data) => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) });
        assert.deepEqual(w.load([input({ ...w.file(), suites: [local] })]).problems, []);
        const next = structuredClone(base), saved = w.file();
        if (match === "project and draft") next.name = "Second";
        M.apply(next, { type: "import", data: draft(match === "neither" ? "psu" : "Second") });
        review(next, 2, "Pat");
        const first = { id: "s1", name: "First" }, second = { id: "s2", name: "Second" };
        const data = { ...saved, suites: reverse ? [second, first] : [first, second] };
        if (keyed) data.entries = { s2: M.record(next) };
        else second.project = M.record(next);
        const check = (target, result) => {
            assert.deepEqual(result.problems, []);
            assert.deepEqual(result.without, []);
            assert.equal(target.col.suites.length, 2);
            assert.deepEqual(target.project("First").events, base.events);
            assert.deepEqual(target.project("Second").events, next.events);
            const listed = target.col.suites.map((s) => ({ ...s, project: target.projects.get(s.project) }));
            const tests = C.sheets(target.col, listed).find((s) => s.name === "Tests").rows;
            assert.deepEqual(tests.filter((r) => r.includes("Pat")).map((r) => r[0]), ["Second"]);
        };
        const incoming = input(data), copy = world({ ...C.read(incoming.data), id: "copy" });
        const filled = C.fill(incoming.data, w.col, w.projects);
        check(copy, copy.load([file(filled.data, "copy.json", "collection")]));
        assert.deepEqual(w.file(), saved);
        check(w, w.load([input(data)]));
        const restored = world();
        check(restored, restored.load([input(w.file())]));
    }
});
test("confirm a first draft packed separately from its signed manual owner", () => {
    const w = world(), original = signedManual("First"), next = structuredClone(original);
    const first = { id: "s1", name: "First" };
    const initial = { ...w.file(), suites: [{ ...first, project: M.record(original) }] };
    w.load([file(initial, "initial.json", "collection")]);
    M.apply(next, { type: "import", data: draft("Second") });
    review(next, 2, "Pat");
    const saved = w.file(), second = { id: "s2", name: "Second", project: M.record(next) };
    const data = file({ ...saved, suites: [first, second] }, "peer.json", "collection");
    const planned = C.plan(w.col, w.projects, [data]);
    assert.deepEqual(planned.problems, []);
    assert.equal(planned.changes.length, 1);
    assert.equal(planned.changes[0].confirmMatch, "First");
    assert.equal(planned.changes[0].sourceSuite, "Second");
    assert.deepEqual(w.file(), saved);
    w.load([data]);
    assert.deepEqual(w.project("First").events, next.events);
    assert.equal(w.col.suites.length, 1);
    const repeat = w.load([data]);
    assert.deepEqual(repeat.problems, []);
    assert.ok(repeat.changes.every((c) => !c.confirmMatch));
    assert.equal(w.col.suites.length, 1);
});
for (const renamed of [false, true, "case"])
test("local work cannot hide another manual suite beside an empty row · renamed " + renamed, () => {
    for (const reverse of [true, false]) for (const keyed of [true, false])
    for (const local of ["finding", "approval"]) for (const incoming of ["base", "finding", "approval", "withdrawn"]) {
        const w = world(), signed = signedManual("Meter");
        const base = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const finding = (actor) => {
            const edited = structuredClone(base);
            M.apply(edited, { type: "evidence", kind: "Finding", id: 1, actor, text: actor });
            return edited;
        };
        const held = local === "approval" ? signed : finding("Lee");
        const first = { id: "s1", name: "First" }, second = { id: "s2", name: "Second" };
        const input = (data) => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) });
        const byCase = renamed === "case";
        const owner = byCase ? { id: "u1", name: "First" } : { ...first, name: renamed ? "Old First" : "First" };
        if (byCase) first.name = "FIRST";
        w.load([input({ ...w.file(), suites: [{ ...owner, project: M.record(held) }] })]);
        const next = incoming === "base" ? base : incoming === "finding" ? finding("Pat") : structuredClone(signed);
        if (incoming === "withdrawn") M.apply(next, { type: "reopen", id: 1 });
        const saved = w.file(), data = { ...saved, suites: reverse ? [second, first] : [first, second] };
        if (renamed) data.edited = new Date(Date.parse(saved.edited) + 60000).toISOString();
        if (keyed) data.entries = { s2: M.record(next) };
        else second.project = M.record(next);
        const check = (target, r) => {
            assert.deepEqual(r.problems, [], JSON.stringify({ reverse, keyed, local, incoming }));
            assert.deepEqual(r.without, []);
            assert.equal(target.col.suites.length, 2);
            assert.deepEqual(target.project(first.name).events, held.events);
            assert.deepEqual(target.project("Second").events, next.events);
            const expected = [local === "approval" && first.name, incoming === "approval" && "Second"].filter(Boolean);
            assert.deepEqual(approvedSuites(target).sort(), expected);
        };
        const opened = input(data).data, copy = world({ ...C.read(opened), id: "copy" });
        check(copy, copy.load([file(C.fill(opened, w.col, w.projects).data, "copy.json", "collection")]));
        assert.deepEqual(w.file(), saved);
        check(w, w.load([input(data)]));
        const restored = world();
        check(restored, restored.load([input(w.file())]));
    }
});
test("a bare listing cannot take a sibling's findings before its sign-off arrives", () => {
    for (const name of ["Meter", "First"]) for (const independent of [false, true])
    for (const reverse of [false, true]) for (const foreign of [false, true]) {
        const w = world(), signed = signedManual(name);
        const base = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const local = { id: independent ? "u1" : "s1", name: "First", project: M.record(base) };
        const input = (data) => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) });
        assert.deepEqual(w.load([input({ ...w.file(), suites: [local] })]).problems, []);
        const saved = w.file(), next = structuredClone(base);
        M.apply(next, { type: "evidence", id: 1, kind: "Finding", actor: "Lee", text: "Second only" });
        const check = (target, reviewed) => {
            assert.equal(target.col.suites.length, 2);
            assert.deepEqual(target.project("First").events, base.events);
            assert.deepEqual(target.project("Second").events, next.events);
            const listed = target.col.suites.map((s) => ({ ...s, project: target.projects.get(s.project) }));
            const findings = C.sheets(target.col, listed).find((s) => s.name === "Findings and evidence").rows;
            assert.deepEqual(findings.filter((r) => r.includes("Second only")).map((r) => r[0]), ["Second"]);
            assert.deepEqual(approvedSuites(target), reviewed ? ["Second"] : []);
        };
        for (const reviewed of [false, true]) {
            if (reviewed) review(next);
            const first = { id: "s1", name: "First" }, second = { id: "s2", name: "Second", project: M.record(next) };
            const data = { ...saved, id: foreign ? "peer" : saved.id, suites: reverse ? [second, first] : [first, second] };
            const incoming = input(data), copy = world({ ...C.read(incoming.data), id: "copy" });
            const filled = C.fill(incoming.data, w.col, w.projects);
            assert.deepEqual(copy.load([file(filled.data, "copy.json", "collection")]).problems, []);
            check(copy, reviewed);
            assert.deepEqual(w.load([input(data)]).problems, []);
            check(w, reviewed);
            const restored = world();
            assert.deepEqual(restored.load([input(w.file())]).problems, []);
            check(restored, reviewed);
        }
    }
});
test("equally similar manual labels cannot assign either approval to a third suite", () => {
    for (const reverse of [true, false]) {
        const w = world(), signed = signedManual("Meter"), other = forkManual(signed);
        const before = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        w.load([manualBackup(before)]);
        w.col.suites[0].name = "First";
        const suites = [{ id: "s1", name: "FIRST", project: M.record(other) },
            { id: "s2", name: "first", project: M.record(signed) }];
        const data = { ...w.file(), id: "peer", suites: reverse ? suites.reverse() : suites };
        const r = w.load([file(data, "peer.json", "collection")]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(w.project("First").events, before.events);
        assert.deepEqual(w.project("FIRST").events, other.events);
        assert.deepEqual(approvedSuites(w), ["first"]);
    }
});
test("a keyed continuation can still identify its own suite beside a matching project label", () => {
    for (const foreign of [false, true]) for (const reverse of [false, true]) {
        const w = world(), signed = signedManual("Meter");
        const before = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        const first = { id: "s1", name: "First" }, second = { id: "s2", name: "Second" };
        const local = { ...M.record(before), name: foreign ? "Meter" : "First" };
        const initial = { ...w.file(), suites: [{ ...first, project: local }, { id: "s3", name: "Meter" }] };
        assert.deepEqual(w.load([file(initial, "saved.json", "collection")]).problems, []);
        const data = { ...w.file(), id: foreign ? "other" : w.col.id, suites: reverse ? [second, first] : [first, second],
            entries: { s1: M.record(signed), s2: M.record(before) } };
        const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) }]);
        // Second has no saved owner and its inner name points to Meter.
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /“Second”.*“Meter”/);
        assert.deepEqual(w.project("First").events, signed.events);
        assert.deepEqual(approvedSuites(w), ["First"]);
    }
});
test("refused sibling branches leave the missing suite visible", () => {
    for (const reverse of [false, true]) {
        const w = world(), q = signedManual("Meter"), other = forkManual(q);
        const p = M.replay({ ...M.record(q), events: q.events.slice(0, -1) });
        const start = { id: "s1", name: "First", project: M.record(p) };
        w.load([file({ ...w.file(), suites: [start] }, "first.json", "collection")]);
        const items = [q, other].map((project, i) => file({ ...w.file(), suites: [start,
            { id: "s2", name: "Second", project: M.record(project) }] }, i + ".json", "collection"));
        const result = w.load(reverse ? items.reverse() : items);
        assert.deepEqual(result.without, ["Second"]);
        assert.equal(result.problems.filter((x) => /Several histories/.test(x.message)).length, 2);
        assert.deepEqual(w.project("First").events, p.events);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("manual branches conflict before a signed namesake can take their destination", () => {
    const p = M.project("Supply"), q = signedManual("supply");
    M.apply(p, { type: "import", data: draft("core") });
    review(p);
    for (const packed of [true, false]) {
        const w = world(), other = { id: "other", name: "Other" };
        const entries = { extra: M.record(forkManual(q)) };
        if (packed) other.project = M.record(q);
        else entries.other = M.record(q);
        const data = { ...w.file(), suites: [other, { id: "s1", name: p.name }], entries, backups: [M.record(p)] };
        const r = w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) }]);
        assert.deepEqual(r.without, [other.name, p.name]);
        assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
        assert.deepEqual(w.file().suites.map((s) => s.needsDraft), [true, true, undefined]);
    }
});
test("unassigned damage alongside a healthy sibling protects the table's own listing", () => {
    const p = M.project("Supply");
    M.apply(p, { type: "import", data: draft("core") });
    review(p);
    for (const field of ["batch", "entries"]) for (const reverse of [true, false])
    for (const bad of [{ tests: draft("expected").tests }, '{"format":', { ...draft("wrong"), tests: [] }])
    for (const separate of [true, false]) {
        const w = world(), peer = w.file();
        const suites = [{ id: field, name: p.name }, { id: "other", name: "Other" }];
        if (reverse) suites.reverse();
        for (const broken of [true, false]) {
            const table = broken ? { other: draft("other"), extra: bad } : { other: draft("other"), [field]: draft("expected") };
            const data = { ...peer, suites, [field]: table };
            const inputs = [];
            if (broken && separate) inputs.push(file(M.record(p), "Supply.project.json", "backup"));
            if (broken && !separate) data.backups = [M.record(p)];
            inputs.push({ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) });
            const r = w.load(reverse ? inputs.reverse() : inputs);
            assert.deepEqual(r.without, broken ? [p.name] : []);
            assert.equal(w.col.suites.find((s) => s.id === "other").key, "other");
            assert.equal(w.col.suites.find((s) => s.id === field).key, broken ? null : "expected");
            assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
            if (!broken) assert.deepEqual(r.problems, []);
        }
    }
});
test("a single record claimed by two listings leaves both missing before a name match", () => {
    for (const name of ["Meter", "meter"]) for (const reverse of [true, false]) {
        const w = world(), p = M.project("Meter");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const suites = [name, "Supply"].map((name, i) => ({ id: "s" + i, name, draft: "dmm-cal" }));
        if (reverse) suites.reverse();
        const data = { ...w.file(), suites, entries: [draft("dmm-cal")], signed: [M.record(p)] };
        const r = w.load([{ file: "shared.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) }]);
        assert.deepEqual(r.without, suites.map((s) => s.name));
        assert.deepEqual(w.file().suites.slice(0, 2).map((s) => s.needsDraft), [true, true]);
        assert.deepEqual(approvedSuites(w), [name === p.name ? "Meter [core]" : "Meter"]);
    }
});
for (const field of ["entries", "drafts", "projects", "backups", "files", "records"])
test("a fragment directly under the table name keeps its listing missing · " + field, () => {
    const p = M.project("Meter"), d = draft("dmm-cal");
    M.apply(p, { type: "import", data: draft("core") });
    review(p);
    const backup = file(M.record(p), "Meter.project.json", "backup");
    const fragments = [{ tests: d.tests }, { events: M.record(signedManual("Meter")).events }, { tests: { bad: "x" } }];
    for (const ref of ["id", "draft", "source"]) for (const fragment of fragments)
    for (const mode of ["inside", "first", "last", "later"]) {
        const w = world();
        const row = { id: "s1", name: p.name, [ref]: field };
        const peer = { ...w.file(), suites: [row] };
        const manifest = (broken) => {
            const data = { ...peer, [field]: broken ? fragment : d };
            if (broken && mode === "inside") data.signed = [M.record(p)];
            return { file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) };
        };
        const r = w.load(mode === "first" ? [backup, manifest(true)] :
            mode === "last" ? [manifest(true), backup] : [manifest(true)]);
        assert.deepEqual(r.without, [p.name]);
        assert.ok(r.problems.some((x) => x.file === p.name && x.message.includes(field)));
        if (mode === "later") w.load([backup]);
        assert.deepEqual(w.col.suites.map((s) => s.key), [null, "core"]);
        assert.equal(w.file().suites[0].needsDraft, true);
        assert.deepEqual(approvedSuites(w), ["Meter [core]"]);
        assert.deepEqual(w.load([manifest(false)]).problems, []);
        assert.deepEqual(w.col.suites.map((s) => s.key), ["dmm-cal", "core"]);
        assert.deepEqual(approvedSuites(w), ["Meter [core]"]);
    }
});
test("a separate draft can still fill a blank metadata namesake", () => {
    for (const reverse of [true, false]) {
        const w = world();
        const suites = [{ id: "s1", name: "Supply", source: "custom" }, { id: "data", name: "Data" },
            { id: "size", name: "File Check" }];
        const peer = { ...w.file(), suites, custom: { data: draft("psu"), size: 0 } };
        const group = { file: "legacy.json", ...files.open(Buffer.from(JSON.stringify(peer)), M.readable) };
        const other = file(draft("file-check"), "file-check.draft.json");
        const result = w.load(reverse ? [other, group] : [group, other]);
        assert.deepEqual(result.without, ["Supply", "Data"]);
        assert.ok(!result.problems.some((x) => x.file === "File Check"));
        assert.equal(w.col.suites[2].key, "file-check");
        assert.equal(w.file().suites[2].needsDraft, undefined);
    }
});
test("copying a saved gap checks the signed namesake when its listing ID differs", () => {
    for (const same of [true, false]) for (const manual of [true, false]) {
        const p = manual ? signedManual("Meter") : M.project("Meter");
        if (!manual) {
            M.apply(p, { type: "import", data: draft("core") });
            review(p);
        }
        const w = world(C.attach(C.create("Local"), new Map(), [["saved", p]]));
        w.projects.set("saved", p);
        const id = same ? w.col.suites[0].id : "s1";
        const peer = { ...w.file(), suites: [{ id, name: p.name, needsDraft: true }] };
        const opened = files.open(Buffer.from(JSON.stringify(peer)), M.readable);
        const filled = C.fill(opened.data, w.col, w.projects);
        const copy = world();
        const r = copy.load([file(filled.data, "copy.json", "collection")]);
        assert.deepEqual(r.problems, []);
        assert.equal(r.changes[0].confirmMatch, same ? undefined : p.name);
        assert.deepEqual(approvedSuites(copy), [p.name]);
        assert.deepEqual(approvedSuites(w), [p.name]);
    }
});
test("an older manifest cannot silently assign a backup by name to a saved gap", () => {
    const w = world(), p = M.project("Meter");
    M.apply(p, { type: "import", data: draft("core") });
    review(p);
    const suites = [{ id: "s1", name: "Meter" }, { id: "s2", name: "PSU" }, { id: "batch", name: "Batch" }];
    const peer = { ...w.file(), suites };
    const open = (data) => ({ file: "legacy.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) });
    w.load([open({ ...peer, batch: { s1: null, s2: draft("power-out") } })]);
    const copy = world();
    copy.load([open(w.file())]);
    const old = open({ ...peer, signed: [M.record(p)] });
    const proposed = C.plan(copy.col, copy.projects, [old]);
    assert.equal(proposed.changes[0].confirmMatch, "Meter");
    assert.equal(proposed.changes[0].project.tests[0].review.actor, "Mel");
    for (const same of [true, false]) {
        const packed = open({ ...peer, id: same ? copy.col.id : crypto.randomUUID(),
            suites: [{ id: "s1", name: p.name, project: M.record(p) }] });
        const plan = C.plan(copy.col, copy.projects, [packed]);
        assert.equal(plan.changes[0].confirmMatch, same ? undefined : "Meter");
        assert.equal(plan.changes[0].project.tests[0].review.actor, "Mel");
    }
    assert.deepEqual(copy.col.suites.map((s) => s.key), [null, null, null]);
    copy.load([open({ ...peer, entries: { s1: draft("dmm-cal") } })]);
    assert.deepEqual(copy.col.suites.map((s) => s.key), ["dmm-cal", null, null]);
    assert.deepEqual(approvedSuites(copy), []);
});
for (const route of ["first", "last", "later", "reopened", "Meter.json", "s1.json"])
test("a rejected blank cannot inherit a separate backup · " + route, () => {
    for (const blank of [null, false, "", 0]) {
        let w = world();
        const embedded = route.endsWith(".json"), p = M.project(embedded ? "Bench" : "Meter");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const suites = [{ id: "s1", name: "Meter" }, { id: "s2", name: "PSU" }, { id: "batch", name: "Batch" }];
        const peer = { ...w.file(), suites };
        const manifest = (broken) => {
            const batch = { s1: broken ? blank : draft("dmm-cal"), s2: draft("power-out") };
            const data = { ...peer, batch, ...(broken && embedded && { signed: { [route]: M.record(p) } }) };
            return { file: "legacy.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) };
        };
        const backup = file(M.record(p), "Meter.project.json", "backup");
        const r = w.load(route === "first" ? [backup, manifest(true)] :
            route === "last" ? [manifest(true), backup] : [manifest(true)]);
        if (route === "reopened") {
            const copy = world();
            copy.load([{ file: "saved.json", ...files.open(Buffer.from(JSON.stringify(w.file())), M.readable) }]);
            w = copy;
        }
        if (route === "reopened" || route === "later") w.load([backup]);
        assert.deepEqual(w.col.suites.map((s) => s.key), [null, null, null, "core"]);
        assert.ok(r.problems.some((x) => x.file === "Meter" && x.message.includes("batch[s1]")));
        assert.deepEqual(approvedSuites(w), [embedded ? "Bench" : "Meter [core]"]);
        w.load([manifest(false)]);
        assert.deepEqual(w.col.suites.map((s) => s.key), ["dmm-cal", "power-out", null, "core"]);
        assert.deepEqual(approvedSuites(w), [embedded ? "Bench" : "Meter [core]"]);
    }
});
for (const key of ["slot", "Meter.json", "Meter"]) for (const encoded of [false, true])
test("a refused group reserves its listed cell " + key + (encoded ? " in JSON" : ""), () => {
    const w = world(), p = M.project("Meter");
    M.apply(p, { type: "import", data: draft("core") });
    review(p);
    const suites = [{ id: "slot", name: p.name }, { id: "batch", name: "Batch" }];
    const peer = { ...w.file(), suites, drafts: [draft("batch")], signed: [M.record(p)] };
    const group = { [key]: { data: draft("dmm-cal") } };
    const copy = world();
    for (const broken of [true, false]) {
        const fields = broken ? { batch: encoded ? JSON.stringify(group) : group } : { entries: { slot: draft("dmm-cal") } };
        const opened = files.open(Buffer.from(JSON.stringify({ ...peer, ...fields })), M.readable);
        const target = broken ? w : copy;
        const result = target.load([{ file: "wrapper.json", ...opened }]);
        assert.deepEqual(approvedSuites(target), ["Meter [core]"]);
        assert.deepEqual(target.col.suites.map((s) => s.key), [broken ? null : "dmm-cal", "batch", "core"]);
        assert.deepEqual(result.without, broken ? [p.name] : []);
        if (broken) {
            assert.deepEqual(copy.load([file(w.file(), "saved.json", "collection")]).problems, []);
            assert.deepEqual(approvedSuites(copy), ["Meter [core]"]);
        }
    }
});
test("one ambiguous key in a rejected wrapper cannot inherit a separate sign-off", () => {
    const d = draft("dmm-cal");
    for (const key of ["meter", "meter.json"]) for (const item of [d, "{", { data: d }, { data: "{" }, [d],
        '["note", {"format":"procedure-review/1","project":"dmm-cal"',
        { nested: { data: JSON.stringify(d) } }, { project: "rack", tests: 2, data: [d] },
        JSON.stringify({ project: "rack", tests: 2, data: [d] })]) {
        const w = world(), p = M.project("Meter");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const suites = [{ id: "meter", name: p.name }, { id: "batch", name: "Batch" }];
        const peer = { ...w.file(), suites, drafts: [draft("batch")], signed: [M.record(p)] };
        for (const broken of [true, false]) {
            const fields = broken ? { batch: { [key]: item } } : { entries: { meter: draft("dmm-cal") } };
            const opened = files.open(Buffer.from(JSON.stringify({ ...peer, ...fields })));
            const r = w.load([{ file: "wrapper.json", ...opened }]);
            assert.deepEqual(w.col.suites.map((s) => s.key), [broken ? null : "dmm-cal", "batch", "core"]);
            assert.deepEqual(r.without, broken ? [p.name] : []);
            assert.deepEqual(approvedSuites(w), ["Meter [core]"]);
        }
    }
});
test("a wrapper property matching an unrelated suite ID cannot turn it into a custom table", () => {
    for (const byId of [false, true]) for (const loaded of [false, true])
    for (const hint of [null, "source", "draft"])
    for (const key of ["data", "draft"]) for (const shape of ["plain", "filename", "unmarked", "truncated"]) {
        const w = world(), p = M.project("Supply"), intended = draft("psu");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const slot = byId ? { id: "custom", name: p.name } : { id: "s1", name: p.name, source: "custom" };
        const suites = [slot, { name: "Data", ...(hint ? { id: "s2", [hint]: key } : { id: key }) }];
        const drafts = loaded ? [draft(key)] : [];
        const filename = shape === "filename" || shape === "truncated";
        if (filename) {
            suites.push(hint ? { id: "s3", name: "File", [hint]: "file" } : { id: "file", name: "File Check" });
            drafts.push(draft(hint ? "file" : "file-check"));
        }
        const extra = filename ? [drafts.at(-1).project] : [];
        const peer = { ...w.file(), suites, signed: [M.record(p)], drafts };
        const load = (custom) => {
            const opened = files.open(Buffer.from(JSON.stringify({ ...peer, custom })));
            return w.load([{ file: "wrapper.json", ...opened }]);
        };
        const cell = { ...intended };
        if (shape === "unmarked") delete cell.format;
        const r = load({ ...(filename && { file: "psu.json" }), [key]: shape === "truncated" ? "{" : cell });
        assert.deepEqual(r.without, loaded ? [p.name] : [p.name, "Data"]);
        assert.ok(r.problems.some((x) => x.file === p.name));
        assert.deepEqual(w.col.suites.map((s) => s.key), [null, loaded ? key : null, ...extra, "core"]);
        assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
        const corrected = load(intended);
        assert.deepEqual(corrected.problems.map((x) => x.file), hint && !loaded ? ["Data"] : []);
        assert.deepEqual(w.col.suites.map((s) => s.key), ["psu", loaded ? key : null, ...extra, "core"]);
        assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
    }
});
test("metadata under a suite ID leaves independent drafts available for review and refresh", () => {
    for (const reverse of [false, true]) for (const values of [["Rev A", "Rev B"], [3, 4], [{ owner: "A" }, { owner: "B" }],
        ["[Rev A]", "[Rev B]"], ['{"name":"A"}', '{"name":"B"}'], ['["a"]', '["b"]']]) {
        const w = world(), suites = [{ id: "s1", name: "Meter" }, { id: "s2", name: "PSU" }, { id: "batch", name: "Batch" }];
        const pairs = values.map((v, i) => [suites[i].id, v]);
        const peer = { ...w.file(), level: 2, suites, batch: Object.fromEntries(reverse ? pairs.reverse() : pairs) };
        const load = (change) => {
            const drafts = [draft("meter", change), draft("psu"), draft("batch")];
            const opened = files.open(Buffer.from(JSON.stringify({ ...peer, drafts })), M.readable);
            const r = w.load([{ file: "older.json", ...opened }]);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(w.col.suites.map((s) => s.key), ["meter", "psu", "batch"]);
        };
        load();
        review(w.project("Meter"));
        review(w.project("PSU"));
        load((d) => (d.tests[0].configuration = "revised"));
        assert.equal(w.project("Meter").tests[0].config, "revised");
        assert.deepEqual(approvedSuites(w), ["PSU"]);
    }
});
test("a single dictionary entry with matching key, suite ID and project ID remains readable", () => {
    for (const key of ["psu", "psu.json"]) {
        const w = world(), suites = [{ id: "psu", name: "Supply" }, { id: "batch", name: "Batch" }];
        const peer = { ...w.file(), level: 2, suites, drafts: [draft("batch")] };
        const load = (change) => {
            const batch = { [key]: draft("psu", change) };
            const opened = files.open(Buffer.from(JSON.stringify({ ...peer, batch })), M.readable);
            const r = w.load([{ file: "older.json", ...opened }]);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(w.col.suites.map((s) => s.key), ["psu", "batch"]);
        };
        load();
        review(w.project("Supply"));
        load((d) => (d.tests[0].configuration = "revised"));
        assert.equal(w.project("Supply").tests[0].config, "revised");
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("wrapper metadata named after another suite does not count as a second entry", () => {
    for (const [key, value] of [["file", "psu.json"], ["path", "src/psu"], ["size", 2500],
        ["revision", "B"], ["note", "Draft"], ["owner", { name: "Author" }],
        ["note", "[Lee] Check range"], ["revision", "[Rev C] station.py"], ["note", "{TBD} range"],
        ["size", 0], ["ready", false], ["ready", true], ["note", ""], ["error", null], ["tags", []],
        ["meta", {}], ["owner", '{"name":"Author"}'], ["tags", '["a","b"]'],
        ["meta", { format: "json", path: "psu.json" }], ["meta", { project: "rack", revision: "B" }],
        ["owner", { name: "Author", project: "Rack 4" }], ["owner", '{"name":"Author","project":"Rack 4"}'],
        ["owner", { project: "Rack 4", owner: "Lee", sources: [{ path: "a.bas" }] }],
        ["meta", { generator: "agent/1", sources: ["legacy/psu.py"] }],
        ["coverage", { tests: ["Check range"] }], ["meta", { events: ["Bench booked"] }],
        ["coverage", { tests: ["[HV] Check range"] }], ["meta", { events: ["[Lee] Bench booked"] }],
        ["coverage", { tests: "{TBD} Check range" }], ["meta", { events: "[Lee] Bench booked" }],
        ["meta", '{"project":"rack","revision":"B"}']])
    for (const reverse of [false, true]) for (const byId of [false, true]) for (const byName of [false, true]) {
        const w = world(), p = M.project("Supply");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const slot = byId ? { id: "custom", name: p.name } : { id: "s1", name: p.name, source: "custom" };
        const suites = [slot, { id: "data", name: "Data" }, { id: key, name: "File Check" }];
        const other = byName ? "file-check" : key;
        const peer = { ...w.file(), suites, signed: [M.record(p)], drafts: [draft(other)] };
        for (const broken of [true, false]) {
            const intended = draft("psu");
            const property = byName ? "payload" : "data";
            const custom = !broken ? intended : reverse ? { [property]: intended, [key]: value } : { [key]: value, [property]: intended };
            const opened = files.open(Buffer.from(JSON.stringify({ ...peer, custom })));
            const r = w.load([{ file: "wrapper.json", ...opened }]);
            assert.deepEqual(w.col.suites.map((s) => s.key), [broken ? null : "psu", null, other, "core"]);
            assert.deepEqual(r.without, broken ? [p.name, "Data"] : ["Data"]);
            assert.equal(r.problems.some((x) => x.file === p.name), broken);
            assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
            const copy = world();
            assert.deepEqual(copy.load([file(w.file(), "saved.json", "collection")]).problems, []);
            assert.deepEqual(copy.col.suites.map((s) => s.key), [broken ? null : "psu", null, other, "core"]);
            assert.deepEqual(approvedSuites(copy), ["Supply [core]"]);
        }
    }
});
test("a single wrapped draft cannot move to an unrelated listing on an ID or name match", () => {
    for (const byId of [false, true]) for (const match of ["name", "id", "reference"])
    for (const loaded of [false, true]) for (const marked of [false, true]) {
        const w = world(), p = M.project("Supply"), intended = draft("psu");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const slot = byId ? { id: "custom", name: p.name } : { id: "s1", name: p.name, source: "custom" };
        const otherById = match === "id";
        const other = otherById ? { id: "psu", name: "Other" } : match === "reference" ?
            { id: "s2", name: "Other", source: "psu" } : { id: "s2", name: "PSU" };
        const peer = { ...w.file(), suites: [slot, other], signed: [M.record(p)], drafts: loaded ? [draft("psu")] : [] };
        const load = (custom) => {
            const opened = files.open(Buffer.from(JSON.stringify({ ...peer, custom })));
            return w.load([{ file: "wrapper.json", ...opened }]);
        };
        const cell = { ...intended };
        if (!marked) delete cell.format;
        const r = load([cell]);
        assert.deepEqual(r.without, loaded ? [p.name] : [p.name, other.name]);
        assert.ok(r.problems.some((x) => x.file === p.name));
        assert.deepEqual(w.col.suites.map((s) => s.key), [null, loaded ? "psu" : null, "core"]);
        assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
        // An existing owner or a literal PSU suite ID still takes
        // priority on retry. Give Supply its own ID in those cases.
        const corrected = match !== "name" || loaded ? draft("supply") : intended;
        assert.deepEqual(load(corrected).problems.map((x) => x.file), match === "reference" && !loaded ? ["Other"] : []);
        assert.deepEqual(w.col.suites.map((s) => s.key), [corrected.project, loaded ? "psu" : null, "core"]);
        assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
    }
});
test("a healthy table referenced by name fills and refreshes its listed suite", () => {
    for (const field of ["entries", "drafts", "projects", "files", "records", "backups"])
    for (const ref of ["source", "draft"]) for (const array of [false, true]) {
        const w = world(), name = "Power Supply", key = "power-supply";
        const peer = { ...w.file(), suites: [{ id: "s1", name, [ref]: field }] };
        const load = (d) => {
            const data = { ...peer, [field]: array ? [d] : { [key]: d } };
            const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(r.without, []);
            assert.deepEqual(w.col.suites.map((s) => [s.name, s.key]), [[name, key]]);
            return r;
        };
        load(draft(key));
        review(w.project(name));
        const updated = load(draft(key, (d) => (d.tests[0].configuration = "new load")));
        assert.equal(updated.changes[0].reopened, 1);
        assert.equal(w.project(name).tests[0].review, null);
    }
});
test("attaching an empty saved project clears the gap before its manual review arrives", () => {
    const w = world(), name = "Meter";
    const peer = { ...w.file(), suites: [{ id: "s1", name, draft: { ...draft("dmm-cal"), tests: [] } }] };
    w.load([{ file: "legacy.json", ...files.open(Buffer.from(JSON.stringify(peer)), M.readable) }]);
    assert.equal(w.col.suites[0].needsDraft, true);
    const empty = M.project(name);
    w.col = C.attach(w.col, w.projects, [["saved", empty]]);
    w.projects.set("saved", empty);
    assert.equal(w.col.suites[0].needsDraft, undefined);
    assert.deepEqual(w.load([manualBackup(signedManual(name))]).problems, []);
    assert.equal(w.col.suites.length, 1);
    assert.equal(w.col.suites[0].project, "saved");
    assert.deepEqual(approvedSuites(w), [name]);
});
test("a shared table with a blank or damaged named cell keeps the other draft available", () => {
    for (const blank of [null, "", 0, false, { tests: [{ id: "t1", name: "Check" }] }, { events: [] }, '{"tests":null}',
        [{ tests: null }], { data: '{"events":[]}' }])
    for (const reverse of [false, true]) for (const suffix of ["", ".json"]) {
        const w = world(), p = M.project("PSU");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const suites = [{ id: "s1", name: "Meter", source: "batch" }, { id: "s2", name: p.name, source: "batch" }];
        const peer = { ...w.file(), suites, backups: [M.record(p)] };
        const load = (change) => {
            const cells = [["Meter" + suffix, draft("dmm-cal", change)], ["PSU" + suffix, blank]];
            const batch = Object.fromEntries(reverse ? cells.reverse() : cells);
            const opened = files.open(Buffer.from(JSON.stringify({ ...peer, batch })), M.readable);
            const r = w.load([{ file: "peer.json", ...opened }]);
            assert.deepEqual(r.without, ["PSU"]);
            assert.deepEqual(w.col.suites.map((s) => s.key), ["dmm-cal", null, "core"]);
            assert.deepEqual(approvedSuites(w), ["PSU [core]"]);
            return r;
        };
        load();
        review(w.project("Meter"));
        assert.equal(load((d) => (d.tests[0].configuration = "revised")).changes.find((c) => c.name === "Meter").reopened, 1);
    }
});
test("healthy drafts in a shared table survive unassigned damage and a signed namesake", () => {
    const unmarked = draft("meter");
    delete unmarked.format;
    for (const field of ["batch", "entries", "drafts", "projects", "files", "records", "backups"])
    for (const ref of ["source", "draft"]) for (const array of [false, true])
    for (const bad of [unmarked, "{", { ...draft("meter"), tests: 1 }, { ...draft("dmm-cal"), tests: 1 },
        { format: "procedure-review/1", tests: [] }, { format: "hardwaretest-review/1", events: [{}] }]) {
        const w = world(), name = "Power Supply", p = M.project("Meter");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const suites = [{ id: "s1", name, [ref]: field }, { id: "s2", name: "Meter", [ref]: field }];
        const peer = { ...w.file(), suites, signed: [M.record(p)] };
        const load = (broken, change) => {
            const supply = draft("power-supply", change), meter = broken ? bad : draft("meter");
            const key = broken && bad.format && !bad.project ? "unknown" : "meter";
            const table = array ? (ref === "source" ? [supply, meter] : [meter, supply]) :
                { [key]: meter, "power-supply": supply };
            const data = files.open(Buffer.from(JSON.stringify(ref === "source" ?
                { ...peer, [field]: table } : { [field]: table, ...peer })));
            const r = w.load([{ file: "peer.json", ...data }]);
            assert.deepEqual(r.without, broken ? ["Meter"] : []);
            assert.ok(!r.problems.some((x) => x.file === name));
            if (broken) assert.ok(r.problems.some((x) => x.file.toLowerCase() === "meter"));
            else assert.deepEqual(r.problems, []);
            assert.deepEqual(w.col.suites.map((s) => s.key), ["power-supply", broken ? null : "meter", "core"]);
            return r;
        };
        load(true);
        review(w.project(name));
        const change = (d) => (d.tests[0].configuration = "new load");
        assert.equal(load(true, change).changes.find((c) => c.name === name).reopened, 1);
        assert.deepEqual(approvedSuites(w), ["Meter [core]"]);
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        assert.deepEqual(restored.col.suites.map((s) => s.key), ["power-supply", null, "core"]);
        assert.deepEqual(approvedSuites(restored), ["Meter [core]"]);
        load(false, change);
        assert.deepEqual(approvedSuites(w), ["Meter [core]"]);
    }
});
test("a reference to the files source map leaves a readable draft available", () => {
    const w = world();
    const peer = { ...w.file(), suites: [{ id: "s1", name: "Supply", source: "files" }],
        files: { "origin.cs": { sha256: "abc" } }, entries: [draft("Supply")] };
    const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(peer))) }]);
    assert.deepEqual(r.problems, []);
    assert.deepEqual(r.without, []);
    assert.equal(w.col.suites.length, 1);
});
test("a table sharing a suite ID cannot give its signed backup priority over an exact draft", () => {
    for (const field of ["entries", "drafts", "projects", "files", "records", "backups"])
    for (const same of [true, false]) for (const reverse of [true, false]) {
        const w = world(), name = "Supply", p = M.project(same ? name : "supply");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const other = field === "drafts" ? "entries" : "drafts";
        const entries = [[field, [M.record(p)]], [other, [draft(name)]]];
        const data = { ...w.file(), suites: [{ id: field, name }], ...Object.fromEntries(reverse ? entries.reverse() : entries) };
        const r = w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) }]);
        assert.deepEqual(r.without, same ? [name] : []);
        assert.equal(w.col.suites[0].key, same ? null : name);
        assert.equal(!!w.file().suites[0].needsDraft, same);
        assert.deepEqual(approvedSuites(w), [same ? "Supply [core]" : p.name]);
    }
});
test("a returning exact namesake leaves the gap for a corrected draft or backup", () => {
    for (const field of ["entries", "slot"]) for (const reverse of [true, false]) for (const backup of [true, false]) {
        const w = world(), name = "Supply", held = M.project(name), fixed = M.project("supply");
        M.apply(held, { type: "import", data: draft("core") });
        review(held);
        M.apply(fixed, { type: "import", data: draft("supply") });
        const peer = { ...w.file(), suites: [{ id: field, name }] };
        const load = (value) => {
            const entries = [["entries", [value]], ["backups", [M.record(held)]]];
            const data = { ...peer, ...Object.fromEntries(reverse ? entries.reverse() : entries) };
            return w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) }]);
        };
        assert.deepEqual(load({ tests: draft("supply").tests, project: name }).without, [name]);
        assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
        const retry = load(backup ? M.record(fixed) : draft("supply"));
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, []);
        assert.deepEqual(w.col.suites.map((s) => s.key), ["supply", "core"]);
        assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
    }
});
test("a returning manual review keeps its owner and the corrected listing keeps its ID", () => {
    for (const firstDraft of [false, true])
    for (const key of ["supply", "Supply"]) for (const rename of ["", "Core supply", "SUPPLY"])
    for (const backup of [false, true]) for (const reverse of [false, true]) {
        const w = world(), name = "Supply", held = signedManual(name), fixed = M.project(key);
        M.apply(fixed, { type: "import", data: draft(key) });
        const peer = { ...w.file(), suites: [{ id: "slot", name }] };
        const input = (value) => {
            const entries = [["entries", [value]], ["backups", [M.record(held)]]];
            const data = { ...peer, ...Object.fromEntries(reverse ? entries.reverse() : entries) };
            return { file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) };
        };
        assert.deepEqual(w.load([input({ tests: draft(key).tests, project: name })]).without, [name]);
        const ids = w.col.suites.map((s) => s.id);
        assert.equal(ids.length, 2);
        if (rename) w.col.suites[1].name = rename;
        if (firstDraft) M.apply(held, { type: "import", data: draft("core") });
        const heldKey = firstDraft ? "core" : null;
        const corrected = input(backup ? M.record(fixed) : draft(key));
        const filled = C.fill(corrected.data, w.col, w.projects);
        const copy = world({ ...C.read(filled.data), id: "copy" });
        assert.deepEqual(copy.load([file(filled.data, "copy.json", "collection")]).problems, []);
        assert.deepEqual(copy.col.suites.map((s) => s.key), [key, heldKey]);
        assert.deepEqual(copy.col.suites.map((s) => !!copy.projects.get(s.project)?.tests[0]?.review), [false, true]);
        const retry = w.load([corrected]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, []);
        assert.deepEqual(w.col.suites.map((s) => s.id), ids);
        assert.deepEqual(w.col.suites.map((s) => s.key), [key, heldKey]);
        if (firstDraft && !rename)
            assert.deepEqual(retry.changes.find((c) => c.suite === 1).sameNameIds, [ids[0]]);
        const rows = w.col.suites.map((s) => ({ ...s, project: w.projects.get(s.project) }));
        const tests = C.sheets(w.col, rows).find((s) => s.name === "Tests").rows;
        assert.deepEqual(tests.filter((r) => r.includes("Mel")).map((r) => r[0]), [rename || name + " [" + (heldKey ?? ids[1]) + "]"]);
    }
});
test("a saved gap keeps its correction beside a similar returning review on update and copy", () => {
    for (const local of [true, false]) for (const manual of [true, false]) for (const name of ["Supply", "supply", "SUPPLY"])
    for (const key of ["supply", "Supply"]) for (const reverse of [true, false]) {
        const w = world(), held = manual ? signedManual(name) : M.project(name);
        if (local) w.col = C.expect(w.col, ["Supply"]);
        if (!manual) {
            M.apply(held, { type: "import", data: draft("core") });
            review(held);
        }
        const peer = { ...w.file(), suites: [{ id: "slot", name: "Supply" }] };
        const input = (value) => {
            const pairs = [["entries", value ? [value] : []], ["backups", [M.record(held)]]];
            const data = { ...peer, ...Object.fromEntries(reverse ? pairs.reverse() : pairs) };
            return { file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) };
        };
        assert.deepEqual(w.load([input({ tests: draft(key).tests, project: "Supply" })]).without, ["Supply"]);
        const ids = w.col.suites.map((s) => s.id);
        assert.equal(ids.length, 2);
        assert.equal(ids[0] !== "slot", local);
        const pending = w.load([input()]);
        assert.deepEqual(pending.problems, []);
        assert.deepEqual(pending.without, ["Supply"]);
        M.apply(held, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Update" });
        const corrected = input(draft(key));
        const filled = C.fill(corrected.data, w.col, w.projects);
        const copy = world({ ...C.read(filled.data), id: "copy" });
        for (const target of [copy, w]) {
            const result = target.load([target === w ? corrected : file(filled.data, "copy.json", "collection")]);
            assert.deepEqual(result.problems, []);
            assert.deepEqual(result.without, []);
            assert.deepEqual(target.col.suites.map((s) => s.key), [key, manual ? null : "core"]);
            const rows = target.col.suites.map((s) => ({ ...s, project: target.projects.get(s.project) }));
            assert.equal(rows[0].id, target === w ? ids[0] : "slot");
            assert.deepEqual(rows[1].project.events, held.events);
            const tests = C.sheets(target.col, rows).find((s) => s.name === "Tests").rows;
            assert.deepEqual(tests.filter((r) => r.includes("Mel")).map((r) => r[0]),
                [name === "Supply" ? name + " [" + (rows[1].key ?? rows[1].id) + "]" : name]);
        }
        assert.deepEqual(w.col.suites.map((s) => s.id), ids);
    }
});
test("a divergent manual review cannot use its first draft to replace saved decisions", () => {
    const w = world(), held = signedManual("Supply"), fork = forkManual(held);
    M.apply(fork, { type: "import", data: draft("core") });
    const peer = { ...w.file(), suites: [{ id: "slot", name: held.name }] };
    const load = (value, backup) => {
        const data = { ...peer, entries: [value], backups: [M.record(backup)] };
        return w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) }]);
    };
    assert.deepEqual(load({ tests: draft("supply").tests, project: "Supply" }, held).without, ["Supply"]);
    const id = w.col.suites[1].project;
    const retry = load(draft("supply"), fork);
    assert.ok(retry.problems.some((p) => /different review work/.test(p.message)));
    assert.deepEqual(w.projects.get(id).events, held.events);
    assert.ok(!w.col.suites.some((s) => s.key === "core"));
});
test("a similarly named draft returns to its reviewed suite before the repair", () => {
    for (const local of [true, false]) for (const name of ["supply", "SUPPLY", "Sup-ply"]) {
        const w = world();
        if (local) w.col = C.expect(w.col, ["Supply"]);
        const peer = { ...w.file(), suites: [{ id: "slot", name: "Supply" }], drafts: [draft(name)] };
        const load = (entries) => w.load([{ file: "rack.json", ...files.open(
            Buffer.from(JSON.stringify({ ...peer, entries })), M.readable) }]);
        assert.deepEqual(load([{ tests: draft(name).tests, project: "Supply" }]).without, ["Supply"]);
        const ids = w.col.suites.map((s) => s.id);
        review(w.projects.get(w.col.suites[1].project));
        const pending = load([]);
        assert.deepEqual(pending.problems, []);
        assert.deepEqual(pending.without, ["Supply"]);
        assert.deepEqual(w.col.suites.map((s) => s.id), ids);
        assert.deepEqual(approvedSuites(w), [name]);
    }
});
test("a returning draft leaves the corrected namesake in its original listing", () => {
    for (const reverse of [true, false]) for (const backup of [true, false]) {
        const w = world(), name = "Supply", fixed = M.project("supply");
        M.apply(fixed, { type: "import", data: draft("supply") });
        const peer = { ...w.file(), suites: [{ id: "slot", name }] };
        const input = (value) => {
            const pairs = [["entries", value ? [value] : []], ["drafts", [draft(name)]]];
            const data = { ...peer, ...Object.fromEntries(reverse ? pairs.reverse() : pairs) };
            return { file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) };
        };
        assert.deepEqual(w.load([input({ tests: draft(name).tests, project: name })]).without, [name]);
        const ids = w.col.suites.map((s) => s.id);
        review(w.projects.get(w.col.suites[1].project));
        assert.deepEqual(w.load([input()]).without, [name]);
        assert.deepEqual(w.col.suites.map((s) => s.id), ids);
        const corrected = input(backup ? M.record(fixed) : draft("supply"));
        const filled = C.fill(corrected.data, w.col, w.projects);
        const copy = world({ ...C.read(filled.data), id: "copy" });
        const fresh = copy.load([file(filled.data, "copy.json", "collection")]);
        assert.deepEqual(fresh.problems, []);
        assert.deepEqual(fresh.without, []);
        assert.deepEqual(copy.col.suites.map((s) => s.key), ["supply", name]);
        // Both drafts are present. Only the original holds a local decision.
        assert.deepEqual(approvedSuites(copy), []);
        const retry = w.load([corrected]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, []);
        assert.deepEqual(w.col.suites.map((s) => s.id), ids);
        assert.deepEqual(w.col.suites.map((s) => s.key), ["supply", name]);
        assert.deepEqual(approvedSuites(w), ["Supply [Supply]"]);
    }
});
test("the 200 suite limit counts resolved listings after matching a returning backup", () => {
    const w = world(), name = "Supply", held = M.project(name);
    M.apply(held, { type: "import", data: draft("core") });
    review(held);
    const suites = [{ id: "slot", name }, ...Array.from({ length: 198 }, (_, i) => ({ id: "s" + i, name: "Other " + i }))];
    const peer = { ...w.file(), suites };
    const load = (value) => {
        const data = { ...peer, entries: [value, M.record(held)] };
        const opened = files.open(Buffer.from(JSON.stringify(data)), M.readable);
        C.read(opened.data);
        return w.load([{ file: "rack.json", ...opened }]);
    };
    assert.equal(load({ tests: draft(name).tests, project: name }).without.length, 199);
    const ids = w.col.suites.map((s) => s.id);
    assert.equal(ids.length, 200);
    const retry = load(draft(name));
    assert.deepEqual(retry.problems, []);
    assert.equal(retry.without.length, 198);
    assert.deepEqual(w.col.suites.map((s) => s.id), ids);
    assert.equal(w.col.suites[0].key, name);
    assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
});
test("temporary rows allow a refused entry but never a 201st suite", () => {
    const w = world(), suites = Array.from({ length: 200 }, (_, i) => ({ id: "s" + i, name: "Suite " + i }));
    const peer = { ...w.file(), suites };
    const load = (extra) => {
        const data = { ...peer, drafts: [draft("s0"), extra] };
        return w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data)), M.readable) }]);
    };
    assert.throws(() => load(draft("extra")), /Split collections larger than 200 suites/);
    assert.equal(w.col.suites.length, 0);
    assert.equal(load({ ...draft("extra"), tests: [] }).problems.length, 1);
    assert.equal(w.col.suites.length, 200);
    assert.equal(w.col.suites[0].key, "s0");
});
test("a healthy table sharing a suite ID leaves its name match available", () => {
    const w = world();
    const data = { ...w.file(), suites: [{ id: "entries", name: "Power Supply" }, { id: "other", name: "Other" }],
        entries: { other: draft("other") }, drafts: [draft("power-supply")] };
    const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
    assert.deepEqual(r.problems, []);
    assert.deepEqual(w.col.suites.map((s) => s.key), ["power-supply", "other"]);
});
test("damage in a different suite does not reserve the table name", () => {
    const bad = draft("other");
    delete bad.format;
    for (const field of ["entries", "drafts", "projects", "files", "records", "backups"])
    for (const broken of [{ other: bad }, { other: "{" }, { other: "" }, [bad], { "other.json": null }])
    for (const existing of [false, true]) {
        const w = world(), name = "Power Supply";
        const suites = [{ id: field, name }, { id: "other", name: "Other" }];
        const peer = { ...w.file(), suites };
        const load = (value, change) => {
            const data = { ...peer, [field]: value, batch: [draft("power-supply", change)] };
            return w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        };
        if (existing) {
            load(undefined);
            review(w.project(name));
        }
        const change = (d) => (d.tests[0].configuration = "new load");
        const r = load(broken, change);
        assert.deepEqual(r.without, ["Other"]);
        assert.deepEqual(r.problems.map((x) => x.file), ["Other"]);
        assert.ok(r.problems[0].message.includes(field + "["));
        assert.deepEqual(w.col.suites.map((s) => [s.name, s.key]), [[name, "power-supply"], ["Other", null]]);
        if (existing) assert.equal(w.project(name).tests[0].review, null);
        assert.deepEqual(load({ other: draft("other") }, change).problems, []);
        assert.deepEqual(w.col.suites.map((s) => s.key), ["power-supply", "other"]);
    }
});
test("a readable table cell under a literal list key cannot turn the table into a damaged review", () => {
    for (const [title, list] of [["project", "tests"], ["name", "events"]]) {
        const w = world();
        const suites = [{ id: title, name: "Alpha" }, { id: list, name: "Beta" }, { id: "s3", name: "Supply" }];
        const data = { ...w.file(), suites, entries: { [title]: "Supply", [list]: draft("beta") }, drafts: [draft("Supply")] };
        const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        assert.deepEqual(r.without, ["Alpha"]);
        assert.deepEqual(r.problems.map((x) => x.file), ["Alpha"]);
        assert.deepEqual(w.col.suites.map((s) => s.key), [null, "beta", "Supply"]);
    }
});
test("a manual backup keeps its shortened or trimmed name when a field also names a suite", () => {
    for (const name of ["A".repeat(170), " Supply "])
    for (const key of ["events", "name"]) for (const reverse of [true, false]) {
        const w = world(), label = files.suiteLabel(name);
        const p = M.project(label), intended = M.project(name);
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        M.apply(intended, { type: "add", names: ["By hand"], group: "Own" });
        const suites = [{ id: "slot", name: label }, { id: key, name: "Other" }];
        if (reverse) suites.reverse();
        const peer = { ...w.file(), suites, backups: [M.record(p)] };
        for (const broken of [true, false]) {
            const backup = { ...M.record(intended), name };
            if (broken) delete backup.format;
            // Without a draft ID the two backups share the same display
            // name. Identify the repaired manual history by its suite ID.
            const entries = broken ? backup : { slot: backup };
            const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, entries }))) }]);
            assert.deepEqual(r.without, broken ? suites.map((s) => s.name) : ["Other"]);
            assert.deepEqual(approvedSuites(w), [label + " [core]"]);
            if (broken) {
                const input = files.open(Buffer.from(JSON.stringify({ ...peer, entries: { ...M.record(intended), name } })));
                const ambiguous = C.plan(w.col, w.projects, [{ file: "peer.json", ...input }]);
                assert.deepEqual(ambiguous.without, r.without);
                const separate = ambiguous.changes.find((c) => c.action === "new");
                assert.equal(separate.suite, w.col.suites.length);
                if (intended.name !== label) assert.equal(separate.confirmMatch, label);
            } else {
                assert.deepEqual(r.problems, []);
                assert.deepEqual(w.project(label).events, intended.events);
            }
        }
    }
});
test("a healthy sibling beside a broken list cannot release the signed namesake", () => {
    for (const reverse of [true, false]) for (const backup of [true, false]) {
        const w = world(), p = M.project("Supply");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const slot = { id: "slot", name: p.name, ...(backup ? {} : { source: "psu" }) };
        const peer = { ...w.file(), suites: [slot], backups: [M.record(p)] };
        const load = (value) => {
            const other = draft("other");
            const entries = reverse ? { other, ...value } : { ...value, other };
            return w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, entries }))) }]);
        };
        const r = load(backup ? { name: p.name, events: 2 } : { project: "psu", tests: 2 });
        assert.deepEqual(r.without, [p.name]);
        assert.ok(r.problems.some((x) => x.file === p.name));
        assert.equal(w.col.suites.find((s) => s.name === "other").key, "other");
        assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
        assert.deepEqual(load({ slot: draft("psu") }).problems, []);
        assert.equal(w.col.suites.find((s) => s.id === slot.id).key, "psu");
        assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
    }
});
test("explicit review entries with a broken list still protect the draft ID", () => {
    for (const entries of [{ project: "psu", tests: 2 }, { other: { project: "psu", tests: 2 } },
        { project: "", tests: { project: "psu", tests: 2 } }]) {
        const w = world(), p = M.project("Supply");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const data = { ...w.file(), suites: [{ id: "slot", name: p.name, source: "psu" }],
            entries, backups: [M.record(p)] };
        const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        assert.deepEqual(r.without, [p.name]);
        assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
    }
});
test("summary counts never hide nested review versions or compete as a second draft", () => {
    const w = world(), d = draft("psu"), bad = draft("other");
    delete bad.format;
    const open = (status) => files.open(Buffer.from(JSON.stringify({ ...w.file(), suites: [{ id: "s", name: "Supply", draft: d, status }] })));
    assert.deepEqual(open(bad).data.suites[0].unread, ["draft", "status"]);
    for (const summary of [{ project: "rack", tests: 2 }, { name: "Rack", events: 3 }, { name: "Rack", events: null }]) {
        assert.throws(() => open({ ...summary, data: [{ format: "procedure-review/2" }] }), /newer/);
        assert.deepEqual(open({ ...summary, data: [bad] }).data.suites[0].unread, ["draft", "status"]);
    }
});
test("a serialized record inside a wrapper reserves its own draft ID before a signed name match", () => {
    for (const table of ["entries", "batch"])
    for (const item of [draft("psu"), JSON.stringify(draft("psu"))])
    for (const wrapper of [{ data: item }, [item], [draft("other"), item], [item, draft("other")],
        { project: "rack", tests: 2, data: [draft("other"), item] }, { name: "Rack", events: 3, data: item },
        { project: "rack", tests: null, data: [item] }, { nested: { name: "Rack", events: null, data: item } }])
    for (const value of [wrapper, JSON.stringify(wrapper)]) {
        const w = world(), p = M.project("Supply");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const peer = { ...w.file(), suites: [{ id: "slot", name: p.name, source: "psu" }], backups: [M.record(p)] };
        for (const broken of [true, false]) {
            const entries = { "arbitrary.json": broken ? value : draft("psu") };
            const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, [table]: entries }))) }]);
            assert.deepEqual(r.without, broken ? [p.name] : []);
            assert.equal(r.problems.length, Number(broken));
            assert.deepEqual(w.col.suites.map((s) => s.key), [broken ? null : "psu", "core"]);
            assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
        }
    }
});
test("one damaged entry shared by two listings is reported once when a draft fills either listing", () => {
    for (const reverse of [false, true]) for (const filled of ["slot1", "slot2"]) {
        const w = world(), suites = [{ id: "slot1", name: "Supply", source: "psu" }, { id: "slot2", name: "Meter" }];
        const data = { ...w.file(), suites: reverse ? suites.reverse() : suites,
            entries: { bad: [draft("psu"), M.record(M.project("Meter"))] }, drafts: [draft(filled)] };
        const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        const missing = filled === "slot1" ? "Meter" : "Supply";
        assert.deepEqual(r.without, [missing]);
        assert.deepEqual(r.problems.map((x) => x.file), [missing]);
        assert.match(r.problems[0].message, /entries\[bad\]/);
        assert.deepEqual(w.col.suites.map((s) => s.key), suites.map((s) => s.id === filled ? filled : null));
    }
});
test("all names and IDs in a refused array protect their own listings", () => {
    for (const reverse of [false, true]) {
        const w = world(), a = M.project("Supply"), b = M.project("Meter");
        M.apply(a, { type: "import", data: draft("core") });
        review(a);
        M.apply(b, { type: "import", data: draft("volts") });
        review(b);
        const suites = [{ id: "slot", name: a.name, source: "psu" }, { id: "slot2", name: b.name }];
        const wrapped = [draft("psu"), M.record(M.project("Meter"))];
        const data = { ...w.file(), suites, backups: [M.record(a), M.record(b)],
            entries: { bad: reverse ? wrapped.reverse() : wrapped } };
        const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        assert.deepEqual(r.without, ["Supply", "Meter"]);
        assert.deepEqual(approvedSuites(w), ["Supply [core]", "Meter [volts]"]);
    }
});
test("a damaged keyed manual backup can recover only its previously paired local review", () => {
    const w = world(), own = signedManual("Supply", "2026-01-01T00:00:00.000Z");
    w.load([manualBackup(own)]);
    const peer = w.file();
    const open = (name, entry) => files.open(Buffer.from(JSON.stringify({
        ...peer, suites: [{ id: "r1", name }], entries: { r1: entry },
    }))).data;
    const input = (data) => file(data, "peer.json", "collection");
    assert.deepEqual(w.load([input(open("Supply", M.record(own)))]).problems, []);
    assert.equal(w.col.suites[0].pairedRow.reference, "r1");
    w.col.suites[0].name = "Local PSU";
    const withDraft = structuredClone(own);
    M.apply(withDraft, { type: "import", data: draft("psu") });
    for (const other of [signedManual("Supply", "2026-01-02T00:00:00.000Z"), forkManual(own), own, withDraft]) {
        const broken = M.record(other);
        delete broken.format;
        const filled = C.fill(open("Peer Bench", broken), w.col, w.projects);
        assert.deepEqual(filled.carried, other === own || other === withDraft ? ["Local PSU"] : []);
        const copy = world({ ...C.read(filled.data), id: "copy" });
        const r = copy.load([input(filled.data)]);
        assert.equal(r.problems.length, 1);
        assert.deepEqual(approvedSuites(copy), filled.carried);
        assert.deepEqual(approvedSuites(w), ["Local PSU"]);
    }
});
test("a backup missing its format still protects its exact name against a similar draft", () => {
    const w = world(), p = M.project("Power supply");
    M.apply(p, { type: "import", data: draft("psu") });
    review(p);
    const peer = { ...w.file(), suites: [{ id: "slot", name: p.name }] };
    for (const broken of [true, false]) {
        const backup = M.record(p);
        if (broken) delete backup.format;
        const data = { ...peer, entries: [backup, draft("power-supply")] };
        const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        assert.deepEqual(r.without, broken ? [p.name] : []);
        assert.equal(r.problems.length, Number(broken));
        assert.deepEqual(w.col.suites.map((s) => s.key), [broken ? null : "psu", "power-supply"]);
        assert.deepEqual(approvedSuites(w), broken ? [] : [p.name]);
    }
});
test("a long damaged backup name keeps its suite beside a returning review through correction", () => {
    const name = "A".repeat(170), label = name.slice(0, 160);
    for (const reverse of [false, true]) for (const original of [label, name]) {
        const w = world(), p = M.project(original), q = M.project(name);
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        M.apply(q, { type: "import", data: draft("psu") });
        const peer = { ...w.file(), suites: [{ id: "slot", name: label }] };
        for (const broken of [true, false]) {
            const backup = M.record(q);
            if (broken) delete backup.format;
            const entries = reverse ? [M.record(p), backup] : [backup, M.record(p)];
            const result = w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, entries }))) }]);
            assert.deepEqual(result.without, broken ? [label] : []);
            assert.equal(result.problems.length, Number(broken));
            assert.deepEqual(w.col.suites.map((s) => s.key), [broken ? null : "psu", "core"]);
            assert.deepEqual(approvedSuites(w), [label + " [core]"]);
            if (!broken) assert.ok(result.changes.some((c) => c.confirmMatch === label));
        }
    }
});
for (const local of [true, false])
test("a corrected draft fills the expected suite beside a returning namesake · local ID " + local, () => {
    for (const padded of [false, true]) for (const reverse of [false, true])
    for (const rename of [true, false]) for (const kind of ["filename", "draft", "backup"]) {
        const name = "Supply", p = M.project(name), w = world();
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        if (local) w.col = C.expect(w.col, [name]);
        const peer = { ...world().file(), suites: [{ id: "slot", name: padded ? " Supply " : name }] };
        const key = kind === "draft" ? name : "expected";
        const q = M.project(name);
        M.apply(q, { type: "import", data: draft(key) });
        const input = (bad) => {
            const entry = kind === "backup" ? M.record(q) : draft(key);
            if (bad) delete entry.format;
            const pair = [["Supply.json", kind === "filename" && bad ? "{" : entry], ["second", M.record(p)]];
            if (reverse) pair.reverse();
            const entries = kind === "filename" ? Object.fromEntries(pair) : pair.map(([, x]) => x);
            return { file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, entries }))) };
        };
        const first = w.load([input(true)]);
        assert.deepEqual(first.without, [name]);
        assert.equal(first.problems.length, 1);
        assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        assert.deepEqual(restored.col.suites.map((s) => s.key), [null, "core"]);
        assert.deepEqual(approvedSuites(restored), ["Supply [core]"]);
        if (rename) w.col.suites[1].name = "Core supply";
        const filled = C.fill(input(false).data, w.col, w.projects);
        const copy = world({ ...C.read(filled.data), id: "copy" });
        for (const target of [copy, w]) {
            const retry = target.load([target === copy ? file(filled.data, "saved.json", "collection") : input(false)]);
            assert.deepEqual(retry.problems, []);
            assert.deepEqual(retry.without, []);
            assert.deepEqual(target.col.suites.map((s) => s.key), [key, "core"]);
            assert.deepEqual(approvedSuites(target), [rename && target === w ? "Core supply" : "Supply [core]"]);
            if (kind === "filename") assert.equal(retry.changes[0].confirmMatch, name);
        }
    }
});
for (const ref of ["source", "draft", "id"])
test("a missing format marker leaves a project ID reserved for correction · " + ref, () => {
    for (const array of [true, false]) for (const reverse of [false, true]) for (const backup of [false, true]) {
        const p = M.project("Supply"), w = world();
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const row = ref === "id" ? { id: "psu", name: p.name } : { id: "slot", name: p.name, [ref]: "psu" };
        const peer = { ...w.file(), suites: [row] };
        const input = (broken) => {
            const project = M.project("Intended");
            M.apply(project, { type: "import", data: draft("psu") });
            const item = backup ? M.record(project) : draft("psu");
            if (broken) delete item.format;
            const pair = [["expected.json", reverse ? JSON.stringify(item) : item], ["second", M.record(p)]];
            if (reverse) pair.reverse();
            const entries = array ? pair.map(([, x]) => x) : Object.fromEntries(pair);
            return { file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, entries }))) };
        };
        const first = w.load([input(true)]);
        assert.deepEqual(first.without, ["Supply"]);
        assert.match(first.problems[0].message, /cannot read/);
        assert.deepEqual(w.col.suites.map((s) => s.key), [null, "core"]);
        assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
        const saved = world();
        saved.load([file(w.file(), "saved.json", "collection")]);
        const retry = saved.load([input(false)]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, []);
        assert.deepEqual(saved.col.suites.map((s) => s.key), ["psu", "core"]);
        assert.deepEqual(approvedSuites(saved), ["Supply [core]"]);
    }
});
test("a filename clash reserves all similar matches on either side in both row orders", () => {
    for (const reverse of [false, true]) for (const byFile of [false, true])
    for (const occupied of [false, true]) for (const name of ["Power Supply", "Power_Supply"]) {
        const w = world(), p = M.project(name);
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const suites = [{ id: "one", name: "Power-Supply" }, { id: "two", name: "Power_Supply" }];
        if (reverse) suites.reverse();
        suites.push({ id: "three", name: "Other", ...(occupied && { draft: draft("original") }) });
        const misplaced = M.project(byFile ? "Other" : "Power Supply");
        M.apply(misplaced, { type: "import", data: draft("misplaced") });
        const entries = { [(byFile ? "Power Supply" : "Other") + ".json"]: M.record(misplaced), second: M.record(p) };
        const opened = files.open(Buffer.from(JSON.stringify({ ...w.file(), suites, entries })), M.readable);
        assert.ok(opened.data.suites.slice(0, 2).every((s) => s.needsDraft));
        const plan = w.load([{ ...opened, file: "rack.json" }]);
        assert.match(plan.problems[0].message, /file name fits/);
        assert.deepEqual(plan.without, suites.slice(0, occupied ? 2 : 3).map((s) => s.name));
        assert.deepEqual(w.col.suites.map((s) => s.key), [null, null, occupied ? "original" : null, "core"]);
        assert.deepEqual(approvedSuites(w), [name === "Power Supply" ? name : name + " [core]"]);
    }
});
test("a filename clash protects every equivalent listing from a separate signed backup", () => {
    for (const [a, b] of [["Power Supply", "Power  Supply"], ["Mètre A", "Me\u0300tre A"]])
    for (const reverse of [false, true]) for (const byFile of [false, true]) {
        const w = world(), p = M.project(a);
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const suites = [{ id: "one", name: a }, { id: "two", name: b }, { id: "three", name: "Other" }];
        if (reverse) suites.reverse();
        const misplaced = M.project(byFile ? "Other" : a);
        M.apply(misplaced, { type: "import", data: draft("misplaced") });
        const entries = { [(byFile ? a : "Other") + ".json"]: M.record(misplaced), second: M.record(p) };
        const input = { ...w.file(), suites, entries };
        const opened = files.open(Buffer.from(JSON.stringify(input)), M.readable);
        const plan = w.load([{ ...opened, file: "rack.json" }]);
        assert.match(plan.problems[0].message, /file name fits/);
        assert.deepEqual(plan.without, suites.map((s) => s.name));
        assert.deepEqual(w.col.suites.map((s) => s.key), [null, null, null, "core"]);
        assert.deepEqual(approvedSuites(w), [a + " [core]"]);
    }
});
test("a withdrawal supersedes a manual sign-off across equivalent name spellings", () => {
    for (const [a, b] of [["Load 10 µA", "Load 10 μA"], ["Mètre A", "Me\u0300tre A"], ["Power Supply", "Power  Supply"]])
    for (const [first, last] of [[a, b], [b, a]]) {
        const old = signedManual(first), withdrawn = structuredClone(old);
        withdrawn.name = last;
        M.apply(withdrawn, { type: "reopen", id: 1 });
        for (const name of [a, b]) for (const reverse of [false, true]) {
            const w = world(C.expect(C.create("Rack"), [name]));
            const inputs = [manualBackup(old), manualBackup(withdrawn)];
            const result = w.load(reverse ? inputs.reverse() : inputs);
            assert.deepEqual(w.col.suites.map((s) => s.name), [name]);
            assert.deepEqual(w.project(name).events, withdrawn.events);
            assert.deepEqual(approvedSuites(w), []);
            assert.match(result.problems[0].message, /predates the newer backup/);
        }
        const local = world();
        local.load([manualBackup(old)]);
        assert.deepEqual(local.load([manualBackup(withdrawn)]).problems, []);
        assert.deepEqual(local.project(first).events, withdrawn.events);
        assert.equal(local.project(first).name, first);
    }
});
test("populated namesakes identify the destination before a renamed or first-draft withdrawal", () => {
    for (const rename of [false, true]) for (const firstDraft of [false, true]) for (const reverse of [false, true]) {
        if (!rename && !firstDraft) continue;
        const w = world(), p = signedManual("Power Supply"), q = M.project("Power  Supply");
        M.apply(q, { type: "add", names: ["Other"], group: "Old" });
        const suites = [{ id: "first", name: p.name, project: M.record(p) }, { id: "second", name: q.name, project: M.record(q) }];
        if (reverse) suites.reverse();
        w.load([file({ ...w.file(), suites }, "rack.json", "collection")]);
        const index = reverse ? 1 : 0;
        if (rename) C.renameSuite(w.col.suites[index], q.name, p);
        if (firstDraft) M.apply(p, { type: "import", data: draft("new") });
        M.apply(p, { type: "reopen", id: 1 });
        const before = w.file();
        const result = C.plan(w.col, w.projects, [manualBackup(p)]);
        assert.deepEqual(result.problems, []);
        assert.equal(result.changes[0].suite, index);
        assert.equal(result.changes[0].confirmMatch, w.col.suites[index].name);
        assert.deepEqual(result.changes[0].sameNameIds, ["second"]);
        assert.deepEqual(w.file(), before);
    }
});
test("a separate copy confirms a manual update beside a carried populated namesake", () => {
    for (const loose of [false, true]) for (const firstDraft of [false, true]) for (const reverse of [false, true]) {
        const w = world(), p = signedManual("Power Supply"), q = M.project("Power  Supply");
        M.apply(q, { type: "add", names: ["Other"], group: "Old" });
        const suites = [{ id: "first", name: p.name, project: M.record(p) }, { id: "second", name: q.name, project: M.record(q) }];
        if (reverse) suites.reverse();
        w.load([file({ ...w.file(), suites }, "rack.json", "collection")]);
        const before = w.file(), index = reverse ? 1 : 0;
        if (firstDraft) M.apply(p, { type: "import", data: draft("new") });
        M.apply(p, { type: "reopen", id: 1 });
        const input = { ...before, suites: suites.map(({ id, name }) => ({ id, name })) };
        if (loose) input.entries = { "update.json": M.record(p) };
        else input.suites[index].project = M.record(p);
        const opened = files.open(Buffer.from(JSON.stringify(input)), M.readable);
        const filled = C.fill(opened.data, w.col, w.projects);
        const copy = world({ ...C.read(filled.data), id: "copy" });
        const result = copy.load([file(filled.data, "copy.json", "collection")]);
        // With no draft ID a loose withdrawal competes with the older
        // stored backup. Only the withdrawal may reach the copy.
        if (loose && !firstDraft) {
            assert.equal(result.problems.length, 1);
            assert.match(result.problems[0].message, /predates the newer backup/);
        } else assert.deepEqual(result.problems, []);
        const update = result.changes.find((c) => c.suite === index);
        assert.equal(update.confirmMatch, p.name);
        assert.deepEqual(update.sameNameIds, ["second"]);
        assert.equal(result.changes.find((c) => c.suite !== index).confirmMatch, undefined);
        assert.deepEqual(copy.project(p.name).events, p.events);
        assert.deepEqual(copy.project(q.name).events, q.events);
        assert.deepEqual(w.file(), before);
    }
});
test("a separate copy respects explicit rows for a one-event template across equivalent spellings", () => {
    for (const name of ["Load 10 μA", "Load 10 µA"]) for (const both of [false, true]) {
        const w = world(), p = M.project("Load 10 μA");
        M.apply(p, { type: "add", names: ["Meter"], group: "Old" });
        w.load([manualBackup(p)]);
        const [{ id }] = w.col.suites;
        M.apply(p, { type: "add", names: ["Current"], group: "Old" });
        const input = { ...w.file(), suites: [{ id: "new", name, project: { ...M.record(p), name } }] };
        if (both) input.suites.unshift({ id, name: p.name });
        const opened = files.open(Buffer.from(JSON.stringify(input)), M.readable);
        const filled = C.fill(opened.data, w.col, w.projects);
        assert.deepEqual(filled.carried, both ? [p.name] : []);
        assert.deepEqual(filled.data.suites.map((s) => s.project.events), both ? [p.events.slice(0, 1), p.events] : [p.events]);
        const result = w.load([file(opened.data, "rack.json", "collection")]);
        assert.deepEqual(result.problems, []);
        assert.deepEqual(w.col.suites.map((s) => s.id), both ? [id, "new"] : [id]);
        assert.deepEqual(w.projects.get(w.col.suites.at(-1).project).events, p.events);
    }
});
test("a populated manual namesake needs an explicit choice even with equivalent spelling", () => {
    for (const [a, b] of [["Power Supply", "Power  Supply"], ["Mètre A", "Me\u0300tre A"]])
    for (const reverse of [false, true]) {
        const w = world(), p = signedManual(a), q = M.project(b);
        M.apply(q, { type: "add", names: ["Other"], group: "Old" });
        const suites = [{ id: "first", name: a, project: M.record(p) }, { id: "second", name: b, project: M.record(q) }];
        if (reverse) suites.reverse();
        w.load([file({ ...w.file(), suites }, "rack.json", "collection")]);
        M.apply(p, { type: "reopen", id: 1 });
        const r = C.plan(w.col, w.projects, [manualBackup(p)]);
        assert.deepEqual(r.changes, []);
        assert.match(r.problems[0].message, /More than one suite/);
        const chosen = w.load([manualBackup(p)], reverse ? 1 : 0);
        assert.deepEqual(chosen.problems, []);
        assert.deepEqual(w.project(a).events, p.events);
        assert.deepEqual(w.project(b).events, q.events);
    }
});
test("a damaged filename cannot reserve a different literal suite ID or source reference", () => {
    for (const [a, b] of [["Mètre", "Me\u0300tre"], ["Power Supply", "Power  Supply"]]) for (const field of ["id", "source"]) {
        const row = { id: "slot", name: "Other", [field]: a + ".json" };
        const entries = { [b + ".json"]: null, [a + ".json"]: draft("expected") };
        const peer = { ...world().file(), suites: [row], entries };
        const { data } = files.open(Buffer.from(JSON.stringify(peer)), M.readable);
        assert.deepEqual(data.unreadEntries, [b + ".json"]);
        assert.equal(data.suites[0].draft.project, "expected");
        assert.equal(data.suites[0].unreadReference, undefined);
    }
});
for (const ref of ["draft", "source", "id", "stem", "name", "hint", "spaces", "accent"])
test("an unreadable dictionary value keeps its listing separate from a signed namesake · " + ref, () => {
    for (const bad of [null, "", " \t", "{", false, 0, {}, [draft("psu")], { data: draft("psu") },
        { project: "psu", tests: null }]) for (const reverse of [true, false]) {
        const w = world(), name = ref === "accent" ? "Mètre A" : "Power supply", p = M.project(name);
        M.apply(p, { type: "import", data: draft("power-supply") });
        review(p);
        const row = { id: ref === "id" ? "psu.json" : ref === "stem" ? "psu" : "slot", name };
        if (ref === "draft" || ref === "source") row[ref] = "psu.json";
        if (ref === "hint") row.source = "psu";
        const peer = { ...w.file(), suites: [row] };
        const input = (entry) => {
            const label = { name, spaces: "Power  supply", accent: "Me\u0300tre A" }[ref] ?? "psu";
            const values = [[label + ".json", entry], ["second", M.record(p)]];
            if (reverse) values.reverse();
            return { file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, entries: Object.fromEntries(values) }))) };
        };
        const r = w.load([input(bad)]);
        assert.deepEqual(r.without, [name]);
        assert.deepEqual(r.problems.map((x) => x.file), [name]);
        assert.match(r.problems[0].message, /cannot read/);
        assert.deepEqual(w.col.suites.map((s) => s.key), [null, "power-supply"]);
        assert.deepEqual(approvedSuites(w), [name + " [power-supply]"]);
        const corrected = M.project(name);
        M.apply(corrected, { type: "import", data: draft("psu") });
        for (const value of [draft("psu"), M.record(corrected)]) {
            const restored = world();
            restored.load([file(w.file(), "saved.json", "collection")]);
            const retry = restored.load([input(value)]);
            assert.deepEqual(retry.problems, []);
            assert.deepEqual(retry.without, []);
            assert.deepEqual(restored.col.suites.map((s) => s.key), ["psu", "power-supply"]);
            assert.deepEqual(approvedSuites(restored), [name + " [power-supply]"]);
        }
    }
});
for (const field of ["draft", "backup", "project", "source"])
test("an unreadable inline payload reserves the listing beside a signed namesake · " + field, () => {
    const invalid = [[draft("psu")], { data: draft("psu") }, { format: "other/1" }, JSON.stringify([draft("psu")])];
    if (field !== "source") invalid.push(false, 0, " \t");
    for (const bad of invalid) {
        const w = world(), p = M.project("Supply");
        M.apply(p, { type: "import", data: draft("core") });
        review(p);
        const peer = { ...w.file(), entries: [M.record(p)] };
        const input = (entry) => ({ file: "rack.json", ...files.open(Buffer.from(JSON.stringify({
            ...peer, suites: [{ id: "slot", name: p.name, [field]: entry }],
        }))) });
        const first = w.load([input(bad)]);
        assert.deepEqual(first.without, [p.name]);
        assert.deepEqual(first.problems.map((x) => x.file), [p.name]);
        assert.deepEqual(approvedSuites(w), ["Supply [core]"]);
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        const retry = restored.load([input(draft("psu"))]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(restored.col.suites.map((s) => s.key), ["psu", "core"]);
        assert.deepEqual(approvedSuites(restored), ["Supply [core]"]);
    }
});
test("a malformed backup field is reported without discarding a readable draft", () => {
    for (const backup of [false, 0, " \t", "{", { events: [] }, { data: [{ events: [] }] }])
    for (const reverse of [true, false]) {
        const row = { id: "slot", name: "Supply", ...(reverse ? { backup, draft: draft("psu") } : { draft: draft("psu"), backup }) };
        const data = { ...world().file(), suites: [row] };
        const r = world().load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        assert.deepEqual(r.without, []);
        assert.deepEqual(r.problems.map((x) => x.file), ["Supply · backup"]);
        assert.equal(r.changes.length, 1);
    }
});
test("unreadable array elements are reported beside healthy siblings and never look like an empty collection", () => {
    const open = (extra) => ({ file: "rack.json", ...files.open(Buffer.from(JSON.stringify({ ...world().file(), ...extra }))) });
    const suites = [{ id: "slot", name: "Power rails" }];
    for (const field of ["entries", "drafts", "projects", "backups", "files"]) {
        for (const bad of ["", " \t", null, {}, { format: "other/1" }, { data: draft("psu") }, [draft("psu")]]) {
            const input = open({ suites, [field]: [bad] });
            assert.equal(C.bare(input), false);
            const r = world().load([input]);
            assert.deepEqual(r.without, ["Power rails"]);
            assert.equal(r.problems.length, 1);
            assert.match(r.problems[0].message, /Cannot read/);
            for (const entries of [[bad, draft("meter")], [draft("meter"), bad]]) {
                const w = world(), mixed = w.load([open({ [field]: entries })]);
                assert.equal(mixed.problems.length, 1);
                assert.deepEqual(w.col.suites.map((s) => s.key), ["meter"]);
            }
        }
    }
    const invalid = world().load([open({ edited: "invalid", entries: [null] }), file(draft("meter"))]);
    assert.deepEqual(invalid.problems.map((x) => x.file), ["rack.json"]);
});
test("damaged entries without a listing still appear in the import report", () => {
    const p = M.project("Meter");
    M.apply(p, { type: "import", data: draft("dmm") });
    review(p);
    const backup = M.record(p), rails = draft("power-rails");
    delete backup.format;
    delete rails.format;
    for (const reverse of [true, false]) {
        const w = world();
        const inputs = [draft("psu"), backup];
        const input = (extra) => ({ file: "rack.json", ...files.open(Buffer.from(JSON.stringify({ ...world().file(), ...extra }))) });
        const r = w.load([input({ entries: reverse ? inputs.reverse() : inputs })]);
        assert.deepEqual(r.problems.map((x) => x.file), ["Meter"]);
        assert.deepEqual(w.col.suites.map((s) => s.key), ["psu"]);
        const listing = input({ suites: [{ id: "slot", name: "Power rails" }], drafts: [rails] });
        assert.equal(C.bare(listing), false);
        const failed = world().load([listing]);
        assert.deepEqual(failed.without, ["Power rails"]);
        assert.deepEqual(failed.problems.map((x) => x.file), ["power-rails"]);
        const entries = { draft: draft("psu"), backup };
        const both = world().load([input({ suites: [{ id: "slot", name: p.name,
            ...(reverse ? { backup, draft: entries.draft } : entries) }] })]);
        assert.deepEqual(both.without, [p.name]);
        assert.match(both.problems[0].message, /more than one draft or backup/);
    }
});
for (const name of ["Power supply", "Bench"])
test("a loose backup under a suite ID leaves its neighbor free to update · " + name, () => {
    for (const broken of [false, true]) for (const reverse of [false, true]) {
        const w = world(), p = M.project(name);
        M.apply(p, { type: "import", data: draft("psu") });
        review(p);
        const peer = { ...w.file(), suites: [{ id: "slot", name: "Power supply" }] };
        const input = (changed) => {
            const second = draft("power-supply", (d) => { if (changed) d.tests[0].configuration = "Revised"; });
            const slot = { ...M.record(p), ...(!changed && broken && { level: 99 }) };
            const entries = reverse ? { second, slot } : { slot, second };
            return { file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, entries }))) };
        };
        const first = w.load([input(false)]);
        assert.equal(first.problems.length, broken ? 1 : 0);
        assert.deepEqual(first.without, broken ? ["Power supply"] : []);
        if (!broken && name === "Bench") assert.equal(first.changes[0].confirmMatch, "Power supply");
        review(w.project("power-supply"));
        const restored = world();
        assert.deepEqual(restored.load([file(w.file(), "saved.json", "collection")]).problems, []);
        const filled = C.fill(input(true).data, restored.col, restored.projects);
        const copy = world({ ...C.read(filled.data), id: "copy" });
        for (const target of [copy, restored]) {
            const retry = target.load([target === copy ? file(filled.data, "copy.json", "collection") : input(true)]);
            assert.deepEqual(retry.problems, []);
            assert.deepEqual(retry.without, []);
            assert.deepEqual(target.col.suites.map((s) => s.key), ["psu", "power-supply"]);
            assert.deepEqual(approvedSuites(target), ["Power supply"]);
            assert.equal(target.project("power-supply").tests[0].config, "Revised");
        }
    }
});
for (const backup of [true, false])
test("a returning draft ID wins over a different local listing with a similar name · backup " + backup, () => {
    for (const dictionary of [false, true]) for (const reverse of [false, true]) {
        const w = world(), key = "power-supply", bad = { ...draft("psu"), tests: null };
        const data = { ...w.file(), suites: [{ id: "psu", name: "Power supply" }] };
        const input = (stage, previous) => {
            const d = draft(key, (d) => d.tests[0].configuration = stage);
            const p = previous ? structuredClone(previous) : M.project(key);
            M.apply(p, { type: "import", data: d });
            const values = [["second", backup ? M.record(p) : d]];
            if (stage === "first" || stage === "repeat") values.push(["bad1", bad], ["bad2", bad]);
            if (stage === "fixed") values.push(["first", draft("psu")]);
            if (reverse) values.reverse();
            const entries = dictionary ? Object.fromEntries(values) : values.map(([, x]) => x);
            return { file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...data, entries }))) };
        };
        assert.equal(w.load([input("first")]).problems.length, 2);
        review(w.project(key));
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        for (const stage of ["repeat", "fixed", "only"]) {
            if (stage === "only") review(restored.project(key));
            const r = restored.load([input(stage, restored.project(key))]);
            assert.deepEqual(r.problems.map((x) => x.file).sort(), stage !== "repeat" ? [] :
                dictionary ? ["bad1", "bad2"] : ["psu", "psu"]);
            assert.deepEqual(r.without, stage === "repeat" ? ["Power supply"] : []);
            assert.deepEqual(restored.col.suites.map((s) => s.key), [stage === "repeat" ? null : "psu", key]);
            assert.equal(restored.project(key).tests[0].config, stage);
            assert.deepEqual(approvedSuites(restored), []);
        }
    }
});
for (const hint of [false, true])
test("two damaged copies cannot release a listed ID to a name match · hint " + hint, () => {
    const w = world(), broken = { ...draft("psu"), tests: null };
    const data = { ...w.file(), suites: [{ id: hint ? "slot" : "psu", name: "Power supply", ...(hint && { source: "psu" }) }] };
    const input = (entries) => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...data, entries }))) });
    const r = w.load([input([broken, draft("power-supply"), broken])]);
    assert.deepEqual(r.without, ["Power supply"]);
    assert.deepEqual(r.problems.map((x) => x.file), ["psu", "psu"]);
    assert.deepEqual(w.load([input([draft("psu"), draft("power-supply")])]).problems, []);
    assert.deepEqual(w.col.suites.map((s) => s.key), ["psu", "power-supply"]);
});
for (const kind of ["draft", "backup", "same name"])
test("a damaged ID stays missing beside a similarly named loose entry · " + kind, () => {
    for (const reverse of [false, true]) for (const dictionary of [false, true]) for (const hint of [true, false]) {
        const w = world(), name = "Power supply", key = "power-supply";
        const p = M.project(kind === "same name" ? name : key);
        M.apply(p, { type: "import", data: draft(key) });
        review(p);
        const listed = hint ? { id: "slot", name, source: "psu" } : { id: "psu", name };
        const data = { ...world().file(), suites: [listed] };
        const input = (bad) => {
            const entries = [["psu", bad ? { ...draft("psu"), tests: null } : draft("psu")],
                ["second", kind === "draft" ? draft(key) : M.record(p)]];
            if (reverse) entries.reverse();
            const payload = dictionary ? Object.fromEntries(entries) : entries.map(([, entry]) => entry);
            return { file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...data, entries: payload }))) };
        };
        const r = w.load([input(true)]);
        assert.deepEqual(r.without, [name]);
        assert.deepEqual(r.problems.map((x) => x.file), [hint && !dictionary ? name : "psu"]);
        assert.deepEqual(w.col.suites.map((s) => s.key), [null, key]);
        const approved = kind === "draft" ? [] : [kind === "same name" ? name + " [" + key + "]" : p.name];
        assert.deepEqual(approvedSuites(w), approved);
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        for (const bad of [true, false, false]) {
            const retry = restored.load([input(bad)]);
            assert.deepEqual(retry.without, bad ? [name] : []);
            assert.equal(retry.problems.length, bad ? 1 : 0);
            assert.deepEqual(restored.col.suites.map((s) => s.key), [bad ? null : "psu", key]);
            assert.deepEqual(approvedSuites(restored), approved);
        }
    }
});
for (const extra of [false, true])
test("a generated backup filename still counts as an explicit reference · second listing " + extra, () => {
    for (const damaged of [false, true]) for (const name of ["Supply", "+5 V rail"]) for (const suffix of ["", ".project.json"]) {
        const p = M.project(name), w = world();
        M.apply(p, { type: "import", data: draft("psu") });
        review(p);
        const ref = files.saved(name) + suffix;
        const suites = [{ id: "slot", name: "Bench", draft: ref }];
        if (extra) suites.push({ id: "aux", name });
        const peer = { ...w.file(), suites };
        const input = (entries) => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify({ ...peer, entries }))) });
        const entries = { [ref]: M.record(p) };
        if (damaged) entries["psu-old"] = { ...draft("psu"), tests: null };
        const r = w.load([input(entries)]);
        assert.equal(r.problems.length, damaged ? 1 : 0);
        assert.deepEqual(r.without, extra ? [name] : []);
        assert.deepEqual(approvedSuites(w), ["Bench"]);
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        assert.deepEqual(approvedSuites(restored), ["Bench"]);
        M.apply(p, { type: "import", data: draft("psu", (d) => d.tests[0].configuration = "Revised") });
        const retry = restored.load([input({ [ref]: M.record(p) })]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, r.without);
        assert.deepEqual(approvedSuites(restored), []);
    }
});
for (const backup of [false, true])
test("a damaged sibling does not duplicate an existing signed suite · backup " + backup, () => {
    for (const reverse of [false, true]) {
        const signed = (name, key) => {
            const p = M.project(name);
            M.apply(p, { type: "import", data: draft(key) });
            review(p);
            return p;
        };
        const w = world(), p = signed("Power supply", "psu"), thermal = signed("Thermal", "thermal");
        w.load([manualCollection("own", packedManual("a", p), packedManual("b", thermal))]);
        const damage = backup ? { project: { ...M.record(p), level: 99 } } : { draft: { ...draft("psu"), tests: null } };
        const good = { id: "r2", name: p.name, draft: draft("psu") };
        const input = (entry) => {
            const rows = [{ id: "r1", name: thermal.name, ...entry }, good];
            return manualCollection("both", ...reverse ? rows.reverse() : rows);
        };
        const r = w.load([input(damage)]);
        assert.equal(r.problems.length, 1);
        assert.deepEqual(r.without, []);
        assert.equal(w.col.suites.length, 2);
        assert.deepEqual(approvedSuites(w), [p.name, thermal.name]);
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        const retry = restored.load([input({ draft: draft("thermal", (d) => d.tests[0].configuration = "Revised") })]);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, []);
        assert.equal(restored.col.suites.length, 2);
        assert.equal(restored.project(thermal.name).tests[0].config, "Revised");
        assert.deepEqual(approvedSuites(restored), [p.name]);
    }
});
for (const backup of [false, true])
test("an unreadable duplicate of the stored name cannot reserve a suite · backup " + backup, () => {
    for (const reverse of [false, true]) for (const secondary of [false, true]) {
        const p = M.project("Power supply"), w = world();
        if (secondary) M.apply(p, { type: "import", data: draft("core") });
        M.apply(p, { type: "import", data: draft("psu") });
        review(p, p.tests.find((t) => t.key.startsWith("psu/")).id);
        w.load([manualCollection("own", packedManual("a", p))]);
        const broken = backup ? { project: { ...M.record(p), level: 99 } } : { draft: { ...draft("psu"), tests: null } };
        const bad = { id: "r1", name: p.name, ...broken };
        const good = { id: "r2", name: "PSU", draft: draft("psu", (d) => d.tests[0].configuration = "Revised") };
        const r = w.load([manualCollection("both", ...reverse ? [good, bad] : [bad, good])]);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, backup ? /version 99/ : /tests/);
        assert.deepEqual(r.without, []);
        assert.deepEqual(w.col.suites.map((s) => s.name), [p.name]);
        assert.equal(w.project(p.name).tests.find((t) => t.key.startsWith("psu/")).config, "Revised");
        assert.deepEqual(approvedSuites(w), []);
    }
});
for (const secondary of [true, false])
test("a named loose draft follows a renamed owner only when its listing fits the draft · secondary " + secondary, () => {
    for (const name of ["PSU", "Meter"]) {
        const w = world();
        w.load([file(draft(secondary ? "core" : "psu"))]);
        w.col.suites[0].name = "PSU bench";
        const p = w.project("PSU bench");
        if (secondary) M.apply(p, { type: "import", data: draft("psu") });
        const id = p.tests.find((t) => t.key.startsWith("psu/")).id;
        review(p, id);
        const revised = draft("psu", (d) => d.tests[0].configuration = "Revised");
        const peer = { ...world().file(), suites: [{ id: "s1", name }], entries: { [name + ".json"]: revised } };
        const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(peer))) }]);
        if (name === "Meter") {
            assert.match(r.problems[0].message, /file name fits “Meter”/);
            assert.deepEqual(r.without, [name]);
            assert.deepEqual(approvedSuites(w), ["PSU bench"]);
        } else {
            assert.deepEqual(r.problems, []);
            assert.deepEqual(r.without, []);
            assert.deepEqual(w.col.suites.map((s) => s.name), ["PSU bench"]);
            assert.equal(w.project("PSU bench").tests[id - 1].config, "Revised");
            assert.deepEqual(approvedSuites(w), []);
        }
    }
});
for (const kind of ["renamed", "expected", "duplicate"])
test("a loose backup with its own listed name can follow a renamed draft on retry · " + kind, () => {
    for (const length of [12, 160, 161, 180]) {
        const local = kind === "expected" ? "PSU" : "PSU bench";
        const w = world(C.expect(C.create("Rack"), kind === "expected" ? [local] : []));
        const p = M.project(length === 12 ? "Power supply" : "P".repeat(length));
        const name = files.suiteLabel(p.name);
        M.apply(p, { type: "import", data: draft("psu") });
        review(p);
        const peer = { ...world().file(), suites: [{ id: "s1", name }], entries: { [name + ".json"]: M.record(p) } };
        const input = () => ({ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(peer))) });
        if (kind === "duplicate") {
            const unsigned = M.project(local);
            M.apply(unsigned, { type: "import", data: draft("psu") });
            const first = w.load([file(M.record(unsigned), "PSU bench.json", "backup"), input()]);
            assert.deepEqual(first.without, []);
            assert.match(first.problems[0].message, /Import the newer backup on its own/);
        } else {
            w.load([file(draft("psu"), "psu.json")]);
            if (kind === "renamed") w.col.suites[0].name = local;
        }
        const r = w.load([input()]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(r.without, []);
        assert.equal(w.col.suites.length, 1);
        assert.deepEqual(approvedSuites(w), [local]);
    }
});
for (const conflict of ["misfiled", "secondary", "primary"])
test("a refused earlier file cannot redirect a signed listing · " + conflict, () => {
    for (const reverse of [false, true]) {
        const multi = conflict !== "misfiled";
        const name = multi ? "Other" : "PSU";
        const key = conflict === "secondary" ? "core" : "psu";
        const p = M.project(name);
        M.apply(p, { type: "import", data: draft(key) });
        review(p);
        const w = world(C.expect(C.create("Rack"), ["Meter", name]));
        const suite = { id: "bench", name: "Bench", project: M.record(p) };
        const collection = manualCollection("signed", suite);
        const inputs = [file(draft("psu"), "Meter.json")];
        if (multi) {
            const both = M.project("Both");
            for (const id of ["core", "psu"]) M.apply(both, { type: "import", data: draft(id) });
            inputs[0] = file(draft(key === "psu" ? "core" : "psu"), "first.json");
            inputs.push(file(M.record(both), "both.json", "backup"));
        }
        inputs.splice(reverse ? 0 : inputs.length, 0, collection);
        const result = w.load(inputs);
        assert.equal(result.problems.length, 1);
        assert.deepEqual(result.without, ["Meter", name]);
        assert.deepEqual(approvedSuites(w), ["Bench"]);
        assert.deepEqual(w.file().suites.find((s) => s.id === "bench"), suite);
        const restored = world();
        restored.load([file(w.file(), "saved.json", "collection")]);
        assert.deepEqual(approvedSuites(restored), ["Bench"]);
    }
});
test("a refused backup cannot reserve an empty expected suite for a collector draft", () => {
    for (const earlier of [true, false]) for (const reverse of [true, false]) {
        const w = world();
        w.load([file(draft("core"))]);
        w.col.suites[0].name = "Core";
        review(w.project("Core"));
        w.col = C.expect(w.col, ["Power supply"]);
        w.col.id = "A";
        w.col.suites[1].id = "empty-slot";
        const p = M.project("Power supply");
        for (const id of ["psu", "core"]) M.apply(p, { type: "import", data: draft(id) });
        const refused = file({ ...w.file(), suites: [packedManual("empty-slot", p)] }, "a.json", "collection");
        const collector = file({ ...C.pack("B", [file(draft("psu"))]), id: earlier ? "Z" : "0" }, "b.json", "collection");
        const r = w.load(reverse ? [collector, refused] : [refused, collector]);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /Core.*Power supply.*still empty/);
        assert.deepEqual(r.without, ["Power supply"]);
        assert.deepEqual(approvedSuites(w), ["Core"]);
        assert.deepEqual(w.col.suites.map((s) => [s.name, s.key]), [["Core", "core"], ["Power supply", null], ["psu", "psu"]]);
        assert.equal(w.col.suites[2].id, "psu");
    }
});
test("a shared secondary ID cannot authorize a backup or leave a false gap", () => {
    const { saved } = signedCollector();
    const p = M.project("Meter");
    M.apply(p, { type: "import", data: draft("psu") });
    review(p);
    for (const first of [false, true]) for (const reverse of [false, true]) {
        const a = file({ ...saved, id: first ? "A" : "Z" }, "a.json", "collection");
        const b = manualCollection("meter", packedManual("meter", p));
        b.data.id = "B";
        const w = world();
        const r = w.load(reverse ? [b, a] : [a, b]);
        assert.deepEqual(r.without, []);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /already uses the project ID psu/);
        assert.deepEqual(approvedSuites(w), [first ? "Bench" : "Meter"]);
        assert.equal(w.col.suites.length, 1);
    }
});
test("a duplicate draft identifies both its owner and the unfilled listed suite", () => {
    for (const first of [true, false]) {
        const w = world(C.expect(C.create("Rack"), ["PSU"]));
        const p = M.project("Power supply");
        M.apply(p, { type: "import", data: draft("psu") });
        review(p);
        const a = manualCollection("signed", packedManual("power", p));
        a.data.id = first ? "A" : "Z";
        const b = file(C.pack("B", [file(draft("psu"))]), "b.json", "collection");
        const r = w.load([a, b]);
        assert.equal(r.problems.length, 1);
        if (first) {
            assert.deepEqual(r.without, ["PSU"]);
            assert.match(r.problems[0].message, /Power supply.*project ID psu.*PSU.*still empty/);
            assert.deepEqual(approvedSuites(w), ["Power supply"]);
        } else {
            assert.deepEqual(r.without, []);
            assert.deepEqual(w.load([a]).problems, []);
            assert.deepEqual(approvedSuites(w), ["PSU"]);
        }
    }
});
test("an unlisted draft needs more than a project ID matching an empty suite ID", () => {
    const w = world(C.expect(C.create("Rack"), ["Power supply"]));
    w.col.suites[0].id = "psu";
    const peer = { ...w.file(), suites: [], extra: draft("psu") };
    const r = w.load([{ file: "peer.json", ...files.open(Buffer.from(JSON.stringify(peer))) }]);
    assert.deepEqual(r.without, ["Power supply"]);
    assert.deepEqual(actions(r), ["psu new"]);
});
test("two packed drafts suggest importing the newer draft", () => {
    const a = manualCollection("a", { id: "power", name: "Power", draft: draft("psu") });
    const b = manualCollection("b", { id: "other", name: "Other", draft: draft("psu") });
    const r = world().load([a, b]);
    assert.deepEqual(r.without, []);
    assert.match(r.problems[0].message, /Import the newer draft on its own/);
});
test("shared project IDs cannot erase distinct expected suites or co-listed entries", () => {
    const a = { id: "a", name: "Power supply", draft: draft("psu") };
    const b = { id: "b", name: "Thermal limits", draft: draft("psu") };
    for (const together of [false, true]) {
        const w = together ? world() : world(C.expect(C.create("Rack"), [a.name, b.name]));
        const r = w.load(together ? [manualCollection("both", a, b)] :
            [manualCollection("power", a), manualCollection("thermal", b)]);
        assert.equal(r.problems.length, 1);
        assert.equal(r.without.length, 1);
        assert.deepEqual(w.col.suites.map((s) => s.name), [a.name, b.name]);
    }
});
test("a packed listing refused during placement remains missing after a separate signed import", () => {
    const p = M.project("Thermal limits");
    M.apply(p, { type: "import", data: draft("core") });
    review(p);
    const backup = file(M.record(p), "Thermal limits.project.json", "backup");
    const a = { id: "a", name: "Power supply", draft: draft("psu") };
    const b = { id: "b", name: p.name, draft: draft("psu") };
    for (const route of ["later", "reopened", "first", "last", "target"]) for (const existing of [false, true]) {
        let w = world();
        const rack = manualCollection("both", a, b);
        if (existing) w.load([manualCollection("initial", { id: a.id, name: a.name }, { id: b.id, name: b.name })]);
        const result = w.load(route === "first" ? [backup, rack] : route === "last" ? [rack, backup] : [rack]);
        assert.deepEqual(result.without, [b.name], route + " existing=" + existing);
        assert.equal(result.problems.length, 1);
        if (route === "reopened") {
            const saved = w.file();
            w = world();
            w.load([{ file: "saved.json", ...files.open(Buffer.from(JSON.stringify(saved)), M.readable) }]);
        }
        if (route === "target") {
            w.load([backup], 1);
            assert.deepEqual(approvedSuites(w), [p.name]);
            assert.equal(w.file().suites[1].needsDraft, undefined);
            continue;
        }
        if (route === "reopened" || route === "later") w.load([backup]);
        assert.deepEqual(approvedSuites(w), ["Thermal limits [core]"]);
        assert.equal(w.file().suites[1].needsDraft, true);
        assert.deepEqual(w.load([manualCollection("fixed", a, { ...b, draft: draft("thermal") })]).problems, []);
        assert.deepEqual(w.col.suites.map((s) => s.key), ["psu", "thermal", "core"]);
        assert.deepEqual(approvedSuites(w), ["Thermal limits [core]"]);
    }
});
test("two exports of the same drafted suite suggest retrying the newer file", () => {
    const w = world();
    w.load([file(draft("DMM"))]);
    const a = file(w.file(), "first.json", "collection");
    review(w.project("DMM"));
    const b = file(w.file(), "second.json", "collection");
    for (const inputs of [[a, b], [b, a]]) {
        const target = world();
        const r = target.load(structuredClone(inputs));
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /newer .*on its own/);
        assert.doesNotMatch(r.problems[0].message, /project ID/);
        assert.deepEqual(target.load([b]).problems, []);
        assert.deepEqual(approvedSuites(target), ["DMM"]);
    }
});
test("a misfiled backup cannot override a renamed review in a fresh collection", () => {
    const signed = signedManual("DMM");
    const unsigned = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
    const reopened = structuredClone(signed);
    M.apply(reopened, { type: "reopen", id: 1 });
    for (const [before, next] of [[signed, signed], [unsigned, signed], [signed, reopened]])
        for (const [suite, download] of [["Load meter", "DMM"], ["DMM", "Load meter"]]) {
            const meter = { ...packedManual("s1", before), name: suite };
            const supply = { id: "s2", name: "PSU" };
            const rack = manualCollection("rack", meter, supply);
            const backup = M.record({ ...next, name: download });
            const key = "PSU.review.json";
            const embedded = (suites) => ({ ...files.open(Buffer.from(JSON.stringify({
                ...world().file(), suites, projects: { [key]: backup }
            }))), file: "more.json" });
            for (const loose of [file(backup, key, "backup"), embedded([]), embedded([supply])])
                for (const inputs of [[loose, rack], [rack, loose]]) {
                    const w = world();
                    const r = w.load(structuredClone(inputs));
                    assert.equal(r.problems.length, 1);
                    assert.equal(r.problems[0].file, key);
                    assert.ok(r.problems[0].message.includes("file name fits “PSU” but its contents fit “" + suite + "”"));
                    assert.deepEqual(w.project(suite).events, before.events);
                    assert.deepEqual(approvedSuites(w), before.tests[0].review ? [suite] : []);
                    assert.deepEqual(r.without, ["PSU"]);
                }
        }
});
test("a reviewer can still select the intended suite for a misnamed manual backup", () => {
    const w = world();
    const before = signedManual("DMM");
    w.load([manualBackup(before)]);
    w.col = C.expect(w.col, ["PSU"]);
    const after = structuredClone(before);
    M.apply(after, { type: "reopen", id: 1 });
    const loose = file(M.record(after), "PSU.review.json", "backup");
    assert.match(w.load([loose]).problems[0].message, /file name fits/);
    const r = w.load([loose], 0);
    assert.deepEqual(r.problems, []);
    assert.deepEqual(actions(r), ["DMM updated"]);
    assert.deepEqual(approvedSuites(w), []);
    assert.deepEqual(r.without, ["PSU"]);
});
test("disputed independent first drafts and a loose ancestor leave no missing suites", () => {
    const before = signedManual("DMM");
    const branch = (name, id) => {
        const p = { ...structuredClone(before), name };
        M.apply(p, { type: "import", data: draft(id) });
        return manualCollection(id, packedManual("s" + id, p));
    };
    const a = branch("DMM", "one"), c = manualBackup(before);
    for (const b of [branch("DMM", "two"), branch("Load meter", "two")])
        for (const inputs of [[a, b, c], [b, a, c], [a, c, b], [b, c, a], [c, a, b], [c, b, a]]) {
            const w = world();
            const r = w.load(structuredClone(inputs));
            assert.equal(r.problems.length, 3);
            assert.deepEqual(r.changes, []);
            assert.deepEqual(r.without, []);
            assert.deepEqual(w.col.suites, []);
        }
});
test("a folder spanning the first draft cannot resurrect a superseded manual sign-off", () => {
    const before = signedManual("DMM");
    const after = structuredClone(before);
    M.apply(after, { type: "import", data: draft("meter") });
    M.apply(after, { type: "reopen", id: 1 });
    for (const reverse of [false, true])
        for (const listed of [false, true])
            for (const [older, newer] of [[manualBackup(before), manualBackup(after)],
                [manualBackup(before), looseManual(after)], [looseManual(before), manualBackup(after)],
                [looseManual(before), looseManual(after)]]) {
                older.file = "old/" + older.file;
                newer.file = "new/" + newer.file;
                const w = world();
                if (listed) w.col = C.expect(w.col, ["DMM"]);
                const r = w.load(reverse ? [newer, older] : [older, newer]);
                assert.deepEqual(approvedSuites(w), []);
                assert.deepEqual(actions(r), ["DMM new"]);
                assert.deepEqual(r.without, []);
                assert.equal(w.col.suites.length, 1);
                assert.deepEqual(w.project("DMM").events, after.events);
                assert.equal(r.problems.length, 1);
                assert.equal(r.problems[0].file, older.file);
                assert.ok(r.problems[0].message.includes(newer.file));
            }
    for (const pair of [[before, after], [after, before]]) {
        const w = world();
        const r = w.load([looseManual(...pair)]);
        assert.equal(r.problems.length, 1);
        assert.deepEqual(actions(r), ["DMM new"]);
        const restored = world();
        assert.deepEqual(restored.load([file(w.file(), "roundtrip.json", "collection")]).problems, []);
        assert.deepEqual(approvedSuites(restored), []);
        assert.equal(restored.col.suites.length, 1);
        const summary = C.sheets(restored.col, [{ name: "DMM", project: restored.project("DMM") }])[0].rows;
        assert.equal(summary.find((row) => row[0] === "DMM")[3], 0);
    }
    const pair = [["first", before], ["second", after]];
    const separate = world();
    separate.col = C.attach(separate.col, separate.projects, pair);
    separate.projects = new Map(pair);
    const target = world();
    assert.deepEqual(target.load([file(separate.file(), "two.json", "collection")]).problems, []);
    assert.equal(target.col.suites.length, 2);
    const broken = manualBackup(after);
    broken.data.events.push({ cmd: { type: "broken" } });
    const w = world();
    const result = w.load([broken, manualBackup(before)]);
    assert.equal(result.problems.length, 1);
    assert.deepEqual(approvedSuites(w), ["DMM"]);
});
test("a folder with divergent first drafts reports every branch and keeps unrelated files", () => {
    const original = signedManual("DMM");
    const fork = structuredClone(original);
    M.apply(fork, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Fork" });
    const branch = (key) => {
        const p = structuredClone(original);
        M.apply(p, { type: "import", data: draft(key) });
        return p;
    };
    for (const pair of [[fork, branch("meter")], [original, branch("one"), branch("two")]])
        for (const inputs of [pair.map(manualBackup), [looseManual(...pair)]]) {
            const w = world();
            const result = w.load([...inputs, file(draft("sibling"))]);
            assert.deepEqual(actions(result), ["sibling new"]);
            assert.equal(result.problems.length, pair.length);
            assert.deepEqual(approvedSuites(w), []);
        }
});
test("forked manual reviews are reported even after a rename", () => {
    const left = signedManual("DMM"), right = structuredClone(left);
    for (const [p, text] of [[left, "First"], [right, "Second"]])
        M.apply(p, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text });
    for (const renamed of [false, true])
        for (const spare of [false, true])
            for (const input of [manualBackup(right), looseManual(right)]) {
                const w = world();
                w.load([manualBackup(left)]);
                if (renamed) w.col.suites[0].name = "Load meter";
                if (spare) w.col = C.expect(w.col, ["DMM"]);
                const saved = w.file();
                const r = w.load([structuredClone(input)]);
                assert.match(r.problems[0]?.message ?? "", /Both copies/);
                assert.deepEqual(w.file(), saved);
            }
    const w = world();
    w.load([manualBackup(left)]);
    w.col.suites[0].name = "Load meter";
    const unrelated = M.project("DMM");
    M.apply(unrelated, { type: "add", names: ["Different test"], group: "Own" });
    assert.deepEqual(actions(w.load([manualBackup(unrelated)])), ["DMM new"]);
});
test("a backup under a previous suite name reports the shared history", () => {
    const original = signedManual("DMM");
    for (const input of [manualBackup({ ...original, name: "Load meter" }), looseManual({ ...original, name: "Load meter" })]) {
        const w = world();
        w.load([manualBackup(original)]);
        w.col.suites[0].name = "USB meter";
        const saved = w.file();
        const r = w.load([input]);
        assert.match(r.problems[0]?.message ?? "", /USB meter.*intended suite/);
        assert.deepEqual(w.file(), saved);
    }
});
test("a manual history shared by projects with and without a draft needs an explicit destination", () => {
    const p = signedManual("DMM");
    const next = structuredClone(p);
    M.apply(next, { type: "import", data: draft("meter") });
    for (const input of [manualBackup(p), looseManual(p)]) {
        const w = world();
        const pair = [["manual", p], ["drafted", next]];
        w.col = C.attach(w.col, w.projects, pair);
        w.projects = new Map(pair);
        const snapshot = w.file();
        assert.match(w.load([input]).problems[0].message, /More than one suite holds/);
        assert.deepEqual(w.file(), snapshot);
    }
});
test("a restored manual copy reports its source without guessing where its decisions belong", () => {
    for (const name of ["Meter", "Meter " + "x".repeat(170)]) {
        const p = signedManual(name);
        const copy = M.replay({ ...M.record(p), name: files.copyName(name, 170) });
        M.apply(copy, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "From the copy" });
        for (const input of [manualBackup(copy), looseManual(copy)])
            for (const twins of [false, true]) {
                const w = world();
                const pair = [["p", p]];
                if (twins) pair.push(["q", structuredClone(p)]);
                w.col = C.attach(w.col, w.projects, pair);
                w.projects = new Map(pair);
                w.col.suites.forEach((s, i) => (s.name = "Original " + i));
                const r = w.load([structuredClone(input)]);
                assert.deepEqual(r.problems, []);
                assert.deepEqual(r.changes[0].related, twins ? ["Original 0", "Original 1"] : ["Original 0"]);
                assert.deepEqual(w.project("Original 0").events, p.events);
                assert.deepEqual(w.project(files.suiteLabel(copy.name)).events, copy.events);
            }
    }
});
test("a restored copy with the original shortened label identifies the history before refusing", () => {
    for (const length of [160, 161, 170, 176, 180]) {
        const name = "x".repeat(length);
        const p = signedManual(name);
        const copy = M.replay({ ...M.record(p), name: files.copyName(name, 170) });
        M.apply(copy, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "From the copy" });
        for (const input of [manualBackup(copy), looseManual(copy)]) {
            const w = world();
            w.load([manualBackup(p)]);
            const saved = w.file();
            const r = w.load([input]);
            assert.equal(r.problems.length, 1);
            assert.ok(r.problems[0].message.includes("shares review history with “" + files.suiteLabel(name) + "”"));
            assert.match(r.problems[0].message, /intended suite/);
            assert.deepEqual(w.file(), saved);
            assert.deepEqual(w.load([manualBackup(copy)], 0).problems, []);
            assert.equal(w.col.suites.length, 1);
            assert.equal(w.project(files.suiteLabel(name)).name, name);
            assert.deepEqual(w.project(files.suiteLabel(name)).events, copy.events);
        }
    }
});
test("oversized collection files and collect inputs explain the 200 suite limit", () => {
    const inputs = Array.from({ length: 201 }, (_, i) => file({ ...packet, project: "draft-" + i }));
    assert.throws(() => C.pack("Large", inputs), /Split collections larger than 200 suites/);
    assert.throws(() => C.read({ ...world().file(), suites: inputs }), /Split collections larger than 200 suites/);
    assert.throws(() => C.read({ ...world().file(), suites: {} }), /Invalid collection file/);
});
test("a shared historical draft ID cannot choose the destination of an approval or draft", () => {
    for (const reverse of [false, true])
        for (const secondary of [false, true]) {
            const w = world(C.expect(C.create("Audit"), ["Left", "Right"]));
            const [left, right] = w.col.suites;
            for (const s of [left, right]) {
                const p = M.project(s.name);
                if (secondary && s === left) M.apply(p, { type: "import", data: draft("first") });
                M.apply(p, { type: "import", data: draft("meter") });
                s.project = s.name;
                s.key = C.keyOf(p);
                w.projects.set(s.project, p);
            }
            // A collection made by collect.cjs can use the draft ID as a suite ID.
            left.id = "meter";
            if (reverse) w.col.suites.reverse();
            const signed = structuredClone(w.project("Right"));
            review(signed);
            const changed = draft("meter", (d) => d.tests[0].configuration = "changed");
            const packed = (id, data) => file({ ...world().file(), suites: [{ id, name: "Right", ...data }] },
                "legacy.json", "collection");
            const snapshot = w.file();
            for (const input of [manualBackup(signed), file(changed), looseManual(signed),
                packed("fresh", { project: M.record(signed) }), packed("fresh", { draft: changed })]) {
                const r = w.load([input]);
                assert.equal(r.problems.length, 1, input.file);
                assert.match(r.problems[0].message, /More than one suite.*meter/);
                assert.deepEqual(w.file(), snapshot);
                assert.deepEqual(approvedSuites(w), []);
            }
            const r = reverse
                ? w.load([packed(right.id, { project: M.record(signed) })])
                : w.load([manualBackup(signed)], 1);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(approvedSuites(w), ["Right"]);
            assert.deepEqual(w.project("Left").events, snapshot.suites.find((s) => s.id === left.id).project.events);
        }
});
test("existing duplicate IDs allow review work but never an extra owner or an oversized save", () => {
    const w = world();
    w.load([file(draft("one")), file(draft("two")), file(draft("three"))]);
    for (const name of ["one", "two"]) M.apply(w.project(name), { type: "import", data: draft("old") });
    const before = structuredClone(w.projects);
    review(w.project("three"));
    for (const reverse of [false, true]) {
        if (reverse) w.col.suites.reverse();
        assert.doesNotThrow(() => C.fits(w.col, w.projects, "Not saved.", C.maxBytes, before));
        assert.throws(() => C.fits(w.col, w.projects, "Not saved.", 1, before), /Split it/);
    }
    M.apply(w.project("three"), { type: "import", data: draft("old") });
    assert.throws(() => C.fits(w.col, w.projects, "Not saved.", C.maxBytes, before), /already uses the project ID old/);
});
for (const duplicate of [true, false])
    test("manual imports consider empty suites with " + (duplicate ? "duplicate" : "exact") + " labels", () => {
        const prefix = "Power " + "x".repeat(154);
        for (const [label, other] of [["Bench A", "Bench-A"], [prefix, "power-" + "x".repeat(154)]]) {
            const expected = duplicate ? label : other;
            const signed = signedManual(expected);
            for (const input of [manualBackup(signed), looseManual(signed)])
                for (const reverse of [false, true]) {
                    const w = world();
                    w.load([manualBackup(M.project(prefix + "A"))]);
                    w.col = C.expect(w.col, ["Spare"]);
                    w.col.suites[0].name = label;
                    w.col.suites[1].name = expected;
                    if (reverse) w.col.suites.reverse();
                    const snapshot = w.file();
                    const r = w.load([structuredClone(input)]);
                    if (duplicate) {
                        assert.equal(r.problems.length, 1);
                        assert.deepEqual(w.file(), snapshot);
                        assert.deepEqual(approvedSuites(w), []);
                    } else {
                        assert.deepEqual(r.problems, []);
                        assert.deepEqual(actions(r), [expected + " new"]);
                        assert.deepEqual(approvedSuites(w), [expected]);
                        assert.deepEqual(w.project(label).events, []);
                        assert.equal(w.col.suites.length, 2);
                    }
                }
        }
    });
test("packed labels can identify an empty listing even when the manual project has another name", () => {
    const prefix = "Power " + "x".repeat(154);
    const other = "power-" + "x".repeat(154);
    for (const [original, label, expected, incoming] of [
        [prefix + "A", prefix, other, other + "B"],
        [prefix + "A", "Bench A", "Bench-A", "Old bench"],
        ["Bench A", "Bench A", "Bench-A", "Bench-A " + "y".repeat(160)],
    ]) {
        const signed = signedManual(incoming);
        const packed = file({ ...world().file(), suites: [{ id: "fresh", name: expected, project: M.record(signed) }] },
            "rack.json", "collection");
        const inputs = [packed];
        if (files.suiteLabel(incoming) === expected) inputs.push(looseManual(signed));
        for (const input of inputs)
            for (const reverse of [false, true])
                for (const duplicate of [false, true]) {
                    const w = world();
                    w.load([manualBackup(M.project(original))]);
                    w.col = C.expect(w.col, ["Spare"]);
                    w.col.suites[0].name = duplicate ? expected : label;
                    w.col.suites[1].name = expected;
                    if (reverse) w.col.suites.reverse();
                    const snapshot = w.file();
                    const result = w.load([structuredClone(input)]);
                    if (duplicate) {
                        assert.equal(result.problems.length, 1);
                        assert.match(result.problems[0].message, /More than one suite here has this name/);
                        assert.deepEqual(w.file(), snapshot);
                    } else {
                        assert.deepEqual(result.problems, []);
                        assert.deepEqual(result.without, []);
                        assert.deepEqual(approvedSuites(w), [expected]);
                        assert.deepEqual(w.project(label).events, []);
                        assert.deepEqual(w.col.suites.map((s) => s.id), snapshot.suites.map((s) => s.id));
                    }
                }
    }
});
test("similar shortened names cannot transfer a manual approval", () => {
    const prefix = "Power " + "x".repeat(154);
    const other = "power-" + "x".repeat(154);
    const signed = signedManual(other + "B");
    const renamed = looseManual(signed);
    renamed.data.suites[0].name = other;
    renamed.data.suites[0].project.name = "Different manual project";
    for (const count of [0, 1]) {
        const original = M.project(prefix + "A");
        original.events = structuredClone(signed.events.slice(0, count));
        const short = { ...signed, name: other };
        const inputs = [manualBackup(signed), looseManual(signed), manualBackup(short), looseManual(short), renamed];
        if (!count) inputs.push(manualBackup({ ...signed, name: prefix }), looseManual({ ...signed, name: prefix }));
        for (const input of inputs) {
            const w = world();
            w.load([manualBackup(original)]);
            const before = w.file();
            const r = w.load([structuredClone(input)]);
            assert.equal(r.problems.length, 1, input.file);
            assert.match(r.problems[0].message, /shortened name/);
            assert.deepEqual(w.file(), before);
            assert.deepEqual(approvedSuites(w), []);
        }
    }
});
test("shortened manual labels use the same stored projects throughout a batch", () => {
    const prefix = "x".repeat(160);
    const update = signedManual(prefix + "A");
    const other = signedManual(prefix + "B");
    // Independent projects must not share a first event just because the
    // test runner created them within the same millisecond.
    other.events[0].at = "2020-01-01T00:00:00.000Z";
    for (const backups of [[update, other], [other, update], [update, update]]) {
        for (const inputs of [[looseManual(...backups)], backups.map(manualBackup)]) {
            const w = world();
            w.load([manualBackup(M.project(update.name))]);
            const r = w.load(inputs);
            assert.deepEqual(actions(r), [prefix + " updated"]);
            assert.equal(r.problems.length, 1);
            assert.match(r.problems[0].message, backups[0] === backups[1] ? /Same suite/ : /shortened name/);
            assert.deepEqual(w.file().suites.map((s) => s.project), [M.record(update)]);
            assert.deepEqual(approvedSuites(w), [prefix]);
        }
    }
});
test("a separate copy reports what the file holds twice or unreadably instead of filling it in", () => {
    const w = world();
    w.load([file(draft("psu"))]);
    review(w.project("psu"));
    const [{ id, name }] = w.col.suites;
    const fill = (suite) => {
        const data = files.open(Buffer.from(JSON.stringify({ ...w.file(), suites: [{ id, name, ...suite }] }))).data;
        const filled = C.fill(data, w.col, w.projects);
        const copy = world({ ...C.read(data), id: "copy" });
        const { problems } = copy.load([file(filled.data, "c.json", "collection")]);
        return [filled.carried, problems.map((p) => p.message.split(",")[0]), copy.col.suites.map((s) => !!s.project)];
    };
    const [backup] = w.file().suites;
    assert.deepEqual(fill({ draft: draft("psu"), backup: backup.project }),
        [[], ["The file has more than one draft or backup for this suite"], [false]]);
    for (const data of [{ draft: { format: "something/1" } }, { file: "drafts/psu.json" }])
        assert.deepEqual(fill(data),
            [[], ["No draft found for this suite. The file has other data for it that this app cannot read"], [false]]);
    assert.deepEqual(fill({}), [[name], [], [true]]);
});
test("a collection file never takes a suite back to a draft it held before without asking", () => {
    const build = (load) => {
        const w = world();
        const data = { ...w.file(), suites: [{ id: "s0", name: "psu", draft: draft("psu", (d) => (d.tests[0].configuration = load)) }] };
        return file(data, "rack.json", "collection");
    };
    const w = world();
    w.load([build("v1")]);
    w.load([build("v2")]);
    review(w.project("psu"));
    const before = structuredClone(w.project("psu"));
    const [change] = w.load([build("v1")]).changes;
    assert.deepEqual([change.action, change.offered?.project, change.reopened], ["unchanged", "psu", 0]);
    assert.deepEqual(w.project("psu"), before);
    assert.equal(w.load([build("v3")]).changes[0].action, "updated");
    // A draft chosen on its own can still go back on purpose.
    const [back] = w.load([file(draft("psu", (d) => (d.tests[0].configuration = "v1")))]).changes;
    assert.equal(back.action, "updated");
    assert.equal(w.project("psu").tests[0].config, "v1");
    // The older file can also be the first one that this browser sees. Its order says nothing.
    const [again] = w.load([build("v3")]).changes;
    assert.deepEqual([again.action, again.offered?.tests[0].configuration], ["unchanged", "v3"]);
    assert.equal(w.load([file(again.offered)]).changes[0].action, "updated");
    assert.equal(w.project("psu").tests[0].config, "v3");
    assert.equal(w.load([build("v3")]).changes[0].offered, undefined);
});
test("a loose draft in a folder can restore an earlier revision and reopen its sign-off", () => {
    const w = world();
    const supply = (config) => file(draft("psu", (d) => (d.tests[0].configuration = config)), "psu.json");
    w.load([supply("v1")]);
    w.load([supply("v2")]);
    review(w.project("psu"));
    const r = w.load([supply("v1"), file(draft("other"), "other.json")]);
    const change = r.changes.find((c) => c.name === "psu");
    assert.deepEqual([change.action, change.reopened, change.offered], ["updated", 1, undefined]);
    assert.equal(w.project("psu").tests[0].config, "v1");
    assert.equal(w.project("psu").tests[0].review, null);
});
test("a draft that changed no test is recognized when its file is opened again", () => {
    const build = (change) => file({ ...world().file(), suites: [{ id: "s0", name: "psu", draft: draft("psu", change) }] }, "rack.json", "collection");
    const shorter = (d) => d.tests.pop();
    const w = world();
    w.load([build(() => {})]);
    // Only leaves a test out, which the history does not record.
    assert.deepEqual(actions(w.load([build(shorter)])), ["psu unchanged"]);
    w.load([build((d) => (d.tests[0].configuration = "v2"))]);
    review(w.project("psu"));
    const before = structuredClone(w.project("psu"));
    const [change] = w.load([build(shorter)]).changes;
    assert.deepEqual([change.action, !!change.offered], ["unchanged", true]);
    assert.deepEqual(w.project("psu"), before);
    // One test goes back and another is new to this browser, so this is a different draft.
    const mixed = (d) => (d.tests[1].configuration = "new");
    assert.deepEqual(actions(w.load([build(mixed)])), ["psu updated"]);
});
test("a suite only counts as filled when its data is a draft or a backup", () => {
    const suites = [{ id: "s0", name: "X", meta: { format: "toString" } }];
    const { data } = files.open(Buffer.from(JSON.stringify({ ...world().file(), suites })));
    assert.deepEqual(data.suites, [{ id: "s0", name: "X", unread: ["meta"] }]);
});
test("a damaged collection file is reported beside the files that load", () => {
    for (const suites of [{}, [null], ["psu"], null, 5]) {
        const bad = file({ ...world().file(), suites }, "bad.json", "collection");
        assert.equal(C.trusted(bad), false);
        assert.equal(C.bare(bad), false);
        const r = world().load([bad, file(draft("psu"))]);
        assert.deepEqual(actions(r), ["psu new"]);
        assert.deepEqual(r.problems.map((x) => x.file), ["bad.json"]);
    }
});
test("a project that loaded two drafts keeps both IDs, in either order", () => {
    // Added from saved projects. One loaded the drafts of two suites.
    const both = M.project("Both");
    for (const id of ["a", "b"]) M.apply(both, { type: "import", data: draft(id) });
    const single = M.project("Single");
    M.apply(single, { type: "import", data: draft("b") });
    review(single);
    for (const [first, second] of [[both, single], [single, both]]) {
        const projects = new Map([["1", first]]);
        const col = C.attach(C.create("Audit"), new Map(), [["1", first]]);
        assert.throws(() => C.attach(col, projects, [["2", second]]), /already uses the project ID b/);
    }
    // The same through backups, where the shared draft is not the first one loaded.
    const w = world();
    const r = w.load([file(M.record(single), "s.json", "backup"), file(M.record(both), "b.json", "backup")]);
    assert.deepEqual(actions(r), ["Single new"]);
    assert.match(r.problems[0].message, /“Single” already uses the project ID b/);
    // Inside an open suite too.
    const x = world(C.expect(C.create("Audit"), ["Manual"]));
    x.load([file(M.record(both), "b.json", "backup")]);
    x.projects.set("m", M.project("Manual"));
    x.col.suites[0].project = "m";
    assert.throws(() => C.accepts(x.col, x.projects, "m", x.projects.get("m"), "b"), /“Both” already uses/);
    // What the collection accepts comes back whole from its own file.
    const kept = world({ ...C.read(x.file()), id: "copy" });
    assert.deepEqual(kept.load([file(x.file(), "c.json", "collection")]).problems, []);
    assert.equal(kept.projects.size, 2);
});
test("a packed suite name with a slash reports the owner of a secondary project ID", () => {
    const name = "5V / 12V";
    const w = world(C.expect(C.create("Audit"), [name, "12V"]));
    w.load([file(draft("a"))], 0);
    M.apply(w.project(name), { type: "import", data: draft("b") });
    const p = M.project(name);
    M.apply(p, { type: "import", data: draft("b") });
    const pack = { ...world().file(), suites: [{ id: "s0", name, project: M.record(p) }] };
    const before = w.file();
    const r = w.load([file(pack, "pack.json", "collection")]);
    assert.deepEqual(r.problems.map((x) => x.message), ["The suite “5V / 12V” already uses the project ID b."]);
    assert.deepEqual(w.file(), before);
});
test("prefix case is significant even at the start of a suite name", () => {
    const w = world(C.expect(C.create("Audit"), ["MW Link", "10 mW", "10 MW"]));
    w.load([file(draft("mw-link"))]);
    assert.deepEqual(w.col.suites.map((s) => s.key), [null, null, null, "mw-link"]);
});
test("a malformed loose backup leaves the other entries available", () => {
    const bad = { ...M.record(M.project("Bad")), events: { find: 3 } };
    const data = { ...world().file(), entries: { bad, good: draft("good") } };
    const w = world();
    const r = w.load([{ ...files.open(Buffer.from(JSON.stringify(data))), file: "rack.json" }]);
    assert.deepEqual(actions(r), ["good new"]);
    assert.deepEqual(r.problems.map((p) => p.file), ["Bad"]);
    assert.match(r.problems[0].message, /Invalid or oversized project backup/);
});
test("a loose backup keeps its full project name when only the suite label needs shortening", () => {
    const names = [160, 161, 175, 180].map((length) => "Power " + "x".repeat(length - 6));
    names.push("x".repeat(159) + "🔋");
    for (const name of names) {
        const p = M.project(name);
        M.apply(p, { type: "import", data: draft("psu") });
        review(p);
        for (const projects of [[M.record(p)], { instrument: M.record(p) }]) {
            const data = { ...world().file(), projects };
            const w = world();
            const r = w.load([{ ...files.open(Buffer.from(JSON.stringify(data))), file: "rack.json" }]);
            assert.deepEqual(r.problems, []);
            const label = name.endsWith("🔋") ? "x".repeat(159) : name.slice(0, 160);
            assert.deepEqual(w.col.suites.map((s) => s.name), [label]);
            assert.equal(w.project(label).name, name);
            assert.deepEqual(approvedSuites(w), [label]);
            assert.equal(w.file().suites[0].project.name, name);
        }
    }
});
test("shortened suite names remain distinct in the serialized workbook on every backup route", () => {
    const prefix = "x".repeat(159);
    const names = [prefix + "🔋", prefix + "🧪"];
    const saved = names.map((name, i) => {
        const p = M.project(name);
        M.apply(p, { type: "import", data: draft("meter" + i) });
        review(p);
        M.apply(p, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Check " + i });
        return ["saved" + i, p];
    });
    const backups = saved.map(([, p]) => file(M.record(p), files.saved(p.name) + ".project.json", "backup"));
    for (const route of ["attach", "standalone", "pack", "loose", "legacy"]) {
        const w = world();
        if (route === "attach") {
            w.col = C.attach(w.col, w.projects, saved);
            w.projects = new Map(saved);
        } else {
            let inputs = backups;
            if (route === "loose") {
                const data = { ...w.file(), projects: backups.map((b) => b.data) };
                inputs = [{ ...files.open(Buffer.from(JSON.stringify(data))), file: "rack.json" }];
            } else if (route !== "standalone") {
                const data = C.pack("Audit", backups);
                if (route === "legacy") data.suites.forEach((s, i) => (s.name = names[i].slice(0, 160)));
                inputs = [file(data, "rack.json", "collection")];
            }
            assert.deepEqual(w.load(inputs).problems, [], route);
        }
        const suites = w.file().suites;
        assert.deepEqual(suites.map((s) => s.project.name), names, route);
        const sheets = C.sheets(w.col, w.col.suites.map((s) => ({ ...s, project: w.projects.get(s.project) })));
        const parts = unzip(workbook.build(sheets));
        for (const sheet of [2, 4]) {
            const xml = parts["xl/worksheets/sheet" + sheet + ".xml"];
            const label = route === "legacy" ? prefix + "�" : prefix;
            for (const id of ["meter0", "meter1"]) assert.ok(xml.includes(label + " [" + id + "]"), route + " " + id);
            if (route !== "legacy") assert.ok(!xml.includes("�"), route);
        }
        if (route !== "legacy") assert.deepEqual(suites.map((s) => s.name), [prefix, prefix], route);
    }
});
test("invalid loose entry metadata cannot invalidate a healthy sibling", () => {
    const bad = { format: "hardwaretest-review/1", events: { find: 3 } };
    for (const broken of [bad, { ...bad, name: 123 }, { ...bad, name: "x".repeat(200) },
        { ...bad, name: "\uD800" }, { ...bad, name: "\uDFFF" },
        ...["bad id", null, {}, 123, "x".repeat(81)].map((project) => draft(project))]) {
        const good = draft("good");
        for (const entries of [{ broken, good }, { good, broken }]) {
            const data = { ...world().file(), entries };
            const w = world();
            const r = w.load([{ ...files.open(Buffer.from(JSON.stringify(data))), file: "rack.json" }]);
            assert.deepEqual(actions(r), ["good new"]);
            assert.deepEqual(r.problems.map((p) => p.file), ["broken"]);
            assert.equal(w.project("good").tests.length, good.tests.length);
        }
    }
});
test("a non-text suite name is reported without interrupting a folder import", () => {
    const open = (file, data) => ({ file, ...files.open(Buffer.from(JSON.stringify(data))) });
    const good = open("good.json", draft("good"));
    for (const name of [123, true, ["good"], {}]) {
        const bad = open("bad.json", { ...world().file(), suites: [{ id: "s1", name, draft: draft("bad") }] });
        for (const inputs of [[bad, good], [good, bad]]) {
            const w = world();
            const r = w.load(inputs);
            assert.deepEqual(actions(r), ["good new"]);
            assert.deepEqual(r.problems.map((p) => p.file), ["bad.json"]);
            assert.match(r.problems[0].message, /suite name/);
            assert.deepEqual(w.col.suites.map((s) => s.key), ["good"]);
        }
    }
});
test("an invalid collection file does not stop the other files or change anything", () => {
    const w = world(C.create("Audit", "Mel", "Mine"));
    const id = w.col.id;
    for (const spoil of [
        (c) => (c.edited = "yesterday"),
        (c) => (c.suites = null),
        // Fails only after its names were merged.
        (c) => (c.suites = Array.from({ length: 200 }, (_, i) => ({ id: "s" + i, name: "Spare " + i }))),
    ]) {
        const bad = { ...C.record(C.create("Theirs", "Eve", "Other", id, "2999-01-01T00:00:00.000Z"), new Map()) };
        spoil(bad);
        const start = world(C.expect(w.col, ["Kept"]));
        const r = start.load([file(bad, "bad.json", "collection"), file(draft("psu"), "psu.json")]);
        assert.deepEqual(actions(r), ["psu new"]);
        assert.deepEqual(r.problems.map((p) => p.file), ["bad.json"]);
        assert.deepEqual([start.col.name, start.col.auditor, start.col.suites.length], ["Audit", "Mel", 2]);
    }
});
test("a backup that continues this history says which reviews it reopened", () => {
    const start = M.project("psu");
    M.apply(start, { type: "import", data: draft("psu") });
    review(start, 1);
    review(start, 2);
    const later = structuredClone(start);
    M.apply(later, { type: "import", data: draft("psu", (d) => (d.tests[0].name = "Changed")) });
    const kept = later.tests.filter((t) => t.review).length;
    assert.ok(kept < 2);
    const w = world();
    w.load([file(M.record(start), "s.json", "backup")]);
    const [change] = w.load([file(M.record(later), "l.json", "backup")]).changes;
    assert.deepEqual([change.action, change.reviewed, change.reopened], ["updated", kept, 2 - kept]);
});
test("a collection that could not be opened again is refused with its size", () => {
    const w = world(C.expect(C.create("Größe"), ["Empty"]));
    w.load([file(draft("psu")), file(draft("signals"))]);
    review(w.project("psu"));
    const bytes = Buffer.byteLength(JSON.stringify(C.record(w.col, w.projects)));
    assert.equal(C.size(w.col, w.projects), bytes);
    C.fits(w.col, w.projects, "Nothing was loaded.", bytes);
    assert.throws(
        () => C.fits(w.col, w.projects, "Nothing was loaded.", bytes - 1),
        /can be opened again\. Nothing was loaded\. Split it/,
    );
});
test("a packed collection that could not be opened again is refused", () => {
    const inputs = [file(draft("psu")), file(draft("signals"))];
    const packed = C.pack("Rack", inputs);
    // Opened in the browser, each draft becomes a project, and the collection is larger.
    const opened = world(C.read(packed));
    opened.load([file(packed, "Rack.json", "collection")]);
    const bytes = C.size(opened.col, opened.projects);
    assert.ok(bytes > Buffer.byteLength(JSON.stringify(packed)));
    C.pack("Rack", inputs, undefined, bytes);
    assert.throws(() => C.pack("Rack", inputs, undefined, bytes - 1), /can be opened again\. It was not written/);
});
test("the workbook marks a response to an earlier request", () => {
    const w = world();
    w.load([file(draft("psu"))]);
    const p = w.project("psu");
    const t = p.tests.find((t) => t.notes.some((n) => n.ask));
    const at = t.notes.findIndex((n) => n.ask);
    M.apply(p, { type: "evidence", kind: "Response", id: t.id, note: at, actor: "Mel", text: "Only Kim" });
    const said = () => {
        const { rows } = C.sheets(w.col, [{ ...w.col.suites[0], project: w.project("psu") }]).find((s) => s.name === "Agent notes");
        return rows.flat().find((x) => String(x).includes("Only Kim"));
    };
    assert.equal(said(), "Mel · Only Kim");
    w.load([file(draft("psu", (d) => (d.tests[t.id - 1].notes[at].ask = "Which build?")))]);
    assert.equal(said(), "Mel · Only Kim (given before this request)");
    w.load([file(draft("psu", (d) => {
        d.tests[t.id - 1].excerpts.find((e) => e.id === "capture").file = "new/capture.py";
    }))]);
    assert.equal(said(), undefined);
    const sheets = C.sheets(w.col, [{ ...w.col.suites[0], project: w.project("psu") }]);
    const evidence = sheets.find((s) => s.name === "Findings and evidence").rows;
    assert.ok(evidence.some((row) => row.includes("Only Kim") && row.includes("Mel")));
});
test("the workbook distinguishes canonical labels without changing their saved spelling", () => {
    const names = ["Mètre A", "Me\u0300tre A", "Mètre  A"];
    const listed = names.map((name, i) => {
        const project = signedManual("Template");
        M.apply(project, { type: "evidence", kind: "Finding", id: 1, actor: "Lee", text: "Check " + i });
        return { id: "row" + i, name, project };
    });
    listed.push({ id: "taken", name: "Me\u0300tre A [row0]" });
    const sheets = C.sheets(C.create("Audit"), listed);
    const labels = ["Mètre A [row0] (2)", "Me\u0300tre A [row1]", "Mètre  A [row2]"];
    for (const name of ["Tests", "Findings and evidence", "History"]) {
        const rows = sheets.find((s) => s.name === name).rows.slice(1);
        assert.deepEqual([...new Set(rows.map((r) => r[0]))], labels);
    }
    assert.deepEqual(sheets[0].rows.slice(-4).map((r) => r[0]), [...labels, listed[3].name]);
    assert.deepEqual(listed.slice(0, 3).map((s) => s.name), names);
});
test("the workbook never gives a suite the longer name that tells another one apart", () => {
    const names = (list) =>
        C.sheets(C.create("Audit"), list.map(([id, name]) => ({ id, name })))
            .find((s) => s.name === "Summary").rows.slice(-list.length).map((r) => r[0]);
    const all = [["A", "DMM"], ["B", "DMM"], ["C", "DMM [A]"], ["D", "DMM [A] (2)"]];
    assert.deepEqual(names(all), ["DMM [A] (3)", "DMM [B]", "DMM [A]", "DMM [A] (2)"]);
    assert.deepEqual(names([["A", "DMM"], ["B", "DMM"]]), ["DMM [A]", "DMM [B]"]);
});
test("the workbook tells suites with the same name apart on every sheet", () => {
    const w = world();
    w.load([file(draft("one")), file(draft("two"))]);
    for (const [name, text] of [["one", "Wrong unit"], ["two", "Wrong range"]])
        M.apply(w.project(name), { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text });
    const listed = (extra = []) => [
        ...w.col.suites.map((s) => ({ id: s.id, name: "Same", project: w.projects.get(s.project) })),
        ...extra,
    ];
    const sheets = C.sheets(w.col, listed([{ id: "s3", name: "Same" }, { id: "s4", name: "Other" }]));
    const rows = (name) => sheets.find((s) => s.name === name).rows.slice(1);
    assert.deepEqual(
        rows("Findings and evidence").map((r) => [r[0], r[4]]),
        [
            ["Same [one]", "Wrong unit"],
            ["Same [two]", "Wrong range"],
        ],
    );
    for (const name of ["Tests", "Questions", "Agent notes", "History"])
        assert.deepEqual([...new Set(rows(name).map((r) => r[0]))], ["Same [one]", "Same [two]"], name);
    const summary = sheets[0].rows.slice(sheets[0].head + 1).map((r) => r[0]);
    assert.deepEqual(summary, ["Same [one]", "Same [two]", "Same [s3]", "Other"]);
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
test("the collect command explains newer collection versions", (t) => {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), "ht-collect-"));
    t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
    const source = path.join(dir, "future.json");
    fs.writeFileSync(source, JSON.stringify({ ...world().file(), level: 99 }));
    assert.throws(() => require("../collect.cjs")("Audit", [source]), /needs version 99/);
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
    assert.match(run("c.json", ...source).stderr.toString(), /Two files hold the suite signals: .*\.json and .*3\.json\. Keep one/);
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
    // Drafts in subfolders count, and other JSON there is named and left out.
    fs.mkdirSync(path.join(input, "nested/deep"), { recursive: true });
    fs.writeFileSync(path.join(input, "nested/deep/5.json"), JSON.stringify(draft("deep")));
    fs.writeFileSync(path.join(input, "nested/package.json"), "{}");
    const nested = run("f.json");
    assert.equal(nested.status, 0, nested.stderr.toString());
    assert.match(nested.stdout.toString(), /Skipped .*package\.json · not a draft/);
    assert.deepEqual(suites("f.json").map((s) => s.name), ["signals", "fixture-demo", "deep"]);
    const alone = (...inputs) => spawnSync(process.execPath, [path.join(__dirname, "../collect.cjs"), "x", ...inputs, "--out", path.join(dir, "g.json")]).stderr.toString();
    assert.match(alone(path.join(input, "nested/package.json")), /not a draft/);
    fs.rmSync(path.join(input, "nested/deep"), { recursive: true });
    assert.match(alone(path.join(input, "nested")), /No drafts/);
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
test("loose filenames inside a collection are checked against stored and incoming listings", () => {
    const project = signedManual("DMM");
    const expected = ["PSU", "DMM"];
    const listings = expected.map((name, i) => ({ name, id: "suite" + i }));
    for (const [key, value] of [["PSU.project.json", M.record(project)], ["PSU.draft.json", draft("DMM")]])
        for (const suites of [[], [listings[0]], [listings[1]], listings]) {
            const data = { ...world().file(), suites, projects: { [key]: value } };
            const input = { ...files.open(Buffer.from(JSON.stringify(data))), file: "rack.json" };
            const other = manualCollection("names", ...listings);
            for (const inputs of [[input], [input, other], [other, input]]) {
                const w = inputs.length === 1 ? world(C.expect(C.create("Audit"), expected)) : world();
                const r = w.load(structuredClone(inputs));
                assert.equal(r.problems.length, 1);
                assert.equal(r.problems[0].file, key);
                assert.match(r.problems[0].message, /file name fits “PSU” but its contents fit “DMM”/);
                assert.deepEqual(r.changes, []);
                assert.deepEqual(approvedSuites(w), []);
                assert.deepEqual(r.without.sort(), ["DMM", "PSU"]);
            }
        }
});
test("a loose filename conflict keeps valid siblings and deliberate packed labels through replay", () => {
    // Two unrelated reviews can start with the same command and timestamp.
    const at = "2026-01-01T00:00:00.000Z";
    const listed = [{ id: "s1", name: "PSU" }, packedManual("s2", signedManual("Scope", at))];
    const project = M.record(signedManual("DMM", at));
    // Only the first action coincides, even on a fast test runner.
    project.events[1].at = new Date(Date.parse(listed[1].project.events[1].at) + 1).toISOString();
    const read = (data) => ({ ...files.open(Buffer.from(JSON.stringify(data))), file: "mixed.json" });
    for (const names of [["PSU", "DMM"], ["DMM", "PSU"]]) {
        const w = world(C.expect(C.create("Audit"), names));
        const r = w.load([read({ ...world().file(), suites: listed, projects: { "PSU.project.json": project } })]);
        assert.equal(r.problems.length, 1);
        assert.deepEqual(r.without.sort(), ["DMM", "PSU"]);
        assert.deepEqual(approvedSuites(w), ["Scope"]);
        const restored = world();
        assert.deepEqual(restored.load([read(w.file())]).problems, []);
        assert.deepEqual(approvedSuites(restored), ["Scope"]);
        const explicit = read({ ...world().file(), suites: [{ ...listed[0], project }] });
        const target = world();
        assert.deepEqual(target.load([explicit]).problems, []);
        assert.deepEqual(approvedSuites(target), ["PSU"]);
    }
});
test("a loose file referencing a suite ID cannot approve the wrong stored name", () => {
    const supply = { id: "psu", name: "Power Supply" }, meter = { id: "meter", name: "DMM" };
    const listed = manualCollection("names", supply, meter);
    const scope = signedManual("Scope");
    // An independent first event, even on a clock with millisecond precision.
    scope.events[0].at = "2020-01-01T00:00:00.000Z";
    const open = (suites, projects) => ({ file: "rack.json", ...files.open(Buffer.from(JSON.stringify({
        ...world().file(), suites, projects
    }))) });
    for (const [key, value] of [["psu.project.json", M.record(signedManual("DMM"))], ["psu.draft.json", draft("DMM")]])
        for (const suites of [[supply], [meter, supply], [supply, meter], []]) {
            const input = open([...suites, packedManual("scope", scope)], { [key]: value });
            for (const inputs of [[input, listed], [listed, input], [input]]) {
                const w = world();
                if (inputs.length === 1) w.load([listed]);
                const r = w.load(structuredClone(inputs));
                assert.equal(r.problems.length, 1);
                assert.equal(r.problems[0].file, key);
                assert.match(r.problems[0].message, /file name fits “Power Supply” but its contents fit “DMM”/);
                assert.match(r.problems[0].message, /Correct the entry name in the collection/);
                assert.deepEqual(r.changes.map((c) => c.name), ["Scope"]);
                assert.deepEqual(approvedSuites(w), ["Scope"]);
                const restored = world();
                assert.deepEqual(restored.load([file(w.file(), "replay.json", "collection")]).problems, []);
                assert.deepEqual(approvedSuites(restored), ["Scope"]);
                assert.deepEqual(r.without.sort(), ["DMM", "Power Supply"]);
            }
        }
    const w = world();
    const r = w.load([open([supply, meter], { "DMM.json": draft("psu") })]);
    assert.deepEqual(r.problems, []);
    assert.deepEqual(actions(r), ["Power Supply new"]);
});
test("a loose file that identifies a renamed stored suite keeps the old name free", () => {
    const open = (file, value, listing = world().file()) => ({ file: "rack.json",
        ...files.open(Buffer.from(JSON.stringify({ ...listing, entries: { [file]: value } }))) });
    for (const manual of [true, false]) for (const included of [false, true]) {
        const name = manual ? "Meter" : "PSU";
        const label = manual ? "Load meter" : "PSU rev B";
        const w = world();
        if (manual) w.load([manualBackup(signedManual(name))]);
        else {
            w.load([file(draft("psu"))]);
            review(w.project("psu"));
        }
        const [s] = w.col.suites;
        s.name = label;
        w.col = C.expect(w.col, [name]);
        const p = structuredClone(w.project(label));
        M.apply(p, { type: "reopen", id: 1 });
        const listing = included ? { ...w.file(), suites: w.col.suites.map(({ id, name }) => ({ id, name })) } : world().file();
        const input = manual ? open(label + ".review.json", M.record(p), listing) :
            open(label + ".json", draft("psu", (d) => d.tests[0].configuration = "Updated"), listing);
        assert.equal(C.trusted(input), manual);
        const r = w.load([structuredClone(input)]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(actions(r), [label + " updated"]);
        assert.deepEqual(r.without, [name]);
        assert.deepEqual(approvedSuites(w), []);
        assert.equal(w.col.suites[0].id, s.id);
        assert.equal(w.project(label).tests[0].review, null);
        assert.equal(w.project(name), undefined);
    }
});
test("the same suite ID can be renamed while a loose draft reopens its review", () => {
    const w = world();
    w.load([file(draft("dmm"))]);
    review(w.project("dmm"));
    const [s] = w.col.suites;
    s.name = "DMM";
    const data = { ...w.file(), edited: new Date(Date.parse(w.col.edited) + 1000).toISOString(),
        suites: [{ id: s.id, name: "Load meter" }],
        drafts: { "Load meter.json": draft("dmm", (d) => d.tests[0].configuration = "Updated") } };
    const input = { file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) };
    const r = w.load([input]);
    assert.deepEqual(r.problems, []);
    assert.deepEqual(actions(r), ["Load meter updated"]);
    assert.deepEqual(w.col.suites.map((x) => [x.id, x.name]), [[s.id, "Load meter"]]);
    assert.deepEqual(approvedSuites(w), []);
});
function namedBackup(suites, key, p) {
    const data = { ...world().file(), suites, projects: { [key]: M.record(p) } };
    return { file: "batch.json", ...files.open(Buffer.from(JSON.stringify(data))) };
}
test("a loose manual continuation can follow a renamed history in another file", () => {
    const before = signedManual("Meter");
    const after = structuredClone(before);
    M.apply(after, { type: "reopen", id: 1 });
    const old = { id: "old", name: "Meter" };
    const rack = manualCollection("first", { ...packedManual("load", before), name: "Load meter" }, old);
    const next = namedBackup([], "Load meter.review.json", after);
    for (const batch of [[rack, next], [next, rack]]) {
        const w = world();
        const r = w.load(structuredClone(batch));
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /predates/);
        assert.deepEqual(r.without, ["Meter"]);
        assert.deepEqual(w.project("Load meter").events, after.events);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("a loose approval cannot bypass conflicting histories using an empty suite ID", () => {
    const signed = signedManual("DMM");
    for (const alias of [true, false]) for (const listed of [true, false]) {
        const p = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
        if (alias) p.name = "Load meter";
        else M.apply(p, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Conflict" });
        const supply = { id: "s1", name: "PSU" };
        const w = world();
        w.load([manualCollection("old", { ...packedManual("s2", p), name: "Load meter" }, ...(listed ? [supply] : []))]);
        const r = w.load([namedBackup([supply], "PSU.review.json", signed)]);
        assert.equal(r.problems.length, 1);
        assert.equal(r.problems[0].file, "PSU.review.json");
        assert.match(r.problems[0].message, /shares review history|different review work/);
        assert.deepEqual(r.changes, []);
        assert.deepEqual(r.without, ["PSU"]);
        assert.deepEqual(w.project("Load meter").events, p.events);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("a misfiled renamed approval leaves the explicitly listed suite visible", () => {
    for (const [name, key] of [["CS low", "/CS low"], ["12V", "5V / 12V"], ["DMM", "PSU"]])
        for (const listed of [true, false]) {
            const signed = signedManual(name);
            const before = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
            const w = world();
            const empty = { id: "s1", name: key };
            w.load([manualCollection("old", { ...packedManual("s2", before), name: "Load meter" }, ...(listed ? [empty] : []))]);
            const r = w.load([namedBackup([empty], key, signed)]);
            assert.equal(r.problems.length, 1);
            assert.equal(r.problems[0].file, key);
            assert.match(r.problems[0].message, /its contents fit “Load meter”/);
            assert.deepEqual(r.without, [key]);
            assert.deepEqual(w.col.suites.map((s) => s.id), ["s2", "s1"]);
            assert.deepEqual(approvedSuites(w), []);
        }
});
test("a renamed copy supersedes its loose backup and independently listed predecessor", () => {
    const before = signedManual("DMM (copy)");
    for (const drafted of [false, true]) {
        const after = structuredClone(before);
        if (drafted) M.apply(after, { type: "import", data: draft("meter") });
        M.apply(after, { type: "reopen", id: 1 });
        const later = manualCollection("later", { ...packedManual("s1", after), name: "DMM" });
        for (const early of [manualBackup(before), looseManual(before), manualCollection("early", packedManual("s0", before))])
            for (const batch of [[early, later], [later, early]]) {
                const w = world();
                const r = w.load(structuredClone(batch));
                assert.equal(r.problems.length, 1);
                assert.match(r.problems[0].message, /predates/);
                assert.deepEqual(w.col.suites.map((s) => [s.id, s.name]), [["s1", "DMM"]]);
                assert.deepEqual(w.project("DMM").events, after.events);
                assert.deepEqual(approvedSuites(w), []);
            }
    }
});
test("a shortened suite label protects long backups from misleading filenames", () => {
    for (const name of ["A".repeat(175), "A".repeat(159) + "🔬 test"]) {
        const label = files.suiteLabel(name);
        const suites = [{ id: "s1", name: "PSU" }, { id: "s2", name: label }];
        const p = M.project(name);
        M.apply(p, { type: "import", data: draft("scope") });
        review(p);
        for (const backup of [p, signedManual(name)]) {
            const key = "PSU.review.json";
            for (const input of [file(M.record(backup), key, "backup"), namedBackup(suites, key, backup),
                namedBackup([], key, backup), namedBackup([suites[0]], key, backup)]) {
                const w = world();
                w.load([manualCollection("names", ...suites)]);
                const r = w.load([input]);
                assert.equal(r.problems.length, 1);
                assert.equal(r.problems[0].file, key);
                assert.match(r.problems[0].message, /file name fits “PSU”/);
                assert.deepEqual(r.without, ["PSU", label]);
                assert.deepEqual(approvedSuites(w), []);
            }
        }
    }
});
test("an inferred listing yields to the stored review even without a distinct filename", () => {
    for (const manual of [true, false]) for (const reverse of [true, false])
        for (const kind of ["download", "unrelated", "array", "direct"]) {
            const w = world();
            if (manual) w.load([manualBackup(signedManual("Meter"))]);
            else {
                w.load([file(draft("Meter"))]);
                review(w.project("Meter"));
            }
            const [owner] = w.col.suites;
            owner.name = "Load meter";
            w.col = C.expect(w.col, ["Meter"]);
            const suites = w.col.suites.map(({ id, name }) => ({ id, name }));
            if (reverse) suites.reverse();
            const p = structuredClone(w.project("Load meter"));
            M.apply(p, { type: "reopen", id: 1 });
            const value = manual || kind === "download" ? M.record(p) : draft("Meter", (d) => d.tests[0].configuration = "revised");
            const key = kind === "download" ? "Meter.project.json" : "export.json";
            const entries = kind === "array" ? [value] : kind === "direct" ? value : { [key]: value };
            const data = { ...world().file(), suites, entries };
            const input = { file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) };
            const r = w.load([structuredClone(input)]);
            assert.deepEqual(r.problems, []);
            assert.deepEqual(actions(r), ["Load meter updated"]);
            assert.deepEqual(r.without, ["Meter"]);
            assert.equal(w.project("Load meter").tests[0].review, null);
            assert.deepEqual(approvedSuites(w), []);
            const restored = world();
            assert.deepEqual(restored.load([file(w.file(), "again.json", "collection")]).problems, []);
            assert.deepEqual(approvedSuites(restored), []);
            assert.equal(restored.project("Meter"), undefined);
        }
});
test("literal dictionary IDs take precedence over filename stems in draft conflicts", () => {
    for (const id of ["s-1.json", "100.JSON", "meter.review.json"]) {
        const suites = [{ id, name: "Power Supply" }, { id: "meter", name: "DMM" },
            { id: "other", name: "Scope", draft: draft("scope") }];
        const data = { ...world().file(), suites, drafts: { [id]: draft("DMM") } };
        const w = world();
        const result = w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        assert.deepEqual(result.without, ["Power Supply", "DMM"]);
        assert.deepEqual(actions(result), ["Scope new"]);
        assert.equal(result.problems.length, 1);
        assert.equal(result.problems[0].file, id);
        assert.match(result.problems[0].message, /file name fits “Power Supply” but its contents fit “DMM”/);
        const again = world();
        const restored = again.load([file(w.file(), "again.json", "collection")]);
        assert.deepEqual(restored.without, result.without);
        assert.deepEqual(approvedSuites(again), []);
    }
});
test("numeric and filename-like dictionary keys identify suites while array indexes do not", () => {
    const p = signedManual("DMM");
    const other = signedManual("Scope");
    other.events[0].at = "2020-01-01T00:00:00.000Z";
    const sibling = packedManual("scope", other);
    for (const id of ["0", "100", "s-1.json", "100.JSON", "meter.review.json"]) for (const embedded of [false, true]) {
        const suites = [{ id, name: "Power Supply" }, { id: "meter", name: "DMM" }];
        for (const array of [false, true]) {
            const projects = array ? [M.record(p)] : { [id]: M.record(p) };
            const data = { ...world().file(), suites: [...(embedded ? suites : []), sibling], projects };
            const input = { file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) };
            const w = world();
            if (!embedded) w.load([manualCollection("names", ...suites)]);
            const r = w.load([input]);
            if (array) {
                assert.deepEqual(r.problems, []);
                assert.deepEqual(approvedSuites(w).sort(), ["DMM", "Scope"]);
            } else {
                assert.equal(r.problems.length, 1);
                assert.equal(r.problems[0].file, id);
                assert.match(r.problems[0].message, /file name fits “Power Supply” but its contents fit “DMM”/);
                assert.deepEqual(approvedSuites(w), ["Scope"]);
                const restored = world();
                restored.load([file(w.file(), "again.json", "collection")]);
                assert.deepEqual(approvedSuites(restored), ["Scope"]);
            }
        }
    }
});
test("manual histories take precedence over inferred rows in complete and partial manifests", () => {
    const signed = signedManual("Meter");
    const before = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
    const reopened = structuredClone(signed);
    M.apply(reopened, { type: "reopen", id: 1 });
    const first = { id: "load", name: "Load meter" }, second = { id: "free", name: "Meter" };
    for (const [start, end] of [[signed, signed], [before, signed], [signed, reopened]])
        for (const kind of ["Meter.review.json", "Meter", "array", "direct", "neutral.json"])
            for (const variant of ["both", "first", "second", "packed", "packed+stored"]) {
                const stored = { ...first, project: M.record(start) };
                const w = world();
                if (variant !== "packed") w.load([manualCollection("there", stored, second)]);
                const suites = variant === "first" ? [first] : variant === "second" ? [second] :
                    [variant.startsWith("packed") ? stored : first, second];
                const value = M.record(end);
                const entries = kind === "array" ? [value] : kind === "direct" ? value : { [kind]: value };
                const input = { ...files.open(Buffer.from(JSON.stringify({ ...world().file(), suites, entries }))), file: "in.json" };
                const r = w.load([input]);
                assert.equal(r.problems.length, variant.startsWith("packed") ? 1 : 0, kind + " " + variant);
                if (variant.startsWith("packed")) assert.match(r.problems[0].message, /predates|already included/);
                assert.deepEqual(r.without, ["Meter"]);
                assert.deepEqual(w.col.suites.map((s) => s.id), ["load", "free"]);
                assert.deepEqual(w.project("Load meter").events, end.events);
                const approved = end === signed ? ["Load meter"] : [];
                assert.deepEqual(approvedSuites(w), approved);
                const restored = world();
                assert.deepEqual(restored.load([file(w.file(), "again.json", "collection")]).problems, []);
                assert.deepEqual(approvedSuites(restored), approved);
                assert.equal(restored.project("Meter"), undefined);
            }
});
test("listing the stored suite cannot hide a fork from an unnamed backup", () => {
    const signed = signedManual("Meter");
    const fork = M.replay({ ...M.record(signed), events: signed.events.slice(0, -1) });
    M.apply(fork, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Conflict" });
    for (const entries of [[M.record(signed)], M.record(signed), { "Meter.json": M.record(signed) }]) {
        const w = world();
        w.load([manualCollection("before", { ...packedManual("s1", fork), name: "Load meter" })]);
        const data = { ...world().file(), suites: [{ id: "s1", name: "Load meter" }], entries };
        const r = w.load([{ file: "again.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /different review work/);
        assert.deepEqual(w.col.suites.map((s) => s.id), ["s1"]);
        assert.deepEqual(w.project("Load meter").events, fork.events);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("an inferred former label alone cannot rename a signed review on successful import", () => {
    const w = world();
    w.load([file(draft("Power-Supply"))]);
    review(w.project("Power-Supply"));
    w.col.suites[0].name = "Power Supply";
    const saved = w.file(), edited = new Date(Date.parse(saved.edited) + 1000).toISOString();
    const data = { ...saved, edited, suites: [{ id: "external", name: "Power-Supply" }],
        entries: [saved.suites[0].project] };
    const result = w.load([{ file: "new.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
    assert.deepEqual(result.problems, []);
    assert.deepEqual(approvedSuites(w), ["Power Supply"]);
    assert.deepEqual(w.file().suites, saved.suites);
});
test("a newer collection cannot rename a stored suite with a synthetic label", () => {
    for (const backup of [false, true]) for (const array of [false, true]) {
        const w = world();
        w.load([file(draft("psu"))]);
        const p = w.project("psu");
        w.col.suites[0].name = "Power Supply";
        review(p);
        const change = draft("psu", (d) => d.tests[0].configuration = "Changed");
        const later = structuredClone(p);
        M.apply(later, { type: "import", data: change });
        const entry = backup ? M.record(later) : change;
        const data = { ...w.file(), suites: [], edited: new Date(Date.parse(w.col.edited) + 1000).toISOString(),
            entries: array ? [entry] : { "psu.json": entry } };
        const r = w.load([{ file: "new.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(w.col.suites.map((s) => s.name), ["Power Supply"]);
        assert.deepEqual(approvedSuites(w), []);
    }
});
test("an invalid name in an unplaced backup cannot block a valid sibling", () => {
    for (const name of [123, true, [], {}, { toString: 1 }]) for (const reverse of [false, true]) {
        const w = world();
        w.load([file(draft("psu"))]);
        const [s] = w.col.suites;
        s.name = "Load meter";
        const suites = [{ id: s.id, name: s.name }, { id: "old", name: "PSU" }];
        const value = { ...M.record(w.project(s.name)), name };
        const data = { ...world().file(), suites,
            entries: { "Load meter.review.json": value } };
        const input = { file: "bad.json", ...files.open(Buffer.from(JSON.stringify(data))) };
        const good = file(draft("good"), "good.json");
        const r = w.load(reverse ? [input, good] : [good, input]);
        assert.equal(r.problems.length, 1);
        assert.equal(r.problems[0].file, "Load meter.review.json");
        assert.doesNotMatch(r.problems[0].message, /file name fits/);
        assert.deepEqual(actions(r), ["good new"]);
        assert.ok(w.project("good"));
    }
});
for (const kind of ["draft", "backup", "damaged draft", "unsupported backup", "multiple payloads",
    "multiple secondary", "multiple damaged"])
test("duplicate legacy IDs cannot relabel an independent signed listing · " + kind, () => {
    for (const explicit of kind.startsWith("multiple") ? [false, true] : [false])
    for (const reverse of [false, true]) for (const flip of [false, true]) {
        const w = world(C.expect(C.create("Audit"), ["PSU.A", "Backup PSU"]));
        const [owner] = w.col.suites;
        for (const s of w.col.suites) {
            const p = M.project(s.name);
            M.apply(p, { type: "import", data: draft("psu") });
            if (s === owner) review(p);
            s.key = "psu";
            s.project = s.name;
            w.projects.set(s.project, p);
        }
        if (flip) w.col.suites.reverse();
        const saved = w.file(), name = "PSU-A", edited = new Date(Date.parse(saved.edited) + 1000).toISOString();
        const revised = structuredClone(w.project(owner.name));
        M.apply(revised, { type: "reopen", id: 1 });
        const load = (corrected) => {
            const packed = kind.endsWith("draft")
                ? { draft: draft("psu", (d) => {
                    if (!corrected && kind === "damaged draft") d.tests = null;
                    else d.tests[0].configuration = "Revised";
                }) }
                : { project: { ...M.record(revised), ...(!corrected && kind === "unsupported backup" && { level: 99 }) } };
            if (!corrected && kind.startsWith("multiple")) {
                if (kind === "multiple secondary") {
                    const old = M.project("Old");
                    M.apply(old, { type: "import", data: draft("old-id") });
                    M.apply(old, { type: "import", data: draft("psu") });
                    packed.project = M.record(old);
                }
                if (kind === "multiple damaged") packed.project.events = {};
                packed.draft = draft("psu");
            }
            const suites = [{ id: explicit ? owner.id : "ext-1", name }, { id: "ext-2", name: "Other", ...packed }];
            if (reverse) suites.reverse();
            const data = { ...saved, edited, suites };
            return w.load([{ file: "legacy.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        };
        const refused = load(false);
        assert.equal(refused.problems.length, 1);
        assert.match(refused.problems[0].message, kind.startsWith("multiple")
            ? /more than one draft or backup/ : /More than one suite uses the project ID psu/);
        assert.deepEqual(approvedSuites(w), ["PSU.A"]);
        assert.deepEqual(refused.without, []);
        assert.deepEqual(w.file().suites, saved.suites);
        const kept = w.col.suites.find((s) => s.id === owner.id);
        assert.deepEqual(kept.pendingName, { name, edited });
        w.col.suites = [kept];
        const retry = load(true);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(actions(retry), [name + " updated"]);
        assert.deepEqual(retry.without, []);
        assert.deepEqual(approvedSuites(w), []);
        const restored = world();
        assert.deepEqual(restored.load([file(w.file(), "saved.json", "collection")]).problems, []);
        assert.deepEqual(restored.file().suites, w.file().suites);
    }
});
test("legacy owners of one ID do not compete by list order for a named loose draft", () => {
    for (const reverse of [true, false]) for (const listed of [true, false]) {
        const w = world(C.expect(C.create("Audit"), ["Power Supply", "DMM"]));
        for (const s of w.col.suites) {
            const p = M.project(s.name);
            M.apply(p, { type: "import", data: draft("shared") });
            review(p);
            s.key = "shared";
            s.project = s.name;
            w.projects.set(s.project, p);
        }
        const suites = w.col.suites.map(({ id, name }) => ({ id, name }));
        if (reverse) w.col.suites.reverse();
        const data = { ...world().file(), suites: listed ? suites : [],
            drafts: { "DMM.json": draft("shared", (d) => d.tests[0].configuration = "Revised") } };
        const r = w.load([{ file: "legacy.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        if (listed) {
            assert.deepEqual(r.problems, []);
            assert.deepEqual(actions(r), ["DMM updated"]);
            assert.deepEqual(approvedSuites(w), ["Power Supply"]);
        } else {
            assert.equal(r.problems.length, 1);
            assert.match(r.problems[0].message, /More than one suite uses the project ID shared/);
            assert.deepEqual(approvedSuites(w).sort(), ["DMM", "Power Supply"]);
        }
    }
});
test("a download bearing the new suite label cannot revive a renamed copy's approval", () => {
    const before = signedManual("DMM (copy)");
    for (const drafted of [true, false]) {
        const after = structuredClone(before);
        if (drafted) M.apply(after, { type: "import", data: draft("meter") });
        M.apply(after, { type: "reopen", id: 1 });
        const old = manualBackup({ ...before, name: "DMM" });
        const later = manualCollection("later", { ...packedManual("s1", after), name: "DMM" });
        for (const inputs of [[old, later], [later, old]]) {
            const w = world();
            const r = w.load(structuredClone(inputs));
            assert.equal(r.problems.length, 1);
            assert.match(r.problems[0].message, /predates/);
            assert.deepEqual(w.col.suites.map((s) => [s.id, s.name]), [["s1", "DMM"]]);
            assert.deepEqual(w.project("DMM").events, after.events);
            assert.deepEqual(approvedSuites(w), []);
        }
    }
});
for (const manual of [true, false]) test("a loose " + (manual ? "reopening" : "draft revision") +
    " follows a renamed review across incoming manifests and independent IDs", () => {
    const label = manual ? "Load meter" : "PSU rev B", free = manual ? "Meter" : "PSU";
    const p = manual ? signedManual(free) : M.project("psu");
    if (!manual) {
        M.apply(p, { type: "import", data: draft("psu") });
        review(p);
    }
    const next = structuredClone(p);
    M.apply(next, { type: "reopen", id: 1 });
    const first = { id: "load", name: label }, other = { id: "old", name: free };
    const rack = manualCollection("rack", { ...first, project: M.record(p) }, other);
    const entry = manual ? M.record(next) : draft("psu", (d) => d.tests[0].configuration = "Revised");
    for (const stored of [true, false]) for (const reverse of [false, true])
        for (const suites of [[{ ...first, id: "fresh" }, { ...other, id: "blank" }], [first, other], []]) {
            const w = world();
            const data = { ...world().file(), suites, entries: { [label + (manual ? ".review.json" : ".json")]: entry } };
            const input = { file: "next.json", ...files.open(Buffer.from(JSON.stringify(data))) };
            if (stored) w.load([structuredClone(rack)]);
            const r = w.load(structuredClone(stored ? [input] : reverse ? [rack, input] : [input, rack]));
            assert.equal(r.problems.length, !stored && manual ? 1 : 0, JSON.stringify({ stored, suites, errors: r.problems }));
            if (r.problems.length) assert.match(r.problems[0].message, /predates/);
            assert.deepEqual(r.without, [free]);
            assert.deepEqual(w.col.suites.map((s) => s.name).sort(), [label, free].sort());
            assert.equal(w.project(label).tests[0].review, null);
            assert.deepEqual(approvedSuites(w), []);
            const restored = world();
            assert.deepEqual(restored.load([file(w.file(), "again.json", "collection")]).problems, []);
            assert.deepEqual(approvedSuites(restored), []);
            assert.equal(restored.project(free), undefined);
        }
});
test("a draft paired with a backup never silently restores an earlier version", () => {
    const old = draft("psu");
    const p = M.project("psu");
    M.apply(p, { type: "import", data: old });
    M.apply(p, { type: "import", data: draft("psu", (d) => d.tests[0].configuration = "New") });
    review(p);
    const rack = manualCollection("rack", { ...packedManual("s1", p), name: "PSU rev B" });
    const data = { ...world().file(), drafts: { "PSU rev B.json": old } };
    const revision = { file: "revision.json", ...files.open(Buffer.from(JSON.stringify(data))) };
    for (const inputs of [[rack, revision], [revision, rack]]) {
        const w = world();
        const r = w.load(structuredClone(inputs));
        assert.deepEqual(r.problems, []);
        assert.deepEqual(r.changes[0].offered, old);
        assert.equal(r.changes[0].revisionFile, "revision.json");
        assert.deepEqual(w.project("PSU rev B").events, p.events);
        assert.deepEqual(approvedSuites(w), ["PSU rev B"]);
        const conflict = world();
        conflict.load([manualCollection("unrelated", { id: "s1", name: "PSU rev B", draft: draft("other") })]);
        const rejected = conflict.load(structuredClone(inputs));
        assert.equal(rejected.problems.length, 2);
        assert.ok(rejected.problems.some((x) => x.file === "PSU rev B.json" && x.message.includes("matching backup")));
        assert.deepEqual(approvedSuites(conflict), []);
    }
});
for (const suiteId of ["s1", "psu"]) test("a named revision paired with a stored backup is independent of manifest order for suite ID " + suiteId, () => {
    const first = draft("psu");
    const p = M.project("psu");
    M.apply(p, { type: "import", data: first });
    M.apply(p, { type: "import", data: draft("psu", (d) => d.tests[0].configuration = "Current") });
    review(p);
    const newer = draft("psu", (d) => d.tests[0].configuration = "New");
    const suite = { id: suiteId, name: "PSU rev B" }, empty = { id: "s2", name: "PSU" };
    for (const stored of [false, true, "renamed"]) for (const reverse of [false, true])
        for (const [a, b] of [["a", "z"], ["z", "a"]]) for (const revised of [first, newer])
            for (const suites of [[], [empty], [{ ...empty, id: "old" }], [suite], [suite, empty],
                [{ ...suite, id: "fresh" }, { ...empty, id: "old" }]]) {
                const continued = structuredClone(p);
                M.apply(continued, { type: "evidence", kind: "Finding", id: 1, actor: "Mel", text: "Follow up" });
                const rack = manualCollection("rack", { ...suite, project: M.record(continued) }, empty);
                rack.data.id = a;
                const data = { ...world().file(), id: b, suites, drafts: { "PSU rev B.json": revised } };
                const entry = { file: "next.json", ...files.open(Buffer.from(JSON.stringify(data))) };
                const w = world();
                const local = stored === "renamed" ? { id: "local", name: "Power Supply" } : suite;
                if (stored) w.load([manualCollection("stored", { ...local, project: M.record(p) }, empty)]);
                const r = w.load(structuredClone(reverse ? [entry, rack] : [rack, entry]));
                assert.deepEqual(r.problems, []);
                assert.deepEqual(r.without, ["PSU"]);
                assert.equal(r.changes.length, 1);
                assert.equal(r.changes[0].revisionFile, "next.json");
                assert.deepEqual(r.changes[0].offered, revised === first ? first : undefined);
                assert.equal(r.changes[0].reopened, revised === first ? 0 : 1);
                const approvals = revised === first ? [local.name] : [];
                assert.deepEqual(approvedSuites(w), approvals);
                const restored = world();
                assert.deepEqual(restored.load([file(w.file(), "again.json", "collection")]).problems, []);
                assert.deepEqual(approvedSuites(restored), approvals);
                const history = restored.project(local.name).events;
                assert.deepEqual(history.slice(0, continued.events.length), continued.events);
                assert.equal(history.length, continued.events.length + Number(revised === newer));
                assert.equal(restored.project(local.name).tests[0].config, revised === newer ? "New" : "Current");
            }
});
test("invalid loose backups report the validation error before any filename clash", () => {
    const supply = { id: "s1", name: "Power Supply" }, meter = { id: "s2", name: "DMM" };
    const key = "Power Supply.review.json";
    for (const suites of [[supply], [supply, meter], []])
        for (const [bad, reason] of [[{ level: 99 }, /needs version 99/], [{ events: {} }, /Invalid or oversized/]]) {
            const backup = { ...M.record(signedManual("DMM")), ...bad };
            const data = { ...world().file(), suites, entries: { [key]: backup } };
            const input = { file: "batch.json", ...files.open(Buffer.from(JSON.stringify(data))) };
            const w = world();
            w.load([manualCollection("names", supply, meter)]);
            const r = w.load([input, file(draft("good"))]);
            assert.equal(r.problems.length, 1);
            assert.equal(r.problems[0].file, key);
            assert.match(r.problems[0].message, reason);
            assert.deepEqual(actions(r), ["good new"]);
            assert.deepEqual(r.without, ["Power Supply", "DMM"]);
        }
});
test("the backup report only credits reviewers whose approvals survived a paired draft", () => {
    const p = M.project("psu");
    M.apply(p, { type: "import", data: draft("psu") });
    review(p);
    const rack = manualCollection("rack", { ...packedManual("s1", p), name: "Power Supply" });
    for (const changed of [true, false]) {
        const revision = draft("psu");
        if (changed) revision.tests[0].configuration = "Changed";
        const data = { ...world().file(), drafts: { "Power Supply.json": revision } };
        const input = { file: "next.json", ...files.open(Buffer.from(JSON.stringify(data))) };
        const w = world();
        const r = w.load([structuredClone(rack), input]);
        assert.deepEqual(r.problems, []);
        assert.equal(r.changes[0].reviewed, changed ? 0 : 1);
        assert.deepEqual(r.changes[0].reviewers, changed ? [] : ["Mel"]);
        assert.deepEqual(approvedSuites(w), changed ? [] : ["Power Supply"]);
    }
});
test("a loose draft whose file name and contents fit different suites goes to neither", () => {
    const build = (label, id, suites) => {
        const data = { ...world().file(), suites, drafts: { [label]: draft(id) } };
        return { file: "rack.json", kind: "collection", ...files.open(Buffer.from(JSON.stringify(data))) };
    };
    const listed = [{ id: "s1", name: "Power Supply" }, { id: "s2", name: "signals" }];
    const filled = (r) => r.next.suites.filter((s) => s.project).map((s) => s.name);
    for (const label of ["signals.json", "Signals.json"]) {
        const w = world();
        const r = w.load([build(label, "power-supply", listed)]);
        assert.match(r.problems[0].message, /file name fits “signals” but its contents fit “Power Supply”/);
        assert.equal(r.problems[0].file, label);
        assert.ok(!C.bare(build(label, "power-supply", listed)));
        assert.deepEqual(filled(r), []);
        assert.deepEqual(r.next.suites.map((s) => s.name), ["Power Supply", "signals"]);
    }
    assert.deepEqual(filled(world().load([build("power supply.json", "power-supply", listed)])), ["Power Supply"]);
    assert.deepEqual(filled(world().load([build("anything.json", "power-supply", listed)])), ["Power Supply"]);
    // The file gives this suite the project ID itself, so the name of the draft adds nothing.
    const own = [{ id: "power-supply", name: "Rack" }, { id: "s2", name: "signals" }];
    assert.deepEqual(filled(world().load([build("signals.json", "power-supply", own)])), ["Rack"]);
});
for (const kind of ["draft", "backup"]) for (const reverse of [false, true])
for (const populated of [false, true])
test("a suite whose ID another suite's draft already took gets an ID of its own · " +
    kind + " reversed " + reverse + " populated " + populated, () => {
    const other = populated ? draft("k2") : null;
    const stored = C.create("Audit", "", "", "audit");
    stored.suites.push({ id: "A", name: "PSU", key: null, project: null });
    const w = world(stored);
    w.load([file(draft("k1"))], 0);
    review(w.project("PSU"));
    const original = w.file().suites[0], packed = kind === "draft" ? { draft: draft("k1") } : { project: original.project };
    // Another auditor loaded the same draft into the suite that comes first here.
    const shared = {
        ...w.file(),
        suites: [
            { id: "Z", name: "Supply", ...packed },
            { id: "A", name: "PSU", ...(other ? { draft: other } : {}) },
        ],
    };
    if (reverse) shared.suites.reverse();
    for (let again = 0; again < 2; again++) {
        const r = w.load([file(structuredClone(shared), "shared.json", "collection")]);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(
            w.col.suites.map((s) => [s.name, s.key]),
            [
                ["PSU", "k1"],
                ["PSU", other && "k2"],
            ],
        );
        assert.deepEqual(w.file().suites[0], original);
        assert.deepEqual(r.without, other ? [] : ["PSU"]);
        // The file of this collection opens again.
        const saved = w.file();
        const restored = world(C.read(saved));
        assert.deepEqual(restored.load([file(saved, "saved.json", "collection")]).problems, []);
        assert.deepEqual(restored.file().suites, saved.suites);
    }
});
for (const kind of ["loose", "backup", "version", "draft"])
test("cross-listed project IDs protect an independent signed name · " + kind, () => {
    for (const reverse of [false, true]) {
        const w = world();
        w.load([file(draft("psu"))]);
        review(w.project("psu"));
        w.col.suites[0].name = "PSU.A";
        if (kind !== "loose") w.load([file(draft("rail"))]);
        const saved = w.file(), name = "PSU-A";
        const edited = new Date(Date.parse(saved.edited) + 1000).toISOString();
        const revised = structuredClone(w.project("PSU.A"));
        M.apply(revised, { type: "reopen", id: 1 });
        const both = M.project("Replacement");
        for (const project of ["rail", "psu"]) M.apply(both, { type: "import", data: draft(project) });
        const load = (valid) => {
            const suites = [{ id: "ext-1", name }];
            const entries = [];
            if (kind === "loose") entries.push(M.record(valid ? revised : both));
            else if (valid) suites.push({ id: "ext-2", name: "Replacement", project: M.record(revised) });
            else suites.push({ id: saved.suites[1].id, name: "rail", ...(kind === "draft" ? { draft: draft("psu") } :
                { project: { ...M.record(both), ...(kind === "version" && { level: 99 }) } }) });
            if (reverse) suites.reverse();
            const data = { ...saved, edited, suites, entries };
            return w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        };
        const refused = load(false);
        assert.equal(refused.problems.length, 1);
        assert.match(refused.problems[0].message, kind === "version" ? /version 99/ : /project ID/);
        assert.deepEqual(approvedSuites(w), ["PSU.A"]);
        assert.deepEqual(refused.without, []);
        assert.deepEqual(w.file().suites, saved.suites);
        assert.deepEqual(w.col.suites[0].pendingName, { name, edited });
        const retry = load(true);
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(retry.without, []);
        assert.deepEqual(actions(retry), [name + " updated"]);
        assert.deepEqual(w.project(name).events, revised.events);
        assert.deepEqual(approvedSuites(w), []);
        assert.deepEqual(w.file().suites.slice(1), saved.suites.slice(1));
    }
});
for (const damaged of [false, true])
test("a secondary draft ID protects a signed name and a corrected retry · damaged " + damaged, () => {
    for (const reverse of [false, true]) for (const independent of [true, false]) {
        const w = world();
        w.load([file(draft("psu"))]);
        review(w.project("psu"));
        const [local] = w.col.suites;
        local.name = "PSU.A";
        const saved = w.file(), edited = new Date(Date.parse(saved.edited) + 1000).toISOString();
        const revised = structuredClone(w.project(local.name));
        M.apply(revised, { type: "reopen", id: 1 });
        const both = M.project("Replacement");
        for (const project of ["rail", "psu"]) M.apply(both, { type: "import", data: draft(project) });
        const name = "PSU-A";
        const load = (project) => {
            const suites = [{ id: independent ? "ext-1" : local.id, name }, { id: "ext-2", name: "Replacement", project }];
            if (reverse) suites.reverse();
            const data = { ...saved, edited, suites };
            return w.load([{ file: "rack.json", ...files.open(Buffer.from(JSON.stringify(data))) }]);
        };
        for (let i = 0; i < 2; i++) {
            const refused = load({ ...M.record(both), ...(damaged && { level: 99 }) });
            assert.equal(refused.problems.length, 1);
            assert.match(refused.problems[0].message, damaged ? /version 99/ : /already uses the project ID psu/);
            assert.deepEqual(approvedSuites(w), [local.name]);
            assert.deepEqual(refused.without, []);
            assert.deepEqual(w.file().suites, saved.suites);
            assert.deepEqual(w.col.suites[0].pendingName, { name, edited });
            const restored = world();
            assert.deepEqual(restored.load([file(w.file(), "saved.json", "collection")]).problems, []);
            assert.deepEqual(approvedSuites(restored), [local.name]);
        }
        const retry = load(M.record(revised));
        assert.deepEqual(retry.problems, []);
        assert.deepEqual(actions(retry), [name + " updated"]);
        assert.deepEqual(w.project(name).events, revised.events);
        assert.deepEqual(approvedSuites(w), []);
        const restored = world();
        assert.deepEqual(restored.load([file(w.file(), "saved.json", "collection")]).problems, []);
        assert.deepEqual(restored.file().suites, w.file().suites);
        assert.deepEqual(approvedSuites(restored), []);
    }
});
for (const collision of [false, true])
test("a refused backup cannot displace its owner's empty listing · secondary collision " + collision, () => {
    for (const reverse of [false, true]) {
        const w = world();
        w.load([file(draft("psu"))]);
        review(w.project("psu"));
        if (collision) w.load([file(draft("meter"))]);
        const saved = w.file(), [{ id, name }] = saved.suites;
        const other = collision ? structuredClone(w.project(name)) : forkManual(w.project(name));
        if (collision) M.apply(other, { type: "import", data: draft("meter") });
        const suites = [{ id, name }, { id: "other", name: "Supply", project: M.record(other) }];
        if (reverse) suites.reverse();
        for (let i = 0; i < 2; i++) {
            const r = w.load([file(structuredClone({ ...saved, suites }), "shared.json", "collection")]);
            assert.equal(r.problems.length, 1);
            assert.match(r.problems[0].message, collision ? /already uses the project ID meter/ : /contain review work/);
            assert.deepEqual(r.without, []);
            assert.deepEqual(w.file(), saved);
            assert.deepEqual(approvedSuites(w), [name]);
            const restored = world(C.read(saved));
            assert.deepEqual(restored.load([file(w.file(), "saved.json", "collection")]).problems, []);
            assert.deepEqual(restored.file(), saved);
            assert.deepEqual(approvedSuites(restored), [name]);
        }
    }
});
test("a refused backup leaves a similarly named signed neighbor alone", () => {
    for (const reverse of [false, true]) {
        const w = world();
        w.load([file(draft("psu")), file(draft("meter"), "meter.json")]);
        for (const s of w.col.suites) review(w.project(s.name));
        w.col.suites[1].name = "PSU";
        const saved = w.file(), [{ id, name }] = saved.suites;
        const edited = new Date(Date.parse(saved.edited) + 1000).toISOString();
        const suites = [{ id, name }, { id: "other", name: "Supply", project: M.record(forkManual(w.project(name))) }];
        if (reverse) suites.reverse();
        const r = w.load([file({ ...saved, edited, suites }, "shared.json", "collection")]);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, /contain review work/);
        assert.deepEqual(r.without, []);
        assert.deepEqual(w.file().suites.map((s) => s.name), ["psu", "PSU"]);
        assert.deepEqual(w.file().suites, saved.suites);
    }
});
test("a damaged packed record cannot reserve an occupied ID in either order", () => {
    for (const reverse of [false, true]) for (const backup of [false, true]) {
        const w = world();
        w.load([file(draft("psu"))]);
        review(w.project("psu"));
        const saved = w.file(), [{ id, name, project }] = saved.suites;
        const bad = backup ? { project: { ...project, level: 99 } } : { draft: { ...draft("psu"), tests: null } };
        const suites = [{ id, name }, { id: "other", name: "Supply", ...bad }];
        if (reverse) suites.reverse();
        const r = w.load([file({ ...saved, suites }, "shared.json", "collection")]);
        assert.equal(r.problems.length, 1);
        assert.match(r.problems[0].message, backup ? /version 99/ : /tests/i);
        assert.deepEqual(r.without, []);
        assert.deepEqual(w.file(), saved);
        assert.deepEqual(approvedSuites(w), [name]);
    }
});
test("the order of the files never decides which similarly named suite one gets", () => {
    const made = world();
    made.load([file(draft("alpha"))]);
    review(made.project("alpha"));
    const backup = file(M.record(made.project("alpha")), "Rail_A.project.json", "backup");
    const exact = file(draft("Rail_A"), "other.json");
    for (const first of [file(draft("alpha"), "Rail_A.json"), backup])
        for (const chosen of [[first, exact], [exact, first]]) {
            const w = world(C.expect(C.create("Audit"), ["Rail_A", "Other"]));
            w.col.suites[1].name = "Rail-A";
            const { problems } = w.load(structuredClone(chosen));
            assert.equal(problems.length, 1);
            assert.match(problems[0].message, /“Rail_A” (is the suite of another file|already holds something else), and “Rail-A” only has a similar name/);
            assert.deepEqual(w.col.suites.map((s) => [s.name, s.key]), [["Rail_A", "Rail_A"], ["Rail-A", null]]);
        }
});
test("a similar name never decides between two files, whatever their order", () => {
    const made = (name, id) => {
        const p = M.project(name);
        if (id) M.apply(p, { type: "import", data: draft(id) });
        return M.record(p);
    };
    const listed = (names, ...inputs) => {
        const w = world(C.expect(C.create("Audit"), names));
        const { problems } = w.load(structuredClone(inputs));
        return { suites: w.col.suites.map((s) => [s.name, s.key ?? (s.project ? "by hand" : null)]).sort(), problems: problems.map((p) => p.file) };
    };
    const both = (names, one, two, suites) => {
        for (const inputs of [[one, two], [two, one]]) assert.deepEqual(listed(names, ...inputs), { suites, problems: [] });
    };
    const drafts = [file(draft("rail-a"), "one.json"), file(draft("rail_a"), "two.json")];
    both(["Rail A"], ...drafts, [["Rail A", null], ["rail-a", "rail-a"], ["rail_a", "rail_a"]]);
    // One of them alone takes the suite.
    assert.deepEqual(listed(["Rail A"], drafts[0]).suites, [["Rail A", "rail-a"]]);
    for (const id of [["x", "y"], []])
        both(["Rail A"], file(made("Rail-A", id[0]), "one.json", "backup"), file(made("Rail_A", id[1]), "two.json", "backup"),
            [["Rail A", null], ["Rail-A", id[0] ?? "by hand"], ["Rail_A", id[1] ?? "by hand"]]);
    // The file name counts like the contents when those fit no suite.
    both(["Rail A"], file(draft("beta"), "Rail-A.json"), drafts[1], [["Rail A", null], ["beta", "beta"], ["rail_a", "rail_a"]]);
    // An exact file name counts more than a similar one, and less than the exact name inside.
    const [alpha, beta] = [file(draft("alpha"), "Rail-A.json"), file(draft("beta"), "Rail_A.json")];
    both(["Rail_A"], alpha, beta, [["Rail_A", "beta"], ["alpha", "alpha"]]);
    both(["Rail_A"], alpha, file(draft("Rail_A"), "x.json"), [["Rail_A", "Rail_A"], ["alpha", "alpha"]]);
    for (const inputs of [[alpha, beta], [beta, alpha]]) {
        const w = world(C.expect(C.create("Audit"), ["Rail_A", "Other"]));
        w.col.suites[1].name = "Rail.A";
        assert.deepEqual(w.load(structuredClone(inputs)).problems, []);
        assert.deepEqual(w.col.suites.map((s) => [s.name, s.key]), [["Rail_A", "beta"], ["Rail.A", "alpha"]]);
    }
    // A file that belongs elsewhere or cannot be loaded keeps no suite from the others.
    const invalid = file(draft("Rail_A", (d) => (d.tests = [])), "bad.json");
    const broken = file({ ...made("Rail_A", "x"), events: [{}] }, "bad.json", "backup");
    const unread = file({ ...world().file(), edited: 1, suites: [{ id: "a", name: "Rail_A", draft: draft("x") }] }, "bad.json", "collection");
    const packed = file({ ...world().file(), suites: [{ id: "a", name: "Rail_A", draft: invalid.data }] }, "c.json", "collection");
    const last = file(draft("rail-a-v2"), "Rail_A.json");
    for (const bad of [invalid, broken, unread])
        for (const inputs of [[bad, last], [last, bad]]) {
            const w = world(C.expect(C.create("Audit"), ["Rail_A", "Other"]));
            w.col.suites[1].name = "Rail-A";
            assert.deepEqual(w.load(structuredClone(inputs)).problems.map((p) => p.file), ["bad.json"]);
            assert.deepEqual(w.col.suites.map((s) => [s.name, s.key]), [["Rail_A", "rail-a-v2"], ["Rail-A", null]]);
        }
    assert.deepEqual(listed(["Rail_A"], packed, last), { suites: [["Rail_A", "rail-a-v2"]], problems: ["Rail_A"] });
    for (const inputs of [["Rail_A", last], [last, "Rail_A"]]) {
        const w = world(C.expect(C.create("Audit"), ["Supply", "Rail_A", "Other"]));
        w.load([file(draft("Rail_A"))], 0);
        w.col.suites[2].name = "Rail-A";
        const own = inputs.map((x) => (x === last ? x : file(draft("Rail_A"), "supply.json")));
        assert.deepEqual(w.load(structuredClone(own)).problems, []);
        assert.deepEqual(w.col.suites.map((s) => [s.name, s.key]), [["Supply", "Rail_A"], ["Rail_A", "rail-a-v2"], ["Rail-A", null]]);
    }
    // The one with exactly this name inside gets it, also from another collection file.
    const collection = (name, ...names) => {
        const w = world();
        w.load(names.map((n) => file(draft(n.replace(/\W/g, "") + name))));
        w.col.suites.forEach((s, i) => (s.name = names[i]));
        return file({ ...w.file(), id: name, name }, name + ".json", "collection");
    };
    const exact = file(made("Rail A", "x"), "one.json", "backup");
    both(["Rail A"], collection("c", "Rail-A"), exact, [["Rail A", "x"], ["Rail-A", "RailAc"]]);
    both(["Rail A"], collection("c", "Rail-A"), collection("d", "Rail A"), [["Rail A", "RailAd"], ["Rail-A", "RailAc"]]);
    both(["Rail A"], collection("c", "Rail-A"), collection("d", "Rail_A"), [["Rail A", null], ["Rail-A", "RailAc"], ["Rail_A", "Rail_Ad"]]);
    both(["Rail A"], collection("c", "Rail-A"), drafts[1], [["Rail A", null], ["Rail-A", "RailAc"], ["rail_a", "rail_a"]]);
    // The suites in one file follow the same rule.
    for (const names of [["Rail-A", "Rail_A"], ["Rail_A", "Rail-A"]])
        assert.deepEqual(listed(["Rail A"], collection("c", ...names)).suites.map((s) => s[0]), ["Rail A", "Rail-A", "Rail_A"]);
    // A file whose project ID settles its suite leaves the others alone.
    const w = world(C.expect(C.create("Audit"), ["Other", "Rail A"]));
    w.load([file(draft("rail_a"))], 0);
    w.load(structuredClone(drafts));
    assert.deepEqual(w.col.suites.map((s) => [s.name, s.key]), [["Other", "rail_a"], ["Rail A", "rail-a"]]);
    // A suite from the collection file is not free for a loose file with a similar name.
    both([], collection("c", "Rail A"), drafts[1], [["Rail A", "RailAc"], ["rail_a", "rail_a"]]);
});
test("an unrelated draft cannot break a tie between two blank templates", () => {
    for (const reverse of [false, true]) {
        const w = world(C.expect(C.create("Audit"), ["Rail A"]));
        const batch = ["Rail-A", "Rail_A"].map((name) => manualBackup(M.project(name)));
        batch.push(file(draft("unrelated")));
        const r = w.load(reverse ? batch.reverse() : batch);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(r.without, ["Rail A"]);
        for (const name of ["Rail-A", "Rail_A"]) assert.equal(w.project(name).name, name);
    }
});
test("any mix of files gives the same collection in every order", () => {
    let seed = 7;
    const below = (n) => ((seed = (seed * 1103515245 + 12345) & 0x7fffffff) >> 8) % n;
    const names = ["Rail-A", "Rail_A", "Rail.A", "RailA", "Other"];
    const pick = () => names[below(names.length)];
    const at = new Date(0).toISOString();
    const made = (name, id) => {
        const p = M.project(name);
        if (id) M.apply(p, { type: "import", data: draft(id, (d) => (d.tests = d.tests.slice(0, 1))) }, at);
        return M.record(p);
    };
    const orders = (list) =>
        list.length < 2 ? [list] : list.flatMap((x, i) => orders(list.toSpliced(i, 1)).map((rest) => [x, ...rest]));
    const who = (p) => p?.events[0]?.cmd.data.project ?? (p && "by hand " + p.name);
    for (let round = 0; round < 250; round++) {
        const col = C.create("Audit"),
            stored = new Map();
        for (const [i, name] of [...new Set([pick(), pick(), pick()])].entries()) {
            const s = { id: "s" + i, name, key: null, project: null };
            col.suites.push(s);
            if (below(3)) continue;
            s.key = below(3) ? "stored-" + i : null;
            s.project = s.id;
            stored.set(s.id, M.replay(made(name, s.key)));
        }
        const inputs = Array.from({ length: 2 + below(2) }, (_, i) => {
            const label = (below(2) ? pick() : "file" + i) + ".json",
                id = below(2) ? pick() + i : "key" + i;
            if (below(3)) return below(2) ? file(draft(id), label) : file(made(pick(), below(4) && id), label, "backup");
            const suites = [...new Set([pick(), pick()])].map((name, n) => {
                const s = { id: "c" + i + n, name };
                if (round % 3 === 1 && !n) return s;
                const data = draft("packed" + i + n);
                if (round % 3 === 2 && !n) data.tests = [];
                return { ...s, draft: data };
            });
            return file({ ...C.record(C.create("c" + i, "", "", "c" + i, at), new Map()), suites }, label, "collection");
        });
        // Two files for the same project are reported, and the first one counts.
        const own = inputs.map((x) => (x.kind === "backup" ? who(x.data) : ""));
        if (own.some((x, i) => x && own.indexOf(x) !== i)) continue;
        const results = orders(inputs).map((chosen) => {
            const r = C.plan(col, stored, structuredClone(chosen));
            const now = r.next.suites.map((s, i) => [
                s.id.startsWith("s") ? s.id : "new",
                s.name,
                who(r.changes.find((c) => c.suite === i)?.project) ?? null,
            ]);
            return JSON.stringify([now.map(String).sort(), r.problems.map((p) => p.file).sort()]);
        });
        assert.deepEqual([...new Set(results)].length, 1, JSON.stringify([col.suites.map((s) => s.name), inputs.map((x) => x.file)]));
    }
});
test("a failed import cannot claim a similar name before a valid draft", () => {
    const good = { id: "ok", name: "Rail_A", draft: draft("y") };
    for (const bad of [
        { draft: draft("x", (d) => (d.tests = [])) },
        { project: { ...M.record(M.project("Broken")), events: [{}] } },
        { unread: ["other"] },
        {},
    ]) {
        const other = { id: "bad", name: "Rail-A", ...bad };
        for (const suites of [[other, good], [good, other]]) {
            const w = world(C.expect(C.create("Audit"), ["Rail A"]));
            const id = w.col.suites[0].id;
            const r = w.load([file({ ...world().file(), suites }, "both.json", "collection")]);
            assert.deepEqual(r.problems.map((x) => x.file), Object.keys(bad).length ? ["Rail-A"] : []);
            assert.deepEqual(w.col.suites.map((s) => [s.id, s.name, s.key]), [[id, "Rail A", "y"], ["bad", "Rail-A", null]]);
        }
    }
    const wrong = file(draft("Rail_A"), "Signals.json"), right = file(draft("rail-a"), "other.json");
    for (const pair of [[wrong, right], [right, wrong]]) {
        const w = world(C.expect(C.create("Audit"), ["Rail A", "Signals"]));
        const ids = w.col.suites.map((s) => s.id);
        const r = w.load(pair);
        assert.deepEqual(r.problems.map((x) => x.file), ["Signals.json"]);
        assert.deepEqual(w.col.suites.map((s) => s.id), ids);
        assert.deepEqual(w.col.suites.map((s) => s.key), ["rail-a", null]);
    }
});
test("an invalid packed draft leaves its new suite available for an exact match", () => {
    const broken = { id: "a", name: "Rail_A", draft: draft("bad", (d) => (d.tests = [])) };
    const packed = file({ ...world().file(), suites: [broken] }, "c.json", "collection");
    for (const backup of [true, false]) {
        const input = (id) => {
            if (!backup) return file(draft(id), id + ".json");
            const p = M.project(id);
            M.apply(p, { type: "import", data: draft(id) });
            review(p);
            return file(M.record(p), id + ".project.json", "backup");
        };
        for (const id of ["Rail_A", "Rail.A"]) {
            const a = input("rail-a"), b = input(id);
            for (const pair of [[a, b], [b, a]])
                for (let i = 0; i <= 2; i++) {
                    const w = world();
                    const r = w.load(pair.toSpliced(i, 0, packed));
                    assert.deepEqual(r.problems.map((x) => x.file), ["Rail_A"]);
                    assert.equal(w.col.suites.find((s) => s.id === "a").key, id === "Rail_A" ? id : null);
                    if (backup && id === "Rail_A") assert.equal(r.changes.find((c) => c.name === id).confirmMatch, id);
                    assert.deepEqual(w.col.suites.filter((s) => s.project).map((s) => [s.name, s.key]).sort(), [[id, id], ["rail-a", "rail-a"]]);
                    if (backup) assert.ok(w.project(id).tests[0].review);
                }
        }
    }
});
test("a list without drafts and a collection of drafts have the same matches in either order", () => {
    const pack = (id, suites) => file({ ...world().file(), id, suites }, id + ".json", "collection");
    const names = pack("names", [{ id: "a", name: "Rail_A" }]);
    const drafts = pack("drafts", [{ id: "b", name: "Rail-A", draft: draft("x") }, { id: "c", name: "Rail_A", draft: draft("y") }]);
    for (const chosen of [[names, drafts], [drafts, names]]) {
        const w = world(C.expect(C.create("Audit"), ["Rail.A"]));
        assert.deepEqual(w.load(chosen).problems, []);
        assert.deepEqual(w.col.suites.map((s) => [s.name, s.key]).sort(), [["Rail-A", "x"], ["Rail.A", null], ["Rail_A", "y"]]);
    }
});
test("files that conflict with a stored project ID or a file name do not compete for empty suites", () => {
    const own = M.project("Beta");
    for (const id of ["k1", "k0"]) M.apply(own, { type: "import", data: draft(id) });
    const right = file(draft("beta-v2"), "Beta.json");
    for (const rejected of [file(M.record(own), "other.json", "backup"), file(draft("Beta"), "Alpha.json")])
        for (const pair of [[right, rejected], [rejected, right]]) {
            const w = world(C.expect(C.create("Audit"), ["Alpha", "Beta", "Other"]));
            w.col.suites[2].name = "Beta-";
            w.load([file(draft("k0"))], 0);
            const r = w.load(pair);
            assert.deepEqual(r.problems.map((x) => x.file), [rejected.file]);
            assert.deepEqual(w.col.suites.map((s) => s.key), ["k0", "beta-v2", null]);
        }
});
test("a newly imported suite does not turn a matching loose file into a conflict", () => {
    const packed = file({ ...world().file(), suites: [{ id: "b", name: "Rail-A", draft: draft("k1") }] }, "c.json", "collection");
    const loose = file(draft("Rail_A"), "Rail-A.json");
    for (const pair of [[packed, loose], [loose, packed]]) {
        const w = world(C.expect(C.create("Audit"), ["Rail_A"]));
        const r = w.load(pair);
        assert.deepEqual(r.problems, []);
        assert.deepEqual(w.col.suites.map((s) => [s.name, s.key]), [["Rail_A", "Rail_A"], ["Rail-A", "k1"]]);
    }
});
test("workbook identifies the written step in the reviewed source and note citations", () => {
    const project = M.project("Manual");
    const data = draft("load");
    const guide = data.sources.find((s) => s.id === "sop");
    guide.role = "legacy";
    data.sources = [guide, ...data.sources.filter((s) => s !== guide)];
    M.apply(project, { type: "import", data });
    const sheets = C.sheets(C.create("Rack"), [{ name: "Load", project }]);
    const rows = (name) => sheets.find((s) => s.name === name).rows;
    assert.equal(rows("Tests")[1][14], "spec/fixture.txt · Load conditions L1–3");
    assert.match(JSON.stringify(rows("Agent notes")), /spec\/fixture.txt · Load conditions L3–3/);
    assert.match(JSON.stringify(rows("Questions")), /spec\/fixture.txt · Load conditions @ C L2–3/);
});
test("procedure citations in the workbook distinguish revisions sharing a step and line", () => {
    const data = draft("load");
    data.sources.push({ ...data.sources.find((s) => s.id === "sop"), id: "sopD", revision: "D" });
    const test = data.tests[0];
    test.excerpts.push({ ...test.excerpts.find((e) => e.id === "guide"), id: "guideD", source: "sopD" });
    test.notes[0].citations = ["guide", "guideD"].map((excerpt) => ({ excerpt, from: 3, to: 3 }));
    const project = M.project("Bench");
    M.apply(project, { type: "import", data });
    const sheets = C.sheets(C.create("Rack"), [{ name: "Load", project }]);
    assert.deepEqual(sheets.find((s) => s.name === "Agent notes").rows[1].at(-2).split("\n"),
        ["C", "D"].map((revision) => "Fixture guide · Rev " + revision + " · spec/fixture.txt · Load conditions L3–3"));
});
