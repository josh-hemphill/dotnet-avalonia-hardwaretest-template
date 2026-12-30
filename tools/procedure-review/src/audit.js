// Collection screens. `audit` is the open collection. It stays set while one of
// its suites is open, so the reviewer can return to the overview.
const C = createCollections(M, reviewFiles);
const recordId = (id) => "collection:" + id;
const tabs = { suites: "Suites", questions: "Open questions", findings: "Findings" };
let audit,
    auditTab = "suites",
    auditFilter = "";
const plural = (n, one, many = one + "s") => n + " " + (n === 1 ? one : many);
const day = (at) => (at ? new Date(at).toLocaleDateString() : "");
const suiteName = () => audit?.data.suites.find((s) => s.project === projectId)?.name ?? project.name;
// Row labels are for people. Keep them out of saved names and backup paths.
function suiteTitle(suites, index) {
    const s = suites[index];
    return C.sameNameIds(suites, s) ? s.name + " · row " + (index + 1) + " [" + s.id + "]" : s.name;
}
function currentSuiteTitle() {
    const index = audit?.data.suites.findIndex((s) => s.project === projectId) ?? -1;
    return index < 0 ? project.name : suiteTitle(audit.data.suites, index);
}

async function readCollection(id, optional = false, { allowDamaged = false, comparisonOnly = false, cache = audit } = {}) {
    // One snapshot, so another tab can never save half way through the reading.
    const { saved, members } = await store.group(recordId(id));
    if (!saved && optional) return;
    if (!saved) throw Error("Collection unavailable. Choose another from Projects.");
    const projects = new Map(),
        versions = new Map();
    for (const s of saved.data.suites) {
        const found = members.get(s.project);
        if (!found) continue;
        // Replaying is the slow part. Reuse it while the stored version is unchanged.
        const known = cache?.versions.get(s.project) === found.version && cache.projects.get(s.project);
        try {
            projects.set(s.project, known || M.replay(found.data));
        } catch (error) {
            // A stored collection with a damaged history can still be
            // renamed from Projects. Storage errors must always propagate.
            if (allowDamaged) return;
            // A complete file can recover work even when one stored
            // project cannot be replayed. Compare the readable siblings.
            if (comparisonOnly) {
                versions.set(s.project, found.version);
                continue;
            }
            throw error;
        }
        versions.set(s.project, found.version);
        // A draft can be imported while the suite is open, so ask the project itself.
        s.key = C.keyOf(projects.get(s.project));
    }
    return { data: saved.data, version: saved.version, projects, versions };
}
async function openCollection(id, imported) {
    // A failed read must leave the visible collection and its actions
    // together. Only use the incoming projects as a replay cache.
    const latest = await readCollection(id, false, { cache: imported });
    // An unchanged import skips the write transaction. Check its plan
    // against the same snapshot we are about to show with the report.
    if (imported?.expectedVersion !== undefined &&
        (latest.version !== imported.expectedVersion || latest.versions.size !== imported.versions.size ||
            [...latest.versions].some(([key, v]) => imported.versions.get(key) !== v)))
        throw Error("Another tab changed this collection or a suite. Reopen it from Projects and try again.");
    if (audit?.data.id !== id) leaveCollection();
    if (imported) {
        auditTab = "suites";
        auditFilter = "";
    }
    audit = latest;
    dirty = false;
    project = projectId = view = undefined;
    store.remember("last", null);
    store.remember("collection", id);
    if (dialog.open) dialog.close();
    auditPage();
    window.scrollTo(0, 0);
    focusHeading();
}
function leaveCollection() {
    audit = undefined;
    auditTab = "suites";
    auditFilter = "";
    offered = [];
    unloaded = [];
    if (!offline) store.remember("collection", null);
}
// The overview was read when it opened. Keep its copy of the open suite current.
function syncSuite() {
    if (!audit?.data.suites.some((s) => s.project === projectId)) return;
    audit.projects.set(projectId, project);
    audit.versions.set(projectId, version);
    audit.data.suites.find((s) => s.project === projectId).key = C.keyOf(project);
}
// A rename or removal can change where an approval appears without touching
// the project. Compare what the reviewer saw, allowing unrelated suite edits.
function checkSuiteIdentity(open, stored, id) {
    const index = open.suites.findIndex((s) => s.project === id);
    const current = stored?.suites.findIndex((s) => s.project === id) ?? -1;
    if (current < 0 || index < 0 || stored.id !== open.id || stored.name !== open.name ||
        stored.auditor !== open.auditor || stored.suites[current].id !== open.suites[index].id ||
        stored.suites[current].name !== open.suites[index].name ||
        suiteTitle(stored.suites, current) !== suiteTitle(open.suites, index))
        throw Error("Another tab changed this suite or its collection. Reopen it from Projects before editing.");
}
// Decisions do not rewrite the collection. Check its stored row inside
// the same transaction as the project version and size checks.
function decisionGuard(open, id) {
    return { ids: [recordId(open.id)], check: ([saved]) => checkSuiteIdentity(open, saved?.data, id) };
}
// A draft gives its suite a project ID, and code makes the collection larger. Another tab
// may have used that ID or the space, so check what is stored now. Saving the collection
// along with the suite makes the other tab's own change fail if it works from an older copy.
async function claim(cmd) {
    if (!audit || !C.editsCode(cmd)) return [];
    const draft = cmd.type === "import" && cmd.data;
    await refreshListed(true);
    if (!audit) return [];
    if (draft) C.accepts(audit.data, audit.projects, projectId, project, draft.project);
    const data = structuredClone(audit.data);
    const s = data.suites.find((s) => s.project === projectId);
    if (!s) return [];
    if (draft) s.key = C.keyOf(project) ?? draft.project;
    return [{ id: recordId(data.id), expected: audit.version, data, kind: "collection" }];
}
const outdated = "Another tab saved this work after it was opened here. Reopen it from Projects, then export.";
// Bring this tab's copy of the collection up to date while one of its suites is open.
// Its version stays the same when only the work inside another suite changed.
async function refreshListed(suites = false) {
    const { data, version: known } = audit;
    const same = !suites && (await store.read(recordId(data.id)))?.version === known;
    const next = same ? audit : await readCollection(data.id, true);
    // Code edits also write the collection, guarded by this snapshot's
    // version. Never silently adopt a new destination before that write.
    if (suites) checkSuiteIdentity(data, next?.data, projectId);
    if (!next?.data.suites.some((s) => s.project === projectId)) {
        // Another tab deleted the collection or took this suite out of it. The review is
        // complete on its own, and the auditor and conclusions are not about it any more.
        leaveCollection();
        draw();
    } else if (!same) {
        // Check the open suite before publishing any of the new snapshot.
        // Even a failed save must not combine decisions from two versions.
        const current = next.versions.get(projectId);
        if (current !== version && (suites || current !== undefined)) {
            audit.progressUnavailable = true;
            audit.staleProject = true;
            draw();
            throw Error(suites ? "Another tab changed this suite. Reopen it from Projects before editing." : outdated);
        }
        audit = next;
        syncSuite();
        if (!suites) draw();
    }
}
// A collection's version alone cannot tell us which suite is next.
async function refreshProgress() {
    const latest = await readCollection(audit.data.id);
    if (project && latest.versions.get(projectId) !== version)
        throw Error("This suite changed or moved. Reopen it from Projects.");
    audit = latest;
}
const unreviewed = (p) => p.tests.filter((t) => !t.review);
const reviewable = (p) => unreviewed(p).filter((t) => !M.obstacle(p, t));
// The next suite with tests left, in collection order after the open one and then
// from the top. The overview prefers one with a test that is ready to review.
function followingSuite() {
    if (audit.progressUnavailable) return;
    const { suites } = audit.data;
    const at = project ? suites.findIndex((s) => s.project === projectId) : -1;
    const left = [...suites.slice(at + 1), ...suites.slice(0, Math.max(at, 0))].filter(
        (s) => audit.projects.has(s.project) && unreviewed(audit.projects.get(s.project)).length,
    );
    return (at < 0 && left.find((s) => reviewable(audit.projects.get(s.project)).length)) || left[0];
}
// Shown on a suite's checklist when it is complete, or when the reviewer has started
// and every test left is blocked. Open questions often need only their own answer.
function suiteDone() {
    if (!audit) return "";
    if (audit.staleProject)
        return '<div class="finished" role="status">This suite is out of date. Reopen it from Projects to see the latest decisions.</div>';
    if (!count(project.tests) || reviewable(project).length) return "";
    const next = followingSuite(),
        waiting = unreviewed(project).length,
        missing = audit.data.suites.filter((s) => !audit.projects.has(s.project)).length,
        blank = audit.data.suites.filter((s) => audit.projects.get(s.project)?.tests.length === 0).length;
    const head = waiting
        ? `<b>${plural(waiting, "test")} left.</b> ${waiting === 1 ? "It needs" : "They need"} an answer, setup or code first.`
        : "<b>Suite complete.</b> Every listed test is reviewed.";
    let text, action;
    if (next) {
        const { tests } = audit.projects.get(next.project);
        const suites = audit.data.suites;
        text = `Next is ${esc(suiteTitle(suites, suites.indexOf(next)))}, with ${count(tests)} of ${plural(tests.length, "test")} reviewed.`;
        action = button("nextsuite", "Next suite " + icon("right"), waiting ? "" : "primary");
    } else {
        text = audit.progressUnavailable ? "Could not check the other suites. Reopen the overview to check progress." :
            (waiting || blank ? "No other suite has tests left to review." : "So is every other suite with a draft.") +
            (blank ? " " + plural(blank, "suite") + (blank === 1 ? " has" : " have") + " no tests yet." : "") +
            (missing ? " " + plural(missing, "suite") + (missing === 1 ? " has" : " have") + " no draft yet." : "");
        action = button("collection", "Back to overview", waiting ? "" : "primary", audit.data.id);
    }
    return `<div class="between finished" role="status"><span>${head} ${text}</span><div class="actions">${action}${waiting ? button("resume", "Resume review", "primary") : ""}</div></div>`;
}
async function saveCollection(data, records = [], base = audit, also) {
    await store.save(
        [...records, { id: recordId(data.id), expected: base.version, data, kind: "collection" }],
        also,
        checkLinked,
    );
}
// Use the cached sizes of unchanged suites, including when another tab updated
// the collection between opening a project and saving a decision.
function checkLinked(data, edits, members) {
    const previous = new Map();
    for (const x of members) {
        if (!x) continue;
        const known = audit?.versions.get(x.id) === x.version && audit.projects.get(x.id);
        previous.set(x.id, known || x.data);
    }
    C.fits(data, new Map([...previous, ...edits]), "Nothing was changed.", C.maxBytes, previous);
}
// A linked project can grow or gain draft IDs without changing this
// collection's version. Recheck newer members during the save.
function room(data, projects, base, records, outcome, { checkMatches = false, copySource } = {}) {
    C.fits(data, projects, outcome, C.maxBytes, base.projects);
    // A separate copy writes only new IDs. Its placements and carried
    // decisions were computed from the original collection, which can
    // change while the reviewer is deciding whether to trust the file.
    if (copySource) {
        const { ids, versions } = copySource;
        return {
            ids,
            check(stored) {
                if (stored.length !== versions.size || stored.some((x) => versions.get(x.id) !== x.version))
                    throw Error("Another tab changed the source collection. Reopen the file and try again. " + outcome);
            },
        };
    }
    const saving = new Set(records.map((x) => x.id));
    const ids = data.suites.map((s) => s.project).filter((id) => projects.has(id) && !saving.has(id));
    // An older tab can still restore a missing project during confirmation.
    // Check the old links too, even when this import assigned a fresh ID.
    const missing = checkMatches ? base.data.suites.map((s) => s.project).filter((id) => id && !base.projects.has(id)) : [];
    return {
        ids: ids.concat(missing),
        check(stored) {
            const newer = stored.filter((x) => x.version !== base.versions.get(x.id));
            if (newer.length) {
                const latest = newer.map((x) => [x.id, x.data]);
                C.fits(data, new Map([...projects, ...latest]), outcome, C.maxBytes, new Map([...base.projects, ...latest]));
            }
            // An import compares histories across boards. A sibling's
            // decisions can invalidate the match without editing the
            // collection or any of the records this import will write.
            if (checkMatches && (newer.length || stored.length !== ids.length))
                throw Error("Another tab changed a suite. Reopen the collection from Projects and try again. " + outcome);
        },
    };
}
function needStorage() {
    if (offline)
        throw Error("Collections need browser storage, which is unavailable here. Open this app in another browser.");
}
const edited = (change) => C.stamp({ ...structuredClone(audit.data), ...change }, audit.data);
const listNames = (text) =>
    text
        .split("\n")
        .map((s) => s.trim())
        .filter(Boolean);

