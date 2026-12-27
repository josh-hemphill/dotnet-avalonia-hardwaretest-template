# Procedure Review

Use this local web app to review an existing procedure one test at a time. Compare the newest rewrite with the HardwareTest implementation. Bring in older versions or supporting evidence when a difference needs investigation.

## Open the app

Open the supplied `index.html` in a current desktop browser. To build from the repository, run the following command at its root with Node.js 22 or later. The app and source extractor use only the standard library.

```sh
node tools/procedure-review/build.cjs
```

Open `artifacts/procedure-review/index.html`. The build also writes `example.review.json`. For the standalone source package, run `node build.cjs dist` from this directory and open `dist/index.html`. No network access or .NET installation is required. If local HTML is restricted, serve only the generated output directory on loopback with an approved static server, for example `python -m http.server 4141 --bind 127.0.0.1 --directory dist`, and open http://127.0.0.1:4141/. Keep the same path, browser profile and origin for autosave.

The start page offers **New project**, **New collection**, **Open a file** and **Explore the example**. Nothing is stored until you choose one. The app follows the system's light or dark setting. The sun or moon button switches it for this browser, and switching back follows the system again. Printing always uses the light colors. The app opens JSON review files. It does not read source code files directly, so paste code into a test or have an agent prepare a draft.

The example is synthetic. Open **Check loaded output**, expand **Evidence and next steps** and select **2012 · BASIC**. The port waits 250 ms where the Python rewrite waits 200 ms. The guide specifies a minimum. The reviewer decides whether the sampling instant matters. Example code and reviewer entries are illustrative.

## Review a suite

1. Choose **New project** on the start page or under **Projects**, then **Add tests**. Paste one name per line. Add further groups as you discover setup, callbacks and cleanup. Review counts cover only the listed tests.
2. Select a row. **Add code** or **••• → Edit test and setup** lets you record expected behavior before the implementation exists. For each manual excerpt enter its file, revision, first line and code. Select any required setup tests. An unresolved prerequisite blocks its dependents.
3. The left pane shows the primary version and the right pane shows the target. Use the version list in the left header to switch revisions. The new choice replaces the primary on screen. Select **+ Primary** to see both beside the target, and close the primary pane to return to two. A version with code from several files stacks them in one pane. Files the current note does not cite are folded and marked **Not in this note**. Use the filename for revision and digest details. Previewing older code leaves decisions intact. Making a different legacy entry point primary requires another review. Use **••• → Add earlier rewrite** on manual tests. An entry with the primary's revision joins its pane as another file. Manual tests hold one HardwareTest excerpt, so use a draft when the implementation spans several files.
4. Inspect the complete implementation, including setup, failure handling, limits, result rows and cleanup. Follow agent citations to the highlighted lines. Agent comments appear under the lines they describe. Sections with the same number belong together, and the links beside a number go to its counterparts. Use the arrows beside the note to move through the notes. Only the current note is highlighted. A dotted edge marks lines that other notes cite. When a pane scrolls, marks beside its scroll bar show where the cited sections are. Wide marks belong to the current note and narrow ones to other notes. Select a mark to go there. Use **••• → Flag a question** for missing semantics, an opaque call or an unexplained difference. Choose **Respond** under an observation or inference to clarify it. Responses never block a test, and stay with the note when a refreshed draft still contains it. If the agent words its request differently, the earlier response stays on the note and the request counts as unanswered again. A question or conflict has its own answer button in the same place. Resolving a question records a named decision. It leaves individual code review open.
5. **Mark reviewed & next** requires a named confirmation, which lists every excerpt it covers, and advances to the next eligible test in the filter. Use Alt+Down and Alt+Up to move between tests or Escape to return to the checklist. **••• → Sources and decision history** shows previous decisions, and who changed what. Changes reopen affected reviews and their dependents. Revisit prior answers and check older evidence before signing off again.
6. To correct something you saved, choose **Edit review** on a reviewed test or **••• → Edit saved entries**. You can change the reviewer, answers, your own open questions, findings and evidence, or withdraw a question, finding or evidence entry. A correction keeps the sign-off and records who made it with the earlier wording. If the decision itself changed, choose **Reopen review**. Your earlier answers are filled in for you to confirm.
7. Record run IDs, scenario, scope, observations or calibration references under **••• → Record or inspect evidence**. Raise a question for any discrepancy. This app records references only. It never runs a plan, verifies runtime equivalence or grants physical qualification.

