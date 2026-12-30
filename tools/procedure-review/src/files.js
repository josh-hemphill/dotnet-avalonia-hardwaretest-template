// Read a file someone picked, name what it is and explain what to do when it
// cannot be opened. Validation of the contents stays with the model.
const reviewFiles = (() => {
    function decode(bytes) {
        // Windows PowerShell 5.1 writes redirected output as UTF-16.
        const label =
            bytes[0] === 0xff && bytes[1] === 0xfe
                ? "utf-16le"
                : bytes[0] === 0xfe && bytes[1] === 0xff
                  ? "utf-16be"
                  : "utf-8";
        try {
            return new TextDecoder(label, { fatal: true }).decode(bytes);
        } catch {
            throw Error("This file is not readable text. Save it as UTF-8 JSON and try again.");
        }
    }
    // A draft or backup says what it is, so it can be found under any field name.
    function content(value) {
        if (typeof value === "string" && value.trim().startsWith("{"))
            try {
                value = JSON.parse(value);
            } catch {
                return null;
            }
        const field = { "procedure-review/1": "draft", "hardwaretest-review/1": "project" }[value?.format];
        return field ? { field, data: value } : null;
    }
    const plain = (s) => (typeof s === "string" ? s.toLowerCase().replace(/[^\p{L}\p{N}]+/gu, "") : "");
    // Collection files written by hand or by an agent may keep the drafts somewhere
    // else. Move each one to its suite, and mark any suite whose data is unreadable.
    function arrange(data) {
        if (!Array.isArray(data.suites)) return data;
        const known = ["format", "level", "id", "edited", "name", "auditor", "summary", "suites"];
        const suites = data.suites.map((s) => {
            if (!s || typeof s !== "object" || (s.project?.format && s.draft?.format)) return s;
            const kept = { id: s.id, name: s.name };
            const found = Object.values(s).map(content).find(Boolean);
            if (found) return { ...kept, [found.field]: found.data };
            const unread = Object.keys(s).filter((k) => !(k in kept) && s[k] !== null && s[k] !== "");
            return unread.length ? { ...kept, unread, hints: unread.map((k) => plain(s[k])) } : kept;
        });
        const loose = Object.entries(data)
            .filter(([k, v]) => !known.includes(k) && v && typeof v === "object")
            .flatMap(([, v]) => (content(v) ? [["", v]] : Object.entries(v)))
            .map(([label, v]) => ({ label, ...content(v) }))
            .filter((x) => x.field);
        for (const { label, field, data: inner } of loose) {
            const key =
                field === "draft"
                    ? inner.project
                    : inner.events?.find?.((e) => e?.cmd?.type === "import")?.cmd.data?.project;
            const names = [key, inner.name, /^\d+$/.test(label) ? "" : label.replace(/(\.\w+)+$/, "")]
                .map(plain)
                .filter(Boolean);
            const s = suites.find(
                (x) =>
                    x &&
                    !x.draft &&
                    !x.project &&
                    [plain(x.id), plain(x.name), ...(x.hints ?? [])].some((n) => names.includes(n)),
            );
            if (s) {
                s[field] = inner;
                delete s.unread;
            } else suites.push({ id: key ?? crypto.randomUUID(), name: inner.name ?? key, [field]: inner });
        }
        for (const s of suites) if (s) delete s.hints;
        return { ...Object.fromEntries(known.map((k) => [k, data[k]])), suites };
    }
    function open(bytes) {
        const text = decode(bytes).trim();
        if (!text) throw Error("This file is empty. Check that the command which created it succeeded.");
        let data;
        try {
            data = JSON.parse(text);
        } catch (err) {
            if (text.startsWith("```"))
                throw Error("Remove the ``` lines around the JSON, then open the file again.");
            if (!/^[{[]/.test(text))
                throw Error(
                    "This is not a review file. To review source code, create a project and paste the code into each test, or have an agent prepare a draft.",
                );
            throw Error("This file contains incomplete or invalid JSON. " + err.message);
        }
        if (data?.format === "hardwaretest-review/1") return { kind: "backup", data };
        if (data?.format === "hardwaretest-review-collection/1") 
            return { kind: "collection", data: arrange(data) };
        if (/^(procedure-review|hardwaretest-review(-collection)?)\/([2-9]|\d{2,})$/.test(data?.format))
            throw Error(
                "This file needs a newer version of Procedure Review. Get the current index.html and open it there.",
            );
        if (data?.format !== "procedure-review/1")
            throw Object.assign(
                Error(
                    'This JSON is not a draft, project backup or collection. A draft has "format": "procedure-review/1".',
                ),
                { unrelated: true },
            );
        const excerpts = (Array.isArray(data.tests) ? data.tests : []).flatMap((t) =>
            Array.isArray(t?.excerpts) ? t.excerpts : [],
        );
        if (excerpts.length && excerpts.every((e) => e && !("text" in e) && !("sha256" in e)))
            throw Object.assign(
                Error(
                    "This is a plan. It lists the code to review without including it. Run node extract.cjs PLAN.json SOURCE_FOLDER > draft.json, then open draft.json.",
                ),
                { plan: data.project },
            );
        return { kind: "draft", data };
    }
    return { decode, open };
})();
if (typeof module !== "undefined") module.exports = reviewFiles;