function backupWarning() {
    const clash = C.conflict(audit.data, audit.projects);
    return clash && clash + " Before backing up this collection, export each affected project separately. " +
        "Use Remove from collection on one of the suites and keep its draft and review.";
}
function auditPage() {
    const warning = backupWarning();
    const col = audit.data;
    const suites = col.suites.map((s, index) => {
        const p = audit.projects.get(s.project);
        return { ...s, index, stats: p && C.stats(p) };
    });
    const sum = (pick) => suites.reduce((n, s) => n + (s.stats ? pick(s.stats) : 0), 0);
    const total = sum((x) => x.tests),
        done = sum((x) => x.reviewed),
        waiting = suites.filter((s) => !s.stats).length;
    const counts = {
        suites: suites.length,
        questions: sum((x) => x.open.length),
        findings: sum((x) => x.findings.length),
    };
    const more = [
        waiting && plural(waiting, "suite") + " without a draft",
        counts.questions && plural(counts.questions, "open question"),
        sum((x) => x.counts.Recheck || 0) && plural(sum((x) => x.counts.Recheck || 0), "test") + " to recheck",
    ].filter(Boolean);
    main.innerHTML = `<header class="mast"><div class="between"><div class="brand flex">${brand}Procedure Review</div>
 <div class="actions"><small>${icon("save")}Saved locally</small>
 ${button("projects", "Projects" + icon("down"), "quiet")}${button("export", icon("download") + "Export", "quiet")}${themeButton()}</div></div></header>
 <div class="page"><div class="between title"><div><div class="caption">Audit collection</div><h1>${esc(col.name)}</h1>
 ${collectionIdentity(col.id)}
 ${col.auditor ? "<small>Auditor · " + esc(col.auditor) + "</small>" : ""}</div>
 <div class="actions">${button("describe", "Notes and details")}${button("expect", icon("add") + "Add suites")}${button("loadsuites", icon("upload") + "Import files", "primary")}${glyph("collectionmenu", "more", "Collection actions")}</div></div>
 ${
     warning ? `<p class="card" role="alert">${esc(warning)}</p>` : ""
 }
 ${
     suites.length
         ? `<div class="between metrics"><div class="flex"><b>${done} of ${total} tests reviewed</b>${more.map((x) => "<span>· " + x + "</span>").join("")}</div>${
               done < total ? button("nextsuite", "Resume review " + icon("right"), "link") : ""
           }</div>
 <div class="meter"><span style="width:${total ? (100 * done) / total : 0}%"></span></div>
 <div class="between filters"><div class="flex">${Object.entries(tabs)
     .map(([id, label]) =>
         button("tab", `${label} · ${counts[id]}`, "tab", id, `aria-pressed="${id === auditTab}"`),
     )
     .join("")}</div>${
     auditTab === "suites"
         ? `<select id="suiteFilter" aria-label="Suite state">${option("", "All suites", auditFilter)}${C.states.map((s) => option(s, s, auditFilter)).join("")}</select>`
         : ""
 }</div>${auditTab === "suites" ? suiteTable(suites) : auditList(suites)}`
         : `<div class="empty"><h2>Import your drafts</h2><p>Choose one collection file, or a folder of drafts and backups. Each becomes a suite. Add suite names first if you want missing drafts to show.</p>
 <div class="flex center">${button("loadsuites", "Import files", "primary")}${button("expect", "Add suites")}</div></div>`
 }
 <small>Progress counts human decisions for listed tests. Verify station behavior separately.</small></div>`;
}
function suiteTable(suites) {
    const shown = suites.filter((s) => !auditFilter || C.state(s.stats) === auditFilter);
    if (!shown.length) return `<div class="empty"><h2>No matching suites</h2></div>`;
    return `<div class="scroll"><table class="suites"><thead><tr><th>Suite</th><th>State</th><th>Reviewed</th><th>Open questions</th><th>Recheck</th><th>Findings</th><th>Last activity</th><th><span class="hidden">Actions</span></th></tr></thead><tbody>${shown
        .map(({ name, index, project: id, stats: x }) => {
            const title = suiteTitle(suites, index);
            const identity = title === name ? "" : `<small>Row ${index + 1} [${esc(suites[index].id)}]</small>`;
            const named = (prefix) => identity ? 'aria-label="' + prefix + esc(title) + '"' : "";
            const state = C.state(x);
            const style = { Complete: "done", "No draft yet": "block", "In progress": "again" }[state] || "";
            const cells = x
                ? `<td><span class="meter small"><span style="width:${x.tests ? (100 * x.reviewed) / x.tests : 0}%"></span></span>${x.reviewed} of ${x.tests}</td><td>${x.open.length || "–"}</td><td>${x.counts.Recheck || "–"}</td><td>${x.findings.length || "–"}</td><td>${esc(day(x.last))}<small>${esc(x.reviewers.join(", "))}</small></td>`
                : `<td colspan="5">${button("suitefile", "Load its draft", "link", index, named("Load its draft for "))}</td>`;
            const actions = glyph("suitemenu", "more", "Actions for " + esc(title), index);
            return `<tr><th scope="row">${x ? button("opensuite", esc(name), "link", id, named("")) : esc(name)}${identity}</th><td><span class="tag ${style}">${state}</span></td>${cells}<td>${actions}</td></tr>`;
        })
        .join("")}</tbody></table></div>`;
}
function auditList(suites) {
    const questions = auditTab === "questions";
    const items = suites.flatMap((s, index) => {
        const title = suiteTitle(suites, index);
        return (s.stats ? (questions ? s.stats.open : s.stats.findings) : []).map((x) => ({ s, title, ...x }));
    });
    if (!items.length)
        return `<div class="empty"><h2>${questions ? "No open questions" : "No findings recorded"}</h2><p>${questions ? "Questions raised by reviewers or agents appear here until someone records a decision." : "Open a test and choose Record a finding from its menu."}</p></div>`;
    return `<div class="group">${items
        .map(({ s, title, test, question, finding }) =>
            button(
                "opensuite",
                `<span class="mark">${icon(questions ? "block" : "note")}</span><span>${esc(questions ? question.text : finding.text)}<small>${esc(title)} / ${esc(test.name)}</small></span><span class="tag">${esc(questions ? question.owner : finding.actor)}</span>${icon("next")}`,
                "row",
                s.project + " " + test.id + " " + audit.versions.get(s.project),
            ),
        )
        .join("")}</div>`;
}

