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
    rename: "M4 20l1-4L16 5l3 3L8 19zM13.5 7.5l3 3",
    trash: "M4 7h16M10 11v6m4-6v6M6 7l1 13h10l1-13M9 7V4h6v3",
    dark: "M20 14.5A8.5 8.5 0 0 1 9.5 4a8.5 8.5 0 1 0 10.5 10.5z",
    light: "M16 12a4 4 0 1 1-8 0 4 4 0 1 1 8 0M12 3v1.5m0 15V21M3 12h1.5m15 0H21M5.6 5.6l1.1 1.1m10.6 10.6 1.1 1.1m0-12.8-1.1 1.1M6.7 17.3l-1.1 1.1",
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
// Follows the system until the reviewer picks the other theme. Picking the
// system's own theme again goes back to following it.
const systemDark = matchMedia("(prefers-color-scheme: dark)");
const systemTheme = () => (systemDark.matches ? "dark" : "light");
const otherTheme = () => (document.documentElement.dataset.theme === "dark" ? "light" : "dark");
function themeButton() {
    const next = otherTheme();
    return glyph("theme", next, "Switch to " + next + " mode");
}
function applyTheme() {
    document.documentElement.dataset.theme = themeChoice || systemTheme();
    for (const el of main.querySelectorAll("[data-action=theme]")) {
        const focused = el === document.activeElement;
        el.outerHTML = themeButton();
        if (focused) main.querySelector("[data-action=theme]").focus();
    }
}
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
    for (const el of document.querySelectorAll('[data-action="resume"]')) el.disabled = !total;
}
const release = () =>
    `<small class="release">Version ${M.level} · build ${esc(document.documentElement.dataset.build)}</small>`;
const brand = `<svg aria-hidden="true" viewBox="0 0 32 32"><rect width="32" height="32" rx="8" fill="#006b60"/><path d="M7 10l2 2 4-5m-6 13 2 2 4-5M17 10h8m-8 10h8" stroke="white" stroke-width="2" fill="none" stroke-linecap="round"/></svg>`;
const isExample = () =>
    project.name === exampleName && project.events[0]?.cmd.data?.project === example.project;
