# Advanced fixture procedure

This optional OpenTAP example tests a simulated signal board. It demonstrates how a procedure engineer can organize a long test, share fixture prerequisites, maintain switch mappings and pass criteria alongside the plan, and publish both evaluated rows and multichannel capture evidence.


## Start a product test set

Use the **advanced test set** source path when you own a custom DUT plugin, a developer or CI runner, and a larger authored procedure. It derives a runnable product exercise from this fixture with its own namespace, plugin package, program ID and stable step IDs. It keeps the rail and harness checks, the DUT handoff and signal checks, and one differential ladder with an explicit vector report.

From a clean, reviewed checkout with the pinned SDK and Node runtime:

```text
node tools/ci/advanced-test-set.ts SignalBoard
cd examples/SignalBoard
```

Follow the generated `README.md` to build the locked projects, seed the plan once, open a package-backed Authoring workspace, and install a simulated station. The worktree supplies the pinned source and build props. Keep the product's `Plugin/`, `Runner/`, `Program/`, notices and station recipe together in source control. The full fixture below shows additional suites, typed acquisition, operator-selected configurations and depth beyond the product exercise. An existing OpenTAP project can keep its own original plan and plugin source and adopt the same explicit asset, lock and verification steps. [Build and deploy from approved source](../../docs/source-deployment.md)


## Open the demo from source

