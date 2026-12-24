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
        if (data?.format === "hardwaretest-review-collection/1") return { kind: "collection", data };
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