async function openAll(form) {
    // An empty file field still submits one nameless file.
    const files = form.getAll("file").filter((f) => f.name);
    const folder = form.getAll("folder").filter((f) => /\.json$/i.test(f.name));
    if (!files.length && !folder.length)
        throw Error(
            form.getAll("folder").some((f) => f.name)
                ? "This folder has no JSON files."
                : "Choose files or a folder first.",
        );
    const inputs = [],
        failed = [];
    for (const file of [...files, ...folder])
        try {
            inputs.push({ file: file.webkitRelativePath || file.name, ...(await readChosen(file)) });
        } catch (err) {
            failed.push({ file: file.webkitRelativePath || file.name, message: err.message, err, listed: folder.includes(file) });
        }
    return { inputs, problems: failed };
}
// Backups carry approvals, so confirm the source before any of them is loaded.
async function confirmLoad(base, chosen, target = null) {
    const backups = chosen.inputs.filter((x) => C.trusted(x.source ?? x));
    if (!backups.length) return load(base, chosen, target);
    const destination = target === null ? "" : "<p>Suite · " + esc(suiteTitle(base.data.suites, target)) + "</p>";
    modal(
        "Load recorded decisions?",
        destination + `<p>These files include review decisions made by people. Only load them if you trust who sent them.</p>${backups.map((x) => `<div class="card">${esc(x.file)}</div>`).join("")}`,
        "Load decisions",
        () => load(base, chosen, target),
    );
}
// Compare the actual plan with the saved collection. A rejected
// rename must never appear here as a proposed replacement.
function detailChanges(before, after) {
    const changes = [];
    const compare = (label, saved, incoming) => {
        if (saved !== incoming) changes.push({ label, saved, incoming });
    };
    compare("collection name", before.name, after.name);
    compare("auditor", before.auditor, after.auditor);
    compare("scope and conclusions", before.summary, after.summary);
    const positions = new Map(before.suites.map((s, i) => [s.id, i]));
    for (const [i, s] of after.suites.entries()) {
        const old = positions.get(s.id);
        if (old !== undefined && before.suites[old].name !== s.name)
            changes.push({ label: "suite names", saved: suiteTitle(before.suites, old), incoming: suiteTitle(after.suites, i) });
    }
    return changes;
}
// Sharing the initial setup does not mean that a decision was copied.
function sharedWorkText(names, setups) {
    const history = names.filter((name) => !setups?.includes(name));
    const list = (items) => items.map((n) => "“" + n + "”").join(", ");
    return [
        history.length && "review history with " + list(history),
        setups?.length && "its setup with " + list(setups),
    ].filter(Boolean).join(" and ");
}
// A normalized name can hide a distinction the reviewer cares about.
// Check the proposed destinations together, before writing any records.
function confirmMatches(placements, save) {
    const matches = [];
    for (const { expected, destination, project, savedId, file, backupName, sourceSuite, inferredSuite, draftSuite, sameNameIds, priorProject, sharedSuites, sharedSetups } of placements) {
        // A suite download can carry its renamed label. Matching uses that
        // incoming name even when the saved project keeps its original name.
        const name = backupName ?? project.name;
        const key = C.keyOf(project);
        const explainMatch = (basis, value, other) => {
            if (!other) return "";
            const text = value && C.displayedName(value) === C.displayedName(destination)
                ? "The " + basis + " and history both match “" + expected + "”. Also check the similar suite “" + other + "”."
                : "The " + basis + " matches “" + other + "”, but the history continues “" + expected + "”.";
            return "<small>" + esc(text) + "</small>";
        };
        matches.push(`<div class="card"><b>Project · ${esc(name)}</b>` +
            (savedId ? `<small>Saved project · [${esc(savedId)}]</small>` : "") +
            (name !== project.name ? `<small>Project name kept here · ${esc(project.name)}</small>` : "") +
            (key && key !== name ? `<small>Draft ID · ${esc(key)}</small>` : "") +
            (project.tests.some((t) => t.review) ? "<small>Includes sign-offs</small>" : "") +
            (sourceSuite ? `<small>Saved suite · ${esc(sourceSuite)}</small>` : "") +
            (sameNameIds ? `<small>Other suites with this name · ${sameNameIds.map(esc).join(", ")}. ${savedId
                ? "To change the match, cancel and add the intended saved project first."
                : "To change the destination, cancel and load the individual backup from the intended row’s menu. For a collection file, export that backup from a separate copy first."}</small>` : "") +
            explainMatch("name", reviewFiles.suiteLabel(name), inferredSuite) +
            explainMatch("draft ID", key, draftSuite) +
            (sharedSuites ? `<small>Also shares ${esc(sharedWorkText(sharedSuites, sharedSetups))}.</small>` : "") +
            (priorProject ? `<small>This will update “${esc(priorProject)}” with work from a separate copy.</small>` : "") +
            (file ? `<small>File · ${esc(file)}</small>` : "") +
            `<p>Expected suite · ${esc(expected)}</p></div>`);
    }
    if (!matches.length) return save();
    modal(
        "Confirm suite matches",
        "<p>Check the project, any draft ID and the expected suite before saving. Cancel to leave the collection unchanged.</p>" +
            matches.join(""),
        "Use these matches",
        save,
    );
}
async function load(base, chosen, target) {
    const result = C.plan(base.data, base.projects, chosen.inputs, target);
    const details = base.version ? detailChanges(base.data, result.next) : [];
    const replacements = details.filter((change) => change.saved);
    const placements = result.changes
        .filter((c) => c.confirmMatch)
        // A new pairing can require confirmation even when its project
        // is unchanged and therefore absent from the pending writes.
        .map((c) => ({ expected: c.sameNameIds ? c.confirmMatch + " · row " + (c.suite + 1) +
                " [" + result.next.suites[c.suite].id + "]" : c.confirmMatch,
            destination: c.confirmMatch, sameNameIds: c.sameNameIds, project: c.project ?? base.projects.get(c.id), file: c.sourceFile,
            backupName: c.kind === "backup" ? c.sourceName : undefined,
            sourceSuite: c.sourceSuite, inferredSuite: c.inferredSuite, draftSuite: c.draftSuite, priorProject: c.priorProject, sharedSuites: c.sharedSuites ?? c.related,
            sharedSetups: c.sharedSetups }));
    const save = () => confirmMatches(placements, () => saveImport(base, chosen, result, details));
    if (!replacements.length) return save();
    const show = (value) => value ? esc(value) : "<i>(empty)</i>";
    modal(
        "Replace saved details?",
        "<p>The file would replace the details below. Cancel to keep this collection unchanged.</p>" +
            replacements.map(({ label, saved, incoming }) =>
                `<div class="card"><b>${label}</b><p>Saved here · ${show(saved)}</p><p>From file · ${show(incoming)}</p></div>`
            ).join(""),
        "Replace and import",
        save,
    );
}
async function saveImport(base, { inputs, problems, carried = [], kept = [], copySource }, result, details) {
    const records = [],
        projects = new Map(base.projects),
        versions = new Map(base.versions);
    for (const change of result.changes) {
        if (!change.project) continue;
        const data = M.record(change.project);
        if (data.events.length > 20000 || C.projectSize(change.project) > M.maxBytes)
            throw Error("“" + change.name + "” exceeds the project limit. Nothing was loaded.");
        const id = change.id ?? crypto.randomUUID();
        change.id = id; // An earlier draft can be offered for a newly saved project.
        const expected = base.versions.get(id) ?? 0;
        records.push({ id, expected, data });
        projects.set(id, change.project);
        versions.set(id, expected + 1);
        result.next.suites[change.suite].project = id;
    }
    // Names, notes and new suites in the file take space too.
    const changed = records.length > 0 || !base.version || JSON.stringify(result.next) !== JSON.stringify(base.data);
    if (changed) {
        await saveCollection(
            result.next,
            records,
            base,
            room(result.next, projects, base, records, "Nothing was loaded.", { checkMatches: true, copySource }),
        );
    }
    const bare = inputs.some((x) => C.bare(x));
    // Ignore a plan when its matching draft passed validation and was
    // loaded or offered for the reviewer to choose.
    const drafts = new Set();
    for (const c of result.changes) {
        const id = c.kind === "draft" ? c.sourceName : c.revisionName;
        if (id) drafts.add(id);
    }
    const shown = problems.filter(({ listed, err }) =>
        !listed || !(err.unrelated || (typeof err.plan === "string" && drafts.has(err.plan))),
    );
    const updated = new Set(details.map((d) => d.label)), retained = new Set();
    for (const { kind, data } of inputs) {
        if (!base.version || kind !== "collection" || data?.id !== result.next.id) continue;
        let source;
        try {
            source = C.read(data);
        } catch {
            continue; // The import already reported the invalid file.
        }
        if (Date.parse(source.edited) > Date.parse(base.data.edited)) continue;
        // Only explicit labels can be edits. Loose files get synthetic
        // names, and a pending rename awaits a corrected entry.
        const pending = new Map(result.next.suites.map((s) => [s.id, s.pendingName]));
        source.suites = data.suites.flatMap((s) => {
            if (s.loose) return [];
            const name = s.name.trim(), held = pending.get(s.id);
            if (held?.edited === source.edited && held.name === name) return [];
            return { id: s.id, name };
        });
        for (const { label } of detailChanges(result.next, source))
            if (!updated.has(label)) retained.add(label);
    }
    return showSavedCollection(result.next, {
        cache: { projects, versions, expectedVersion: changed ? undefined : base.version },
        saved: changed,
        title: "Import saved",
        afterOpen: () => report({ ...result, updated: [...updated], retained: [...retained] }, [...shown, ...result.problems],
            problems.length - shown.length, bare, carried, kept, versions),
    });
}
function showSavedCollection(data, { cache, saved = true, title = "Collection saved", afterOpen } = {}) {
    return refreshAfterSave(data.name, title, "Open saved collection",
        () => openCollection(data.id, cache), afterOpen, saved);
}
// Drafts from the last import that were not loaded because their suite held them before,
// and what could not be loaded. Using one draft leaves the rest of the report as it was.
let offered = [],
    unloaded = [];
