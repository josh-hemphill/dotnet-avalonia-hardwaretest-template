// These two fixed schemas use only the keywords implemented here.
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
                if (path.endsWith(".text") || path.endsWith(".anchor") ? /[\r\0]/.test(x) : /[\r\n\0]/.test(x))
                    fail("Invalid line break or NUL");
                break;
            default:
                fail("Unknown schema type");
        }
    }
    visit(data, schema, "review");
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
