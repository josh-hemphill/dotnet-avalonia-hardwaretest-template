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
3. Each test opens with the primary version on the left and the target on the right. When another source is available, select **+ Column** to show it between them. Use the middle pane’s list to switch versions or show a supporting reference. Close either source pane to keep the other beside the target. On narrow screens the panes stack. To compare just one version with the target, use the list in the left header. Select **+ Primary** to bring the primary back alongside that version. A version with code from several files stacks them in one pane. Files the current note does not cite are folded and marked **Not in this note**. Use the filename for revision and digest details. Previewing older code leaves decisions intact. Making a different legacy entry point primary requires another review. Use **••• → Add earlier rewrite** on manual tests. An entry with the primary's revision joins its pane as another file. Manual tests hold one HardwareTest excerpt, so use a draft when the implementation spans several files.
4. Inspect the complete implementation, including setup, failure handling, limits, result rows and cleanup. Follow agent citations to the highlighted lines. Agent comments appear under the lines they describe. Sections with the same number belong together, and the links beside a number go to its counterparts. Use the arrows beside the note to move through the notes. Only the current note is highlighted. A dotted edge marks lines that other notes cite. When a pane scrolls, marks beside its scroll bar show where the cited sections are. Wide marks belong to the current note and narrow ones to other notes. Select a mark to go there. Use **••• → Flag a question** for missing semantics, an opaque call or an unexplained difference. Choose **Respond** under an observation or inference to clarify it. Responses never block a test, and stay with the note when a refreshed draft still contains it. If the cited source, file or lines change, the response stays in the evidence and the request needs a fresh answer. If the agent words its request differently, the earlier response stays on the note and the request counts as unanswered again. A question or conflict has its own answer button in the same place. Resolving a question records a named decision. It leaves individual code review open.
5. **Mark reviewed & next** requires a named confirmation, which lists every excerpt it covers, and advances to the next eligible test in the filter. Use Alt+Down and Alt+Up to move between tests or Escape to return to the checklist. **••• → Sources and decision history** shows previous decisions, and who changed what. Changes reopen affected reviews and their dependents. Revisit prior answers and check older evidence before signing off again.
6. To correct something you saved, choose **Edit review** on a reviewed test or **••• → Edit saved entries**. You can change the reviewer, answers, your own open questions, findings and evidence, or withdraw a question, finding or evidence entry. To change who added an evidence entry, withdraw it and add it again. A correction keeps the sign-off and records who made it with the earlier wording. If the decision itself changed, choose **Reopen review**. Your earlier answers are filled in for you to confirm.
7. Record run IDs, scenario, scope, observations or calibration references under **••• → Record or inspect evidence**. Raise a question for any discrepancy. This app records references only. It never runs a plan, verifies runtime equivalence or grants physical qualification.

## Compare a written procedure with code

On a test without a source, choose **Add written procedure**. If you already entered the source, use **Test actions → Edit test and setup** and change **Source type** to **Written procedure**. Enter the document name, revision, first line, section or step, and the exact text. Enter the HardwareTest implementation in the other half of the form. You can save the procedure before the implementation is available.

The reader wraps prose without changing its line numbers. Use **Test actions → Add written procedure** to add another excerpt. Steps from the same document and revision share a pane. Another document or revision appears in the version list, even when code has the same revision label. Use the document name to inspect the source and **Make primary** to change the basis for review.

The confirmation lists the steps and implementation lines covered by sign-off. Changing a source reopens the review and any tests that depend on it. Previewing another version leaves the decision intact. Use **Expected behavior and source references** for your own summary. A summary alone cannot stand in for the original passage.

For an agent draft, mark the source with `"kind": "procedure"` and put the section or step in each excerpt’s `symbol`. Use `"role": "legacy"` for a procedure that can be primary. List it first for a direct comparison with the implementation. Use `"role": "context"` for supporting documents outside sign-off. In the example, open **Check loaded output** and choose **Fixture guide** to see a supporting passage and its citations. On **Compare paired voltage results**, choose the guide and follow the link between the required result rows and the C# method.

**Edit test and setup** opens the current primary excerpt. To change a different manual excerpt, select its document name in the reader or under **Sources and decision history** and choose **Edit or remove excerpt**. Removing a primary selects another step from the same version when available, then the first remaining source. Editing and removing excerpts keeps the history and reopens affected reviews.

Within one test, overlapping excerpts from the same document and revision must agree on the text of every shared line. Use the original first line for each step. A written procedure sign-off must list all covered steps and implementation excerpts, including when restoring a backup.

## Audit several suites

A collection tracks many test suites together. Each suite is an ordinary project with its own history.