## Audit several suites

A collection tracks many test suites together. Each suite is an ordinary project with its own history.

1. Choose **New collection**. Name the auditor and list the suites you expect. A listed suite shows **No draft yet** until its draft arrives, so gaps stay visible.
2. Choose **Import files** and pick one collection file, several drafts and backups, or the folder that holds them. A folder includes its subfolders. Plans whose draft is also there and unrelated JSON are ignored. A draft matches a suite by its project ID, then by name. Spacing, hyphens and brackets do not matter, but signs, symbols and separate numbers do, so `CH 1 & 2` and `CH 12` are two suites, and so are `10 mΩ` and `10 MΩ`. A file whose name fits one suite and whose contents fit another is reported. Give every suite's draft its own project ID and keep it across regenerations.
3. The results list new, updated and unchanged suites, reopened reviews and any file that could not be loaded. One bad file does not stop the others.
4. The overview shows progress, open questions, tests to recheck and findings for each suite. **Open questions** and **Findings** list them across all suites and open the test they belong to. **Resume review** goes to the next test that is ready. After you sign off the last test, the suite's checklist offers **Next suite**, which opens the next suite with work left at its first test. The **Next suite** link leaves a suite for later.
5. Use **••• → Record a finding** on a test to document something without blocking it. Flag a question instead when someone must decide. Put the scope and conclusions under **Notes and details**.

**Export → Download Excel workbook** writes sheets for the summary, tests, questions, findings and evidence, agent notes and history. It omits code excerpts. Suites that share a name are listed with their draft project ID, or their suite ID if that is not unique. A single project exports the same workbook.

**Export → Download collection file** writes the whole collection to one JSON file, including suites that still have no draft. **Open a file** recreates the collection from it elsewhere. If that collection is already in the browser, you can update it or open a separate copy. A copy has its own drafts and reviews. Any draft missing from the file is copied from the collection already here, with its review work. The newest names and notes win. A suite moves forward when the file continues the review stored here, and an older file changes nothing, whether it holds reviews or only drafts. If both copies contain different review work, the stored one is kept and the suite is reported. Have one person review each suite at a time.

The easiest way to hand a collection to others is one file that already contains every draft. Whoever prepares the drafts runs this once from the app's directory, on a folder of plans, drafts or project backups. Everyone else only opens the result with **Open a file**:

```sh
node collect.cjs "Rack 4 audit" suites --source SOURCE_FOLDER --out rack4.collection.json
```

`--source` is needed only for plans. A plan is extracted again even if its draft is in the same folder. Avoid writing collection files by hand. The app looks for drafts under any field name, but a file that only names its suites has no code to review. The import results say which suites have no draft and why. A file whose name could mean several suites is listed there too and is not loaded. Rebuild with the same name to refresh drafts. Reviews, suite names and notes in the browser are kept. Collections hold up to 200 suites, each within the project limits, and files up to 200 MiB. They need browser storage and do not work in file mode.

## Save and share

Submitted changes are stored in IndexedDB in the current browser. Navigation preferences use local storage. A conflicting tab must reopen the project before editing. If a save fails, the dialog stays open and the last committed project stays intact. File mode means browser storage was unavailable. In that mode, export before closing the tab or changing projects.

**Export → Download project backup** writes a versioned JSON history including source excerpts and decisions. **Projects → Open a file** replays a trusted backup as a new copy after you confirm it. Reviewer names are self-reported and backups are unsigned. Use your team's controls for attribution, release approval and file integrity. **Download full checklist handoff** includes every test, current references, unanswered questions and history even under a filter. It omits the code fields. Notes may contain proprietary text.