function report({ next, changes, withoutRows, updated, retained }, problems, ignored, bare, carried, kept, versions) {
    offered = [...kept];
    for (const c of changes)
        if (c.offered)
            offered.push({
                file: c.name, name: c.name, kind: "draft", data: c.offered,
                sourceFile: c.revisionFile ?? c.sourceFile, sourceName: c.offered.project,
                revisionFile: c.revisionFile, revisionName: c.revisionName,
                owner: c.id, version: versions.get(c.id),
            });
    unloaded = problems;
    const older = "This suite held the file’s draft before and has a different one now. The one here was kept";
    const use = (index) => button("usedrafts", "Use the file’s draft", "link", index);
    const of = (action) => changes.filter((c) => c.action === action);
    const source = (c) => c.sourceName !== c.name && "From “" + c.sourceName + "” · " + c.sourceFile;
    const revision = (c) => c.revisionFile && "Draft from " + c.revisionFile +
        (c.revisionName !== c.name ? " · “" + c.revisionName + "”" : "");
    const describe = (c) =>
        [
            (c.kind === "backup" || !c.revisionFile) && source(c),
            c.sourceSuite && c.sourceSuite !== c.name && "Saved suite · " + c.sourceSuite,
            revision(c),
            c.related && "This copy shares " + sharedWorkText(c.related, c.sharedSetups) +
                ". It was kept separate." + (c.related.every((name) => c.sharedSetups?.includes(name)) ? "" :
                    " To update the original, load the backup from that suite."),
            c.added && plural(c.added, "test") + " added",
            c.reopened && plural(c.reopened, "review") + " reopened",
            c.offered && older,
            c.absent && plural(c.absent, "test") + " no longer in the draft, kept here",
            c.kind === "backup" && c.reviewed + " reviewed",
        ]
            .filter(Boolean)
            .join(" · ");
    const section = (title, rows) =>
        rows.length
            ? `<h3>${title}</h3>${rows.map(([name, text, extra = ""]) => `<div class="card"><b>${esc(name)}</b>${text ? "<small>" + esc(text) + "</small>" : ""}${extra}</div>`).join("")}`
            : "";
    const row = (c) => [suiteTitle(next.suites, c.suite), describe(c), c.offered && use(offered.findIndex((x) => x.data === c.offered))];
    modal(
        "Import results",
        `<p>${of("new").length} new · ${of("updated").length} updated · ${of("unchanged").length} unchanged${problems.length ? " · " + problems.length + " not loaded" : ""}${ignored ? " · " + plural(ignored, "other file") + " ignored" : ""}</p>
 ${updated.length ? `<p>Updated from the file · ${updated.join(", ")}.</p>` : ""}
 ${retained.length ? `<p>Kept here · ${retained.join(", ")}. The file has different details but no newer edit.</p>` : ""}
 ${bare ? "<p><b>This collection file lists suite names only. It has no drafts inside.</b> Import the drafts here to fill it in. Next time, build the file with collect.cjs so that everything arrives together.</p>" : ""}
 ${carried.length ? `<p>The file has no draft for ${plural(carried.length, "suite")}: ${esc(carried.join(", "))}. ${carried.length === 1 ? "It was" : "They were"} copied from the collection already in this browser, with any review work.</p>` : ""}
 ${section(
     "Not loaded",
     problems.map((p) => [p.file, p.message]),
 )}${section("Updated", of("updated").map(row))}${section("New", of("new").map(row))}${section(
     "Unchanged, with something to know",
     [
         ...kept.map((x, index) => {
             const owner = next.suites.findIndex((s) => s.project === x.owner);
             const title = owner < 0 ? x.file : suiteTitle(next.suites, owner);
             return [title, [revision(x) || source(x), older].filter(Boolean).join(" · "), use(index)];
         }),
         ...of("unchanged")
             .filter((c) => c.absent || c.offered || c.revisionFile || c.sourceName !== c.name ||
                 (c.sourceSuite && c.sourceSuite !== c.name))
             .map(row),
     ],
 )}${offered.length > 1 ? `<div class="actions">${button("usedrafts", "Use all " + offered.length + " drafts from the file")}</div>` : ""}${section(
     "Still without a draft",
     withoutRows.map((i) => [suiteTitle(next.suites, i), ""]),
 )}${withoutRows.length ? `<div class="actions">${button("loadsuites", icon("upload") + "Import drafts", "primary")}</div>` : ""}`,
    );
}
async function openCollectionFile(file, data) {
    needStorage();
    const fresh = C.read(data);
    const existing = await store.read(recordId(fresh.id));
    const start = (col) => ({ data: col, version: 0, projects: new Map(), versions: new Map() });
    const inputs = [{ file, kind: "collection", data }];
    if (!existing) return confirmLoad(start(fresh), { inputs, problems: [] });
    modal(
        "Collection already here",
        `<p>${existing.data.name === fresh.name ? `<b>${esc(fresh.name)}</b> is already stored in this browser.` : `The file holds <b>${esc(fresh.name)}</b>. This browser stores a collection with the same ID as <b>${esc(existing.data.name)}</b>. If they are different audits, open a separate copy.`}</p>
 ${collectionIdentity(fresh.id)}
 <label>Open in<select name="into">${option("update", "Update it, keeping review work here", "update")}${option("copy", "Open as a separate copy", "update")}</select></label>`,
        "Continue",
        async ({ into }) => {
            if (into === "update")
                return confirmLoad(await readCollection(fresh.id), { inputs, problems: [] });
            const name = reviewFiles.copyName(fresh.name, 150);
            const chosen = { inputs, problems: [] };
            const partial = C.needsFill(data);
            if (partial || data.suites.some((s) => s.project)) {
                const here = await readCollection(fresh.id, false, { comparisonOnly: !partial });
                const filled = C.fill(data, here.data, here.projects);
                chosen.inputs = [{ ...inputs[0], data: filled.data, source: inputs[0] }];
                chosen.carried = filled.carried;
                // Include missing links so a concurrent recovery also
                // invalidates the snapshot. Check each shared ID once.
                const id = recordId(fresh.id);
                const ids = new Set([id, ...here.data.suites.map((s) => s.project).filter(Boolean)]);
                chosen.copySource = { ids: [...ids], versions: new Map(here.versions).set(id, here.version) };
            }
            return confirmLoad(start({ ...fresh, id: crypto.randomUUID(), name }), chosen);
        },
    );
}
const expected = (attrs = "") => area("names", "One suite name per line", "", attrs, 6);
function newCollection() {
    needStorage();
    modal(
        "New collection",
        input("name", "Collection name", "", 'required maxlength="160"') +
            input("auditor", "Auditor (optional)", "", 'maxlength="160"') +
            "<p>List the suites you expect, so missing drafts are visible. You can also add them later.</p>" +
            expected(),
        "Create collection",
        async ({ name, auditor, names }) => {
            const skipped = [];
            const data = C.expect(C.create(name, auditor, ""), listNames(names), skipped);
            await saveCollection(data, [], { version: 0 });
            await showSavedCollection(data, { afterOpen: () => sayIfSkipped(skipped) });
        },
    );
}
async function addSuites() {
    const saved = await loose();
    modal(
        "Add suites",
        `<p>List suites whose drafts are still to come.</p>${expected()}
 ${
     saved.length
         ? `<details><summary>Add saved projects (${saved.length})</summary>${saved.map(projectChoice).join("")}</details>`
         : ""
 }`,
        "Add suites",
        async ({ names }, form) => {
            const skipped = [];
            const base = audit, listed = C.expect(base.data, listNames(names), skipped);
            const chosen = [],
                added = [];
            for (const id of form.getAll("project")) {
                const x = saved.find((x) => x.id === id);
                chosen.push([id, M.replay(x.data)]);
                // Another tab may have changed or deleted it since the list was drawn. Save
                // it again, so that a tab which has it open on its own has to reopen it.
                added.push({ id, expected: x.version, data: x.data });
            }
            const data = C.attach(listed, base.projects, chosen);
            const placements = [];
            for (const [id, project] of chosen) {
                const suite = data.suites.find((s) => s.project === id);
                const sameNameIds = C.sameNameIds(data.suites, suite);
                if (sameNameIds || listed.suites.some((s) => s.id === suite.id && !s.key && (s.needsDraft || s.name !== project.name))) {
                    const expected = suiteTitle(data.suites, data.suites.indexOf(suite));
                    placements.push({ expected, sameNameIds, project, savedId: id });
                }
            }
            return confirmMatches(placements, async () => {
                const projects = new Map([...base.projects, ...chosen]);
                await saveCollection(data, added, base, room(data, projects, base, added, "Nothing was added."));
                await showSavedCollection(data, { afterOpen: () => sayIfSkipped(skipped) });
            });
        },
    );
}
function sayIfSkipped(skipped) {
    if (!skipped.length) return;
    modal(
        "Some names were already listed",
        "<p>Each of these matches a suite in this collection, so no second suite was added. To list one separately, give it a name with different words or numbers.</p>" +
            skipped
                .map(([name, same]) => `<div class="card"><b>${esc(name)}</b><small>Matches ${esc(same)}</small></div>`)
                .join(""),
    );
}
// Projects that belong to no collection. Suites are listed under theirs.
async function loose(all) {
    all ??= await store.read();
    const used = new Set(
        all.filter((x) => x.kind).flatMap((x) => x.data.suites.map((s) => s.project)),
    );
    return all.filter((x) => !x.kind && !used.has(x.id));
}
function suiteMenu(index) {
    const s = audit.data.suites[index];
    modal(
        suiteTitle(audit.data.suites, index),
        item("suitefile", audit.projects.has(s.project) ? "Load a newer draft or backup" : "Load its draft", index) +
            item("suiterename", "Rename", index) +
            item("suiteremove", "Remove from collection", index),
    );
}
// A longer name takes space too. A shorter one is always fine.
const roomFor = (name, old, data, base) =>
    M.size(name) > M.size(old) ? room(data, base.projects, base, [], "Nothing was renamed.") : undefined;
