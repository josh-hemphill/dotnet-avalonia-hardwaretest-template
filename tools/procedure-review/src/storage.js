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
    function put(id, expected, data) {
        return new Promise((resolve, reject) => {
            const tx = db.transaction("projects", "readwrite");
            const projects = tx.objectStore("projects");
            const request = projects.get(id);
            let conflict = false;
            request.onsuccess = () => {
                if ((request.result?.version ?? 0) !== expected) {
                    conflict = true;
                    tx.abort();
                    return;
                }
                projects.put({ id, version: expected + 1, updated: new Date().toISOString(), data });
            };
            tx.onabort = () =>
                reject(
                    conflict
                        ? new Error(
                              "Another tab saved or deleted this project. Reopen it from Projects before editing.",
                          )
                        : tx.error || new Error("Unable to save the project."),
                );
            tx.oncomplete = () => resolve(expected + 1);
        });
    }
    function remove(id, expected) {
        return new Promise((resolve, reject) => {
            const tx = db.transaction("projects", "readwrite");
            const projects = tx.objectStore("projects");
            const request = projects.get(id);
            let conflict = false;
            request.onsuccess = () => {
                if (request.result && request.result.version !== expected) {
                    conflict = true;
                    tx.abort();
                } else projects.delete(id);
            };
            tx.onabort = () =>
                reject(
                    conflict
                        ? new Error("Another tab changed this project. Reopen Projects before deleting it.")
                        : tx.error || new Error("Unable to delete the project."),
                );
            tx.oncomplete = () => {
                try {
                    localStorage.removeItem("procedure-review." + id);
                } catch {
                    /* Navigation alone is best effort. */
                }
                resolve();
            };
        });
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
    return { open, read, put, remove, remember, recall };
})();