function startPage(saved) {
    main.innerHTML = `<header class="mast"><div class="between"><div class="brand flex">${brand}Procedure Review</div>${themeButton()}</div></header>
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
 ${saved ? button("projects", "Open saved work (" + saved + ")" + icon("right"), "link") : ""}
 <div>${release()}</div></div>`;
}
function checklist() {
    const all = project.tests,
        n = all.length,
        done = count(all),
        finished = suiteDone(),
        by = {};
    for (const t of all) by[status(t)] = (by[status(t)] || 0) + 1;
    main.innerHTML = `<header class="mast"><div class="between"><div class="brand flex">${brand}Procedure Review</div>
 <div class="actions"><small>${icon("save")}${offline ? "File mode" : "Saved locally"}</small>
 ${button("projects", "Projects" + icon("down"), "quiet")}${button("export", icon("download") + "Export", "quiet")}${themeButton()}</div></div></header>
 <div class="page">${
     isExample()
         ? `<div class="between sample"><span>This is a synthetic example. Your own work goes in a separate project.</span><div class="actions">${button("create", "New project")}${button("openfile", "Open a file")}${audit ? "" : button("delete", "Delete example", "", projectId)}</div></div>`
         : ""
 }<div class="between title"><div>${audit ? button("collection", icon("left") + esc(audit.data.name), "link", audit.data.id) : '<div class="caption">Migration checklist</div>'}<h1>${esc(currentSuiteTitle())}</h1></div>
 <div class="actions">${button("import", icon("upload") + "Import agent draft")}${button("add", icon("add") + "Add tests", finished ? "" : "primary")}</div></div>
 ${finished}${
     n
         ? `<div class="between metrics"><div class="flex"><b>${done} of ${n} reviewed</b>${Object.keys(
               states,
           )
               .filter((s) => s !== "Reviewed" && by[s])
               .map(
                   (s) =>
                       "<span>· " +
                       by[s] +
                       " " +
                       s.toLowerCase() +
                       "</span>",
               )
               .join("")}</div><div class="flex">${finished ? "" : button("resume", "Resume review " + icon("right"), "link")}${!finished && audit && followingSuite() ? button("nextsuite", "Next suite " + icon("right"), "link", "", 'title="Leave this suite for later"') : ""}</div></div>
 <div class="meter"><span style="width:${(100 * done) / n}%"></span></div>
 <div class="between filters"><div class="flex"><label class="search">${icon("search")}<input type="search" id="search" placeholder="Find a test or group" aria-label="Find a test or group" value="${esc(view.search)}"></label>
 <select aria-label="Review status" id="filter">${option("", "All statuses", view.filter)}${Object.keys(
     states,
 )
     .map((s) => option(s, s, view.filter))
     .join("")}</select></div><small id="showing" role="status"></small></div><div id="list"></div>`
         : `<div class="empty"><h2>Start with the test names</h2><p>Paste a suite from your procedure. Add the code and references as you go.</p>${button("add", "Paste test names", "primary")}</div>`
 }
 <small>Review tracks human decisions for listed tests. Verify station behavior separately.</small></div>`;
    if (n) rows();
}
function remark(t, note, c, shown) {
    // Sits under the cited lines and points to the matching sections on screen.
    const here = t.refs.find((e) => e.id === c.excerpt);
    const links = !c.match
        ? []
        : note.citations.flatMap((other, i) => {
              const e = t.refs.find((e) => e.id === other.excerpt);
              if (other.match !== c.match || M.versionOf(e) === M.versionOf(here)) return [];
              if (!shown.includes(M.versionOf(e))) return [];
              return button(
                  "cite",
                  esc(e.kind === "procedure" ? M.passage(e) : e.file.split("/").at(-1)) + " " + M.where(other),
                  "link",
                  i,
                  'title="Go to ' + esc(M.short(e)) + '"',
              );
          });
    if (!c.comment && !c.match) return "";
    return `<span class="remark">${badge(c)}<span>${c.comment ? "<span>" + esc(c.comment) + "</span> " : ""}<small>${M.where(c)}${links.length ? " ↔ " : ""}</small>${links.join(" ")}</span></span>`;
}
function badge(c) {
    return c.match
        ? `<b class="match" role="img" aria-label="Match ${c.match}" title="Sections marked ${c.match} in this note belong together">${c.match}</b>`
        : "";
}
const hint = (cited) =>
    cited.length
        ? "Cited by note " + [...new Set(cited.map((c) => c.note))].join(", ")
        : "";
