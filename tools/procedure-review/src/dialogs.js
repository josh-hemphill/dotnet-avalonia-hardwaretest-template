function modal(title, body, submit = "", handler = null) {
    onForm = handler;
    dialog.innerHTML = `<div class="between"><h2 id="dialogTitle">${esc(title)}</h2>${glyph("close", "close", "Close dialog")}</div>
 <form><div>${body}</div><div role="alert" class="dialogError"></div>
 ${submit ? '<div class="actions">' + button("close", "Cancel") + '<button type="submit" class="primary">' + esc(submit) + "</button></div>" : ""}</form>`;
    if (!dialog.open) dialog.showModal();
    dialog.scrollTop = 0;
    // Replacing one dialog with another removes the focused control. Without a field to
    // fill, start on Cancel, so that focus never leaves the dialog.
    ["input:not([type=file]),textarea,button.item", "select", ".actions [data-action=close]", "[data-action=close]"]
        .map((x) => dialog.querySelector(x))
        .find(Boolean)
        .focus({ preventScroll: true });
}
function input(name, label, value = "", attrs = 'required maxlength="180"') {
    return `<label>${label}<input name="${name}" value="${esc(value)}" ${attrs}></label>`;
}
function area(name, label, value = "", attrs = 'required maxlength="3000"', rows = 3) {
    // The HTML parser consumes the first LF immediately inside a textarea.
    return `<label>${label}<textarea name="${name}" rows="${rows}" ${attrs}>\n${esc(value)}</textarea></label>`;
}
const item = (action, label, arg = "") => button(action, esc(label), "item", arg);
const actor = (label = "Reviewer") => input("actor", label, reviewer);
function snapshot(key, label, e) {
    const target = key === "target";
    const kind = target ? "" : `<label>Source type<select name="${key}Kind">
 <option value="code">Code</option>
 <option value="procedure" ${e?.kind === "procedure" ? "selected" : ""}>Written procedure</option>
 </select></label>`;
    const caption = (code, written) => target ? code :
        `<span class="forCode">${code}</span><span class="forProcedure">${written}</span>`;
    return `<div class="snapshot"><h3>${label}</h3>${kind}
 ${input(key + "File", caption("File and symbol", "Document name"), e?.file, 'maxlength="300"')}
 <div class="cols">${input(key + "Revision", "Revision", e?.revision, 'maxlength="180"')}
 ${input(key + "From", "First line", e?.from || 1, 'type="number" required min="1" max="10000000"')}</div>
 ${target ? "" : '<div class="forProcedure">' + input(key + "Step", "Section or step", e?.symbol, 'maxlength="200"') + '</div>'}
 ${area(key + "Text", caption("Code excerpt", "Procedure text"), e?.text, 'maxlength="30000" spellcheck="false"', 5)}</div>`;
}
function snap(data, key) {
    return {
        ...(data[key + "Kind"] === "procedure" ? { kind: "procedure", symbol: data[key + "Step"].trim() } : {}),
        file: data[key + "File"].trim(),
        revision: data[key + "Revision"].trim(),
        from: Number(data[key + "From"]),
        text: data[key + "Text"],
    };
}
function editTest(written = false, source = M.primary(selected())) {
    const t = selected();
    const fields = t.key
        ? "<p>Refresh the agent draft to update imported code and configuration.</p>"
        : input("name", "Test name", t.name) +
          input("group", "Group", t.group) +
          input("config", "Configuration and limits", t.config, 'maxlength="1000"');
    const refs = t.key
        ? ""
        : snapshot(
              "legacy",
              "Source to compare",
              source ?? (written ? { kind: "procedure" } : undefined),
          ) + (source ? '<label class="tick"><input type="checkbox" name="removeSource">Remove this excerpt on save</label>' : "") +
          snapshot("target", "HardwareTest implementation", M.target(t));
    const choices = project.tests.filter((x) => x !== t);
    const deps = choices.length
        ? `<details><summary>Required setup (${t.depends.length})</summary>
 <small>Changing a required test reopens its dependent reviews.</small>
 ${choices.map((x) => `<label class="tick"><input name="setup" type="checkbox" value="${x.id}" ${t.depends.includes(x.id) ? "checked" : ""}>#${x.id} · ${esc(x.group)} / ${esc(x.name)}</label>`).join("")}</details>`
        : "";
    modal(
        "Edit test",
        fields +
            area("intent", "Expected behavior and source references", t.intent, 'maxlength="6000"') +
            deps +
            refs +
            actor("Changed by"),
        "Save changes",
        (data, form) =>
            commit({
                type: "edit",
                id: t.id,
                actor: data.actor,
                intent: data.intent,
                depends: form.getAll("setup").map(Number),
                ...(t.key
                    ? {}
                    : {
                          name: data.name,
                          group: data.group,
                          config: data.config,
                          ...(source ? { ref: source.id } : {}),
                          legacy: data.removeSource ? { file: "", revision: "", text: "" } : snap(data, "legacy"),
                          target: snap(data, "target"),
                      }),
            }),
    );
}
function testMenu() {
    const t = selected();
    modal(
        "Test actions",
        item("edit", "Edit test and setup") +
            (t.key
                ? item("import", "Refresh agent draft")
                : M.primary(t)
                  ? item("older", "Add earlier rewrite") + item("procedure", "Add written procedure")
                  : "") +
            item("flag", "Flag a question") +
            item("finding", "Record a finding") +
            item("evidence", "Record or inspect evidence") +
            (entries(t).length ? item("saved", "Edit saved entries") : "") +
            item("history", "Sources and decision history") +
            '<p class="sub">Manual code review and physical qualification are separate. Flag unavailable code or an unexplained difference before accepting a test.</p>',
    );
}
// Everything a person saved on this test that can still be corrected.
function entries(t) {
    const list = t.review ? [["review", 0, "Sign-off", t.review.actor]] : [];
    t.questions.forEach((q, i) => {
        if (q.answer) list.push(["answer", i, "Answer", q.answer + " · " + q.text]);
        else if (!q.agent) list.push(["question", i, "Question", q.owner + " · " + q.text]);
    });
    t.evidence.forEach((e, i) =>
        list.push(["evidence", i, M.title(e), e.text]),
    );
    return list;
}
function savedDialog() {
    const t = selected();
    modal(
        "Edit saved entries",
        `<p>Corrections keep the sign-off, and the history keeps the earlier wording. ${t.review ? "If the decision itself changed, reopen the review instead." : ""}</p>` +
            entries(t)
                .map(([type, index, label, text]) =>
                    button("amend", `<span><b>${esc(label)}</b><small>${esc(text)}</small></span>`, "item", type + ":" + index),
                )
                .join(""),
    );
}
function amendDialog(arg) {
    const t = selected(),
        [type, position] = arg.split(":"),
        index = Number(position);
    const q = t.questions[index],
        e = t.evidence[index];
    const signed = e && ["Finding", "Response"].includes(e.kind);
    const [title, fields] = {
        review: () => ["sign-off", input("name", "Reviewer", t.review.actor)],
        answer: () => [
            "answer",
            `<p>${esc(M.concern(q))}</p>` +
                input("name", "Answered by", q.said.name) +
                area("text", "Decision, approver and reference", q.said.answer),
        ],
        question: () => [
            "question",
            input("name", "Owner", q.owner) +
                area("text", "What needs a decision?", q.text, 'required maxlength="2000"'),
        ],
        evidence: () => [
            signed ? e.kind.toLowerCase() : "evidence",
            (signed
                ? (e.about ? `<p>About “${esc(e.about)}”</p>` : "") + input("name", "Recorded by", e.actor)
                : `<label>Basis<select name="kind">${["Mock", "Physical", "Document", "Unknown"].map((k) => option(k, k, e.kind)).join("")}</select></label>`) +
                area("text", signed ? e.kind : "Reference and observations", e.text),
        ],
    }[type]();
    const removable = type === "question" || type === "evidence";
    modal(
        "Edit " + title,
        fields +
            input("actor", "Corrected by", reviewer || t.review?.actor || "") +
            (removable
                ? `<label class="tick"><input name="withdraw" type="checkbox">Withdraw this ${title}. The history keeps a record of it.</label>`
                : ""),
        "Save correction",
        ({ withdraw, ...d }) =>
            commit({ type: "amend", id: t.id, item: type, index, ...d, ...(withdraw ? { withdraw: true } : {}) }, "note"),
    );
}
function humanAction(action, arg) {
    const t = selected();
    switch (action) {
        case "saved":
            savedDialog();
            break;
        case "amend":
            amendDialog(arg);
            break;
        case "editSource":
            return editTest(false, t.refs.find((e) => e.id === arg));
        case "procedure":
        case "older": {
            const written = action === "procedure";
            if (written && !M.primary(t)) return editTest(true);
            modal(
                written ? "Add written procedure" : "Add earlier rewrite",
                snapshot("extra", "Additional reference", written ? { kind: "procedure" } : undefined) + actor("Added by"),
                "Add reference",
                (d) => commit({ type: "older", id: t.id, ...snap(d, "extra"), actor: d.actor }),
            );
            break;
        }
        case "flag":
            modal(
                "Flag a question",
                input("owner", "Owner") +
                    area("text", "What needs a decision?", "", 'required maxlength="2000"') +
                    actor("Raised by"),
                "Save question",
                (d) => commit({ type: "flag", id: t.id, ...d }),
            );
            break;
        case "respond": {
            const note = t.notes[Number(arg)];
            modal(
                "Respond to this note",
                `<p><b>${esc(note.title)}</b></p>${note.ask ? "<p>" + esc(note.ask) + "</p>" : ""}` +
                    actor() +
                    area("text", "Response") +
                    '<p class="sub">This is saved with the note and in the audit export. It does not block the test or change a sign-off. If someone else must decide, flag a question instead.</p>',
                "Save response",
                (d) => commit({ type: "evidence", kind: "Response", id: t.id, note: Number(arg), ...d }, "note"),
            );
            break;
        }
        case "resolve": {
            // The button on a note answers that note. The main one takes the next in line.
            const q = arg ? t.questions[Number(arg)] : pending(t)[0];
            modal(
                "Resolve question",
                `<p>${esc(M.concern(q))}</p><small>Owner · ${esc(q.owner)}</small>` +
                    actor() +
                    area("answer", "Decision, approver and reference", q.said?.answer) +
                    (q.said
                        ? `<p class="sub">Filled in from the earlier answer by ${esc(q.said.name)}. Check that it still holds.</p>`
                        : "") +
                    '<p class="sub">This records one answer. Review each implementation separately.</p>',
                "Save decision",
                (d) => commit({ type: "resolve", id: t.id, index: t.questions.indexOf(q), ...d }, arg ? "note" : "stay"),
            );
            break;
        }
        case "review": {
            const signed = [M.primary, M.target].map((side) => M.covered(t, side));
            const written = M.primary(t).kind === "procedure";
            modal(
                written ? "Confirm procedure review" : "Confirm code review",
                `<p><b>${esc(t.name)}</b> · r${t.rev}</p>
   ${signed
       .map(
           (refs) =>
               `<p><b>${esc(refs[0].label)}</b> @ ${esc(refs[0].revision)}</p><ul class="signed">${refs
                   .map((e) => `<li>${esc([e.file, e.symbol, M.where(e)].filter(Boolean).join(" · "))}</li>`)
                   .join("")}</ul>`,
       )
       .join("")}
   ${
       M.unanswered(t).length
           ? `<p class="problem">The agent asked for clarification that nobody has given. You can still sign off.</p><ul class="asks">${M.unanswered(t)
                 .map((n) => `<li>${esc(n.ask)}</li>`)
                 .join("")}</ul>`
           : ""
   }
   <p>I reviewed the implementation, configuration, failure behavior and required outputs${written ? " against the written procedure" : ""} for this test.</p>` +
                    actor(),
                "Confirm review",
                (d) =>
                    commit(
                        { type: "review", id: t.id, excerpts: signed.flat().map((e) => e.id), ...d },
                        "advance",
                    ),
            );
            break;
        }
        case "reopen":
            modal(
                "Reopen review?",
                "<p>Use this when the decision changed. You will recheck this test and all tests that depend on it. Earlier answers are filled in for you to confirm. To fix a name or wording, choose Edit review instead.</p>" +
                    actor("Reopened by"),
                "Reopen",
                (d) => commit({ type: "reopen", id: t.id, ...d }),
            );
            break;
        case "finding":
            modal(
                "Record a finding",
                '<p>Document something for the audit. A finding does not block the test. Flag a question instead when someone must decide.</p>' +
                    actor() +
                    area("text", "Finding"),
                "Save finding",
                (d) => commit({ type: "evidence", kind: "Finding", id: t.id, ...d }),
            );
            break;
        case "evidence":
            modal(
                "Findings and evidence",
                unattached(t)
                    .map(
                        (e, i) =>
                            `<div class="between card"><p><b>${e.rev === t.rev ? "" : "Previous · "}${esc(e.kind)}${e.actor ? " by " + esc(e.actor) : ""} · r${e.rev}</b>${e.about ? "<small>About “" + esc(e.about) + "”</small>" : ""}${e.corrected ? "<small>Corrected by " + esc(e.corrected) + "</small>" : ""}<br>${esc(e.text)}</p>${button("amend", "Edit", "link", "evidence:" + t.evidence.indexOf(e), `aria-label="Edit ${["Finding", "Response"].includes(e.kind) ? e.kind.toLowerCase() : "evidence"} ${i + 1}"`)}</div>`,
                    )
                    .join("") +
                    '<p class="sub">Record a run ID, artifact path or document reference. Raise a question separately for discrepancies. Evidence alone never marks a test reviewed.</p>' +
                    '<label>Basis<select name="kind"><option>Mock</option><option>Physical</option><option>Document</option><option>Unknown</option></select></label>' +
                    area("text", "Reference and observations") +
                    actor("Added by"),
                "Add reference",
                (d) => commit({ type: "evidence", id: t.id, ...d }),
            );
            break;
        case "history":
            modal(
                "Sources and decision history",
                t.refs
                    .map((e) => item("ref", (e === M.primary(t) ? "Primary · " : "") + M.short(e), e.id))
                    .join("") +
                    t.history
                        .slice()
                        .reverse()
                        .map(
                            (h) =>
                                `<div class="card"><small>${esc(h.at)} · r${h.rev}</small><p>${esc(h.message)}</p></div>`,
                        )
                        .join(""),
            );
            break;
    }
}
function refDialog(id) {
    const t = selected(),
        e = t.refs.find((x) => x.id === id);
    const canPin =
        e.role === "legacy" &&
        !M.covered(t, M.primary).includes(e) &&
        t.refs.find((x) => M.versionOf(x) === M.versionOf(e)) === e;
    modal(
        "Source details",
        `<p><b>${esc(M.short(e))}</b></p><p>${e.kind === "procedure" ? "Written procedure" : esc(e.symbol || "Manual excerpt")}</p>
 ${e.sha256 ? '<p>File SHA-256</p><p class="sub">' + esc(e.sha256) + '</p><p class="sub">Supplied by ' + esc(t.generator) + ". Use the extractor to verify the original file.</p>" : ""}
 ${!t.key && e.role === "legacy" ? item("editSource", "Edit or remove excerpt", e.id) : ""}
 ${canPin ? "<p>Changing the primary reopens affected reviews. Original citations stay attached to their sources.</p>" + actor("Changed by") : ""}`,
        canPin ? "Make primary" : "",
        (d) => commit({ type: "primary", id: t.id, ref: id, ...d }),
    );
}
function chosenFile() {
    return '<label>JSON file<input name="file" type="file" accept=".json,application/json" required></label>';
}
async function readChosen(file) {
    // Each project is still held to its own 24 MiB limit when it is loaded.
    if (file.size > C.maxBytes) throw Error("File too large. Limit is 200 MiB.");
    return reviewFiles.open(new Uint8Array(await file.arrayBuffer()), M.readable);
}
async function openDraft(data, name = "") {
    const p = M.project(name.trim() || data.project || "Imported draft");
    M.apply(p, { type: "import", data });
    if (await newProject(p)) toast("Opened as a new project");
}
function openDialog() {
    modal(
        "Open a review file",
        `<p>Choose a collection file, an agent draft or a project backup.</p>${chosenFile()}
 ${input("name", "Project name for a draft (optional)", "", 'maxlength="170"')}`,
        "Open",
        async ({ file, name }) => {
            const { kind, data } = await readChosen(file);
            if (kind === "collection") await openCollectionFile(file.name, data);
            else if (kind === "backup") restoreDialog(data);
            else await openDraft(data, name);
        },
    );
}
function restoreDialog(data) {
    // A backup carries human approvals. Opening one always needs its own confirmation.
    const restored = M.replay(data);
    const reviewed = count(restored.tests);
    modal(
        "Restore trusted backup",
        `<p><b>${esc(restored.name)}</b> · ${reviewed} of ${restored.tests.length} reviewed</p>
 <p>This backup includes recorded human decisions. Only restore it if you trust who sent it. It opens as a separate copy.</p>`,
        "Restore as copy",
        async () => {
            // The longer name must not make a backup too large that fits without it.
            const copy = { ...restored, name: reviewFiles.copyName(restored.name, 170) };
            await newProject(C.projectSize(copy) > M.maxBytes ? restored : copy);
        },
    );
}
function importDialog() {
    // Keep someone's own tests out of the example unless they ask for that.
    const into = isExample() && !view.id ? "new" : "current";
    modal(
        "Import agent draft",
        `<p>Adding to this project updates tests with matching project and test IDs. Changed tests and their dependents reopen. Tests absent from the draft stay.</p>
 ${chosenFile()}<label>Open in<select name="into">${option("current", "This project · " + currentSuiteTitle(), into)}${option("new", "A new project", into)}</select></label>`,
        "Import draft",
        async ({ file, into }) => {
            const { kind, data } = await readChosen(file);
            if (kind === "collection") await openCollectionFile(file.name, data);
            else if (kind === "backup") restoreDialog(data);
            else if (into === "new") await openDraft(data);
            else await commit({ type: "import", data }, "list");
        },
    );
}
// Identify same-name downloads without replaying every saved project.
function projectInfo({ id, data, updated }) {
    const draft = Array.isArray(data.events) && data.events.find((e) => e?.cmd?.type === "import")?.cmd.data?.project;
    const info = (typeof draft === "string" ? "Draft ID · " + draft + " · " : "") + "Last saved " + new Date(updated).toLocaleString();
    return info + " [" + id + "]";
}
function projectChoice(x) {
    return `<label class="tick"><input type="checkbox" name="project" value="${esc(x.id)}"><span>${esc(x.data.name)}<small>${x.id === projectId ? "Open now · " : ""}${esc(projectInfo(x))}</small></span></label>`;
}
async function deleteDialog(id) {
    const saved = offline ? { data: project } : await store.read(id);
    if (!saved) throw Error("Project unavailable. Reopen Projects to see the current list.");
    modal(
        "Delete project?",
        `<p><b>${esc(saved.data.name)}</b>${offline ? "" : `<small>${esc(projectInfo(saved))}</small>`}</p>
 <p>This removes its tests, code and review decisions from this browser. It cannot be undone. To keep a copy, cancel and use Export while the project is open.</p>`,
        "Delete project",
        async () => {
            if (!offline) {
                await store.save([{ id, expected: saved.version, data: null }]);
                store.forget(id);
            }
            await refreshAfterDelete(id === projectId, "Project deleted");
        },
    );
}
// Projects outside every collection. Some were left by a deleted collection and
// some were always separate, so the reviewer picks and nothing starts selected.
async function cleanDialog() {
    const saved = (await loose()).sort((a, b) => a.data.name.localeCompare(b.data.name));
    const worked = (x) => x.data.events.some((e) => e.cmd.type !== "import");
    const group = (title, list) =>
        list.length
            ? `<fieldset><label class="tick"><input type="checkbox" data-all>${title} (${list.length})</label>${list
                  .map(projectChoice)
                  .join("")}</fieldset>`
            : "";
    modal(
        "Clean up projects",
        "<p>These projects are not in any collection. Deleting or changing a collection can leave them behind. Select the ones you no longer need.</p>" +
            group(
                "Drafts without review work",
                saved.filter((x) => !worked(x)),
            ) +
            group("With review work or edits", saved.filter(worked)),
        "Delete selected",
        (_, form) => {
            const ids = new Set(form.getAll("project"));
            const chosen = saved.filter((x) => ids.has(x.id));
            if (!chosen.length) throw Error("Select at least one project.");
            const kept = chosen.filter(worked);
            modal(
                "Delete " + plural(chosen.length, "project") + "?",
                `<p>This cannot be undone.${kept.length ? ` <b>${kept.length} of them ${kept.length === 1 ? "has" : "have"} review work or edits:</b>` : " None of them has review work."}</p>` +
                    chosen.map((x) => `<div class="card">${esc(x.data.name)}<small>${worked(x) ? "With review work or edits · " : ""}${esc(projectInfo(x))}</small></div>`).join(""),
                "Delete",
                async () => {
                    await store.save(chosen.map((x) => ({ id: x.id, expected: x.version, data: null })));
                    for (const x of chosen) store.forget(x.id);
                    await refreshAfterDelete(chosen.some((x) => x.id === projectId), plural(chosen.length, "project") + " deleted");
                },
            );
        },
    );
}
// Once a write commits, a failed refresh must never offer the write
// again. The retry reads the latest version, including other tabs' edits.
function refreshAfterDelete(current, message) {
    return refreshAfterCommit(message, message, "Refresh Projects", current ? welcome : projectMenu, () => toast(message));
}
function refreshAfterSave(name, title, retry, refresh, done, saved = true) {
    return refreshAfterCommit("Saved “" + name + "”", title, retry, refresh, done, saved);
}
async function refreshAfterCommit(message, title, retry, refresh, done, saved = true) {
    try {
        await refresh();
    } catch (err) {
        if (!saved) throw err;
        return modal(title, "<p>" + esc(message) + " but could not refresh the view. " +
            esc(err.message) + "</p>", retry, async () => {
                await refresh();
                done?.();
            });
    }
    done?.();
}
async function renameDialog(id) {
    const saved = await store.read(id);
    if (!saved) throw Error("Project unavailable. Reopen Projects to see the current list.");
    modal(
        "Rename project",
        input("name", "Project name", saved.data.name) + `<small>${esc(projectInfo(saved))}</small>`,
        "Rename",
        async ({ name }) => {
            const data = { ...saved.data, name: M.project(name).name };
            const marker = Object.hasOwn(data, "level") ? 0 : M.versionBytes;
            if (M.size(data) + marker > M.maxBytes) throw Error("Project limit reached. Choose a shorter name.");
            await store.save([{ id, expected: saved.version, data, alone: true }]);
            await refreshAfterSave(data.name, "Project renamed", "Refresh Projects", async () => {
                if (id === projectId) await loadProject(id);
                await projectMenu();
            }, () => toast("Project renamed"));
        },
    );
}
function exportDialog() {
    modal(
        "Export project",
        `<p>Backup includes source excerpts, review history and evidence notes. Keep it in an approved location.</p>
 ${item("backup", "Download project backup · JSON")}
 ${item("workbook", "Download Excel workbook")}
 ${item("handoff", "Download full checklist handoff · Text")}
 <p class="sub">Handoff includes all tests, questions and references, including hidden rows. It omits code excerpts.</p>`,
    );
}
const savedRow = (open, kind, name, id) =>
    `<div class="saved">${open}${glyph("rename" + kind, "rename", "Rename " + esc(name), id)}${glyph("delete" + kind, "trash", "Delete " + esc(name), id)}</div>`;
