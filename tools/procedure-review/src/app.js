let project,
    opener = "",
    projectId,
    version,
    reviewer = "",
    reviewerFor,
    view,
    peek = "",
    keepPrimary = false,
    folds = new Map(),
    noteIndex = 0,
    expanded = false,
    jump = null;
let themeChoice = ["light", "dark"].find((name) => name === store.recall("theme"));
let dirty = false,
    busy = false,
    offline = false,
    onForm = null,
    toastTimer;
const fresh = () => ({ id: 0, search: "", filter: "", closed: [], scroll: 0 });
function toast(message) {
    const el = document.querySelector("#toast");
    clearTimeout(toastTimer);
    el.textContent = message;
    el.hidden = false;
    toastTimer = setTimeout(() => (el.hidden = true), 3200);
}
// `passing` notices go away once something works again. Others describe this tab.
let notices = 0;
function notice(message, passing = false) {
    notices++;
    const el = document.querySelector("#notice");
    // One failed action must not hide that nothing here is being saved.
    if (passing && !el.hidden && !el.dataset.passing) return toast(message);
    el.textContent = message;
    el.dataset.passing = passing ? "1" : "";
    el.hidden = false;
}
const passingNotice = () => {
    const el = document.querySelector("#notice");
    return !el.hidden && el.dataset.passing ? el : null;
};
function remember() {
    if (!offline) store.remember(projectId, view);
}
// The page alone. An open dialog and the focus in it stay as they are.
function draw() {
    if (view.id) reader();
    else checklist();
    document.title = (view.id ? selected().name : suiteName()) + " · Procedure Review";
}
function render() {
    if (dialog.open) dialog.close();
    draw();
    remember();
    window.scrollTo(0, view.id ? 0 : view.scroll);
    const heading = main.querySelector("h1");
    heading.tabIndex = -1;
    heading.focus({ preventScroll: true });
}
// Open on what needs a person: a blocking question, then a requested clarification.
const firstNote = (t) =>
    pending(t).find((q) => Number.isInteger(q.index))?.index ??
    Math.max(0, t.notes.indexOf(M.unanswered(t)[0]));