const meanings = {
    observation: "A fact visible in the cited code.",
    inference: "The agent's interpretation. The code does not prove it.",
    question: "Something is missing or unclear and a person must decide. Blocks sign-off.",
    conflict: "Two cited sources contradict each other. Blocks sign-off.",
};
function excerpt(t, v, e, note, shown) {
    const cited = note?.citations.filter((c) => c.excerpt === e.id) || [];
    const directed = note?.citations.some((c) => v.refs.some((r) => r.id === c.excerpt));
    const several = v.refs.length > 1;
    const written = e.kind === "procedure";
    // The note directs which files open. The entry point always does.
    const open = !several || (folds.get(e.id) ?? (!directed || cited.length > 0 || e === v.refs[0]));
    const others = t.notes.flatMap((n, i) =>
        n === note ? [] : n.citations.filter((c) => c.excerpt === e.id).map((c) => ({ ...c, note: i + 1 })),
    );
    const lines = e.text
        .split("\n")
        .map((line, i) => {
            const number = e.from + i;
            const also = hint(others.filter((c) => number >= c.from && number <= c.to));
            const hit = cited.some((c) => number >= c.from && number <= c.to);
            const chosen = jump?.excerpt === e.id && number >= jump.from && number <= jump.to;
            return (
                `<span data-line="${number}" class="line ${hit ? "lit" : also ? "other" : ""} ${chosen ? "chosen" : ""}" ${also && !hit ? `title="${also}"` : ""}><i>${number}</i><span>${esc(line || " ")}</span></span>` +
                cited
                    .filter((c) => c.to === number)
                    .map((c) => remark(t, note, c, shown))
                    .join("")
            );
        })
        .join("");
    return `<section data-ref="${esc(e.id)}" ${cited.length ? "data-cited" : ""}><div class="between filehead"><div class="flex">
 ${several ? button("fold", icon("down"), "square", e.id, `aria-expanded="${open}" aria-label="${written ? "Procedure" : "Code"} from ${esc(M.locationName(e) + " " + M.where(e))}" title="${open ? "Hide" : "Show"} ${written ? "procedure" : "code"}"`) : ""}
 ${button("ref", esc(e.file) + " <small>" + (e.symbol ? esc(e.symbol) + " · " : "") + M.where(e) + "</small>", "quiet file", e.id, 'title="' + esc(M.short(e)) + '"')}</div>
 ${several && directed && !cited.length ? "<small>Not in this note</small>" : ""}</div>${open ? `<pre>${lines}</pre>` : ""}</section>`;
}
function versionPane(t, v, note, shown, title, controls = "") {
    const written = v.refs[0].kind === "procedure";
    return `<article data-version="${esc(v.key)}"${written ? ' class="procedure"' : ""}><header>${title}<div class="flex">${v.refs.length > 1 ? "<small>" + v.refs.length + " excerpts</small>" : ""}${controls}</div></header>
 <div class="codeframe"><div class="code" tabindex="0" role="group" aria-label="${esc(v.label)} ${written ? "written procedure" : "code"}">${v.refs.map((e) => excerpt(t, v, e, note, shown)).join("")}</div><div class="rail" aria-hidden="true" hidden></div></div></article>`;
}
function layout(t) {
    // Two versions by default. The primary stays beside another one only on request.
    const all = M.versions(t),
        find = (e) => e && all.find((v) => v.refs.includes(e));
    const primary = find(M.primary(t)),
        target = find(M.target(t));
    const choices = all.filter((v) => v !== target);
    const left = choices.find((v) => v.key === peek) || primary;
    const beside = keepPrimary && !!primary && left !== primary;
    return { primary, target, choices, left, beside };
}
function panes(t, note) {
    const { primary, target, choices, left, beside } = layout(t);
    const shown = [beside && primary, left, target].filter(Boolean).map((v) => v.key);
    const name = (v) => "<b>" + esc(v.label) + "</b>";
    let controls = "";
    if (beside) controls = glyph("closeColumn", "close", "Hide comparison source");
    else if (choices.length > 1 && primary) {
        const extra = left === primary ? choices.find((v) => v !== primary) : left;
        controls = left === primary
            ? button("addColumn", "+ Column", "link", extra.key, 'title="Compare another source alongside the primary and target"')
            : button("addColumn", "+ Primary", "link", extra.key, 'title="Also show the primary source"');
    }
    const picker =
        choices.length > 1
            ? `<select id="compare" aria-label="Version to compare">${choices
                  .map((v) => {
                      const e = v.refs[0];
                      const label = e.kind === "procedure" && !e.sha256 ? e.file + " · " + e.revision : v.label;
                      return option(v.key, label + (v === primary ? " · primary" : ""), left.key);
                  })
                  .join("")}</select>`
            : left && name(left);
    return `<div class="panes ${beside ? "three" : ""}">
 ${beside ? versionPane(t, primary, note, shown, name(primary), glyph("closeColumn", "close", "Hide primary source", left.key)) : ""}
 ${
     left
         ? versionPane(t, left, note, shown, picker, controls)
         : '<article><header><b>Legacy source</b></header><div class="missing">Add a reference and code when available.</div></article>'
 }
 ${target ? versionPane(t, target, note, shown, name(target)) : '<article><header><b>HardwareTest</b></header><div class="missing">No implementation supplied.</div></article>'}</div>`;
}
// Responses show under their note, so list one here only when its note is gone.
function unattached(t) {
    const attached = t.notes.flatMap((note) => M.responses(t, note));
    return t.evidence.filter((e) => !attached.includes(e));
}
// What people said about this note, and the button to say something.
function replies(t, n) {
    const card = (text, by, arg) =>
        `<div class="reply"><p>${esc(text)}</p><small>${by}</small>${button("amend", "Edit", "link", arg, 'aria-label="Edit this response"')}</div>`;
    const index = t.questions.findIndex((q) => q.agent && q.index === noteIndex);
    if (index >= 0) {
        const q = t.questions[index];
        return q.answer
            ? card(q.said.answer, "Answered by " + esc(q.said.name), "answer:" + index)
            : `<div class="respond">${button("resolve", "Answer this " + esc(n.kind === "conflict" ? "conflict" : "question"), "", index)}</div>`;
    }
    const given = M.responses(t, n);
    return (
        (n.ask ? `<p class="ask"><b>Clarification requested</b> · ${esc(n.ask)}</p>` : "") +
        given
            .map((e) =>
                card(
                    e.text,
                    "Response by " + esc(e.actor) + (e.rev === t.rev ? "" : " · recorded at r" + e.rev) +
                        (M.earlier(n, e) ? " · given before this request" : ""),
                    "evidence:" + t.evidence.indexOf(e),
                ),
            )
            .join("") +
        `<div class="respond">${button("respond", given.length ? "Add another response" : "Respond", M.unanswered(t).includes(n) ? "" : "link", noteIndex)}</div>`
    );
}
function explain(t, n) {
    if (!n) return "";
    const many = t.notes.length > 1;
    return `<div class="between"><span class="caption" title="${esc(meanings[n.kind])}">Agent ${esc(n.kind)}</span>
 ${many ? `<div class="flex">${glyph("prevNote", "left", "Previous note")}<small>${noteIndex + 1} of ${t.notes.length}</small>${glyph("nextNote", "right", "Next note")}</div>` : ""}</div>
 <h2>${esc(n.title)}</h2><p>${esc(n.explanation)}</p>${replies(t, n)}<details id="explain" ${expanded ? "open" : ""}><summary>Evidence and next steps</summary>
 <p><b>Why it matters</b> · ${esc(n.impact)}</p><p><b>Check next</b> · ${esc(n.next)}</p><div class="flex cites">
 ${n.citations
     .map((c, i) => {
         const e = t.refs.find((e) => e.id === c.excerpt);
         const several = t.refs.some((r) => r !== e && M.versionOf(r) === M.versionOf(e));
         const label = e.kind === "procedure"
             ? M.passage(e)
             : e.label + (several ? " · " + e.file.split("/").at(-1) : "");
         return button(
             "cite",
             badge(c) + esc(label) + " · " + M.where(c),
             "link",
             i,
             'title="' + esc(M.short(e)) + '"',
         );
     })
     .join(
         "",
     )}</div><small>${esc(t.generator)} · Verify against the full implementation.</small></details>`;
}
// Marks beside the scroll bar show where the cited lines are in the whole pane.
// Pages cannot draw inside the browser's own scroll bar. The marks repeat the
// citation links for the mouse, so they stay out of the tab order.
function drawRail(code) {
    const rail = code.nextElementSibling;
    rail.hidden = code.scrollHeight <= code.clientHeight + 1;
    // Showing the strip narrows the code, which can wrap more lines.
    // A long path or symbol must leave room to read the code underneath.
    const limit = code.clientHeight / 2;
    for (const head of code.querySelectorAll(".filehead"))
        head.classList.toggle("tall", head.offsetHeight > limit);
    if (rail.hidden) return;
    const whole = code.scrollHeight;
    rail.style.right = code.offsetWidth - code.clientWidth + "px";
    const marks = [];
    for (const section of code.querySelectorAll("[data-ref]")) {
        const ref = section.dataset.ref;
        if (!section.querySelector("pre")) {
            // A folded file keeps one mark where its header is.
            if ("cited" in section.dataset)
                marks.push({ ref, kind: "lit", from: "", top: section.offsetTop, end: section.offsetTop + section.offsetHeight });
            continue;
        }
        let last;
        for (const line of section.querySelectorAll(".line")) {
            const kind = ["chosen", "lit", "other"].find((k) => line.classList.contains(k));
            const number = Number(line.dataset.line),
                end = line.offsetTop + line.offsetHeight;
            if (kind && last?.kind === kind && last.to === number - 1 && last.title === line.title)
                Object.assign(last, { to: number, end });
            else if (kind)
                marks.push({ ref, kind, from: number, to: number, top: line.offsetTop, end, title: line.title });
            last = kind && marks.at(-1);
        }
    }
    rail.innerHTML = marks
        .map((m) =>
            button(
                "spot",
                "",
                "mark-" + m.kind,
                m.ref + " " + m.from,
                `tabindex="-1" title="${m.from ? "Go to " + M.where(m) : "Go to this file"}${m.title ? " · " + m.title : ""}"`,
            ),
        )
        .join("");
    [...rail.children].forEach((el, i) => {
        el.style.top = (100 * marks[i].top) / whole + "%";
        el.style.height = (100 * (marks[i].end - marks[i].top)) / whole + "%";
    });
}
const railWatch = new ResizeObserver((entries) => {
    for (const { target } of entries) if (target.isConnected) drawRail(target);
});
function stickyHeight(line) {
    const head = line.closest("[data-ref]").querySelector(".filehead");
    return head.classList.contains("tall") ? 0 : head.offsetHeight;
}
function revealLine(code, line) {
    const header = stickyHeight(line);
    const room = code.clientHeight - line.offsetHeight;
    // Keep context above short lines and show the start of very long ones.
    const offset = Math.max(header + 1, Math.min(room, Math.max(84, header + 10)));
    code.scrollTop = Math.max(0, line.offsetTop - offset);
}
function showHit(code, always = true) {
    const hit = code.querySelector(".chosen") || code.querySelector(".lit");
    if (!hit) return;
    // File headers stay on top, so lines directly beneath one are not visible.
    const seen =
        hit.offsetTop - stickyHeight(hit) >= code.scrollTop &&
        hit.offsetTop + hit.offsetHeight <= code.scrollTop + code.clientHeight;
    if (always || !seen) revealLine(code, hit);
}
function reader() {
    const t = selected(),
        order = scope(),
        idx = order.indexOf(t);
    const left = M.primary(t),
        right = M.target(t),
        n = t.notes[noteIndex];
    const recorded = unattached(t);
    const why = M.blocked(project, t),
        open = pending(t),
        progress = status(t);
    let action = button("review", "Mark reviewed & next", "primary");
    if (t.review)
        action = `<div class="actions">${button("saved", "Edit review")}${button("reopen", "Reopen review")}</div>`;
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

    if (!left && !t.key && !open.length && !why)
        action = `<div class="actions">${button("procedure", "Add written procedure")}${action}</div>`;

    const nav = `<nav class="between">${button("back", icon("left") + "Checklist", "quiet")}
 <div class="flex"><small>${idx + 1} of ${order.length}${order.length !== project.tests.length ? " filtered" : ""}</small>
 ${glyph("open", "left", "Previous test", order[idx - 1]?.id, idx < 1)}${glyph("open", "right", "Next test", order[idx + 1]?.id, idx === order.length - 1)}
 ${themeButton()}${glyph("more", "more", "Test actions")}</div></nav>`;
    main.innerHTML = `<div class="reader">${nav}
 <div class="between subject"><div><h1>${esc(t.name)}</h1><small>${esc([audit && currentSuiteTitle(), t.group, t.config].filter(Boolean).join("　/　"))}</small></div></div>
 ${panes(t, n)}
 <div class="context">${explain(t, n)}
 ${t.intent ? "<p><b>Expected behavior</b> · " + esc(t.intent) + "</p>" : ""}
 ${why && why !== n?.title ? '<p class="problem">' + esc(why) + "</p>" : ""}
 ${t.reason && !t.review ? '<p class="problem">' + esc(t.reason) + "</p>" : ""}
 ${t.depends.map((id) => button("open", "Setup · " + esc(M.get(project, id).name) + " →", "link", id)).join(" ")}
 ${
     t.questions.some((q) => q.answer)
         ? "<details><summary>Review decisions</summary>" +
           t.questions
               .map((q, i) =>
                   q.answer
                       ? "<p><b>" +
                         esc(M.concern(q)) +
                         "</b><br>" +
                         esc(q.answer) +
                         (q.corrected ? " <small>· corrected by " + esc(q.corrected) + "</small>" : "") +
                         "</p>" +
                         button("amend", "Edit answer", "link", "answer:" + i)
                       : "",
               )
               .join("") +
           "</details>"
         : ""
 }
 ${recorded.length ? button("evidence", plural(recorded.length, "finding or evidence entry", "findings and evidence entries") + (recorded.some((e) => e.rev !== t.rev) ? " · check earlier entries" : ""), "link") : ""}
 </div><footer class="between"><small>${esc(progress)} · r${t.rev}${open.length ? " · " + esc(open[0].owner) : t.review ? " · " + esc(t.review.actor) : ""}</small>${action}</footer>
 </div>`;
    railWatch.disconnect();
    for (const code of main.querySelectorAll(".code")) {
        drawRail(code);
        showHit(code);
        railWatch.observe(code);
    }
    if (jump) {
        const chosen = main.querySelector(".chosen");
        chosen?.scrollIntoView({ block: "center" });
        if (chosen) showHit(chosen.closest(".code"), false);
    }
}
