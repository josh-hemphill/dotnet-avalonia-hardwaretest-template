// Resolve filenames without changing the collection. A conflict names
// the filed and intended suites, as in files.apart. Only an ID-named
// draft with a saved owner may request confirmation instead of refusal.
function createFilenameChecks({ hasName, outer, stem, similar, apart, contentMatches }, packedKeys) {
    function misfiled({ filed, meant, referenced, backup, alternatives, projectName }, embedded = false) {
        const detail = projectName ? "The backup name fits “" + filed + "” but a draft ID belongs to “" + meant + "”. " :
            alternatives ? "The " + (referenced ? "reference" : "entry") + " is for “" + filed +
            "” but the backup also matches " + alternatives.map((n) => "“" + n + "”").join(", ") + ". " :
            referenced ? "The reference is for “" + filed + "” but the backup fits “" + meant + "”. " :
            "The file name fits “" + filed + "” but its contents fit “" + meant + "”. ";
        if (backup) return Error(detail + "Project “" + backup + "” may share a template. " +
            "Compare the reviews. If the backup is inside a collection, save its complete record as a separate JSON file. " +
            "Load the backup from the intended suite’s menu.");
        return Error(detail + (embedded ? "Correct the entry name in the collection and import it again." :
            "Load the file from the suite it belongs to."));
    }
    // Keep the relative path for reports. Only file inputs have paths. A key
    // inside a collection, such as "/CS low", is already a suite label.
    function labels({ file, kind, data, name }, names) {
        // An unpacked entry already supplies its suite name. Its report
        // label adds no file name, even when it has a slash or extension.
        if (name !== undefined) return { label: [] };
        const leaf = file.split("/").at(-1);
        return kind === "backup" ? outer(leaf, data.name, names) : { label: [stem(leaf, names)] };
    }
    // An unassigned download competes for local slots first. A packed
    // suite must not steal an existing name match (Rail-A and Rail_A).
    function unassignedConflict(input, listed, listings, own, free) {
        const { label } = labels(input, listed.map((s) => s.name));
        if (free) {
            const conflict = apart(similar(free, label), contentMatches(free, own));
            if (conflict) return conflict;
        }
        const local = similar(listed, label);
        if (local.length) {
            const conflict = apart(local, contentMatches(listed, own));
            return conflict ?? apart(local, contentMatches(listings, own));
        }
        if (listings.length <= listed.length) return;
        const full = labels(input, listings.map((s) => s.name));
        return apart(similar(listings, full.label), contentMatches(listings, own));
    }
    // Use the same checks when reserving slots and applying files.
    function filenameConflict(input, { listed, listings, incoming, proposed }, own, owner, free) {
        if (input.name !== undefined) return;
        // A secondary ID can rule out a file, never place it. Compare
        // against every uniquely claimed ID before a loose backup can
        // reserve one of the incoming suites' drafts.
        const keys = input.kind === "draft" ? [input.data.project] : packedKeys({ project: input.data });
        const owners = new Set(owner ? [owner] : []);
        for (const key of keys) {
            const claim = incoming?.get(key);
            if (claim && (!owner || (key !== keys[0] && claim.id !== owner.id))) owners.add(claim);
        }
        if (!owners.size) return unassignedConflict(input, listed, listings, own, free);

        // With known ownership the filename can only warn. Resolve it
        // once against the whole batch, so an exact incoming label wins
        // over a similar local label or a shorter filename stem.
        const { label } = labels(input, listings.map((s) => s.name));
        const intended = [...owners];
        const pending = intended.map((s) => proposed?.get(s.id)).filter(Boolean);
        // A former name must still warn about files for other boards.
        // A pending rename depends on its packed project loading, so
        // neither name alone excuses a conflict with a different board.
        const candidates = listings.filter((s) => !s.id || !intended.some((row) =>
            row.id === s.id && (row.name !== s.name || proposed?.has(s.id))));
        const filed = similar(candidates, label);
        // Exact agreement with the incoming owner is a duplicate, not
        // a mismatch, even when an older listing used the same name.
        function mismatch(matches, names) {
            if (!matches.length) return;
            return intended.concat(pending)
                .filter((s) => !hasName(names, s.name) && !hasName([matches[0].name], s.name))
                .map((s) => apart(matches, [s])).find(Boolean);
        }
        const conflict = mismatch(filed, label);
        // A download repeats the project name, even when that name
        // contradicts a packed draft owner. Protect the packed review
        // before a loose file can take any of its IDs in either order.
        if (!conflict && input.kind === "backup" && keys.some((key) => incoming?.get(key))) {
            const names = [input.data.name.trim()];
            const clash = mismatch(contentMatches(candidates, names), names);
            if (clash) return { ...clash, projectName: true };
        }
        // An agent can name a draft after its stable ID even when the
        // suite has been renamed. Confirm that owner in the batch.
        if (conflict && owner?.project && input.kind === "draft" &&
            owner.key === input.data.project && label[0] === input.data.project && !pending.length)
            conflict.confirm = true;
        return conflict;
    }
    // Recognize either name during a rename, without making a second
    // slot available or applying a proposed edit before its file loads.
    function filenameListings(col, next, inputs) {
        const listings = next.suites.slice();
        const names = new Map(listings.map((s) => [s.id, s.name]));
        const proposed = new Map();
        for (const s of col.suites)
            if (names.has(s.id) && names.get(s.id) !== s.name) listings.push(s);
        for (const input of inputs) {
            if (input.deferred) listings.push(input.deferred);
            if (input.replacement?.name) listings.push({ name: input.replacement.name });
            const id = input.nameOwner ?? input.id;
            if (input.rename && input.edited === next.edited && names.has(id) && names.get(id) !== input.rename) {
                const row = { id, name: input.rename };
                proposed.set(id, row);
                listings.push(row);
            }
        }
        return { listings, proposed };
    }
    return { labels, filenameConflict, filenameListings, misfiled };
}
if (typeof module !== "undefined") module.exports = createFilenameChecks;