function navigate(id = 0) {
    if (id && !view.id) view.scroll = window.scrollY;
    view.id = id;
    // Another tab can adopt a backup that numbers the same draft
    // tests differently. Keep the draft identity with the local cursor.
    view.testKey = id ? selected().key : undefined;
    peek = "";
    keepPrimary = false;
    folds.clear();
    noteIndex = id ? firstNote(selected()) : 0;
    expanded = false;
    jump = null;
    render();
}
const exampleName = "Fixture acceptance · Example";
function demo() {
    const p = M.project(exampleName);
    M.apply(p, { type: "import", data: example });
    M.apply(p, { type: "add", group: "Station setup", names: ["Initialize switch matrix"] });
    M.apply(p, {
        type: "add",
        group: "Power rails",
        names: ["Check logic supply", "Check standby current", "Measure cross-rail leakage"],
    });
    const ref = (file, revision, text) => ({ file, revision, from: 1, text });
    function pair(id, config, legacy, target) {
        const t = M.get(p, id);
        M.apply(p, {
            type: "edit",
            id,
            name: t.name,
            group: t.group,
            config,
            intent: "",
            depends: id === 3 ? [] : [3],
            legacy: ref("station.py", "Legacy r4", legacy),
            target: ref("Fixture.cs", "Port r2", target),
        });
    }
    pair(
        3,
        "J4 → DMM · reset on exit",
        'open_all()\nselect("J4", "DMM")\non_exit(open_all)',
        "OnCleanup(Matrix.OpenAll);\nMatrix.OpenAll();\nMatrix.Connect(J4, Dmm);",
    );
    pair(
        4,
        "3.2–3.4 V inclusive",
        'v = read_volts("J4")\nrequire(3.2 <= v <= 3.4)',
        "var v = Dmm.ReadVolts(J4);\nRequire(v >= 3.2 && v <= 3.4);",
    );
    pair(
        5,
        "5 mA maximum · 200 ms settling",
        'wait_ms(200)\ni = read_mA("J4")\nrecord("idle", i, "mA")\nrequire(i <= 5)',
        'WaitMs(200);\nvar i = ReadMilliamps(J4);\nPublish("idle", i, "mA");\nRequire(i <= 5);',
    );
    pair(
        6,
        "Worksheet B7 · 80 µA maximum",
        'uA = read_uA("J4")\nrequire(uA < 80)',
        "var mA = ReadMilliamps(J4);\nRequire(mA <= 0.08);",
    );
    for (const id of [3, 4]) M.apply(p, { type: "review", id, actor: "Example reviewer" });
    M.apply(p, {
        type: "flag",
        id: 6,
        owner: "Procedure owner",
        text: "Should exactly 80 µA pass? The two implementations disagree.",
    });
    return p;
}
function focusHeading() {
    const heading = main.querySelector("h1");
    heading.tabIndex = -1;
    heading.focus({ preventScroll: true });
    document.title = (project ? suiteName() : (audit?.data.name ?? "Start")) + " · Procedure Review";
}
function install(id, v, p, cursor) {
    if (!audit?.data.suites.some((s) => s.project === id)) leaveCollection();
    dirty = false;
    // Somebody else may be reviewing. Keep the name they gave while they stay in this collection.
    const team = audit && audit.data.id + " " + audit.data.auditor;
    if (!team || team !== reviewerFor) reviewer = audit?.data.auditor ?? "";
    reviewerFor = team;
    project = p;
    projectId = id;
    version = v;
    syncSuite();
    view = cursor || fresh();
    if (view.id && view.testKey) view.id = project.tests.find((t) => t.key === view.testKey)?.id ?? 0;
    else if (view.id && !project.tests.some((t) => t.id === view.id)) view.id = 0;
    if (!offline) store.remember("last", id);
    navigate(view.id);
}
async function newProject(p) {
    if (
        dirty &&
        !confirm(
            "This tab cannot autosave. Leave this project and discard changes? Export a backup first to keep them.",
        )
    )
        return false;
    const id = crypto.randomUUID();
    const data = M.record(p);
    if (C.projectSize(p) > M.maxBytes) throw Error("Backup too large to restore.");
    let v = 0;
    try {
        if (!offline) v = await store.put(id, 0, data);
    } catch (err) {
        if (project || audit) throw err;
        // Nothing else is open, so let the reviewer work and export instead.
        offline = true;
        notice("Local save failed. Export this project before leaving. " +
            "Reload when storage is available to see previously saved projects. " + err.message);
    }
    install(id, v, p);
    return true;
}
async function loadProject(id) {
    const saved = await store.read(id);
    if (!saved) throw Error("Project unavailable. Choose another project or restore a backup.");
    // Another tab may have moved it to another collection, or out of one, since this one listed it.
    const homes = (await store.collections()).filter((x) => x.data.suites.some((s) => s.project === id));
    // Stay in the open collection while it still lists the project, in case another one does too.
    const home = homes.find((x) => x.data.id === audit?.data.id) ?? homes[0];
    if (home) {
        // Per-suite reviews can change without changing the collection
        // version. Open the suite and its progress from the same snapshot.
        const latest = await readCollection(home.data.id);
        if (!latest.projects.has(id)) throw Error("This suite moved. Reopen it from Projects.");
        if (audit?.data.id !== home.data.id) leaveCollection();
        audit = latest;
        store.remember("collection", home.data.id);
        return install(id, audit.versions.get(id), audit.projects.get(id), store.recall(id));
    }
    // A failed replay must leave the visible collection and its ID checks
    // intact. On success even a stale listing here must release the project.
    const next = M.replay(saved.data);
    leaveCollection();
    install(id, saved.version, next, store.recall(id));
}
async function welcome() {
    // No project is open here. Nothing is stored until the reviewer picks one.
    let saved = 0;
    if (!offline) {
        try {
            saved = await store.count();
        } catch {
            offline = true;
            notice("Could not read saved work. Export a backup before leaving. Reload when browser storage is available.");
        }
    }
    dirty = false;
    project = projectId = view = undefined;
    if (!offline) store.remember("last", null);
    if (dialog.open) dialog.close();
    leaveCollection();
    startPage(saved);
    focusHeading();
}
async function start() {
    try {
        await store.open();
    } catch {
        offline = true;
        notice("Browser storage unavailable. Export a backup before leaving this page.");
    }
    if (!offline) {
        const id = store.recall("last"),
            group = store.recall("collection");
        if (group) {
            try {
                if (!id) return await openCollection(group);
                audit = await readCollection(group);
            } catch (err) {
                notice("Could not reopen the last collection. " + err.message, true);
            }
        }
        if (id) {
            try {
                await loadProject(id);
                return;
            } catch (err) {
                notice("Could not reopen the last project. " + err.message, true);
            }
        }
    }
    await welcome();
}
async function commit(cmd, after = "stay") {
    // Work on a detached copy. Publish the new state only after the transaction commits.
    const next = structuredClone(project);
    const oldOrder = after === "advance" ? scope() : [];
    const changed = M.apply(next, cmd);
    const omitted = cmd.type === "import" ? C.absent(next, [cmd.data], cmd.data.project) : 0;
    const kept = omitted ? " · " + plural(omitted, "test") + " missing from this draft, kept here" : "";
    if (!changed) {
        // No write will check the version or destination. A draft may
        // match this tab while the saved project has moved on.
        if (!offline) {
            if (audit) await refreshListed(true);
            else {
                const [saved, lists] = await Promise.all([store.read(projectId), store.collections()]);
                if (saved?.version !== version || lists.some((x) => x.data.suites.some((s) => s.project === projectId)))
                    throw Error("Another tab changed or moved this project. Reopen it from Projects and try again.");
            }
        }
        dialog.close();
        toast("Already up to date. No decisions changed." + kept);
        return;
    }
    const data = M.record(next);
    if (data.events.length > 20000 || C.projectSize(next) > M.maxBytes)
        throw Error("Project limit reached. Export this work and continue in a new project.");
    const also = await claim(cmd);
    const records = [{ id: projectId, expected: version, data, alone: !audit }, ...also];
    const left =
        also.length
            ? room(audit.data, new Map(audit.projects).set(projectId, next), audit, records, "Nothing was changed.")
            : audit && decisionGuard(audit.data, projectId);
    if (!offline) {
        await store.save(records, left, checkLinked);
        version++;
        if (also.length) audit.version++;
    }
    project = next;
    dirty = offline;
    syncSuite();
    if (audit && count(project.tests) && !reviewable(project).length) {
        // The save succeeded. A failed progress refresh must never ask
        // the reviewer to submit that decision again.
        try {
            await refreshProgress();
        } catch {
            audit.progressUnavailable = true;
        }
    }
    if (cmd.actor) reviewer = cmd.actor;
    if (after === "list") {
        view = fresh();
        navigate();
    } else if (after === "advance") {
        const i = oldOrder.findIndex((t) => t.id === cmd.id);
        const following = oldOrder
            .slice(i + 1)
            .concat(oldOrder.slice(0, i))
            .map((t) => M.get(project, t.id));
        const row = following.find((t) => matches(t) && !t.review && !M.obstacle(project, t));
        // Start at the top, where a finished suite offers the next one.
        if (!row) view.scroll = 0;
        navigate(row?.id || 0);
    } else if (after === "note") {
        dialog.close();
        redrawReader(opener);
    } else navigate(view.id);
    toast((offline ? "Updated in memory · export before closing" : "Saved locally") + kept);
}
async function download(backup) {
    await upToDate();
    // The suite can have been renamed since the project was made.
    if (!backup) {
        const { name, filename } = exportLabels();
        return saveFile(filename + ".handoff.txt", M.handoff({ ...project, name }), "text/plain;charset=utf-8");
    }
    const named = { ...project, name: suiteName() };
    const packed = (p) => new Blob([JSON.stringify(M.record(p))]);
    // An automatically shortened label cannot identify a manual project.
    // Keep the full name in the backup unless the suite has been renamed.
    let file = packed(named.name === reviewFiles.suiteLabel(project.name) ? project : named);
    // A longer name must not make a backup that cannot be opened again.
    if (file.size > M.maxBytes) {
        file = packed(project);
        notice("The name “" + named.name + "” does not fit in this backup. It holds the name “" + project.name + "”.", true);
    }
    saveFile(named.name + ".project.json", file, "application/json");
}
function saveFile(name, content, type, close = true) {
    const link = document.createElement("a");
    link.href = URL.createObjectURL(new Blob([content], { type }));
    const [, base, ending] = name.match(/^(.*?)(\.\w+(?: \(\d+\))?\.\w+)$/s);
    link.download = reviewFiles.saved(base) + ending;
    link.click();
    setTimeout(() => URL.revokeObjectURL(link.href), 30000);
    if (close) dialog.close();
}
function focusControl(selector) {
    // An answered note loses its button. Stay in the notes instead of the page top. A
    // test written by hand has no notes, so its heading comes last.
    const heading = main.querySelector("h1");
    heading.tabIndex = -1;
    const control = main.querySelector(selector) ?? main.querySelector("#explain summary") ?? heading;
    // Redrawing closes the section with the decisions. A control inside it cannot take the focus.
    const section = control.closest("details");
    if (section && !control.matches("summary")) section.open = true;
    control.focus({ preventScroll: true });
    // Stacked panes can move the version picker beyond either edge of the screen.
    if (control.id === "compare") {
        const bounds = control.getBoundingClientRect();
        const top = Math.max(0, main.querySelector(".reader nav").getBoundingClientRect().bottom);
        if (bounds.top < top || bounds.bottom > innerHeight)
            control.scrollIntoView({ block: "center" });
    }
}
// The first line showing in each pane, so the same code can stay put after a redraw.
function places() {
    return new Map(
        Array.from(main.querySelectorAll("[data-version]"), (el) => {
            const code = el.querySelector(".code");
            const line = [...code.querySelectorAll(".line")].find((x) =>
                x.offsetTop >= code.scrollTop && x.offsetTop - stickyHeight(x) >= code.scrollTop);
            return [
                el.dataset.version,
                {
                    ref: line?.closest("[data-ref]").dataset.ref,
                    number: line?.dataset.line,
                    offset: line ? line.offsetTop - code.scrollTop : 0,
                    scroll: code.scrollTop,
                },
            ];
        }),
    );
}
function redrawReader(control = "", { note = false } = {}) {
    expanded = !!main.querySelector("#explain")?.open;
    const before = places(),
        height = main.querySelector(".panes").offsetHeight;
    reader();
    // Comments differ between notes. Keep the note controls from moving up and down.
    if (note) main.querySelector(".panes").style.minHeight = height + "px";
    for (const el of main.querySelectorAll("[data-version]")) {
        const place = before.get(el.dataset.version),
            code = el.querySelector(".code");
        if (!place || code.querySelector(".chosen")) continue;
        const line =
            place.ref &&
            code.querySelector(`[data-ref="${place.ref}"] [data-line="${place.number}"]`);
        // A third pane can make this file's heading wrap onto more lines.
        code.scrollTop = line ? line.offsetTop - Math.max(place.offset, stickyHeight(line) + 1) : place.scroll;
        if (note) showHit(code, false);
    }
    if (control) focusControl(control);
}
function act(action, arg) {
    switch (action) {
        case "close":
            return dialog.close();
        case "theme": {
            const next = otherTheme();
            themeChoice = next === systemTheme() ? null : next;
            store.remember("theme", themeChoice);
            return applyTheme();
        }
        case "projects":
            return projectMenu();
        case "switch":
            return loadProject(arg);
        case "create":
            return modal("New project", input("name", "Project name"), "Create project", (d) =>
                newProject(M.project(d.name)),
            );
        case "example":
            return newProject(demo());
        case "openfile":
            return openDialog();
        case "delete":
            return deleteDialog(arg);
        case "clean":
            return cleanDialog();
        case "rename":
            return renameDialog(arg);
        case "export":
            return project ? exportDialog() : exportCollection();
        case "handoff":
        case "backup":
            return download(action === "backup");
        case "import":
            return importDialog();
        case "add":
            return modal(
                "Add tests",
                input("group", "Group", "General") +
                    area("names", "One test name per line", "", "required", 8),
                "Add to checklist",
                (d) =>
                    commit(
                        {
                            type: "add",
                            group: d.group,
                            names: d.names
                                .split("\n")
                                .map((s) => s.trim())
                                .filter(Boolean),
                        },
                        "list",
                    ),
            );
        case "resume": {
            const visible = scope();
            const row =
                visible.find((t) => !t.review && !M.obstacle(project, t)) ||
                visible.find((t) => !t.review) ||
                visible[0];
            if (row) navigate(row.id);
            break;
        }
        case "reset":
            view = fresh();
            return navigate();
        case "open":
            return navigate(Number(arg));
        case "back":
            return navigate();
        case "more":
            return testMenu();
        case "edit":
            return editTest();
        case "ref":
            return refDialog(arg);
        case "addColumn":
        case "closeColumn":
            peek = arg;
            keepPrimary = action === "addColumn";
            jump = null;
            return redrawReader("#compare");
        case "fold": {
            const section = main.querySelector('[data-ref="' + arg + '"]');
            folds.set(arg, !section.querySelector("pre"));
            return redrawReader('[data-ref="' + arg + '"] [data-action=fold]');
        }
        case "prevNote":
        case "nextNote": {
            const n = selected().notes.length;
            noteIndex = (noteIndex + n + (action === "prevNote" ? -1 : 1)) % n;
            jump = null;
            // Open files stay open. Closed ones open when the next note cites them.
            folds.clear();
            for (const el of main.querySelectorAll("[data-ref]"))
                if (el.querySelector("pre")) folds.set(el.dataset.ref, true);
            redrawReader('[data-action="' + action + '"]', { note: true });
            // The focus stays on the button, so say which note is shown now.
            document.querySelector("#spoken").textContent =
                "Note " + (noteIndex + 1) + " of " + n + " · " + selected().notes[noteIndex].title;
            return;
        }
        case "spot": {
            const [ref, number] = arg.split(" ");
            const section = main.querySelector('[data-ref="' + ref + '"]'),
                code = section.closest(".code");
            const line = number && section.querySelector('[data-line="' + number + '"]');
            if (line) revealLine(code, line);
            else code.scrollTop = section.offsetTop;
            return code.focus({ preventScroll: true });
        }
        case "cite": {
            const t = selected();
            jump = t.notes[noteIndex].citations[Number(arg)];
            const ref = t.refs.find((e) => e.id === jump.excerpt);
            const { primary, target, left, beside } = layout(t);
            const key = M.versionOf(ref);
            if (![left, target, beside && primary].some((v) => v && v.key === key)) peek = key;
            folds.delete(ref.id);
            redrawReader();
            main.querySelector(".chosen")?.closest(".code").focus({ preventScroll: true });
            break;
        }
        default:
            return auditAction(action, arg);
    }
}
async function run(fn) {
    if (busy) return;
    busy = true;
    const earlier = notices;
    try {
        await fn();
        // What this action itself reported has to stay.
        const el = notices === earlier && passingNotice();
        if (el) el.hidden = true;
    } catch (err) {
        if (dialog.open) {
            const el = dialog.querySelector(".dialogError");
            el.textContent = err.message;
            el.scrollIntoView({ block: "nearest" });
        } else notice(err.message, true);
    } finally {
        busy = false;
    }
}
document.addEventListener("click", (event) => {
    const el = event.target.closest("[data-action]");
    if (!el || el.disabled) return;
    if (main.contains(el))
        opener = `[data-action="${el.dataset.action}"]` + (el.dataset.arg ? `[data-arg="${CSS.escape(el.dataset.arg)}"]` : "");
    run(() => act(el.dataset.action, el.dataset.arg));
});
dialog.addEventListener("cancel", (event) => {
    if (busy) event.preventDefault();
});
dialog.addEventListener("change", (event) => {
    // A group's own checkbox selects or clears everything in it.
    const group = event.target.closest("fieldset");
    if (!group) return;
    const all = group.querySelector("[data-all]"),
        boxes = [...group.querySelectorAll("input[name]")];
    if (event.target === all) for (const box of boxes) box.checked = all.checked;
    all.checked = boxes.every((box) => box.checked);
});
dialog.addEventListener("submit", (event) => {
    event.preventDefault();
    const form = new FormData(event.target);
    // Forms submit CRLF. Stored text uses LF, so an unchanged field stays unchanged.
    const values = [...form].map(([k, v]) => [k, typeof v === "string" ? v.replaceAll("\r\n", "\n") : v]);
    run(() => onForm(Object.fromEntries(values), form));
});
main.addEventListener("input", (event) => {
    const el = event.target;
    if (el.id === "search" || el.id === "filter") {
        view[el.id] = el.value;
        rows();
        remember();
    }
});
main.addEventListener("change", (event) => {
    if (event.target.id === "suiteFilter") {
        auditFilter = event.target.value;
        auditPage();
        focusControl("#suiteFilter");
    }
    if (event.target.id === "compare") {
        peek = event.target.value;
        if (peek === M.versionOf(M.primary(selected()))) keepPrimary = false;
        jump = null;
        redrawReader("#compare");
    }
});
main.addEventListener(
    "toggle",
    (event) => {
        const el = event.target;
        if (!el.isConnected || !el.matches("details.group") || view.search) return;
        const closed = new Set(view.closed);
        if (el.open) closed.delete(el.dataset.group);
        else closed.add(el.dataset.group);
        view.closed = [...closed];
        remember();
    },
    true,
);
document.addEventListener("keydown", (event) => {
    if (dialog.open || busy || !view?.id || event.target.matches("input,textarea,select")) return;
    if (event.key === "Escape") navigate();
    if (event.altKey && ["ArrowDown", "ArrowUp"].includes(event.key)) {
        event.preventDefault();
        main.querySelector(
            '[aria-label="' + (event.key === "ArrowDown" ? "Next" : "Previous") + ' test"]',
        )?.click();
    }
});
window.addEventListener("beforeunload", (event) => {
    if (dirty || busy) {
        event.preventDefault();
        event.returnValue = true;
    }
});
systemDark.addEventListener("change", applyTheme);
applyTheme();
run(start);