1. Choose **New collection**. Name the auditor and list the suites you expect. A listed suite shows **No draft yet** until its draft arrives, so gaps stay visible.
2. Choose **Import files** and pick one collection file, several drafts and backups, or the folder that holds them. A folder includes its subfolders. Plans whose draft is also there and unrelated JSON are ignored. Give each suite its own project ID and keep it across regenerations. See [How files match suites](#how-files-match-suites) for naming examples.
3. The results list new, updated and unchanged suites, reopened reviews and any file that could not be loaded. One bad file does not stop the others. Before signing off, check the original name and file shown when a draft ID or backup name differs from the suite name.
4. The overview shows progress, open questions, tests to recheck and findings for each suite. **Open questions** and **Findings** list them across all suites and open the test they belong to. If another tab has changed that suite, choose the item again from the refreshed list. **Resume review** goes to the next test that is ready. After you sign off the last test, the suite's checklist offers **Next suite**, which opens the next suite with work left at its first test. The **Next suite** link leaves a suite for later.
5. Use **••• → Record a finding** on a test to document something without blocking it. Flag a question instead when someone must decide. Put the scope and conclusions under **Notes and details**.

**Export → Download Excel workbook** writes sheets for the summary, tests, questions, findings and evidence, agent notes and history. It omits code excerpts. Suites that share a name are listed with their draft project ID, or their suite ID if that is not unique. When you export one suite, the workbook and text handoff use the same identifying label as the collection workbook. For suites with matching names, Excel and text filenames start with the row number so shortened filenames stay distinct. JSON backups omit the added identifier so it stays out of the name on import.

**Export → Download collection file** writes the whole collection to one JSON file, including suites that still have no draft. **Open a file** recreates the collection from it elsewhere. If that collection is already in the browser, you can update it or open a separate copy. A copy has its own drafts and reviews. Any draft missing from the file is copied from the collection already here, with its review work, to the suite whose name fits best. When two names fit equally well, neither suite gets it.

The newest names and notes win. Edits made after opening a file count as newer than that file, even if the sender’s clock runs ahead. If people edit separate copies in parallel, compare their changes before updating. Before replacing saved names, the auditor or conclusions, the app shows both values. Cancel to leave the collection unchanged, or choose **Replace and import**. The import results identify what changed and which older details were kept here.

If a draft or backup uses a newer file format, the app leaves the whole collection unopened. This includes drafts in a backup’s import history. Get the current `index.html` and retry the collection there.

The same rule applies if a suite backup uses a familiar format but requires a newer app version to replay its history. The message names the required version. If a suite instead has damaged data, the app can still load healthy suites and collection details. It keeps the existing suite name with its review. If two copies of a suite arrive together, import the newer file again on its own to retry a refused rename. Saving them unchanged, or adding or removing a suite, does not make a copy newer.

A suite moves forward when the file continues the review stored here, and a backup that is older than the review here changes nothing. If both copies contain different review work, the stored one is kept and the suite is reported. Have one person review each suite at a time.

A draft has no date. When a **collection file** brings back a draft that the suite held before, the app keeps the current draft and offers **Use the file’s draft**. A draft this browser has never loaded replaces the current one. A **separate draft file** can also replace the current draft with an earlier revision, even when imported as part of a folder. Check the folder for old drafts first. After import, check which reviews reopened because their tests changed.

Some older collections have two suites that used the same draft ID. The overview identifies both suites. To update one of them, choose **••• → Load a newer draft or backup** on that suite. The overview cannot choose between them by draft ID. You can keep recording decisions, but a single collection file could lose one of the reviews when reopened. Open each affected suite and use **Export → Download project backup**. Then choose **••• → Remove from collection** on one of them. Leave **Also delete its draft and review** unchecked to keep the project. Repeat for any remaining conflicts before exporting the collection. If browser storage is lost while the overview is open, download the collection file and each project offered in the recovery dialog before closing the tab. The collection file keeps all histories, but shared IDs can prevent a full restore. Use **Open a file** to restore each project separately.

The easiest way to hand a collection to others is one file that already contains every draft. Whoever prepares the drafts runs this once from the app's directory, on a folder of plans, drafts or project backups, including its subfolders. Everyone else only opens the result with **Open a file**:

```sh
node collect.cjs "Rack 4 audit" suites --source SOURCE_FOLDER --out rack4.collection.json
```

`--source` is needed only for plans. A plan is extracted again even if its draft is in the same folder. Avoid writing collection files by hand. The app looks for drafts under any field name, but a file that only names its suites has no code to review. The import results say which suites have no draft and why. If one collection file gives a suite two drafts, or a draft and a backup, the app reports the conflict and loads neither. This also applies when a loose entry in that file shares its project ID with another entry. Keep one version per project in the file. To apply a draft to a backup, load the backup first, then import the draft from its suite. A file whose name could mean several suites is listed there too and is not loaded. Rebuild with the same name to refresh drafts. Reviews, suite names and notes in the browser are kept. Collections hold up to 200 suites, each within the project limits, and files up to 200 MiB. They need browser storage and do not work in file mode.

### How files match suites

1. Give each suite a stable draft project ID. For example, keep `fixture-2` for **Fixture #2** when regenerating its draft.
2. Choose **Import files**. You can import different projects together. To update an existing review from two files, import the backup first, then load the draft from that suite’s menu.
3. In **Confirm suite matches**, check the saved and expected suites before accepting any decisions. After import, check **Not loaded** and **Still without a draft**.

| What you see | What to do |
| --- | --- |
| **Same suite as …** | Check which file loaded first. Import the newer version on its own. If the suite was renamed, check its draft ID before retrying. |
| The filename and contents point to different suites | Check the draft ID and the project history. From the intended suite’s menu, choose **Load a newer draft or backup**. |
| Two suites have the same name | Compare the row number and suite ID. Cancel if the match is wrong and load the file directly from the correct row. |
| Two boards share a template | Compare findings, answers and sign-offs. Open the returned collection as a separate copy if you need to compare the boards side by side. |
| A suite still needs a draft | Correct any unreadable entry and retry. For a missing file, use **Load its draft** on the intended row. |

<details>
<summary>Project IDs, filenames, renames and import order</summary>

A space before the number sign matters here. In a signal name like `CS#`, the sign is part of the name. The ID `bank-2-5` matches **Bank 2 #5**. For a range, use a distinct ID such as `bank-2-to-5`.

A draft matches a suite by its project ID, then by name. The matcher usually ignores spacing, hyphens and brackets. Signs, symbols and separate numbers can change the meaning. For example, `CH 1 & 2` and `CH 12` are two suites, and so are `10 mΩ` and `10 MΩ`, or `/CS low` and `CS low`.

**Conflicting names.** If a file name fits one listed suite and the contents fit another, **Import files** reports the mismatch and skips the file. This includes names and proposed renames in a collection imported at the same time. A browser may number repeated downloads. For example, `PSU (1).json` can match a suite named **PSU 1**. Check the contents, then use **Load a newer draft or backup** from the intended suite’s menu.

A suite name can include a suffix such as `.draft`. If **Load** and **Load.draft** are both listed, the app checks `Load.draft.project.json` against **Load.draft**. A repeated download of **Load** may be named `Load.project (1).json`.

Keep the original backup filename where possible. For **PSU+5V**, the app downloads `PSU_5V.project.json`. If you rename it to `PSU_5V.backup.json` and a separate suite is named **PSU_5V**, the app reports a mismatch. Check the contents and use the menu on **PSU+5V** to confirm the destination.

**Drafts named after their ID.** If you rename a suite to **PSU legacy** and add another suite named **PSU**, the draft ID `psu` still belongs to **PSU legacy**. When a changed draft named `psu.json` repeats that ID exactly, check the destination under **Confirm suite matches**. You can accept the update in the same batch. A file named `Meter.json` with that ID still gets skipped if **Meter** is another listed suite.

If the rename comes with its own project history, loading another file first could prevent the rename. When the old or proposed name also fits another board, import the collection first. Check the resulting suite names and load the revision from the intended row. For backups containing several draft IDs, check all of them. Even an earlier ID can be claimed by another suite in the same import.

A backup first looks for the suite that holds its draft. Otherwise it uses the project name inside the backup. A project ID or a generated file name can lose signs and symbols. If the suite with exactly that name already holds something else, the file never goes to one with a similar name.

**When a backup names another suite.** If `Meter.project.json` names **Meter** inside but continues **Load**’s saved draft, check both names in **Confirm suite matches** before accepting a change. Cancel to keep the saved review. If the same import brings in **Load**’s draft from a collection, the app skips the conflicting backup in either file order. Compare the histories and load the backup from the intended suite’s menu.

When one board takes another’s old name, check the destination after approving the renames. For example, if **PSU** becomes **PSU legacy** and **Load** becomes **PSU**, a backup named **PSU** can still change **PSU legacy**. Canceling the match leaves both names and reviews unchanged.

When you open a separate copy, the app compares the incoming decisions with the stored collection, including reviews started by hand. A complete file supplies all its own rows. If a saved project is unreadable, the app can still compare the other projects and open a complete backup.

**Import order.** For distinct project IDs, the order of the files does not matter. If one collection supplies a review and another supplies a single loose draft named for that suite with the same project ID, the app loads the review and then applies the draft. The import report names the draft file. If the draft would restore a previous version, the app offers it for you to choose. For other files that share a project ID, including any ID in a backup, the first file loaded takes precedence and the app reports the conflict. Import the backup first to keep its review history.

Names can encode the same accented letter in different ways. The app treats these as the same spelling when comparing suite names and filenames. It also treats the micro sign and Greek mu as equivalent, and tabs, nonbreaking spaces and repeated spaces as a single space. It keeps the original text and checks IDs and explicit file references literally.

**Similar names.** The exact name inside a file counts first, then its exact file name. When two files only have a similar name, neither gets the suite and each becomes a suite of its own. The same holds for projects added with **Add suites**, which take the suites with exactly their names first. When two collection files arrive together, a new empty listing in one takes a packed suite from the other by name only if the suite labels match exactly.

</details>

<details>
<summary>Confirming matches and choosing between rows</summary>

**Check matches before saving.** When a project or its saved suite has a different name from the expected suite, check the proposed match before saving. This applies to **Add suites**, imported backups and separate copies that draw on saved work. It includes hand-built projects without sign-offs. Later decisions follow the history you accept, so check the saved suite even when the project name looks right.

When adding saved projects with the same name, compare each saved project ID with the row and suite ID in **Confirm suite matches**. The order you tick the boxes does not decide which project takes an existing row. To choose, cancel and add the intended project first. When two collections share a name, check the collection ID on the overview and in **Projects** before renaming or deleting a copy.

For a draft assigned by name, the page also asks if the suite name contains `&`, `/`, `,` or `;`. These separators can indicate lists or equipment ratings. When only a file name identifies the suite, the page asks you to compare it with the draft ID before saving. For a named entry inside a collection, the dialog shows the collection file and the entry. A draft keyed by the exact suite ID identifies its destination in that collection, even when the ID ends in `.json`. Check all proposed matches together. Cancel to leave the collection unchanged.

A blank project with no history cannot establish ownership. After confirmation, updates using the same draft ID or continuing a unique history usually need no further check. Within the same collection, confirm a suite rename once under **Replace saved details**. Different collections can reuse a suite ID. When the names differ, check the saved and expected suite before accepting the first assignment. This includes a first draft added to a hand-built project with existing tests or sign-offs.

If a manual backup matches an empty suite by project name or first draft ID but continues another suite’s history, check both names in **Confirm suite matches**. For example, a backup named Meter may continue the review on Load meter. This check also applies when you import the backup alongside an older collection or open a separate copy that draws on saved work. If you meant to start a separate review on Meter, cancel and load the backup from Meter’s suite menu. When both suites have the same name, check the proposed row and suite IDs. Cancel and use the menu on the intended row if necessary. Once you accept the first draft, later backups with that draft ID follow the suite you chose.

When suites have the same display name, compare the row number and suite ID in the overview, menus and confirmation before accepting a sign-off or withdrawal. This includes names that differ only in repeated spaces or how an accent is encoded. The collection workbook adds a distinct draft or suite ID to those names on every sheet. The saved names stay intact.

To switch rows, cancel and load the individual backup from the intended suite’s menu. If you received a collection file, open it as a separate copy first and export the individual backup. An empty suite with a similar spelling, such as `power-supply` beside `Power Supply`, can also trigger this check.

</details>

<details>
<summary>Comparing reviews, shared templates and copies</summary>

If two suites start from the same hand-built template, the app compares their review histories when a copy comes back. If another suite shares the entire history of the proposed destination, check the match before accepting new work. This applies even if that other suite has more recent findings or decisions. For example, if someone renamed Board A to Board B in their copy, check which board they actually reviewed. If the proposed match is wrong, cancel and open the file as a separate copy to compare the suites. Rename them to match the originals before exporting again.

In the original collection, an embedded project that names its own suite and retains its ID can update directly unless another board shares more of its history. In that case the app stops the update. If the histories tie and the project names a different board or still has the template name, check the match before saving. For example, if a Board A backup appears under Board B, cancel the match. Choose **Load a newer draft or backup** from Board A’s menu and select the individual project backup.

The comparison includes other boards in the same import, even when you select separate project downloads alongside a collection. A shared finding or sign-off can affect a match even when the destination is still empty. If a collection stores backups separately from its suite list, check the proposed matches before accepting shared decisions. This can include a project and its copy.

If a file cannot be placed, the app can still use its readable history to flag a possible mismatch on another board. Check **Not loaded** for any updates held back. For example, if someone deliberately copied Board A to a new Board C, the app may add C but hold back A’s update because the two boards share new work.

If you only have the returned collection file, open it as a separate copy and compare the boards. Open the intended suite in the copy and choose **Export → Download project backup**. Return to the original collection through **Projects** and load the individual backup from that suite’s menu. If another tab changes a suite before the import is saved, reopen the collection from **Projects** and import again so the app can compare the current histories.

When a separate copy needs saved work to fill gaps in the file, the app checks the original collection and its suites again before saving. If another tab changed them, the app stops without creating the copy. Reopen the file and choose **Open as a separate copy** again to use the current decisions.

Removing and adding a suite gives it a new ID, even if the name stays the same. If you generate collection files, keep each board’s ID stable when you reorder the rows. When IDs change between imports, the app compares how much review history the boards share, then checks the previous and current names. Check the suite list and review counts before exporting, especially after a rename.

If two people independently attach copies of a hand-built template with distinct suite IDs and board names, the collection keeps the boards separate. You can name the project before adding it or rename the suite afterwards. If one board still has the template name, check the proposed match before accepting new decisions.

Opening a collection as a separate copy keeps its suite IDs. If the same ID has different names in the two collections, check the saved and expected names before accepting new manual review work. If these are different boards, cancel and add the other board as a new suite. Load its project backup from that suite’s menu. The browser remembers a confirmed match locally. After exporting and restoring a collection, you may need to confirm the match again.

When two files contain the same manual history, importing them together can flag one as identical or older. A custom filename such as `Monday.json` may be treated as a note unless it names a listed suite. For separate boards with different IDs, check their names and import the files one at a time. If they share an ID, add a new suite and load its project backup as described above. Check the suite list and review counts before exporting.

A downloaded project backup can carry a renamed suite's label. Loading a continuation keeps the original hand-built project name so you can switch between project backups and collection files. If a different suite shares more of its review history, the import report names that suite and leaves the backup unloaded. Compare the histories, then load the backup from the intended suite's menu.

The browser remembers which suite received a manual review even when the first import says **unchanged**. If you or a colleague rename a suite, check both names before accepting new decisions. The match is local to this browser. When you restore an exported collection elsewhere, compare the names and review counts before importing more work.

Some collections list a hand-built suite without its project and store its continuation under the first draft’s ID. When **Confirm suite matches** shows both labels, check the saved suite, draft ID and expected suite before choosing **Use these matches**. If the two labels represent separate suites, cancel and load the backup from the intended suite’s menu.

When another collection lists a suite without a draft or project, a reused ID alone cannot replace a different name. The page looks for the listed name and adds it to the missing suites if it finds no match. A file must list a suite for its suite ID to count. To place an unlisted draft in a specific suite, load it from that suite’s menu.

If a collection lists two suites with the same project ID, the page keeps both names. A standalone file that could belong to either suite may be refused. This includes IDs from earlier drafts in a backup. A second collection can also list a suite of its own for that ID. Check **Still without a draft** for the other suites. Give the drafts distinct project IDs and load each from its intended suite.

If you import several collections together, two different collections can use the same suite ID for different names. The page keeps unrelated listings separate while checking file names and review histories. Two exports of the same project can have different names. If the page reports a duplicate, import the newer backup or draft on its own.

</details>

<details>
<summary>Troubleshooting older collections and missing entries</summary>

In older collections a suite can refer to a loose draft or backup by its project ID or by the entry key. For example, a suite with `"draft": "psu"` can refer to the draft with project ID `psu` under `entries`. A matching suite ID takes precedence over a name or reference. If two suites refer to different draft IDs in the same backup, the backup can appear as a separate suite. Check its history and keep only the intended reference before importing again.

Use `draft`, `project`, `backup` or `source` for a text reference. The page also recognizes `file`, `entry`, `reference`, `ref`, `draftId`, `projectId`, `draftFile`, `backupFile` and `projectFile`. Text in notes, descriptions and other fields cannot assign a record to a suite. A complete embedded draft or backup still identifies itself by its format in any field. Check the proposed match before accepting a backup with a different project name.

If a draft fails validation, check **Not loaded** for unreadable entries and **Still without a draft** for missing suites. An empty or unreadable entry can leave its suite missing even when a backup has the same name. The collection remembers this gap when you reopen it. Correct the entry and import the file again. To restore a separate backup to that suite, check its draft ID and load it from the suite’s menu. If a second suite already holds that ID, export its latest backup first. Once you’ve verified that the work belongs in the missing suite, remove the duplicate from the collection before loading its backup there.

When preparing a collection by hand, put draft and backup records directly under their entry keys in `entries`. Keep comments, owners, flags and paths in separate `comments`, `owners`, `status` and `paths` fields. A blank, zero or flag keyed by suite ID can look like a missing record. If the name of a custom table also identifies a suite, the reader may set aside the whole group to avoid assigning someone else's sign-off. A message such as `batch[s0]` identifies the table and key to check. Move the records to `entries` and import the corrected file again. If a damaged inline record has lost its project ID and both copies have been renamed, open the corrected file separately to verify the match before updating the suite.

For older files, keep one draft or backup per suite. A reference can identify a record by its exact key at the top level or inside an entry table. Use a separate field for source paths and descriptive notes. Two records on one row are refused together, including a recognizable backup that lost its format marker. If a row also has an unsupported flag or number in a draft or backup field, the report identifies that field and keeps the readable record. An entry such as `drafts[0]` in the report identifies the first item in the list.

If a backup’s entry key or file reference points to one suite and its name and review history point to another, the import report names both suites. Check the project name from before any suite rename. Two boards can share a template name. A finding or an answered question recorded after the boards were copied can identify the right board even before its first sign-off. A blank project with the same name has no review history to compare. If the report lists several matching boards, check their findings and answers before choosing where to load the backup.

Include both boards with their own records when exchanging a collection. A shared setup alone can belong to several boards. Before accepting findings, questions or sign-offs, check the related suites in **Confirm suite matches**. If the expected suite is wrong, cancel and load the backup from the intended suite’s menu. Change a key or reference only if you’ve verified that it’s wrong.

Even when both boards are listed, a backup named for one board but filed under the other can be refused. To make a deliberate copy, verify the backup and load it directly from the destination suite’s menu.

If you only have a collection file, work from a copy. Find the affected entry in `entries` or `files` and save the complete backup object as a separate JSON file. For example, if the entry is `entries.d`, save the value of `d`, including its format, name, and full event history. Load that file from the intended suite’s menu.

This browser keeps up to eight previous names of each hand-built suite to flag misplaced backups from the same collection. Those names stay out of downloads. When a sign-off matches another board, even an empty destination can produce a warning. To create a deliberate copy, open the intended suite’s menu and load the backup there. Check the sign-offs before exporting.

If the entry filename and contents point to different suites, check the draft ID and load the draft from the intended suite’s menu. In an older collection with a reference to the draft ID, you can also put that draft in the `entries` array without a filename.

If **Not loaded** names a custom field that holds several drafts, check whether a suite also uses that field name as its ID. Keep a copy of the original file. Move the drafts into `entries`, keeping the keys that the suites refer to. Put each record directly under its key without an extra wrapper such as `{"data": …}`. Import the corrected copy and check the suite names, draft IDs and review counts before sharing the workbook.

If another suite already owns that project ID, check which suite the draft belongs to. For a duplicate listing, remove only the empty row and load the revision from the populated suite’s menu. For two separate suites, give the new draft its own project ID.

Cancel if the suites describe different work. When another board takes an old name, **Confirm suite matches** shows the destination after the rename. Check the proposed match even when opening a separate copy. Canceling leaves the original collection unchanged and creates no copy.

To choose a different destination, open the incoming collection separately. Open the intended project and choose **Export → Download project backup**. Return to the original collection and load that backup from the intended suite’s menu.

</details>

<details>
<summary>Naming channels, units, pins and voltage ranges</summary>

#### Units and channel numbers

Use `mHz` for millihertz. The shorthand `mhz` matches `MHz`. Keep the exact case of unit symbols in names and IDs, even at the start of a name. The app distinguishes milli from mega for common symbols such as `Ω` (also `Ω`), `V`, `A`, `W`, `H`, `F`, `J`, `bar` and `Wh`. For example, `MW Link` and `mw-link` are different suites, as are `10 mWh` and `10 MWh`. Ordinary titles like `MAP Sensor` and `5 MP Camera` match their lowercase IDs. For other units, spell out the prefix and unit if case alone would distinguish suites.

For separate channels, `CH 1 & 4`, `CH [1] & [4]` and `CH 1, 4` match `ch-1-and-4`. For letter-only channels, write `and` in both places, as in `Channel A and B` and `channel-a-and-b`. A comma immediately before a digit can be a decimal mark, as in `1,4 V`. Repeated labels work too, including indexed pins such as `P0.1 & P0.4` and bus names such as `I2C1 / I2C4`. For example, `Test Point 1 & Test Point 4` matches `test-point-1-and-test-point-4`. A shared label applies to the entire list, as in `Slot 1A & 2C & 3A`. For signed channels, `CH 1- & 2-` matches `ch-1-_and-2-`. The underscore keeps the first minus sign separate from the next word. Put spaces on both sides of a slash to separate selections, as in `CH 1 / 4`, `ADC1 / ADC4` or `5 V / 12 V`. A tight slash can join model names, as in `RS232/RS485 adapter`. Keep fractions tight. The app preserves the slash between digits in `1/4 V`. For a range, `CH 1–4` matches `ch-1-4`.

Numbers elsewhere in a title do not turn an abbreviation into a list. For example, `24 V I/O Module 2` matches `24v-io-module-2`, and `Rack 4, PSU 2` matches `rack-4-psu-2`. A comma can introduce a rating after an equipment number, as in `PSU 2, 5 V rail`. A list of measurements can share its last unit, as in `DC Voltage 1, 10, 100 V`. With only two numbers and a unit at the end, the label matters. For example, `DC Voltage 10, 100 V` lists two values while `DMM 10, 100 V` gives a rating for one meter. A voltage and a current describe one rating, so `24 V, 10 A PSU` matches `24-v-10-a-psu`. Two values of the same quantity, as in `100 uA / 200 mA`, count as a selection. On equipment, attached A and C can label terminals, as in `Relay 1A & 2C`. For a rating, separate the units from the numbers, as in `Connector 2 A / 60 C`. When a label is ambiguous, write `and` in both the title and the draft ID for a list. For a range, write `to` in both. For example, `CH 1 to 4` distinguishes a range from a setting like `CH 1: 4 V`. For example, `AIN [1]- & [2A]` refers to two terminals, while `AIN1-/5V` gives a voltage for one pin.

Preserve the case of `S` in draft IDs. The app distinguishes `ms` (milliseconds) from `mS` (millisiemens) and `us` (microseconds) from `uS` (microsiemens). For siemens without a prefix, separate the quantity from the unit, as in `100 S` or `100-S`. A joined label like `4S` or `I2S` and a title like `Phase S` match their lowercase forms.

#### Pin polarity and voltage

A hyphen in a number such as `1E-3` or `-,5 V` counts as a minus sign. Keep polarity marks at the edge of a word, as in `-VCC` and `VIN-`. For a signed pin, attach the sign to its name or put the sign alone in brackets. For example, `AIN1- 3.3 V` and `AIN1 (-) 3.3 V` match. Both differ from `AIN1 -3.3 V`, where the voltage is negative. Dashes pasted from a datasheet also work.

Write an active-low signal with a leading slash, as in `VIN- /CS`. Between pin labels, keep a separating slash tight on both sides or put spaces on both sides. For example, `VIN-/CS` and `VIN- / CS` both refer to `CS`, while `VIN- /CS` refers to `/CS`.

A connecting hyphen (`psu-main`), a suspended hyphen in a paired title (`Over- and under-voltage`, `Pre- & post-test` or `Input- or output-stage`) or a spaced dash between title parts (`PSU - 5 V`) separates words. The app keeps the sign on uppercase pin labels like `INPUT-` and on other unrecognized pairs. A spaced dash between title parts also separates words after a symbol or closing quote, as in `Load 50% - 5 V`. After a comparison or range marker, as in `Trip > - 5 V` or `Sweep 0 V → - 5 V`, the dash belongs to the value. For negative voltages, write `PSU -5 V` or use a minus sign (`−`).

If a name like `Module 3E 2` does not match `module-3e-2`, open the intended suite and load its draft there.

</details>

## Save and share

Use version 6 of Procedure Review on every workstation before sharing new drafts, backups or collections. It reads earlier valid files, including unmarked backups. Version 5 and earlier cannot read drafts that store shared code once, so they refuse new files and ask for a newer version. Builds before version 5 could also apply an edit of an excerpt to the wrong source. This build rejects conflicting manual passages and incomplete written sign-offs. Export your existing reviews before replacing the page. Keep those exports if you need to return to an older build.

Submitted changes are stored in IndexedDB in the current browser. Navigation preferences use local storage. The save stops if another tab renames or removes the suite or its collection, or changes the collection’s auditor while you are reviewing. Reopen the project from **Projects**, check the suite and review the change again. Imports also check the saved version before reporting an unchanged draft. If another tab changed it, reopen the project or collection and retry the import. If a save fails, the dialog stays open and the last committed project stays intact. If the browser clears its storage while a page is open, that page can still export what it shows. File mode means browser storage was unavailable. In that mode, export before closing the tab or changing projects.

**Export → Download project backup** writes a versioned JSON history including source excerpts and decisions. **Projects → Open a file** replays a trusted backup as a new copy after you confirm it. Reviewer names are self-reported and backups are unsigned. Use your team's controls for attribution, release approval and file integrity. **Download full checklist handoff** includes every test, current references, unanswered questions and history even under a filter. It omits the code fields. Notes may contain proprietary text.

If a folder holds several backups of a manual suite, the import report names the older backups and keeps the continuation, even across a rename or the first draft. Different collection exports can give one suite different IDs. The app compares the saved review history across files. To keep two suites with shared history separate, list them together in one collection. Import that collection first, then load any additional work from the intended suite’s menu. Use the same menu if the app reports a previous suite name. If the histories branch, compare them separately and load one at a time.

An empty template can travel in the same folder as a completed project backup. A matching backup with review history takes priority, including a withdrawal. If the template also renames a suite, check the import report. You may need to import the collection separately to confirm the rename, then load the backup from that suite’s menu.

If a project download names a different board, the app may hold back both that file and another backup that shares its findings. Compare them before loading either one from the intended suite’s menu. A browser suffix such as the number in **Board_A.project (1).json** does not change the board name. A date added before **.project.json** becomes part of the board name. To organize backups by date, keep the original filename in a dated folder.

If a collection file gives a manual copy the same suite ID as the original, check the project names before applying work from one to the other. Cancel to keep them separate. A copy can share every earlier decision with the original.

**Restore as copy** creates an independent project. When a manual copy returns with additional work, the import report identifies the original even if both have changed. If shortening a long name hides the copy suffix and the names collide, the report explains why the copy was refused. To update one of those suites, load the project backup from that suite’s menu.

Keep the browser profile, exports and drafts on an approved workstation. Storage and files are unencrypted by this app. Browser data may be cleared or evicted. Back up before changing browsers or moving the app. Use the buttons beside each project and collection under **Projects** to rename it or delete it from this browser. An open collection has the same choices under **•••**. Deleting a collection keeps its reviews under **Projects** unless you choose to delete them too. A review that another collection also lists always stays. **Projects → Clean up** lists every project outside a collection, such as those left behind by a deleted one, and deletes the ones you select. Projects with review work are listed separately. Removing a suite from a collection also offers to delete its review. Deletion cannot be undone, so export a backup or collection file first if you need one. The start page returns after you delete what is open. Clear site data for the dedicated origin when finished. The start page and **Projects** show the app's version and build. Backups and collections record the version they need. An app that is too old does not load them and says which version to get. Compare build codes to check that everyone has the same copy. Builds from before version 2 do not have this check. Projects support up to 2,000 tests and 20,000 operations within 24 MiB of serialized history. One draft can be up to 4 MiB. A collection file can be up to 200 MiB, with the same limits for each review in it. The app reserves another 10 bytes per project and 2,010 bytes per collection for version markers so older backups that filled the limit can still be saved and reopened. The app checks the limit before saving imports, edits and review decisions. Saving a finding or sign-off reads the other suites in each linked collection, so larger collections can take longer to save. If a change would make a collection too large to open again, export the existing collection and split it before retrying the change. Split larger migrations into suites.

## Build agent drafts

Give an agent [the prompt](AGENT-PROMPT.md), [plan schema](plan.schema.json), [example plan](example.plan.json) and approved source snapshots. Use stable project and test IDs and list legacy versions newest first. The first represented version for each test is its default primary, which the app opens for comparison. If the newest rewrite is unfinished, list the older finished version before it and say so in the name of the unfinished one, for example “2024 rewrite (unfinished)”. Settle the order and the names before the reviews start, because a new name reopens every review that shows the version, and a new order reopens those that show both versions. The first excerpt of the primary is the entry point. Use separate excerpts for helpers and supporting files. Either side can hold several excerpts. A citation can carry a `comment` for its lines, a `match` number shared by related sections and a `quote` copied from the cited lines. The extractor checks quotes against the cited lines and ignores whitespace, even inside string literals. If two lines differ only in spacing, check the line numbers by hand and include distinguishing context in the quote. Drafts without these fields still open. Earlier builds of the app reject drafts and backups that use them.

Each note has one of four kinds. An **observation** is a fact visible in the code. An **inference** is the agent's interpretation. A **question** needs a decision about something missing or unclear. A **conflict** means two cited sources contradict each other. Questions and conflicts block sign-off. No kind is required. An observation or inference can carry an `ask`, a clarification the agent would like. The app highlights it and lists it at sign-off without blocking. Use one-based inclusive line ranges.

### Target overlapping passages

Citations can share any number of lines. Count absolute lines in the original file. Comments and wrapped rows never count as source lines. A numeric citation’s `quote` checks for text somewhere in the selected range, so an off-by-one range can still pass that check.

For precise boundaries, put an `anchor` in a plan citation instead of `from` and `to`. Copy consecutive complete lines from the excerpt. These two citations in the example’s `port` excerpt resolve to lines 6–7 and 7–8.

```json
[
  { "excerpt": "port", "anchor": "SetLoad(50);\nWaitMs(250);", "comment": "The delay starts after load selection." },
  { "excerpt": "port", "anchor": "WaitMs(250);\nvar v = ReadRms();", "comment": "The read follows the delay." }
]
```

Each anchor must match exactly once within its excerpt. The extractor ignores leading and trailing whitespace on each line and preserves internal spaces and blank lines. Start and end on nonblank lines. If a match repeats, add context or use explicit line numbers. The extractor writes ordinary absolute ranges into the review JSON. Inspect the resulting ranges and use `--verify` before handing off.

From this directory, use a UTF-8 shell such as Bash or PowerShell 7.4+ and a new output path.

```sh
node extract.cjs example.plan.json fixtures > draft.json
node extract.cjs example.plan.json fixtures --verify draft.json
```

Review the plan's paths first. Point the extractor only at a curated read-only directory of approved UTF-8 snapshots. The extractor embeds the requested text and hashes the complete original files. An excerpt of more than 80 characters that several tests show is written once, so each of 150 tests can show the same full helpers. Give every test the same first and last line for it, because two different ranges are two excerpts. Shorter repeated excerpts are written once only when the draft would be too large otherwise. A draft can be up to 4 MiB in this form, measured without indentation. The extractor leaves the indentation out when the draft needs the room. The app keeps drafts in the same form, so it refuses one from another tool that would be larger than that. Drafts from earlier extractors still open and keep their reviews. Verification compares the entire draft against a fresh extraction. Confirm the revision labels and the agent's reasoning separately. The browser checks schema, citation consistency and ranges without reading local source files. No agent service is required.

Open `draft.json`, not the plan. **Open a file** starts a new project from it. **Import agent draft** inside a project asks whether to add to that project or start a new one, and defaults to a new one while the example is open. Drafts use the [review format](review.schema.json). The app also opens UTF-16 files from Windows PowerShell 5.1, but that shell can garble symbols such as Ω. Run `--verify` on those files first. Stable project and test IDs refresh matching tests. Unchanged drafts retain reviews. Changed inputs, including changed full-file digests, reopen affected reviews. Existing questions remain tracked even if a new draft omits them. Missing tests are retained. Imported code is read-only. Regenerate the draft to supply missing target code. The extractor limits individual source files to 8 MiB, total input to 32 MiB, individual excerpts to 300 lines and 30,000 characters, and drafts to 4 MiB. All code that the tests of one draft show can have up to 64 Mi characters together, counting shared code once for each test.

When a draft omits tests, the collection import report shows how many were kept. If you refresh a draft inside a project, the save message shows the count for that draft, even if nothing else changed. The workbook still includes each test and any sign-off for its last reviewed revision. To document an omission before exporting, use **••• → Record a finding** on the test.

## Verify the build

`node --test tests/review.test.cjs tests/collection.test.cjs` checks extraction, offline packaging, trust boundaries, review history, collections and the Excel export. These tests also run through the repository's CI tooling suite. For browser checks provide Playwright from your approved development environment. Use its installed Chromium or set `CHROMIUM` to a Chromium executable. From this directory run `node build.cjs dist` followed by `node tests/browser.cjs test-output dist`. The harness serves the generated page from memory at an isolated origin with browser networking offline. It captures wide and narrow screenshots, verifies citation ranges against the fixtures, tests backup recovery, and simulates stale writes and save failures.
