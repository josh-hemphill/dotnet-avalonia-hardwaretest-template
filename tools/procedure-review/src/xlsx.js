// Writes a small .xlsx workbook without dependencies. Text is stored as text,
// so a cell that starts with "=" is never treated as a formula.
const workbook = (() => {
    const table = Uint32Array.from({ length: 256 }, (_, n) => {
        for (let k = 0; k < 8; k++) n = n & 1 ? 0xedb88320 ^ (n >>> 1) : n >>> 1;
        return n >>> 0;
    });
    function crc32(bytes) {
        let c = 0xffffffff;
        for (const b of bytes) c = table[(c ^ b) & 255] ^ (c >>> 8);
        return (c ^ 0xffffffff) >>> 0;
    }
    function zip(files) {
        const parts = [],
            directory = [];
        let offset = 0;
        const words = (...pairs) => {
            const out = new DataView(new ArrayBuffer(pairs.reduce((n, [size]) => n + size, 0)));
            let at = 0;
            for (const [size, value] of pairs) {
                if (size === 2) out.setUint16(at, value, true);
                else out.setUint32(at, value, true);
                at += size;
            }
            return new Uint8Array(out.buffer);
        };
        for (const [name, text] of files) {
            const path = new TextEncoder().encode(name),
                body = new TextEncoder().encode(text);
            // Version 2.0, UTF-8 names, stored, fixed 1980-01-01 timestamp.
            const common = [
                [2, 20],
                [2, 0x800],
                [2, 0],
                [2, 0],
                [2, 33],
                [4, crc32(body)],
                [4, body.length],
                [4, body.length],
                [2, path.length],
                [2, 0],
            ];
            const local = words([4, 0x04034b50], ...common);
            directory.push(
                words([4, 0x02014b50], [2, 20], ...common, [2, 0], [2, 0], [2, 0], [4, 0], [4, offset]),
                path,
            );
            parts.push(local, path, body);
            offset += local.length + path.length + body.length;
        }
        const size = directory.reduce((n, x) => n + x.length, 0);
        const end = words(
            [4, 0x06054b50],
            [2, 0],
            [2, 0],
            [2, files.length],
            [2, files.length],
            [4, size],
            [4, offset],
            [2, 0],
        );
        const all = [...parts, ...directory, end];
        const out = new Uint8Array(all.reduce((n, x) => n + x.length, 0));
        let at = 0;
        for (const x of all) {
            out.set(x, at);
            at += x.length;
        }
        return out;
    }
    const limit = 32767,
        cut = " … [shortened, see the project backup]";
    function text(value) {
        let s = String(value).replace(/\r\n?/g, "\n");
        // XML 1.0 cannot hold most control characters or unpaired surrogates.
        s = s.replace(/[\0-\x08\x0b\x0c\x0e-\x1f\ufffe\uffff]/g, "\ufffd").toWellFormed();
        if (s.length > limit) s = s.slice(0, limit - cut.length).toWellFormed() + cut;
        // Excel reads _x000D_ style runs as escapes. Protect literal ones.
        return s
            .replace(/_(?=x[0-9a-f]{4}_)/gi, "_x005F_")
            .replaceAll("&", "&amp;")
            .replaceAll("<", "&lt;")
            .replaceAll(">", "&gt;")
            .replaceAll('"', "&quot;");
    }
    function column(n) {
        let s = "";
        for (n++; n; n = Math.floor((n - 1) / 26)) s = String.fromCharCode(65 + ((n - 1) % 26)) + s;
        return s;
    }
    const styles = { text: 0, head: 1, date: 2, title: 3, percent: 4 };
    function cell(value, ref, head) {
        if (value === null || value === undefined || value === "") return "";
        if (value instanceof Date)
            return `<c r="${ref}" s="${styles.date}"><v>${value.getTime() / 86400000 + 25569}</v></c>`;
        if (typeof value === "number") return `<c r="${ref}" s="${styles.text}"><v>${value}</v></c>`;
        if (typeof value === "object" && "percent" in value)
            return `<c r="${ref}" s="${styles.percent}"><v>${value.percent}</v></c>`;
        const title = typeof value === "object";
        return `<c r="${ref}" t="inlineStr" s="${head ? styles.head : title ? styles.title : styles.text}"><is><t xml:space="preserve">${text(title ? value.title : value)}</t></is></c>`;
    }
    const xml = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>\n';
    const main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    const rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    // `head` is the zero-based row holding column names. It is filterable, and frozen
    // when it comes first. Rows above it are labels whose text spans the sheet.
    function sheet({ rows, widths, head = 0 }) {
        const last = column(rows[head].length - 1);
        const span = widths.slice(1).reduce((n, w) => n + w, 0);
        const wide = rows.slice(0, head).flatMap((r, i) => (r.length === 2 ? [i] : []));
        // Excel does not size merged rows by itself. Estimate, up to its 409 point limit.
        const height = (r) => {
            const lines = String(r[1])
                .split("\n")
                .reduce((n, s) => n + Math.max(1, Math.ceil(s.length / span)), 0);
            return Math.min(409, lines * 15 + 2);
        };
        const body = rows
            .map(
                (r, i) =>
                    `<row r="${i + 1}"${wide.includes(i) ? ` ht="${height(r)}" customHeight="1"` : ""}>${r.map((v, c) => cell(v, column(c) + (i + 1), i === head)).join("")}</row>`,
            )
            .join("");
        const range = `A${head + 1}:${last}${rows.length}`;
        const pane = head
            ? ""
            : '<pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/>';
        const merged = wide.length
            ? `<mergeCells count="${wide.length}">${wide.map((i) => `<mergeCell ref="B${i + 1}:${last}${i + 1}"/>`).join("")}</mergeCells>`
            : "";
        return `${xml}<worksheet xmlns="${main}"><sheetViews><sheetView workbookViewId="0">${pane}</sheetView></sheetViews><cols>${widths
            .map((w, i) => `<col min="${i + 1}" max="${i + 1}" width="${w}" customWidth="1"/>`)
            .join("")}</cols><sheetData>${body}</sheetData><autoFilter ref="${range}"/>${merged}</worksheet>`;
    }
    const aligned = '<alignment vertical="top" wrapText="1"/>';
    const look = `${xml}<styleSheet xmlns="${main}"><numFmts count="1"><numFmt numFmtId="164" formatCode="yyyy\\-mm\\-dd\\ hh:mm"/></numFmts><fonts count="3"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><color rgb="FFFFFFFF"/><name val="Calibri"/></font><font><b/><sz val="16"/><name val="Calibri"/></font></fonts><fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FF006B60"/></patternFill></fill></fills><borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="5"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0" applyAlignment="1">${aligned}</xf><xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1" applyAlignment="1">${aligned}</xf><xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1" applyAlignment="1">${aligned}</xf><xf numFmtId="0" fontId="2" fillId="0" borderId="0" xfId="0" applyFont="1"/><xf numFmtId="9" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1" applyAlignment="1">${aligned}</xf></cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>`;
    function build(sheets) {
        const type = "application/vnd.openxmlformats-officedocument.spreadsheetml.";
        return zip([
            [
                "[Content_Types].xml",
                `${xml}<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="${type}sheet.main+xml"/><Override PartName="/xl/styles.xml" ContentType="${type}styles+xml"/>${sheets.map((_, i) => `<Override PartName="/xl/worksheets/sheet${i + 1}.xml" ContentType="${type}worksheet+xml"/>`).join("")}</Types>`,
            ],
            [
                "_rels/.rels",
                `${xml}<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="${rel}/officeDocument" Target="xl/workbook.xml"/></Relationships>`,
            ],
            [
                "xl/workbook.xml",
                `${xml}<workbook xmlns="${main}" xmlns:r="${rel}"><sheets>${sheets.map((s, i) => `<sheet name="${text(s.name)}" sheetId="${i + 1}" r:id="rId${i + 1}"/>`).join("")}</sheets></workbook>`,
            ],
            [
                "xl/_rels/workbook.xml.rels",
                `${xml}<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">${sheets.map((_, i) => `<Relationship Id="rId${i + 1}" Type="${rel}/worksheet" Target="worksheets/sheet${i + 1}.xml"/>`).join("")}<Relationship Id="rId${sheets.length + 1}" Type="${rel}/styles" Target="styles.xml"/></Relationships>`,
            ],
            ["xl/styles.xml", look],
            ...sheets.map((s, i) => [`xl/worksheets/sheet${i + 1}.xml`, sheet(s)]),
        ]);
    }
    return { build, crc32 };
})();
if (typeof module !== "undefined") module.exports = workbook;