async function projectMenu() {
    const all = offline ? [] : await store.read();
    const saved = await loose(all);
    const groups = all.filter((x) => x.kind);
    const seen = new Set(), duplicate = new Set();
    for (const x of [...groups, ...saved]) {
        const name = C.displayedName(x.data.name);
        if (seen.has(name)) duplicate.add(name);
        seen.add(name);
    }
    const needsId = (x) => duplicate.has(C.displayedName(x.data.name));
    const updated = new Map(all.map((x) => [x.id, x.updated]));
    // A sign-off updates the project without changing the collection record.
    const collectionRow = (x) => {
        const { name, id, suites } = x.data;
        const latest = suites.reduce((at, s) => updated.get(s.project) > at ? updated.get(s.project) : at, x.updated);
        const title = needsId(x) ? name + " [" + id + "]" : name;
        const activity = needsId(x) ? " · Last saved " + new Date(latest).toLocaleString() : "";
        return savedRow(item("collection", title + " · " + plural(suites.length, "suite") + activity, id), "collection", title, id);
    };
    modal(
        "Projects",
        item("create", "New project") +
            item("newcollection", "New collection") +
            item("openfile", "Open a file") +
            item("example", "Open a new example") +
            (groups.length ? '<p class="sub">Collections in this browser</p>' : "") +
            groups
                .sort((a, b) => b.updated.localeCompare(a.updated))
                .map(collectionRow)
                .join("") +
            (saved.length
                ? `<div class="between"><p class="sub">Projects in this browser</p>${button("clean", "Clean up", "link")}</div>`
                : "") +
            saved
                .sort((a, b) => b.updated.localeCompare(a.updated))
                .map((x) =>
                    savedRow(
                        item("switch", x.data.name + " · " + (needsId(x) ? projectInfo(x) : new Date(x.updated).toLocaleString()), x.id),
                        "",
                        needsId(x) ? x.data.name + " [" + x.id + "]" : x.data.name,
                        x.id,
                    ),
                )
                .join("") +
            '<p class="sub">Back up projects before clearing site data, switching browsers or moving this app.</p>' +
            release(),
    );
}
