// Combine a folder of plans, drafts or project backups into one collection file.
const fs = require("node:fs"),
    path = require("node:path");
const schema = require("./review.schema.json");
const files = require("./src/files.js");
const extract = require("./extract.cjs");
const M = require("./src/model.js")(require("./validate.js"), schema);
const C = require("./src/collection.js")(M);
const usage = 'Usage: node collect.cjs "NAME" FILE_OR_FOLDER... [--source SOURCE_ROOT] --out COLLECTION.json';
function collect(name, inputs, source) {
    const list = inputs.flatMap((input) =>
        fs.statSync(input).isDirectory()
            ? fs
                  .readdirSync(input)
                  .filter((f) => f.toLowerCase().endsWith(".json"))
                  .sort()
                  .map((f) => path.join(input, f))
            : [input],
    );
    if (!list.length) throw Error("No JSON files found.");
    const opened = list.map((file) => {
        try {
            const bytes = fs.readFileSync(file);
            const data = JSON.parse(files.decode(bytes));
            const isPlan =
                data?.format === "procedure-review/1" &&
                data.tests?.every((t) => t?.excerpts?.every((e) => e && !("text" in e)));
            if (isPlan && source) return { file, kind: "draft", data: JSON.parse(extract(data, source)) };
            if (isPlan) throw Error("This is a plan. Add --source with the folder that holds its code.");
            const review = files.open(bytes);
            if (review.kind === "collection") throw Error("This is already a collection.");
            return { file, ...review };
        } catch (err) {
            throw Error(file + " · " + err.message);
        }
    });
    return C.pack(name, opened);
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
        const data = collect(name, inputs, source);
        fs.writeFileSync(out, JSON.stringify(data), { flag: "wx" });
        console.log(out + " · " + data.suites.length + (data.suites.length === 1 ? " suite" : " suites"));
    } catch (e) {
        console.error(e.code === "EEXIST" ? "Choose a new output path. " + e.path + " already exists." : e.message);
        process.exitCode = 1;
    }
