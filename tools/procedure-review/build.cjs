const fs = require("node:fs");
const path = require("node:path");
const crypto = require("node:crypto");
const extract = require("./extract.cjs");
const read = (file) => fs.readFileSync(path.join(__dirname, file), "utf8");
function build(dir) {
    const example = extract(JSON.parse(read("example.plan.json")), path.join(__dirname, "fixtures"));
    const embed = (value) => JSON.stringify(value).replaceAll("<", "\\u003c");
    const prelude =
        "const example=" +
        embed(JSON.parse(example)) +
        ",schema=" +
        embed(require("./review.schema.json")) +
        ";";
    const scripts = [
        "validate.js",
        "src/model.js",
        "src/files.js",
        "src/filenames.js",
        "src/manual.js",
        "src/collection.js",
        "src/xlsx.js",
        "src/storage.js",
        "src/view.js",
        "src/dialogs.js",
        "src/audit.js",
        "src/app.js",
    ];
    const body = "\n'use strict';\n" + prelude + "\n" + scripts.map(read).join("\n;\n") + "\n";
    const hash = crypto.createHash("sha256").update(body.replaceAll("\r\n", "\n")).digest();
    const digest = hash.toString("base64");
    const page = read("src/page.html")
        .replace("__HASH__", digest)
        .replace("__STYLE__", () => read("src/style.css"))
        .replace("__SCRIPT__", () => body);
    // Compare the entire page with the build placeholder still in place.
    const code = crypto.createHash("sha256").update(page.replaceAll("\r\n", "\n")).digest("hex").slice(0, 8);
    const html = page.replace("__BUILD__", code);
    fs.mkdirSync(dir, { recursive: true });
    fs.writeFileSync(path.join(dir, "index.html"), html);
    fs.writeFileSync(path.join(dir, "example.review.json"), example);
}
module.exports = build;
if (require.main === module)
    build(process.argv[2] ?? path.join(__dirname, "../../artifacts/procedure-review"));
