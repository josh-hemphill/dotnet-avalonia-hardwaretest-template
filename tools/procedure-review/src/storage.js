// One atomic compare-and-swap for each edit. Never overwrite a later tab's work.
const store = (() => {
    let db;
    function open() {
        return new Promise((resolve, reject) => {
            const request = indexedDB.open("hardwaretest.review.v1", 1);
            request.onupgradeneeded = () => request.result.createObjectStore("projects", { keyPath: "id" });
            request.onerror = () => reject(request.error);
            request.onsuccess = () => {
                db = request.result;
                resolve();
            };
        });
    }
    function read(key) {
        return new Promise((resolve, reject) => {
            const projects = db.transaction("projects").objectStore("projects");
            const request = key ? projects.get(key) : projects.getAll();
            request.onerror = () => reject(request.error);
            request.onsuccess = () => resolve(request.result);
        });
    }
    function count() {
        return new Promise((resolve, reject) => {
            const request = db.transaction("projects").objectStore("projects").count();
            request.onerror = () => reject(request.error);
            request.onsuccess = () => resolve(request.result);
        });
    }
    // A collection and its suites as they stood at one moment.
    function group(key) {
        return new Promise((resolve, reject) => {
            const tx = db.transaction("projects");
            const projects = tx.objectStore("projects");
            const members = new Map();
            const request = projects.get(key);
            request.onsuccess = () => {
                for (const { project } of request.result?.data.suites ?? []) {
                    if (!project) continue;
                    const member = projects.get(project);
                    member.onsuccess = () => member.result && members.set(project, member.result);
                }
            };
            tx.onabort = () => reject(tx.error ?? new DOMException("Browser storage stopped.", "AbortError"));
            tx.oncomplete = () => resolve({ saved: request.result, members });
        });
    }
    // The collections alone, without the projects behind them.
    function collections() {
        return new Promise((resolve, reject) => {
            const projects = db.transaction("projects").objectStore("projects");
            const request = projects.getAll(IDBKeyRange.bound("collection:", "collection:\uffff"));
            request.onerror = () => reject(request.error);
            request.onsuccess = () => resolve(request.result);
        });
    }
    // Check every version first, then write or delete everything in one transaction.
    // Collections share the store so a batch can never be half saved. A null `data`
    // deletes the record, and `alone` changes it only while no collection lists it. `also.check` gets the records in `also.ids` as they are stored
    // at that moment, and nothing is saved when it throws.
    function save(records, also = { ids: [] }, checkLinked) {
        return new Promise((resolve, reject) => {
            const tx = db.transaction("projects", "readwrite");
            const projects = tx.objectStore("projects");
            const updated = new Date().toISOString();
            let refused;
            const stop = (
                why = new Error("Another tab saved, moved or deleted this work. Reopen it from Projects and try again."),
            ) => {
                refused = why;
                tx.abort();
            };
            // Keep every size check in the write transaction, including a collection
            // whose only member is the project being saved.
            function checkMembers(ids, check) {
                const stored = [];
                const validate = () => {
                    if (refused) return;
                    try {
                        check(stored.filter(Boolean));
                    } catch (err) {
                        stop(err);
                    }
                };
                if (!ids.length) return validate();
                for (const id of ids) {
                    const request = projects.get(id);
                    request.onsuccess = () => {
                        if (stored.push(request.result) === ids.length) validate();
                    };
                }
            }
            // Another tab may have put a review into a collection since this one offered
            // to delete or rename it. No collection can lose a review it still lists, or outgrow
            // its file by a longer name that nobody measured with it.
            const gone = new Set(records.filter((x) => !x.data || x.alone).map((x) => x.id));
            // A decision changes the size of every collection that lists the project.
            // Check the stored membership and the other suites in this same transaction.
            const edits = new Map(records.filter((x) => checkLinked && x.expected && x.data && !x.kind && !x.alone)
                .map((x) => [x.id, x.data]));
            if (gone.size || edits.size) {
                const request = projects.getAll(IDBKeyRange.bound("collection:", "collection:\uffff"));
                request.onsuccess = () => {
                    const saving = new Map(records.map((x) => [x.id, x.data]));
                    const lists = request.result.map((x) => (saving.has(x.id) ? saving.get(x.id) : x.data));
                    if (refused) return;
                    if (lists.some((c) => c?.suites.some((s) => gone.has(s.project)))) return stop();
                    // Collections saved in this batch already have their own size check.
                    for (const { id, data } of request.result) {
                        if (saving.has(id) || !data.suites.some((s) => edits.has(s.project))) continue;
                        // This request was queued before the version reads below,
                        // so these member reads precede their writes. Include the
                        // originals of edited projects to detect new ID conflicts.
                        const ids = data.suites.map((s) => s.project).filter(Boolean);
                        checkMembers(ids, (members) => checkLinked(data, edits, members));
                        if (refused) return;
                    }
                };
            }
            for (const { id, expected, data, kind } of records) {
                const request = projects.get(id);
                request.onsuccess = () => {
                    if (refused) return;
                    const found = request.result?.version ?? 0;
                    if (found !== expected && (data || found)) stop();
                    else if (data) {
                        // A deleted collection can come back from its file under the same ID.
                        // Starting from the time gives it versions that the old one never had.
                        const version = kind && !found ? Date.now() : expected + 1;
                        projects.put({ id, version, updated, data, ...(kind ? { kind } : {}) });
                    }
                    else projects.delete(id);
                };
            }
            if (also.ids.length) checkMembers(also.ids, also.check);
            tx.onabort = () => reject(refused ?? tx.error ?? new Error("Unable to save the project."));
            tx.oncomplete = () => resolve();
        });
    }
    async function put(id, expected, data) {
        await save([{ id, expected, data }]);
        return expected + 1;
    }
    function forget(id) {
        try {
            localStorage.removeItem("procedure-review." + id);
        } catch {
            /* Navigation alone is best effort. */
        }
    }
    function remember(key, value) {
        try {
            localStorage.setItem("procedure-review." + key, JSON.stringify(value));
        } catch {
            /* Navigation alone is best effort. */
        }
    }
    function recall(key) {
        try {
            return JSON.parse(localStorage.getItem("procedure-review." + key));
        } catch {
            return null;
        }
    }
    return { open, read, count, group, collections, save, put, forget, remember, recall };
})();
