// Compare candidates with a common first manual event. A shared
// template alone cannot decide whether two listings are the same board.
// These predicates never choose a winner or discard review history.
function compareManualListings(group, {
    collectionId, projects, sourceId, copiedOwner, inlineOwner, continues,
    label, sameLabel, knownNames, boards, copies, startsWith,
}) {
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
    const reusesId = (x, y) => x.explicit && x.input.data.id !== collectionId &&
        x.input.data.id !== y.input.data.id && y.named.some((s) =>
            s.id === sourceId(x.entry) && !continues(x.entry, s));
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
                continues(other.entry, s))) return false;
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
    const ambiguousMember = (x) => together.get(x.input).length === 1 && repeated.some((entries) =>
        entries.some((y) => !copies(x, y)) && !member(entries, x));
    return { listed, sameListing, separateRows, multipleListings, ambiguousMember };
}
if (typeof module !== "undefined") module.exports = compareManualListings;