Keep the browser profile, exports and drafts on an approved workstation. Storage and files are unencrypted by this app. Browser data may be cleared or evicted. Back up before changing browsers or moving the app. Use the buttons beside each project and collection under **Projects** to rename it or delete it from this browser. An open collection has the same choices under **•••**. Deleting a collection keeps its reviews under **Projects** unless you choose to delete them too. A review that another collection also lists always stays. **Projects → Clean up** lists every project outside a collection, such as those left behind by a deleted one, and deletes the ones you select. Projects with review work are listed separately. Removing a suite from a collection also offers to delete its review. Deletion cannot be undone, so export a backup or collection file first if you need one. The start page returns after you delete what is open. Clear site data for the dedicated origin when finished. The start page and **Projects** show the app's version and build. Backups and collections record the version they need. An app that is too old does not load them and says which version to get. Compare build codes to check that everyone has the same copy. Builds from before version 2 do not have this check. Projects support up to 2,000 tests and 20,000 operations within 24 MiB of serialized history. One draft can be up to 4 MiB. A collection file can be up to 200 MiB, with the same limits for each review in it. The app refuses an import that would make the collection too large to open again. Split larger migrations into suites.

## Build agent drafts

Give an agent [the prompt](AGENT-PROMPT.md), [plan schema](plan.schema.json), [example plan](example.plan.json) and approved source snapshots. Use stable project and test IDs and list legacy versions newest first. The first represented version for each test is its default primary. Its first excerpt is the entry point. Use separate excerpts for helpers and supporting files. Either side can hold several excerpts. A citation can carry a `comment` for its lines, a `match` number shared by related sections and a `quote` copied from the cited lines. The extractor rejects a quote that is not on those lines, which catches miscounted line numbers. Drafts without these fields still open. Earlier builds of the app reject drafts and backups that use them.

Each note has one of four kinds. An **observation** is a fact visible in the code. An **inference** is the agent's interpretation. A **question** needs a decision about something missing or unclear. A **conflict** means two cited sources contradict each other. Questions and conflicts block sign-off. No kind is required. An observation or inference can carry an `ask`, a clarification the agent would like. The app highlights it and lists it at sign-off without blocking. Use one-based inclusive line ranges.

From this directory, use a UTF-8 shell such as Bash or PowerShell 7.4+ and a new output path.

```sh
node extract.cjs example.plan.json fixtures > draft.json
node extract.cjs example.plan.json fixtures --verify draft.json
```

Review the plan's paths first. Point the extractor only at a curated read-only directory of approved UTF-8 snapshots. The extractor embeds the requested text and hashes the complete original files. Verification compares the entire draft against a fresh extraction. Confirm the revision labels and the agent's reasoning separately. The browser checks schema, citation consistency and ranges without reading local source files. No agent service is required.

Open `draft.json`, not the plan. **Open a file** starts a new project from it. **Import agent draft** inside a project asks whether to add to that project or start a new one, and defaults to a new one while the example is open. Drafts use the [review format](review.schema.json). The app also opens UTF-16 files from Windows PowerShell 5.1, but that shell can garble symbols such as Ω. Run `--verify` on those files first. Stable project and test IDs refresh matching tests. Unchanged drafts retain reviews. Changed inputs, including changed full-file digests, reopen affected reviews. Existing questions remain tracked even if a new draft omits them. Missing tests are retained. Imported code is read-only. Regenerate the draft to supply missing target code. The extractor limits individual source files to 8 MiB, total input to 32 MiB, individual excerpts to 300 lines and 30,000 characters, and drafts to 4 MiB.

## Verify the build

`node --test tests/review.test.cjs tests/collection.test.cjs` checks extraction, offline packaging, trust boundaries, review history, collections and the Excel export. These tests also run through the repository's CI tooling suite. For browser checks provide Playwright from your approved development environment. Use its installed Chromium or set `CHROMIUM` to a Chromium executable. From this directory run `node build.cjs dist` followed by `node tests/browser.cjs test-output dist`. The harness serves the generated page from memory at an isolated origin with browser networking offline. It captures wide and narrow screenshots, verifies citation ranges against the fixtures, tests backup recovery, and simulates stale writes and save failures.
