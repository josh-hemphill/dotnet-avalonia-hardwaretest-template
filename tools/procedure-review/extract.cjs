const fs = require("node:fs"),
    path = require("node:path"),
    crypto = require("node:crypto");
const validate = require("./validate.js");
const { limit } = validate;
const review = require("./review.schema.json");
const files = require("./src/files.js");
function read(file, max = limit) {
    const stat = fs.statSync(file);
    if (!stat.isFile() || stat.size > max) throw Error("Expected a bounded regular file · " + file);
    return fs.readFileSync(file);
}
// A plan or draft can be indented, and Windows PowerShell 5.1 writes two bytes for each character and a
// longer line end. The limit counts for what is in the file.
const written = 4 * limit + 4;
function decode(bytes, file) {
    try {
        return new TextDecoder("utf8", { fatal: true }).decode(bytes);
    } catch {
        throw Error("Expected UTF-8 source text · " + file);
    }
}
// Resolve every citation against the unchanged source excerpt. Displayed
// comments, other highlights and wrapped rows never consume line numbers.
function resolveAnchors(test) {
    const excerpts = new Map(test.excerpts.map((e) => [e.id, e]));
    const normalize = (s) => s.split("\n").map((line) => line.trim()).join("\n");
    for (const note of test.notes) {
        for (const c of note.citations) {
            if (c.anchor === undefined) continue;
            const e = excerpts.get(c.excerpt);
            const label = test.id + " · " + note.title + " · " + e.file + " (" + e.id + ")";
            const anchor = normalize(c.anchor);
            if (anchor.startsWith("\n") || anchor.endsWith("\n"))
                throw Error(label + " · start and end the anchor with nonblank lines");
            const source = "\n" + normalize(e.text) + "\n";
            const block = "\n" + anchor + "\n";
            const at = source.indexOf(block);
            if (at < 0) throw Error(label + " · anchor not found. Copy complete consecutive lines from the excerpt.");
            const lineAt = (index) => e.from + source.slice(0, index).split("\n").length - 1;
            const next = source.indexOf(block, at + 1);
            if (next >= 0)
                throw Error(label + " · ambiguous anchor at L" + lineAt(at) + " and L" + lineAt(next) +
                    ". Include more context or specify absolute from/to lines.");
            c.from = lineAt(at);
            c.to = c.from + anchor.split("\n").length - 1;
            delete c.anchor;
        }
    }
}
function construct(plan, dir) {
    const root = fs.realpathSync(dir);
    validate(plan, require("./plan.schema.json"), false);
    const cache = new Map();
    let total = 0,
        characters = 0;
    for (const t of plan.tests)
        for (const e of t.excerpts) {
            const file = fs.realpathSync(path.resolve(root, e.file)),
                rel = path.relative(root, file);
            if (rel.startsWith(".." + path.sep) || rel === ".." || path.isAbsolute(rel))
                throw Error("File outside source root · " + e.file);
            if (!cache.has(file)) {
                const bytes = read(file, 8 * 1024 * 1024);
                if ((total += bytes.length) > 32 * 1024 * 1024) throw Error("Source files exceed 32 MiB");
                const text = decode(bytes, e.file).replace(/\r\n?/g, "\n");
                if (text.includes("\0")) throw Error("Binary input · " + e.file);
                const lines = text.replace(/\n$/, "").split("\n");
                cache.set(file, { lines, sha256: crypto.createHash("sha256").update(bytes).digest("hex") });
            }
            const src = cache.get(file);
            if (e.to > src.lines.length) throw Error(e.file + " · requested lines exceed file length");
            e.text = src.lines.slice(e.from - 1, e.to).join("\n");
            e.sha256 = src.sha256;
            if ((characters += e.text.length) > 64 * 1024 * 1024) throw Error("The tests show too much code together. Split into smaller review files");
        }
    for (const t of plan.tests) resolveAnchors(t);
    validate(plan, review, true);
    // Code that several tests cite is written once.
    const draft = validate.compact(plan);
    const indented = JSON.stringify(draft, null, 2) + "\n";
    // The app measures a draft without indentation, so one near the limit is written like that.
    const output = Buffer.byteLength(indented) <= limit ? indented : JSON.stringify(draft);
    if (Buffer.byteLength(output) > limit) throw Error("Split into smaller review files");
    return output;
}
module.exports = construct;
if (require.main === module)
    try {
        const [plan, dir, flag, file] = process.argv.slice(2);
        if (!dir || (flag && (flag !== "--verify" || !file)))
            throw Error("Usage: node extract.cjs PLAN.json SOURCE_ROOT [--verify REVIEW.json]");
        const built = construct(JSON.parse(files.decode(read(plan, written))), dir);
        if (!flag) process.stdout.write(built);
        else {
            const saved = JSON.parse(files.decode(read(file, written)));
            if (validate.size(saved) > limit) throw Error("Review exceeds 4 MiB.");
            // Not assert.deepEqual: on a difference it lines up both texts first, which can take a minute for a large review.
            const same = require("node:util").isDeepStrictEqual(
                validate(saved, review, true),
                validate(JSON.parse(built), review, true),
            );
            if (!same) throw Error("Review differs from re-extraction");
            console.log("Review matches plan and local source files.");
        }
    } catch (e) {
        console.error(e.message);
        process.exitCode = 1;
    }
