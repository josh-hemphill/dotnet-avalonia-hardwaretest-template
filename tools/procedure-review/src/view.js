const M = createModel(validateReview, schema);
const main = document.querySelector("main"),
    dialog = document.querySelector("dialog");
const esc = (v) =>
    String(v ?? "")
        .replaceAll("&", "&amp;")
        .replaceAll("<", "&lt;")
        .replaceAll(">", "&gt;")
        .replaceAll('"', "&quot;")
        .replaceAll("'", "&#39;");
const icons = {
    left: "M19 12H5m6-6-6 6 6 6",
    right: "M5 12h14m-6-6 6 6-6 6",
    next: "m9 6 6 6-6 6",
    down: "m6 9 6 6 6-6",
    add: "M12 5v14M5 12h14",
    close: "m6 6 12 12M6 18 18 6",
    search: "M17 10a7 7 0 1 1-14 0 7 7 0 1 1 14 0m-2 5 6 6",
    more: "M5 12h.1m6.9 0h.1m6.9 0h.1",
    note: "M6 3h9l4 4v14H6zM9 11h7m-7 4h7",
    trash: "M4 7h16M10 11v6m4-6v6M6 7l1 13h10l1-13M9 7V4h6v3",
    save: "M5 12l4 4L19 6",
    download: "M4 15v5h16v-5M12 3v12m-5-5 5 5 5-5",
    upload: "M4 15v5h16v-5M12 15V3m-5 5 5-5 5 5",
    pending: "M21 12a9 9 0 1 1-18 0 9 9 0 1 1 18 0",
    done: "M21 12a9 9 0 1 1-18 0 9 9 0 1 1 18 0m-13 0 3 3 5-6",
    again: "M4 9a8 8 0 1 1 1 8M4 4v5h5",
    block: "M21 12a9 9 0 1 1-18 0 9 9 0 1 1 18 0m-9-4v5m0 3h.01",
};
function icon(name) {
    return `<svg aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="${name === "more" ? 4 : 1.8}" stroke-linecap="round" stroke-linejoin="round"><path d="${icons[name]}"/></svg>`;
}
function button(action, label, cls = "", arg = "", attrs = "") {
    return `<button type="button" class="${cls}" data-action="${action}" data-arg="${esc(arg)}" ${attrs}>${label}</button>`;
}
const glyph = (action, name, title, arg = "", disabled = false) =>
    button(
        action,
        icon(name),
        "square",
        arg,
        `aria-label="${title}" title="${title}" ${disabled ? "disabled" : ""}`,
    );
const option = (value, label, pick) =>
    `<option value="${esc(value)}" ${value === pick ? "selected" : ""}>${esc(label)}</option>`;
const states = {
    "To review": "pending",
    Blocked: "block",
    Recheck: "again",
    "Awaiting code": "pending",
    Reviewed: "done",
};
const status = (t) => M.status(project, t);
const selected = () => M.get(project, view.id);
const pending = (t) => t.questions.filter((q) => !q.answer);
function listed() {
    const groups = new Map();
    for (const t of project.tests) {
        if (!groups.has(t.group)) groups.set(t.group, []);
        groups.get(t.group).push(t);
    }
    return groups;
}
function matches(t) {
    const contents = [
        t.name,
        t.group,
        t.key,
        t.config,
        t.intent,
        ...t.questions.flatMap((q) => [q.owner, q.text]),
    ];
    return (
        (!view.filter || status(t) === view.filter) &&
        contents.join(" ").toLowerCase().includes(view.search.trim().toLowerCase())
    );
}
function scope() {
    const all = [...listed().values()].flat();
    return view.id && !matches(selected()) ? all : all.filter(matches);
}
function count(rows) {
    return rows.filter((t) => t.review).length;
}
function row(t) {
    const state = status(t),
        style = states[state];
    const note = M.blocked(project, t) || t.reason || t.config;
    return button(
        "open",
        `<span class="mark ${style}">${icon(style)}</span><span>${esc(t.name)}<small class="${style === "block" ? "problem" : ""}">${esc(note.length > 145 ? note.slice(0, 142) + "…" : note)}</small></span><span class="tag ${style}">${state}</span>${icon("next")}`,
        "row",
        t.id,
    );
}
function rows() {
    const parts = [];
    let total = 0;
    for (const [group, groupTests] of listed()) {
        const visible = groupTests.filter(matches);
        if (!visible.length) continue;
        total += visible.length;
        parts.push(
            `<details class="group" data-group="${esc(group)}" ${view.closed.includes(group) && !view.search ? "" : "open"}><summary>${esc(group)}<small>${count(groupTests)} / ${groupTests.length} reviewed</small></summary>${visible.map(row).join("")}</details>`,
        );
    }
    document.querySelector("#list").innerHTML =
        parts.join("") ||
        `<div class="empty"><h2>No matching tests</h2>${button("reset", "Clear filters", "link")}</div>`;
    document.querySelector("#showing").textContent = "Showing " + total + " of " + project.tests.length;
    document.querySelector('[data-action="resume"]').disabled = !total;
}
const brand = `<svg aria-hidden="true" viewBox="0 0 32 32"><rect width="32" height="32" rx="8" fill="#006b60"/><path d="M7 10l2 2 4-5m-6 13 2 2 4-5M17 10h8m-8 10h8" stroke="white" stroke-width="2" fill="none" stroke-linecap="round"/></svg>`;
const isExample = () =>
    project.name === exampleName && project.events[0]?.cmd.data?.project === example.project;
