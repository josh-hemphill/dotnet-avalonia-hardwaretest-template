// A collection lists test suites and points at one ordinary project per suite.
// It never holds review decisions. Those stay in each project's own history.
// One collection file carries everything. Each suite in it has a fresh draft, a
// project with its history, or neither when the draft is still expected.
function createCollections(M, { displayedName, hasName, plain, suiteLabel, copyName, similar, closest, stem, stems, saved, outer, apart, contentMatches, retryLoose }) {
    const format = "hardwaretest-review-collection/1";
    const maxSuites = 200;
    // An old collection gains one marker of its own and at most one
    // per suite when exported by this version.
    const maxBytes = 200 * 1024 * 1024 + (maxSuites + 1) * M.versionBytes;
    // The one suite with this name. Exact spelling wins over a similar one.
    function called(suites, names) {
        const near = similar(suites, names);
        if (near.length > 1)
            throw Error(
                "More than one suite here has a name like this: " +
                    near.map((s) => "“" + s.name + "”").join(", ") +
                    ". Load the file from the suite it belongs to.",
            );
        return near[0];
    }
    const line = (s, what, optional = false) => {
        s = String(s ?? "").trim();
        if ((!s && !optional) || s.length > 160 || /[\r\n\0]/.test(s))
            throw Error("Enter " + what + " on one line, up to 160 characters.");
        return s;
    };
    const token = (s, what) => {
        if (typeof s !== "string" || !/^[A-Za-z0-9][A-Za-z0-9_.-]{0,79}$/.test(s))
            throw Error("Invalid " + what + " in the collection file.");
        return s;
    };
    const suite = (name, id = crypto.randomUUID()) => ({
        id,
        name: line(name, "a suite name"),
        key: null,
        project: null,
    });
    function details(name, auditor = "", summary = "") {
        if (typeof summary !== "string" || summary.length > 12000)
            throw Error("Keep the scope and conclusions under 12,000 characters.");
        return {
            name: line(name, "a collection name"),
            auditor: line(auditor, "the auditor", true),
            summary: summary.trim(),
        };
    }
    function create(name, auditor, summary, id = crypto.randomUUID(), edited = new Date().toISOString()) {
        return { id, edited, ...details(name, auditor, summary), suites: [] };
    }
    // Where two copies meet, the newest names and notes win. So only a change to one of
    // them counts as an edit, not a form saved as it was or a suite added or removed.
    function stamp(next, old) {
        const text = (v) => String(v ?? "").replace(/\r\n?/g, "\n").trim();
        const was = new Map(old.suites.map((s) => [s.id, s.name]));
        const same =
            ["name", "auditor", "summary"].every((k) => text(next[k]) === text(old[k])) &&
            next.suites.every((s) => !was.has(s.id) || was.get(s.id) === s.name);
        if (same) return { ...next, edited: old.edited };
        // A local edit follows the imported copy even when the other
        // computer's clock is ahead, or both writes share a millisecond.
        const time = new Date(Math.max(Date.now(), Date.parse(old.edited) + 1));
        if (Number.isNaN(time.getTime())) throw Error("Cannot advance this collection’s edit time. Check its source file.");
        return { ...next, edited: time.toISOString() };
    }
    // Expected suites keep missing drafts visible. `skipped` collects the names that
    // were already listed, with the suite each one matched.
    function expect(col, names, skipped = []) {
        const next = structuredClone(col);
        for (const name of names) {
            const same = next.suites.find((s) => plain(s.name) === plain(name));
            if (same) {
                skipped.push([name, same.name]);
                continue;
            }
            next.suites.push(suite(name));
        }
        if (next.suites.length > maxSuites) throw Error("Split collections larger than 200 suites.");
        return next;
    }
    const imports = (p) => p.events.filter((e) => e.cmd.type === "import").map((e) => e.cmd.data.project);
    const keyOf = (p) => imports(p)[0] ?? null;
    // The suite that already holds one of these project IDs. A project can have loaded
    // several drafts, and all of them belong to its suite.
    function owner(suites, projects, keys) {
        for (const s of suites) {
            const p = projects.get(s.project);
            const key = keys.find((k) => (p ? imports(p) : [s.key]).includes(k));
            if (key) return { name: s.name, key };
        }
    }
    const taken = ({ name, key }) => Error("The suite “" + name + "” already uses the project ID " + key + ".");
    // The same for one suite in a file that nobody has checked yet.
    const packedKeys = (s) =>
        s.project
            ? [s.project.events ?? []].flat().filter((e) => e?.cmd?.type === "import").map((e) => e.cmd.data?.project)
            : [s.draft?.project];
    const packedKey = (s) => packedKeys(s)[0];
    // Use the same replay check for every reservation in a batch.
    const readableKeys = (input, loads, replayed) => !input.data || !loads(input) ? [] :
        input.kind === "backup" ? imports(replayed(input.data)) : [input.data.project];
    // Loading a draft inside an open suite has to follow the same rule as loading it
    // from the overview. One project ID belongs to one suite.
    function accepts(col, projects, id, p, key) {
        const s = col.suites.find((x) => x.project === id);
        if (!s || imports(p).includes(key)) return;
        const other = owner(col.suites.filter((x) => x !== s), projects, [key]);
        if (other) throw taken(other);
        if (keyOf(p))
            throw Error(
                "This draft has the project ID " +
                    key +
                    " but the suite uses " +
                    keyOf(p) +
                    ". Import it on the collection page to add it as its own suite.",
            );
    }
    // Anything beyond loading a draft is work a person did.
    const human = (p) => p.events.some((e) => e.cmd.type !== "import");
    const reviewActions = new Set(["review", "resolve", "flag", "evidence", "amend"]);
    const hasReviewWork = (p) => p.events.some((e) => reviewActions.has(e.cmd.type));
    function stats(p) {
        const counts = {};
        const open = [],
            findings = [],
            reviewers = new Set();
        let last = "";
        for (const t of p.tests) {
            const state = M.status(p, t);
            counts[state] = (counts[state] || 0) + 1;
            for (const q of t.questions) if (!q.answer) open.push({ test: t, question: q });
            for (const e of t.evidence) if (e.kind === "Finding") findings.push({ test: t, finding: e });
            if (t.review) reviewers.add(t.review.actor);
        }
        for (const e of p.events) if (e.at > last) last = e.at;
        return {
            tests: p.tests.length,
            reviewed: p.tests.filter((t) => t.review).length,
            counts,
            open,
            findings,
            started: hasReviewWork(p),
            reviewers: [...reviewers],
            last,
        };
    }
    // Code edits also save the collection. Decisions check the current size inside the save.
    const editsCode = (cmd) => ["import", "edit", "older", "add"].includes(cmd.type);
    const states = ["No draft yet", "Not started", "In progress", "Complete"];
    const state = (x) =>
        !x ? states[0] : !x.started ? states[1] : !x.tests || x.reviewed < x.tests ? states[2] : states[3];
    const suiteName = (name) => line(name, "a suite name");
    function sameNameIds(suites, row, name = row.name) {
        const labels = new Set([displayedName(name), displayedName(row.name)]);
        const other = suites.filter((s) => s.id !== row.id && labels.has(displayedName(s.name)));
        if (other.length) return other.map((s) => s.id);
    }
    // Downloaded backups may still carry an earlier suite label. Keep
    // recent names locally for conflict checks only, never for placement.
    function renameSuite(row, name, project) {
        const next = suiteName(name);
        if (next !== row.name && manualHistory(project))
            row.previousNames = [row.name, ...(row.previousNames ?? []).filter((x) => x !== next && x !== row.name)].slice(0, 8);
        row.name = next;
    }
    // Put existing projects into the collection, given as [id, project].
    function attach(col, projects, chosen) {
        const next = structuredClone(col),
            all = new Map(projects),
            place = new Map();
        const empty = () => next.suites.filter((s) => !projects.has(s.project) && ![...place.values()].includes(s));
        const named = () => empty().filter((s) => !s.key);
        // Every project first gets the suite that is certainly its own, whatever the order. One
        // that only has a similar name is left when two of them fit it, or when another suite
        // has the exact name. A project without a suite becomes one of its own.
        for (const find of [
            (p) => empty().find((s) => keyOf(p) && s.key === keyOf(p)),
            (p) => called(named().filter((s) => hasName([p.name], s.name)), [p.name]),
            (p) =>
                chosen.some(([id, x]) => x !== p && !place.has(id) && plain(x.name) === plain(p.name))
                    ? undefined
                    : called(closest(next.suites, named(), [p.name]), [p.name]),
        ])
            for (const [id, p] of chosen) {
                const s = !place.has(id) && find(p);
                if (s) place.set(id, s);
            }
        for (const [id, p] of chosen) {
            const clash = owner(next.suites.filter((s) => all.has(s.project)), all, imports(p));
            if (clash) throw taken(clash);
            const s = place.get(id) ?? suite(suiteLabel(p.name));
            if (!place.has(id)) next.suites.push(s);
            Object.assign(s, { key: keyOf(p), project: id });
            delete s.needsDraft;
            all.set(id, p);
        }
        if (next.suites.length > maxSuites) throw Error("Split collections larger than 200 suites.");
        return next;
    }
    // Formatting a backup can reorder object keys without changing the review.
    const sameEvent = (a, b) => a === b || (a.at === b.at && a.cmd.type === b.cmd.type && M.canonical(a) === M.canonical(b));
    const startsWith = (long, short) =>
        short.length <= long.length && short.every((e, i) => sameEvent(e, long[i]));

    // Two copies of a suite can each hold something the other lacks. Keep the history
    // of `base` and add the drafts only `other` has, which reopens what they change.
    // `both` stays undefined when they change nothing, such as by only leaving tests out.
    function combine(base, other, what) {
        const loads = (p) =>
            p.events
                .filter((e) => e.cmd.type === "import")
                .map((e) => ({ at: e.at, data: e.cmd.data, text: M.canonical(e.cmd.data) }));
        const here = loads(base),
            there = loads(other),
            last = here.at(-1) ?? { at: "" };
        // Follow the other history through this one in order. A draft that comes back
        // after a later one is a change too, so having seen it before is not enough.
        let known = 0,
            from = 0;
        for (; known < there.length; known++) {
            const found = here.findIndex((e, i) => i >= from && e.text === there[known].text);
            if (found < 0) break;
            from = found + 1;
        }
        const fresh = there.slice(known),
            end = there.at(-1);
        // Without a clear order, let a person decide which draft is current. The same time
        // says nothing, unless one history simply goes on where the other one stops.
        const continued = known > 0 && from === here.length && there[known - 1].at === last.at;
        const unclear = fresh.length
            ? fresh.some((e) => e.at < last.at || (e.at === last.at && !continued))
            : end && end.text !== last.text && (end.at > last.at || (end.at === last.at && here[from - 1].at !== end.at));
        if (unclear) throw Error(what);
        const result = structuredClone(base);
        const added = fresh.filter((e) => M.apply(result, { type: "import", data: e.data }));
        return { both: added.length ? result : undefined, drafts: fresh.map((e) => e.data) };
    }

    // Tests that the newest draft they came from no longer has. They stay in the project.
    // The history has no entry for a draft whose only change was leaving tests out, so
    // `drafts` lists the ones that were just loaded.
    function absent(p, drafts, onlyProject) {
        const newest = new Map();
        if (!onlyProject)
            for (const e of p.events) if (e.cmd.type === "import") newest.set(e.cmd.data.project, e.cmd.data);
        for (const d of drafts) newest.set(d.project, d);
        const present = new Set([...newest].flatMap(([id, d]) => d.tests.map((t) => id + "/" + t.id)));
        return p.tests.filter((t) => t.key && (!onlyProject || t.key.startsWith(onlyProject + "/")) &&
            !present.has(t.key)).length;
    }

    // Whether a draft only takes tests back to what the project held for them before.
    // The order in which drafts were loaded does not say which one is newer.
    function returns(p, draft) {
        const now = new Map(p.tests.map((t) => [t.key, t.signature]));
        const changed = M.signatures(draft).filter(([key, s]) => now.get(key) !== s);
        if (!changed.length || changed.some(([key]) => !now.has(key))) return false;
        const held = new Set(
            p.events
                .filter((e) => e.cmd.type === "import" && e.cmd.data.project === draft.project)
                .flatMap((e) => M.signatures(e.cmd.data).map(String)),
        );
        return changed.every((x) => held.has(String(x)));
    }

    // Reviews that `after` reopened.
    const lost = (before, after) =>
        before.tests.filter((t) => t.review && !M.get(after, t.id).review).length;

    // Work out what a set of chosen files would change. Nothing is stored here.
    // `projects` maps a project ID to its current contents. `target` is the index
    // of one suite when the reviewer loads a file for that suite specifically.
    function misfiled({ filed, meant, referenced, backup, alternatives }, embedded = false) {
        const detail = alternatives ? "The " + (referenced ? "reference" : "entry") + " is for “" + filed +
            "” but the backup also matches " + alternatives.map((n) => "“" + n + "”").join(", ") + ". " :
            referenced ? "The reference is for “" + filed + "” but the backup fits “" + meant + "”. " :
            "The file name fits “" + filed + "” but its contents fit “" + meant + "”. ";
        if (backup) return Error(detail + "Project “" + backup + "” may share a template. " +
            "Compare the reviews. If the backup is inside a collection, save its complete record as a separate JSON file. " +
            "Load the backup from the intended suite’s menu.");
        return Error(detail + (embedded ? "Correct the entry name in the collection and import it again." :
            "Load the file from the suite it belongs to."));
    }
    // The files and packed suites that fit each suite, whatever their order. One that the ID
    // settles only fits its own, unless that suite is `brought`: a file added it because the
    // listed ones did not fit. The file name counts when the contents fit no suite. One that
    // cannot be loaded fits nothing, so it never keeps a suite from the others.
    // A project made by hand has no ID, so its name stands for it.
    const same = (kind, data) => packedKey({ [kind === "backup" ? "project" : "draft"]: data }) ?? "\0" + displayedName(data.name);
    const sameLabel = (a, b) => displayedName(a) === displayedName(b);
    // Browsers append a repeat count before the final extension.
    // Strip it only from the app's project download suffix.
    const downloadName = (file) => file.replace(/(\.project)(?: ?\(\d+\))+(?=\.json$)/i, "$1");
    // Keep the relative path for reports. Only file inputs have paths. A key
    // inside a collection, such as "/CS low", is already a suite label.
    function labels({ file, kind, data, name }, names) {
        // An unpacked entry already supplies its suite name. Its report
        // label adds no file name, even when it has a slash or extension.
        if (name !== undefined) return { label: [] };
        const leaf = file.split("/").at(-1);
        return kind === "backup" ? outer(downloadName(leaf), data.name, names) : { label: [stem(leaf, names)] };
    }
    const sameBlank = (local, incoming) => local && !local.events.length &&
        incoming && !incoming.events.length && local.name === incoming.name;
    // The overview treats a missing link as an unfilled suite. Damaged
    // records fail during replay, before the collection can be opened.
    const emptySlot = (s, projects) => !s.key && !projects.get(s.project)?.events.length;
    // Use the same names when reserving slots and applying files. An
    // incoming packed suite can reveal a conflict, but must not steal
    // an existing name match (for example Rail-A and Rail_A).
    function filenameConflict(input, { listed, listings, incoming }, own, owner, free) {
        if (input.name !== undefined) return;
        const { label } = labels(input, listed.map((s) => s.name));
        const key = input.kind === "draft" ? input.data.project : packedKey({ project: input.data });
        const intended = owner ?? incoming?.get(key);
        // Test the available slots as well as the original listings.
        // A taken namesake must not mask a conflict between free rows.
        if (free && !intended) {
            const conflict = apart(similar(free, label), contentMatches(free, own));
            if (conflict) return conflict;
        }
        let filed = similar(listed, label);
        const local = filed.length && !intended && apart(filed, contentMatches(listed, own));
        if (local) return local;
        if (!filed.length && listings.length > listed.length) {
            const full = labels(input, listings.map((s) => s.name));
            filed = similar(listings, full.label);
        }
        if (!filed.length) return;
        const conflict = apart(filed, intended ? [intended] : contentMatches(listings, own));
        // An agent can name a draft after its stable ID even when the
        // suite has been renamed. Confirm that owner in the batch.
        if (conflict && owner?.project && input.kind === "draft" &&
            owner.key === input.data.project && label[0] === input.data.project)
            conflict.confirm = true;
        return conflict;
    }
    // Recognize either name during a rename, without making a second
    // slot available or applying a proposed edit before its file loads.
    function filenameListings(col, next, inputs) {
        const listings = next.suites.slice();
        const names = new Map(listings.map((s) => [s.id, s.name]));
        for (const s of col.suites)
            if (names.has(s.id) && names.get(s.id) !== s.name) listings.push(s);
        for (const input of inputs) {
            if (input.deferred) listings.push(input.deferred);
            if (input.replacement?.name) listings.push({ name: input.replacement.name });
            const id = input.nameOwner ?? input.id;
            if (input.rename && input.edited === next.edited && names.has(id) && names.get(id) !== input.rename)
                listings.push({ id, name: input.rename });
        }
        return listings;
    }
    function claims(suites, projects, chosen, brought, loads, replayed, listings) {
        const names = suites.map((s) => s.name),
            listed = suites.filter((s) => !brought.has(s.id)),
            found = new Map(suites.map((s) => [s.id, []]));
        const all = chosen.flatMap((x) => {
            if (x.kind === "collection")
                return packed(x)
                    .map((s) => ({ s, kind: s?.project ? "backup" : "draft", data: s?.project ?? s?.draft }))
                    .filter((e) => e.data && loads(x) && loads(e))
                    .map(({ s, kind, data }) => ({ from: s, id: s.id, key: packedKey(s), keys: packedKeys(s),
                        same: same(kind, data), own: [s.name], label: [] }));
            if (!x.data || !loads(x)) return [];
            const backup = x.kind === "backup";
            const key = packedKey({ [backup ? "project" : "draft"]: x.data });
            const claim = { from: x, id: x.id, key, same: same(x.kind, x.data) };
            if (x.id) return [{ ...claim, keys: readableKeys(x, loads, replayed), own: [x.name], label: [] }];
            const { label, picks } = labels(x, names);
            return [{ ...claim, own: [x.name, backup ? x.data.name : key].filter(Boolean), label: picks ?? label, standalone: true }];
        });
        // A packed review can identify a misfiled download before its
        // row has loaded. Use only unique, readable claims, and only
        // for conflict checks. A reservation alone cannot place a file.
        const incoming = new Map(), rows = new Map(suites.map((s) => [s.id, s]));
        for (const c of all) {
            if (!c.id) continue;
            const row = c.from.deferred ?? (c.from.listingId ? rows.get(c.id) : c.from);
            if (!row?.name) continue;
            for (const key of c.keys) {
                if (!key) continue;
                if (!incoming.has(key)) incoming.set(key, row);
                else if (incoming.get(key)?.id !== row.id) incoming.set(key, null);
            }
        }
        const filenames = { listed, listings, incoming };
        const byInput = new Map(), readableIds = new Set(), incomingBlanks = new Set();
        const holders = new Map();
        for (const s of suites) {
            if (s.key) holders.set(s.key, s);
            if (projects.has(s.project)) for (const key of imports(projects.get(s.project))) holders.set(key, s);
        }
        for (const c of all) {
            let sure = suites.find((s) => c.id && s.id === c.id) ?? holders.get(c.key);
            // The backup cannot be applied if even one of its drafts belongs elsewhere.
            const backup = replayed(c.from.kind === "backup" ? c.from.data : c.from.project);
            c.blank = backup?.events.length === 0;
            // Include loose entries and other files before resolving
            // destinations. A damaged listing cannot use their draft IDs.
            const ids = backup ? imports(backup) : [c.key];
            for (const id of ids) if (id) readableIds.add(id);
            if (backup && ids.some((id) => holders.has(id) && holders.get(id) !== sure)) continue;
            // Reserve the suite the backup will actually update. A
            // renamed project can leave its old name free for a draft.
            if (!sure && backup) {
                try {
                    sure = backupHolder(listed, projects, backup, c.key, c.from.name);
                } catch {
                    // Planning reports the ambiguity. A refused file has no claim.
                    continue;
                }
            }
            const conflict = c.standalone && filenameConflict(c.from, filenames, c.own, sure);
            if (conflict && !conflict.confirm) continue;
            byInput.set(c.from, c);
            if (sure) found.get(sure.id).push({ ...c, sure: true });
            if (sure && !brought.has(sure.id)) continue;
            const fits = similar(listed, c.own);
            // An exact file name narrows a similar match inside the file.
            // It cannot also reserve a sibling that only looks like that name.
            const candidates = fits.length ? fits : similar(listed, c.label);
            for (const s of closest(listed, candidates, [...c.own, ...c.label]))
                if (!backup || !s.needsDraft || (c.key === s.name && backup.name === s.name)) found.get(s.id).push(c);
        }
        // The exact name inside a file says more than its file name, and that more than a similar one.
        const rank = (c, s) => (hasName(c.own, s.name) ? 3 : hasName(c.label, s.name) ? 2 : 1);
        // True when a file has to leave this suite to the one it belongs to or that fits it
        // better. When two fit it equally well both leave it, unless both have exactly its name
        // inside. Then either can have it, and their IDs keep the choice the same in any order.
        const leaves = (s, from) => {
            // A new listing from another collection needs an exact
            // name. A blank can share the slot with work from a peer.
            const me = byInput.get(from);
            if (!found.has(s.id)) return !hasName([from.name], s.name) ||
                (brought.has(s.id) && !!me && !me.blank && !incomingBlanks.has(s.id));
            // A missing or unreadable draft keeps its own listing. It cannot take an
            // expected suite by a similar name from a draft that will actually load.
            if (!me) {
                // A bare row and its payload in a second file can agree
                // exactly even when the local label differs in punctuation.
                const bare = !from.project && !from.draft && !from.unread && !from.needsDraft && emptySlot(s, projects);
                return !hasName([from.name], s.name) && found.get(s.id).some((c) => !bare || !hasName(c.own, from.name));
            }
            // An event-free listing can share an exact slot with a
            // download. Allocating a new ID here would add a duplicate
            // before the histories can be compared.
            const exact = !from.loose && hasName([from.name], s.name) && !s.key && !s.needsDraft;
            const mine = rank(me, s);
            return (found.get(s.id) ?? []).some((c) => {
                if (c.same === me.same) return false;
                // Loose templates yield to work during unpacking, but
                // still compete with one another when no work arrives.
                if (!me.blank && c.blank && c.from.kind === "backup" && !c.from.listingId && !c.id) return false;
                if (me.blank !== c.blank && !from.loose && !c.from.loose && emptySlot(s, projects) &&
                    !s.needsDraft && me.own.some((name) => hasName(c.own, name))) return false;
                // Check both directions. Either packed row can be the one
                // whose ID already matches this slot.
                if (exact && me.blank !== c.blank && !c.from.loose &&
                    (hasName(c.own, s.name) || (me.blank && !c.from.listingId && c.from.kind))) return false;
                const other = rank(c, s);
                return c.sure || other > mine || (other === mine && (mine < 3 || c.same < me.same));
            });
        };
        return { leaves, readableIds, incomingBlanks, filenames };
    }
    // Restore as copy deliberately creates independent work. A matching
    // name and history can explain a relationship, not choose a destination.
    // Apply the same shortening as Restore as copy, including for a
    // copy of a copy. Once the prefix fills up the name stops growing.
    function copyOf(candidate, original) {
        if (!candidate.endsWith(" (copy)")) return false;
        let name = copyName(original, 170);
        while (name !== candidate) {
            if (name.length >= candidate.length) return false;
            const next = copyName(name, 170);
            if (next === name) return false;
            name = next;
        }
        return true;
    }
    const copyPair = (a, b) => copyOf(b, a) || copyOf(a, b);
    function copySources(suites, projects, backup) {
        if (!backup.name.endsWith(" (copy)") || !backup.events?.length) return [];
        return suites.filter((s) => {
            const p = projects.get(s.project);
            if (!p?.events.length || ![p.name, s.name].some((n) => copyOf(backup.name, n))) return false;
            // The original and the copy can both gain work after the split.
            return p.events[0].cmd.type !== "import" && sameEvent(p.events[0], backup.events[0]);
        }).map((s) => s.name);
    }
    // A manual suite can later receive its first draft. Its project ID
    // cannot identify the earlier copy. Follow a nonempty shared history
    // in either direction, and report branches instead of adding a twin.
    function backupHolder(suites, projects, backup, key, label) {
        const name = backup.name;
        if (typeof name !== "string" || name.length > 180) return;
        if (name.length > 160 && !suites.some((s) => projects.get(s.project)?.name === name)) {
            const related = copySources(suites, projects, backup);
            if (related.includes(label ?? suiteLabel(name)))
                throw Error("This copy shares review history with " + related.map((n) => "“" + n + "”").join(", ") +
                    ". The shortened name is ambiguous. Open the intended suite to compare the reviews.");
        }
        const events = backup.events;
        if (Array.isArray(events) && events.length && events[0]?.cmd?.type !== "import") {
            const linked = [], aliases = [];
            let diverged = false;
            for (const s of suites) {
                const p = projects.get(s.project);
                if (!p?.events.length || p.events[0].cmd.type === "import" || (s.key && key)) continue;
                const transition = !!key !== !!s.key;
                const common = sameEvent(p.events[0], events[0]);
                // A download can carry the suite's new label instead of the
                // project name. A truncated label alone cannot establish this.
                const shortened = s.name !== p.name && s.name === suiteLabel(p.name);
                if (p.name !== name && !transition && shortened && plain(s.name) === plain(label ?? suiteLabel(name))) continue;
                const sameName = sameLabel(p.name, name) || ((transition || common) && hasName([name, label], s.name));
                if (!sameName && (!common || copyPair(p.name, name) || copyPair(s.name, name))) continue;
                // A former name still needs an explicit destination when
                // both reviewers have added work since their shared start.
                if (!sameName) aliases.push(s.name);
                else if (startsWith(p.events, events) || startsWith(events, p.events)) linked.push(s);
                else if (common) diverged = true;
            }
            if (linked.length > 1)
                throw Error("More than one suite holds this review history. Load the backup from the intended suite.");
            if (linked.length) {
                const [s] = linked;
                // A populated namesake requires choosing the row even when
                // only its spacing or encoding differs. Empty alternatives
                // are also checked at confirmation before saving.
                if (key || s.key || s.name !== name || (label && label !== name) ||
                    !suites.some((x) => x !== s && !x.key &&
                        (x.name === s.name || (projects.has(x.project) && hasName([s.name], x.name))))) return s;
            } else if (diverged)
                throw Error("Both copies contain different review work. The one here was kept. Open the backup separately to compare.");
            else if (aliases.length)
                throw Error("This backup shares review history with " + aliases.map((n) => "“" + n + "”").join(", ") +
                    ". Load it from the intended suite.");
        }
        if (key) return;
        // Loose files also match on the unshortened name. Packed entries
        // carry their own label, which might be an explicit rename.
        const explicit = label !== undefined;
        const matches = new Set((explicit ? [label] : [suiteLabel(name), name]).map(plain));
        label ??= suiteLabel(name);
        const holders = suites.filter((s) => !s.key && projects.has(s.project) && matches.has(plain(s.name)));
        const full = (s) => projects.get(s.project).name;
        if (!holders.length || (name.length <= 160 && holders.every((s) => full(s).length <= 160))) return;

        // Older exports used the suite label, as do explicitly renamed
        // suites. Only a unique, literal label can identify such a backup.
        const exact = holders.filter((s) => name === label ? s.name === label : full(s) === name);
        // An explicit suite label can identify an empty listing even if
        // the project was renamed. Never infer that from truncation alone.
        const listed = (explicit || name === label) && suites.some((s) => !s.key && !s.project && s.name === label);
        if (listed && !exact.length && !holders.some((s) => s.name === label)) return;
        if (listed && (!exact.length || name === label)) {
            throw Error("More than one suite here has this name. Load the file from the suite it belongs to.");
        }
        const holder = exact.length === 1 && projects.get(exact[0].project);
        // Without any common history an old, shortened backup cannot be
        // distinguished from an unrelated project named by the label.
        if (!holder || (name !== holder.name && name === suiteLabel(holder.name) &&
            !holder.events.length && backup.events?.length))
            throw Error("The shortened name does not identify one project. Open the intended suite and load its backup there.");
        return exact[0];
    }
    const earlierManual = (p, backup) => backup?.events.length && startsWith(p.events, backup.events);
    // Unreadable histories can warn of a conflict but never authorize
    // an assignment. A manual review may have no draft ID at all.
    function manualHint(s, held, backup) {
        const first = held.events[0], start = backup.events?.[0];
        if (first?.cmd.type === "import" || start?.cmd?.type === "import") return false;
        // The same name cannot hide an independent listing when the
        // first recorded actions are distinct, even on an unreadable row.
        if (first && start?.cmd?.type && start.at && !sameEvent(first, start)) return false;
        if (typeof backup.name === "string" && (copyPair(held.name, backup.name) || copyPair(s.name, backup.name)))
            return false;
        return backup.name === held.name || backup.name === s.name ||
            (first && start?.cmd?.type === first.cmd.type && sameEvent(first, start));
    }
    function blockedOwners(mapped, refused, projects, reference) {
        // A separately listed local suite can be named independently of
        // the refused records. Its name must wait for a corrected import.
        const rejectedKeys = new Set([...refused].flatMap(packedKeys));
        if (reference) rejectedKeys.add(reference);
        // Manual reviews have no draft ID. A shared starting event also
        // identifies a fork, even when the project or suite was renamed.
        // These clues can hold a name back, never authorize an import.
        const backups = [...refused].map((entry) => entry.project).filter(Boolean);
        return new Set(mapped.filter((s) => {
            const held = projects.get(s.project);
            if (!held) return false;
            if (imports(held).some((key) => rejectedKeys.has(key))) return true;
            return backups.some((backup) => manualHint(s, held, backup));
        }).map((s) => s.id));
    }
    function protectNames(suites, refused, col, projects, sourceId, copying = false) {
        if (!refused.size) return suites;
        // A file with independent IDs can still relabel a stored suite
        // through a unique name match. Protect that listing too.
        const mapped = mapListings({ suites }, col, projects);
        const blocked = blockedOwners(mapped, refused, projects);
        // Misfiled and competing loose entries can be rejected after
        // placement, including before a destination was found. Protect
        // their last accepted listing even after a local rename.
        const remembered = new Map(), resolvedHints = new Set();
        if (sourceId && sourceId === col.id && col.suites.some((s) => s.pairedRow)) {
            const listed = new Set(suites.map((s) => s.id));
            for (const entry of refused) {
                if (!looseEntry(entry)) continue;
                const owners = blockedOwners(col.suites, [entry], projects);
                if (owners.size !== 1) continue;
                const [id] = owners;
                const owner = col.suites.find((s) => s.id === id), pair = owner.pairedRow;
                if (!pair || listed.has(id) || !listed.has(pair.listing) || listed.has(pair.id)) continue;
                if (pair.key && !packedKeys(entry).includes(pair.key)) continue;
                if (mapped.some((s, i) => s.id === pair.listing && col.suites[i] !== owner)) continue;
                const prior = remembered.get(pair.listing);
                remembered.set(pair.listing, prior === undefined || prior === id ? id : null);
                const slot = suites.find((s) => s.id === pair.listing);
                if (slot.hints?.every((hint) => hint && (entry.looseFile === hint || packedKeys(entry).includes(hint))))
                    resolvedHints.add(slot);
            }
        }
        // A collector listing can be left bare when several loose
        // entries compete for its ID. Treat that just like one damaged
        // direct entry. Never let the alias reserve a corrected retry.
        const rejected = new Map();
        for (const entry of refused) {
            if (!looseEntry(entry)) continue;
            // A backup can be listed under any of its draft IDs.
            for (const key of new Set(packedKeys(entry).filter(Boolean))) {
                if (!rejected.has(key)) rejected.set(key, []);
                rejected.get(key).push(entry);
            }
        }
        return suites.flatMap((s) => {
            if (s.draft || s.project || s.loose || s[fallbackId]) return s;
            const prior = remembered.get(s.id);
            if (s.unread?.length && !(prior && resolvedHints.has(s))) return s;
            if (prior) return { ...s, id: copying ? s.id : prior, [fallbackId]: prior, unread: [] };
            if (rejected.has(s.id) && !col.suites.some((x) => x.id === s.id)) {
                const owners = blockedOwners(col.suites, rejected.get(s.id), projects);
                const [id] = owners;
                // A suite may already own this draft through a later
                // import even though its primary key names another one.
                const held = owners.size === 1 && projects.get(col.suites.find((x) => x.id === id).project);
                if (held && imports(held).includes(s.id) && !suites.some((x) => !x.loose && x.id === id)) {
                    // Other loose entries may still fail validation.
                    // Let fill decide after all refusals are known.
                    return copying ? { ...s, [fallbackId]: id, unread: [] } : [];
                }
            }
            if (blocked.has(s.id)) return { ...s, unread: [] };
            return rejected.has(s.id) ? { ...s, needsDraft: true } : s;
        });
    }
    const unreadMessage = (fields) => "No draft found for this suite. The file has other data for it that this app cannot read, under: " +
        fields.join(", ") + ".";
    const severalMessage = (fields) => "The file has more than one draft or backup for this suite, or a field looks like one. Check " +
        fields.join(", ") + ". None was loaded. Check for missing format markers and keep one draft or backup for this suite.";
    // A peer can move the same backup between a separate row and a
    // loose entry. Respect an explicit payload ID while it is present.
    // A synthesized loose ID never claims a listed or stored suite.
    function pairEntries(pair, slot, rows, local) {
        if (slot.project || slot.draft) return looseEntry(slot) ? [slot] : [];
        if (slot.rejected && !slot.several)
            return [...rows.values()].filter((row) => row.loose &&
                slot.rejected.some((x) => (x.project ?? x.draft) === (row.project ?? row.draft)));
        if (pair.id && rows.has(pair.id)) return [rows.get(pair.id)];
        return [...rows.values()].filter((row) => looseEntry(row) || (pair.loose && !local.has(row.id)));
    }
    // A surviving draft ID is stronger than the filename. When even
    // that is lost, only reuse the accepted reference or the ID itself.
    function sameReference(slot, pair) {
        if (slot.unreadKeys?.length) return slot.unreadKeys.includes(pair.key);
        if (slot.unreadLabel) return slot.unreadLabel === pair.reference ||
            slot.unreadLabel === pair.key || stems(slot.unreadLabel).includes(pair.key);
        if (!slot.hints?.length) return slot.id === pair.key;
        return slot.hints.every((hint) => hint && (hint === pair.reference || hint === pair.key || stems(hint).includes(pair.key)));
    }
    // A remembered pair can hold back a listing when its payload fails,
    // even if either side renamed the suite. Never use a rejected entry
    // to assign a project or override an explicit local ID.
    function refusedPairs(input, col, projects, problems, copying, attempt) {
        const { data } = input;
        if (data.id !== col.id || !col.suites.some((s) => s.pairedRow)) return input;
        const rows = new Map(data.suites.map((s) => [s.id, s]));
        const local = new Set(col.suites.map((s) => s.id));
        const matches = new Map();
        for (const owner of col.suites) {
            const pair = owner.pairedRow, p = projects.get(owner.project);
            if (!pair || !p || (rows.has(owner.id) && !rows.get(owner.id).loose) || local.has(pair.listing)) continue;
            const slot = rows.get(pair.listing);
            // A broken reference can still name the already paired
            // draft. Preserve the local review without loading the file.
            if (slot?.unreadReference && slot.unread?.length && !slot.loose && !slot.several) {
                const hint = slot.unreadManual;
                if (pair.key) {
                    if (!imports(p).includes(pair.key) || !sameReference(slot, pair)) continue;
                } else {
                    // A literal key alone cannot establish manual ownership.
                    // Require the accepted key and a shared history prefix.
                    if (!hint || !pair.reference || pair.reference !== slot.unreadLabel ||
                        !continuesManual(owner, p, slot, hint)) continue;
                }
                if (!matches.has(slot)) matches.set(slot, new Map());
                matches.get(slot).set(owner, { row: slot, message: unreadMessage(slot.unread), reference: pair.key,
                    ...(!pair.key && { refused: [{ project: hint }] }) });
                continue;
            }
            if (!slot || slot.loose || slot.unread) continue;
            for (const row of pairEntries(pair, slot, rows, local)) {
                if (!row.loose && local.has(row.id)) continue;
                const related = (entry) => pair.key ? imports(p).includes(pair.key) && packedKeys(entry).includes(pair.key)
                    : entry.project && manualHint(owner, p, entry.project);
                if (!(row.rejected ?? [row]).some(related)) continue;
                let message;
                if (row.several) message = severalMessage(row.unread);
                else {
                    const { error, value } = attempt(row.project ?
                        { kind: "backup", data: row.project } : { kind: "draft", data: row.draft });
                    message = error?.message;
                    // A readable branch with different review work also
                    // leaves the accepted pair in place for a later retry.
                    if (row.project && manualHistory(value) && !continuesManual(owner, p, row, value) &&
                        manualOwners(col.suites, projects, row, value).includes(owner))
                        message = "Both copies of “" + owner.name + "” contain different review work. Compare them and import one at a time.";
                }
                if (!message) continue;
                if (!matches.has(slot)) matches.set(slot, new Map());
                matches.get(slot).set(owner, { row, message });
            }
        }
        if (!matches.size) return input;
        const omitted = new Set(), replacements = new Map();
        for (const [slot, candidates] of matches) {
            if (candidates.size !== 1) continue;
            const [[owner, { row, message, reference, refused }]] = candidates;
            if (blockedOwners(col.suites, refused ?? slot.rejected ?? row.rejected ?? [row], projects, reference).size !== 1) continue;
            replacements.set(slot, { name: slot.name, id: copying ? slot.id : owner.id, [fallbackId]: owner.id, unread: [] });
            // A different loose file may already have been assigned
            // this ID. Free the synthetic ID before restoring the listing.
            const clash = rows.get(owner.id);
            if (!copying && clash?.loose && clash !== row)
                replacements.set(clash, { ...clash, id: crypto.randomUUID() });
            // A free-standing loose row normally gets its own diagnostic.
            // Consume it here if its generated ID would repeat the owner's.
            if (row === slot || !looseEntry(row) || (row.loose && row.id === owner.id)) {
                if (row !== slot) omitted.add(row);
                problems.push({ file: row.looseFile || row.name, message });
            }
        }
        const suites = data.suites.filter((s) => !omitted.has(s)).map((s) => replacements.get(s) ?? s);
        return { ...input, data: { ...data, suites } };
    }
    function conflictingFields(input, col, projects, problems) {
        const rows = input.data.suites;
        if (!col.suites.length || !rows.some((row) => row.several && row.rejected)) return input;
        const mapped = mapListings(input.data, col, projects);
        const refused = new Set();
        const suites = rows.filter((row) => {
            if (!row.several || !row.rejected) return true;
            for (const entry of row.rejected) refused.add(entry);
            // Preserve genuine missing suites and explicit local IDs. A
            // rejected alias for a separately listed owner must not claim
            // a new suite that would block the corrected file on retry.
            if (col.suites.some((s) => s.id === row.id)) return true;
            const blocked = blockedOwners(mapped, row.rejected, projects);
            // Several legacy suites may share one draft ID. Rejecting
            // all fields for that ID does not choose between those suites.
            const keys = row.rejected.map((entry) => new Set(packedKeys(entry).filter(Boolean))).filter((set) => set.size);
            const shared = keys.length && [...keys[0]].some((key) => keys.every((set) => set.has(key)));
            if ((!shared && blocked.size !== 1) || !rows.some((s) => s !== row && blocked.has(s.id) &&
                !s.draft && !s.project && !s.loose && !s.several)) return true;
            problems.push({ file: row.name, message: severalMessage(row.unread) });
            return false;
        });
        return { ...input, data: { ...input.data, suites: protectNames(suites, refused, col, projects) } };
    }
    // A stored project supplied by fill belongs to the local collection,
    // not to the file whose own entries are checked for conflicts.
    const carriedProject = Symbol("carriedProject");
    // A loose backup belongs to the file, even when a saved suite
    // identifies its destination. Keep that identity for confirmation
    // without treating the incoming backup as a local fallback.
    const copiedOwner = Symbol("copiedOwner");
    const inlineOwner = Symbol("inlineOwner");
    const relatedOwner = Symbol("relatedOwner");
    // Keep the filename for confirmation without matching the resolved copy again.
    const copiedFile = Symbol("copiedFile");
    const fallbackId = Symbol("fallbackId");
    const resolvedLoose = Symbol("resolvedLoose");
    const keyedHistory = Symbol("keyedHistory");
    const matchedListing = Symbol("matchedListing");
    const packedLabel = Symbol("packedLabel");
    // Only a complete history prefix can identify a continuation. A
    // shared first action alone can also be a fork or a coincidence.
    const manualHistory = (p) => p?.events.length && p.events[0].cmd.type !== "import";
    const manualStart = (p) => manualHistory(p) ? M.canonical(p.events[0]) : undefined;
    const manualCopy = (s, p, row, q) => [p.name, s.name].some((name) =>
        copyPair(name, q.name) || copyPair(name, row.name));
    const continuesManual = (s, p, row, q) => manualHistory(p) && manualHistory(q) &&
        !manualCopy(s, p, row, q) &&
        (startsWith(q.events, p.events) || startsWith(p.events, q.events));
    const looseEntry = (s) => s.looseFile !== undefined || s.looseBackup;
    const originalListingId = Symbol("originalListingId");
    const sourceId = (s) => s.loose ? "" : s[originalListingId] ?? s.id;
    const manualOrigin = (s, collection, listing) =>
        s.manualOrigins?.find((x) => x.collection === collection && x.listing === listing);
    // A suite-labelled download can be passed through another collection.
    // The source listing and the common history survive those name changes.
    function rememberedHistory(owner, collection, entry, local, incoming) {
        if (!manualHistory(incoming) || !listedHistory(entry)) return;
        const link = manualOrigin(owner, collection, sourceId(entry));
        if (!link) return;
        const { common } = manualRelation(local, incoming, true);
        if (common) return { link, common };
    }
    function rememberManualListing(col, owner, input, project, local, change) {
        const collection = input.foreignCollection ?? col.id, listing = input.origin;
        // One peer listing has one local destination. Moving it must
        // retire the former link, even if both boards share a template.
        for (const other of col.suites) {
            if (other === owner) continue;
            const old = manualOrigin(other, collection, listing);
            if (!old) continue;
            // The displaced board can be in conflict. Keep its former
            // label for a retry, without any ID or prior confirmation.
            const index = other.manualOrigins.indexOf(old);
            if (collection !== col.id) other.manualOrigins[index] = { collection, label: old.label ?? old.name };
            else other.manualOrigins.splice(index, 1);
        }
        // Two reviewers may exchange an identical backup first. That
        // establishes an origin without approving a later label change.
        // Peer renumbering replaces the former association. Keeping
        // both would let a new board reuse the old ID on the next load.
        if (collection !== col.id && owner.manualOrigins)
            owner.manualOrigins = owner.manualOrigins.filter((x) => x.collection !== collection || x.listing === listing);
        let link = manualOrigin(owner, collection, listing);
        if (!link) {
            if (collection === col.id && listing === owner.id && project === local) return;
            link = { collection, listing };
            (owner.manualOrigins ??= []).push(link);
        }
        link.label = input.name.trim();
        link.project ??= project;
        if (change.action !== "unchanged")
            Object.assign(link, { project, name: input.name.trim(), destination: change.name });
    }
    // A unique entry key assigned by suite ID or explicit reference
    // has the same intent as a manual history inside the suite row.
    function listedHistory(s) {
        if (!s.id || s.loose) return false;
        if (s[resolvedLoose]) return !!s[keyedHistory];
        return s.looseFile === undefined || s.referenced || s.looseFile === sourceId(s) || s.entryKey === sourceId(s);
    }
    // Preserve a signed snapshot, a withdrawal or the transition to
    // a first draft under its own project ID. A shared prefix alone
    // cannot justify moving a sibling's new work onto an empty row.
    function manualAlias(owner, peer, p, entry, q, ambiguous, newer) {
        const former = p.name === entry.name && q.name === p.name;
        const paired = owner.pairedRow?.listing === peer.id && owner.pairedRow?.id === entry.id;
        // A newer timestamp alone cannot make another suite an alias.
        // A retry can use the saved proposal. A case-only match on a
        // different ID can identify the original, unchanged project
        // but cannot authorize moving a sibling's new work.
        const snapshot = peer.id !== owner.id && owner.name === p.name &&
            plain(peer.name) === plain(owner.name) && q.events.length === p.events.length &&
            startsWith(q.events, p.events);
        const rename = peer.name !== owner.name && (peer.name === owner.pendingName?.name ||
            (newer && (entry.name === owner.name || snapshot)));
        const alias = former || (!peer.unread && q.name === p.name && (paired || rename));
        // Keep forks and competing owners visible for the conflict report.
        if (!startsWith(q.events, p.events)) return !peer.unread && alias;
        if (alias && !peer.unread && ambiguous(entry, q)) return true;
        if (!p.tests.some((t) => t.review)) return false;
        const added = q.events.slice(p.events.length);
        if (!added.length) return alias && !peer.unread;
        const firstDraft = !keyOf(p) && added[0].cmd.type === "import";
        const changes = firstDraft ? added.slice(1) : added;
        if (alias && changes.every(({ cmd }) => cmd.type === "reopen") && lost(p, q)) return true;
        return !peer.unread && firstDraft && entry.name === keyOf(q) && peer.name === p.name && q.name === p.name &&
            changes.every(({ cmd }) => cmd.id > p.tests.length && q.tests[cmd.id - 1]?.key);
    }
    // A packed continuation accounts for this board's history when
    // another, separately named backup accompanies it. Keep comparing
    // both histories for the confirmation before any changes are saved.
    function accountsFor(owner, saved, label, incoming) {
        return manualHistory(saved) && manualHistory(incoming) && owner.name === label &&
            saved.name === label && incoming.name === label && startsWith(incoming.events, saved.events);
    }
    // An empty alias can identify the saved owner of a separately
    // packed review. A damaged record or a known pair of suite IDs
    // instead describes two different suites, even with shared history.
    function manualOwnership(data, col, projects, replayed) {
        const listed = new Map(data.suites.filter((s) => !s.loose).map((s) => [s.id, s]));
        const saved = new Set(col.suites.map((s) => s[copiedOwner]?.id ?? s.id));
        // A peer may use different IDs for the same collection. Reserve
        // a unique match in both directions, even when its record is
        // missing or has diverged from the local history.
        const damaged = (s) => s.needsDraft || s.unreadReference || s.several || s.unread;
        const rows = [...listed.values()], matched = new Map(), paired = new Map();
        const manual = rows.filter((s) => listedHistory(s) && manualHistory(replayed(s.project)));
        const owners = manual.length && col.suites.some((s) => manualHistory(projects.get(s.project))) ? col.suites : [];
        for (const owner of owners) {
            const direct = listed.get(owner.id);
            if (direct) {
                paired.set(owner.id, direct);
                continue;
            }
            const labels = similar(rows, [owner.name]);
            const row = labels.length === 1 && !saved.has(labels[0].id) && labels[0];
            const peers = row ? similar(col.suites, [row.name]) : [];
            if (peers.length === 1 && peers[0] === owner) paired.set(owner.id, row);
            const p = projects.get(owner.project);
            if (!manualHistory(p)) continue;
            if (row && listedHistory(row) && (damaged(row) || paired.has(owner.id))) {
                matched.set(owner.id, row.id);
                continue;
            }
            // Several distinct labels can share the same early history.
            // Without a unique match none may replace this saved review.
            const related = manual.filter((s) => !saved.has(s.id) && continuesManual(owner, p, s, replayed(s.project)));
            if (new Set(related.map((s) => s.name)).size > 1) matched.set(owner.id, null);
        }
        // Count only unresolved histories for an ambiguity warning.
        // A populated or refused sibling is already accounted for.
        const conflicts = new Map();
        const ambiguous = (entry, q) => {
            if (conflicts.has(entry)) return conflicts.get(entry);
            const open = owners.filter((owner) => {
                const row = paired.get(owner.id);
                if (row) return row.id === entry.id || (!row.project && !row.draft && !damaged(row));
                return !matched.has(owner.id) || matched.get(owner.id) === entry.id;
            });
            const multiple = manualOwners(open, projects, entry, q).length > 1;
            conflicts.set(entry, multiple);
            return multiple;
        };
        // A bare alias may point at an occupied suite by name. That
        // does not establish a separate destination for a continuation.
        const identified = new Set(col.suites.flatMap((owner) => {
            const row = paired.get(owner.id);
            return row && (row.id === owner.id || (!owner.key && !owner.project)) ? [row.id] : [];
        }));
        const destinations = new Set([...paired.values()].map((row) => row.id));
        const newer = Date.parse(data.edited) > Date.parse(col.edited);
        return (entry, owner) => {
            if (entry.id === owner.id) return true;
            const peer = paired.get(owner.id);
            if (!listedHistory(entry)) {
                if (entry.loose || !peer || !listedHistory(peer) || peer.id === entry.id ||
                    entry.name !== entry.project?.name || entry.name === owner.name) return true;
                return !accountsFor(owner, projects.get(owner.project), peer.name, replayed(peer.project));
            }
            // A partial export may omit this owner entirely. Respect
            // another suite's destination even in that case. Only a
            // return under the original project name can retire a gap.
            if (!peer && destinations.has(entry.id)) {
                const p = projects.get(owner.project), q = replayed(entry.project);
                if (!manualHistory(p) || !manualHistory(q) || entry.name !== p.name || q.name !== p.name ||
                    !p.tests.some((t) => t.review)) return false;
                if (!startsWith(q.events, p.events)) return !startsWith(p.events, q.events);
                return lost(p, q) > 0 && q.events.slice(p.events.length).every(({ cmd }) => cmd.type === "reopen");
            }
            if (peer && peer.id !== entry.id) {
                if (identified.has(entry.id)) return false;
                // Two matching labels are distinct destinations. A
                // proposed rename must still expose competing owners.
                if (destinations.has(entry.id) && plain(peer.name) === plain(owner.name)) return false;
                if (!peer.needsDraft && !peer.several && !peer.unreadReference &&
                    !peer.project && !peer.draft && entry.project && data.id === col.id) {
                    const p = projects.get(owner.project), q = replayed(entry.project);
                    if (manualHistory(p) && manualHistory(q)) return manualAlias(owner, peer, p, entry, q, ambiguous, newer);
                }
            }
            if (matched.has(owner.id)) return matched.get(owner.id) === entry.id;
            const slot = listed.get(owner.id);
            if (!slot) {
                // Two users can attach the same template independently.
                // A shared internal name alone cannot merge two distinct
                // named listings. Keep an explicit rename retry intact.
                const pair = owner.pairedRow;
                const retry = data.id === col.id && owner.pendingName &&
                    (owner.pendingName.name === entry.name || (pair && (pair.loose || pair.id === entry.id) &&
                        listed.get(pair.listing)?.name === owner.pendingName.name));
                // Use the resolved listing ID. A foreign file can reuse
                // an unrelated suite's ID, and either board may have
                // acquired its first draft after the template was copied.
                if (!peer && !retry && !saved.has(entry.id) && sourceId(entry) !== owner.id) {
                    const p = projects.get(owner.project), q = replayed(entry.project);
                    // A project can be renamed before attachment, or a
                    // suite afterwards. Only a name shared across the two
                    // listings can make one a candidate for the other.
                    if (manualHistory(p) && manualHistory(q) && !(owner.key && imports(q).includes(owner.key)) &&
                        !similar([owner], [entry.name, q.name]).length &&
                        plain(p.name) !== plain(entry.name))
                        return false;
                }
                return true;
            }
            return !damaged(slot) && !listedHistory(slot);
        };
    }
    // A matching ID or two unique labels can identify a peer's record.
    // Don't use a name to displace an explicit or ambiguous listing.
    function peerRecord(owner, data, col) {
        const rows = data.suites.filter((x) => !x.loose);
        const direct = rows.find((x) => x.id === owner.id);
        if (direct) return direct.name.trim() === owner.name ? direct : undefined;
        const matches = rows.filter((x) => x.name.trim() === owner.name);
        if (matches.length !== 1 || col.suites.some((x) => x.id === matches[0].id ||
            (x !== owner && x.name === owner.name))) return;
        return matches[0];
    }
    // Renaming a suite leaves its project name intact. Check both names
    // before a keyed backup can change another board with the same history.
    function competingListing(data, s, q, col, projects, row, p, replayed) {
        const sameLabel = p && [s.name.trim(), row.name].includes(q.name);
        const origin = manualOrigin(row, data.id, sourceId(s));
        const knownProject = origin?.project === q.name && origin.label === s.name.trim();
        const sameProjectName = p?.name === q.name;
        const incomingWork = !p && hasReviewWork(q);
        const depth = Math.max(1, manualRelation(p, q, true).common ?? 0);
        // An unrelated exact namesake must not hide a case or spacing
        // variant with the shared review. Rank only eligible histories.
        const name = plain(q.name);
        let bestDepth = 0, bestLabel = 0, named = false;
        const best = [];
        for (const other of col.suites) {
            const saved = projects.get(other.project);
            if (other === row || !manualHistory(saved)) continue;
            // A former local or peer label inherited from the template
            // cannot distinguish two boards. A current suite name can.
            const labels = [other.name], template = plain(saved.name) === name;
            if (!template) {
                if (data.id === col.id && other.previousNames) labels.push(...other.previousNames);
                for (const link of other.manualOrigins ?? []) {
                    if (link.collection !== data.id) continue;
                    if (link.label) labels.push(link.label);
                    if (link.name && link.name !== link.label) labels.push(link.name);
                }
            }
            const board = labels.some((label) => plain(label) === name);
            if (!board && !template) continue;
            const relation = manualRelation(saved, q, true);
            const common = relation.common ?? 0;
            if (common < depth) continue;
            // A setup without review work can seed an independent board.
            // Disclose it before accepting new review work, but only
            // a board label can contradict the listing on setup alone.
            if (!p && !relation.reviewWork && !(board && sharesReview(relation, incomingWork))) continue;
            // The saved project name supports its own listing on a tie.
            // A longer shared history can still identify a misplaced fork.
            if ((sameProjectName || sameLabel) && common === depth) continue;
            // A template project name shared by several boards does
            // not distinguish them. Keep checking for a board label.
            if (!board && knownProject && common === depth) continue;
            // Two separately listed boards can carry the same template
            // name. A suite-labelled download may have replaced that name
            // on just one local board. Require both records to corroborate
            // the pairing before setting the template name aside.
            if (!board && p && common === depth && peerRecord(row, data, col) === s &&
                continuesManual(row, p, s, q)) {
                const sibling = peerRecord(other, data, col);
                const record = sibling && listedHistory(sibling) && replayed(sibling.project);
                if (record?.name === q.name && continuesManual(other, saved, sibling, record)) continue;
            }
            // Count ties only at the longest matching history. A finding
            // added after copying the template can distinguish its owner.
            // A label breaks a tie, never a longer shared history.
            const label = labels.includes(q.name) ? 2 : board ? 1 : 0;
            if (board) named = true;
            if (common < bestDepth || (common === bestDepth && label < bestLabel)) continue;
            if (common > bestDepth || label > bestLabel) {
                best.length = 0;
                bestDepth = common;
                bestLabel = label;
            }
            best.push(other);
        }
        // Several copies of a longer history can obscure a conflicting
        // board label. Report the tie without choosing a board for retry.
        if (best.length > 1 && named) return best.map((x) => x.name);
        // Respect an independently listed original beside an empty board.
        // Check this after ranking so an omitted, shorter copy cannot
        // take its place in the warning.
        if (best.length === 1) {
            if (!p && !named &&
                data.suites.some((x) => x !== s && !x.loose && plain(x.name) === plain(best[0].name))) return;
            return [best[0].name];
        }
        if (p && !sameProjectName && !sameLabel) {
            const other = similar(data.suites.filter((x) => x !== s && !x.loose), [q.name])[0];
            if (other) return [other.name];
        }
    }
    // A reimport can have several owners of the same early history.
    // Honor the exact saved listing only when the history still agrees.
    function listedOwner(data, s, q, col, projects, replayed) {
        if (!listedHistory(s) || !manualHistory(q)) return;
        const direct = col.suites.find((x) => x.id === s.id);
        // Independently numbered peers can reach a saved board by name.
        // Check for a contradiction there without granting it ID priority.
        const matches = direct ? [direct] : similar(col.suites, [s.name.trim()]);
        if (matches.length !== 1) return;
        // Opening a blank project gives it a name but no evidence
        // that a signed backup belongs to this suite.
        const row = matches[0], saved = projects.get(row.project);
        const p = saved?.events.length ? saved : undefined;
        const conflict = competingListing(data, s, q, col, projects, row, p, replayed);
        if (conflict) return { clash: { filed: s.name, meant: conflict[0], alternatives: conflict.length > 1 && conflict,
            backup: q.name, referenced: s.referenced && s.looseFile !== sourceId(s) } };
        if (!direct || !p) return;
        // Route a divergence to the normal conflict check as well.
        if (rememberedHistory(row, data.id, s, p, q)) return { owner: row };
        // A suite-labelled download may have changed the project name
        // on the other copy. With the same collection and listing, route
        // both continuations and forks through the inline history check.
        if (data.id === col.id && sourceId(s) === row.id &&
            !manualCopy(row, p, s, q) && manualRelation(p, q, true).common) return { owner: row };
        // A project download can retain the old suite label even when
        // the local suite was renamed before its first exchange. An
        // explicit key has the same placement checks as an inline row.
        if (!continuesManual(row, p, s, q)) return;
        if (sourceId(s) === row.id && p.name === s.name.trim()) return { owner: row };
        if (data.id === col.id && (p.name === q.name || (row.name === s.name && p.name === row.name))) return { owner: row };
    }
    const provisional = (s) => !s.loose && s.looseFile !== undefined &&
        s.looseFile !== s.id && packedKey(s) !== s.id;
    // An explicit dictionary key still identifies the source listing
    // after separating its ID from a differently named local suite.
    function entryLabels(s, inside, names, suiteIds) {
        if (!s.looseFile) return { label: [], picks: [] };
        if (s.looseFile === s[originalListingId]) return { label: [s.name], picks: [s.id] };
        return outer(s.looseFile, inside, names, suiteIds);
    }
    // A loose entry only provisionally occupies its listed row. A copy
    // may still need the stored project if the entry fails validation.
    const needsFill = (data) => data.unplaced?.length ||
        data.suites.some((s) => looseEntry(s) || (!s.project && !s.draft && (!s.unread || s.unreadReference)));
    const copyProblems = Symbol("copyProblems");
    // A shared prefix of review events does not make a sibling's
    // filename wrong. Check the project's own listing in both passes.
    // Keep the history check when the name gives no distinct match.
    function manualFileTargets(expected, local, name, related) {
        const continuations = related.filter((s) => s.project.name === name);
        if (continuations.length) return continuations;
        const own = contentMatches(expected, [name]);
        if (!related.length) return own;
        if (!apart(own, related)) return related;
        // An incoming label can have an exact spelling in the manifest
        // and a punctuation variant locally. Honor exact matches within
        // each listing, leaving the actual placement to the planner.
        return [...contentMatches(local, [name]), ...contentMatches(expected.slice(local.length), [name])];
    }
    // Use the same conflict decision for provisional placement and
    // final refusal. A shared first event alone cannot distinguish
    // an intentional copy or a continuation from a competing branch.
    function manualConflicts(entries, unplaced, replayed, col, projects) {
        const manual = new Map(), refused = new Set();
        const listings = entries.filter((s) => !s.loose);
        for (const s of [...entries, ...unplaced]) {
            if (s[carriedProject]) continue;
            const p = replayed(s.project);
            // Include listed histories before a misplaced loose branch
            // can disappear during filename resolution.
            const start = manualStart(p);
            if (start) {
                if (!manual.has(start)) manual.set(start, []);
                manual.get(start).push(s);
            }
        }
        if (!manual.size) return refused;
        const expected = [...col.suites, ...listings];
        const names = expected.flatMap((s) => [s.id, s.name]);
        const suiteIds = new Set(expected.map((s) => s.id));
        for (const group of manual.values()) {
            if (group.length < 2 || !group.some(looseEntry)) continue;
            // A loose continuation can extend a packed review. Keep that
            // path and the identical-download diagnostic in manualCopies.
            // Two packed rows can be intentional, independent listings.
            const competes = (a, b) => {
                if (a === b || copyPair(a.project.name, b.project.name)) return false;
                if (listedHistory(a) && listedHistory(b)) return false;
                const x = replayed(a.project).events, y = replayed(b.project).events;
                if (!looseEntry(a) || !looseEntry(b)) {
                    const [row, extra] = looseEntry(a) ? [b, a] : [a, b];
                    // Unrelated projects can begin with the same action
                    // in the same millisecond. A different listed owner
                    // for the inner name needs its own filename check.
                    if (!(x[1] && y[1] && sameEvent(x[1], y[1])) &&
                        row.project.name !== extra.project.name && row.name !== extra.project.name &&
                        extra.name !== row.project.name && apart(contentMatches(expected, [extra.project.name]), [row]) &&
                        !col.suites.some((s) => {
                            const p = projects.get(s.project);
                            if (!p?.events.length || !sameEvent(p.events[0], x[0])) return false;
                            // A fork can predate the last approval. A stored
                            // label or ID ties the renamed branches together.
                            return s.id === row.id || [s.name, p.name].some((name) =>
                                name === row.name || name === row.project.name || name === extra.project.name) ||
                                (startsWith(x, p.events) && startsWith(y, p.events));
                        })) return false;
                    if (!startsWith(x, y) && !startsWith(y, x)) return true;
                    if (!extra.looseFile) return false;
                    const { label, picks } = entryLabels(extra, extra.project.name, names, suiteIds);
                    const meant = manualFileTargets(expected, col.suites, extra.project.name, [row]);
                    return !!apart(similar(expected, label, picks[0]), meant);
                }
                // Unassigned downloads can form a chain even across the
                // first draft. A fork never has a unique continuation.
                return listings.length > 0 || !(startsWith(x, y) || startsWith(y, x));
            };
            const conflicts = group.filter((entry) => group.some((other) => competes(entry, other)));
            if (!conflicts.length) continue;
            for (const entry of group) {
                // Removing both branches must not resurrect a shared
                // predecessor. Keep independent listings and restored copies.
                if (!conflicts.includes(entry)) {
                    if (conflicts.every((other) => copyPair(entry.project.name, other.project.name))) continue;
                    if (!conflicts.some((other) => startsWith(replayed(other.project).events, replayed(entry.project).events))) continue;
                }
                refused.add(entry);
            }
        }
        return refused;
    }
    // Inside one manifest a loose draft and its listed review are
    // competing entries, not successive revisions. Check only readable
    // items so a damaged record cannot displace its healthy sibling.
    function competingEntries(input, loads, replayed, problems, col, projects, copying) {
        const entries = packed(input);
        if (input.kind !== "collection" || !loads(input)) return input;
        const { unplaced = [], clashes = [] } = input.data;
        if (!unplaced.length && !entries.some(looseEntry)) return input;
        const groups = new Map();
        for (const s of [...entries, ...unplaced]) {
            if (s[carriedProject]) continue;
            const p = replayed(s.project);
            const keys = p ? imports(p) : s.draft && loads({ kind: "draft", data: s.draft }) ? [s.draft.project] : [];
            for (const key of new Set(keys)) {
                if (!groups.has(key)) groups.set(key, []);
                groups.get(key).push(s);
            }
        }
        const refused = new Set();
        const listings = entries.filter((s) => !s.loose);
        for (const [key, group] of groups) {
            if (group.length < 2 || !group.some(looseEntry)) continue;
            for (const s of group) refused.add(s);
            const names = new Set(group.flatMap((s) => [s.project?.name, s.draft?.project,
                ...(s.looseFile ? stems(s.looseFile) : [])]));
            const affected = new Set();
            for (const name of names) {
                if (!name) continue;
                const matches = similar(listings, [name]);
                if (matches.length === 1) affected.add(matches[0]);
            }
            const labels = listings.filter((s) => group.includes(s) || s.id === key || s.hints?.includes(key) ||
                (!s.draft && !s.project && affected.has(s)))
                .map((s) => "“" + s.name + "”");
            problems.push({ file: input.file, message: "The file has more than one draft or backup for project ID " +
                key + (labels.length ? " in " + labels.join(", ") : "") +
                ". None was loaded. Keep one entry for that project in the collection and import it again." });
        }
        for (const entry of manualConflicts(entries, unplaced, replayed, col, projects)) {
            if (refused.has(entry)) continue;
            refused.add(entry);
            problems.push({ file: entry.looseFile || input.file,
                message: "Several entries fit “" + entry.project.name + "”. Compare them and import one at a time." });
        }
        if (!refused.size) return input;
        // A refused packed continuation can be the only reference to a
        // renamed manual suite. Keep its unique owner for fallback and
        // retry, without taking an ID explicitly listed elsewhere.
        const claims = new Map();
        for (const row of listings) {
            if (!refused.has(row) || looseEntry(row) || col.suites.some((s) => s.id === row.id)) continue;
            const q = replayed(row.project);
            if (!manualHistory(q)) continue;
            const matches = col.suites.filter((s) => continuesManual(s, projects.get(s.project), row, q));
            if (matches.length !== 1 || listings.some((s) => s.id === matches[0].id)) continue;
            const id = matches[0].id;
            claims.set(id, claims.has(id) ? null : row);
        }
        const fallback = new Map([...claims].map(([id, row]) => [row, id]));
        const suites = entries.flatMap((s) => {
            if (!refused.has(s)) return s;
            const prior = fallback.get(s);
            if (prior) return { id: copying ? s.id : prior, [fallbackId]: prior, name: s.name, unread: [] };
            if (s.loose) return [];
            // The local review can have another ID and name. An empty
            // alias would claim the listing ID on the corrected retry.
            // A provisional filename match does not turn a separate
            // expected suite into an alias of the rejected draft.
            if (!copying && !s[originalListingId] && !provisional(s) && !col.suites.some((x) => x.id === s.id) &&
                owner(col.suites, projects, packedKeys(s))) return [];
            return { id: s.id, name: s.name, unread: [] };
        });
        // Keep each outstanding filename clash with its original entry.
        return { ...input, data: { ...input.data, suites: protectNames(suites, refused, col, projects, input.data.id, copying),
            unplaced: unplaced.filter((s) => !refused.has(s)),
            clashes: clashes.filter((_, i) => !refused.has(unplaced[i])),
        } };
    }
    // A filename in a collection can match an expected suite which the
    // file itself omits. Check before the entry competes for any suite.
    function checkLooseFiles(chosen, { expected, loads, col, projects, replayed, problems, pending, attempt, copying }) {
        // Only review content can establish a destination independently
        // of a filename. Never choose the first of several legacy owners.
        const incoming = expected.slice(col.suites.length).filter((s) =>
            s.project && s.looseFile === undefined && replayed(s.project));
        const listedFor = (key) => incoming.filter((x) => imports(replayed(x.project)).includes(key));
        // A full name can locate the listing for a separate copy, but
        // only a draft ID or shared history identifies the saved owner
        // of a loose sign-off. Otherwise keep the match inferred.
        const sourceOwner = (stored, entry) => {
            const local = projects.get(stored.project);
            if (!local?.events.length) return;
            const key = packedKey(entry);
            if (key && imports(local).includes(key)) return stored[copiedOwner];
            const incoming = replayed(entry.project);
            if (continuesManual(stored, local, entry, incoming)) return stored[copiedOwner];
        };
        const destination = (s, canOwn) => {
            const key = packedKey(s);
            if (key) {
                const held = col.suites.filter((x) => x.key === key ||
                    (projects.has(x.project) && imports(projects.get(x.project)).includes(key)));
                if (held.length) return held;
                const listed = listedFor(key);
                if (listed.length) return listed;
            }
            const backup = replayed(s.project);
            if (!backup) return [];
            // A second, explicitly listed manual history already accounts
            // for its own saved row, even if both began with the same work.
            const separate = canOwn && manualHistory(backup);
            const available = (row) => !separate || canOwn(s, row);
            const stored = backupHolder(separate ? col.suites.filter(available) : col.suites,
                projects, backup, key, s.loose || (separate && listedHistory(s)) ? s.name : undefined);
            if (stored) return [stored];
            if (!backup.events.length || backup.events[0].cmd.type === "import") return [];
            return incoming.filter((x) => {
                if (!available(x)) return false;
                const p = replayed(x.project);
                return p.name === backup.name && p.events.length &&
                    (startsWith(p.events, backup.events) || startsWith(backup.events, p.events));
            });
        };
        const names = expected.flatMap((s) => [s.name, s.id]);
        const suiteIds = new Set(expected.map((s) => s.id));
        const revisions = new Map();
        const checked = chosen.map((input) => {
            if (input.kind !== "collection" || !loads(input)) return input;
            const { unplaced = [], clashes: reported = [], ...data } = input.data;
            if (!unplaced.length && !packed(input).some(looseEntry)) return input;
            // Recover a name conflict within a single manifest only for a
            // uniquely identified, still empty listing of the stored suite.
            const refused = new Set();
            const valid = (entry) => {
                const { error } = entry.project ? attempt({ kind: "backup", data: entry.project }) :
                    attempt({ kind: "draft", data: entry.draft });
                if (!error) return true;
                refused.add(entry);
                // Keep a matching project label's spelling, but identify a
                // distinct filename when that is how the entry was filed.
                const ownId = !entry.loose && packedKeys(entry).includes(entry.id) && entry.id;
                const file = entry.loose && entry.name.toLowerCase() === entry.looseFile.toLowerCase()
                    ? entry.name : entry.looseFile || entry.backupFile || ownId || entry.name || input.file;
                problems.push({ file, message: error.message });
                return false;
            };
            // A revision can list the local suite or the peer's copy.
            // In either case its proposed name depends on accepting both files.
            const listsReview = (s, stored, owner) =>
                s.id === stored.id || s.name === stored.name || s.id === owner.id || s.name === owner.name;
            // A colleague's suite may have a different ID and name. Link
            // it by the unique project ID unless another local suite owns
            // the listing or its name. A filename alone cannot do this.
            function pairedOwner(s, stored, label, reference) {
                if (!s.draft || !stored) return;
                const listed = listedFor(s.draft.project);
                const [owner] = listed;
                if (listed.length !== 1 || data.suites.includes(owner)) return;
                const filed = similar(expected, label, reference);
                if (!filed.includes(owner)) return;
                // The other manifest can list only a spare suite whose name
                // resembles the project ID. Its inferred assignment carries
                // less information than the filename and the packed history.
                const spare = !s.loose && !listsReview(s, stored, owner);
                if (spare && (s.id === s.draft.project || s.referenced || filed.some((x) => x.id === s.id))) return;
                if (owner !== stored && col.suites.some((x) => x !== stored &&
                    (x.id === owner.id || (!s.loose && !spare && x.id === s.id) || x.name === owner.name))) return;
                return owner;
            }
            const slots = new Map(), invalid = new Set(), returningIds = new Map();
            for (const [i, entry] of unplaced.entries()) {
                if (!valid(entry)) {
                    invalid.add(i);
                    continue;
                }
                let owners;
                try {
                    owners = destination(entry);
                } catch {
                    continue; // Leave the reported conflict in place.
                }
                if (owners.length !== 1) continue;
                const [stored] = owners;
                // A renamed copy can make a dictionary key disagree
                // with the project label. Recover the literal listing
                // only when the saved history confirms that same ID.
                const prior = projects.get(stored.project), incoming = replayed(entry.project);
                // A foreign ordinal ID cannot settle a filename conflict
                // when the file separately lists the saved manual owner.
                if (data.id !== col.id && manualHistory(incoming) && stored.name === incoming.name &&
                    similar(data.suites, [stored.name]).some((row) => !row.project && !row.draft &&
                        !unplaced.some((other) => other.looseFile === sourceId(row))))
                    continue;
                if (entry.looseFile === stored.id && prior && prior.name === incoming?.name &&
                    !data.suites.some((s) => s.id === stored.id)) {
                    const row = data.suites.find((s) => s[originalListingId] === stored.id);
                    if (row && !row.project && !row.draft && !row.several && !row.unread &&
                        continuesManual(stored, prior, row, incoming)) {
                        returningIds.set(row, stored.id);
                        slots.set(row, slots.has(row) ? null : i);
                        continue;
                    }
                }
                const { label, picks } = outer(entry.looseFile, entry.project?.name ?? "", names, suiteIds);
                const filed = similar(data.suites, label, picks[0]);
                const [slot] = filed;
                if (filed.length !== 1 || slot.draft || slot.project || slot.several) continue;
                // An independently written manifest can use new IDs, but
                // a reference to an existing, different suite still wins.
                if (slot.id !== stored.id && (data.suites.some((x) => x.id === stored.id) ||
                    col.suites.some((x) => x.id === slot.id) ||
                    (slot.name !== stored.name && !pairedOwner({ ...slot, ...entry }, stored, label, picks[0])))) continue;
                slots.set(slot, slots.has(slot) ? null : i);
            }
            const recovered = new Set(slots.values());
            for (const [i, entry] of unplaced.entries()) if (!recovered.has(i)) refused.add(entry);
            const clashes = reported.filter((_, i) => !recovered.has(i) && !invalid.has(i));
            const redirected = new Map();
            const mapped = linkedListings(data, col, projects, replayed);
            const mappedIds = new Set(mapped.map((x) => x.id));
            const canOwn = manualOwnership(data, col, projects, replayed);
            const returning = new Set(), gaps = new Set();
            const listings = data.suites.filter((s) => !s.loose);
            for (const x of data.suites) {
                if (!x.loose || !(x.project ? replayed(x.project) : loads({ kind: "draft", data: x.draft }))) continue;
                if (returningOwners(x, col, projects, replayed).length !== 1) continue;
                returning.add(x);
                const matches = similar(listings, [x.name]);
                if (matches.length === 1 && localGap(matches[0], col.suites)) gaps.add(matches[0]);
            }
            const suites = data.suites.flatMap((s) => {
                const i = slots.get(s);
                if (i != null) s = { id: returningIds.get(s) ?? s.id, name: s.name, ...unplaced[i] };
                if (!looseEntry(s)) return s;
                if (!valid(s)) return s.loose ? [] : { id: s.id, name: s.name, unread: [], needsDraft: true, exactPlacement: s.exactPlacement };
                if (s.looseBackup) return s; // A backup matched by exact project ID is already placed.
                const inside = s.project?.name ?? s.draft?.project;
                if (typeof inside !== "string") return s;
                const { label, picks } = entryLabels(s, s.project ? inside : "", names, suiteIds);
                let owners;
                try {
                    const listed = listedOwner(data, s, replayed(s.project), col, projects, replayed);
                    // An explicit reference is evidence even when its
                    // filename alone would not identify either suite.
                    if (listed?.clash) {
                        refused.add(s);
                        clashes.push({ file: s.looseFile, ...listed.clash });
                        return { id: s.id, name: s.name, unread: [] };
                    }
                    owners = listed?.owner ? [listed.owner] : destination(s, canOwn);
                } catch (error) {
                    // An unassigned record has no inferred destination to
                    // protect. A listed history may settle it in manualCopies.
                    refused.add(s);
                    if (s.loose && !s.looseFile) return s;
                    problems.push({ file: s.looseFile || input.file, message: error.message });
                    return s.loose ? [] : { id: s.id, name: s.name, unread: [] };
                }
                // Another file can hold the listed history for a manual
                // review. Let manualCopies compare those before names.
                const first = replayed(s.project)?.events[0];
                const stored = owners.length === 1 ? owners[0] : undefined;
                if (!stored && first && first.cmd.type !== "import") return s;
                const meant = owners.length ? owners : contentMatches(expected, [inside.trim()]);
                // A listed suite with the actual draft ID takes precedence
                // over filename hints. A synthetic ID carries no such proof.
                const direct = !s.loose && s.draft?.project === s.id;
                // A single named revision can accompany its packed review
                // in another manifest. Keep the backup as the source of
                // history and apply the draft to it after acceptance.
                const owner = pairedOwner(s, stored, label, picks[0]);
                if (owner) {
                    // Do not create a second, empty suite for a local review
                    // that already holds this project under a different name.
                    const same = listsReview(s, stored, owner);
                    const omit = s.loose || (same && col.suites.includes(stored) && stored.id !== s.id && stored.name !== s.name);
                    // A name unrelated to the draft ID or filename may
                    // have left the local listing separate from the draft.
                    const listing = data.suites.find((x) => x.id === stored.id && !x.loose &&
                        !x.draft && !x.project && !x.unread) ?? (same && !omit ? s : null);
                    const source = listing && attempt(input).value;
                    if (!revisions.has(owner)) revisions.set(owner, []);
                    revisions.get(owner).push({ entry: s, file: input.file, omit, source, listing });
                    return s;
                }
                // The file name and the contents can identify the same
                // review through its external and local IDs respectively.
                const row = mapped[col.suites.indexOf(stored)];
                const paired = !s.loose && row?.id === s.id && stored.id !== s.id;
                const filed = similar(expected, label, picks[0]);
                // An entry filed under its own unique label can belong
                // to a renamed local suite with the same project ID.
                // A competing listing still wins.
                // For a raw draft, destination also checks every imported
                // ID. A backup needs its primary ID to agree.
                const ownsKey = stored && (s.draft ? col.suites.includes(stored) :
                    stored.key && stored.key === packedKey(s));
                const namedEntry = ownsKey &&
                    filed.length === 1 && filed[0] === s &&
                    !s.loose && contentMatches([s], [inside]).length && row?.id === stored.id &&
                    !data.suites.some((x) => x.id === stored.id) && !col.suites.some((x) => x.id === s.id);
                // The accepted listing and the draft agree on the owner.
                // Its own filename can resemble an unrelated empty suite.
                const previous = paired && s.referenced && s.draft && stored.pairedRow?.listing === s.id &&
                    data.id === col.id && stored.pairedRow.key === inside && stems(s.looseFile).includes(inside) &&
                    !suiteIds.has(s.looseFile);
                const clash = !direct && !namedEntry && !previous && apart(filed, paired ? [...meant, row] : meant);
                if (clash) {
                    refused.add(s);
                    clashes.push({ file: s.looseFile, ...clash });
                    return s.loose ? [] : { id: s.id, name: s.name, unread: [] };
                }
                // The new copy has no stored owners. Preserve an assignment
                // proved here instead of guessing again from the old label.
                if (copying && !s.loose && stored && col.suites.includes(stored) &&
                    (stored.id === s.id || paired || i != null)) {
                    const { looseFile, ...resolved } = s;
                    // Keep the original evidence for an explicit listing
                    // after removing the entry key. A redirected name
                    // match alone cannot establish a separate history.
                    return { ...resolved, [resolvedLoose]: true, [keyedHistory]: listedHistory(s),
                        [copiedOwner]: sourceOwner(stored, s) };
                }
                // A corrected filename may tie with a backup that already
                // has its own stored owner under the very same name.
                if (s.loose && !stored && packedKey(s)) {
                    const matches = similar(listings, [label[0], inside, s.project && s.name].filter(Boolean));
                    const gap = matches.length === 1 && matches[0];
                    if (gap && gaps.has(gap) && !gap.project && !gap.draft && !gap.unread) {
                        if (!redirected.has(gap)) redirected.set(gap, []);
                        redirected.get(gap).push(s);
                        return [];
                    }
                }
                // A provisional match to the old name can belong to a
                // different row. Resolve it before unpack uses its ID.
                // The collector and a loose array entry both use the
                // project key as an ID. Only a listed ID is authoritative.
                if (direct || !stored || (!s.loose && stored.id === s.id) || !col.suites.includes(stored)) return s;
                if (paired) return { ...s, [resolvedLoose]: stored.id, [keyedHistory]: listedHistory(s) };
                const target = data.suites.find((x) => !x.loose && (x.id === row.id || x[fallbackId] === row.id));
                // An unlisted draft can return beside a corrected file
                // for a similarly named row. Its own ID is already held,
                // and a row claimed by a different ID is not a candidate.
                const claimed = (x) => {
                    if (returning.has(s) && localGap(x, col.suites)) return true;
                    if (!ownsKey) return false;
                    // Without a target for this owner, each mapped row
                    // already belongs to a different local suite.
                    if (mappedIds.has(x.id)) return true;
                    return s.loose && x.exactPlacement && !packedKeys(x).includes(packedKey(s));
                };
                if (!target && similar(data.suites.filter((x) => availableRow(x) && !claimed(x)), [stored.name]).length) {
                    refused.add(s);
                    problems.push({ file: s.looseFile || s.name, message: "The file does not identify one suite for “" +
                        stored.name + "”. Load the backup or draft from the intended suite." });
                    return s.loose ? [] : { id: s.id, name: s.name, unread: [] };
                }
                // Compare a packed predecessor with its loose continuation
                // in manualCopies before either one takes the slot.
                if (target?.project && !looseEntry(target) && first && first.cmd.type !== "import") return s;
                if (!target && (s.loose || !col.suites.some((x) => x.id === s.id))) return s;
                if (!redirected.has(row)) redirected.set(row, []);
                redirected.get(row).push(s);
                return s.loose ? [] : { id: s.id, name: s.name };
            });
            for (const [stored, entries] of redirected) {
                const index = suites.findIndex((s) => !s.loose && (s.id === stored.id || s[fallbackId] === stored.id));
                const slot = suites[index] ?? { id: stored.id, name: stored.name };
                if (entries.length > 1 || slot.project || slot.draft || slot.unread) {
                    for (const entry of entries) refused.add(entry);
                    const message = entries.length === 1 && slot.unread?.length
                        ? "The listing for “" + stored.name + "” has unreadable data. Correct the file or load this entry from the suite menu."
                        : "Several entries fit “" + stored.name + "”. Compare them and import one at a time.";
                    for (const entry of entries) problems.push({ file: entry.looseFile || input.file, message });
                    continue;
                }
                const [entry] = entries;
                const value = entry.project ? { project: entry.project } : { draft: entry.draft };
                suites[index < 0 ? suites.length : index] = {
                    ...slot, ...value, [resolvedLoose]: true,
                    ...(copying ? { [copiedOwner]: sourceOwner(stored, entry), [copiedFile]: entry.looseFile }
                        : { looseFile: entry.looseFile }),
                };
            }
            return { ...input, data: { ...data, suites: protectNames(suites, refused, col, projects, data.id, copying), clashes } };
        });
        if (!revisions.size) return checked;
        const paired = new Map(), deferred = new Set();
        for (const [owner, candidates] of revisions) {
            if (candidates.length > 1) {
                // Keep competing drafts in the normal import queue. A
                // separate listing has no draft of its own to gate its name.
                for (const { listing, entry } of candidates)
                    if (listing && listing !== entry) deferred.add(listing);
                continue;
            }
            const [revision] = candidates;
            if (revision.listing) deferred.add(revision.listing);
            paired.set(revision.entry, revision);
            pending.set(owner.project, revision);
        }
        return checked.map((input) => {
            if (!packed(input).some((s) => paired.has(s) || deferred.has(s))) return input;
            const suites = packed(input).flatMap((s) => {
                const revision = paired.get(s);
                if (!revision && !deferred.has(s)) return s;
                if (revision?.omit) return [];
                // Defer a proposed rename just like an unread draft. Only
                // acceptance of this pair may apply it to a stored review.
                return { id: s.id, name: s.name, ...(deferred.has(s) && { unread: [] }) };
            });
            return { ...input, data: { ...input.data, suites } };
        });
    }
    // Private import metadata, never read from a file or persisted.
    const historySource = Symbol("historySource");
    // A manual suite can be renamed or receive its first draft between
    // downloads. Compare histories before either snapshot reserves a suite.
    function manualCopies(chosen, { loads, problems, replayed, col, projects, relatives, expected, superseded, conflictingLabels, target }) {
        const groups = new Map();
        for (const input of chosen) {
            if (input.kind !== "backup" && input.kind !== "collection") continue;
            if (!loads(input)) continue;
            const entries = input.kind === "backup" ? [input] : packed(input);
            const canOwn = input.kind === "collection" && manualOwnership(input.data, col, projects, replayed);
            for (const entry of entries) {
                const p = replayed(entry === input ? input.data : entry.project);
                if (!p?.events.length || p.events[0].cmd.type === "import") continue;
                const first = M.canonical(p.events[0]);
                if (!groups.has(first)) groups.set(first, []);
                const explicit = entry !== input && listedHistory(entry);
                groups.get(first).push({ input, entry, p, key: keyOf(p), explicit, canOwn });
            }
        }
        if (!groups.size) return chosen;
        const destination = ({ entry, p, key, explicit, canOwn }, byFile = false) => {
            const known = col.suites.find((s) => !byFile && s.id === entry.id) ?? col.suites.find((s) => key && s.key === key);
            if (known) return known;
            try {
                // An explicit sibling accounts for its own saved history,
                // even when this new listing has the same project name.
                const available = explicit ? col.suites.filter((s) => canOwn(entry, s)) : col.suites;
                return backupHolder(available, projects, p, key, byFile ? undefined : entry.name);
            } catch {
                return undefined; // The import will report the conflict.
            }
        };
        const rejected = new Map(), continued = new Map(), consumed = new Set(), disputed = new Set();
        const refuse = (x, message) => rejected.set(x.entry, { file: x.input.file, message });
        // A downloaded backup uses the current label. Collection files
        // retain both that label and the underlying project name.
        const label = (x) => x.entry.name ?? suiteLabel(x.p.name);
        const knownNames = (s) => s ? [s.name, ...(s.previousNames ?? [])] : [];
        // The export filename can lose signs and units. It can agree
        // with an existing owner, but cannot establish ownership.
        const fits = (x, names) => names.some((name) => plain(name) === plain(x.filed) ||
            (x.generated && saved(name) === x.filed));
        const conflict = (x, other, board) => {
            conflictingLabels.set(x.p, other);
            refuse(x, "“" + other + "” shares history with “" + board +
                "”. Compare the reviews and load the backup from the intended suite.");
        };
        // Remember only actual continuations and duplicates. A filename
        // can identify a different board even when two projects still
        // carry the same template name.
        const supersede = (x, y) => {
            if (x.p === y.p) return true;
            const sameName = sameLabel(x.p.name, y.p.name);
            const owner = y.named[0] ?? y.stored ?? x.stored;
            // A separate listed name or the vacated slot of a renamed
            // project can account for an inferred alias in this manifest.
            const namedTogether = x.input === y.input && sameName && (
                packed(x.input).some((s) => s !== y.entry && !s.loose && sameLabel(s.name, x.p.name)) ||
                (!y.named.length && owner && owner === y.stored && sameLabel(x.entry.name, owner.name) && sameLabel(label(y), x.p.name)));
            const board = y.fileBoard ?? label(y);
            const names = [board, ...knownNames(owner)];
            // A standalone backup may be saved under a date or a note.
            // Generated download names, collection keys and filenames
            // matching a listed suite carry board labels.
            const sameProject = hasName(names, x.p.name) || (sameName && !!y.fileBoard);
            // Exact filenames can distinguish two listed suites even
            // when their labels differ only in punctuation.
            const matchesBoard = x.fileBoard && y.fileBoard ? sameLabel(x.fileBoard, y.fileBoard) :
                x.filed && fits(x, names);
            const differentFile = x.filed && !namedTogether &&
                (x.generated || x.entry.looseFile || x.fileBoard || !sameProject) && !matchesBoard;
            const differentProject = !x.explicit && y.explicit && owner && sameName &&
                !namedTogether && !hasName(names, x.p.name) && !sameLabel(projects.get(owner.project)?.name, x.p.name);
            if (differentFile || differentProject) {
                conflict(x, differentFile ? x.fileBoard ?? x.filed : x.p.name, board);
                return false;
            }
            superseded.set(x.p, y.p);
            return true;
        };
        const fromCopy = (x, original) => {
            if (sameLabel(x.p.name, original.p.name)) return false;
            // A project downloaded from a renamed suite bears the suite
            // label. Its packed counterpart still has the former name.
            if (x.explicit && label(x) !== suiteLabel(x.p.name) && label(x) === label(original)) return false;
            if (x.explicit && original.explicit) {
                if (x.entry.id === original.entry.id) return false;
                if (x.stored && x.stored === original.stored) return false;
            }
            return [original.p.name, label(original)].some((name) =>
                copyOf(x.p.name, name) || copyOf(label(x), name));
        };
        const copies = (x, y) => fromCopy(x, y) || fromCopy(y, x);
        const expectedNames = expected.map((s) => s.name);
        const references = expected.flatMap((s) => [s.name, s.id]);
        const suiteIds = new Set(expected.map((s) => s.id));
        // On a fresh import the manifest may be the only evidence
        // that two downloads are separate boards. Compare names within
        // each file so a rename between snapshots does not split one.
        const manifests = chosen.filter((x) => x.kind === "collection" && loads(x))
            .sort((a, b) => Date.parse(b.data.edited) - Date.parse(a.data.edited));
        const listings = [col.suites, ...manifests.map((x) => packed(x).filter((s) => !s.loose))]
            .filter((rows) => rows.length > 1);
        const matches = new Map();
        function boards(name) {
            if (!matches.has(name)) matches.set(name, listings.map((rows) => {
                const found = similar(rows, [name]);
                return found.length === 1 ? found[0] : undefined;
            }));
            return matches.get(name);
        }
        for (const candidates of groups.values()) {
            // The suite menu explicitly selects the intended destination.
            if (candidates.length === 1 && !candidates[0].entry.looseFile &&
                (target !== null || candidates[0].entry !== candidates[0].input)) continue;
            for (const x of candidates) {
                x.stored = destination(x);
                // An empty board has no history for backupHolder to find.
                // Its name can keep two files separate, never authorize a save.
                x.named = col.suites.filter((s) => sameLabel(s.name, label(x)));
            }
            // Check loose files before choosing a duplicate or continuation.
            // A collection arriving in the same batch can identify a renamed
            // suite by its history even when neither name exists locally.
            for (const x of candidates) {
                const file = x.entry === x.input ? x.input.file : x.entry.looseFile;
                if (!file) continue;
                const { label: filed, picks } = x.entry === x.input
                    ? labels(x.input, expectedNames)
                    : entryLabels(x.entry, x.p.name, references, suiteIds);
                const listed = x.entry.looseFile && listedOwner(x.input.data, x.entry, x.p, col, projects, replayed);
                if (listed?.clash) {
                    rejected.set(x.entry, { file, message: misfiled(listed.clash, true).message });
                    continue;
                }
                if (!filed.length) continue;
                if (!x.explicit) {
                    const original = downloadName(file.split("/").at(-1));
                    x.generated = /\.project\.json$/i.test(original) && !(x.entry.looseFile && suiteIds.has(file));
                    // A difference in polarity or unit prefix can rule
                    // out an owner even when it cannot select a suite.
                    x.filed = x.generated ? outer(original, x.p.name, expectedNames).label[0] : picks?.[0];
                    if (picks?.length && x.entry === x.input) {
                        const matches = similar(expected, picks);
                        // A folder can include another copy of the local
                        // listing. Count distinct labels for comparison.
                        const names = new Set(matches.map((s) => displayedName(s.name)));
                        if (names.size === 1) x.fileBoard = matches[0].name;
                    }
                }
                const stored = x.entry.looseFile ? listed?.owner ?? destination(x, true) : x.stored;
                const related = candidates.filter((y) => y !== x && y.explicit && !y.entry.looseFile &&
                    !(x.explicit && x.input === y.input) &&
                    !copies(x, y) && (startsWith(y.p.events, x.p.events) || startsWith(x.p.events, y.p.events)));
                const meant = stored ? [stored] : x.entry === x.input && x.named.length ? x.named :
                    manualFileTargets(expected, col.suites, x.p.name, related.map((y) => y.entry));
                // A filename checked against a mapped listing can still
                // use its external ID here. Verify the same stored owner.
                if (stored && x.entry[resolvedLoose] === stored.id) meant.push(x.entry);
                const clash = apart(similar(expected, filed, x.entry.looseFile && picks[0]), meant);
                if (clash) rejected.set(x.entry, { file, message: misfiled(clash, !!x.entry.looseFile).message });
                // Check every generated label before picking the newest or
                // first identical download. Either one can name a different
                // board even when that board is absent from this collection.
                else if (x.generated && x.filed && meant.length && !meant.some((s) => fits(x, knownNames(s)))) {
                    if (stored || related.length) conflict(x, x.filed, meant[0].name);
                    else {
                        conflictingLabels.set(x.p, x.filed);
                        refuse(x, "The filename “" + x.filed + "” does not match the listed suite “" + meant[0].name +
                            "”. Check the name and load the backup from the intended suite.");
                    }
                }
            }
            const group = candidates.filter((x) => !rejected.has(x.entry));
            if (group.length < 2) continue;
            // A loose download of a listed project adds no information.
            // Never let it erase a separate suite in the same collection.
            const listed = group.filter((x) => x.explicit);
            // Independent exports may assign different IDs to one review.
            // Distinct saved destinations can also establish separate boards
            // when one or both files are individual project downloads.
            const together = new Map();
            for (const y of listed) {
                if (!together.has(y.input)) together.set(y.input, []);
                together.get(y.input).push(y);
            }
            const repeated = [...together.values()].filter((entries) => entries.length > 1);
            const multipleListings = (x) => repeated.some((entries) =>
                entries.filter((y) => !copies(x, y)).length > 1);
            // A separate export can continue one member of a group. Compare
            // against that member only, using the file's own IDs and names.
            const member = (entries, x) => {
                const exact = entries.find((y) => y.entry.id === x.entry.id);
                if (exact) return exact;
                const candidates = entries.filter((y) => !copies(x, y));
                const named = candidates.filter((y) => sameLabel(y.p.name, x.p.name) || sameLabel(y.entry.name, x.entry.name));
                if (named.length === 1) return named[0];
                const linked = (named.length ? named : candidates).filter((y) =>
                    startsWith(x.p.events, y.p.events) || startsWith(y.p.events, x.p.events));
                if (linked.length === 1) return linked[0];
            };
            const reusesId = (x, y) => x.explicit && x.input.data.id !== col.id &&
                x.input.data.id !== y.input.data.id && y.named.some((s) =>
                    s.id === sourceId(x.entry) && !continuesBoard(x.entry, s, col, projects, replayed));
            const separateRows = (x, y) => x.explicit && y.explicit && x.input !== y.input &&
                x.input.data.id === y.input.data.id && sourceId(x.entry) !== sourceId(y.entry);
            // A loose backup can use the renamed suite label while the
            // inline continuation uses the original project name. Require
            // evidence of that rename from the saved project, even on copy.
            const renamedOwner = (extra, row) => {
                if (extra.input !== row.input || extra.explicit || !row.explicit) return false;
                const copy = extra.entry[copiedOwner];
                const owner = copy ?? extra.stored;
                const original = copy ? copy.projectName : projects.get(owner?.project)?.name;
                const sameOwner = copy ? copy.id === row.entry[inlineOwner]?.id : extra.stored === row.stored;
                return sameOwner && owner?.name === extra.p.name && original === row.p.name;
            };
            const sameListing = (x, y) => {
                // The same row across snapshots can be renamed. Otherwise
                // a manifest listing both boards outweighs shared events,
                // whether the histories are packed or downloaded separately.
                const sameRow = x.explicit && y.explicit && x.input.data.id === y.input.data.id &&
                    sourceId(x.entry) === sourceId(y.entry);
                // A dictionary or array entry may have been assigned a
                // label by inference. It can still follow a renamed owner
                // with the same internal project name.
                const independent = (x.explicit || x.entry === x.input) && (y.explicit || y.entry === y.input);
                const different = !sameLabel(label(x), label(y));
                const sameProject = sameLabel(x.p.name, y.p.name);
                if (!sameRow && different && (independent || !sameProject) &&
                    !renamedOwner(x, y) && !renamedOwner(y, x)) {
                    const a = boards(label(x)), b = boards(label(y));
                    if (a.some((row, i) => row && b[i] && row !== b[i])) return false;
                }
                // Independent collections can assign the same ordinal ID
                // to different boards. A local name distinguishes the two
                // even if neither board has a history of its own yet.
                // The project inside B can still be named A after a copy.
                // That inferred owner cannot erase A's separate listing.
                const distinct = different && x.named.length && y.named.length;
                if (distinct && (x.input !== y.input || !sameProject)) return false;
                // A suite ID is scoped to its collection. Different rows in
                // two snapshots of that collection are separate boards too.
                if (separateRows(x, y)) return false;
                // A one-row manifest from a peer is not proof of a rename.
                // Check for a link to the locally identified board first.
                if (x.explicit && y.explicit && x.input.data.id !== y.input.data.id && different) {
                    // A renamed suite can still be identified by its saved
                    // listing even when neither incoming label is current.
                    const [known, other] = x.named.length || (!y.named.length && x.stored) ? [x, y] : [y, x];
                    const candidates = known.named.length ? known.named : known.stored ? [known.stored] : [];
                    if (candidates.length && !candidates.some((s) => knownNames(s).includes(label(other)) ||
                        continuesBoard(other.entry, s, col, projects, replayed))) return false;
                }
                if (different && (reusesId(x, y) || reusesId(y, x))) return false;
                if (x.stored && y.stored) return x.stored === y.stored;
                // A differently named download may carry the only copy of
                // a sibling's findings. Keep it for the placement check.
                if (!x.explicit || !y.explicit) {
                    if (distinct) return false;
                    if (!x.named.length && !y.named.length && !x.stored && !y.stored) return true;
                    return sameProject || !different || sameLabel(label(x), y.p.name) || sameLabel(label(y), x.p.name);
                }
                if (x.entry.id === y.entry.id) return true;
                if (x.input === y.input) return false;
                const xs = together.get(x.input), ys = together.get(y.input);
                return (xs.length === 1 || member(xs, y) === x) && (ys.length === 1 || member(ys, x) === y);
            };
            // Pick one explicit owner for identical snapshots before comparing
            // continuations. Prefer a known suite over a more recent alias
            // which may require an explicit destination.
            const rank = (x) => col.suites.some((s) => s.id === x.entry.id) ? 2 : Number(!!x.stored);
            const preferred = listed.slice().sort((a, b) =>
                rank(b) - rank(a) ||
                Number(b.input.data.id === col.id) - Number(a.input.data.id === col.id) ||
                Date.parse(b.input.data.edited) - Date.parse(a.input.data.edited) ||
                sourceId(a.entry).localeCompare(sourceId(b.entry)) ||
                a.input.file.localeCompare(b.input.file) || a.input.data.id.localeCompare(b.input.data.id) ||
                a.entry.name.localeCompare(b.entry.name));
            const owners = [];
            const separateAdvice = (x, y) => {
                if (!x.explicit || !y.explicit || x.input === y.input) return "";
                return sourceId(x.entry) === sourceId(y.entry) ?
                    " If these are separate boards, add a new suite and load its project backup from the suite menu." :
                    " If these are separate boards, import the files one at a time.";
            };
            for (const x of preferred) {
                // Separate snapshots can reuse a display name for two IDs.
                // If both claim one local slot, neither file gets to write
                // first merely because its filename or ID sorts earlier.
                if (x.named.length === 1 && listed.some((y) => separateRows(x, y) && sameLabel(label(x), label(y)) &&
                    (!x.stored || !y.stored || x.stored === y.stored) &&
                    (x.p.events.length !== y.p.events.length || !startsWith(x.p.events, y.p.events)))) {
                    refuse(x, "Different suite IDs share the name “" + label(x) +
                        "”. Compare the reviews and load the backup from the intended suite.");
                    consumed.add(x.entry);
                    continue;
                }
                if (together.get(x.input).length === 1 && repeated.some((entries) =>
                    entries.some((y) => !copies(x, y)) && !member(entries, x))) {
                    refuse(x, "Several listed suites share this history. Load the backup from the intended suite.");
                    consumed.add(x.entry);
                    continue;
                }
                const duplicate = owners.find((y) => !copies(x, y) &&
                    y.p.events.length === x.p.events.length && startsWith(y.p.events, x.p.events) && sameListing(x, y));
                if (!duplicate) owners.push(x);
                else {
                    if (!supersede(x, duplicate)) continue;
                    consumed.add(x.entry);
                    refuse(x, "An identical review is already listed in " + duplicate.input.file + "." +
                        separateAdvice(x, duplicate));
                }
            }
            for (const x of group) {
                if (x.p.name.endsWith(" (copy)") || label(x).endsWith(" (copy)")) {
                    const originals = group.filter((y) => y !== x && fromCopy(x, y)).map(label);
                    if (originals.length) relatives.set(x.p, originals);
                    if (!x.explicit && originals.includes(label(x))) {
                        refuse(x, "This copy shares review history with “" + label(x) +
                            "”. The shortened name is ambiguous. Open the intended suite to compare the reviews.");
                        continue;
                    }
                }
                if (x.explicit) continue;
                const duplicate = owners.find((y) => !copies(x, y) && sameListing(x, y) &&
                    y.p.events.length === x.p.events.length && startsWith(y.p.events, x.p.events));
                if (duplicate) {
                    if (!supersede(x, duplicate)) continue;
                    refuse(x, duplicate.p.name === x.p.name
                        ? "This backup is already included in " + duplicate.input.file + "."
                        : "The review is identical to one in " + duplicate.input.file + " under a different name. Kept the listed suite.");
                } else if (multipleListings(x))
                    refuse(x, "Several listed suites share this history. Load the backup from the intended suite.");
            }
            // Two downloads of one update are not independent witnesses
            // against each other. Keep the unambiguous filename first and
            // check the other's label before treating it as a duplicate.
            const downloads = [];
            for (const x of group.filter((x) => x.input === x.entry && !rejected.has(x.entry) &&
                (x.named.length || x.stored || x.fileBoard)).sort((a, b) => Number(!!a.filed) - Number(!!b.filed))) {
                const duplicate = downloads.find((y) => sameLabel(x.p.name, y.p.name) && sameListing(x, y) &&
                    x.p.events.length === y.p.events.length && startsWith(x.p.events, y.p.events));
                if (!duplicate) downloads.push(x);
                else if (supersede(x, duplicate))
                    refuse(x, "Same suite as " + duplicate.input.file + ". The backups are identical.");
            }
            const unique = group.filter((x) => !rejected.has(x.entry));
            for (const x of unique) {
                if (x.key) continue;
                const { entry, p } = x;
                const matches = unique.filter((y) => {
                    if (x === y || copies(x, y)) return false;
                    if (!y.key && y.p.events.length < p.events.length && startsWith(p.events, y.p.events)) return false;
                    if (!y.key && y.p.events.length === p.events.length && startsWith(p.events, y.p.events) &&
                        sameLabel(suiteLabel(y.p.name), suiteLabel(p.name))) return false;
                    return sameListing(x, y);
                });
                if (!matches.length) continue;
                const later = matches.sort((a, b) => b.p.events.length - a.p.events.length)[0];
                if (matches.filter((y) => y.key).length <= 1 && later.p.events.length > p.events.length &&
                    startsWith(later.p.events, p.events) && matches.every((y) => startsWith(later.p.events, y.p.events))) {
                    if (!supersede(x, later)) continue;
                    if (x.explicit) continued.set(entry, later);
                    refuse(x, "The backup of “" + p.name + "” predates the newer backup of “" +
                        later.p.name + "” in " + later.input.file + ". Check that file’s import result." +
                        separateAdvice(x, later));
                } else {
                    const message = "Several histories of “" + p.name + "” share a starting point. Compare them and import one at a time.";
                    // With incompatible independent exports there is no
                    // authoritative listing to add to the collection.
                    const branches = [x, ...matches];
                    const listings = branches.filter((y) => y.explicit);
                    if (new Set(listings.map((y) => y.input)).size > 1 && new Set(listings.map((y) => y.entry.id)).size > 1)
                        for (const y of branches) disputed.add(y.entry);
                    // A review carried from local storage is the fallback
                    // for the copy. Reject the competing file histories only.
                    for (const y of branches) if (!y.entry[carriedProject]) refuse(y, message);
                }
            }
        }
        if (!rejected.size) return chosen;
        problems.push(...rejected.values());
        // A loose continuation belongs with its closest listed ancestor.
        // For the same suite ID, take the latest edit of its name, even
        // when that edit accompanied an older version of the review.
        const replacements = new Map(), ancestors = new Map();
        const omitted = (s) => rejected.has(s) || consumed.has(s);
        for (const [s, later] of continued) {
            if (later.explicit || rejected.has(later.entry)) continue;
            const prior = ancestors.get(later.entry);
            if (!prior || s.project.events.length > prior.project.events.length ||
                (s.project.events.length === prior.project.events.length && sourceId(s) < sourceId(prior)))
                ancestors.set(later.entry, s);
        }
        for (const input of manifests) {
            const canOwn = manualOwnership(input.data, col, projects, replayed);
            for (const s of packed(input)) {
                if (!rejected.has(s) || consumed.has(s) || s.loose || (disputed.has(s) && !col.suites.some((x) => x.id === s.id))) continue;
                const later = continued.get(s);
                if (later) {
                    const listing = later.explicit ? later.entry : ancestors.get(later.entry);
                    if (listing && s.id !== listing.id) continue;
                    if (later.explicit && (input.data.id !== later.input.data.id ||
                        Date.parse(input.data.edited) <= Date.parse(later.input.data.edited))) continue;
                    if (listing && !rejected.has(later.entry) && !consumed.has(later.entry)) {
                        const project = later.entry === later.input ? later.input.data : later.entry.project;
                        // Moving an inferred entry to its listed ancestor
                        // can cross board labels even when both projects
                        // still carry the same internal name.
                        const inferred = !later.explicit && later.entry !== later.input && !later.entry.loose;
                        const source = { file: later.input.file, inferredName: inferred ? later.entry.name : undefined,
                            manualEvents: s.project.events };
                        replacements.set(s, { ...s, project, [historySource]: source });
                        consumed.add(later.entry);
                        continue;
                    }
                    if (!rejected.has(later.entry)) continue;
                }
                // Omit a rejected alias unless a sibling still needs the
                // reservation to avoid claiming that same stored review.
                const p = replayed(s.project);
                const stored = destination({ entry: s, p, key: keyOf(p), explicit: listedHistory(s), canOwn });
                if (!s.looseFile && stored && stored.id !== s.id &&
                    !packed(input).some((other) => other !== s && listedHistory(other) && other.project &&
                        !omitted(other) && !canOwn(other, stored))) continue;
                // Keep a missing listing visible and allow a newer name to
                // be retried. The refusal was already reported above.
                replacements.set(s, { id: s.id, name: s.name, unread: [] });
            }
        }
        return chosen.filter((x) => !omitted(x)).map((x) => {
            if (!packed(x).some(omitted)) return x;
            const suites = x.data.suites.flatMap((s) => {
                if (replacements.has(s)) return replacements.get(s);
                if (!omitted(s)) return s;
                // Consuming a loose entry never consumes its inferred listing.
                return !s.loose && s.looseFile !== undefined ? { id: s.id, name: s.name, unread: [] } : [];
            });
            const refused = new Set(packed(x).filter((s) => rejected.has(s)));
            return { ...x, data: { ...x.data, suites: protectNames(suites, refused, col, projects, x.data.id) } };
        });
    }
    // Restored copies can have the same early events under different
    // names. Compare against all local reviews, including those with no
    // empty listing. A shared prefix alone cannot outrank a named owner.
    function manualOwners(suites, projects, row, q) {
        const related = [], named = [];
        for (const s of suites) {
            const p = projects.get(s.project);
            if (!manualHistory(p) || !sameEvent(p.events[0], q.events[0])) continue;
            if (s.id === row.id) return [s];
            if (manualCopy(s, p, row, q)) continue;
            if ([s.name, p.name].some((name) => sameLabel(name, row.name) || sameLabel(name, q.name))) named.push(s);
            else if (p.events[1] && q.events[1] && sameEvent(p.events[1], q.events[1])) related.push(s);
        }
        return named.length ? named : related;
    }
    // A saved project can return before it has ever imported a draft.
    // As with named copies, only a consistent history identifies it.
    function returningOwners(row, col, projects, replayed) {
        const key = packedKey(row);
        if (key) {
            const owners = col.suites.filter((s) => projects.has(s.project) && imports(projects.get(s.project)).includes(key));
            if (owners.length || !row.project) return owners;
        }
        // A manual review may have gained its first draft since the
        // last import. The old owner has no draft ID to match yet.
        const q = replayed(row.project);
        if (!manualHistory(q)) return [];
        return manualOwners(col.suites, projects, row, q).filter((s) =>
            !(key && s.key) && continuesManual(s, projects.get(s.project), row, q));
    }
    // A manifest may list the local suite empty and pack its manual
    // history on a different row. Resolve both rows before either can
    // reserve the suite or carry a second copy of its approval.
    function listedManual(input, col, projects, attempt, problems, copying) {
        const rows = input.data.suites;
        const empty = rows.filter((s) => !s.loose && !s.project && !s.draft);
        if (!empty.length || !rows.some((s) => s.project)) return input;
        const mapped = copying ? col.suites : linkedListings(input.data, col, projects,
            (data) => data && attempt({ kind: "backup", data }).value);
        const owners = new Map();
        for (const [i, s] of mapped.entries()) {
            const slot = empty.find((row) => row.id === s.id);
            const p = projects.get(s.project);
            if (slot && manualHistory(p)) owners.set(slot, { stored: col.suites[i], p, matches: [] });
        }
        if (!owners.size) return input;
        const available = manualOwnership(input.data, col, projects,
            (data) => data && attempt({ kind: "backup", data }).value);
        const claims = new Map(), invalid = new Set();
        const replacements = new Map(), omitted = new Set();
        for (const row of rows) {
            if (!row.project || row.loose || looseEntry(row)) continue;
            const { value: q, error } = attempt({ kind: "backup", data: row.project });
            const local = col.suites.find((s) => s.id === row.id);
            if (error) {
                invalid.add(row);
                // A corrected history will join the listed owner. Do not
                // reserve its rejected alias as another missing suite.
                if (!copying && !local && [...owners.values()].some(({ stored, p }) => manualHint(stored, p, row.project))) {
                    omitted.add(row);
                    problems.push({ file: row.name, message: error.message });
                }
                continue;
            }
            if (!manualHistory(q)) continue;
            const candidates = manualOwners(local?.project ? col.suites : col.suites.filter((s) => available(row, s)),
                projects, row, q);
            if (local?.project) {
                // A loaded sibling keeps its explicit ID. A history that
                // belongs elsewhere cannot authorize that owner's rename.
                if (candidates.length && !candidates.includes(local)) invalid.add(row);
                continue;
            }
            claims.set(row, candidates.length);
            for (const { stored, matches } of owners.values())
                if (candidates.includes(stored)) matches.push({ row, q });
        }
        for (const [slot, { stored, p, matches }] of owners) {
            if (!matches.length) continue;
            const [{ row, q }] = matches;
            if (matches.length > 1 || claims.get(row) > 1 || !continuesManual(stored, p, row, q)) {
                replacements.set(slot, { ...slot, unread: slot.unread ?? [] });
                for (const match of matches) {
                    if (omitted.has(match.row)) continue;
                    omitted.add(match.row);
                    const ambiguous = matches.length > 1 || claims.get(match.row) > 1;
                    problems.push({ file: input.file, message: ambiguous
                        ? "Several entries fit this history. Load the backup from the intended suite."
                        : "Both copies of “" + stored.name + "” contain different review work. Compare them and import one at a time." });
                }
            } else if (!copying) {
                // The stored ID owns the update. A copy instead keeps
                // the supplied row and leaves the omitted suite empty.
                omitted.add(row);
                replacements.set(slot, { ...slot, id: stored.id, project: row.project, [packedLabel]: row.name,
                    [matchedListing]: { listing: slot.id, id: row.id, key: keyOf(q), manual: true } });
            }
        }
        if (!omitted.size && !invalid.size) return input;
        const kept = rows.filter((s) => !omitted.has(s)).map((s) => replacements.get(s) ?? s);
        const suites = protectNames(kept, invalid, { suites: mapped.filter((s) => manualHistory(projects.get(s.project))) }, projects);
        return { ...input, data: { ...input.data, suites } };
    }
    // A separately exported copy can retain the project's original name
    // after a suite rename. Only a continuation with no competing local
    // label can use that relationship to keep the two exports together.
    function continuesBoard(row, here, col, projects, replayed) {
        const before = projects.get(here.project);
        if (!manualHistory(before) || row.project?.name !== here.name ||
            col.suites.some((s) => s !== here && s.name === row.name.trim())) return false;
        const p = replayed(row.project);
        return !!p && startsWith(p.events, before.events);
    }
    // Two collections in a batch can use the same suite ID for unrelated
    // work. Scope conflicting IDs to their source before any lookup by
    // filename, history or row order. Exports of one source stay linked.
    function batchListings(chosen, col, loads, projects, replayed) {
        const manifests = chosen.filter((x) => x.kind === "collection" && loads(x));
        if (!manifests.length) return chosen;
        // A named manual download can reserve a local listing just like
        // another manifest. A peer's ordinal must not displace that name.
        const downloads = new Set(chosen.filter((x) => x.kind === "backup" && loads(x) && manualHistory(x.data))
            .map((x) => suiteLabel(x.data.name)));
        if (manifests.length < 2 && !downloads.size) return chosen;
        const groups = new Map();
        const local = new Map(col.suites.map((s) => [s.id, s]));
        for (const { data } of manifests) for (const row of data.suites) {
            if (row.loose) continue;
            if (!groups.has(row.id)) groups.set(row.id, { labels: new Set(), sources: new Map() });
            const group = groups.get(row.id);
            group.labels.add(row.name.trim());
            if (!group.sources.has(data.id)) group.sources.set(data.id, { keys: new Set() });
            const source = group.sources.get(data.id);
            const here = local.get(row.id);
            if (data.id === col.id || here?.name === row.name.trim() ||
                (here && downloads.has(here.name) && continuesBoard(row, here, col, projects, replayed))) source.id = row.id;
            const key = !provisional(row) && packedKey(row);
            if (key && loads(row.project ? { kind: "backup", data: row.project } : { kind: "draft", data: row.draft }))
                source.keys.add(key);
        }
        // Collector output and separate copies can name one draft
        // differently. A shared, validated project ID identifies the
        // same work even when a third collection reuses the listing ID.
        for (const [id, group] of groups) {
            const here = local.get(id);
            if (here && downloads.has(here.name) && !group.sources.has(col.id)) {
                group.labels.add(here.name);
                group.sources.set(col.id, { id, keys: new Set() });
            }
            if (group.sources.size < 2 || group.labels.size < 2) continue;
            const byProject = new Map();
            for (const source of group.sources.values()) {
                if (source.keys.size !== 1) continue;
                const [key] = source.keys;
                if (source.id || here?.key === key || (!here && !group.sources.has(col.id) && key === id))
                    byProject.set(key, id);
            }
            for (const source of group.sources.values()) {
                if (source.id) continue;
                if (source.keys.size !== 1) source.id = crypto.randomUUID();
                else {
                    const [key] = source.keys;
                    if (!byProject.has(key)) byProject.set(key, crypto.randomUUID());
                    source.id = byProject.get(key);
                }
            }
        }
        return chosen.map((input) => {
            if (input.kind !== "collection" || !loads(input) || input.data.id === col.id) return input;
            const { data } = input;
            const suites = data.suites.map((s) => {
                const group = groups.get(s.id);
                if (s.loose) return s;
                const id = group.sources.get(data.id).id;
                return !id || id === s.id ? s : { ...s, [originalListingId]: s.id, id };
            });
            return { ...input, data: { ...data, suites } };
        });
    }
    function foreignListing(s, collection, aliases) {
        if (!aliases.has(collection)) aliases.set(collection, new Map());
        const ids = aliases.get(collection);
        if (!ids.has(s.id)) ids.set(s.id, crypto.randomUUID());
        return { ...s, [originalListingId]: sourceId(s), id: ids.get(s.id) };
    }
    // These comparisons also run before replay, while malformed entries
    // still occupy their listings. Do not assume the incoming events are valid.
    const manualName = (raw) => typeof raw?.name === "string" ? raw.name.trim() : undefined;
    // The first review action may be a question or a finding. Require a shared
    // setup beyond a coincidental first action, or a complete prefix.
    const sharesReview = (relation, incomingWork) => relation.reviewWork ||
        (incomingWork && (relation.shared || relation.common > 1));
    // Two suites may have the same display name. Report the stronger
    // relationship when either of them shares decisions with the backup.
    function sharedLabels() {
        const setups = new Set(), reviewed = new Set();
        const setupOnly = (name) => setups.has(name) && !reviewed.has(name);
        return {
            add(name, reviewWork) {
                if (reviewWork) reviewed.add(name);
                else setups.add(name);
            },
            setupOnly,
            describe(change) {
                const onlySetup = [...setups].filter(setupOnly);
                if (onlySetup.length) change.sharedSetups = onlySetup;
            },
        };
    }
    function manualRelation(p, incoming, byLabel = false) {
        const events = incoming?.events;
        if (!manualHistory(p) || (!byLabel && p.name !== manualName(incoming)) ||
            !Array.isArray(events) || !events.length) return {};
        const common = Math.min(p.events.length, events.length);
        // An unsigned setup can be copied freely. Findings, questions and
        // answers can identify a review even before the first sign-off.
        let signed = false, reviewWork = false;
        for (let i = 0; i < common; i++) {
            if (!events[i]?.cmd || !sameEvent(p.events[i], events[i])) return { signed, reviewWork, common: i };
            const type = p.events[i].cmd.type;
            if (type === "review") signed = true;
            if (reviewActions.has(type)) reviewWork = true;
        }
        return { signed, reviewWork, shared: true, common };
    }
    // Independently numbered collections can reuse a local manual ID
    // for another suite. A co-listed namesake takes precedence over
    // that coincidence, including when both histories start alike.
    function separateManualIds(data, col, projects, aliases = new Map()) {
        if (data.id === col.id || !col.suites.some((s) => manualHistory(projects.get(s.project)))) return data;
        const local = new Map(col.suites.map((s) => [s.id, s]));
        const rows = data.suites.filter((s) => !s.loose);
        const listed = new Map(rows.map((s) => [s.id, s]));
        const direct = new Map();
        const byId = (id) => {
            if (!direct.has(id))
                direct.set(id, manualRelation(projects.get(local.get(id)?.project), listed.get(id)?.project));
            return direct.get(id);
        };
        // A renamed copy can share a template or even an approval with
        // another suite. Compare the common history at both ends of a
        // proposed label match before displacing either original ID.
        const competing = (owner, row) => {
            const p = projects.get(owner.project);
            const match = manualRelation(p, row.project, true);
            if (!match.common) return false;
            const a = byId(owner.id), b = byId(row.id);
            // If the peer lists both boards, either or both can have
            // diverged from the template. Reserve the matching label
            // even when neither branch contains a shared sign-off.
            if (!match.shared && !match.signed && !a.common && match.common <= (b.common ?? 0)) return false;
            // A longer history still identifies its owner when the
            // copies diverged. Report that conflict on the original
            // review instead of extending a sibling's shorter template.
            if (a.common > match.common || b.common > match.common) return false;
            // Only use corroborating IDs to break a tie. Two boards
            // still at the template cannot overrule a longer history.
            if (a.shared && b.shared && a.common === match.common && b.common === match.common &&
                (p.name !== manualName(row.project) ||
                !similar(rows, [local.get(row.id).name]).length ||
                !similar(col.suites, [listed.get(owner.id).name]).length)) return false;
            return true;
        };
        return { ...data, suites: data.suites.map((s) => {
            const here = local.get(s.id);
            if (!here || s.loose || here.name === s.name.trim() || here.key) return s;
            if (here.project && !manualHistory(projects.get(here.project))) return s;
            // Check both directions. The peer can omit the local label
            // while listing another saved suite under the reused ID.
            // An explicit first draft without added decisions still
            // follows its listing through the normal confirmation path.
            const events = s.project?.events, held = projects.get(here.project);
            if (Array.isArray(events) && events[0]?.cmd && events[0].cmd.type !== "import") {
                // A reviewer can explicitly pair two differently named
                // suites. Preserve that choice for this peer's listing
                // only. Normal validation and conflict checks still apply.
                const confirmed = here.manualSource;
                if (held && confirmed?.collection === data.id && confirmed.destination === here.name &&
                    confirmed.name.trim() === s.name.trim() &&
                    held.name === manualName(s.project) && sameEvent(held.events[0], events[0])) return s;
                // Exports omit local confirmations. Once a renamed project
                // shares a signed history, keep subsequent work together.
                // Let the normal history comparison report divergent edits.
                const { signed, shared, common } = byId(s.id);
                const returning = common && held.name !== here.name && held.name === s.name.trim();
                const own = similar(col.suites, [s.name.trim()]);
                // Two listed suites may share even a signed prefix. An
                // independent destination for that history outranks a
                // coincident ordinal ID in either direction.
                if (common) {
                    if (similar(rows, [here.name]).some((row) => row !== s &&
                        ((!row.project && !row.draft && !returning) || competing(here, row))) ||
                        own.some((other) => other !== here && competing(other, s)))
                        return foreignListing(s, data.id, aliases);
                }
                // A fork before the first approval still needs the
                // normal conflict check on the original project.
                if (returning || (signed && held.name !== here.name)) return s;
                const draftOnly = shared && events.length > held.events.length &&
                    events.slice(held.events.length).every((e) => e?.cmd?.type === "import");
                // A separate copy can move several labels at once.
                // Preserve an unambiguous history on its original ID
                // when the competing label belongs to unrelated work.
                if (common && own.every((other) => other.project)) return s;
                if (!draftOnly && own.length && !own.includes(here)) return foreignListing(s, data.id, aliases);
            }
            // A foreign project returning to a different local review
            // must not consume an unrelated empty slot by ordinal ID.
            if (!here.project && Array.isArray(events) && events[0]?.cmd &&
                col.suites.some((other) => {
                    const p = projects.get(other.project);
                    return manualHistory(p) && sameEvent(p.events[0], events[0]);
                })) return foreignListing(s, data.id, aliases);
            const matches = similar(rows, [here.name]);
            return matches.length && !matches.includes(s) ? foreignListing(s, data.id, aliases) : s;
        }) };
    }
    // A foreign listing with no contents cannot confirm a rename.
    // Release a conflicting ID before reserving destinations so a
    // sibling can still take its exact name, in either row order.
    // An empty unread list marks a refused entry held for retry. Actual
    // unread fields must still be reported under their missing suite.
    function separateListings(data, col, projects, loads, replayed, { aliases = new Map(), histories = data.suites } = {}) {
        if (!col.suites.length) return data;
        if (data.id === col.id)
            return { ...data, suites: recoverManualListings(data.id, data.suites, col, projects, replayed) };
        data = separateManualIds(data, col, projects, aliases);
        const local = new Map(col.suites.map((s) => [s.id, s]));
        const conflict = (s) => {
            const here = local.get(s.id);
            if (!here || here.name === s.name.trim() || s.loose) return false;
            if (!s.project && !s.draft) return s.unread?.length !== 0;
            // Name matches are provisional, including unnamed array
            // entries. A literal ID or packed row still needs readable
            // contents and cannot replace a different bound project.
            const key = packedKey(s);
            if (provisional(s)) return true;
            if (!loads(s.project ? { kind: "backup", data: s.project } : { kind: "draft", data: s.draft })) return true;
            const held = projects.get(here.project);
            if (!here.key) {
                // A draft already bound elsewhere is not this manual
                // review's first draft, even if the peer reused its ID.
                if (key && col.suites.some((other) => {
                    const project = projects.get(other.project);
                    return other !== here && project && imports(project).includes(key);
                })) return true;
                if (!manualHistory(held)) return false;
                const incoming = replayed(s.project);
                // An unrelated review cannot continue this manual suite.
                // Its real continuation can be listed under another ID.
                if (incoming && human(incoming)) return !sameEvent(held.events[0], incoming.events[0]);
                return histories.some((other) => other !== s && other.project &&
                    continuesManual(here, held, other, replayed(other.project)));
            }
            if (here.key === key) return false;
            // A hand-built review can predate its first draft.
            if (!key) return !held || !earlierManual(held, s.project);
            return !held || !imports(held).includes(key);
        };
        // A populated snapshot can still fill its earlier listing.
        // Two bare names alone cannot establish a rename.
        const suites = data.suites.map((s) => conflict(s) ? foreignListing(s, data.id, aliases) : s);
        return { ...data, suites: recoverManualListings(data.id, suites, col, projects, replayed, aliases) };
    }
    // Resolve a peer's changed IDs as a set. A row can be proposed for
    // only one board, and the same comparison applies in both directions.
    function rankPeerListings(collection, suites, col, projects, replayed, owners, claims) {
        const local = new Map(col.suites.map((s) => [s.id, s]));
        const choices = [];
        // Count all listings, including empty ones. An exact namesake
        // without a history can hide a continuing case-edited backup
        // during ordinary name placement.
        const counts = new Map();
        for (const row of suites) if (!row.loose) {
            const name = plain(row.name);
            counts.set(name, (counts.get(name) ?? 0) + 1);
        }
        const rows = suites.filter((row) => row.project && listedHistory(row)).map((row) => {
            const name = row.name.trim(), q = replayed(row.project), direct = local.get(row.id);
            const depth = direct && manualRelation(projects.get(direct.project), q, true).common;
            return { row, q, name, normalized: plain(name), depth };
        });
        for (const owner of owners) {
            const links = owner.manualOrigins.filter((x) => x.collection === collection);
            if (!links.length) continue;
            const entry = claims.get(owner.id);
            const labels = links.map((x) => x.label ?? x.name).filter(Boolean);
            const p = projects.get(owner.project);
            const earlier = labels.map(plain), current = plain(owner.name);
            // A single unchanged label without an ID claim can use
            // ordinary placement, preserving explicitly carried copies.
            if (!entry && !labels.some((name) => name !== owner.name) && !(counts.get(current) > 1)) continue;
            const depth = entry ? manualRelation(p, replayed(entry.project), true).common : 0;
            for (const { row, q, name, normalized, depth: directDepth } of rows) {
                const previous = labels.includes(name) ? 2 : Number(earlier.includes(normalized));
                const now = owner.name === name ? 2 : Number(current === normalized);
                // An earlier pass may already have resolved a renamed
                // continuation to this local ID before checking loose files.
                const remembered = Number(row === entry || (row.id === owner.id && sourceId(row) !== row.id));
                const { common, shared } = manualRelation(p, q, true);
                if (!common) continue;
                if (!remembered) {
                    // Without either label, require a strictly stronger
                    // continuation unique to this board. A shared template
                    // alone cannot displace a remembered assignment.
                    const named = previous || now;
                    if (!named && (!entry || !shared || common <= depth || manualCopy(owner, p, row, q))) continue;
                    if (directDepth > common) continue;
                    const others = named ? similar(col.suites, [name]) : col.suites;
                    if (others.some((x) => x !== owner &&
                        manualRelation(projects.get(x.project), q, true).common >= common)) continue;
                }
                choices.push({ id: owner.id, row, common, previous, current: now, remembered });
            }
        }
        // Settle the strongest pairs first. Once a row goes to another
        // board, consider the remaining snapshots and forks for the
        // displaced board. Equal ranks never use file order as evidence.
        const compare = (a, b) => b.common - a.common || b.previous - a.previous ||
            b.current - a.current || b.remembered - a.remembered;
        choices.sort(compare);
        const assigned = new Map(), used = new Set();
        for (let i = 0; i < choices.length;) {
            let end = i + 1;
            while (end < choices.length && !compare(choices[i], choices[end])) end++;
            const group = choices.slice(i, end).filter(({ id, row }) => !assigned.has(id) && !used.has(row));
            const seen = new Set(), tied = new Set();
            for (const { id, row } of group) for (const key of [id, row]) {
                if (seen.has(key)) tied.add(key);
                seen.add(key);
            }
            for (const { id, row } of group) if (!tied.has(id) && !tied.has(row)) {
                assigned.set(id, row);
                used.add(row);
            }
            i = end;
        }
        for (const [id, row] of claims) if (used.has(row)) claims.delete(id);
        for (const [id, row] of assigned) claims.set(id, row);
    }
    // A previous import can keep an expected suite's local ID or
    // displace an unrelated ID. Recover that pairing before checking
    // dictionary keys so inline and keyed histories follow the same rule.
    function recoverManualListings(collection, suites, col, projects, replayed, aliases) {
        const owners = col.suites.filter((s) => s.manualOrigins);
        if (!owners.length) return suites;
        // Resolve the set before assigning any IDs. A returning board
        // and a new one may share an ordinal across collections, and
        // two returning boards can even have exchanged IDs.
        const listed = new Map(suites.map((s) => [s.id, s]));
        const claims = new Map();
        for (const s of suites) {
            if (!s.project || !listedHistory(s)) continue;
            const direct = col.suites.find((x) => x.id === s.id);
            if (direct && collection === col.id) continue;
            const q = replayed(s.project);
            if (!manualHistory(q)) continue;
            const matches = owners.filter((x) => {
                const p = projects.get(x.project);
                const match = rememberedHistory(x, collection, s, p, q);
                if (!match) return false;
                const { link, common } = match;
                const occupying = listed.get(x.id);
                if (occupying && occupying !== s) {
                    if (collection === col.id || occupying.loose || (x.key && packedKey(occupying) === x.key))
                        return false;
                    const competing = manualRelation(p, replayed(occupying.project), true).common;
                    if (competing > common || (competing === common && occupying.name.trim() === x.name))
                        return false;
                }
                // A peer ID may still be in use here after reassignment.
                // A remembered assignment breaks a tie with that ID
                // unless another label or stronger history intervenes.
                const confirmed = link.name === s.name.trim() && link.destination === x.name;
                if (direct && manualRelation(projects.get(direct.project), q, true).common > common) return false;
                // Once either label changes, a matching board with at
                // least as much history deserves the usual placement
                // check. Don't reinstate a displaced ID on a later pass.
                if (confirmed) return true;
                return !similar(col.suites, [s.name.trim()]).some((other) => other !== x &&
                    (other === direct || !listed.has(other.id)) &&
                    manualRelation(projects.get(other.project), q, true).common >= common);
            });
            if (matches.length !== 1) continue;
            const id = matches[0].id;
            claims.set(id, claims.has(id) ? null : s);
        }
        if (collection !== col.id) rankPeerListings(collection, suites, col, projects, replayed, owners, claims);
        const assigned = new Map();
        for (const [id, entry] of claims) if (entry) assigned.set(entry, id);
        return suites.map((s) => {
            const id = assigned.get(s);
            if (id === s.id) return s;
            if (id) return { ...s, [originalListingId]: sourceId(s), id };
            return claims.get(s.id) ? foreignListing(s, collection, aliases) : s;
        });
    }
    function prepareEntries(col, projects, chosen, problems, copying = false) {
        const tried = new Map();
        // Every backup is replayed once. A draft is tried on a project of its own.
        const attempt = ({ kind, data }) => {
            if (!tried.has(data))
                try {
                    const p = kind === "backup" ? M.replay(data) : kind === "draft" && M.project("Draft");
                    if (kind === "draft") M.apply(p, { type: "import", data });
                    tried.set(data, { value: p || read(data) });
                } catch (error) {
                    tried.set(data, { error });
                }
            return tried.get(data);
        };
        const loads = (x) => !attempt(x).error;
        const replayed = (data) => data && attempt({ kind: "backup", data }).value;
        // Standalone drafts and project downloads have no manifest to
        // repair. They still compete with each other in the placement pass.
        if (!chosen.some((x) => x.kind === "collection"))
            return { checked: chosen, expected: [...col.suites], loads, replayed, pending: new Map(), attempt };
        // On a corrected import the exact namesake may already be held
        // separately from the missing suite. Give the corrected draft a
        // chance to fill the gap before redirecting the returning entry.
        function retry(data) {
            let canOwn;
            return retryLoose(data, loads, () =>
                manualConflicts(data.suites, data.unplaced ?? [], replayed, col, projects), (s) => {
                    if (s.referenced || !provisional(s) || !localGap(s, col.suites)) return false;
                    const owners = returningOwners(s, col, projects, replayed);
                    if (owners.length !== 1) return false;
                    if (packedKey(s)) return true;
                    canOwn ??= manualOwnership(data, col, projects, replayed);
                    return canOwn(s, owners[0]);
                });
        }
        chosen = chosen.map((x) => x.kind === "collection" && loads(x)
            ? { ...x, data: retry(x.data) } : x);
        // Resolve collisions before loose entries or a returning manual
        // history can be paired with an unrelated empty listing.
        if (!copying) {
            const batch = batchListings(chosen, col, loads, projects, replayed);
            const histories = batch.flatMap((x) => {
                if (x.kind === "backup") return [{ name: x.data?.name, project: x.data }];
                return x.kind === "collection" && loads(x) ? x.data.suites.filter((s) => s.project) : [];
            });
            const context = { histories, aliases: new Map() };
            chosen = batch.map((input) => input.kind === "collection" && loads(input)
                ? { ...input, data: separateListings(input.data, col, projects, loads, replayed, context) } : input);
        }
        chosen = chosen.map((input) => input.kind === "collection" && loads(input)
            ? refusedPairs(input, col, projects, problems, copying, attempt) : input);
        chosen = chosen.map((input) => input.kind === "collection" && loads(input)
            ? conflictingFields(input, col, projects, problems) : input);
        chosen = chosen.map((input) => competingEntries(input, loads, replayed, problems, col, projects, copying));
        const expected = [...col.suites];
        for (const input of chosen)
            if (input.kind === "collection" && loads(input)) expected.push(...packed(input).filter((s) => !s.loose));
        const pending = new Map();
        chosen = checkLooseFiles(chosen, { expected, loads, col, projects, replayed, problems, pending, attempt, copying });
        if (copying && col.suites.length) chosen = chosen.map((input) => input.kind === "collection" && loads(input)
            ? listedManual(input, col, projects, attempt, problems, true) : input);
        return { checked: chosen, expected, loads, replayed, pending, attempt };
    }
    function omittedHistories(submitted, histories, col, suites, loads, replayed, superseded, conflictingLabels) {
        if (!suites.length) return [];
        // Refusing a file (for example, a conflicting filename) must not
        // erase evidence that another board contains its review work.
        // Keep readable histories for comparison only, never for placement.
        const queued = new Set(histories.map((row) => row.data));
        const omitted = [];
        const remember = (data, name, id, filed) => {
            if (!data || queued.has(data)) return;
            const p = replayed(data);
            if (!manualHistory(p)) return;
            // A duplicate can point to an earlier export, which can in
            // turn point to a later continuation in this batch.
            let latest = p;
            const seen = new Set();
            while (superseded.has(latest) && !seen.has(latest)) {
                seen.add(latest);
                latest = superseded.get(latest);
            }
            const inside = name ?? suiteLabel(p.name);
            // Keep the project label for diagnostics. If that is also
            // the destination, use the conflicting filename as evidence.
            omitted.push({ id, name: names.includes(inside) ? inside : filed ?? inside,
                filed: filed ?? conflictingLabels.get(p), project: p, latest });
        };
        const names = suites.map((s) => s.name);
        const ids = new Set(suites.map((s) => s.id));
        const byFile = ({ label, picks }) => similar(suites, label, picks?.[0])[0]?.name;
        for (const file of submitted) {
            if (file.kind === "backup" && !queued.has(file.data) && loads(file)) {
                remember(file.data, undefined, undefined, byFile(labels(file, names)));
            }
            if (file.kind !== "collection" || !loads(file)) continue;
            for (const row of [...packed(file), ...(file.data.unplaced ?? [])]) {
                if (!row.project || queued.has(row.project) || !replayed(row.project)) continue;
                const listed = listedHistory(row);
                const filed = !listed && row.looseFile ? byFile(entryLabels(row, row.project.name, names, ids)) : undefined;
                remember(row.project, row.name, listed && file.data.id === col.id ? row.id : undefined, filed);
            }
        }
        return omitted;
    }
    function blankBackups(inputs, histories, suites, current, replayed, loads, pending, brought) {
        // A folder may include another snapshot of a blank template.
        // It has no events to compare and must not reserve a slot ahead
        // of the corresponding download, whichever file came first.
        const fallback = new Set(), changing = new Set(), placeholders = new Set();
        const blanks = histories.filter((x) => !replayed(x.data).events.length);
        if (!blanks.length) return { active: inputs, fallback, changing, placeholders };
        // An import can be the first operation or follow a manual
        // review. In both cases the history outranks an empty template.
        const work = histories.filter((x) => replayed(x.data).events.length)
            .concat(inputs.filter((x) => x.kind === "draft" && x.data && loads(x)));
        if (!work.length) return { active: inputs, fallback, changing, placeholders };
        const title = (x) => x.kind === "draft" ? x.data.project : replayed(x.data).name;
        const downloads = work.filter((x) => !x.listingId);
        const names = suites.map((s) => s.name);
        const templates = new Set(downloads.map(title));
        // The app saves the suite name inside a download. Its normal
        // filename adds no hint, even if the project used a template name.
        const addressed = new Set(downloads.flatMap((x) => {
            const { label, picks } = labels(x, names);
            return [...contentMatches(suites, [title(x)]), ...similar(suites, picks ?? label)];
        }));
        const packedWork = new Set(work.map((x) => x.id).filter(Boolean));
        for (const x of blanks) {
            if (x.inferred || x.pair || x.deferred || pending.has(x.data)) continue;
            const p = replayed(x.data);
            if (!x.listingId) {
                // A custom filename, a normalized label or the contents
                // can address the same slot. Wait for actual placement.
                fallback.add(x);
                continue;
            }
            const row = suites.find((s) => s.id === x.id);
            if (!x.origin || !row || row.needsDraft) continue;
            if (x.rename && x.rename !== row.name) {
                // The proposed name only takes effect if the snapshot
                // succeeds. Neither name can authorize a second suite.
                changing.add(x.rename);
                changing.add(row.name);
                // A saved history can still establish ownership on
                // its own. Let it load before reporting a rename retry.
                if (!current(row)?.events.length) continue;
            }
            if (packedWork.has(row.id) || addressed.has(row) || current(row)?.events.length ||
                (sameBlank(current(row), p) && templates.has(p.name)))
                fallback.add(x);
        }
        // A new listing with only a blank template is available just
        // like an empty listing. Keep the template if the download fails
        // or belongs elsewhere, and never release a nonblank reservation.
        const active = fallback.size ? inputs.filter((x) => !fallback.has(x)) : inputs;
        const reservedIds = new Set(active.map((x) => x.id));
        for (const x of fallback) if (x.id) {
            if (!reservedIds.has(x.id)) brought.delete(x.id);
            else if (packedWork.has(x.id)) placeholders.add(x.id);
        }
        // A packed blank can reserve its place without establishing
        // ownership. It still counts as an empty alternative when we
        // ask about a different suite's manual continuation.
        const blankIds = new Set(blanks.map((x) => x.id).filter((id) => id && !packedWork.has(id)));
        return { active, fallback, changing, placeholders, blankIds };
    }
    // Resolve an input against the batch's original listings and accepted
    // claims. A missing row in the proposal means create one. No proposal
    // means a blank fallback has already been satisfied.
    function resolvePlacement(input, batch) {
        const { kind, data, id, name, unread, several, near, clash } = input;
        const { next, projects, target, current, attempt, listed, held, touched, fallback, brought,
            ambiguous, accounted, changing, changingNames, leaves } = batch;
        if (input.problem) throw Error(input.problem);
        if (clash) throw misfiled(clash, true);
        if (near) called(near, near.map((s) => s.name));
        if (several) throw Error(severalMessage(unread));
        if (unread) throw Error(unreadMessage(unread));
        const { value, error } = attempt(input);
        if (error) throw error;
        const restored = kind === "backup" ? value : null;
        const key = restored ? keyOf(restored) : data.project;
        let byFilename = false;
        // A backup ID can find the suite holding that draft, but it can
        // lose signs and units that the project name keeps.
        const own = [name, restored ? restored.name : key].filter(Boolean);
        let s = input.deferred ? undefined :
            next.suites.find((x) => (id && x.id === id) || (input.owner && x.project === input.owner));
        const looseBlank = fallback.has(input) && !input.listingId;
        if (looseBlank && !s && target === null) {
            // A packed review can introduce a new suite whose
            // download uses the suite label, not the project name.
            // Include successful placements when checking for an
            // exact match, without making them available to fill.
            const placed = next.suites.filter((row) => !brought.has(row.id) || touched.has(row));
            const { label, picks } = labels(input, placed.map((row) => row.name));
            const wrong = filenameConflict(input, { listed: placed, listings: placed }, own);
            if (wrong) throw misfiled(wrong);
            const wanted = [...own, ...(picks ?? label)];
            const slot = called(placed.some((row) => hasName(wanted, row.name)) ? placed : listed, wanted);
            if (slot && touched.has(slot)) return;
        }
        if (ambiguous.has(key)) {
            if (target !== null) s = next.suites[target];
            if (!held.get(s)?.includes(key)) throw Error(ambiguous.get(key));
        }
        s ??=
            next.suites.find((x) => key && x.key === key) ??
            (key || looseBlank ? undefined : next.suites.find((x) => touched.get(x)?.same === same(kind, data))) ??
            // A suite can hold several drafts, each with an ID of its own.
            (restored ? undefined : next.suites.find((x) => held.get(x)?.includes(key)));
        if (target !== null) {
            const wanted = next.suites[target];
            if (s && s !== wanted)
                throw Error("The suite “" + s.name + "” already uses the project ID " + key + ".");
            if (current(wanted) && wanted.key && wanted.key !== key && (restored || !held.get(wanted).includes(key)) &&
                !earlierManual(current(wanted), restored))
                throw Error(
                    "This file has the project ID " +
                        (key ?? "(none)") +
                        " but the suite uses " +
                        wanted.key +
                        ". Keep the same ID so earlier reviews carry over.",
                );
            s = wanted;
        }
        // When no earlier file established ownership, use the
        // packed listing, including its usual confirmation checks.
        s ??= input.deferred;
        if (!s && restored) {
            const separate = accounted.size && !key && manualHistory(restored) && listed.some((row) =>
                row.name === restored.name && emptySlot(row, projects));
            const available = separate ? listed.filter((row) =>
                row.name === restored.name || !accounted.has(row)) : listed;
            s = backupHolder(available, projects, restored, key);
        }
        // A known ID or history identifies the owner, but a standalone
        // file named for a different suite still needs an explicit choice.
        let draftSuite;
        if (s && target === null) {
            const wrong = filenameConflict(input, batch.filenames, own, s);
            if (wrong?.confirm) draftSuite = wrong.filed;
            else if (wrong) throw misfiled(wrong);
        }
        // Check the project and its filename against both sides
        // of a proposed rename before placing a download by name.
        // A saved owner or an explicit suite choice takes priority.
        if (changing.size && !input.listingId && target === null && !current(s)?.events.length) {
            const { label } = labels(input, [...changing]);
            const match = similar(changingNames, [...own, ...label])[0];
            if (match) throw Error("A blank snapshot renames the suite “" + match.name +
                "”. Import the collection first, then load the backup from the intended suite.");
        }
        // An expected suite without a project takes the first file with its name.
        // Names that differ only in punctuation can still belong to different drafts.
        if (!s) {
            const names = listed.map((x) => x.name);
            const { label, picks } = labels(input, names);
            // The backup of a suite made by hand has no project ID, so its name finds that suite.
            const loaded = restored && !key
                ? similar(listed.filter((x) => current(x) && !x.key), [name ?? restored.name]) : [];
            // An event-free project has no identity beyond its
            // listing. Use the same match and confirmation as an
            // empty slot, after checking the incoming draft IDs.
            const available = (x) => !touched.has(x) && emptySlot(x, projects);
            const free = listed.filter((x) => (!restored || !x.needsDraft || (x.name === key && x.name === restored.name)) &&
                (loaded.includes(x) || available(x)) && !leaves(x, input));
            const meant = similar(free, own),
                filed = similar(free, label);
            const both = meant.filter((x) => filed.includes(x));
            // The suite that the contents or the file name fit can also have its draft already.
            const wrong = filenameConflict(input, batch.filenames, own, null, free);
            if (wrong) throw misfiled(wrong);
            const wanted = [...own, ...(picks ?? label)];
            s = called(both.length ? both : free, wanted);
            byFilename = !!s && filed.includes(s) && !meant.includes(s);
            // A suite with a similar name is not the one, when the exact one is taken or
            // waits for another of these files.
            const exact = !s || !hasName(wanted, s.name)
                ? listed.find((x) => hasName(wanted, x.name)) : undefined;
            // A sibling filled by another file in this batch was still
            // empty at the start. Report the same conflict in either order.
            const sibling = exact && (s ?? similar(listed.filter((x) => !current(x) && !hasName(wanted, x.name)), wanted)[0]);
            if (sibling)
                throw Error(
                    "“" +
                        exact.name +
                        (current(exact) || touched.has(exact) ? "” already holds something else" : "” is the suite of another file") +
                        ", and “" +
                        sibling.name +
                        "” only has a similar name. Load the file from the suite it belongs to, or open it as a separate project.",
                );
        }
        if (!s && fallback.has(input) && next.suites.some((row) => touched.get(row)?.sourceName === restored.name))
            return;
        return { input, s, restored, key, byFilename, draftSuite };
    }
    // Refuse disputed IDs and conflicting histories before mutating a row.
    // Return false only for an already satisfied blank.
    function checkPlacement({ input, s, restored, key }, batch) {
        const { kind } = input;
        const { col, next, current, target, touched, held, fallback, seenProjects } = batch;
        // An unassigned file cannot choose between two explicit
        // listings for the same draft. Keep both names for review.
        const incoming = restored ? imports(restored) : [key];
        const disputed = !s && !input.listingId && incoming.find((k) => seenProjects.get(k)?.ids.size > 1);
        if (disputed)
            throw Error("More than one listed suite uses the project ID " + disputed +
                ". Load the file from the suite it belongs to.");
        const related = !s && !input.listingId && incoming.find((k) => seenProjects.get(k)?.shared);
        if (related)
            throw Error("The suite for " + related + " shares the project ID " + seenProjects.get(related).shared +
                " with another listed suite. Load the file from the suite it belongs to.");
        if (s && fallback.has(input)) {
            if (touched.has(s) && input.rename && input.rename !== s.name)
                throw Error("Another file updates “" + s.name +
                    "”. Import the collection separately to review the proposed rename to “" + input.rename + "”.");
            if (touched.has(s) || sameBlank(current(s), restored)) return false;
        }
        // The same suite in two copies can have been given different drafts.
        if (target === null && current(s)?.events.length && s.key && s.key !== key && (restored || !held.get(s).includes(key)) &&
            !earlierManual(current(s), restored))
            throw Error(
                "“" +
                    s.name +
                    "” uses the project ID " +
                    s.key +
                    " here and " +
                    (key ?? "(none)") +
                    " in the file. The one here was kept. Open the other as a separate project to compare them.",
            );
        // Every draft the file brings along has to be free, not only its first.
        const added = incoming.filter((k) => !held.get(s)?.includes(k));
        for (const x of next.suites) {
            const shared = x !== s && added.find((k) => held.get(x)?.includes(k));
            if (shared) {
                const conflict = taken({ name: x.name, key: shared });
                if (s && !current(s) && !touched.has(s) && col.suites.some((row) => row.id === s.id))
                    conflict.message += " The listed suite “" + s.name + "” is still empty.";
                throw conflict;
            }
        }
        if (s && touched.has(s))
            throw Error(
                touched.get(s).key === key
                    ? "Same suite as " + touched.get(s).file + (key && !input.listingId && !touched.get(s).listingId
                        ? ". Give each suite's draft its own project ID."
                        : kind === "draft" && touched.get(s).kind === "draft"
                        ? ". Import the newer draft on its own."
                        : ". Import the newer backup on its own.")
                    : "“" + s.name + "” holds this draft and " + touched.get(s).sourceFile + ". Import this file again to load it too.",
            );
        return true;
    }
    // Replay a proposed change without installing it. A loose draft paired
    // with a backup is consumed here, even if it needs a separate retry.
    function mergeProject({ input, s, restored, key }, batch) {
        const { file, kind, data, id } = input;
        const { current, projects, target, pending, next, renames, problems } = batch;
        const before = current(s);
        // Never recreate a deleted project under its old ID. A
        // second collection may still reference that missing ID.
        const change = { file, kind, id: before ? s.project : null, action: "new", reopened: 0, absent: 0 };
        let continuesHistory = false;
        let result,
            drafts = [];
        if (restored) {
            result = restored;
            if (before) {
                if (startsWith(before.events, restored.events)) {
                    change.action = "unchanged";
                    result = before;
                }
                else if (startsWith(restored.events, before.events)) {
                    change.action = "updated";
                    continuesHistory = before.events.length > 0;
                }
                else if (!human(restored)) {
                    // The file adds no review work. It can still hold a newer draft.
                    const found = combine(
                        before,
                        restored,
                        "The file has a different draft of “" +
                            s.name +
                            "”, and the order they were loaded in does not show which is current. The one here was kept. To use the other, import its own file.",
                    );
                    change.action = found.both ? "updated" : "unchanged";
                    result = found.both ?? before;
                    drafts = found.drafts;
                } else if (!human(before)) {
                    const found = combine(
                        restored,
                        before,
                        "The backup of “" +
                            s.name +
                            "” was made with a different draft. The one here was kept. To use the backup, remove this suite, import the backup, then import the draft you want.",
                    );
                    result = found.both ?? restored;
                    drafts = found.drafts;
                    change.action = "updated";
                    // The reviewer's work moved onto the draft that was already here.
                    if (result !== restored) change.reopened = lost(restored, result);
                } else
                    throw Error(
                        "Both copies of “" +
                            s.name +
                            "” contain review work. The one here was kept. Open the backup as a separate project to compare them.",
                    );
            }
            if (before && change.action === "updated") {
                // Project downloads can carry a suite label.
                // Keep the underlying manual project name across
                // loose updates so a peer's collection can return.
                const looseManual = !input.listingId && continuesHistory && manualHistory(before);
                const shortened = before.name.length > 160 && restored.name === suiteLabel(before.name);
                if (looseManual || (!key && (shortened || (target !== null && copySources([s], projects, restored).length))))
                    result = { ...result, name: before.name };
                change.reopened ||= lost(before, result);
            }
            if (pending.has(data)) {
                const { entry, file, source, listing } = pending.get(data);
                pending.delete(data);
                try {
                    const draft = entry.draft;
                    if (returns(result, draft)) change.offered = draft;
                    else {
                        const updated = structuredClone(result);
                        if (M.apply(updated, { type: "import", data: draft })) {
                            change.reopened += lost(result, updated);
                            if (before) change.action = "updated";
                            result = updated;
                        }
                        drafts.push(draft);
                    }
                    change.revisionFile = file;
                    change.revisionName = draft.project;
                    const proposed = s?.pendingName;
                    if (source && source.id === next.id && source.edited === next.edited &&
                        proposed?.edited === source.edited && proposed.name === listing.name.trim())
                        renames.set(s, proposed.name);
                } catch (error) {
                    problems.push({ file: entry.looseFile, message: error.message });
                }
            }
            const { reviewed, reviewers } = stats(result);
            change.reviewed = reviewed;
            change.reviewers = reviewers;
        } else {
            // Keep the source on the report after the reviewer
            // chooses a draft previously offered with a backup.
            if (input.revisionFile) {
                change.revisionFile = input.revisionFile;
                change.revisionName = data.project;
            }
            drafts = [data];
            result = before ? structuredClone(before) : M.project(s?.name ?? data.project);
            if (!M.apply(result, { type: "import", data })) change.action = "unchanged";
            else if (id && before && returns(before, data)) {
                // Anybody can open an older collection file again, and an agent can go
                // back on purpose. Keep the draft here and let the reviewer decide. A
                // draft chosen on its own is that decision.
                result = before;
                drafts = [];
                change.action = "unchanged";
                change.offered = data;
            } else if (before) {
                change.action = "updated";
                change.added = result.tests.length - before.tests.length;
                change.reopened = lost(before, result);
            }
        }
        change.absent = absent(result, drafts);
        return { before, change, result, continuesHistory };
    }
    // Compare the proposed history with other boards. Mark the change for
    // confirmation or reject it before the batch records any ownership.
    function checkAttribution({ input, s, restored, key, byFilename, draftSuite }, { before, change, continuesHistory }, batch) {
        const { name, id } = input;
        const { target, next, siblingHistories, expectedSlot, emptyBefore, manualUpdates, listed, projects, relatives } = batch;
        if (draftSuite && change.action !== "unchanged") {
            change.confirmMatch = s.name;
            change.draftSuite = draftSuite;
        }
        // Restore as copy preserves the entire original history.
        // A reused suite ID cannot authorize switching between
        // independent projects, even when the suite labels agree.
        if (target === null && continuesHistory && manualHistory(before) &&
            (before.name !== restored.name || (name && name !== s.name && name !== before.name)) &&
            manualCopy(s, before, { name: name ?? restored.name }, restored)) {
            change.confirmMatch = s.name;
            change.priorProject = before.name;
            if (name && name !== s.name) change.sourceSuite = name;
        }
        // An inline project can be packed under the wrong original
        // ID. Compare histories before breaking ties by name and ID.
        // A batch can assign a temporary ID to a peer's row.
        const listing = input.origin ?? input.listingId;
        const originalListing = !input.foreignCollection && !input.inferred && listing === s?.id;
        if (target === null && continuesHistory && manualHistory(before)) {
            const shared = new Set(), closer = new Set(), labels = sharedLabels();
            const n = before.events.length;
            for (const [label, saved] of siblingHistories(input, s)) {
                if (saved.events.length < n) continue;
                // The incoming history already contains all n events
                // on this board. Compare the sibling once, including
                // any later decisions it shares with the backup.
                const { common, reviewWork } = manualRelation(saved, restored, true);
                if (!common || common < n) continue;
                shared.add(label);
                if (common > n) closer.add(label);
                labels.add(label, reviewWork);
            }
            if (closer.size) {
                const names = [...closer];
                const common = names.every(labels.setupOnly) ? "of its setup" :
                    names.some(labels.setupOnly) ? "of its setup or review history" : "review history";
                throw Error("This backup shares more " + common + " with " +
                    names.map((label) => "“" + label + "”").join(", ") +
                    ". Compare the reviews and load the backup from the intended suite.");
            }
            const direct = originalListing && restored.name === s.name && name === s.name;
            // A separate collection can retain the suite ID while
            // its owner renames the board. The first update records
            // the pairing, even if it only adds a draft. Ask first.
            const origin = manualOrigin(s, input.foreignCollection ?? next.id, input.origin);
            const source = origin?.name ? origin : (input.foreignCollection && input.origin === s.id && s.manualSource);
            const accepted = source && source.collection === (input.foreignCollection ?? next.id) &&
                source.name === name?.trim() && source.destination === s.name &&
                (!source.project || source.project === restored.name);
            // Normalized names can find a match, but only the
            // original listing can rename it without this prompt.
            // A loose project's temporary ID supplies no suite
            // label of its own after accepting its project name.
            const moved = listing && (listing !== s.id || input.foreignCollection) &&
                name && name.trim() !== s.name && !accepted &&
                (input.origin || plain(name) !== plain(s.name));
            if ((shared.size && !direct) || moved) {
                change.confirmMatch = s.name;
                change.sourceSuite = name;
                if (shared.size) change.sharedSuites = [...shared];
                labels.describe(change);
            }
        }
        // A signed continuation can be packed under its draft ID
        // beside an empty listing. Show both labels before using
        // that pairing for the first time.
        if (target === null && input.pair?.manual && input.packedLabel &&
            (change.action === "updated" || (input.rename && input.pair.listing !== s.id)) &&
            input.packedLabel !== s.name && (s.pairedRow?.listing !== input.pair.listing ||
                s.pairedRow?.id !== input.pair.id)) {
            change.confirmMatch = s.name;
            change.sourceSuite = input.packedLabel;
        }
        // Hand-built tests alone do not identify an incoming draft.
        // Only a shared history, a bound ID or an explicit target
        // establishes ownership before checking inferred matches.
        if (target === null && s && !s.key && !continuesHistory && change.action !== "unchanged") {
            const expected = input.matchedName ?? s.name;
            // Only the original collection can identify a missing
            // suite by its listing ID. Other files can reuse both
            // that ID and the name without sharing the same work.
            if (restored && s.needsDraft &&
                (input.nameOwner !== s.id || input.listingId !== s.id || input.inferred))
                change.confirmMatch = expected;
            if (input.copiedFrom) {
                // A separate copy can inherit an unsigned history.
                // Later decisions follow it, even without a draft ID.
                const owner = input.copiedFrom;
                if (owner.id !== s.id && (owner.name !== expected || owner.needsDraft)) {
                    change.confirmMatch = expected;
                    change.sourceSuite = owner.name;
                }
            } else if (!id || input.matchedName || input.inferred) {
                // A separator can mean a list, a rating or a title break.
                const source = input.matchedName && name !== expected ? name : undefined;
                // A packed raw draft normally uses its ID as the
                // label. A distinct label names a source suite.
                const moved = restored ? source || restored.name !== expected :
                    source && (source !== key || input.listingId === id);
                const ambiguous = key && [expected, source, restored?.name].some(
                    (label) => label && label !== key && /[&,;/]/.test(label));
                // A loose dictionary entry can have been placed by
                // filename before unpacking. Its outer manifest name
                // alone does not explain the choice to the reviewer.
                const byEntry = !restored && input.entryFile && input.listingId !== key && plain(name) !== plain(key);
                // Check a backup or standalone file even with one
                // available slot if a filled row looks identical.
                // A listed draft repair carries no saved decisions.
                const namesake = (restored || !id) && expectedSlot(s) && sameNameIds(next.suites, s, expected);
                if (ambiguous || moved || byFilename || byEntry || namesake) {
                    if (source) change.sourceSuite = source;
                    change.confirmMatch = expected;
                }
            }
        }
        if (target === null && s && change.action !== "unchanged") {
            // Check the final match regardless of packaging. A
            // newer backup can inherit an older listing's ID
            // without resolving the empty namesake beside it.
            let inferred = input.inferredName;
            // The first draft can arrive inside this backup. Only
            // an ID already held here establishes the destination.
            // A loose entry may have replaced an embedded ancestor.
            // Compare the final backup against the copy source or,
            // on a fresh import, the listing that supplied its ID.
            const prior = input.priorManualEvents;
            if ((!before?.events.length && !s.key && prior && restored && !startsWith(prior, restored.events)) ||
                (continuesHistory && !s.key && manualHistory(before))) {
                // A separate copy has no local rows. Remember the
                // continuation until all carried rows are present.
                manualUpdates.add(change);
                // This is a warning, not an assignment. An exact
                // match on a populated row must not mask a similar
                // spelling on one of the empty alternatives.
                const alternatives = emptyBefore.filter((row) => row !== s);
                const destination = displayedName(s.name);
                const alternative = (label) => {
                    const matches = similar(alternatives, [suiteLabel(label)]);
                    // The same label can refer to distinct listings,
                    // including a gap being repaired in this batch.
                    if (matches.some((row) => displayedName(row.name) === destination)) change.confirmMatch ??= s.name;
                    return matches.find((row) => displayedName(row.name) !== destination)?.name;
                };
                const projectSuite = alternative(restored.name);
                if (!inferred || inferred === s.name) inferred = projectSuite;
                const draftSuite = key && alternative(key);
                if (draftSuite && draftSuite !== inferred) {
                    change.confirmMatch ??= input.matchedName ?? s.name;
                    change.draftSuite = draftSuite;
                }
            }
            if (inferred && inferred !== s.name) {
                change.confirmMatch ??= input.matchedName ?? s.name;
                change.inferredSuite = inferred;
            }
        }
        if (restored && !before?.events.length) {
            const related = [...copySources(listed, projects, restored), ...(relatives.get(restored) ?? [])];
            // Portable exports do not carry local matches. A
            // separate listing can still share a review
            // after both its project and suite were renamed.
            if (manualHistory(restored)) {
                const incomingWork = hasReviewWork(restored);
                const labels = sharedLabels();
                for (const [label, saved] of siblingHistories(input, s)) {
                    const relation = manualRelation(saved, restored, true);
                    if (!sharesReview(relation, incomingWork)) continue;
                    related.push(label);
                    labels.add(label, relation.reviewWork);
                }
                labels.describe(change);
                // Matching names and reused IDs do not establish
                // ownership of work on an existing empty destination.
                // A new suite brought in by the file has no local match to confirm.
                if (related.length && incomingWork && target === null && expectedSlot(s) &&
                    !s.key && change.action !== "unchanged")
                    change.confirmMatch ??= input.matchedName ?? s.name;
            }
            if (related.length) change.related = [...new Set(related)];
        }
    }
    // Install a checked project into the detached collection and register
    // its claims for later inputs. Renames wait until all files are placed.
    function applyPlacement({ input, s, restored, key }, { result, change }, batch) {
        const { file, kind, data, id, name } = input;
        const { next, held, touched, renames, aliases, changes } = batch;
        const listing = input.origin ?? input.listingId;
        if (!s || s === input.deferred) {
            if (!s) s = suite(name ?? suiteLabel(restored?.name ?? data.project), id);
            else if (next.suites.some((x) => x.id === id)) s = suite(s.name);
            next.suites.push(s);
            if (next.suites.length > maxSuites)
                throw (next.suites.pop(), Error("Split collections larger than 200 suites."));
        }
        if (input.replacement?.name && input.replacement.owner === s.id) {
            if (next.suites.length >= maxSuites) throw Error("Split collections larger than 200 suites.");
            next.suites.push(suite(input.replacement.name));
        }
        s.key = keyOf(result);
        delete s.needsDraft;
        held.set(s, imports(result));
        touched.set(s, { file, kind, key, sourceName: restored?.name ?? key, sourceFile: input.sourceFile ?? file,
            same: same(kind, data), listingId: input.listingId });
        if (input.rename && input.edited === next.edited && (!input.nameOwner || input.nameOwner === s.id))
            renames.set(s, input.rename);
        // Only an accepted update can establish a local pairing.
        if (input.pair && input.nameOwner === s.id) s.pairedRow = input.pair;
        if (change.confirmMatch && input.foreignCollection && listing === s.id &&
            input.name !== s.name && manualHistory(restored))
            s.manualSource = { collection: input.foreignCollection, name: input.name.trim(), destination: s.name };
        // Remember the peer's original listing locally, never the
        // temporary ID allocated to resolve a collision.
        change.name = renames.get(s) ?? s.name;
        if (input.origin && manualHistory(restored)) {
            // For a carried review the user confirmed the original
            // source, not the new ID assigned by the copy.
            const from = input.copiedFrom;
            const confirmed = from && change.confirmMatch && change.sourceSuite === from.name;
            rememberManualListing(next, s, confirmed ?
                { origin: from.id, name: from.name, foreignCollection: from.collection } : input,
                restored.name, result.name, change);
        }
        if (input.foreignCollection && name && name !== change.name) change.sourceSuite ??= name;
        change.sourceName = restored ? restored.name : key;
        change.sourceFile = input.sourceFile ?? file;
        if (input.entryFile) change.sourceFile += " · " + input.entryFile;
        change.suite = next.suites.indexOf(s);
        if (change.action !== "unchanged") change.project = result;
        if (input.alias) aliases.add(input.alias);
        changes.push(change);
    }
    function plan(col, projects, chosen, target = null) {
        let next = structuredClone(col);
        // Old collections can have several owners of a draft. The first
        // one in the list is not necessarily the one a backup belongs to.
        const ambiguous = new Map();
        for (const { key } of conflicts(col, projects))
            ambiguous.set(key, "More than one suite uses the project ID " + key +
                ". Load the file from the suite it belongs to.");
        const inputs = [],
            changes = [],
            problems = [],
            touched = new Map(),
            renames = new Map(),
            brought = new Set(),
            relatives = new Map();
        for (const input of chosen)
            for (const problem of input.data?.[copyProblems] ?? [])
                problems.push({ ...problem, file: problem.file || input.file });
        const submitted = chosen;
        const { checked, expected, loads, replayed, pending, attempt } = prepareEntries(col, projects, chosen, problems);
        for (const input of chosen)
            if (input.kind === "collection" && loads(input) && Array.isArray(input.data.unreadEntries))
                for (const file of input.data.unreadEntries)
                    problems.push({ file, message: "Cannot read this entry as a draft or backup. Check its format and import the corrected file." });
        const superseded = new Map(), conflictingLabels = new Map();
        chosen = manualCopies(checked, { loads, problems, replayed, col, projects, relatives, expected, superseded, conflictingLabels, target });
        // Discarding a superseded download can leave the stored owner's
        // listing empty. Resolve the remaining histories against it now.
        if (col.suites.length) chosen = chosen.map((input) => input.kind === "collection" && loads(input)
            ? listedManual(input, col, projects, attempt, problems, false) : input);
        // All collection files compete against the same original list. Adding a suite
        // while unpacking one file cannot change who fits an earlier expectation.
        const collections = chosen.filter((x) => x.kind === "collection");
        const reserved = collections.length && claims(col.suites, projects, chosen, brought, loads, replayed, expected);
        // Read lists of expected names before their drafts. When several collections
        // add names at once, use their saved identities to settle the order, independent
        // of the order in which a browser returned the files. Keep loose files in place.
        const manifest = (x) => {
            if (!loads(x)) return "";
            const names = packed(x).map((s) => [sourceId(s), s.name, packedKey(s)]);
            return JSON.stringify([x.data.id, x.data.edited, names, x.file]);
        };
        const order = collections
            .map((x) => ({ x, key: manifest(x), filled: packed(x).filter((s) => s?.draft || s?.project).length }))
            .sort((a, b) => a.filled - b.filled || (a.key < b.key ? -1 : a.key > b.key ? 1 : 0));
        // A readable file can still be refused. Earlier occurrences only
        // delay creating a duplicate row. They never choose its owner.
        const seenProjects = new Map();
        const bareSlots = new Set();
        function remember(input) {
            for (const key of readableKeys(input, loads, replayed)) {
                if (!seenProjects.has(key)) seenProjects.set(key, { ids: new Set() });
                const claim = seenProjects.get(key);
                if (input.id && !input.deferred) claim.ids.add(input.id);
                // A file matching the unique first draft of a disputed
                // history must not preempt that listing via a third row.
                if (input.shared) claim.shared = input.shared;
            }
        }
        let index = 0;
        for (const picked of chosen) {
            const input = picked.kind === "collection" ? order[index++].x : picked;
            if (input.kind !== "collection") {
                inputs.push(input);
                remember(input);
            }
            else if (target !== null)
                throw Error("This file holds a whole collection. Use Import on the collection page instead.");
            else
                try {
                    // A file that turns out to be invalid must leave no trace.
                    const candidate = structuredClone(next);
                    const { queued, bare } = unpack(candidate, input.data, projects, reserved, ambiguous, replayed, loads, seenProjects);
                    for (const id of bare) bareSlots.add(id);
                    for (const x of queued) {
                        x.sourceFile ??= input.file;
                        if (!x.id || !x.data || !loads(x)) continue;
                        if (!x.deferred && !next.suites.some((s) => s.id === x.id)) brought.add(x.id);
                        if (x.origin && !x.inferred && !x.pair && !x.deferred && !pending.has(x.data) &&
                            replayed(x.data)?.events.length === 0) reserved.incomingBlanks.add(x.id);
                        if (x.listingId) remember(x);
                    }
                    inputs.push(...queued);
                    next = candidate;
                } catch (err) {
                    if (chosen.length === 1) throw err;
                    problems.push({ file: input.file, message: err.message });
                }
        }
        const current = (s) => (s?.project ? projects.get(s.project) : undefined);
        // Compare the complete batch before applying any row. A listed
        // board may bring a newer history than the one saved here.
        const histories = inputs.filter((x) => x.kind === "backup" && loads(x));
        const { active, fallback, changing, placeholders, blankIds } = blankBackups(inputs, histories, next.suites, current, replayed, loads, pending, brought);
        const aliases = new Set();
        const held = new Map(next.suites.map((s) => [s, current(s) ? imports(current(s)) : []]));
        // What becomes a suite below never changes what another file fits.
        const listed = next.suites.filter((s) => !brought.has(s.id));
        const placementNames = blankIds?.size ? next.suites.filter((s) => !brought.has(s.id) || blankIds.has(s.id)) : listed;
        // A draft in this batch may assign a key before the backup is
        // considered. Ask about the same original slots in either order.
        const emptyBefore = placementNames.filter((s) => emptySlot(s, projects));
        const manualUpdates = new Set();
        // A standalone backup beside a partial manifest has the same
        // evidence as a separately stored entry. Check each packed
        // continuation once, even in a folder with many backups.
        const byId = new Map(listed.map((s) => [s.id, s]));
        const accounted = new Set();
        for (const row of histories) {
            const owner = row.origin && byId.get(row.id);
            if (owner && accountsFor(owner, current(owner), row.name, replayed(row.data))) accounted.add(owner);
        }
        const expectedSlot = (s) => listed.includes(s) || placeholders.has(s?.id) || bareSlots.has(s?.id);
        const changingNames = [...changing].map((name) => ({ name }));
        const omitted = omittedHistories(submitted, histories, col, listed, loads, replayed, superseded, conflictingLabels);
        function* siblingHistories(input, destination) {
            for (const row of col.suites) {
                const saved = current(row);
                if (saved && row.id !== destination?.id) yield [row.name, saved];
            }
            // A fresh restore has no local assignments to confirm. Existing
            // listings, even empty ones, can conflict with incoming siblings.
            if (!expectedSlot(destination)) return;
            for (const row of omitted) {
                if (row.id === destination.id) continue;
                const label = row.name === destination.name ? row.filed : row.name;
                if (!label || label === destination.name) continue;
                // A duplicate or earlier download of this very update is
                // not a sibling, even after a rename. Keep it as evidence
                // against other boards, including when the update is refused.
                if (row.latest === replayed(input.data)) continue;
                yield [label, row.project];
            }
            const source = input.name ?? suiteLabel(input.data.name);
            const namesAnother = source !== destination.name && listed.some((s) => s.name === source);
            for (const row of histories) {
                if (row === input) continue;
                if (row.id === destination.id && !namesAnother &&
                    (!row.foreignCollection || row.name === destination.name)) continue;
                const other = replayed(row.data);
                yield [row.name ?? suiteLabel(other.name), other];
            }
        }
        const contenders = fallback.size ? inputs.filter((x) => !fallback.has(x) || !x.listingId) : active;
        const listings = filenameListings(col, next, inputs);
        const { leaves, filenames } = claims(next.suites, projects, contenders, brought, loads, replayed, listings);
        const batch = {
            // Incoming listings can expose a misnamed download even when
            // their own packed drafts reserve them against loose placement.
            filenames,
            col, next, projects, target, current, attempt, listed, held, touched, fallback, brought,
            ambiguous, accounted, changing, changingNames, leaves, seenProjects, pending, renames,
            problems, siblingHistories, expectedSlot, emptyBefore, manualUpdates, relatives, aliases, changes,
        };
        for (const input of fallback.size ? active.concat([...fallback]) : active) {
            const { file, id } = input;
            try {
                const proposal = resolvePlacement(input, batch);
                if (!proposal || !checkPlacement(proposal, batch)) continue;
                const merged = mergeProject(proposal, batch);
                checkAttribution(proposal, merged, batch);
                applyPlacement(proposal, merged, batch);
            } catch (err) {
                // A readable packed entry can still lose a project ID to
                // another listing during placement. Preserve the gap on
                // export just as for a rejection during parsing or replay.
                const slot = id && next.suites.find((x) => x.id === id);
                if (slot && input.listingId && !input.deferred && !current(slot) && !touched.has(slot))
                    slot.needsDraft = true;
                const proposed = input.rename ?? input.onRefusal;
                if (slot && proposed && input.edited === next.edited && slot.name !== proposed)
                    slot.pendingName = { name: proposed, edited: input.edited };
                problems.push({ file, message: err.message });
            }
        }
        for (const { entry } of pending.values())
            problems.push({ file: entry.looseFile,
                message: "The matching backup could not be loaded. Import this draft separately after checking the review." });
        // Finish matching against the original names before applying accepted edits.
        for (const [s, name] of renames) {
            renameSuite(s, name, current(s));
            delete s.pendingName;
        }
        // Retire an empty alias only after its continuation succeeded.
        // Another file in this batch may have filled it independently.
        if (aliases.size) {
            const previous = next.suites;
            next.suites = previous.filter((s) => !aliases.has(s.id) || s.project || touched.has(s));
            for (const change of changes) change.suite = next.suites.indexOf(previous[change.suite]);
        }
        // All files have competed for the listing. A draft supplied in
        // this batch clears the blank without a spurious error.
        for (const s of next.suites) {
            if (s.unreadBlank && s.needsDraft) problems.push({ file: s.name, message: unreadMessage([s.unreadBlank]) });
            delete s.unreadBlank;
        }
        // Check the original binding and the final rows after alias removal.
        // An incoming first draft or retained project name can identify a
        // history without telling the reviewer which namesake will change.
        for (const c of changes) {
            const row = next.suites[c.suite];
            const prior = target === null && c.kind === "backup" && c.action === "updated" &&
                col.suites.find((s) => s.id === row.id);
            const manual = prior && !prior.key && manualHistory(projects.get(prior.project));
            if (!manual && !manualUpdates.has(c) && !c.confirmMatch) continue;
            const ids = sameNameIds(next.suites, row, c.confirmMatch) ??
                sameNameIds(col.suites, prior || row, c.confirmMatch);
            if (ids) {
                c.confirmMatch ??= row.name;
                c.sameNameIds = ids;
            }
        }
        const withoutRows = next.suites.flatMap((s, i) => !touched.has(s) && !current(s) ? [i] : []);
        return { next, changes, problems, withoutRows, without: withoutRows.map((i) => next.suites[i].name) };
    }
    function record(col, projects) {
        return {
            format,
            level: M.level,
            id: col.id,
            edited: col.edited,
            ...details(col.name, col.auditor, col.summary),
            suites: col.suites.map((s) => {
                const p = s.project && projects.get(s.project);
                return { id: s.id, name: s.name, ...(p ? { project: M.record(p) } : s.needsDraft ? { needsDraft: true } : {}) };
            }),
        };
    }
    // The size of the collection file, without building it. A file over the limit
    // could not be opened again, so it must never be the only copy.
    // Measuring a project means serializing it, so remember that while nothing is added.
    const measured = new WeakMap();
    function projectSize(p) {
        const known = measured.get(p);
        if (known?.events === p.events.length && known.name === p.name) return known.bytes;
        const bytes = M.size(M.record(p));
        measured.set(p, { events: p.events.length, name: p.name, bytes });
        return bytes;
    }
    function size(col, projects) {
        return col.suites.reduce((sum, s) => {
            const p = s.project && projects.get(s.project);
            return p ? sum + ',"project":'.length + projectSize(p) : sum;
        }, M.size(record(col, new Map())));
    }
    // Each project owns all its past draft IDs, once per ID.
    function* conflicts(col, projects) {
        const owners = new Map();
        for (const suite of col.suites) {
            const project = projects.get(suite.project);
            if (!project) continue;
            for (const key of new Set(imports(project))) {
                const owner = owners.get(key);
                if (owner) yield { key, owner, suite };
                owners.set(key, suite);
            }
        }
    }
    // Earlier versions could save two owners of an ID. Allow further
    // decisions on those projects, but never let a save add another owner.
    function conflict(col, projects, previous = new Map()) {
        const prior = new Map();
        const owned = (s, key) => {
            if (!prior.has(s)) {
                const p = previous.get(s.project);
                prior.set(s, new Set(p ? imports(p) : []));
            }
            return prior.get(s).has(key);
        };
        for (const { key, owner, suite } of conflicts(col, projects))
            if (!(owned(owner, key) && owned(suite, key)))
                return "In “" + col.name + "”, “" + owner.name + "” already uses the project ID " +
                    key + " also used by “" + suite.name + "”.";
    }
    function fits(col, projects, outcome, limit = maxBytes, previous) {
        const clash = conflict(col, projects, previous);
        if (clash) throw Error(clash + " " + outcome);
        opens(size(col, projects), outcome, limit);
    }
    // Refuse a file of this size, which the app could not open again.
    function opens(bytes, outcome, limit = maxBytes) {
        tooLarge(bytes, limit, outcome + " Split it into two collections. To back up one suite, open it and use Export.");
    }
    function tooLarge(bytes, limit, outcome) {
        if (bytes > limit)
            throw Error(
                "This collection would be a " +
                    Math.ceil(bytes / 1048576) +
                    " MiB file, and only files up to " +
                    Math.floor(limit / 1048576) +
                    " MiB can be opened again. " +
                    outcome,
            );
    }
    // Check a collection file and return the empty collection it describes.
    function read(data) {
        if (data?.format !== format) throw Error("Invalid collection file.");
        M.readable(data);
        if (!Array.isArray(data.suites)) throw Error("Invalid collection file.");
        // A loose entry gets a provisional row until validation and
        // saved ownership resolve it. Allow one additional collection's
        // worth of candidates. Unpack and plan enforce the final limit.
        if (data.suites.length > maxSuites && (data.suites.length > 2 * maxSuites ||
            data.suites.filter((s) => !s?.loose).length > maxSuites))
            throw Error("Split collections larger than 200 suites.");
        if (typeof data.edited !== "string" || Number.isNaN(Date.parse(data.edited)))
            throw Error("Invalid edit time in the collection file.");
        const ids = new Set();
        for (const s of data.suites) {
            token(s?.id, "suite ID");
            if (typeof s.name !== "string") throw Error("Invalid suite name in the collection file. Enter a name as text.");
            line(s.name, "a suite name");
            if (ids.has(s.id)) throw Error("The collection file repeats the suite ID " + s.id + ".");
            if (s.project && s.draft) throw Error("“" + s.name + "” has both a draft and a project.");
            ids.add(s.id);
        }
        return create(
            data.name,
            data.auditor,
            data.summary,
            token(data.id, "collection ID"),
            new Date(data.edited).toISOString(),
        );
    }
    // Merge names, auditor and conclusions, then queue each suite as its own file.
    // The most recently edited description wins. Review work never merges here.
    function unpack(next, data, projects, { leaves, readableIds }, ambiguous, replayed, loads, seenProjects) {
        const source = read(data);
        // Earlier files in this batch may have introduced more IDs.
        data = separateListings(data, next, projects, loads, replayed);
        const newer = source.id === next.id && Date.parse(source.edited) > Date.parse(next.edited);
        if (newer) {
            const { name, auditor, summary, edited } = source;
            Object.assign(next, { name, auditor, summary, edited });
        }
        const bare = [];
        const queued = (data.clashes ?? []).map((clash) => ({ file: clash.file, clash })),
            used = new Set(),
            byId = new Map(data.suites.map((s) => [s.id, s])),
            names = new Set(data.suites.map((s) => displayedName(s.name)));
        // An independent manifest may put the local label on a bare
        // listing and its project on another row. Reserve a unique match
        // even if the project is damaged, so its label waits for acceptance.
        const localIds = new Set(next.suites.map((s) => s.id));
        // Even a loose file or a row listed under another local suite
        // can conflict with the review through a secondary draft ID.
        const supplied = new Set(), firstListing = new Map(), sharedListings = new Map();
        for (const row of data.suites) {
            for (const key of packedKeys(row)) if (key) supplied.add(key);
            // Even damaged work protects a name, but only readable
            // histories can compete for a draft. Count each ID once.
            if (row.loose) continue;
            const input = row.project ? { kind: "backup", data: row.project } : { kind: "draft", data: row.draft };
            for (const key of new Set(readableKeys(input, loads, replayed))) {
                const other = firstListing.get(key);
                if (other) {
                    sharedListings.set(other, key);
                    sharedListings.set(row, key);
                } else firstListing.set(key, row);
            }
        }
        const paired = new Map(), uncertain = new Set();
        // A local rename does not undo an earlier assignment. Recognize
        // both rows of that same file before considering name matches.
        const remembered = new Map();
        if (source.id === next.id) for (const owner of next.suites) {
            const pair = owner.pairedRow;
            if (!pair?.key || ambiguous.has(pair.key) || !projects.has(owner.project)) continue;
            const slot = byId.get(pair.listing);
            // A peer can move a loose record onto a separate packed row.
            // Its project must still identify one unclaimed entry.
            const entries = pair.loose ? data.suites.filter((s) => packedKey(s) === pair.key) : [byId.get(pair.id)];
            if (entries.length !== 1) continue;
            const [row] = entries;
            // A manual backup still has to prove continuity. Once the
            // first draft is accepted its revisions can use the draft ID.
            if (pair.manual && !row?.draft) continue;
            if (!slot || slot.project || slot.draft || slot.loose || slot.unread ||
                !row || row.loose || looseEntry(row) || localIds.has(row.id) || packedKey(row) !== pair.key ||
                !imports(projects.get(owner.project)).includes(pair.key)) continue;
            if (slot.id !== owner.id && (localIds.has(slot.id) || byId.has(owner.id))) continue;
            remembered.set(slot, remembered.has(slot) ? null : owner);
        }
        for (const [slot, owner] of remembered) if (owner) {
            paired.set(slot, owner);
            used.add(owner);
        }
        // Do not let row order break a tie that prevented a unique
        // mapping. A failed loose entry can leave only these labels.
        const remaining = next.suites.filter((s) => !used.has(s));
        const unpaired = data.suites.filter((s) => !paired.has(s));
        const listings = mapListings({ suites: unpaired }, { suites: remaining }, projects, (owner, rows) => {
            const bare = rows.filter((row) => !row.project && !row.draft);
            if (!bare.length) return;
            for (const row of bare) uncertain.add(row);
            queued.push({ file: owner.name, problem: "More than one suite in the file fits “" + owner.name +
                "”: " + rows.map((row) => row.name).join(", ") + ". Give the intended suite its stored ID." });
        });
        const canOwn = manualOwnership(data, next, projects, replayed);
        for (const [i, mapped] of listings.entries()) {
            const owner = remaining[i];
            if (owner.id === mapped.id || !manualHistory(projects.get(owner.project))) continue;
            const slot = byId.get(mapped.id);
            if (slot.project || slot.draft) continue;
            if (!data.suites.some((s) => manualHistory(replayed(s.project)) && !canOwn(s, owner))) continue;
            paired.set(slot, owner);
            used.add(owner);
        }
        if (supplied.size) {
            for (const [i, mapped] of listings.entries()) {
                const owner = remaining[i];
                // Even a duplicated draft ID must hold back a proposed name.
                // Only the empty listing is paired here. The packed entry
                // still needs an unambiguous destination of its own.
                if (owner.id === mapped.id || !imports(projects.get(owner.project)).some((key) => supplied.has(key))) continue;
                const slot = byId.get(mapped.id);
                if (slot.project || slot.draft) continue;
                paired.set(slot, owner);
                used.add(owner);
            }
        }
        // A previous entry using a stored project must not hide it from
        // later identity checks. The plan reports repeated assignments.
        const stored = next.suites.filter((x) => !byId.has(x.id) && !used.has(x));
        // A packed entry on another row may be redirected to the listed
        // owner of any of its drafts. Hold that owner's name until the
        // entry succeeds, independent of which row comes first.
        const proposedNames = new Map();
        const labelsByOwner = new Map([...paired].map(([slot, owner]) => [owner, slot]));
        for (const row of data.suites) {
            if (row.project || row.draft || row.loose || row.unread) continue;
            const owner = paired.get(row) ?? next.suites.find((x) => x.id === row.id);
            if (!owner || !projects.has(owner.project) || owner.name === row.name.trim()) continue;
            if (!imports(projects.get(owner.project)).some((key) => supplied.has(key))) continue;
            if (newer) owner.pendingName = { name: row.name.trim(), edited: source.edited };
            if (source.id === next.id && source.edited === next.edited &&
                owner.pendingName?.edited === source.edited && owner.pendingName.name === row.name.trim())
                proposedNames.set(owner.id, owner.pendingName.name);
        }
        // A packed project can already belong to a different listing in
        // this file. Reserve its owner before an earlier row takes that ID.
        // A refused entry cannot displace the owner's own listing.
        const displaced = new Map();
        const holders = new Map();
        for (const suite of next.suites) {
            const project = projects.get(suite.project);
            if (!project) continue;
            for (const key of imports(project)) if (!holders.has(key)) holders.set(key, suite);
        }
        const holderOf = (key) => key && holders.get(key);
        let returning;
        for (const row of data.suites) {
            const key = packedKey(row);
            if (!key || ambiguous.has(key) || localIds.has(row.id)) continue;
            const holder = holderOf(key);
            if (!holder || !byId.has(holder.id) || proposedNames.has(holder.id)) continue;
            const listing = byId.get(holder.id);
            if (listing.unread || packedKeys(listing).includes(key)) continue;
            if (paired.get(listing) === holder) continue;
            const readable = row.project ? replayed(row.project) : loads({ kind: "draft", data: row.draft });
            if (!readable) continue;
            used.add(holder);
            if (!listing.project && !listing.draft) displaced.set(holder.id, { owner: holder.id });
        }
        for (const s of data.suites) {
            if (uncertain.has(s)) {
                if (s.unread?.length) queued.push({ file: s.name, unread: s.unread, several: s.several });
                continue;
            }
            // Each suite in the file is a separate one, however similar the names are.
            const free = next.suites.filter(
                (x) => !used.has(x) && (x.id === s.id || !byId.has(x.id)),
            );
            const packed = s.project ?? s.draft;
            const key = packedKey(s);
            const readable = packed && loads({ kind: s.project ? "backup" : "draft", data: packed });
            // An unreadable payload need not reserve a second empty
            // listing when its name already identifies a stored suite.
            const open = (x) => emptySlot(x, projects) || (!key && !x.key) ||
                (!readable && !(s.exactPlacement && x.name !== s.name && supplied.has(x.key)));
            let known = paired.get(s) ?? free.find((x) => x.id === s.id);
            // A loose entry in a collection may have been assigned its
            // draft ID as its suite ID. That supplies no extra identity.
            if (ambiguous.has(key) && (!known || s.id === key)) {
                queued.push({ file: s.name, problem: ambiguous.get(key) });
                continue;
            }
            // An unreadable row next to a valid claim is a separate
            // missing listing. Its broken ID cannot identify the owner.
            const damaged = !readable && packedKeys(s).some((k) => readableIds.has(k));
            // Report a damaged copy under an existing exact label even
            // when its readable sibling has already used that suite.
            // The broken copy must not reserve the suite if it comes first.
            if (damaged && !known) {
                const matches = stored.filter((x) => x.project && sameLabel(x.name, s.name));
                if (matches.length === 1) {
                    queued.push({ file: s.name, name: s.name, kind: s.project ? "backup" : "draft", data: packed });
                    continue;
                }
            }
            if (!damaged) known ??= free.find((x) => key && x.key === key);
            // A previous manifest can leave an empty row under this ID.
            // It cannot take a continuation from an unlisted manual review.
            let alias;
            if (!known?.project && s.project) {
                try {
                    const backup = replayed(s.project);
                    // Unlisted backups can share history with a listed
                    // suite. A competing history must still be reported.
                    const candidates = s.loose ? next.suites : stored.filter((x) => canOwn(s, x));
                    if (!known && !backup && candidates.some((x) => {
                        const p = projects.get(x.project);
                        return manualHistory(p) && manualHint(x, p, s.project);
                    })) {
                        queued.push({ file: s.name, name: s.name, kind: "backup", data: packed });
                        continue;
                    }
                    if (backup && (!known || manualHistory(backup))) {
                        // Only common history can outweigh an explicit ID.
                        // Names can repeat across unrelated manual projects.
                        const related = known ? candidates.filter((x) => {
                            const p = projects.get(x.project);
                            return manualHistory(p) && sameEvent(p.events[0], backup.events[0]);
                        }) : candidates;
                        const holder = backupHolder(related, projects, backup, key, s.name);
                        if (!known) known = holder;
                        else if (holder && continuesManual(holder, projects.get(holder.project), s, backup)) {
                            alias = known.id;
                            known = holder;
                        }
                    }
                } catch (err) {
                    queued.push({ file: s.name, problem: err.message });
                    continue;
                }
            }
            // A suite can hold several drafts, and this can be a later one of them.
            const independent = !damaged && !sharedListings.has(s);
            const holder = !known && independent && holderOf(key);
            // A secondary ID can prevent loading a backup, but cannot
            // choose its destination. Let plan report the conflict or
            // replay error without reserving a new suite under this ID.
            if (!known && !holder && independent && s.project && packedKeys(s).slice(1).some(holderOf)) {
                queued.push({ file: s.name, name: s.name, kind: "backup", data: packed });
                continue;
            }
            if (holder) {
                // Nothing of the file is a suite of its own here. Loading it below reports a
                // second draft for the same suite, or a backup that cannot join it.
                const rename = proposedNames.get(holder.id);
                const slot = labelsByOwner.get(holder) ?? (rename && byId.get(holder.id));
                const pair = slot && source.id === next.id && !s.loose && !looseEntry(s)
                    ? { id: s.id, key, listing: slot.id } : undefined;
                if (!byId.has(holder.id)) used.add(holder);
                queued.push({
                    file: s.name,
                    kind: s.project ? "backup" : "draft",
                    data: packed,
                    ...(s.project ? {} : { id: holder.id }),
                    replacement: displaced.get(holder.id),
                    pair,
                    nameOwner: holder.id,
                    ...(rename && { rename, edited: source.edited }),
                    name: s.name,
                });
                continue;
            }
            if (!known) {
                // A similar name that the file lists as a suite of its own is not this one.
                let near = closest(
                    next.suites,
                    free.filter((x) => !(x.needsDraft && s.loose && s.project) && open(x) &&
                        (!s.project || !manualHistory(replayed(s.project)) || canOwn(s, x)) &&
                        (hasName([s.name], x.name) || !names.has(displayedName(x.name))) && !leaves(x, s)),
                    [s.name],
                );
                // A bare listing can return before its correction. A
                // separate loose history already accounts for its owner.
                if (near.length > 1 && !packed && !s.loose && localGap(s, next.suites)) {
                    returning ??= new Set(data.suites.flatMap((entry) => {
                        if (!entry.loose) return [];
                        const owners = returningOwners(entry, next, projects, replayed);
                        return owners.length === 1 ? owners : [];
                    }));
                    near = near.filter((x) => !returning.has(x));
                }
                if (near.length > 1) {
                    // Never guess which one the file means. The others still load.
                    queued.push({ file: s.name, near });
                    continue;
                }
                known = near[0];
            }
            // Only defer a new, independent listing. Keep its metadata
            // intact until plan can check which earlier files succeeded.
            // As in files.arrange, a loose entry can match by its own
            // name. A filename alone cannot erase an expected suite.
            const deferred = !known && key && readable && independent &&
                packedKeys(s).some((k) => seenProjects.has(k)) &&
                (!provisional(s) || contentMatches([s], s.project ? [key, s.project.name] : [key]).length > 0);
            // A packed draft or backup can still be rejected. Its proposed
            // name must not relabel the review that remains here.
            const proposed = line(s.name, "a suite name");
            // A duplicate file can be refused after its collection notes were
            // accepted. Let that same edit retry its name with a valid draft.
            const retry = source.id === next.id && source.edited === next.edited &&
                known?.pendingName?.edited === source.edited && known.pendingName.name === proposed;
            // A loose file placed by its internal name may refer to a
            // review that has since been renamed. Independent listing IDs
            // do not turn this inferred label into a requested rename.
            // An exact retry already has an explicit pending name.
            // A collector can list a loose draft or backup directly under
            // its project ID. It needs no filename resolution, but still
            // establishes a pairing on acceptance by its unique owner.
            const resolved = s[resolvedLoose] || (!s.loose && looseEntry(s) && s.id === key &&
                known?.key === key && !localIds.has(s.id));
            const accepted = source.id === next.id && resolved && known?.pairedRow &&
                known.pairedRow.listing === s.id && (known.pairedRow.key === key ||
                    (!known.pairedRow.key && continuesManual(known, projects.get(known.project), s, replayed(s.project))));
            const explicit = !s.loose && (!looseEntry(s) || known?.id === s.id || retry || accepted);
            // A loose backup can fail during history comparison whether
            // placed by name or redirected. Preserve the unique listing
            // for retry without applying an inferred label on success.
            const onRefusal = newer && known && looseEntry(s) && listings[remaining.indexOf(known)]?.id === s.id
                ? proposed : undefined;
            const rename = known && explicit && (newer || (retry && packed)) &&
                !s.unread && !proposedNames.has(known.id) ? proposed : undefined;
            if (known && newer && s.unread && known.name !== proposed)
                known.pendingName = { name: proposed, edited: source.edited };
            if (rename && !packed) {
                renameSuite(known, rename, projects.get(known.project));
                delete known.pendingName;
            }
            // Record every assignment across listing IDs before
            // allocating new rows. The full name of a manual project
            // can select a destination even before the label lookup.
            // Different collections can reuse a suite ID, especially
            // ordinal IDs. A foreign label change is not a local rename.
            const matchedName = known && (known.id !== s.id || (source.id !== next.id && known.name !== proposed))
                ? known.name : undefined;
            // List every suite now. This keeps the file's order, and a suite whose
            // contents cannot be loaded stays visible as missing.
            if (!known) {
                // Keep an empty listing only if its owner's redirected
                // entry succeeds. The entry may be queued in either order.
                if (!packed && displaced.has(s.id)) {
                    displaced.get(s.id).name = proposed;
                    continue;
                }
                // The stored suite with this ID can hold the draft of another suite in the file.
                const taken = next.suites.some((x) => x.id === s.id);
                known = taken ? suite(s.name) : suite(s.name, s.id);
                if (!deferred) next.suites.push(known);
            }
            used.add(known);
            // A recognizable record can fail only at validation or
            // replay. Protect its empty listing just like a parse error.
            // An empty unread list means the refusal was already
            // reported. It still protects the row from a namesake.
            if (!known.project && !readable && (packed || s.needsDraft || s.unreadReference || s.unread)) {
                known.needsDraft = true;
                if (s.unreadBlank) known.unreadBlank = s.unreadBlank;
            }
            const reference = s.referenced && (s.looseFile || s.entryKey);
            // A stored draft identifies only backups carrying that ID.
            // A loose replacement may introduce a different first draft
            // or continue the embedded manual history without one.
            const owner = s[copiedOwner] ?? s[inlineOwner] ?? s[carriedProject] ?? s[relatedOwner];
            const acceptedId = key && owner?.draftIds?.includes(key);
            if (packed)
                queued.push({
                    file: s.name,
                    kind: s.project ? "backup" : "draft",
                    data: packed,
                    id: known.id,
                    deferred: deferred ? known : undefined,
                    shared: sharedListings.get(s),
                    listingId: s.id,
                    origin: s.project && listedHistory(s) ? sourceId(s) : undefined,
                    foreignCollection: source.id !== next.id ? source.id : undefined,
                    packedLabel: s[packedLabel],
                    matchedName,
                    inferred: (s.looseFile !== undefined || !!s[resolvedLoose]) && (!s.referenced || !!s.project),
                    entryFile: s.looseFile ?? s[copiedFile],
                    copiedFrom: s[carriedProject] ?? s[copiedOwner],
                    priorManualEvents: acceptedId ? undefined : owner?.manualEvents ?? s[historySource]?.manualEvents,
                    alias,
                    name: s.name,
                    sourceFile: s[historySource]?.file,
                    inferredName: s[historySource]?.inferredName,
                    ...(source.id === next.id && {
                        nameOwner: known.id,
                        pair: s[matchedListing] ?? (resolved && { listing: s.id, key, loose: true,
                            ...(reference && reference.length <= 256 && { reference }) }),
                    }),
                    ...((rename || onRefusal) && { rename, onRefusal, edited: source.edited }),
                });
            // A peer can deliver the payload first, or a loose entry
            // inside this file can fill the listing by name. Either
            // way the expected slot still needs a shared-history check.
            if (!s.unread && !s.needsDraft && !s.loose && (!packed || (s.project && !listedHistory(s))))
                bare.push(known.id);
            if (s.unread?.length) queued.push({ file: s.name, unread: s.unread, several: s.several });
        }
        if (next.suites.length > maxSuites) throw Error("Split collections larger than 200 suites.");
        return { queued, bare };
    }
    const availableRow = (s) => !s.loose && (looseEntry(s) || (!s.project && !s.draft));
    // Reuse an accepted listing only when the same collection brings
    // back its project. Normal ownership and history checks still decide
    // whether to accept the entry. Explicit local IDs always win.
    function linkedListings(data, col, projects, replayed) {
        const mapped = mapListings(data, col, projects);
        if (data.id !== col.id) return mapped;
        const rows = new Map(data.suites.map((s) => [s.id, s]));
        const local = new Set(col.suites.map((s) => s.id));
        return mapped.map((row, i) => {
            const stored = col.suites[i], pair = stored.pairedRow;
            if (!pair || (rows.has(stored.id) && !rows.get(stored.id).loose)) return row;
            const slot = rows.get(pair.listing), p = projects.get(stored.project);
            if (!p || !slot || slot.loose || slot.unread || mapped.some((x) => x !== row && x.id === slot.id)) return row;
            const entries = pairEntries(pair, slot, rows, local);
            const matches = entries.filter((entry) => {
                if (!entry.loose && local.has(entry.id)) return false;
                if (pair.key && (!pair.manual || entry.draft)) return packedKey(entry) === pair.key && imports(p).includes(pair.key);
                return continuesManual(stored, p, entry, replayed(entry.project));
            });
            return matches.length === 1 ? { ...stored, id: slot.id } : row;
        });
    }
    function localGap(row, stored) {
        const same = stored.find((s) => s.id === row.id);
        if (same) return same.name === row.name && !same.project && !same.key;
        return stored.filter((s) => s.name === row.name && !s.project && !s.key).length === 1;
    }
    function mapListings(data, col, projects, onTie) {
        // Independently written files can use new suite IDs. Establish
        // one mapping before assigning loose entries or copying reviews.
        // Both directions must have a unique best match. An explicit ID
        // always takes precedence over a name or a generated loose row.
        const rows = data.suites.filter((s) => !s.loose);
        const listed = new Set(rows.flatMap((s) => s[fallbackId] ? [s.id, s[fallbackId]] : [s.id]));
        const stored = new Set(col.suites.map((s) => s.id));
        const spare = col.suites.filter((s) => projects.has(s.project) && !listed.has(s.id));
        const added = rows.filter((s) => !s[fallbackId] && !stored.has(s.id) && availableRow(s));
        const looseNames = new Set(data.suites.filter((s) => s.loose || looseEntry(s)).map((s) => plain(s.name)));
        const looseKeys = new Set(data.suites.filter((s) => s.loose).map(packedKey).filter(Boolean));
        const only = (found) => (found.length === 1 ? found[0] : undefined);
        return col.suites.map((s) => {
            if (!spare.includes(s)) return s;
            const choices = closest(rows, added, [s.name]);
            if (choices.length > 1) onTie?.(s, choices);
            const row = only(choices);
            // A returning loose project has its own entry. A names-only
            // list can still recover a uniquely matching saved project.
            const gap = row && localGap(row, col.suites);
            if (gap && looseNames.has(plain(row.name))) return s;
            if ((row?.exactPlacement || gap) && imports(projects.get(s.project)).some((key) =>
                looseKeys.has(key) && !packedKeys(row).includes(key))) return s;
            return row && only(closest(col.suites, spare, [row.name])) === s ? { ...s, id: row.id } : s;
        });
    }
    // A separate copy of a file that omits some drafts takes them from the collection
    // already stored here, with the review work done on them.
    function fill(data, col, projects) {
        data = separateManualIds(data, col, projects);
        const mapped = mapListings(data, col, projects).map((row, i) => {
            const { id, name } = col.suites[i];
            const project = projects.get(row.project);
            const manualEvents = manualHistory(project) ? project.events : undefined;
            const draftIds = project && imports(project);
            return { ...row, [copiedOwner]: { id, name, collection: col.id, projectName: project?.name, manualEvents, draftIds } };
        });
        // Resolve loose entries while the stored owners are still known.
        // The empty copy cannot reconstruct this mapping from filenames.
        const problems = [];
        const { checked, replayed, loads } = prepareEntries({ ...col, suites: mapped }, projects,
            [{ kind: "collection", data }], problems, true);
        data = checked[0].data;
        // A project supplied elsewhere in the file cannot be copied twice.
        // Only readable entries can reserve a review. Keep the damaged
        // rows in the file so the import still reports each failure.
        const keys = new Set(), supplied = [], invalid = new Set();
        for (const row of data.suites) {
            const p = replayed(row.project);
            if (p) {
                for (const key of imports(p)) keys.add(key);
                if (manualHistory(p) && !row.loose) supplied.push({ row, p });
            } else if (row.draft && loads({ kind: "draft", data: row.draft })) keys.add(row.draft.project);
            else if (row.project || row.draft) invalid.add(row);
        }
        // Refusal can free a previously packed row. Give it the same
        // unique name match as a missing row, keeping resolved IDs.
        const resolved = mapListings(data, { ...col, suites: mapped }, projects);
        // An incoming entry can supply the stored project through
        // any of its draft IDs, including one absent from the listing.
        const provided = new Set();
        for (const s of resolved) {
            const project = projects.get(s.project);
            if (project && imports(project).some((k) => keys.has(k))) provided.add(s.id);
        }
        const available = manualOwnership(data, { ...col, suites: resolved }, projects, replayed);
        // Match against the saved collection before making an independent
        // copy. Two different owners can both have the same template name.
        const inlineOwners = new Map(), relatedOwners = new Map();
        for (const { row, p } of supplied) {
            const candidates = manualOwners(resolved.filter((s) => available(row, s)), projects, row, p);
            if (candidates.length !== 1) continue;
            const [s] = candidates;
            const saved = projects.get(s.project);
            if (!looseEntry(row) && continuesManual(s, saved, row, p)) {
                provided.add(s.id);
                inlineOwners.set(row.id, s[copiedOwner]);
            } else if (!manualCopy(s, saved, row, p)) {
                // manualOwners established a common first event. A fork
                // needs the same placement check, but cannot replace or
                // claim the stored history when filling the other rows.
                relatedOwners.set(row.id, s[copiedOwner]);
            }
        }
        const held = resolved.filter((s) => !provided.has(s.id) && projects.has(s.project));
        const carried = [], copied = new Set();
        const listings = protectNames(data.suites, invalid, { ...col, suites: resolved }, projects);
        const suites = listings.flatMap((s) => {
            if (inlineOwners.has(s.id)) return { ...s, [inlineOwner]: inlineOwners.get(s.id) };
            if (s.project && relatedOwners.has(s.id)) return { ...s, [relatedOwner]: relatedOwners.get(s.id) };
            // A refused assignment leaves an empty unread list to hold
            // back the name. Actual unreadable fields must stay visible.
            if (s.project || s.draft || s.loose || s.unread?.length) return s;
            // A refused alias is only a placeholder for its owner.
            // Drop it if the file supplied either the ID or the owner.
            if (s[fallbackId] && (keys.has(s.id) || provided.has(s[fallbackId]))) return [];
            const from = held.find((x) => x.id === (s[fallbackId] ?? s.id));
            if (!from) return s;
            // Several rejected IDs may all belong to one backup.
            if (copied.has(from.project)) return [];
            copied.add(from.project);
            const name = s.unread ? from.name : s.name;
            // An accepted pairing already identifies the owner. Otherwise
            // a missing row reached only by name still needs confirmation.
            const needsDraft = !s[fallbackId] && !!(s.needsDraft || s.unread || s.unreadReference);
            carried.push(name);
            return { id: s.id, name, project: M.record(projects.get(from.project)),
                [carriedProject]: { ...from[copiedOwner], needsDraft } };
        });
        return { data: { ...data, suites, [copyProblems]: problems }, carried };
    }
    // True when a file carries approvals that somebody else recorded.
    // Nobody has checked these files yet, so `suites` can be anything.
    const packed = ({ kind, data }) => (kind === "collection" && Array.isArray(data.suites) ? data.suites : []);
    const trusted = (x) => x.kind === "backup" || packed(x).some((s) => s?.project) ||
        (x.kind === "collection" && Array.isArray(x.data?.unplaced) && x.data.unplaced.some((s) => s?.project));
    // True when a collection file only names its suites.
    const bare = (x) => packed(x).length > 0 && !x.data.clashes?.length && !x.data.unreadEntries?.length &&
        packed(x).every((s) => s?.id && !s.project && !s.draft && !s.unread);
    // Combine opened drafts and backups into one collection file. Nobody has edited
    // its names or notes, so its age never lets it replace an auditor's own.
    function pack(name, inputs, at = new Date(0).toISOString(), limit = maxBytes) {
        const id =
            name
                .replace(/[^A-Za-z0-9]+/g, "-")
                .slice(0, 80)
                .replace(/^-|-$/g, "") || "collection";
        const holders = new Map();
        const suites = inputs.map(({ file, kind, data }) => {
            const key = kind === "backup" ? keyOf(M.replay(data)) : data.project;
            if (!key) throw Error("“" + data.name + "” was created by hand. Add it in the app instead.");
            if (holders.has(key))
                throw Error("Two files hold the suite " + key + ": " + holders.get(key) + " and " + file + ". Keep one of them.");
            holders.set(key, file);
            return kind === "backup"
                ? { id: key, name: suiteLabel(data.name), project: data }
                : { id: key, name: key, draft: data };
        });
        const file = { format, level: M.level, id, edited: at, ...details(name), suites };
        const { next, changes, problems } = plan(read(file), new Map(), [{ file: name, kind: "collection", data: file }]);
        if (problems.length) throw Error(problems.map((p) => p.file + ": " + p.message).join("\n"));
        // Opening the file turns each draft into a project, which is a little larger.
        const projects = new Map(changes.map((c) => [(next.suites[c.suite].project = "p" + c.suite), c.project]));
        tooLarge(Math.max(M.size(file), size(next, projects)), limit, "It was not written. Split it into two collections.");
        return file;
    }
    const date = (at) => (at ? new Date(at) : "");
    const where = (e) => (e ? e.file + " L" + e.from + "–" + e.to : "");
    // Two suites can share a name. Tell them apart the same way on every sheet. The longer
    // name must not be the name of another suite either.
    function labelled(listed) {
        // Older backups can already contain a split character. Compare the
        // labels as they will appear after XML serialization (xlsx.js).
        const suites = listed.map((s) => ({
            ...s,
            name: s.name.replace(/[\0-\x08\x0b\x0c\x0e-\x1f\ufffe\uffff]/g, "\ufffd").toWellFormed(),
        }));
        const key = (s) => s.project && keyOf(s.project);
        const labels = suites.map((s) => displayedName(s.name));
        const used = new Set(labels);
        return suites.map((s, i) => {
            const same = suites.filter((_, j) => i !== j && labels[i] === labels[j]);
            if (!same.length) return s;
            const mark = key(s) && !same.some((x) => key(x) === key(s)) ? key(s) : s.id;
            const base = s.name + " [" + mark + "]";
            let name = base;
            for (let n = 2; used.has(displayedName(name)); n++) name = base + " (" + n + ")";
            used.add(displayedName(name));
            return { ...s, name };
        });
    }
    // `suites` is [{ id, name, project }]. A suite without a project has no draft yet.
    function sheets(col, listed, at = new Date()) {
        const suites = labelled(listed);
        const loaded = suites.filter((s) => s.project).map((s) => ({ ...s, stats: stats(s.project) }));
        const left = ["To review", "Recheck", "Blocked", "Awaiting code"];
        const total = loaded.reduce((n, s) => n + s.stats.tests, 0),
            reviewed = loaded.reduce((n, s) => n + s.stats.reviewed, 0),
            missing = suites.length - loaded.length;
        const summary = [
            [{ title: col.name }],
            ...(col.id ? [["Collection ID", col.id]] : []),
            ["Auditor", col.auditor || "Not recorded"],
            ["Exported (UTC)", at],
            ["Progress", reviewed + " of " + total + " listed tests reviewed"],
            ["Suites", suites.length + (missing ? ", " + missing + " without a draft" : "")],
            ["Scope and conclusions", col.summary || "Not recorded"],
            [
                "Basis",
                "Manual code review. Reviewer names are self-reported. Evidence references do not establish bench qualification.",
            ],
            [],
        ];
        const head = summary.length;
        summary.push([
            "Suite",
            "State",
            "Tests",
            "Reviewed",
            "Progress",
            ...left,
            "Open questions",
            "Findings",
            "Reviewers",
            "Last activity (UTC)",
            "Draft project ID",
        ]);
        for (const s of suites) {
            const x = loaded.find((l) => s.project && l.project === s.project)?.stats;
            if (!x) {
                summary.push([s.name, state()]);
                continue;
            }
            summary.push([
                s.name,
                state(x),
                x.tests,
                x.reviewed,
                x.tests ? { percent: x.reviewed / x.tests } : "",
                ...left.map((k) => x.counts[k] || 0),
                x.open.length,
                x.findings.length,
                x.reviewers.join(", "),
                date(x.last),
                keyOf(s.project),
            ]);
        }
        const tests = [],
            questions = [],
            findings = [],
            notes = [],
            history = [];
        for (const { name, project: p } of loaded)
            for (const t of p.tests) {
                const id = [name, t.id, t.name],
                    left = M.primary(t),
                    right = M.target(t),
                    // One line per excerpt, and one digest per file.
                    lines = (side) => M.listed(t, side).map(where).join("\n"),
                    digests = (side) => {
                        const files = new Map(M.listed(t, side).map((e) => [e.file, e.sha256]));
                        return [...files]
                            .filter(([, sha]) => sha)
                            .map(([file, sha]) => (files.size > 1 ? file + " " + sha : sha))
                            .join("\n");
                    };
                tests.push([
                    ...id,
                    t.group,
                    t.config,
                    t.intent,
                    M.status(p, t),
                    t.review?.actor,
                    date(t.review?.at),
                    t.rev,
                    t.review ? "" : M.obstacle(p, t) || t.reason,
                    t.depends.map((d) => "#" + d + " " + M.get(p, d).name).join("\n"),
                    left?.label,
                    left?.revision,
                    lines(M.primary),
                    digests(M.primary),
                    right?.revision,
                    lines(M.target),
                    digests(M.target),
                ]);
                for (const q of t.questions)
                    questions.push([
                        ...id,
                        q.answer ? "Answered" : "Open",
                        q.agent ? "Agent " + q.kind : "Reviewer",
                        q.owner,
                        q.text,
                        q.agent ? q.explanation : "",
                        q.agent ? q.provenance : "",
                        q.answer,
                    ]);
                for (const e of t.evidence)
                    findings.push([
                        ...id,
                        M.title(e),
                        e.text,
                        e.actor,
                        date(e.at),
                        e.rev === t.rev ? "Yes" : "No, recorded at r" + e.rev,
                        e.about,
                    ]);
                for (const n of t.notes)
                    notes.push([
                        ...id,
                        n.kind,
                        n.title,
                        n.explanation,
                        n.impact,
                        n.next,
                        n.ask,
                        M.responses(t, n)
                            .map((e) => e.actor + " · " + e.text + (M.earlier(n, e) ? " (given before this request)" : ""))
                            .join("\n"),
                        n.citations
                            .map((c) => {
                                const e = t.refs.find((r) => r.id === c.excerpt);
                                return (
                                    e.label +
                                    " · " +
                                    e.file +
                                    " L" +
                                    c.from +
                                    "–" +
                                    c.to +
                                    (c.match ? " · match " + c.match : "") +
                                    (c.comment ? " · " + c.comment : "")
                                );
                            })
                            .join("\n"),
                        t.generator,
                    ]);
                for (const h of t.history) history.push([...id, date(h.at), h.rev, h.message]);
            }
        const id = ["Suite", "#", "Test"];
        return [
            {
                name: "Summary",
                head,
                rows: summary,
                widths: [30, 22, 9, 10, 10, 11, 10, 10, 15, 16, 10, 28, 20, 24],
            },
            {
                name: "Tests",
                rows: [
                    [
                        ...id,
                        "Group",
                        "Configuration",
                        "Expected behavior",
                        "Status",
                        "Reviewed by",
                        "Reviewed (UTC)",
                        "Revision",
                        "Blocked on or reason",
                        "Required setup",
                        "Legacy source",
                        "Legacy revision",
                        "Legacy lines",
                        "Legacy file SHA-256",
                        "Implementation revision",
                        "Implementation lines",
                        "Implementation file SHA-256",
                    ],
                    ...tests,
                ],
                widths: [24, 6, 34, 20, 30, 36, 14, 18, 18, 9, 40, 28, 18, 18, 30, 24, 18, 30, 24],
            },
            {
                name: "Questions",
                rows: [
                    [...id, "State", "Raised by", "Owner", "Question", "Explanation", "Code and comments", "Decision"],
                    ...questions,
                ],
                widths: [24, 6, 34, 12, 18, 20, 50, 60, 50, 50],
            },
            {
                name: "Findings and evidence",
                rows: [
                    [...id, "Type", "Text", "Recorded by", "Recorded (UTC)", "For current revision", "About note"],
                    ...findings,
                ],
                widths: [24, 6, 34, 20, 80, 18, 18, 22, 40],
            },
            {
                name: "Agent notes",
                rows: [
                    [...id, "Kind", "Title", "Explanation", "Impact", "Check next", "Clarification requested", "Responses", "Cited lines", "Generator"],
                    ...notes,
                ],
                widths: [24, 6, 34, 13, 40, 60, 40, 40, 40, 50, 44, 24],
            },
            {
                name: "History",
                rows: [[...id, "When (UTC)", "Revision", "Entry"], ...history],
                widths: [24, 6, 34, 18, 9, 100],
            },
        ];
    }
    return {
        create,
        stamp,
        details,
        suiteName,
        displayedName,
        sameNameIds,
        renameSuite,
        expect,
        attach,
        stats,
        states,
        state,
        plan,
        absent,
        keyOf,
        accepts,
        read,
        record,
        size,
        projectSize,
        editsCode,
        fits,
        conflict,
        opens,
        maxBytes,
        needsFill,
        fill,
        trusted,
        bare,
        pack,
        labelled,
        sheets,
    };
}
if (typeof module !== "undefined") module.exports = createCollections;
