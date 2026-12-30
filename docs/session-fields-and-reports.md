# Session fields and Typst reports

A program can collect typed values during Operator session confirmation and register its own report kinds. The [Advanced Fixture Procedure](../examples/AdvancedProcedure/README.md) uses a required job order number and renders it in a separate Job Order Report.

## Collect a value before Run

In Authoring, select a program, open **Instruments → Session fields** and choose **Add field**. Enter the ID, label and type. Select **Required** only when this program needs an answer. Use **Check example** to see the JSON value Operator would save. Choose **Apply field**, then **Save all**. The example stays in the editor. To edit a compiled program by hand, put the definitions in its `<plan-id>.program.json` sidecar beside the saved TapPlan.

```json
{
  "requireSerial": true,
  "requireOperator": true,
  "sessionFields": [
    { "id": "jobOrderNumber", "label": "Job order number", "kind": "string", "required": true },
    { "id": "lotSize", "label": "Lot size", "kind": "number" },
    { "id": "retest", "label": "Retest", "kind": "boolean" }
  ],
  "reportKinds": ["status", "job-order"],
  "defaultReportKind": "status",
  "reportTemplates": { "job-order": "reports/job-order.typ" }
}
```

Field IDs are case-insensitively unique and cannot reuse `serial`, `partNumber`, `revision`, or `operator`. Enter numbers with a decimal point. Boolean entries allow either true or false. Blank optional fields are omitted. Use strings for identifiers such as an FT number or job order number to preserve leading zeros. The legacy `requiredFields` list still controls the built-in fields. Authoring preserves the custom definitions when saving the sidecar.

The values are frozen when the operator confirms the session. A new session or program selection clears the prior program's confirmed entries. A procedure step can read `IStepRuntime.SessionFields` or the protected `SessionFields` property on `RuntimeAwareTestStep`. With a bound `HardwareDut`, the same values are available through `HardwareDut.SessionFields`. These dictionaries contain JSON scalar values, so a step can use `GetString()`, `GetDecimal()`, or `GetBoolean()` as appropriate. The application persists the values as `sessionFields` in `run.json`. For input collected at a particular execution step, use `IStepRuntime.RequestInteraction`.

## Keep the station, fixture and DUT separate

Use program-defined fields for the details a procedure needs. For example, a board acceptance program can collect the bench and fixture IDs independently of a lot number and the DUT's own serial. Each of the first three entries below can be left blank. A maintenance program can declare only the fixture entry, and a program that needs none of them can omit them all.

```json
{
  "sessionFields": {
    "version": 2,
    "fields": [
      { "id": "stationId", "label": "Station ID", "kind": "string", "choices": ["Bench A", "Bench B"] },
      { "id": "fixtureId", "label": "Fixture ID", "kind": "string", "pattern": "FX-[0-9]{3}", "hint": "Example FX-007" },
      { "id": "dutLot", "label": "DUT lot", "kind": "string" },
      { "id": "workOrder", "label": "Work order", "kind": "string", "pattern": "WO-[0-9]{5}", "required": true },
      { "id": "f_ref", "label": "Reference frequency", "kind": "integer", "minimum": 50, "maximum": 500, "unit": "Hz", "required": true }
    ]
  }
}
```

For DUT serial `DUT-42`, the saved record can contain the following values.

```json
{
  "dutSerial": "DUT-42",
  "sessionFields": {
    "stationId": "Bench B",
    "fixtureId": "FX-007",
    "dutLot": "0042",
    "workOrder": "WO-00042",
    "f_ref": 250
  }
}
```

DUT history continues to use DUT identity and the plan. Changing the fixture leaves that history together. Two DUTs tested on the same fixture keep separate histories. Enter only the real DUT serial, part number and revision in the built-in DUT fields. Station and fixture entries cannot satisfy identity requirements, configure instrument routes or change the station health profile. External physical programs still require the DUT serial and operator, including external station health programs. Serial-free station health smoke remains available when the mock program permits it.

The Worker checks required session fields before every run, simulated runs included. Operator and deployment smoke supply them. A custom runner that calls `OpenTapWorkerClient` itself must set `DutIdentity.SessionFields`, or the run is refused with `Execution requires confirmed session field`. The Advanced Procedure example runner shows how.

## Choose constraints and migrate existing programs