function startPage(saved) {
    main.innerHTML = `<header class="mast"><div class="between"><div class="brand flex">${brand}Procedure Review</div></div></header>
 <div class="page"><div class="title"><h1>Start a review</h1></div>
 <div class="start">${[
     ["create", "New project", "Paste test names, then add the code for each one."],
     ["newcollection", "New collection", "Track progress across several test suites."],
     ["openfile", "Open a file", "Load a collection, an agent draft or a backup."],
     ["example", "Explore the example", "See how a comparison works. You can delete it at any time."],
 ]
     .map(([action, label, text]) =>
         button(action, `<span><b>${label}</b><small>${text}</small></span>${icon("next")}`, "choice"),
     )
     .join("")}</div>
 ${saved ? button("projects", "Open saved work (" + saved + ")" + icon("right"), "link") : ""}</div>`;
}
function checklist() {
    const all = project.tests,
        n = all.length,
        done = count(all);
    main.innerHTML = `<header class="mast"><div class="between"><div class="brand flex">${brand}Procedure Review</div>
 <div class="actions"><small>${icon("save")}${offline ? "File mode" : "Saved locally"}</small>
 ${button("projects", "Projects" + icon("down"), "quiet")}${button("export", icon("download") + "Export", "quiet")}</div></div></header>
 <div class="page">${
     isExample()
         ? `<div class="between sample"><span>This is a synthetic example. Your own work goes in a separate project.</span><div class="actions">${button("create", "New project")}${button("openfile", "Open a file")}${button("delete", "Delete example", "", projectId)}</div></div>`
         : ""
 }<div class="between title"><div>${audit ? button("collection", icon("left") + esc(audit.data.name), "link", audit.data.id) : '<div class="caption">Migration checklist</div>'}<h1>${esc(suiteName())}</h1></div>
 <div class="actions">${button("import", icon("upload") + "Import agent draft")}${button("add", icon("add") + "Add tests", "primary")}</div></div>
 ${
     n
         ? `<div class="between metrics"><div class="flex"><b>${done} of ${n} reviewed</b>${Object.keys(
               states,
           )
               .filter((s) => s !== "Reviewed" && all.some((t) => status(t) === s))
               .map(
                   (s) =>
                       "<span>· " +
                       all.filter((t) => status(t) === s).length +
                       " " +
                       s.toLowerCase() +
                       "</span>",
               )
               .join("")}</div>${button("resume", "Resume review " + icon("right"), "link")}</div>
 <div class="meter"><span style="width:${(100 * done) / n}%"></span></div>
 <div class="between filters"><div class="flex"><label class="search">${icon("search")}<input type="search" id="search" placeholder="Find a test or group" aria-label="Find a test or group" value="${esc(view.search)}"></label>
 <select aria-label="Review status" id="filter">${option("", "All statuses", view.filter)}${Object.keys(
     states,
 )
     .map((s) => option(s, s, view.filter))
     .join("")}</select></div><small id="showing"></small></div><div id="list"></div>`
         : `<div class="empty"><h2>Start with the test names</h2><p>Paste a suite from your procedure. Add the code and references as you go.</p>${button("add", "Paste test names", "primary")}</div>`
 }
 <small>Review tracks human decisions for listed tests. Verify station behavior separately.</small></div>`;
    if (n) rows();
}
function codePane(t, e, note, detail = false) {
    if (!e)
        return `<article><header><b>HardwareTest</b></header><div class="missing">No implementation supplied.</div></article>`;
    const citations = note?.citations.filter((c) => c.excerpt === e.id) || [];
    const fileLabel = t.refs.some((ref) => ref !== e && ref.source === e.source && ref.file === e.file)
        ? e.file + " · L" + e.from + "–" + e.to
        : e.file;
    const lines = e.text
        .split("\n")
        .map((line, i) => {
            const number = e.from + i;
            const hit = citations.find((c) => number >= c.from && number <= c.to);
            const chosen = jump?.excerpt === e.id && number >= jump.from && number <= jump.to;
            return `<span data-line="${number}" class="line ${hit ? "lit" : ""} ${chosen ? "chosen" : ""}"><i>${number}</i><span>${esc(line || " ")}</span></span>`;
        })
        .join("");
    return `<article data-ref="${esc(e.id)}"><header>${button("ref", "<b>" + esc(e.label) + "</b><small>" + esc(fileLabel) + "</small>", "quiet file", e.id, 'title="' + esc(M.short(e)) + '"')}
 ${detail ? glyph("hide", "close", "Hide additional source") : ""}</header><pre tabindex="0" aria-label="${esc(e.label)} code">${lines}</pre></article>`;
}
function explain(t, n) {
    if (!n) return "";
    const many = t.notes.length > 1;
    return `<div class="between"><span class="caption">Agent ${esc(n.kind)}</span>
 ${many ? `<div class="flex">${glyph("prevNote", "left", "Previous note")}<small>${noteIndex + 1} of ${t.notes.length}</small>${glyph("nextNote", "right", "Next note")}</div>` : ""}</div>
 <h2>${esc(n.title)}</h2><p>${esc(n.explanation)}</p><details id="explain" ${expanded ? "open" : ""}><summary>Evidence and next steps</summary>
 <p><b>Why it matters</b> · ${esc(n.impact)}</p><p><b>Check next</b> · ${esc(n.next)}</p><div class="flex cites">
 ${n.citations
     .map((c, i) => {
         const e = t.refs.find((e) => e.id === c.excerpt);
         return button(
             "cite",
             esc(e.label) + " · L" + c.from + (c.to !== c.from ? "–" + c.to : ""),
             "link",
             i,
             'title="' + esc(M.short(e)) + '"',
         );
     })
     .join(
         "",
     )}</div><small>${esc(t.generator)} · Verify against the full implementation.</small></details>`;
}
function reader() {
    const t = selected(),
        order = scope(),
        idx = order.indexOf(t);
    const left = M.primary(t),
        right = M.target(t),
        n = t.notes[noteIndex];
    const choices = t.refs.filter((e) => e !== left && e !== right);
    const other = choices.find((e) => e.id === peek);
    const why = M.blocked(project, t),
        open = pending(t),
        progress = status(t);
    let action = button("review", "Mark reviewed & next", "primary");
    if (t.review) action = button("reopen", "Reopen review");
    else if (open.length)
        action = button(
            "resolve",
            "Resolve " + (open.length === 1 ? "question" : open.length + " questions"),
            "primary",
        );
    else if (why)
        action = button(
            "open",
            "Review setup",
            "primary",
            t.depends.find((id) => !M.get(project, id).review),
        );
    else if (!left || !right)
        action = t.key ? button("import", "Refresh draft") : button("edit", "Add code", "primary");

    const nav = `<nav class="between">${button("back", icon("left") + "Checklist", "quiet")}
 <div class="flex"><small>${idx + 1} of ${order.length}${order.length !== project.tests.length ? " filtered" : ""}</small>
 ${glyph("open", "left", "Previous test", order[idx - 1]?.id, idx < 1)}${glyph("open", "right", "Next test", order[idx + 1]?.id, idx === order.length - 1)}
 ${glyph("more", "more", "Test actions")}</div></nav>`;
    main.innerHTML = `<div class="reader">${nav}
 <div class="between subject"><div><h1>${esc(t.name)}</h1><small>${esc([t.group, t.config].filter(Boolean).join("　/　"))}</small></div>
 ${
     choices.length
         ? `<select id="compare" aria-label="Compare source">${option("", other ? "Primary + target" : "+ Compare source", peek)}
 ${choices.map((e) => option(e.id, e.label + " · " + (e.symbol || e.file), peek)).join("")}</select>`
         : ""
 }</div>
 <div class="panes ${other ? "three" : ""}">
 ${left ? codePane(t, left, n) : '<article><header><b>Legacy source</b></header><div class="missing">Add a reference and code when available.</div></article>'}
 ${other ? codePane(t, other, n, true) : ""}${codePane(t, right, n)}</div>
 <div class="context">${explain(t, n)}
 ${t.intent ? "<p><b>Expected behavior</b> · " + esc(t.intent) + "</p>" : ""}
 ${why && why !== n?.title ? '<p class="problem">' + esc(why) + "</p>" : ""}
 ${t.reason && !t.review ? '<p class="problem">' + esc(t.reason) + "</p>" : ""}
 ${t.depends.map((id) => button("open", "Setup · " + esc(M.get(project, id).name) + " →", "link", id)).join(" ")}
 ${
     t.questions.some((q) => q.answer)
         ? "<details><summary>Review decisions</summary>" +
           t.questions
               .filter((q) => q.answer)
               .map((q) => "<p><b>" + esc(M.concern(q)) + "</b><br>" + esc(q.answer) + "</p>")
               .join("") +
           "</details>"
         : ""
 }
 ${t.evidence.length ? button("evidence", plural(t.evidence.length, "finding or evidence entry", "findings and evidence entries") + (t.evidence.some((e) => e.rev !== t.rev) ? " · check earlier entries" : ""), "link") : ""}
 </div><footer class="between"><small>${esc(progress)} · r${t.rev}${open.length ? " · " + esc(open[0].owner) : t.review ? " · " + esc(t.review.actor) : ""}</small>${action}</footer>
 </div>`;
    for (const pre of main.querySelectorAll("pre")) {
        const hit = pre.querySelector(".chosen") || pre.querySelector(".lit");
        if (hit) pre.scrollTop = Math.max(0, hit.offsetTop - 48);
    }
    if (jump) main.querySelector(".chosen")?.scrollIntoView({ block: "center" });
}