Run either command from the repository root with the .NET SDK pinned in `global.json`. Use two terminals to keep both apps open. The source runner builds with the public packages by default. [Build from approved local copies](../../docs/source-deployment.md#use-the-cohort-for-local-builds)

```sh
dotnet run --project examples/AdvancedProcedure/Runner -c Release -- demo authoring
dotnet run --project examples/AdvancedProcedure/Runner -c Release -- demo operator
```

- **Authoring** builds and opens the demo workspace with its plugin already installed. Go to **Sequence** and switch between **Procedure** and **Data tables**. Search for `rail-logic` to explore a measurement, its route, and its bounds.
- **Operator** builds a separate app copy, stages the saved plan and tables, and enables simulated instruments. In **Run**, select **Advanced Fixture Procedure (Simulation)**, enter a job order number such as `00042` at session confirmation, and run the full procedure. Confirm the simulated handoffs and choose **Crossed**, **Terminated**, and **Loopback** in any order.

After the run, open the **Job Order Report** from **Results**. The PDF and `run.json` retain `00042` exactly. The procedure also records a `session.job-order` event from the value it receives in Worker. [Configure session fields and report templates](../../docs/session-fields-and-reports.md)

The workspace and station evidence are kept under `artifacts/advanced-procedure-demo/<rid>/`. Save changes in Authoring and reopen the Operator demo to run the saved revision. The launcher reuses the workspace across runs. Start with a fresh workspace to see the updated sample or merge the program sidecar, the two fixture handoff steps and their assets into your saved workspace.

**Install self-test loopback** displays the fixture diagram and a safety instruction. At **Connect the DUT**, watch the simulated voltage change before continuing. When the run completes, open the dBV spectrum in Results to see the envelope and view the three-band summary in the status PDF. [Configuration and authoring guide](../../docs/station-transport-and-acceptance.md)

To maintain the example's three-band envelope in Authoring, select the imported procedure, open **Instruments → Spectrum acceptance envelopes**, and open `fixture-dbv`. This uses the same limits and revision data as Results and the status report. The example deployment remains simulated. Physical stations can commission their native GPIB routes with `nativeGpibEndpoints` in the deployment recipe or from Operator Settings.

## Deploy from a pinned release

Use `station-deployment.json` to build a portable payload and validate a fresh installation. Copy the matching `hardwaretest-release.json` from the test-set starter and its platform archive into `examples/AdvancedProcedure/release/`. Build the fixture plugin for the same runtime identifier as the archive. For example, from the repository root on Linux x64:

```sh
dotnet build examples/AdvancedProcedure/Plugin -c Release -r linux-x64
HardwareTest.Deploy assemble examples/AdvancedProcedure/station-deployment.json artifacts/advanced-payload
HardwareTest.Deploy install artifacts/advanced-payload artifacts/advanced-station
HardwareTest.Deploy smoke artifacts/advanced-station artifacts/advanced-evidence
```

Use the CLI from the extracted release's `tooling/deploy/` directory. The smoke recipe uses simulated hardware and responds to the fixture's configuration prompts by step and field ID. It saves the complete run with Capture and Evaluated CSVs and status and certification PDFs. The source runner's `verify` command covers additional fixture-specific rejection and failure cases. [Station deployment workflow](../../starters/test-set/README.md)

## Deploy from reviewed source

Build the native kit from an approved commit and NuGet feed. Then build the fixture plugin, deploy the checked-in plan and data tables, and run the scripted acceptance check with the same command.

```text
node tools/ci/source-deployment.ts station ../hardwaretest-kit examples/AdvancedProcedure/station-deployment.json ../advanced-station --nuget-config /approved/NuGet.Config --build-project examples/AdvancedProcedure/Plugin/HardwareTest.Examples.AdvancedProcedure.csproj
```

[Build the native kit and prepare approved dependencies](../../docs/source-deployment.md)

## Stage or verify manually

Use a matching desktop app, Worker, and example plugin built from this checkout. The example stays outside the default program catalog until it is staged.

From the repository root on Linux x64:

```sh
dotnet build src/HardwareTest -c Release -r linux-x64
dotnet build examples/AdvancedProcedure/Runner -c Release -r linux-x64 -p:RestoreLockedMode=true

app=src/HardwareTest/bin/Release/net10.0/linux-x64
data="$PWD/examples/AdvancedProcedure/AppData"
example=examples/AdvancedProcedure/Program

dotnet run --no-build -c Release -r linux-x64 --project examples/AdvancedProcedure/Runner -- stage "$example" "$app" "$data"
dotnet run --no-build -c Release -r linux-x64 --project examples/AdvancedProcedure/Runner -- inspect "$app/Programs/advanced-procedure.TapPlan"
dotnet run --no-build -c Release -r linux-x64 --project examples/AdvancedProcedure/Runner -- verify "$app" "$data"
dotnet build src/HardwareTest.PlanValidate -c Release -r linux-x64
validator=src/HardwareTest.PlanValidate/bin/Release/net10.0/linux-x64
cp -a "$app/Packages" "$validator/"
"$validator/HardwareTest.PlanValidate" --strict --opentap-plugin-dirs "$data/plugins/AdvancedProcedure" "$app/Programs/advanced-procedure.TapPlan"

HARDWARETEST_DATA_DIRECTORY="$data" \
HARDWARETEST_OPEN_TAP_PLUGIN_DIRECTORIES="$data/plugins/AdvancedProcedure" \
HARDWARETEST_USE_MOCK_VISA=true \
HARDWARETEST_EXPORT_OPENTAP_RESULTS=true \
"$app/HardwareTest"
```

Use the matching RID and executable suffix on Windows and macOS. The standalone validator uses the OpenTAP package metadata from the app build. The example declares `System.IO.Ports` as a NuGet dependency. The .NET SDK selects the serial runtime assets for the target runtime identifier, and the staging command copies those assets with the compiled OpenTAP plugin. It installs the plan and sidecar in the app's `Programs` directory and places the two tables under `Programs/tables/advanced-procedure/`. Keep the plan-relative layout if distributing the example manually. The desktop and Worker must see the same trusted plugin directory. Restart the app after staging.

In **Run**, select **Advanced Fixture Procedure (Simulation)** and confirm a DUT serial and operator. Continue through the simulated harness and DUT handoffs. At the configuration prompt, select `Crossed`, `Terminated`, and `Loopback` in any order. Only outstanding configurations appear in the list. The prompt title shows how many configurations are complete. Use the full procedure when running this plan. A narrower **Run Selected** request stops before measurements because its required sections are outside the selection.

## Procedure layout

| Section | Suites and evidence |
| --- | --- |
| Station bring-up and self-test | Logic, data, then analog supply. Each simulated rail checks leakage to ground and the enabled rail against its setpoint. The logic rail also checks for a logic-to-data bridge before supply enable. A supplies-off harness handoff precedes power and data continuity, shield isolation, consecutive resistance samples, and worst adjacent-sample change. |
| DUT connection and basic checks | A second supplies-off handoff precedes the DUT identity, ping and status commands, clock waveform, and high and low levels. |
| Differential and loaded analog | The modeled tracking trace reaches a settling trigger before the paired waveforms begin. The ladders report converted drive, mean settling rate, unloaded and loaded VRMS, gain, load strength, spectral residual in dBc, signed point and step changes, span difference, and curve score. The load suite captures command and current together to measure onset delay, clamp and reclamp timing, peak current, pulse width, and DUT sensor agreement. |
| AC equalization and attenuation | A shared capture compares reciprocal paths at two impedances. The simulated load scale changes raw VRMS. Separately, saved per-route corrections apply to attenuation, equalization, and ladder comparisons. |
| Counters and embedded digital | Recorded baseline and post-trigger counts yield observed increments and accumulated span. The final count is compared with DUT readback. Two simulated generator signals and a digitizer trace share one timebase. The decoder records the expected and actual words and separately checks waveform levels, individual-edge shape, and pulse timing. |
| Instrument Components results | A real 33220A driver programs simulated Vrms readback with an explicit tolerance. The fixture publishes the same versioned tables used by the upstream scope, spectrum, counter, DMM and switch steps. Acquisition and device commands stay in memory. |
| Operator-selected configurations and cleanup | Remaining configurations execute once in the chosen order. Separate start and completion events identify an interrupted configuration. Fixture reset runs on completion, a failed prerequisite, or cooperative cancellation. |

In the Run step list, open **Differential and Loaded Analog**, **Differential Spectrum**, then **Waveform and curve results**. The two independent measurements in this group both run when either returns a failing verdict. The path above the list opens any parent group. Select the group or the settled ladder measurement and open **Chart** to choose a capture trace, or find the same waveform under **Waveforms** in the saved result.

Select `diff-response.capture.ladder.measured`, then choose `ladder.golden` under **Overlay**. The orange lines show the permitted measured voltage at each ladder index, computed from the configured reference and the two `referenceDelta` limits. **Measurements** shows the separate aggregate curve score in points. The Capture table publishes `CoordinateBasis` so the Operator can pair traces aligned to the same event or sample ladder. Settling start and acquisition start use distinct bases. For captures saved before this field existed, overlays require the same step and metric. In saved **Waveforms**, **Overlay** also lets you load compatible captures from another saved run of the program.

The station and DUT prerequisite sections execute once per full run. A failure in either section gates all subsequent sections. Later measurement failures still allow independent sections to collect evidence. The root owns the simulated fixture and serial resource. Individual measurement classes consume a case row, capture data, evaluate named criteria, and publish verdicts.

## Change a route, criterion, or measurement

- [Station table](Program/tables/advanced-procedure/station.json) holds logical switch routes, nominal simulator observations, recorded counter readings, and saved AC calibration by path and impedance.
- [Test table](Program/tables/advanced-procedure/tests.json) maps case IDs to routes, stimulus values, reference traces, and bounded criteria. Each measurement class documents the expected criterion names and units. Limits are inclusive.
- [Procedure source](Runner/ProcedurePlan.cs) defines the setup dependencies and suite tree. [Plugin source](Plugin) contains the isolated measurements. To regenerate the checked-in TapPlan after changing its structure, run the example runner with `generate examples/AdvancedProcedure/Program`.
- Run `inspect <TapPlan>` before staging edited data. It validates the joins and prints effective routing, nominal values, stimuli, reference points, calibrated corrections, and criteria. Each run loads a fresh table snapshot. Commit revisions with changes. Run evidence includes the revision labels, file hashes, and route IDs used by each case.
- Maintain custom measurement algorithms in the plugin source. HardwareTest Authoring edits the procedure tree, registered settings, and tables using the plugin profile. The staging command distributes the plan and both tables.

## Reproduce the measurements

| Measurement | Calculation and evidence |
| --- | --- |
| Differential tracking | The relative ladder multiplies the positive route's 1 V-class reference to set the target. The 0.5 ms tracking trace tests for a sample within 1% of target. The waveform timebase starts 0.05 ms after the triggering sample. Simulated acquisition starts after route selection and completes before results are evaluated. The mean settling rate is the change from the first tracking sample to that trigger divided by elapsed milliseconds. The Authoring response time constant changes the modeled trigger. |
| Differential gain and curve | Subtract the synchronized negative trace from the positive trace for unloaded VRMS. Divide unloaded VRMS by the configured positive drive voltage for gain. Compute loaded VRMS separately and divide it by unloaded VRMS for load strength. The spectral residual is 20 × log₁₀ of second-harmonic amplitude divided by fundamental amplitude. Positive-limb and negative-limb capture, loading and residual synthesis use fixture-specific simulation models. |
| Ladder signs | Point error is reference minus current. Raw previous change is previous minus current and starts at the second point. In the differential table, adjacent error is that observed change minus the reference change. For AC the adjacent error is reference change minus observed change. Span error compares the reference and observed last-minus-first changes. Curve score is 100 × (1 − RMS of point errors ÷ RMS of reference), bounded to 0–100. All declared rows contribute to the case verdict. |
| Clamp timing | The delay setting shifts the first measured current rise relative to the command trace and controls the time before the two clamp thresholds. Clamp time runs from rise to the target current. Reclamp time runs from the later disturbance to the target again. Pulse width runs from first rise to the trailing low current. A transient shorter than the 0.25 ms interval can be missed. If the sampled pulse still shows the load, an unresolved clamp or reclamp is reported as 0 ms and evaluated against its limits. The readback error is DUT current minus the mean of the reclamped external window. |
| Reciprocal AC | Recompute VRMS from each raw trace. Model changes in impedance separately through the simulated voltage scale and the saved station correction. Attenuation is −20 × log₁₀(VRMS ÷ 1 VRMS) plus the selected route and impedance correction. The simultaneous A→B and B→A attenuation difference gives equalization. |
| Counters and decoder | The station table provides one counter baseline and one observed value per trigger. Older tables without recordings retain their ideal simulated increment behavior. The pulse decoder uses a 1.5 V threshold and checks widths and periods on a shared 0.1 ms timebase. It scores the smallest change between adjacent samples crossing the threshold, so one gradual edge cannot be hidden by a sharper one. It also retains expected and decoded words. |

The example's verify command stages isolated fault cases for leakage to ground, a logic-to-data bridge, missing calibration, one ladder comparison beyond its limit, mismatched counter observations, a gradual edge with the correct word, and a compliant waveform with the wrong word. These are simulator checks. A product plugin can replace the modeled acquisitions with measurements from station instruments and publish their native trigger and sample clocks using the same evidence format. The example checks the illustrated shorts and pulse-width decoder. A station's physical topology and DUT protocol determine the additional checks it needs.

## Serial DUT starter

[SerialDutPort.cs](Plugin/SerialDutPort.cs) is a small standalone OpenTAP instrument that can be copied into a product plug-in. The writable `Address` exposes the port as a bindable station slot. The resource sends one printable ASCII line and reads LF or CRLF replies with a bounded deadline and response length. It opens the physical port on the first query, so a product plan can establish the connection at an operator handoff. A failed physical exchange invalidates that resource session. Close and reopen it before another command.

The example fixture accepts only `MOCK::SERIAL`. In a product plan using this resource, set the COM or tty path, baud rate, timeout, and `EnablePhysicalPort` deliberately. Replace the demonstration command vocabulary and parse replies for the actual DUT protocol. For interfaces other than serial, keep the test steps and evidence contract and implement the relevant transport in your product plugin.

## Evidence and reports

Both built-in PDFs include the evaluated metric, value, unit, lower and upper limits, verdict, and producer timestamp in UTC. PDFs display ordinary numbers to eight significant digits and use compact scientific notation for large or small readings. `run.json` retains full numeric precision and every sample index and timestamp. The simulation supplies a capture clock for array points. A hardware adapter can publish its acquisition clock instead.

The plugin publishes `Capture` rows with `Channel, Index, Value, Unit, ElapsedMs, TimestampUtc` and `Evaluated` rows with `Name, Value, Unit, LimitLow, LimitHigh, Verdict, TimestampUtc`. Use stable names per result row and round-trip ISO 8601 timestamps. An `OperatorGuidance` event can provide a recovery message in the Run banner when a prerequisite blocks execution. A shared OpenTAP step-run ID ties a case's capture, evaluated rows, and routing events together. With OpenTAP exports enabled, the run folder also includes `Capture.csv`, `Evaluated.csv`, and `Event.csv`. The desktop Results page uses the distinct metric keys to show both bounds and the measured score.

The **Instrument Components Results (Simulation)** section adds eight versioned publications. Inspect its CH1 calibrated waveform, CH2 min/max intervals, legacy dBm spectrum and unit-aware dBV spectrum under **Waveforms**. The run, typed CSVs and PDFs retain the captured spectrum units. The run and CSVs also retain exact counts, device status, relative coordinates and per-publication metadata. The source readback shows a programmed setting and its tolerance. [Instrument Components workflow and device prerequisites](../../docs/instrument-alpha-workflows.md)

## Maintain the procedure in Authoring

Prepare a fresh workspace from the example after building the Runner. The command copies the plan, sidecar, and both data files. It creates a plugin package for the current platform and declares it in the workspace.

```sh
dotnet run --no-build -c Release -r linux-x64 --project examples/AdvancedProcedure/Runner -- \
  authoring-workspace examples/AdvancedProcedure/Program /path/to/fixture-workspace
```

1. Open the new workspace in HardwareTest Authoring. In **Environment**, import `HardwareTest.Advanced.Fixture.0.2.0.TapPackage` from the workspace and prepare the selected OpenTAP home. Reopen the workspace if it was already loaded before the plugin was installed.
2. Select **Advanced Fixture Procedure** and open **Sequence**. Search for `rail-logic` in **Procedure** or switch directly to **Data tables** to browse case inputs, reference traces, station routes, and calibration corrections. Related items link each measurement to its inputs and each data row to the cases that use it.
3. Use the commands above the tree to add a step, move it within its group or to a compatible group, or remove it. In **Data tables**, open a table and choose **Add row** to enter its declared fields, including any composite identity. Select a row to reorder or remove it. The example keeps the shutdown branch at the end and checks prerequisites and data references.
4. Use **Review changes** to see edited fields and differences on disk. **Apply to draft** validates the procedure and tables together using the fixture plugin. **Save all** publishes the validated draft. Undo in the active Authoring session restores the previous procedure and data, which can be published with Save All.
5. Use **Build & package** to export the procedure and its plugin package. The build includes the declared table files and records the inputs in `authoring-build-receipt.json`.

Search waits 175 ms after the last keystroke before filtering. This keeps typing responsive in large procedures, but even a single keystroke incurs the delay. Switching between **Procedure** and **Data tables** keeps a separate query for each view and applies it when you return. If you select a row, move a step or row up or down, expand or collapse a branch, or leave the workspace tab before the search runs, the search box returns to the last applied query. If a field is invalid when the search runs or an editor action is rejected, the editor restores that query and keeps your field edits and the previous results so you can correct the field. Use **Resume row** to return to an unfinished row after filtering or switching views.

**Review changes**, **Discard edits**, and **Apply to draft** cancel a pending search and restore the last applied query. Opening a form to change the tree does the same. If you have edited a visible row form, **Apply to draft**, **Add row**, **Remove**, and the move buttons return focus to the form and restore that query. Confirm or cancel the row before continuing. When you confirm a duplicate or removal, the editor applies the current search text immediately. It clears the filter if the new selection would be hidden. When you add an item or move a step to another group, the editor always clears the filter to show the branch.

To compare limits, clear the search and select **Data tables → Test configuration → Test cases → rail-logic → Evaluated rows**. The grid shows only this case’s criteria. Find `voltage` and compare **Lower limit** and **Upper limit** across rows. Use **F6** to move between the tree and the grid, **Tab** across fields and **Enter** down a column. Hold **Shift** to reverse direction. **Ctrl+Home** and **Ctrl+End** jump to the first and last rows in the current column (**⌘** on macOS). Select an individual row in the tree for related items, recorded results and structural commands.

Row identities stay read-only, including both parts of a calibration key. Pick single references from the list and enter ordered routes as comma-separated IDs (list items that are empty or contain commas or leading/trailing spaces are rejected in data-table list edits to prevent silent rewriting). Use a decimal point for numbers. Paste one cell at a time. When you review, navigate away or apply, cell parsing or reference errors return focus to the cell and keep the table’s pending edits together for correction; cross-field plugin validation errors are diagnosed during **Apply to draft**. **Discard edits** asks for confirmation. Existing plugins, plans and JSON tables need no migration.

Before changing Authoring versions, finish or discard pending edits. For changes you want to keep, use **Apply to draft** and **Save all**. Close Authoring and back up the workspace, application and matching plugins. The reference index lives in memory and leaves the TapPlan, JSON tables, program sidecar, draft format and version 1 `IProcedureAuthoring` contract unchanged. If the editor reports a duplicate or conflicting header, table, identity or field key, you can still inspect the procedure. Ask the plugin owner to give header fields, sibling tables, identity components and table fields distinct keys (keeping header fields distinct from root tables and child tables distinct from their parent's fields and identities) and reopen the workspace.

To roll back, keep a copy of any newer work and restore the previous application with its matching plugins and workspace backup. Reopen the saved procedure and check the step IDs, values and links to table rows before rebuilding the package.

For an Authoring workspace with a compatible plugin, the editor also exposes section prerequisites, suite names and notes, test case bindings, station serial profiles and mock serial settings, and operator handoffs. Select **Run Remaining Configurations** to edit the prompt and preview the choices. The preview uses the same prompts the plugin sends to Operator during a run. To check acquisition changes, run the saved package in Operator with simulation enabled. Select a matching recording in Authoring to compare proposed bounds against previously evaluated values.

Workspace owners declare portable inputs in `programAssets` in `authoring.json`, keyed by plan ID. Paths are relative to `plansDirectory`. A custom plugin can provide the version 1 `IProcedureAuthoring` profile from HardwareTest Basic to define editable fields, data tables, and preview requests. Its validator is called for Authoring edits, strictly checked packages, and the standalone inspection workflow. The source tree and an inspectable copy remain available when the plugin is unavailable. [Delivery plan](../../docs/authoring-procedure-maintenance-plan.md)

A test’s result display name can change independently of its metric ID. In Operator **Results**, expand the evaluated row’s attempt to copy its exact UTC timestamp, execution ID, capture channels, and procedure and data provenance. Status and certification reports use the same identities.

The station recipe explicitly deploys the optional `InstrumentComponents.IO` and
`InstrumentComponents.Analysis` assemblies beside the procedure plugin, along
with their MIT notice. Keep those files with the plugin when adapting this
example. These optional helper assemblies travel with this procedure plugin.
The Runner's `stage` and `authoring-workspace` commands include the same helper
assemblies and the native serial library for the current platform. Stage with
the Worker stopped. Restaging replaces the complete example plugin directory;
keep custom plugins in separate directories. A failed program-file copy needs
a successful restage before running the procedure.
