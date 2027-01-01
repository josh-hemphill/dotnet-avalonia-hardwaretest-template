// These two fixed schemas use only the keywords implemented here, and one `oneOf`, which
// expandReview checks to name the excerpt.
function validateReview(data, schema, packed) {
    function check(condition, message) {
        if (!condition) throw new Error(message);
    }
    const patterns = new Map();
    function pattern(source) {
        if (!patterns.has(source)) patterns.set(source, new RegExp(source));
        return patterns.get(source);
    }
    function visit(x, rule, path) {
        const fail = (msg) => {
            throw new Error(path + " · " + msg);
        };
        switch (rule.type) {
            case "object":
                if (!x || typeof x !== "object" || Array.isArray(x)) fail("Expected an object");
                for (const k of rule.required) if (!Object.hasOwn(x, k)) fail("Missing " + k);
                for (const k of Object.keys(x)) {
                    if (!Object.hasOwn(rule.properties, k)) fail(
                            "Unexpected field " +
                                k +
                                // Drafts carry no version, since older builds would reject it.
                                (packed ? ". If the draft is correct, it needs a newer version of this app" : ""),
                        );
                    visit(x[k], rule.properties[k], path + "." + k);
                }
                break;
            case "array":
                if (!Array.isArray(x) || x.length < rule.minItems || x.length > rule.maxItems)
                    fail("Expected " + rule.minItems + " to " + rule.maxItems + " entries");
                x.forEach((v, i) => visit(v, rule.items, path + "[" + i + "]"));
                break;
            case "integer":
                if (!Number.isInteger(x) || x < rule.minimum || x > rule.maximum)
                    fail("Expected a whole number from " + rule.minimum + " to " + rule.maximum);
                break;
            case "string":
                if (
                    typeof x !== "string" ||
                    x.length < rule.minLength ||
                    x.length > rule.maxLength ||
                    (rule.pattern && !pattern(rule.pattern).test(x)) ||
                    (rule.enum && !rule.enum.includes(x))
                )
                    fail("Invalid value");
                if (/\.(text|anchor)$|\.texts\[\d+\]$/.test(path) ? /[\r\0]/.test(x) : /[\r\n\0]/.test(x))
                    fail("Invalid line break or NUL");
                break;
            default:
                fail("Unknown schema type");
        }
    }
    visit(data, schema, "review");
    if (packed) data = expandReview(data, check);
    const index = (list, where) => {
        const map = new Map(list.map((x) => [x.id, x]));
        check(map.size === list.length, where + " · duplicate ID");
        return map;
    };
    const sources = index(data.sources, "sources"),
        hashes = new Map(),
        lines = new Map();
    index(data.tests, "tests");
    check(data.sources.filter((x) => x.role === "target").length <= 1, "Only one target is supported");
    for (const source of data.sources)
        check(source.kind !== "procedure" || source.role !== "target", "A written procedure cannot be the HardwareTest target");
    const misquoted = [];
    for (const t of data.tests) {
        const excerpts = index(t.excerpts, t.id);
        for (const e of t.excerpts) {
            const label = t.id + " / " + e.id;
            check(sources.has(e.source), label + " · unknown source");
            check(e.from <= e.to && e.to - e.from < 300, label + " · expected 1–300 lines");
            check(
                !/[\\:]/.test(e.file) && e.file.split("/").every((c) => c && c !== "." && c !== ".."),
                label + " · unsafe relative path",
            );
            if (packed) {
                const text = e.text.split("\n");
                check(
                    text.length === e.to - e.from + 1,
                    label + " · excerpt length disagrees with lines",
                );
                const file = e.source + "/" + e.file;
                check(
                    !hashes.has(file) || hashes.get(file) === e.sha256,
                    label + " · inconsistent file digest",
                );
                hashes.set(file, e.sha256);
                if (!lines.has(file)) lines.set(file, new Map());
                const seen = lines.get(file);
                text.forEach((line, i) => {
                    const number = e.from + i;
                    check(
                        !seen.has(number) || seen.get(number) === line,
                        label + " · conflicting excerpts for line " + number,
                    );
                    seen.set(number, line);
                });
            }
        }
        check(
            t.excerpts.some((e) => sources.get(e.source).role === "legacy"),
            t.id + " · missing legacy source",
        );
        for (const n of t.notes) {
            check(
                !n.ask || ["observation", "inference"].includes(n.kind),
                t.id + " · " + n.title + " · a " + n.kind + " already asks for an answer, so leave out ask",
            );
            const matches = n.citations.map((c) => c.match).filter(Boolean);
            for (const m of matches)
                check(
                    matches.indexOf(m) !== matches.lastIndexOf(m),
                    t.id + " · " + n.title + " · match " + m + " is used only once",
                );
            for (const c of n.citations) {
                const e = excerpts.get(c.excerpt);
                // The plan schema allows an exact anchor OR an absolute line range.
                if (!packed && c.anchor !== undefined) {
                    check(e, t.id + " · unknown excerpt " + c.excerpt);
                    check(c.from === undefined && c.to === undefined, t.id + " · use anchor or from/to, not both");
                    continue;
                }
                check(
                    e && e.from <= c.from && c.from <= c.to && c.to <= e.to,
                    t.id + " · unresolved or out-of-range citation " + c.excerpt,
                );
                if (packed && c.quote) {
                    const error = misquote(e, c);
                    if (error) misquoted.push(t.id + " · " + n.title + " · " + e.file + " · " + error);
                }
            }
        }
    }
    // Report them together, since one miscounted excerpt usually breaks several citations.
    check(
        !misquoted.length,
        misquoted.slice(0, 20).join("\n") +
            (misquoted.length > 20 ? "\n" + (misquoted.length - 20) + " more" : ""),
    );
    return data;
}
// Tests of one suite often cite the same helpers. A draft can hold such code once in
// `texts`, and each excerpt then names its place there. Saved files keep that form, and
// everything behind the validation reads the full one.
function expandReview(data, check) {
    const { texts = [], ...rest } = data;
    const used = new Set();
    let characters = 0;
    const tests = data.tests.map((t) => ({
        ...t,
        excerpts: t.excerpts.map(({ shared, ...e }) => {
            const label = t.id + " / " + e.id;
            check((shared === undefined) !== (e.text === undefined), label + " · expected either text or shared");
            check(shared === undefined || shared < texts.length, label + " · unknown shared text");
            if (shared !== undefined) used.add(shared);
            const text = e.text ?? texts[shared];
            // One small draft must not be able to fill the memory.
            check((characters += text.length) <= 64 * 1024 * 1024, "The tests show too much code together. Split into smaller review files");
            return { ...e, text };
        }),
    }));
    const spare = texts.findIndex((_, i) => !used.has(i));
    check(spare < 0, "texts[" + spare + "] · no test shows this code. Run the extractor again");
    return { ...rest, tests };
}
// The reverse. The same draft always gives the same result, so two copies can be compared.
function compactReview(data) {
    const count = new Map();
    for (const t of data.tests) for (const e of t.excerpts) count.set(e.text, (count.get(e.text) ?? 0) + 1);
    const repeated = [...count].filter(([, n]) => n > 1);
    const long = repeated.filter(([text]) => text.length > 80);
    const usual = shareTexts(data, long);
    if (long.length === repeated.length || draftSize(usual) <= draftLimit) return usual;
    // Short code stays readable in its place unless the draft would be too large to load
    // again. Then everything moves that is longer than its share of `"shared":49999`.
    return shareTexts(data, repeated.filter(([text, n]) => n * (draftSize(text) - 7) > draftSize(text) + 1));
}
function shareTexts(data, chosen) {
    if (!chosen.length) return data;
    const texts = chosen.map(([text]) => text);
    const place = new Map(texts.map((text, i) => [text, i]));
    const tests = data.tests.map((t) => ({
        ...t,
        excerpts: t.excerpts.map(({ text, ...e }) => (place.has(text) ? { ...e, shared: place.get(text) } : { ...e, text })),
    }));
    // Before the tests, because an older app names the first field it does not know and
    // then says that the draft needs a newer one.
    const { format, ...rest } = data;
    return { format, texts, ...rest, tests };
}
const draftLimit = 4 * 1024 * 1024;
const draftSize = (data) => new TextEncoder().encode(JSON.stringify(data)).length;
// Only for a draft that passed validation before.
validateReview.expand = (data) => (data.texts ? expandReview(data, () => {}) : data);
validateReview.compact = compactReview;
validateReview.limit = draftLimit;
validateReview.size = draftSize;
// An agent can miscount lines. A quote proves the citation points at the code it means.
function misquote(e, c) {
    const plain = (text) => text.replace(/\s+/g, "");
    const lines = e.text.split("\n");
    const range = (from, to) => "L" + from + (to > from ? "–" + to : "");
    const quote = plain(c.quote);
    if (plain(lines.slice(c.from - e.from, c.to - e.from + 1).join("\n")).includes(quote)) return "";
    const span = c.to - c.from;
    const found = lines
        .map((_, i) => i)
        .filter((i) => plain(lines[i]).includes(quote))
        .map((i) => range(e.from + i, e.from + i));
    for (let i = 0; !found.length && i + span < lines.length; i++)
        if (plain(lines.slice(i, i + span + 1).join("\n")).includes(quote))
            found.push(range(e.from + i, e.from + i + span));
    return (
        "“" + c.quote + "” is not on " + range(c.from, c.to) +
        (found.length ? ". Found on " + found.slice(0, 5).join(", ") : " or elsewhere in the excerpt")
    );
}
if (typeof module !== "undefined") module.exports = validateReview;