- `integer` accepts an optional sign and digits. For the example above, 50 and 500 pass, while 49, 501 and 100.5 fail. `number` accepts invariant decimal input. Limits are inclusive, use decimal precision and may be one-sided. Integer limits must be whole numbers. `unit` is a numeric display label of up to 32 characters. Enter just the value in Operator.
- `string` permits either a list of 1–64 distinct, case-sensitive choices (up to 120 characters each, one per line in Authoring) or a pattern. Patterns use the .NET non-backtracking engine with a 100 ms match timeout. Match the entire trimmed value, using at most 256 pattern characters. Lookarounds and backreferences are unsupported. For example, `WO-00042` matches the work order above and `WO-00042X` fails.
- All kinds accept a printable `hint` of up to 240 characters. Values are trimmed and limited to 1,024 printable characters. Optional blanks are omitted, including a cleared selection. Each confirmation freezes JSON strings, numbers and booleans for this run. The same checks apply to smoke input and direct launch.
- To bind a spectrum envelope by session value, use a `number` or `integer` field such as `f_ref`. Match the frequency unit and use **Preview resolved bands**. A string containing digits is ineligible. Choose [offset or proportional frequency scaling](advanced-instrument-workflows.md#frequency-dependent-spectrum-acceptance). Proportional scaling requires a positive value and scales the maximum sample gap along with the band edges.

Existing arrays of basic fields need no migration. Authoring writes the version 2 object when an integer or any new attribute is present. When editing by hand, move the **whole** array into `sessionFields.fields` and set `sessionFields.version` to 2. Leave the smoke input map and saved run format unchanged. Older array readers reject the object. Use matching Authoring, Deployment, Operator and Worker builds and replace the complete prepared folder. Its receipt declares `session-fields-v2`, or `bench-references-v1+session-fields-v2` when golden references are also required. A binding with an explicit frequency mode adds `+spectrum-frequency-v2` to either capability. For rollback, restore the prior matched release and its complete program and receipt together.

## Bind a report kind to a template

List the kinds the program should generate in `reportKinds`. Select the kind Results opens first with `defaultReportKind`. Add the plan-relative entry point of each program-provided kind to `reportTemplates`. The entry point must be a `.typ` file under `reports/`.

```typst
#let run = json("run.json")
#let fields = run.at("sessionFields", default: (:))
= Job Order Report

*Job order number:* #fields.at("jobOrderNumber", default: "Unavailable")
```

Place imports and their assets in `lib/` beside the entry point. For example, `reports/job-order.typ` can import `lib/header.typ`, stored at `reports/lib/header.typ`. Include every shipped entry point and library file in the plan's `programAssets` in Authoring's `authoring.json` or a compiled program's `station-deployment.json`. Use **Build & package** or the station deployment recipe to distribute the assets with the plan.

A station can supply a fallback for a requested kind by adding `reportTemplates` to its `settings.json`. Its paths are relative to the station data directory's `reports/` folder. When building a deployment recipe, list the files to install under `reportAssets` and point `stationSettings` at the settings seed.

```text
station-deployment.json
station-settings.json       reportTemplates maps job-order to job-order.typ
reports/
  job-order.typ
  lib/header.typ
```

The program mapping takes precedence over the station mapping. The existing built-in status and certification templates apply when those kinds have no explicit mapping. An unmapped custom kind blocks Run with a configuration error. Explicit template assets are copied into the run's `report-assets/` directory at startup and recorded by SHA-256 in `run.json`. Keep that directory with the saved run to regenerate its custom PDFs after a program or station update. The bundled [Typst plot library](typst-report-chart-generation.md) is available to custom templates.

## Set plot defaults for one program

Add `reportPlotPolicy` to the program sidecar. For example, a station health check can request a count of eligible captures with no figures.

```json
{
  "programKind": "stationHealth",
  "reportPlotPolicy": { "typedCap": 0 }
}
```

An acceptance program on the same station can request eight figures and a logarithmic frequency axis.

```json
{
  "reportKinds": ["status", "certification"],
  "reportPlotPolicy": {
    "embedPlots": true,
    "typedCap": 8,
    "logFrequency": true,
    "prioritizeAcceptance": true
  }
}
```

Supply at least one field or omit the object. Use the exact field names once each, booleans for switches and an integer from 0 through 64 for the cap. Unknown fields, wrong types and null values block loading. Authoring preserves these settings through draft, compile and export. Configure them in the source sidecar before importing the plan or in the draft's `sidecar` object before compiling. Keep the compiled pair and receipt together.

Operator resolves **each field** in order of precedence. Command line wins over environment, then an explicit `settings.json` key wins over the program, then the built-in default applies.

| Program field | Station key | Built-in value |
| --- | --- | --- |
| `embedPlots` | `embedPlotsInReport` | true |
| `typedCap` | `reportTypedPlotCap` | 4 |
| `logFrequency` | `reportLogFrequency` | false |
| `prioritizeAcceptance` | `prioritizeAcceptanceReportPlots` | false |

A station value wins even when it equals the built-in value. Setting the station cap to 2 selects two figures for either program when both have at least two eligible captures. When the station disables plots, the built-in report keeps the **Plots** heading and displays "Plot section disabled." It omits figures and counts. A station recipe's existing `reportPlotPolicy` sets all four keys together. Omit it to inherit the seed. To set only some keys, use the station settings seed. Check **Settings sources and diagnostics** for the source of each setting. Saving unrelated settings preserves inheritance.

Earlier releases wrote all four keys to `settings.json` on every save. After an upgrade, those keys still count as station choices, so the station ignores the program's values. To use the program's values, stop Operator, back up `settings.json`, then remove the keys that the station should inherit.

Built-in reports apply one cap across all eligible series. With priority enabled, exact acceptance matches come first, including failed evaluations. The report lists rendered and eligible counts, identifies each capture omitted by the cap and lists incomplete series separately. A zero cap retains those counts. The full samples and evaluation data remain in the run. Custom reports can import `report-plots` from `lib/plot/report-plots.typ` to follow this policy.

Operator records the resolved policy as `initialPlotPolicy` at admission. Each working artifact stores its own `plotPolicy`. Preview, regeneration and compilation for signing keep the working policy for that kind. New report kinds on the same run use its initial policy. A suite aggregate uses the station policy for its first report and keeps that policy on regeneration. Each child retains its own settings. Diagnostic selections still allow only unsigned status reports. Issued PDFs remain unchanged.

### Upgrade and rollback

Upgrade Authoring, deployment tools, Operator and the report library together before exporting defaults. New Authoring drafts use schema 5 and new runs use schema 11. The current release reads older drafts and preserves writable run schemas 5 through 10. Versions 5 through 7 retain their original versions without an initial policy. Version 8 introduced that policy. Version 9 introduced explicit skipped observations. Version 10 added explicit spectrum frequency modes. Version 11 adds the planned and waited seconds of timed waits.

For each report kind, regeneration uses the working copy’s saved settings, then the newest issued revision with recorded settings, then the run’s initial settings. Revision numbers determine which copy is newer, even if the list is out of order. Existing issued PDFs remain unchanged.

If no policy was recorded, previewing an existing working copy keeps the legacy layout of up to four plots, a linear frequency axis and no acceptance priority. The station still controls whether plots appear. Without a working copy, preview uses the current station settings. Generating a working report in either case applies and records the current station settings for future use.

Older station settings files often contain all four keys, including defaults written automatically. Operator preserves each one as an explicit station choice. Back up the file before changing it. In **Settings**, expand **Report plot settings**, check **Use program** beside the choices you want each program to supply, then select **Save all settings**. If a program omits a choice, the built-in value applies. To pin a station value again, clear **Use program** and save, even if the displayed value is already correct. Environment and command-line overrides lock their respective rows. Remove those overrides at the source and restart Operator to edit the rows.

The figure limit controls how many plots are drawn. The worker still receives the complete run. Test your largest expected run with the intended template before rollout. In one scripted test, eight channels with 1,001 samples each and 64 channels with 20 samples each compiled successfully. A run with 64 channels and 1,001 samples each exhausted worker memory even when limited to eight figures. These examples describe the tested inputs and do not establish a universal size limit.

The v1 bench receipt requires `report-plots-v1` or `bench-references-v1+report-plots-v1` for a program with reference rules. A reference-dependent plan still requires its runtime guard. Older receipt readers that know only standard and reference programs reject both new tokens. Loose files and old packaging tools can bypass this check and silently ignore defaults. Keep such programs in a separate installation with the matching release. For rollback, preserve upgraded data, drafts and issued evidence separately and restore the earlier tools, data copy, library, program and station settings together. Never downgrade version fields by hand.

## Read run data in large reports

The report worker provides a virtual `run.json` for each template. It includes the full `reports` history and attestations for other report kinds. Prior attestations for the kind being compiled are omitted. Use `sys.inputs.attestationDetail` for the current party and print `sys.inputs.proofInstructions` for the current proof.

When you compile a template preview, the report service captures the run data before it queues the work. An ordinary save of identical run data refreshes the backup and leaves the preview valid. If a save, backup recovery or retention cleanup changes the saved run while the preview is queued or rendering, the application discards the preview. Reload the run and request a new preview. If retention removed the run, the preview cannot restore it.

Opening an existing PDF in Operator displays a snapshot of that PDF. After regenerating the report, open the new copy to see its pages.

The bundled status and certification templates receive one copy of the run data. A custom template, saved template snapshot or station library override also receives the same JSON in `sys.inputs.runJson` for compatibility. To send only the virtual file for a new custom template, put this exact comment on the first line of its entry point.

```typst
// HardwareTest: run.json-only v1
#let run = json("run.json")
#run.planName
#sys.inputs.proofInstructions
```

Test your largest run with the actual template and libraries installed at the station. In a 12 MB test, sending two copies sometimes exhausted the worker's memory even when the bundled template rendered successfully. A station library override alone can cause this with the bundled entry point. The size that fits depends on the template and the data. Opt in on a new entry point for future large runs. Changing the live template does not update saved snapshots.

First migrate every imported helper that uses `runJson`, including dynamic lookups through `sys.inputs.at(...)`. A helper under `lib/` can read `json("/run.json")` from the virtual root. An older application treats the first line as a comment and supplies both inputs. Remove the comment to restore both inputs for future runs. Leave the copies in saved `report-assets/` directories unchanged.

### Update the report worker

Deploy the application and `HardwareTest.Report.Worker` from the same build. Follow the [worker provisioning steps](report-worker-isolation.md) on each station.

The updated worker compiled a test report that read a 17,100,006-byte UTF-8 file through a single escaped JSON string. The previous worker reported an out-of-memory error on the same input. This test covered file delivery only. Rendering the data as a table or plot can require additional memory. The JSON format and legacy `sys.inputs.runJson` contract stay the same. Both copies count toward the 64 MiB combined input limit. JSON escaping can push the serialized request over its separate 96 MiB limit. A request within both limits can still exhaust the worker's memory or time budget.

Before rollout, preview a copy of your largest run with the station's actual templates and libraries. Check the first and last readings and any non-ASCII labels. Repeat with a legacy template that reads `sys.inputs.runJson` if you use one. To roll back, restore the previous application and worker together and repeat the checks. Large requests may again run out of memory. Keep the original run and saved assets unchanged.

## Move saved report evidence safely

Keep a run directory together with its `run.json`, working PDFs, `issued/` history, attestation sidecars, snapshots, and `opentap-results/` files. New run and suite records store those evidence locations relative to each member's run directory. The application binds them to the independently selected run directory when loading, then reads report evidence through a verified file handle and a private snapshot. Filesystem links, hard-linked files, non-regular files, paths outside the role-specific directory, and ambiguous revision metadata are refused.

Older records with absolute evidence paths can be migrated without changing signed sidecars or snapshots: open them in their original contained run tree and save the record once, then move the complete runs tree. The save rewrites only location fields in `run.json` and embedded suite members as relative paths. An absolute path already outside the owning run directory is treated as tampered evidence and cannot be migrated by the application.

## Refresh saved run history

The first Results list reads and validates each complete run. A station's `FileRunStore` keeps up to 512 immutable summaries in memory, scoped to its runs directory and execution mode. Each entry allows up to 16,384 characters of summary text and bound report paths. Larger entries and runs beyond the limit still appear in the list and go through the full reader again.

Every refresh streams the entire primary `run.json` through SHA-256 before reusing a summary. The absolute path, schema and validator versions, and digest must match. The store checks the opened file against its current name and repeats the file checks for working PDFs, issued PDFs and snapshots. This avoids rebuilding sample objects on a hit. Large histories still require reading all the JSON, so storage speed matters.

A changed run, regenerated report or attestation goes through the full reader on the next list. Missing or malformed primaries follow normal backup recovery. A replacement during verification retries against the new document. A completed scan drops missing and unreadable entries. Detail, qualification, signing and retention continue to read the underlying records independently.

Restart the application to clear the summaries. To roll back this optimization, redeploy the previous application build. There is no cache file, data migration or change to saved evidence format.

## Verify the example

1. Run the Advanced Procedure Operator demo. Select **Advanced Fixture Procedure (Simulation)** and enter `00042` in **Job order number** while confirming the session.
2. Run the full simulation and complete the handoffs and three configuration prompts.
3. Open the **Job Order Report** under **Results**. Check that it prints `00042`. The run JSON contains `"jobOrderNumber": "00042"`, and the `session.job-order` event shows what the procedure read in Worker.

To run the automated Operator journey on Linux x64, stage the demo and point the headless test at the staged tree.

```sh
dotnet build examples/AdvancedProcedure/Runner -c Release -r linux-x64
stage="$PWD/artifacts/session-report-verification"
dotnet run --no-build --project examples/AdvancedProcedure/Runner -c Release -r linux-x64 -- \
  stage examples/AdvancedProcedure/Program "$stage/operator" "$stage/station"
HT_ADVANCED_DEMO_REVIEW_DIRECTORY="$stage" \
  dotnet test tests/HardwareTest.E2E.Tests -c Release -r linux-x64 \
  --filter FullyQualifiedName~AdvancedDemoSessionReportTests
```

### Programs with several required features

A bench receipt lists the required features in a single value. The order is golden-reference acceptance, report plot defaults, constrained fields, then proportional spectrum frequencies (`spectrum-frequency-v2`). For example, a program with both a plot policy and constrained fields needs `report-plots-v1+session-fields-v2`. Adding reference rules changes that requirement to `bench-references-v1+report-plots-v1+session-fields-v2`. Keep the matching Operator and Authoring release together. Programs using a single feature keep their existing receipt value.