async function suiteAction(action, index) {
    const s = audit.data.suites[index];
    const title = suiteTitle(audit.data.suites, index);
    const changed = async (change, records, also) => {
        const { suites } = structuredClone(audit.data);
        change(suites);
        const data = edited({ suites });
        await saveCollection(data, records, audit, also?.(data));
        await showSavedCollection(data);
    };
    if (action === "suitefile")
        return modal(
            "Load " + title,
            `<p>Choose an agent draft or a project backup for this suite. Reviews carry over where the draft is unchanged.</p>${chosenFile()}`,
            "Load",
            async (_, form) => confirmLoad(audit, await openAll(form), index),
        );
    if (action === "suiterename")
        return modal(
            title === s.name ? "Rename suite" : "Rename " + title,
            input("name", "Suite name", s.name, 'required maxlength="160"'),
            "Rename",
            ({ name }) =>
                changed(
                    (suites) => C.renameSuite(suites[index], name, audit.projects.get(s.project)),
                    [],
                    (data) => roomFor(data.suites[index].name, s.name, data, audit),
                ),
        );
    const [review] = await ownReviews(audit.data.id, [s]);
    return modal(
        "Remove suite?",
        `<p><b>${esc(title)}</b> leaves this collection.</p>
 ${review ? '<label class="tick"><input name="all" type="checkbox">Also delete its draft and review</label><p class="sub">Leave this clear to keep them under Projects. Deletion cannot be undone.</p>' : ""}`,
        "Remove",
        async ({ all }) => {
            const gone = all ? await ownReviews(audit.data.id, [s]) : [];
            await changed(
                (suites) => suites.splice(index, 1),
                gone.map((x) => ({ id: x.id, expected: review.version, data: null })),
            );
            for (const x of gone) store.forget(x.id);
        },
    );
}
function describeCollection() {
    const { name, auditor, summary } = audit.data;
    modal(
        "Notes and details",
        input("name", "Collection name", name, 'required maxlength="160"') +
            input("auditor", "Auditor", auditor, 'maxlength="160"') +
            area("summary", "Scope and conclusions", summary, 'maxlength="12000"', 9) +
            '<p class="sub">These appear on the first sheet of the Excel workbook.</p>',
        "Save",
        async (d) => {
            const data = edited(C.details(d.name, d.auditor, d.summary));
            await saveCollection(data, [], audit, room(data, audit.projects, audit, [], "Nothing was saved."));
            await showSavedCollection(data);
        },
    );
}
// Rename and delete work from the stored record, so a collection that cannot be
// opened can still be managed.
async function storedCollection(id) {
    const saved = await store.read(recordId(id));
    if (!saved) throw Error("Collection unavailable. Reopen Projects to see the current list.");
    return saved;
}
const collectionIdentity = (id) => `<small class="collection-id">Collection ID · [${esc(id)}]</small>`;
function collectionMenu() {
    const { id, name } = audit.data;
    modal(
        name,
        collectionIdentity(id) + item("renamecollection", "Rename collection", id) + item("deletecollection", "Delete collection", id),
    );
}
async function renameCollection(id) {
    const saved = await storedCollection(id);
    modal(
        "Rename collection",
        input("name", "Collection name", saved.data.name, 'required maxlength="160"') + collectionIdentity(id),
        "Rename",
        async ({ name }) => {
            const data = C.stamp({ ...saved.data, name: C.details(name).name }, saved.data);
            const longer = M.size(data.name) > M.size(saved.data.name);
            const opened = longer && await readCollection(id, false, { allowDamaged: true });
            await saveCollection(data, [], saved, opened ? roomFor(data.name, saved.data.name, data, opened) : undefined);
            const refresh = async () => {
                if (audit?.data.id !== id) return projectMenu();
                if (!project) return openCollection(id);
                const latest = await readCollection(id);
                // Never combine an older sign-off in this tab with
                // newer decisions in the rest of the collection.
                if (latest.projects.has(projectId)) {
                    audit = latest;
                    install(projectId, audit.versions.get(projectId), audit.projects.get(projectId), view);
                } else {
                    // This may be the last copy of a removed project.
                    leaveCollection();
                    render();
                }
                await projectMenu();
            };
            const retry = audit?.data.id === id && !project ? "Open saved collection" : "Refresh Projects";
            await refreshAfterSave(data.name, "Collection renamed", retry, refresh, () => toast("Collection renamed"));
        },
    );
}
// The reviews behind these suites that no other collection lists.
async function ownReviews(id, suites) {
    const others = new Set(
        (await store.collections())
            .filter((x) => x.id !== recordId(id))
            .flatMap((x) => x.data.suites.map((s) => s.project)),
    );
    const mine = suites.map((s) => s.project).filter((p) => p && !others.has(p));
    return (await Promise.all(mine.map((p) => store.read(p)))).filter(Boolean);
}
async function deleteCollection(id) {
    const saved = await storedCollection(id);
    const owned = () => ownReviews(id, saved.data.suites);
    const reviews = await owned();
    modal(
        "Delete collection?",
        `<p><b>${esc(saved.data.name)}</b>${collectionIdentity(id)}</p><p>This cannot be undone. To keep a copy, cancel and use Export while the collection is open.</p>
 ${reviews.length ? `<label class="tick"><input name="all" type="checkbox">Also delete the reviews for ${plural(reviews.length, "suite")}</label><p class="sub">Leave this clear to keep them under Projects.</p>` : ""}`,
        "Delete collection",
        async ({ all }) => {
            const still = new Set(all ? (await owned()).map((x) => x.id) : []);
            const gone = reviews.filter((x) => still.has(x.id));
            await store.save(
                [saved, ...gone].map((x) => ({ id: x.id, expected: x.version, data: null })),
            );
            for (const x of gone) store.forget(x.id);
            const current = audit?.data.id === id;
            const removedOpen = project ? gone.some((x) => x.id === projectId) : current;
            if (current && !removedOpen) {
                leaveCollection();
                render();
            }
            await refreshAfterDelete(removedOpen, "Collection deleted");
        },
    );
}
function exportCollection() {
    modal(
        "Export collection",
        item("workbook", "Download Excel workbook") +
            item("collectionfile", "Download collection file · JSON") +
            '<p class="sub">The workbook has sheets for the summary, tests, questions, findings, agent notes and history. It leaves out code excerpts. The collection file holds every suite with its code and decisions, and opens the whole collection elsewhere. Keep both in an approved location.</p>',
    );
}
// Another tab may have saved since this one read its copy. An export has to hold
// what is stored now, so read the collection again and refuse an outdated project.
async function upToDate() {
    if (offline) return;
    try {
        return await compareStored();
    } catch (err) {
        // The browser can lose its storage while a page is open, for example when site data
        // is cleared. Then this can be the last copy.
        if (!(err instanceof DOMException)) throw err;
        notice("Browser storage cannot be read. The export holds the copy that is open here. " + err.message, true);
        return false;
    }
}
async function compareStored() {
    if (project) {
        const saved = await store.read(projectId);
        // After a deletion this can be the last copy, and there is nothing newer to miss.
        if (!saved) notice("Another tab deleted this project. The export holds the copy that is open here.", true);
        else if (saved.version !== version) throw Error(outdated);
        // The workbook also names the suite, the auditor and the conclusions.
        if (audit) await refreshListed();
    } else {
        const seen = JSON.stringify([audit.version, ...audit.versions]);
        const next = await readCollection(audit.data.id, true);
        // After a deletion this can be the last copy, as above.
        if (!next) {
            notice("Another tab deleted this collection. The export holds the copy that is open here.", true);
            return false;
        }
        audit = next;
        if (JSON.stringify([audit.version, ...audit.versions]) !== seen) auditPage();
        return true;
    }
}
function workbookRows() {
    return audit.data.suites.map((s) => ({ id: s.id, name: s.name,
        project: project && s.project === projectId ? project : audit.projects.get(s.project) }));
}
// Identify a single exported suite just as the full workbook does, including
// when another suite already uses the proposed label with its ID appended.
function exportLabels() {
    const index = audit?.data.suites.findIndex((s) => s.project === projectId) ?? -1;
    if (index < 0) return { name: project.name, filename: project.name };
    const rows = C.labelled(workbookRows());
    const name = rows[index].name;
    // Sanitizing or shortening a filename can collapse even distinct IDs.
    // Put the row first for namesakes. Keep the full label in the document.
    const suites = audit.data.suites;
    const stem = reviewFiles.saved(name).toLowerCase();
    const clash = rows.some((row, i) => i !== index && reviewFiles.saved(row.name).toLowerCase() === stem);
    const filename = clash || C.sameNameIds(suites, suites[index]) ? "row-" + (index + 1) + "-" + name : name;
    return { name, filename };
}
async function downloadWorkbook() {
    await upToDate();
    const col = audit?.data ?? { name: project.name, auditor: "", summary: "" };
    const { name, filename } = project ? exportLabels() : { name: col.name, filename: col.name };
    const suites = project ? [{ name, project }] : workbookRows();
    saveFile(
        filename + ".review.xlsx",
        workbook.build(C.sheets({ ...col, name }, suites)),
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
    );
}
async function auditAction(action, arg) {
    switch (action) {
        case "newcollection":
            return newCollection();
        case "collection":
            return openCollection(arg);
        case "tab":
            auditTab = arg;
            auditPage();
            return focusControl(`[data-action=tab][data-arg=${arg}]`);
        case "loadsuites":
            return modal(
                "Import files",
                `<p>Choose one collection file, or several drafts and backups together. Matching suites are updated. Reviews carry over where nothing changed.</p>
 <label>JSON files<input name="file" type="file" accept=".json,application/json" multiple></label>
 <label>Or a folder, including its subfolders<input name="folder" type="file" webkitdirectory></label>`,
                "Import",
                async (_, form) => confirmLoad(audit, await openAll(form)),
            );
        case "usedrafts": {
            // Chosen on its own, a draft can take a suite back.
            const inputs = arg ? [offered[Number(arg)]] : offered;
            const kept = offered.filter((x) => !inputs.includes(x));
            // Apply the offer only to the project seen in the report. Saving
            // against this snapshot also rejects a concurrent change in storage.
            for (const x of inputs)
                if (audit.versions.get(x.owner) !== x.version ||
                    !audit.data.suites.some((s) => s.project === x.owner && s.name === x.name))
                    throw Error("Another tab changed this suite. Reopen it from Projects and try again.");
            return load(audit, { inputs, problems: unloaded, kept });
        }
        case "expect":
            return addSuites();
        case "describe":
            return describeCollection();
        case "deletecollection":
            return deleteCollection(arg);
        case "renamecollection":
            return renameCollection(arg);
        case "collectionmenu":
            return collectionMenu();
        case "opensuite": {
            const [id, test, displayedVersion] = arg.split(" ");
            if (test) {
                // An overview link holds a local number, valid only for
                // the snapshot that supplied the question or finding.
                const shown = Number(displayedVersion);
                await refreshProgress();
                if (audit.versions.get(id) !== shown) {
                    auditPage();
                    focusHeading();
                    return toast("This suite changed. Choose an item from the updated list.");
                }
                const cursor = store.recall(id) ?? fresh();
                return install(id, shown, audit.projects.get(id), { ...cursor, id: Number(test), testKey: undefined });
            }
            await loadProject(id);
            return navigate();
        }
        case "nextsuite": {
            try {
                await refreshProgress();
            } catch (err) {
                audit.progressUnavailable = true;
                if (project) draw();
                throw err;
            }
            const next = followingSuite();
            if (!next) {
                if (project) draw();
                else auditPage();
                return toast("No other suite has tests left to review.");
            }
            install(next.project, audit.versions.get(next.project), audit.projects.get(next.project), fresh());
            act("resume");
            return toast("Now reviewing " + currentSuiteTitle());
        }
        case "suitemenu":
            return suiteMenu(Number(arg));
        case "suitefile":
        case "suiterename":
        case "suiteremove":
            return suiteAction(action, Number(arg));
        case "workbook":
            return downloadWorkbook();
        case "recoverproject": {
            const s = audit.data.suites[Number(arg)];
            const p = audit.projects.get(s.project);
            // Keep the recovery index separate from the suite label so
            // reimport reads it like a browser-numbered project backup.
            return saveFile(s.name + ".project (" + (Number(arg) + 1) + ").json",
                JSON.stringify(M.record(p)), "application/json", false);
        }
        case "collectionfile": {
            const stored = await upToDate();
            const warning = backupWarning();
            if (warning && stored) throw Error(warning);
            // Write the file once, and check that one.
            const file = new Blob([JSON.stringify(C.record(audit.data, audit.projects))]);
            C.opens(file.size, "It was not exported.");
            saveFile(audit.data.name + ".collection.json", file, "application/json");
            if (warning) {
                // The open page may hold the only copy. A collection with
                // duplicate IDs cannot restore every suite in one import.
                const backups = audit.data.suites.map((s, i) => audit.projects.has(s.project)
                    ? item("recoverproject", "Download " + (i + 1) + ". " + s.name, i) : "");
                modal("Save individual project backups",
                    "<p>" + esc(C.conflict(audit.data, audit.projects)) +
                    " The collection file contains all the open histories, but opening it can skip a review. " +
                    "Download each project below before leaving this page. Restore the backups separately with Open a file.</p>" +
                    backups.join(""));
            }
            return;
        }
        default:
            return humanAction(action, arg);
    }
}
