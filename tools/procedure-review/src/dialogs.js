function modal(title, body, submit = "", handler = null) {
    onForm = handler;
    dialog.innerHTML = `<div class="between"><h2 id="dialogTitle">${esc(title)}</h2>${glyph("close", "close", "Close dialog")}</div>
 <form><div>${body}</div><div role="alert" class="dialogError"></div>
 ${submit ? '<div class="actions">' + button("close", "Cancel") + '<button type="submit" class="primary">' + esc(submit) + "</button></div>" : ""}</form>`;
    if (!dialog.open) dialog.showModal();
    dialog.scrollTop = 0;
    const first = dialog.querySelector("input:not([type=file]),textarea,button.item");
    if (first) first.focus({ preventScroll: true });
}
function input(name, label, value = "", attrs = 'required maxlength="180"') {
    return `<label>${label}<input name="${name}" value="${esc(value)}" ${attrs}></label>`;
}
function area(name, label, value = "", attrs = 'required maxlength="3000"', rows = 3) {
    // The HTML parser consumes the first LF immediately inside a textarea.
    return `<label>${label}<textarea name="${name}" rows="${rows}" ${attrs}>\n${esc(value)}</textarea></label>`;
}
const item = (action, label, arg = "") => button(action, esc(label), "item", arg);
const actor = () => input("actor", "Reviewer", reviewer);
function snapshot(key, label, e) {
    return `<h3>${label}</h3>${input(key + "File", "File and symbol", e?.file, 'maxlength="300"')}
 <div class="cols">${input(key + "Revision", "Revision", e?.revision, 'maxlength="180"')}
 ${input(key + "From", "First line", e?.from || 1, 'type="number" required min="1" max="10000000"')}</div>
 ${area(key + "Text", "Code excerpt", e?.text, 'maxlength="30000" spellcheck="false"', 5)}`;
}
function snap(data, key) {
    return {
        file: data[key + "File"].trim(),
        revision: data[key + "Revision"].trim(),
        from: Number(data[key + "From"]),
        text: data[key + "Text"],
    };
}
function editTest() {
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
              "Legacy source",
              t.refs.find((e) => e.id === "legacy"),
          ) + snapshot("target", "HardwareTest implementation", M.target(t));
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
            refs,
        "Save changes",
        (data, form) =>
            commit({
                type: "edit",
                id: t.id,
                intent: data.intent,
                depends: form.getAll("setup").map(Number),
                ...(t.key
                    ? {}
                    : {
                          name: data.name,
                          group: data.group,
                          config: data.config,
                          legacy: snap(data, "legacy"),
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
                  ? item("older", "Add earlier rewrite")
                  : "") +
            item("flag", "Flag a question") +
            item("evidence", "Record or inspect evidence") +
            item("history", "Sources and decision history") +
            '<p class="sub">Manual code review and physical qualification are separate. Flag unavailable code or an unexplained difference before accepting a test.</p>',
    );
}
function humanAction(action) {
    const t = selected();
    switch (action) {
        case "older":
            modal("Add earlier rewrite", snapshot("extra", "Additional reference"), "Add reference", (d) =>
                commit({ type: "older", id: t.id, ...snap(d, "extra") }),
            );
            break;
        case "flag":
            modal(
                "Flag a question",
                input("owner", "Owner") +
                    area("text", "What needs a decision?", "", 'required maxlength="2000"'),
                "Save question",
                (d) => commit({ type: "flag", id: t.id, ...d }),
            );
            break;
        case "resolve": {
            const q = pending(t)[0];
            modal(
                "Resolve question",
                `<p>${esc(M.concern(q))}</p><small>Owner · ${esc(q.owner)}</small>` +
                    actor() +
                    area("answer", "Decision, approver and reference") +
                    '<p class="sub">This records one answer. Review each implementation separately.</p>',
                "Save decision",
                (d) => commit({ type: "resolve", id: t.id, index: t.questions.indexOf(q), ...d }),
            );
            break;
        }
        case "review":
            modal(
                "Confirm code review",
                `<p><b>${esc(t.name)}</b> · r${t.rev}</p>
   <p>${esc(M.short(M.primary(t)))}<br>→ ${esc(M.short(M.target(t)))}</p>
   <p>I reviewed the implementation, configuration, failure behavior and required outputs for this test.</p>` +
                    actor(),
                "Confirm review",
                (d) => commit({ type: "review", id: t.id, ...d }, "advance"),
            );
            break;
        case "reopen":
            modal(
                "Reopen review?",
                "<p>Recheck this test and all tests that depend on it. Previous answers remain in history.</p>",
                "Reopen",
                () => commit({ type: "reopen", id: t.id }),
            );
            break;
        case "evidence":
            modal(
                "Evidence references",
                t.evidence
                    .map(
                        (e) =>
                            `<p><b>${e.rev === t.rev ? "" : "Previous · "}${esc(e.kind)} · r${e.rev}</b><br>${esc(e.text)}</p>`,
                    )
                    .join("") +
                    '<p class="sub">Record a run ID, artifact path or document reference. Raise a question separately for discrepancies. Evidence alone never marks a test reviewed.</p>' +
                    '<label>Basis<select name="kind"><option>Mock</option><option>Physical</option><option>Document</option><option>Unknown</option></select></label>' +
                    area("text", "Reference and observations"),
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
        e.role === "legacy" && e !== M.primary(t) && t.refs.find((x) => x.source === e.source) === e;
    modal(
        "Source details",
        `<p><b>${esc(M.short(e))}</b></p><p>${esc(e.symbol || "Manual excerpt")}</p>
 ${e.sha256 ? '<p>File SHA-256</p><p class="sub">' + esc(e.sha256) + '</p><p class="sub">Supplied by ' + esc(t.generator) + ". Use the extractor to verify the original file.</p>" : ""}
 ${canPin ? "<p>Changing the primary reopens affected reviews. Original citations stay attached to their sources.</p>" : ""}`,
        canPin ? "Make primary" : "",
        () => commit({ type: "primary", id: t.id, ref: id }),
    );
}
function importDialog(backup = false) {
    const title = backup ? "Restore trusted backup" : "Import agent draft";
    const copy = backup
        ? "Only open a project from a trusted reviewer. A backup includes recorded human decisions. It will open as a separate copy."
        : "Choose a procedure-review/1 JSON file. Matching project and test IDs update existing drafts. Changed tests and dependents reopen. Tests absent from this import stay in the project.";
    modal(
        title,
        `<p>${copy}</p><label>JSON file<input name="file" type="file" accept=".json,application/json" required></label>`,
        backup ? "Restore as copy" : "Import draft",
        async ({ file }) => {
            if (file.size > (backup ? M.maxBytes : 4194304))
                throw Error("File too large. Limit is " + (backup ? "24" : "4") + " MiB.");
            const data = JSON.parse(
                new TextDecoder("utf-8", { fatal: true }).decode(await file.arrayBuffer()),
            );
            if (backup) {
                const restored = M.replay(data);
                restored.name = restored.name.slice(0, 170) + " (copy)";
                await newProject(restored);
            } else {
                if (data.format !== "procedure-review/1")
                    throw Error("Select an agent draft. Use Projects to restore a trusted backup.");
                await commit({ type: "import", data }, "list");
            }
        },
    );
}
function exportDialog() {
    modal(
        "Export project",
        `<p>Backup includes source excerpts, review history and evidence notes. Keep it in an approved location.</p>
 ${item("backup", "Download project backup · JSON")}
 ${item("handoff", "Download full checklist handoff · Text")}
 <p class="sub">Handoff includes all tests, questions and references, including hidden rows. It omits code excerpts.</p>`,
    );
}
async function projectMenu() {
    const saved = offline ? [] : await store.read();
    modal(
        "Projects",
        item("create", "New project") +
            item("restore", "Restore trusted backup") +
            item("example", "Open a new example") +
            (saved.length ? '<p class="sub">Stored in this browser</p>' : "") +
            saved
                .sort((a, b) => b.updated.localeCompare(a.updated))
                .map((x) =>
                    item("switch", x.data.name + " · " + new Date(x.updated).toLocaleString(), x.id),
                )
                .join("") +
            '<p class="sub">Back up projects before clearing site data, switching browsers or moving this app.</p>',
    );
}
