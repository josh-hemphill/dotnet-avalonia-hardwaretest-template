// Resolve filenames without changing the collection. A conflict names
// the filed and intended suites, as in files.apart. Only an ID-named
// draft with a saved owner may request confirmation instead of refusal.
function createFilenameChecks({ hasName, outer, stem, similar, apart, contentMatches }, packedKeys) {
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
    // Use the same names when reserving slots and applying files. An
    // incoming packed suite can reveal a conflict, but must not steal
    // an existing name match (for example Rail-A and Rail_A).
    function filenameConflict(input, { listed, listings, incoming, proposed }, own, owner, free) {
        if (input.name !== undefined) return;
        let { label } = labels(input, listed.map((s) => s.name));
        // A secondary ID can rule out a file, never place it. Compare
        // against every uniquely claimed ID before a loose backup can
        // reserve one of the incoming suites' drafts.
        const keys = input.kind === "draft" ? [input.data.project] : packedKeys({ project: input.data });
        const owners = new Set(owner ? [owner] : []);
        for (const key of keys) {
            const claim = incoming?.get(key);
            if (claim && (!owner || (key !== keys[0] && claim.id !== owner.id))) owners.add(claim);
        }
        // Test the available slots as well as the original listings.
        // A taken namesake must not mask a conflict between free rows.
        if (free && !owners.size) {
            const conflict = apart(similar(free, label), contentMatches(free, own));
            if (conflict) return conflict;
        }
        let filed = similar(listed, label);
        const local = filed.length && !owners.size && apart(filed, contentMatches(listed, own));
        if (local) return local;
        // Keep a vacated name as a warning for other rows. It cannot
        // excuse a file for the former owner if another row claims it.
        // A pending rename depends on its packed project loading. A
        // competing loose file must pass against both possible names.
        const pending = owner && proposed?.get(owner.id);
        const intended = [...owners];
        const vacated = (s) => s.id && (pending?.id === s.id || intended.some((row) =>
            row.id === s.id && row.name !== s.name));
        if (owners.size) filed = filed.filter((s) => !vacated(s));
        if (!filed.length && (listings.length > listed.length || proposed?.size)) {
            label = labels(input, listings.map((s) => s.name)).label;
            filed = similar(owners.size ? listings.filter((s) => !vacated(s)) : listings, label);
        }
        if (!filed.length) return;
        // An exact match with the incoming owner belongs to duplicate
        // handling even when the local list has a similar name.
        if (!owners.size) return apart(filed, contentMatches(listings, own));
        if (pending) intended.push(pending);
        const conflict = intended.filter((s) => !hasName(label, s.name) && !hasName([filed[0].name], s.name))
            .map((s) => apart(filed, [s])).find(Boolean);
        // An agent can name a draft after its stable ID even when the
        // suite has been renamed. Confirm that owner in the batch.
        if (conflict && owner?.project && input.kind === "draft" &&
            owner.key === input.data.project && label[0] === input.data.project && !pending)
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
    return { downloadName, labels, filenameConflict, filenameListings, misfiled };
}
if (typeof module !== "undefined") module.exports = createFilenameChecks;
