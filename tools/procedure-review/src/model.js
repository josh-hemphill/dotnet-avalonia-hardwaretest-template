// Backups contain human commands. Replay through the same checks as interactive
// edits. Agent packets are a separate, strictly read-only evidence format.
function createModel(validateReview, schema) {
    const format = "hardwaretest-review/1";
    // Saved in every backup and collection. Raise it whenever a file can hold
    // something this app could not read before, such as a new field or operation.
    // Files without it come from before version 2 and still open.
    // Version 2 cannot replay a correction when the combined author and
    // text appear unchanged even though both fields have changed.
    // Version 4 adds written procedures to pasted sources and agent drafts.
    // Earlier readers always applied edits to the first manually entered source.
    // Version 5 cannot read a draft that holds repeated code only once.
    const level = 6;
    const { limit: maxDraft, size } = validateReview;
    function readable(file) {
        const needs = file?.level === undefined ? 1 : file.level;
        requireValue(Number.isInteger(needs) && needs > 0, "Invalid version in this file.");
        requireValue(
            needs <= level,
            "This needs version " +
                needs +
                " of Procedure Review, and this is version " +
                level +
                ". Get the current index.html and open it there.",
        );
    }
    // Keep the full pre-version history allowance when an old backup
    // gains its version marker on the next save or download.
    const versionBytes = size({ level }) - 1;
    const maxBytes = 24 * 1024 * 1024 + versionBytes;
    const backupLimit = (file) => maxBytes - (Object.hasOwn(file, "level") ? 0 : versionBytes);
    function requireValue(ok, message) {
        if (!ok) throw Error(message);
    }
    function field(s, max = 180, optional = false) {
        requireValue(
            typeof s === "string" && s.length <= max && (optional || s.trim()) && !s.includes("\0"),
            "Enter text up to " + max + " characters.",
        );
        return s;
    }
    function single(s, max = 180) {
        field(s, max);
        requireValue(!/[\r\n]/.test(s), "Expected a single line.");
        return s.trim();
    }
    function project(name) {
        return { name: single(name), tests: [], events: [] };
    }
    function get(p, id) {
        const t = p.tests[id - 1];
        requireValue(t && t.id === id, "Unknown test.");
        return t;
    }
    function primary(t) {
        return t.refs.find((e) => e.id === t.primary);
    }
    function target(t) {
        return t.refs.find((e) => e.role === "target");
    }
    // One version can span several files. Pasted code has no source list, so its
    // revision identifies the version instead.
    function versionOf(e) {
        if (e.sha256) return e.source;
        // Unrelated documents and code can all be on revision A.
        if (e.kind === "procedure") return "procedure " + JSON.stringify([e.file, e.revision]);
        return e.role + " " + e.revision;
    }
    function versions(t) {
        const map = new Map();
        for (const e of t.refs) {
            const key = versionOf(e);
            if (!map.has(key)) {
                const label = e.kind === "procedure" ? e.label + " · Rev " + e.revision : e.label;
                map.set(key, { key, label, role: e.role, refs: [] });
            }
            map.get(key).refs.push(e);
        }
        return [...map.values()];
    }
    function where(c) {
        return "L" + c.from + (c.to !== c.from ? "–" + c.to : "");
    }
    const locationName = (e) => e.kind === "procedure" ? e.file + " · " + e.symbol : e.file;
    const passage = (e) => e.label + " · Rev " + e.revision + " · " + locationName(e);
    function short(e) {
        return e ? e.label + " · " + locationName(e) + " @ " + e.revision + " L" + e.from + "–" + e.to : "Missing";
    }
    // Everything a sign-off covers, in the order it is shown.
    function covered(t, side) {
        const lead = side(t);
        return lead ? versions(t).find((v) => v.refs.includes(lead)).refs : [];
    }
    // What to list for one side. A sign-off covers only what it showed at the time,
    // which for earlier ones is less than the draft holds.
    function listed(t, side) {
        const refs = covered(t, side);
        return t.review ? refs.filter((e) => t.review.excerpts.includes(e.id)) : refs;
    }
    function span(refs) {
        return [short(refs[0]), ...refs.slice(1).map((e) => locationName(e) + " " + where(e))].join(" + ");
    }
    function blocked(p, t) {
        const question = t.questions.find((q) => !q.answer);
        if (question) return question.text;
        const setup = t.depends.map((id) => get(p, id)).find((s) => !s.review);
        return setup ? "Review setup first · " + setup.name : "";
    }
    function status(p, t) {
        if (blocked(p, t)) return "Blocked";
        if (t.review) return "Reviewed";
        if (!primary(t) || !target(t)) return "Awaiting code";
        return t.past ? "Recheck" : "To review";
    }
    function obstacle(p, t) {
        return (
            blocked(p, t) ||
            (!primary(t)
                ? "Add the legacy source."
                : !target(t)
                  ? "Add the HardwareTest implementation."
                  : "")
        );
    }
    function add(p, name, group) {
        requireValue(p.tests.length < 2000, "Split projects larger than 2,000 tests by suite.");
        const t = {
            id: p.tests.length + 1,
            name: single(name),
            group: single(group),
            rev: 1,
            config: "",
            intent: "",
            depends: [],
            refs: [],
            notes: [],
            questions: [],
            history: [],
            evidence: [],
            primary: null,
            review: null,
            past: false,
            reason: "",
        };
        p.tests.push(t);
        return t;
    }
    function draft(dto, data) {
        const versions = data.sources.filter((s) => dto.excerpts.some((e) => e.source === s.id));
        const refs = versions.flatMap((v) =>
            dto.excerpts
                .filter((e) => e.source === v.id)
                .map((e) => ({
                    ...e,
                    label: v.name,
                    revision: v.revision,
                    role: v.role,
                    ...(v.kind ? { kind: v.kind } : {}),
                })),
        );
        return { name: dto.name, group: dto.group, config: dto.configuration, notes: dto.notes, refs };
    }
    function canonical(value) {
        if (value === null || typeof value !== "object") return JSON.stringify(value);
        if (Array.isArray(value)) return "[" + value.map(canonical).join(",") + "]";
        return (
            "{" +
            Object.keys(value)
                .sort()
                .map((k) => JSON.stringify(k) + ":" + canonical(value[k]))
                .join(",") +
            "}"
        );
    }
    // Rewording an inline comment or a request does not make it a different note.
    function identify({ ask, ...note }) {
        return canonical({
            ...note,
            citations: note.citations.map(({ excerpt, from, to }) => ({ excerpt, from, to })),
        });
    }
    // Responses stay with their note while a refreshed draft still contains it. Notes
    // can share their wording and code while asking for different things. A response
    // then follows what its note asked, wherever that note moved, and one that fits
    // no single note stays with the recorded evidence. Notes that are the same in every
    // field ask the same thing about the same lines, so one response covers them all.
    const alike = (t, identity) => t.notes.filter((n) => identify(n) === identity);
    // Excerpt IDs and line numbers can be reused for different code. Keep
    // references to the response-time draft during replay, never in the event.
    // A change outside the cited lines need not detach a clarification.
    const cited = (t, note) => note.citations.map((c) => t.refs.find((r) => r.id === c.excerpt));
    function sameCode(t, note, original) {
        return cited(t, note).every((ref, i) => {
            const before = original[i];
            if (ref === before) return true;
            const { from, to } = note.citations[i];
            const lines = (r) => r.text.split("\n").slice(from - r.from, to - r.from + 1).join("\n");
            return ref.source === before.source && ref.role === before.role && ref.file === before.file &&
                ref.kind === before.kind && (ref.kind !== "procedure" || ref.symbol === before.symbol) &&
                lines(ref) === lines(before);
        });
    }
    function answers(t, e) {
        if (e.detached) return [];
        const same = alike(t, e.note);
        const exact = same.filter((n) => canonical(n) === e.said);
        if (exact.length) return exact;
        const asked = same.filter((n) => n.ask === e.ask);
        if (asked.length === 1 && !e.twins) return asked;
        return same.length === 1 && !e.shared ? same : [];
    }
    // Once two different notes fitted a response, the one that is left may be the other one.
    function compare(t, e) {
        const same = alike(t, e.note);
        // Notes with the same identity cite the same ranges in this draft.
        e.detached = !same.length || !sameCode(t, same[0], e.cited);
        if (e.detached) return e;
        if (same.length > 1) e.shared = true;
        if (new Set(same.filter((n) => n.ask === e.ask).map(canonical)).size > 1) e.twins = true;
        return e;
    }
    // After a refresh, `held` is what each question asked and who answered it before. Notes
    // that differ only in a comment or a request share their questions, and are told apart
    // by those first, wherever they moved. This only moves what a new answer starts from.
    function remember(t, held) {
        const put = (q, { note, provenance, said }) => {
            Object.assign(q, { note, provenance });
            if (said) q.said = said;
            else delete q.said;
        };
        const agent = t.questions.filter((q) => q.agent);
        for (const identity of new Set(held.map((h) => h.identity))) {
            const same = agent.filter((q) => q.identity === identity);
            const rest = held.filter((h) => h.identity === identity);
            const open = [];
            for (const q of same.filter((q) => q.index !== null)) {
                const exact = rest.findIndex((h) => h.note === q.note);
                if (exact < 0) open.push(q);
                else put(q, { ...q, said: rest.splice(exact, 1)[0].said });
            }
            // Nobody can tell whose earlier answer this is, so offer none.
            if (open.length && (rest.length > 1 || open.length > 1)) for (const h of rest) delete h.said;
            for (const q of open) put(q, { ...q, said: rest.shift()?.said });
            // The rest left the draft. Each keeps what it asked.
            for (const q of same.filter((q) => q.index === null)) put(q, rest.shift());
        }
    }
    const responses = (t, note) =>
        t.evidence.filter((e) => e.kind === "Response" && answers(t, e).includes(note));
    // A response stays with a note whose request was reworded, but nobody has said yet
    // that it answers the new wording.
    const earlier = (n, e) => !!n.ask && e.ask !== n.ask;
    // Clarifications an agent asked for that nobody has given. They never block.
    const unanswered = (t) => t.notes.filter((n) => n.ask && responses(t, n).every((e) => earlier(n, e)));
    function manualRef(id, role, { file, revision, from, text, kind, symbol }) {
        const written = kind === "procedure";
        requireValue(kind === undefined || (written && role === "legacy"), "Invalid source type.");
        const section = written ? "written procedure" : role === "target" ? "HardwareTest implementation" : "legacy source";
        for (const [label, value] of [
            [written ? "Document name" : "File and symbol", file],
            ["Revision", revision],
            ...(written ? [["Section or step", symbol]] : []),
            [written ? "Procedure text" : "Code excerpt", text],
        ])
            requireValue(typeof value === "string" && value.trim(), "Fill in “" + label + "” for the " + section + ".");
        requireValue(Number.isInteger(from) && from >= 1 && from <= 10000000, "Invalid first line.");
        single(file, 300);
        single(revision);
        field(text, 30000);
        const to = from + text.split("\n").length - 1;
        return {
            id,
            role,
            file,
            revision,
            source: id,
            from,
            to,
            text,
            ...(written ? { kind, symbol: single(symbol, 200) } : {}),
            label: written ? "Written procedure" : role === "target" ? "HardwareTest" : revision,
        };
    }
    // Match the consistency rule for overlapping lines in an extracted draft.
    // Check only the changed passage, before mutating any part of the test.
    function checkPassage(t, proposed) {
        if (proposed.kind !== "procedure") return;
        const lines = proposed.text.split("\n");
        for (const other of t.refs) {
            if (other.id === proposed.id || other.kind !== "procedure" ||
                other.file !== proposed.file || other.revision !== proposed.revision) continue;
            const start = Math.max(proposed.from, other.from), end = Math.min(proposed.to, other.to);
            if (start > end) continue;
            const existing = other.text.split("\n");
            for (let n = start; n <= end; n++)
                requireValue(lines[n - proposed.from] === existing[n - other.from],
                    "Line " + n + " conflicts with " + short(other) + ". Check the text, first line and revision.");
        }
    }
    function record(p) {
        return { format, level, name: p.name, events: p.events };
    }
    // Older histories do not say who did these things.
    const byline = (cmd) => (cmd.actor === undefined ? "" : " by " + single(cmd.actor));
    // Corrects what someone saved without changing the decision it belongs to, so a
    // sign-off stands. The history keeps the earlier wording.
    const title = (e) =>
        e.kind === "Finding" ? "Finding" : e.kind === "Response" ? "Response" : e.kind + " evidence";
    function amend(t, cmd, log) {
        const by = single(cmd.actor);
        const list = { answer: t.questions, question: t.questions, evidence: t.evidence }[cmd.item];
        const x = cmd.item === "review" ? t.review : Number.isInteger(cmd.index) && list?.[cmd.index];
        requireValue(x, "That entry no longer exists. Reopen the test and try again.");
        let what, was, now, save, unchanged;
        // A separator in a name can move into the text without changing
        // the displayed line. Keep the fields distinct in that correction.
        function compareFields(label, name, text, nextName, nextText) {
            what = label;
            unchanged = name === nextName && text === nextText;
            was = name + " · " + text;
            now = nextName + " · " + nextText;
            if (!unchanged && was === now) {
                was = JSON.stringify(name) + " · " + JSON.stringify(text);
                now = JSON.stringify(nextName) + " · " + JSON.stringify(nextText);
            }
        }
        if (cmd.item === "review") {
            const name = single(cmd.name);
            [what, was, now] = ["sign-off", x.actor, name];
            unchanged = x.actor === name;
            save = () => (x.actor = name);
        } else if (cmd.item === "answer") {
            requireValue(x.answer, "That question is open again. Resolve it instead.");
            const said = { name: single(cmd.name), answer: field(cmd.text, 3000) };
            compareFields("answer to " + concern(x), x.said.name, x.said.answer, said.name, said.answer);
            save = () => {
                x.said = said;
                x.answer = said.name + " · " + said.answer;
                x.corrected = by;
            };
        } else if (cmd.item === "question") {
            requireValue(!x.agent && !x.answer, "Only an open question raised by a reviewer can be edited.");
            const next = { owner: single(cmd.name), text: field(cmd.text, 2000) };
            compareFields("question", x.owner, x.text, next.owner, next.text);
            save = () => Object.assign(x, next);
        } else {
            const signed = ["Finding", "Response"].includes(x.kind);
            requireValue(
                signed ? cmd.kind === undefined : ["Mock", "Physical", "Document", "Unknown"].includes(cmd.kind),
                "Select an evidence basis.",
            );
            const next = { text: field(cmd.text, 3000), ...(signed ? { actor: single(cmd.name) } : { kind: cmd.kind }) };
            const key = signed ? "actor" : "kind";
            compareFields(title(x).toLowerCase(), x[key], x.text, next[key], next.text);
            save = () => Object.assign(x, next, { corrected: by });
        }
        if (cmd.withdraw) {
            requireValue(
                ["question", "evidence"].includes(cmd.item),
                "Reopen the review to withdraw a sign-off or an answer.",
            );
            list.splice(cmd.index, 1);
            log(t, "Withdrawn by " + by + " · " + what + " · " + was);
            return true;
        }
        if (unchanged) return false;
        save();
        log(t, "Corrected by " + by + " · " + what + " · was: " + was + " · now: " + now);
        return true;
    }
    const sign = (fields, data) => canonical({ fields, generator: data.generator });
    // What a valid draft holds for each of its tests, as [key, signature].
    function signatures(packed) {
        const data = validateReview.expand(packed);
        return data.tests.map((t) => [data.project + "/" + t.id, sign(draft(t, data), data)]);
    }
    const compact = (data) => validateReview.compact(validateReview(data, schema, true));
    // `sized` says that the data is known to be within the size limit.
    function apply(p, cmd, at = new Date().toISOString(), sized = false) {
        requireValue(
            typeof at === "string" && new Date(at).toISOString() === at,
            "Invalid history timestamp.",
        );
        const changed = new Set();
        const log = (t, message) => t.history.push({ at, rev: t.rev, message });
        function mark(t, reason) {
            if (changed.has(t)) return;
            changed.add(t);
            t.rev++;
            t.review = null;
            t.reason = t.past || t.questions.length || t.evidence.length ? reason : "";
            log(t, reason);
            // Prior answers are evidence for the old revision, not standing approvals.
            // `said` keeps the last answer so nobody has to type it again.
            for (const q of t.questions) {
                q.answer = null;
                delete q.corrected;
            }
            for (const other of p.tests)
                if (other.depends.includes(t.id)) mark(other, "Setup changed · " + t.name + " r" + t.rev);
        }
        const { type } = cmd;
        const t = ["add", "import"].includes(type) ? null : get(p, cmd.id);
        switch (type) {
            case "add":
                requireValue(Array.isArray(cmd.names) && cmd.names.length > 0, "Enter at least one test.");
                for (const name of cmd.names) log(add(p, name, cmd.group), "Added to checklist");
                break;
            case "import": {
                requireValue(sized || size(cmd.data) <= maxDraft, "Review exceeds 4 MiB.");
                const data = validateReview(cmd.data, schema, true);
                // Kept in one form, so copies of a draft stay equal and backups stay small.
                const kept = validateReview.compact(data);
                // A draft packed by another tool can grow in this form. It must fit again when the
                // project opens, so nothing changes before that is certain.
                requireValue(!cmd.data.texts || size(kept) <= maxDraft, "Review exceeds 4 MiB in the form that this app keeps. Write it with extract.cjs, or split it.");
                cmd = { ...cmd, data: kept };
                const rows = [];
                for (const dto of data.tests) {
                    const key = data.project + "/" + dto.id;
                    let row = p.tests.find((x) => x.key === key);
                    const fields = draft(dto, data);
                    const signature = sign(fields, data);
                    if (row && row.signature === signature) continue;
                    if (!row) {
                        row = add(p, dto.name, dto.group);
                        row.key = key;
                    } else mark(row, "Agent draft refreshed");
                    const prior = row.override && primary(row);
                    Object.assign(row, fields, { signature, generator: data.generator });
                    const pinned =
                        prior &&
                        row.refs.find(
                            (e) => e.role === "legacy" && e.source === prior.source && e.id === prior.id,
                        );
                    row.override = !!pinned;
                    row.primary = (pinned || row.refs.find((e) => e.role === "legacy")).id;
                    for (const e of row.evidence) if (e.kind === "Response") compare(row, e);
                    // Reconcile one-to-one by full note content. Two separate findings
                    // can share a title or even have exactly the same wording.
                    const outstanding = new Set(row.questions.filter((q) => q.agent));
                    const asked = [...row.notes.entries()].filter(([, note]) => ["question", "conflict"].includes(note.kind));
                    const held = [...outstanding].map(({ identity, note, provenance, said }) => ({ identity, note, provenance, said }));
                    // Recorded answers name a question by its place in this list. This order must
                    // never change, or a saved review would move its answers to other questions.
                    for (const [index, note] of asked) {
                        const identity = identify(note);
                        // Capture the last supporting snapshot while the note is present.
                        // A future packet may reuse this excerpt ID for a different file.
                        const provenance = note.citations
                            .map((c) => {
                                const ref = row.refs.find((e) => e.id === c.excerpt);
                                return (
                                    c.excerpt +
                                    " · " +
                                    locationName(ref) +
                                    " @ " +
                                    ref.revision +
                                    " L" +
                                    c.from +
                                    "–" +
                                    c.to +
                                    (c.comment ? " · " + c.comment : "")
                                );
                            })
                            .join("\n");
                        const priorQuestion = [...outstanding].find((q) => q.identity === identity);
                        if (priorQuestion) {
                            outstanding.delete(priorQuestion);
                            priorQuestion.note = canonical(note);
                            priorQuestion.index = index;
                            priorQuestion.provenance = provenance;
                            continue;
                        }
                        row.questions.push({
                            text: note.title,
                            owner: "Procedure owner",
                            agent: true,
                            answer: null,
                            index,
                            identity,
                            note: canonical(note),
                            provenance,
                            explanation: note.explanation,
                            kind: note.kind,
                            locations: note.citations
                                .map((c) => c.excerpt + " L" + c.from + "–" + c.to)
                                .join(", "),
                        });
                    }
                    // Keep unresolved concerns even when a refresh drops the original note.
                    for (const q of outstanding) q.index = null;
                    remember(row, held);
                    rows.push(row);
                }
                if (!rows.length) return false;
                for (const row of rows)
                    log(row, "Imported " + row.key + " · " + row.generator + " · " + short(primary(row)));
                break;
            }
            case "edit": {
                const { depends, intent } = cmd;
                field(intent, 6000, true);
                requireValue(
                    Array.isArray(depends) && new Set(depends).size === depends.length,
                    "Invalid prerequisites.",
                );
                const visited = new Set();
                function visit(id) {
                    requireValue(id !== t.id, "Setup dependencies cannot form a cycle.");
                    if (visited.has(id)) return;
                    visited.add(id);
                    get(p, id).depends.forEach(visit);
                }
                depends.forEach(visit);
                const fields = { intent, depends };
                if (!t.key) {
                    fields.name = single(cmd.name);
                    fields.group = single(cmd.group);
                    fields.config = field(cmd.config, 1000, true);
                    // Historical edits always addressed "legacy", even after a primary change.
                    const ref = cmd.ref === undefined ? "legacy" : cmd.ref;
                    const original = t.refs.find((e) => e.id === ref && e.role === "legacy");
                    requireValue(ref === "legacy" || original, "Unknown source to edit.");
                    const refs = new Map(t.refs.map((e) => [e.id, e]));
                    for (const [id, role, v] of [[ref, "legacy", cmd.legacy], ["target", "target", cmd.target]]) {
                        if (v.text || v.file || v.revision || v.kind) {
                            const next = manualRef(id, role, v);
                            checkPassage(t, next);
                            refs.set(id, next);
                        } else refs.delete(id);
                    }
                    // Preserve canonical order for replay and keep each additional excerpt's ID.
                    fields.refs = [refs.get("legacy"), refs.get("target"),
                        ...t.refs.filter((e) => e.id !== "legacy" && e.id !== "target").map((e) => refs.get(e.id))
                    ].filter(Boolean);
                    const remaining = fields.refs.filter((e) => e.role === "legacy");
                    const sibling = original && remaining.find((e) => versionOf(e) === versionOf(original));
                    fields.primary = refs.has(t.primary) ? t.primary : (cmd.ref !== undefined && sibling ? sibling : remaining[0])?.id ?? null;
                }
                const edits = Object.keys(fields).filter((k) => canonical(fields[k]) !== canonical(t[k]));
                if (!edits.length) return false;
                Object.assign(t, fields);
                const named = {
                    ...{ intent: "expected behavior", depends: "required setup", name: "name", group: "group" },
                    config: "configuration",
                    refs: fields.refs?.some((e) => e.kind === "procedure") ? "sources" : "code",
                    primary: "primary source",
                };
                mark(
                    t,
                    "Test details changed" +
                        // Older histories say only that something changed.
                        (cmd.actor === undefined
                            ? ""
                            : byline(cmd) + " · " + edits.map((k) => named[k]).join(", ")),
                );
                break;
            }
            case "older": {
                requireValue(!t.key, "Refresh the imported draft to change its sources.");
                const e = manualRef("older" + p.events.length, "legacy", cmd);
                requireValue(!!primary(t), "Add the primary source first.");
                checkPassage(t, e);
                t.refs.push(e);
                mark(t, "Earlier source added" + byline(cmd) + " · " + short(e));
                break;
            }
            case "primary": {
                const e = t.refs.find((e) => e.id === cmd.ref && e.role === "legacy");
                requireValue(e, "Select a legacy source.");
                if (e.id === t.primary) return false;
                t.primary = e.id;
                t.override = true;
                mark(t, "Primary changed" + byline(cmd) + " · " + short(e));
                break;
            }
            case "flag": {
                const q = { text: field(cmd.text, 2000), owner: single(cmd.owner), answer: null };
                t.questions.push(q);
                if (t.review) mark(t, "Question raised after review");
                log(t, (cmd.actor === undefined ? "" : "Raised" + byline(cmd) + " · ") + q.owner + " · " + q.text);
                break;
            }
            case "resolve": {
                const q = t.questions[cmd.index];
                requireValue(
                    Number.isInteger(cmd.index) && q && !q.answer,
                    "Select an unanswered question.",
                );
                q.said = { name: single(cmd.actor), answer: field(cmd.answer, 3000) };
                q.answer = q.said.name + " · " + q.said.answer;
                log(t, "Resolved · " + concern(q) + " · " + q.answer);
                break;
            }
            case "review": {
                requireValue(
                    cmd.excerpts === undefined || Array.isArray(cmd.excerpts),
                    "Invalid sign-off excerpts.",
                );
                const why = obstacle(p, t);
                requireValue(!why && !t.review, why || "Already reviewed.");
                const actor = single(cmd.actor);
                requireValue(primary(t).kind !== "procedure" || Array.isArray(cmd.excerpts),
                    "Written procedure sign-off must list all reviewed excerpts.");
                // Sign-offs made before excerpts were listed keep their original wording.
                const sides = [primary, target].map((side) => {
                    const lead = side(t);
                    if (cmd.excerpts === undefined) return [lead];
                    const refs = covered(t, side);
                    requireValue(
                        refs.every((e) => cmd.excerpts.includes(e.id)),
                        "The sign-off omits the compared code.",
                    );
                    return refs;
                });
                requireValue(
                    cmd.excerpts === undefined || sides.flat().length === cmd.excerpts.length,
                    "The sign-off lists an unknown excerpt.",
                );
                t.review = { actor, at, rev: t.rev, excerpts: sides.flat().map((e) => e.id) };
                t.past = true;
                t.reason = "";
                log(
                    t,
                    "Reviewed by " +
                        actor +
                        " · " +
                        span(sides[0]) +
                        " → " +
                        span(sides[1]) +
                        t.depends.map((id) => " · setup #" + id + " r" + get(p, id).rev).join(""),
                );
                break;
            }
            case "amend":
                if (!amend(t, cmd, log)) return false;
                break;
            case "reopen":
                requireValue(t.review, "Review is already open.");
                mark(t, "Review reopened" + byline(cmd));
                break;
            case "evidence": {
                requireValue(
                    ["Mock", "Physical", "Document", "Unknown", "Finding", "Response"].includes(cmd.kind),
                    "Select an evidence basis.",
                );
                const text = field(cmd.text, 3000);
                if (cmd.kind === "Finding") {
                    // A finding documents something for the audit without blocking the test.
                    const actor = single(cmd.actor);
                    t.evidence.push({ kind: cmd.kind, text, actor, rev: t.rev, at });
                    log(t, "Finding by " + actor + " · " + text);
                    break;
                }
                if (cmd.kind === "Response") {
                    // Answers an agent note of any kind. Decisions on blocking notes use resolve.
                    const note = Number.isInteger(cmd.note) && t.notes[cmd.note];
                    requireValue(note, "That note no longer exists. Reopen the test and try again.");
                    requireValue(
                        !["question", "conflict"].includes(note.kind),
                        "Answer this question instead of responding to it.",
                    );
                    const actor = single(cmd.actor);
                    const identity = identify(note);
                    const e = {
                        ...{ kind: cmd.kind, text, actor, rev: t.rev, at },
                        ...{ note: identity, about: note.title, said: canonical(note) },
                        cited: cited(t, note),
                        ...(note.ask ? { ask: note.ask } : {}),
                    };
                    t.evidence.push(compare(t, e));
                    log(t, "Response by " + actor + " to “" + note.title + "” · " + text);
                    break;
                }
                t.evidence.push({
                    ...{ kind: cmd.kind, text, rev: t.rev, at },
                    ...(cmd.actor === undefined ? {} : { actor: single(cmd.actor) }),
                });
                log(t, cmd.kind + " evidence" + byline(cmd) + " · " + text);
                break;
            }
            default:
                throw Error("Unknown project operation.");
        }
        p.events.push({ at, cmd });
        return true;
    }
    function replay(file) {
        if (file?.format === format) readable(file);
        const valid = file?.format === format && Array.isArray(file.events) && file.events.length <= 20000;
        const bytes = valid && size(file);
        requireValue(valid && bytes <= backupLimit(file), "Invalid or oversized project backup.");
        const p = project(file.name);
        let larger = false;
        for (const event of file.events) {
            requireValue(typeof event?.at === "string", "Missing review timestamp.");
            requireValue(apply(p, event.cmd, event.at, bytes <= maxDraft), "Unexpected empty project operation.");
            // Another tool can share code that this app writes out in each test, or number it in another order.
            const { type, data } = event.cmd;
            if (type !== "import" || !data.texts) continue;
            const { cmd: { data: kept } } = p.events.at(-1);
            larger ||= data.texts.some((text, i) => text !== kept.texts?.[i]);
        }
        requireValue(!larger || size(record(p)) <= maxBytes, "Project backup exceeds 24 MiB in the form that this app keeps.");
        return p;
    }
    function concern(q) {
        if (!q.agent) return q.text;
        const label = q.index === null ? "Previous draft" : "Note " + (q.index + 1);
        return (
            label +
            " · " +
            q.kind +
            " · " +
            q.text +
            " · " +
            q.explanation +
            (q.index === null ? "\n" + q.provenance : " · " + q.locations)
        );
    }
    function handoff(p) {
        const lines = [
            p.name,
            "Manual code review · " +
                p.tests.filter((t) => t.review).length +
                " of " +
                p.tests.length +
                " reviewed",
            "Evidence references do not establish bench qualification.",
        ];
        for (const t of p.tests) {
            lines.push(
                "",
                "#" + t.id + " · " + t.group + " / " + t.name + " · " + status(p, t) + " · r" + t.rev,
                t.key && t.key + " · " + t.generator,
                t.config,
                t.intent,
                "Primary · " + short(primary(t)),
                "Implementation · " + short(target(t)),
                t.depends.length ? "Requires " + t.depends.map((id) => "#" + id).join(", ") : "",
                t.reason,
            );
            for (const e of t.refs) {
                const symbol = e.kind === "procedure" ? "" : e.symbol;
                lines.push([e.id, short(e), symbol, e.sha256].filter(Boolean).join(" · "));
            }
            for (const n of t.notes)
                lines.push(
                    "Agent " + n.kind + " · " + n.title,
                    n.explanation,
                    n.ask && "Clarification requested · " + n.ask,
                    n.impact,
                    n.next,
                    n.citations
                        .map(
                            (c) =>
                                c.excerpt +
                                " L" +
                                c.from +
                                "–" +
                                c.to +
                                (c.match ? " · match " + c.match : "") +
                                (c.comment ? " · " + c.comment : ""),
                        )
                        .join("\n"),
                );
            for (const q of t.questions)
                lines.push(
                    (q.answer ? "Answered" : "OPEN") +
                        " · " +
                        q.owner +
                        " · " +
                        concern(q) +
                        " · " +
                        (q.answer || ""),
                );
            for (const e of t.evidence)
                lines.push((e.rev !== t.rev ? "Previous " : "") + e.kind + (e.actor ? " by " + e.actor : "") + (e.about ? " to “" + e.about + "”" : "") + (e.kind === "Response" && answers(t, e).some((n) => earlier(n, e)) ? " (given before this request)" : "") + " · " + e.text + " · " + e.at);
            for (const h of t.history) lines.push(h.at + " · r" + h.rev + " · " + h.message);
        }
        return lines.filter((x) => x != null).join("\n");
    }
    return {
        format,
        level,
        readable,
        project,
        record,
        replay,
        apply,
        get,
        primary,
        target,
        versionOf,
        versions,
        covered,
        listed,
        where,
        locationName,
        passage,
        short,
        blocked,
        status,
        obstacle,
        handoff,
        concern,
        responses,
        earlier,
        signatures,
        compact,
        unanswered,
        title,
        size,
        canonical,
        maxBytes,
        maxDraft,
        versionBytes,
    };
}
if (typeof module !== "undefined") module.exports = createModel;
