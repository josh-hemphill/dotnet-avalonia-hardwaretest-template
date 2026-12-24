// These two fixed schemas use only the keywords implemented here.
function validateReview(data, schema, packed) {
    function check(condition, message) {
        if (!condition) throw new Error(message);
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
                    if (!Object.hasOwn(rule.properties, k)) fail("Unexpected field " + k);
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
                    (rule.pattern && !new RegExp(rule.pattern).test(x)) ||
                    (rule.enum && !rule.enum.includes(x))
                )
                    fail("Invalid value");
                if (path.endsWith(".text") ? /[\r\0]/.test(x) : /[\r\n\0]/.test(x))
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
                check(
                    e.text.split("\n").length === e.to - e.from + 1,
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
                e.text.split("\n").forEach((line, i) => {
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
            const matches = n.citations.map((c) => c.match).filter(Boolean);
            for (const m of matches)
                check(
                    matches.indexOf(m) !== matches.lastIndexOf(m),
                    t.id + " · " + n.title + " · match " + m + " is used only once",
                );
            for (const c of n.citations) {
                const e = excerpts.get(c.excerpt);
                check(
                    e && e.from <= c.from && c.from <= c.to && c.to <= e.to,
                    t.id + " · unresolved or out-of-range citation " + c.excerpt,
                );
            }
        }
    }
    return data;
}
if (typeof module !== "undefined") module.exports = validateReview;
