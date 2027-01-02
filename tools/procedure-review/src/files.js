// Read a file someone picked, name what it is and explain what to do when it
// cannot be opened. Validation of the contents stays with the model.
const reviewFiles = (() => {
    "use strict";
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
    // A newer record may identify its suite differently. Refuse the
    // whole file before a missing record can turn into a bare rename.
    function checkMarker(format) {
        if (typeof format === "string" && /^(procedure-review|hardwaretest-review(-collection)?)\/([2-9]|\d{2,})$/.test(format))
            throw Error(
                "This file needs a newer version of Procedure Review. Get the current index.html and open it there.",
            );
    }
    function checkFormat(value, readable) {
        checkMarker(value?.format);
        // A positive level names the reader a backup requires. Leave
        // malformed levels to per-suite validation so siblings can load.
        if ((value?.format === "hardwaretest-review/1" || value?.format === "hardwaretest-review-collection/1") &&
            Number.isInteger(value.level) && value.level > 0) readable?.(value);
        // An import stores its draft in the project history. Reject a
        // newer draft before any sibling or collection detail can load.
        // Notes and other free text are never interpreted as records.
        if (value?.format === "hardwaretest-review/1" && Array.isArray(value.events))
            for (const e of value.events)
                if (e?.cmd?.type === "import") checkMarker(e.cmd.data?.format);
    }
    const marked = (value) => typeof value.format === "string" && /^(procedure-review|hardwaretest-review)\//.test(value.format);
    // A summary can contain counts, progress text, paths or comments.
    // A blank or serialized list can still be an unreadable record.
    const count = (n) => (Number.isInteger(n) && n >= 0) || (typeof n === "string" && /^\s*\d+\s*$/.test(n));
    function progress(value) {
        if (typeof value === "string") {
            if (!value.trim()) return false;
            if (!/^\s*[\[{]/.test(value)) return true;
            // A leading tag such as [HV] is common in checklist labels.
            // Distinguish it from serialized or truncated records just
            // as we do for a string occupying the entire cell.
            try {
                JSON.parse(value);
                return false;
            } catch {
                return !truncated(value);
            }
        }
        // Coverage lists and calendar entries can contain plain labels.
        // Empty, structured or JSON-encoded lists can be broken records.
        if (Array.isArray(value)) return value.length > 0 && value.every((x) => typeof x === "string" && progress(x));
        if (!value || typeof value !== "object") return count(value);
        const totals = Object.values(value);
        return totals.length > 0 && totals.every(count);
    }
    const tally = (value) => (Object.hasOwn(value, "tests") || Object.hasOwn(value, "events")) &&
        (!Object.hasOwn(value, "tests") || progress(value.tests)) && (!Object.hasOwn(value, "events") || progress(value.events));
    const descriptions = new Set(["notes", "description", "status", "paths", "checksums", "lengths", "owners", "comments"]);
    // A generator can accompany a list of paths in provenance metadata.
    // Look for a source identity or role from the review schema.
    const sourceFragment = (value) => Array.isArray(value.sources) &&
        (Object.hasOwn(value, "generator") || typeof value.project === "string") &&
        value.sources.some((source) => source && typeof source === "object" &&
            (Object.hasOwn(source, "id") || Object.hasOwn(source, "role")));
    // A damaged list can lose its project or name. Use the same test
    // for a direct cell and its contents inside any number of wrappers.
    const fragment = (value) => sourceFragment(value) ||
        ["tests", "events"].some((key) => Object.hasOwn(value, key) && !progress(value[key]));
    function recordShape(value, declared = false, descriptive = false, entries = []) {
        if (!value || typeof value !== "object") return false;
        if (marked(value)) return true;
        if (!descriptive && sourceFragment(value)) return true;
        // Status and comment lists can contain checklist labels too.
        // Keep empty, structured or encoded lists as potential records.
        if (!declared && !descriptive && tally(value)) return false;
        const list = (key) => descriptive ? Array.isArray(value[key]) && !progress(value[key]) :
            Object.hasOwn(value, key) && !entries.some((entry) => entry.label === key);
        return (typeof value.project === "string" && list("tests")) || (typeof value.name === "string" && list("events"));
    }
    // A dictionary can have literal suite IDs "project" and "tests" or
    // "name" and "events". A serialized cell is not the dictionary's ID.
    function recordCell(item, declared, readable) {
        if (typeof item === "string" && /^\s*\{/.test(item)) {
            try {
                item = JSON.parse(item);
            } catch {
                return false;
            }
        }
        checkFormat(item, readable);
        return recordShape(item, declared) && item;
    }
    // Bracketed comments and revision labels are prose. Only a plausible
    // start of an encoded review is evidence of a truncated record.
    const recordField = (text) => /(?:\{|,)\s*(?:["'](?:format|project|events|tests)["']\s*:|(?:format|project|events|tests)\s*:\s*["'[{])/.test(text);
    const truncated = (text) => /^\s*(?:\[\s*)*(?:\{\s*(?:"|$)|\[\s*(?:$|"\s*[\[{]))/.test(text) ||
        (/^\s*[\[{]/.test(text) && recordField(text));
    // A wrapper cannot be replayed. Every recognizable record can still
    // identify a missing suite, regardless of its position in the array.
    function wrappedRecords(value, readable, declared, descriptive) {
        // The outer key identifies the entry. Scan its contents without
        // interpreting wrapper names or array positions as new entries.
        const pending = [value];
        const records = [];
        const imports = new Set();
        let incomplete = false;
        while (pending.length) {
            const container = pending.pop();
            checkFormat(container, readable);
            if (recordShape(container, declared && container === value, descriptive) ||
                (!descriptive && fragment(container))) {
                if (!imports.has(container)) records.push(container);
                if (marked(container)) continue;
                // An unmarked record may itself be a wrapper. Inspect
                // siblings too, but keep a backup and its own imports
                // together. damagedKeys already reads their project IDs.
                if (Array.isArray(container.events)) for (const e of container.events)
                    if (e?.cmd?.type === "import") imports.add(e.cmd.data);
            }
            for (const key in container) {
                if (!Object.hasOwn(container, key)) continue;
                let part = container[key];
                if (typeof part === "string" && /^\s*(?:\{|\[)/.test(part)) {
                    try {
                        part = JSON.parse(part);
                    } catch {
                        if (truncated(part)) incomplete = true;
                        continue;
                    }
                }
                if (part && typeof part === "object") pending.push(part);
            }
        }
        return records.length || incomplete ? records : undefined;
    }
    function damagedKeys(value) {
        const keys = typeof value?.project === "string" ? [value.project] : [];
        if (Array.isArray(value?.events)) for (const e of value.events)
            if (e?.cmd?.type === "import" && typeof e.cmd.data?.project === "string") keys.push(e.cmd.data.project);
        return keys;
    }
    // A draft or backup says what it is, so it can be found under any field name.
    function content(value, field, readable, entry = false, inTable = false) {
        const payload = ["draft", "project", "backup"].includes(field);
        const source = field === "source";
        const descriptive = descriptions.has(field);
        if (payload && value != null && value !== "" &&
            (typeof value === "number" || typeof value === "boolean" || (typeof value === "string" && !value.trim())))
            return { reserve: true, unsupported: true };
        const serialized = typeof value === "string" && /^\s*(?:\{|\[)/.test(value);
        if (serialized)
            try {
                value = JSON.parse(value);
            } catch {
                if (field === undefined ? truncated(value) : recordField(value)) return { damaged: true };
                return payload || (source && value.trim() === "{") ? { reserve: true, unsupported: true } : null;
            }
        checkFormat(value, readable);
        if (value?.format === "procedure-review/1") return { field: "draft", data: value };
        if (value?.format === "hardwaretest-review/1") return { field: "project", data: value };
        // Separate damaged payloads from ordinary metadata. A missing
        // format marker never authorizes replay, but the entry can still
        // identify a listing by its dictionary key, draft ID or name.
        if (value && typeof value === "object" &&
            (entry || payload || source || serialized || recordShape(value, inTable, descriptive))) {
            const wrapped = wrappedRecords(value, readable, payload || inTable, descriptive);
            // An anonymous fragment reserves its cell, but an empty
            // backup without a history cannot compete with a valid
            // inline draft. Still report the unusable field.
            if (payload && wrapped?.length && wrapped.every((r) =>
                !recordShape(r, true) && !damagedKeys(r).length && !r.events?.length && !r.tests?.length))
                return { reserve: true, unsupported: true };
            if (wrapped) return { damaged: true, data: wrapped, container: value };
            // An unknown object can hold a place without competing with
            // a readable inline record. Lists of source paths are metadata.
            if (payload || (source && value.format && !value.path))
                return { reserve: true, unsupported: Object.hasOwn(value, "events") || Object.hasOwn(value, "tests") };
        }
        return null;
    }
    // Match names however they are spaced or punctuated. A hyphen before a number is a
    // hyphen right after a word, number or closing bracket, and a sign anywhere else and in
    // "1E-3". Signs, symbols and separators inside numbers stay, so "1.5 V", "15 V", "-15 V" and ".5 V"
    // are different. So do two numbers, so "CH 1 & 2" and "CH 1-2" are not "CH 12". The
    // case of a prefix counts where both are common, so "10 mΩ" is not "10 MΩ" and "mΩ range"
    // is not "MΩ range". A mark right before a word can negate it, so "/CS" is not "CS".
    // Only recognize complete symbols. Guessing from word length, capitals or
    // a preceding number would turn "MAP Sensor", "MOSFETs" and "5 MP Camera"
    // into measurements. The same symbols count with and without a quantity.
    const unitSymbol = /^(?:[JHFTNsmglL]|[VAW]p)$/;
    // Match only conventional spellings. For example, MLX90614 is a
    // part number and MSR a reader, while lx and sr are unit symbols.
    const unitName = /^(?:[bB]ar|P[aA]|[rR]ad|sr|mol|cd|Wb|lm|lx|Bq|Gy|Sv|kat|Nm|eV|[tT]orr|[vV]olts?)$/;
    const electrical = /^(?:Ω|ohms?|(?:[VAW]|VA|VAr)(?:h|hrs?|min|ac|dc|rms|pp|pk|peak)?)$/i;
    function prefix(word, scale, unit) {
        // S is siemens, s is seconds. Both can have either prefix.
        if (unit === "S") return scale === "m" ? "millisiemens" : "megasiemens";
        // mhz is shorthand for MHz in IDs. MC and MK are also ordinary
        // model names, so mark the explicit milli form in those pairs.
        if (word === "mHz") return "millihertz";
        if (word === "mC" || word === "mK") return "milli" + unit;
        return scale === "M" && (unitSymbol.test(unit) || unitName.test(unit) || electrical.test(unit)) ? "mega" + unit : word;
    }
    // Limit suspended hyphens to known pairs of title words. A
    // conjunction alone says nothing about polarity (VIN- and VOUT).
    // Keep capitalized pin labels like INPUT- distinct as well.
    const titlePairs = new Map([["over", "under"], ["under", "over"], ["pre", "post"],
        ["post", "pre"], ["input", "output"], ["output", "input"]]);
    function suspended(match, word, next) {
        const partner = titlePairs.get(word.toLowerCase());
        // The second word must actually be a compound, not another
        // pin such as Output- or Output+. Input and output take a
        // joining dash. Prefixes like under also join directly.
        if (!partner || word === word.toUpperCase() || !next.toLowerCase().startsWith(partner)) return match;
        const tail = next.slice(partner.length);
        const compound = /^\p{Pd}\p{L}/u.test(tail) ||
            (partner !== "input" && partner !== "output" && /^\p{L}/u.test(tail));
        return compound ? word : match;
    }
    function polarity(s) {
        if (!/\p{Pd}/u.test(s)) return s;
        return s
            .replace(/(?<![\p{L}\p{N}])(\p{L}+)\p{Pd}(?=\s+(?:and|or|&)\s+(\S+))/giu, suspended)
            // A range starts with a standalone number (CH 1- 4).
            // Digits in P1.0-, AIN[1]- and GPIO_1- belong to the pin
            // even when a measurement follows it.
            .replace(/(?<=^|[\s\p{Ps}])(\d+(?:[.,]\d+)?)\p{Pd}(?=\s+[.,]?\d)/gu, "$1 ")
            // Preserve signs at pin boundaries but not joining dashes
            // such as the one in psu-main.
            .replace(/(?<![\p{L}\p{N}\p{Pe}])\p{Pd}(?=\p{L})/gu, "\u2212")
            .replace(/(?<=[\p{L}\p{N}\p{Pe}])\p{Pd}(?![\p{L}\p{N}\p{Pd}])/gu, "\u2212")
            .replace(/(?<=(?:^|\p{Ps})\s*)\p{Pd}|\p{Pd}(?=\s*(?:$|\p{Pe}))/gu, "\u2212")
            // Spaced dashes normally separate title segments, even after
            // symbols or a closing quote. Math operators, arrows, range
            // marks and opening quotes introduce a value (Trip > - 5 V).
            // A trailing pin sign (VIN+ or VIN−) still ends a label.
            .replace(/(?<=(?:(?![+−])\p{Sm}|\.{2,}|[:;,/@&…\p{Pi}]|(?<=^|[\s\p{Ps}])["'])\s*)\p{Pd}(?=\s+[.,]?\d)/gu, "\u2212")
            .replace(/(?:(?<![\p{L}\p{N}\p{Pe}])|(?<=\d[eE]))\p{Pd}(?=[.,]?\d)/gu, "\u2212");
    }
    // Prefixes change the scale, not the quantity. A voltage beside
    // a current usually describes one rating, not two selected values.
    function quantity(word) {
        if (!word) return;
        const known = (u) => unitSymbol.test(u) || unitName.test(u) || electrical.test(u) ||
            /^(?:Hz|S|siemens|hertz|C|K|[VAW]p|baud|bits?|bytes?|bps)$/i.test(u);
        const unit = known(word) ? word : word.replace(/^(?:mega|milli|[pnuµμmkMGT])/i, "");
        if (!known(unit)) return;
        if (/^volts?$/i.test(unit)) return "v";
        if (unit === "S") return "siemens";
        if (/^[VAW](?:ac|dc|rms|p|pp|pk|peak)$/i.test(unit)) return unit[0].toLowerCase();
        if (/^ohms?$/i.test(unit)) return "ω";
        if (/^hertz$/i.test(unit)) return "hz";
        return unit.toLowerCase();
    }
    // Look at the operands next to the separator. Unrelated numbers
    // elsewhere in a title such as "24 V I/O Module 2" are irrelevant.
    const words = (text) => text.toLowerCase().match(/\p{L}+/gu) ?? [];
    const channelLabel = /^(?:pins?|slots?|terminals?|ch|chan|channels?|ports?|contacts?|ain|aout|din|dout|in|out|gpio|adc|dac|tp)$/;
    const equipmentLabel = /^(?:relays?|connectors?|modules?|bays?)$/;
    // An index can be part of the label (I2C 4, Bank 1 CH 4).
    // Check each possible boundary so a later number in the title
    // doesn't hide the repeated label.
    function repeatsLabel(prefix, right) {
        const label = [];
        for (const [token] of right.toLowerCase().matchAll(/\p{L}+|\d+/gu)) {
            if (/\p{L}/u.test(token)) {
                label.push(token);
                if (label.length > prefix.length) break;
            } else if (label.every((word, i) => word === prefix.at(i - label.length))) return true;
        }
        return false;
    }
    function selectionPair(prefix, ending, separator, right, continuing) {
        const start = /^([\s\p{L}\p{Ps}\p{Pd}\p{Pc}]*)(?:[+−]\s*)?[.,]?\d+(?:[.,]\d+)?/u.exec(right);
        if (!start) return false;
        const channel = channelLabel.test(prefix.at(-1));
        const equipment = equipmentLabel.test(prefix.at(-1));
        const numbered = channel || equipment;
        if (/\p{L}/u.test(start[1])) {
            // A repeated label identifies both operands, even when their
            // suffixes differ (CH1B & CH4C). Look past all indices in
            // P0.1, J1-1 or AIN[1][1] to find the label on the left.
            if (!repeatsLabel(prefix, right)) return false;
            // A tight slash can join model names (RS232/RS485), so
            // only infer signed pins and common channel labels there.
            const tight = separator === "/" && !/\s$/.test(ending) && !/^\s/.test(right);
            return !tight || /[+−]/.test(ending) || numbered;
        }
        const tail = right.slice(start[0].length);
        const index = /^[\s\p{Ps}]*\d+$/u.test(start[0]);
        const terminal = /^\p{L}(?!\p{L})/u;
        const suffix = ending.match(/\p{L}+/gu) ?? [];
        const next = tail.match(/\p{L}+/gu) ?? [];
        const second = quantity(next[0]);
        // Brackets and explicit conjunctions distinguish terminals
        // such as AIN [1]- & [2A] from measurements like AIN1-/5V.
        const bracketed = /\p{Ps}/u.test(start[0]) && /^\p{L}?\p{Pe}/u.test(tail);
        const attached = terminal.test(tail);
        if (/[+−]/.test(ending)) {
            const signed = /^[\p{L}\p{Pe}]*(?:[+−](?![\p{L}\p{N}])|\s*\p{Ps}\s*[+−]\s*\p{Pe})/u.test(tail);
            if (signed || bracketed) return true;
            if (numbered && index && attached && separator === "&") return true;
            return index && !second && (!next.length || numbered);
        }
        // A comma after an equipment number can introduce a rating
        // or configuration (Slot 3, 5V rail or DMM 1, 4-wire ohms).
        // A list in progress can share a unit on its final value.
        const description = !continuing && prefix.length && /[,;]/.test(separator) &&
            !/^(?:voltage|current|resistance|frequency|power|capacitance|temperature)$/.test(prefix.at(-1));
        const first = quantity(suffix[0]);
        if (description && !(bracketed && channel)) {
            const equipmentIndex = !suffix.length || (numbered && terminal.test(ending));
            if (equipmentIndex && /^\p{Pd}\p{L}/u.test(tail)) return false;
            if ((!first || equipmentIndex) && second && next.length > 1) return false;
            if (!suffix.length && second) return channel && attached;
        }
        if (!suffix.length) return true;
        // A trailing test description belongs to the whole list
        // (CH 1A & 4 Gain). Attached terminal letters can themselves
        // be unit symbols, as in Pin 1V & 2A.
        const terminals = terminal.test(ending) && attached;
        // On equipment, unlike pins, mixed quantities describe a rating.
        // A and C can also be terminal letters in the same bank (1A & 2C).
        if (equipment && first && second && first !== second)
            return terminals && /^[ac]$/.test(first) && /^[ac]$/.test(second);
        if (numbered && index && terminal.test(ending) && (attached || !second)) return true;
        // Repeated suffixes can be units, terminal letters or words
        // such as "V DC", "1B" and "2-wire". Match whole words.
        if (suffix.every((word, i) => word.toLowerCase() === next[i]?.toLowerCase())) return true;
        if (suffix.length > 1 && !(suffix.length === 2 && /^(?:ac|dc|rms|p|pp|pk|peak)$/i.test(suffix[1]))) return false;
        if (terminals && prefix.length && (!description || next.length === 1) && (!first || !second)) return true;
        if (second) return first === second;
        return first ? !next.length : terminals;
    }
    // Keep separate selections distinct from a range. A selection may
    // have its own label, brackets and unit. A comma directly before a
    // digit can be a decimal mark, including in a value such as ,5 V.
    function selections(s) {
        if (!/[&;,/]/.test(s)) return s;
        // Mark active-low prefixes before looking for numeric lists.
        // A slash immediately after a label joins two labels (D+/D-).
        // A slash directly between digits can denote a fraction.
        const marked = s.replace(/(?<=^|[\s\p{Ps}\p{Pi}:;,/@&]|(?![+−])\p{Sm}|(?<=^|[\s\p{Ps}])["'])\/(?=\p{L})/gu, "$&\0");
        const parts = marked.split(/([&;]|,(?!\d)|(?<!\d)\/(?!\0)|\/(?![\d\0]))/);
        // A list can omit the label on any subsequent item. Stop
        // inheriting it as soon as a separator ends the list.
        let prefix = [], continuing = false;
        for (let i = 1; i < parts.length; i += 2) {
            const left = parts[i - 1];
            const end = /\d(\D*)$/u.exec(left);
            if (!end) {
                prefix = [];
                continuing = false;
                continue;
            }
            const label = words(left.slice(0, end.index));
            if (label.length) prefix = label;
            continuing = selectionPair(prefix, end[1], parts[i], parts[i + 1], continuing);
            if (continuing) parts[i] = " and ";
            else prefix = [];
        }
        return parts.join("");
    }
    // Compare labels and filenames as rendered. Account for the two micro
    // symbols and spaces used between a quantity and its unit. Keep IDs,
    // references and stored spellings literal.
    const displayedName = (s) => typeof s === "string"
        ? s.toWellFormed().normalize().replaceAll("µ", "μ").replace(/[ \t\u00a0\u202f]+/g, " ") : s;
    const hasName = (names, label) => {
        const key = displayedName(label);
        return names.some((name) => displayedName(name) === key);
    };
    function plain(s) {
        const units = displayedName(s)
            // A separate number marker (Fixture #2) can be omitted from
            // an ID. An attached # is part of a signal name such as CS#.
            .replace(/(?<=\s)#(?=\d)/gu, "")
            // Preserve siemens without reading the S in P.S.U as a unit.
            .replace(/(?<!\p{L})([pnuµμk])S(?!\p{L})/gu, "$1siemens")
            // A bare S needs a separate quantity. I2S, 4S and Phase S
            // are ordinary hardware names, including in lowercase IDs.
            .replace(/((?<![\p{L}\p{N}])\d+[\s._\p{Pd}\p{Ps}]+)S(?![\p{L}\p{N}])/gu, "$1siemens")
            .replace(/(?<!\p{L})([mM])(\p{L}+)/gu, prefix);
        return selections(polarity(units))
            // Mark a sign that ends a token before removing separators.
            // VIN-: 5 V and VIN (-) 5 V name the negative pin, while
            // VIN: -5 V and VIN (-5 V) name a negative measurement.
            .replace(/(?<=[\p{L}\p{N}\p{Pe}])[+−](?![\p{L}\p{N}]|[.,]\d)|[+−](?=\s*(?:$|\p{Pe}))/gu, "$&~")
            .toLowerCase()
            .replace(/(?<![\p{L}\p{N}])[!\\](?=\p{L})/gu, "$&\0")
            .replace(/((?<=\d)[.,:/]|(?<![\p{L}\p{N}])[.,])(?=\d)/gu, "$1\0")
            .replace(/(?<=\d)(?:\s|(?![%#*@]|[.,:/]\0)\p{P})+(?=(?:[.,]\0)?\d)/gu, "~")
            .replace(/\s|(?![%#*@.,:;/]|[!\\]\0)\p{P}|[.,:;/](?!\0)/gu, "")
            .replaceAll("\0", "");
    }
    // A project name may occupy 180 UTF-16 code units, a suite only 160.
    // Never leave half a character for the workbook to replace later.
    const shorten = (name, limit) =>
        name.trim().toWellFormed().slice(0, limit).replace(/[\uD800-\uDBFF]$/, "").trimEnd();
    const suiteLabel = (name) => shorten(name, 160);
    // Replay trims a backup's name. Include the display label when a
    // collection has less room for it than the original project.
    function suiteNames(name) {
        if (typeof name !== "string") return [];
        const full = name.trim();
        return full.length > 160 ? [full, suiteLabel(full)] : [full];
    }
    const copyName = (name, limit) => shorten(name, limit) + " (copy)";
    // The names a file could stand for, most exact first. Only the endings this app and its
    // commands use are dropped, because "DMM.A" can be the name of a suite.
    function stems(file) {
        const names = [file.replace(/\.json$/i, "")];
        for (let short; (short = names.at(-1).replace(/\.(review|draft|plan|project|backup|collection)$/i, "")) !== names.at(-1); )
            names.push(short);
        return names;
    }
    function stem(file, names) {
        const all = stems(file),
            known = new Set(names.map(plain));
        return all.find((n) => known.has(plain(n))) ?? all.at(-1);
    }
    // The name this app gives a file it saves. Signs, symbols and other letters are lost.
    const saved = (name) => name.replace(/[^a-z0-9_-]/gi, "_").slice(0, 90);
    // Browsers append a repeat count before the final extension.
    // Strip it only from the app's project download suffix.
    const downloadName = (file) => file.replace(/(\.project)(?: ?\(\d+\))+(?=\.json$)/i, "$1");
    // What the file name of a backup adds to the name inside it. The name this app saved it
    // under adds nothing. One that differs only in signs or symbols can show a mix-up but never
    // picks the suite, or "+5 V rail" could land in "5 V rail".
    function outer(file, inside, names, suiteIds) {
        // A dictionary key can be a literal suite ID, including the
        // extension. Only interpret other keys as possible filenames.
        if (file && suiteIds?.has(file)) return { label: [file], picks: [file] };
        if (inside) file = downloadName(file);
        const letters = (s) => displayedName(s).toLowerCase().replace(/[^\p{L}\p{N}]/gu, "");
        // The app adds one .project.json suffix. Stripping every known
        // extension first would hide a separate suite named Load.draft
        // in Load.draft.project.json when the project inside is Load.
        const generated = saved(inside);
        if (/\.project\.json$/i.test(file) && file.slice(0, -".project.json".length) === generated)
            return { label: [], picks: [] };
        const label = [stem(file, names)];
        // Older manifests use the saved project name as a reference
        // even without the download suffix. Preserve that binding unless
        // sanitizing the name produced a different listed label. A loose
        // file has no such binding and must keep its label for warnings.
        if (suiteIds && label[0] === generated && (inside === generated || !hasName(names, generated)))
            return { label: [], picks: [] };
        const same = [inside, generated].map(letters).includes(letters(label[0]));
        return { label, picks: same ? [] : label };
    }
    // The suites a list of names could mean. Exact spelling wins over a similar one.
    function similar(suites, names, reference) {
        const exact = suites.filter((s) => hasName(names, s.name) || (reference && reference === s.id));
        const wanted = names.map(plain);
        return exact.length ? exact : suites.filter((s) => typeof s.name === "string" && wanted.includes(plain(s.name)));
    }
    // The same among a part of the suites. When another one has the exact name, a similar name
    // is not a match, or a review would land beside the suite it was made for.
    function closest(suites, among, names) {
        const found = similar(among, names);
        const exact = (s) => hasName(names, s.name);
        return found.some(exact) || !suites.some(exact) ? found : [];
    }
    // A long project name can warn of a mix-up with its shorter suite
    // label. A shared prefix alone must never select a destination.
    const contentMatches = (suites, names) => similar(suites, names.flatMap((name) =>
        name.length > 160 ? [name, suiteLabel(name)] : [name]));
    // The two suites that a file name and the contents fit, when they are not the same one.
    const apart = (filed, meant) =>
        filed.length && meant.length && !filed.some((s) => meant.some((m) => m === s || (s.id && m.id === s.id)))
            ? { filed: filed[0].name, meant: meant[0].name }
            : undefined;
    // Collection files written by hand or by an agent may keep the drafts somewhere
    // else. Move each one to its suite, and mark any suite whose data is unreadable.
    function arrange(data, readable) {
        // A malformed manifest belongs to collection validation. Do not
        // assign loose entries to invalid rows before that check.
        if (!Array.isArray(data.suites) || data.suites.some((s) => !s || typeof s !== "object" || Array.isArray(s)))
            return data;
        const known = ["format", "level", "id", "edited", "name", "auditor", "summary", "suites"];
        // An embedded review identifies itself by format in any field.
        // Only fields that identify an entry can redirect it by string.
        const referenceFields = new Set(["draft", "project", "backup", "source", "file", "entry", "reference", "ref",
            "draftId", "projectId", "draftFile", "backupFile", "projectFile"]);
        const unsupported = [];
        const suites = data.suites.map((s) => {
            // Collection validation trims each display name. Match that
            // same name here so padding cannot bypass a damaged entry.
            const name = typeof s.name === "string" ? s.name.trim() : s.name;
            const kept = { id: s.id, name };
            // Names and IDs are metadata even when the label is JSON.
            if (s.needsDraft === true) kept.needsDraft = true;
            const fields = Object.keys(s).filter((k) => !Object.hasOwn(kept, k));
            const skipped = [];
            const found = fields.flatMap((k) => {
                const value = content(s[k], k, readable, true);
                if (value?.reserve) {
                    kept.unreadReference = true;
                    if (value.unsupported) skipped.push(k);
                    return [];
                }
                return value ? [{ k, ...value }] : [];
            });
            // Choosing one would lose the other, which can hold somebody's decisions.
            if (found.length > 1) return {
                ...kept, unread: found.map((x) => x.k), several: true,
                // The rejected entries can still identify a separately
                // listed review whose name must not change.
                rejected: found.filter((x) => !x.damaged).map(({ field, data }) => ({ [field]: data })),
            };
            if (found[0]?.damaged) {
                kept.unreadReference = true;
                kept.unreadKeys = [found[0].data].flat().flatMap(damagedKeys);
            } else if (found.length) {
                // A scalar flag is not a second draft. Report the field
                // while keeping the one readable record available.
                for (const k of skipped) if (typeof name === "string") unsupported.push(name + " · " + k);
                return { id: s.id, name, [found[0].field]: found[0].data };
            }
            const unread = fields.filter((k) => s[k] !== null && s[k] !== "");
            // Keep each hint aligned with the field it came from so a
            // recognized reference cannot clear an unrelated warning.
            const hints = unread.map((k) => referenceFields.has(k) && typeof s[k] === "string" ? s[k] : "");
            return unread.length ? { ...kept, unread, ...(hints.some(Boolean) && { hints }) } : kept;
        });
        const references = new Set(suites.flatMap((s) => s.hints ?? []).filter(Boolean));
        const suiteIds = new Set(suites.filter((s) => !s.draft && !s.project && !s.several).map((s) => s.id));
        const literalKeys = new Set([...references, ...suiteIds]);
        const listedNames = new Set(suites.map((s) => displayedName(s.name)).filter(Boolean));
        const listedName = (key) => listedNames.has(displayedName(key));
        const isListed = (key) => literalKeys.has(key) || listedName(key);
        // Keep the diagnostic with the damaged record. A matching listing
        // reports it there, otherwise it still belongs in Not loaded.
        const damage = [], damagedLabels = new Map(), damagedIds = new Map(), damagedNames = new Map();
        const remember = (label, data, location, hintOnly = false) => {
            const records = Array.isArray(data) ? data : [data];
            const value = records.length === 1 ? records[0] : undefined;
            const file = [label, value?.name, value?.project, location].find((s) => typeof s === "string" && s.trim());
            const item = { label, file, location, keys: records.flatMap(damagedKeys), slots: [] };
            // Only a hint for a previously paired manual project. Never
            // replay the damaged history or attach it to a new listing.
            if (typeof value?.name === "string" && Array.isArray(value.events) && value.events.length &&
                value.events[0]?.cmd?.type !== "import" && value.events.every((e) => e?.cmd?.type))
                item.manual = { name: value.name, events: value.events };
            if (!hintOnly) damage.push(item);
            const labels = label ? [label, ...stems(label)] : [];
            const names = records.flatMap((record) => suiteNames(record?.name));
            // A hint for the whole table cannot replace the diagnostic
            // from a specific cell that identified the same suite.
            const index = (map, keys) => {
                for (const key of keys) if (key && (!hintOnly || !map.has(key))) map.set(key, item);
            };
            index(damagedLabels, labels);
            index(damagedIds, item.keys);
            // Match display names as place() would, without broadening
            // the literal ID and reference lookups above.
            index(damagedNames, [...labels, ...item.keys, ...names].map(displayedName));
            return labels.some(isListed) || item.keys.some(isListed) || names.some(listedName);
        };
        const tables = new Set(["entries", "drafts", "projects", "backups", "files", "records"]);
        const damagedTables = new Set();
        // A reference already naming a top-level entry tells us nothing
        // about a property with the same spelling inside another entry.
        const cellReference = (key) => references.has(key) && (known.includes(key) || !Object.hasOwn(data, key));
        // A separate, directly identified record can account for a
        // table's own name when one of its two listed cells is blank.
        let supplied;
        function suppliedSeparately(field) {
            if (supplied) return supplied.has(field);
            supplied = new Set();
            for (const key of tables) {
                const table = data[key];
                if (!table || typeof table !== "object" || marked(table)) continue;
                for (const item of Object.values(table)) {
                    const record = recordCell(item, false, readable);
                    if (record && marked(record)) for (const id of damagedKeys(record)) supplied.add(id);
                }
            }
            return supplied.has(field);
        }
        // A custom field that names a suite can also be the name of a
        // table. Resolve the evidence for the whole container before
        // place() chooses any destination. One arbitrary wrapper key or
        // one draft resembling a different suite is insufficient.
        function customTable(field, value) {
            const array = Array.isArray(value);
            // A path, count or note alongside a wrapped draft is not
            // evidence of another entry, even if its key is a suite ID.
            const cells = Object.entries(value).map(([key, item]) => ({ key, item, kind: cell(item, true) }))
                .filter(({ kind }) => kind !== "metadata");
            const referring = suites.filter((s) => s.hints?.includes(field));
            const listed = suites.filter((s) => suiteIds.has(s.id) && typeof s.name === "string");
            const names = new Map(listed.map((s) => [s, plain(s.name)]));
            const keyed = new Set(), identified = new Set(), placeholders = new Set();
            // Two listings explicitly sharing this source can account
            // for a blank sibling by its entry key or display filename.
            const shared = referring.length > 1 && cells.filter(({ key, kind }) => kind !== "empty" ||
                (!array && [key, ...stems(key)].some((label) =>
                    referring.some((s) => s.id === label || hasName([label], s.name))))).length > 1;
            let hasRecord = false;
            for (const { key, item, kind } of cells) {
                // Two distinct entry keys identify a table even when
                // both records are truncated or look like field names.
                const labels = array ? [] : [key, ...stems(key)];
                const hint = labels.find(cellReference);
                const slot = labels.find((label) => suiteIds.has(label)) ??
                    (hint && listed.find((s) => s.hints?.includes(hint))?.id);
                if (slot) {
                    placeholders.add(slot);
                    if (kind !== "empty") keyed.add(slot);
                }
                if (keyed.size > 1) return true;

                const record = recordCell(item, false, readable);
                if (!record) continue;
                hasRecord = true;
                if (shared) return true;
                const ids = damagedKeys(record);
                // A dictionary key and an independent project ID can
                // identify the same suite even in a one-record table.
                if (slot && marked(record) && ids.includes(slot)) return true;
                const inside = [...ids, ...suiteNames(record.name)].map(plain);
                // A manifest may name the project independently of
                // both the suite ID and its display name.
                const hints = ids.filter(cellReference);
                const matches = listed.filter((s) => ids.includes(s.id) || inside.includes(names.get(s)) ||
                    hints.some((id) => s.hints?.includes(id)));
                // A single record needs corroboration from the suite
                // pointing at this source, including for a one-item list.
                const consistent = array || labels.some((label) => inside.includes(plain(label)));
                if (referring.some((s) => labels.includes(s.id) || (consistent && matches.includes(s)))) return true;
                if (matches.length === 1) identified.add(matches[0]);
                if (identified.size > 1) return true;
            }
            // Blank entries can identify a broken table, but a zero
            // count or flag cannot authorize loading a wrapped record.
            return placeholders.size > 1 && (!hasRecord || (!referring.length && suppliedSeparately(field)));
        }
        function entryTable(field, value, literal) {
            if (!value || typeof value !== "object" || marked(value)) return false;
            if (literal && !tables.has(field)) return customTable(field, value);
            if (Array.isArray(value)) return false;
            if (!recordShape(value)) return tables.has(field);
            if (Object.values(value).some((item) => recordCell(item, tables.has(field) && field !== "files", readable))) return true;
            if (descriptions.has(field)) return false;
            // A lone unmarked backup can also occur under "entries".
            // Preserve its own name and imported IDs if no key is used.
            return Object.keys(value).some((key) => isListed(key) || stems(key).some(isListed));
        }
        // Classify values that did not identify themselves as complete records.
        // A bare suite ID is also a common key for counts, owners and paths.
        // Reserve blank cells only when the table gives no descriptive context.
        function summary(item) {
            if (Object.hasOwn(item, "format")) return false;
            if (Object.hasOwn(item, "tests") || Object.hasOwn(item, "events")) return tally(item);
            return typeof item.project === "string" &&
                ["owner", "name", "author", "revision", "path"].some((key) => typeof item[key] === "string");
        }
        function cell(item, checkNested = false) {
            if (typeof item === "string" && /^\s*[\[{]/.test(item)) {
                try {
                    item = JSON.parse(item);
                } catch {
                    return truncated(item) ? "damaged" : "metadata";
                }
            }
            if (item == null) return "empty";
            if (typeof item === "string") return item.trim() ? "metadata" : "empty";
            if (typeof item !== "object") return typeof item === "number" && item !== 0 ? "metadata" : "empty";
            if (!Object.keys(item).length) return "empty";
            // Before identifying a table, require an actual record or
            // evidence of one inside a wrapper. File metadata can also
            // have a format or project field. Once the table is known,
            // even isolated record fields can indicate a damaged cell.
            if (checkNested && content(item, undefined, readable, true)) return "damaged";
            if (fragment(item)) return "damaged";
            if (checkNested) return "metadata";
            if (summary(item)) return "metadata";
            if (["project", "tests", "events", "format"].some((k) => Object.hasOwn(item, k)))
                return "damaged";
            return "metadata";
        }
        const blanks = new Map(), blankNames = new Map();
        const loose = Object.entries(data)
            .filter(([k]) => !known.includes(k))
            .flatMap(([field, v]) => {
                const literal = literalKeys.has(field) && (!descriptions.has(field) || references.has(field));
                const table = entryTable(field, v, literal);
                if (table) checkFormat(v, readable);
                const context = literal ? undefined : descriptions.has(field) ? field : "";
                const single = table ? null : content(v, context, readable, literal && !tables.has(field));
                if (single?.damaged) {
                    remember(field, single.data);
                    // A lone cell can still be an unsupported wrapper.
                    // Never load it as a table on its key alone, but
                    // protect both possible listings from a name match.
                    // Use the decoded dictionary. Its labels can name
                    // the suite by display name or filename as well as ID.
                    if (single.container && !Array.isArray(single.container))
                        for (const [key, item] of Object.entries(single.container)) {
                            const labels = [key, ...stems(key)].filter((k) => suiteIds.has(k) || listedName(k) || cellReference(k));
                            if (!labels.length) continue;
                            const kind = cell(item, true), location = field + "[" + key + "]";
                            if (kind === "damaged") remember(key, undefined, location, true);
                            if (kind === "empty") for (const label of labels) {
                                blanks.set(label, location);
                                blankNames.set(displayedName(label), location);
                            }
                        }
                    return [];
                }
                // Top-level keys are literal references, never guessed filenames.
                if (single) return [{ label: "", entryKey: field, ...single }];
                if (literal && !table && (!tables.has(field) || !v || typeof v !== "object" || !Object.keys(v).length)) {
                    // A filename beside a wrapped draft does not turn that
                    // draft into a separate loose record keyed by "data".
                    const kind = cell(v);
                    if (kind !== "metadata" || (references.has(field) && typeof v !== "object")) {
                        remember(field, v);
                        return [];
                    }
                }
                if (!v || typeof v !== "object") return [];
                // Numeric dictionary keys can be suite IDs. Only an array
                // index has no meaning as a label.
                const unknown = [];
                let unassignedDamage = false;
                const entries = Object.entries(v).flatMap(([key, item]) => {
                    const label = Array.isArray(v) ? "" : key;
                    // A status or comment may start with brackets or include
                    // a test count. Only actual records in those tables can
                    // identify a review, including damaged and wrapped ones.
                    const descriptive = descriptions.has(field);
                    const entry = content(item, descriptive ? field : undefined, readable, true,
                        !descriptive && (table || tables.has(field)) && field !== "files");
                    if (entry?.damaged) {
                        const matched = remember(label, entry.data, field + "[" + key + "]");
                        if (!matched) unassignedDamage = true;
                    } else if (entry) return [{ label, ...entry }];
                    else if (!descriptive) unknown.push({ label, item, kind: cell(item), location: field + "[" + key + "]" });
                    return [];
                });
                // Older manifests can use a table of paths instead of
                // payloads. A status table can also be keyed by suite ID.
                const container = entries.length || table || tables.has(field);
                // A listing called "tests" can make a damaged draft look
                // like a table. A real record in that cell settles the
                // ambiguity in favor of the table.
                // A standard table name can itself be the destination
                // of a draft. Do not split an anonymous fragment into
                // metadata fields when no readable cell explains it.
                const outerRecord = table && ((literal && !entries.length && fragment(v)) ||
                    (recordShape(v, tables.has(field) && (literal || field !== "files"), descriptions.has(field), entries) &&
                        (literal || damagedKeys(v).some(isListed) || suiteNames(v.name).some(isListed))));
                if (outerRecord) remember(field, v, field, true);
                const metadata = unknown.some((x) => x.kind === "metadata") && !unknown.some((x) => x.kind === "damaged");
                for (const { label, item, kind, location } of unknown) {
                    const keys = label ? [label, ...stems(label)] : [];
                    // The outer diagnostic already covers its other
                    // fields, such as the generator and source list.
                    if (outerRecord && !entries.length && !keys.some(isListed)) continue;
                    const referenced = keys.some((k) => references.has(k));
                    if (!container) {
                        if (!keys.some((k) => literalKeys.has(k))) continue;
                        if (!referenced && (kind === "metadata" || (kind === "empty" && metadata))) continue;
                    }
                    if (!referenced && typeof item === "string" && /^[^{}\r\n]+\.json$/i.test(item.trim())) continue;
                    // A files table may describe the source tree. A file
                    // digest or path alone is not a failed review import.
                    if (!referenced && field === "files" && label && kind === "metadata" && typeof item === "object" &&
                        ["sha256", "path", "size", "revision"].some((k) => Object.hasOwn(item, k))) continue;
                    const matched = remember(label, undefined, location);
                    if (!matched && kind !== "metadata") unassignedDamage = true;
                }
                // Only unexplained damage can belong to the table key
                // itself. A broken sibling already has its own listing.
                if (literal && !outerRecord && !entries.some((x) => x.label === field)) {
                    if (!container && references.has(field)) remember(field, v);
                    else if (unassignedDamage && entries.length) damagedTables.add(field);
                    else if (unassignedDamage && !entries.length) remember(field, undefined, field, true);
                }
                if (literal) for (const entry of entries) entry.sourceTable = field;
                return entries;
            });
        // A broken value can have lost even its format marker. A row
        // pointing at that key must not take another review by name.
        const damaged = (key) => damagedLabels.get(key) ?? damagedIds.get(key);
        for (const s of suites) {
            if (s.draft || s.project || s.several) continue;
            // Use the same precedence as place, even if both records are broken.
            const name = displayedName(s.name);
            const blank = blanks.get(s.id) ?? s.hints?.map((hint) => blanks.get(hint)).find(Boolean) ?? blankNames.get(name);
            const item = damaged(s.id) ?? s.hints?.map(damaged).find(Boolean) ?? damaged(s.name) ?? damagedNames.get(name);
            if (!item) {
                // An independent draft can resolve a blank. Keep the
                // reservation for backups even if they arrive later.
                if (blank) {
                    s.needsDraft = true;
                    s.unreadBlank = blank;
                }
                // Unassigned damage is weaker than a specific broken
                // cell. Try healthy entries from the named table first.
                const field = damagedTables.has(s.id) ? s.id : s.hints?.find((hint) => damagedTables.has(hint));
                if (field) s.unreadTable = field;
                continue;
            }
            const location = item.location || item.label || s.id;
            s.unread ??= [];
            if (!s.unread.includes(location)) s.unread.push(location);
            s.unreadReference = true;
            if (item.label) s.unreadLabel = item.label;
            if (item.keys.length) s.unreadKeys = item.keys;
            if (item.manual) s.unreadManual = item.manual;
            item.slots.push(s);
        }
        const metadata = Object.fromEntries(known.map((k) => [k, data[k]]));
        const placed = place(suites, loose);
        const unreadEntries = damage.filter((item) => !item.slots.some((s) => s.unread)).map((item) => item.file);
        for (const field of unsupported) unreadEntries.push(field);
        return { ...metadata, ...placed, ...(unreadEntries.length && { unreadEntries }) };
    }
    // File parsing cannot replay a backup. If an invalid entry left a
    // tie, repeat the same matching rules for the readable candidates.
    // Keep the rejected payloads for diagnostics and rename protection.
    function retryLoose(data, loads, manualConflicts, returningEntry) {
        // Even a placed entry can have lost its exact ID to a tie and
        // fallen back to a name. Start from the original labels and hints.
        if (!data.unplaced?.length && !data.suites.some((s) => s.looseFile !== undefined || s.looseBackup)) return data;
        const contested = manualConflicts();
        let retry = contested.size > 0;
        const valid = [], invalid = [], suites = [];
        const rows = [...data.suites, ...(data.unplaced ?? [])];
        for (const [i, s] of rows.entries()) {
            if (s.looseFile === undefined && !s.looseBackup) {
                suites.push({ ...s });
                continue;
            }
            const slot = !s.loose && s.id && { id: s.id, name: s.name, ...s.beforePlacement };
            if (slot) suites.push(slot);
            const field = s.project ? "project" : "draft";
            const readable = loads({ kind: s.project ? "backup" : "draft", data: s[field] });
            const entry = { field, data: s[field], label: s.looseFile ?? s.backupFile ?? "", entryKey: s.entryKey,
                sourceTable: s.sourceTable };
            if (slot && readable && returningEntry(s)) {
                entry.skipGap = slot;
                retry = true;
            }
            if (contested.has(s)) entry.contested = true;
            if (readable) valid.push(entry);
            else invalid.push({ s, slot, entry, index: i - data.suites.length });
        }
        if ((!invalid.length && !retry) || (!valid.length && invalid.length === 1)) return data;
        const { clashes = [], unplaced = [] } = place(suites, valid, invalid.map((x) => x.entry));
        for (const { s, slot, index } of invalid) {
            if (index >= 0) {
                unplaced.push(s);
                clashes.push(data.clashes[index]);
            } else if (s.loose) suites.push(s);
            // Restore the original row without carrying temporary unread
            // flags into the checks for a previously accepted pairing.
            else if (!slot.draft && !slot.project) suites[suites.indexOf(slot)] = s;
            else suites.push({ ...s, id: crypto.randomUUID(), loose: true, looseFile: s.looseFile ?? s.backupFile ?? "" });
        }
        return { ...data, suites, clashes, unplaced };
    }
    function place(suites, loose, invalid = []) {
        // IDs identify projects and explicit references. They are never
        // alternate spellings of a suite name (e.g. 5-V-rail for +5 V rail).
        const listed = suites.flatMap((s) => [s.id, s.name].filter((n) => typeof n === "string"));
        const listedIds = new Set(suites.map((s) => s.id));
        for (const x of [...loose, ...invalid]) {
            x.key = x.data.project;
            if (x.field === "project") {
                const keys = Array.isArray(x.data.events) ? x.data.events
                    .filter((e) => e?.cmd?.type === "import").map((e) => e.cmd.data?.project) : [];
                // A collector may list a backup by a later draft ID.
                // Keep its primary key unless just one listed ID fits.
                x.keys = new Set(keys.filter((k) => typeof k === "string"));
                const matching = [...x.keys].filter((k) => listedIds.has(k));
                x.key = matching.length === 1 ? matching[0] : keys[0];
            }
            const backup = x.field === "project" && typeof x.data.name === "string";
            const { label, picks } = outer(x.label, backup ? x.data.name : "", listed, listedIds);
            x.file = label[0] ?? "";
            x.inside = backup ? suiteNames(x.data.name).filter(Boolean) : [x.key].filter((n) => typeof n === "string" && n);
            x.reference = x.file && picks[0];
            x.names = x.reference ? [...x.inside, x.reference] : x.inside;
        }
        // Settle every exact match before a similar name can take its suite. When a
        // draft could belong to several suites, or several drafts to one, list the
        // draft on its own instead of guessing.
        // A generated filename is not evidence of a suite name, but
        // its literal dictionary key can still be explicitly referenced.
        const pointsTo = (hint, x) => hint && (hint === x.key || x.keys?.has(hint) || hint === x.label || hint === x.entryKey);
        const referenced = (s, x) => s.hints?.some((hint) => pointsTo(hint, x));
        const exact = (s, x) =>
            hasName(x.names, s.name) || (x.reference && s.id === x.reference) || referenced(s, x);
        function conflict(among, x) {
            if (!x.file) return;
            const filed = similar(among, [x.file], x.reference);
            const meant = contentMatches(among, x.inside);
            const clash = apart(filed, meant);
            // The diagnostic names one example per side. Reserve every
            // candidate, or a tie could be broken by the order of the rows.
            if (clash) return { clash, affected: new Set([...filed, ...meant].map((s) => displayedName(s.name))) };
        }
        const byId = (s, x) => typeof x.key === "string" && s.id === x.key;
        const byLabel = (s, x) => (x.label || x.entryKey) === s.id;
        // Not when the exact name is taken, as in `closest`.
        const bySimilarity = (s, x) => !suites.some((o) => exact(o, x)) &&
            typeof s.name === "string" && x.names.map(plain).includes(plain(s.name));
        // A damaged entry can lose a tie to a readable one. Do not
        // release its ID or reference to a weaker name match, though.
        const reserved = new Set();
        const pending = new Set(invalid);
        const clashes = [], unplaced = [];
        // Only an explicit reference gives the table priority. A suite ID
        // like "backups" can also be a table name. Keep that association
        // for unassigned damage below, without preferring its namesakes.
        const fromTable = (s, x) => x.sourceTable && s.hints?.includes(x.sourceTable);
        const tableName = (s, x) => fromTable(s, x) && exact(s, x);
        const tableSimilar = (s, x) => fromTable(s, x) && bySimilarity(s, x);
        const tableMatches = [...loose, ...invalid].some((x) => x.sourceTable) ? [tableName, tableSimilar] : [];
        const byName = [...tableMatches, exact, bySimilarity];
        for (const matches of [byId, byLabel, referenced, ...byName]) {
            // Only explicit matches outrank a duplicate refusal. The
            // source table itself can also contain a signed namesake.
            if (matches === byName[0]) {
                // A duplicate may already be inline or placed by ID.
                // Count those keys without counting an entry twice.
                const assigned = new Set(suites.flatMap((s) => damagedKeys(s.draft ?? s.project)));
                const groups = new Map();
                for (const x of loose) {
                    if (x.placed) continue;
                    for (const key of x.keys ?? [x.key]) {
                        if (typeof key !== "string" || !key) continue;
                        if (!groups.has(key)) groups.set(key, []);
                        groups.get(key).push(x);
                    }
                }
                const disputed = new Set(loose.filter((x) => x.contested).flatMap((x) => x.names));
                for (const [key, group] of groups)
                    if (group.length > 1 || assigned.has(key))
                        for (const x of group) for (const name of x.names) disputed.add(name);
                for (const name of disputed)
                    for (const s of similar(suites, [name]))
                        if (!s.draft && !s.project) s.needsDraft = true;
            }
            // Give the table's own entries the first chance to match.
            // Before considering outside namesakes, protect any gaps
            // left by damage found during either parsing or replay.
            if (matches === exact) {
                const damaged = new Set([...pending].map((x) => x.sourceTable).filter(Boolean));
                for (const s of suites) {
                    if (s.draft || s.project || s.several) continue;
                    const field = s.unreadTable ?? (damaged.has(s.id) ? s.id : s.hints?.find((hint) => damaged.has(hint)));
                    if (!field) continue;
                    reserved.add(s);
                    s.unread ??= [];
                    if (!s.unread.includes(field)) s.unread.push(field);
                }
            }
            const free = suites.filter((s) => !s.draft && !s.project && !s.several && !reserved.has(s));
            // A file name that fits one suite around contents that fit another says nothing.
            // Only a suite whose own ID is the project ID settles it.
            for (const x of matches === byId ? [] : loose.filter((x) => !x.placed && x.file)) {
                // A suite that already has its draft can be the one the contents fit.
                const found = conflict(free, x) ?? conflict(suites, x);
                if (!found) continue;
                for (const s of free)
                    if (found.affected.has(displayedName(s.name))) s.needsDraft = true;
                clashes.push({ file: x.label, ...found.clash });
                // A stored project ID or review history can still settle
                // this when the receiving collection is known.
                unplaced.push({ looseFile: x.label, [x.field]: x.data, ...(x.sourceTable && { sourceTable: x.sourceTable }) });
                x.placed = true;
            }
            const pairs = loose
                .filter((x) => !x.placed)
                .flatMap((x) => free.filter((s) => matches(s, x) &&
                    (x.skipGap !== s || !byName.includes(matches)) &&
                    (!s.needsDraft || x.field === "draft" || !byName.includes(matches)))
                    .map((s) => ({ s, x })));
            // Even a tie on the last name pass can leave a listing bare
            // after duplicate refusal. Protect it on subsequent imports.
            const counts = new Map();
            for (const { s, x } of pairs) {
                counts.set(s, (counts.get(s) ?? 0) + 1);
                counts.set(x, (counts.get(x) ?? 0) + 1);
            }
            if (matches === referenced)
                for (const s of free) if (s.unreadReference) reserved.add(s);
            if (matches !== bySimilarity)
                for (const x of pending) {
                    if ((matches === exact || matches === tableName || matches === tableSimilar) && conflict(suites, x)) continue;
                    const claims = suites.filter((s) => matches(s, x));
                    if (claims.length) pending.delete(x);
                    for (const s of claims) reserved.add(s);
                }
            for (const { s, x } of pairs)
                if (counts.get(s) > 1 || counts.get(x) > 1) s.needsDraft = true;
                else {
                    s[x.field] = x.data;
                    if (x.entryKey) s.entryKey = x.entryKey;
                    if (x.sourceTable) s.sourceTable = x.sourceTable;
                    if (matches !== bySimilarity && matches !== tableSimilar) s.exactPlacement = true;
                    // Keep the source of a draft even when its ID settles
                    // the destination. Another manifest can hold its review.
                    if (x.field === "draft" || s.id !== x.key) s.looseFile = x.label;
                    // An exact-ID backup counts as a listed review for
                    // pairing, but still came from outside the suite row.
                    else {
                        s.looseBackup = true;
                        s.backupFile = x.label;
                    }
                    // Remember literal keys for drafts and backups on retry.
                    // A filename with only a matching stem is still a hint.
                    if (byLabel(s, x) || referenced(s, x)) s.referenced = true;
                    if (s.unread || s.needsDraft) s.beforePlacement = { unread: s.unread, hints: s.hints,
                        needsDraft: s.needsDraft, unreadBlank: s.unreadBlank,
                        unreadReference: s.unreadReference, unreadKeys: s.unreadKeys, unreadLabel: s.unreadLabel,
                        unreadManual: s.unreadManual, unreadTable: s.unreadTable };
                    delete s.unreadTable;
                    delete s.unread;
                    x.placed = true;
                }
        }
        // A tie between damaged copies still identifies a known reference.
        // Keep each error on its own entry and let the previously accepted
        // pairing protect the stored review without choosing a copy.
        if (invalid.length > 1) for (const s of suites) {
            if (s.draft || s.project || !s.unread || !s.hints?.length) continue;
            const refused = invalid.filter((x) => referenced(s, x));
            if (refused.length < 2) continue;
            s.rejected = refused.map((x) => ({ [x.field]: x.data }));
            s.unread = s.unread.filter((_, i) => !refused.some((x) => pointsTo(s.hints[i], x)));
            if (!s.unread.length) delete s.unread;
        }
        // A loose entry has no suite metadata of its own. Keep malformed
        // values in the payload for validation without breaking the manifest.
        const usable = (v, limit) =>
            typeof v === "string" && v.length <= limit && v.isWellFormed() && v.trim() && !/[\r\n\0]/.test(v);
        for (const { placed, key, field, label, entryKey, sourceTable, data: inner } of loose)
            if (!placed) {
                const valid = typeof key === "string" && /^[A-Za-z0-9][A-Za-z0-9_.-]{0,79}$/.test(key);
                // This is only a place to hold an unlisted entry. A project
                // ID can be the listing ID of an unrelated saved suite.
                const id = crypto.randomUUID();
                const title = field === "draft" ? valid && key : inner.name;
                // Backups allow 180 characters. Shorten only the suite label,
                // just as when attaching a saved project or packing a file.
                const name = usable(title, 180)
                    ? suiteLabel(title)
                    : usable(label, 160) ? label : "Entry " + (suites.length + 1);
                suites.push({ id, name, [field]: inner, loose: true, looseFile: label, ...(entryKey && { entryKey }),
                    ...(sourceTable && { sourceTable }) });
            }
        for (const s of suites) if (s.beforePlacement || !s.hints?.length) delete s.hints;
        return { suites, ...(clashes.length ? { clashes, unplaced } : {}) };
    }
    function open(bytes, readable) {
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
        // Check the file version before interpreting any of its contents
        // using the current collection format.
        if (data?.format === "hardwaretest-review/1" || data?.format === "hardwaretest-review-collection/1") {
            readable?.(data);
            checkFormat(data);
            return data.format === "hardwaretest-review/1" ? { kind: "backup", data } : { kind: "collection", data: arrange(data, readable) };
        }
        checkFormat(data);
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
        if (excerpts.length && excerpts.every((e) => e && typeof e === "object" && !Array.isArray(e) && !("text" in e) && !("sha256" in e)))
            throw Object.assign(
                Error(
                    "This is a plan. It lists the code to review without including it. Run node extract.cjs PLAN.json SOURCE_FOLDER > draft.json, then open draft.json.",
                ),
                { plan: data.project },
            );
        return { kind: "draft", data };
    }
    return { decode, open, retryLoose, displayedName, hasName, plain, suiteLabel, copyName, similar, closest, stem, stems, saved, downloadName, outer, apart, contentMatches };
})();
if (typeof module !== "undefined") module.exports = reviewFiles;
