// Combine a folder of plans, drafts or project backups into one collection file.
const fs = require("node:fs"),
    path = require("node:path");
const schema = require("./review.schema.json");
const files = require("./src/files.js");
const extract = require("./extract.cjs");
const M = require("./src/model.js")(require("./validate.js"), schema);
const C = require("./src/collection.js")(M, files);
const usage = 'Usage: node collect.cjs "NAME" FILE_OR_FOLDER... [--source SOURCE_ROOT] --out COLLECTION.json';
function collect(name, inputs, source, skipped = () => {}) {
    const skip = (file, why) => void skipped(file, why);
    // A folder can hold other JSON, and drafts in subfolders. A file named on its own must open.
    const found = new Set();
    const list = inputs.flatMap((input) => {
        if (!fs.statSync(input).isDirectory()) return [input];
        const inside = fs
            .readdirSync(input, { recursive: true })
            .filter((f) => f.toLowerCase().endsWith(".json"))
            .sort()
            .map((f) => path.join(input, f))
            .filter((f) => fs.statSync(f).isFile());
        for (const f of inside) found.add(f);
        return inside;
    });
    if (!list.length) throw Error("No JSON files found.");
    const failed = (file, err) => Error(file + " · " + err.message);
    const read = list.flatMap((file) => {
        try {
            const bytes = fs.readFileSync(file);
            try {
                return { file, ...files.open(bytes, M.readable) };
            } catch (err) {
                // A plan is a draft whose code still has to be extracted.
                if (!("plan" in err)) throw err;
                return { file, kind: "plan", data: JSON.parse(files.decode(bytes)) };
            }
        } catch (err) {
            if (err.unrelated && found.has(file)) return skip(file, "not a draft, plan or backup") ?? [];
            throw failed(file, err);
        }
    });
    if (!read.length) throw Error("No drafts, plans or project backups found.");
    const drafted = new Set(read.filter((x) => x.kind === "draft").map((x) => x.data.project));
    const opened = read.map(({ file, kind, data }) => {
        try {
            if (kind === "collection") throw Error("This is already a collection.");
            if (kind !== "plan") return { file, kind, data };
            if (source) return { file, plan: true, kind: "draft", data: JSON.parse(extract(data, source)) };
            if (drafted.has(data.project)) return skip(file, "its draft is here too");
            throw Error("This is a plan. Add --source with the folder that holds its code.");
        } catch (err) {
            throw failed(file, err);
        }
    });
    // A plan extracted just now is never older than the draft beside it.
    const planned = new Set(opened.filter((x) => x?.plan).map((x) => x.data.project));
    return C.pack(
        name,
        opened.filter(
            (x) =>
                x &&
                (x.plan ||
                    x.kind !== "draft" ||
                    !planned.has(x.data.project) ||
                    skip(x.file, "extracted again from its plan")),
        ),
    );
}
module.exports = collect;
if (require.main === module)
    try {
        const args = process.argv.slice(2);
        const take = (flag) => {
            const i = args.indexOf(flag);
            return i < 0 ? undefined : args.splice(i, 2)[1];
        };
        const source = take("--source"),
            out = take("--out");
        const [name, ...inputs] = args;
        if (!out || !inputs.length || args.some((a) => a.startsWith("--"))) throw Error(usage);
        const data = collect(name, inputs, source, (file, why) =>
            console.log("Skipped " + file + " · " + why),
        );
        fs.writeFileSync(out, JSON.stringify(data), { flag: "wx" });
        console.log(out + " · " + data.suites.length + (data.suites.length === 1 ? " suite" : " suites"));
    } catch (e) {
        console.error(e.code === "EEXIST" ? "Choose a new output path. " + e.path + " already exists." : e.message);
        process.exitCode = 1;
    }
