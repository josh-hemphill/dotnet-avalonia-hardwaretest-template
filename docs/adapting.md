# Adapting this template to your product

Current supported package graph and commissioning: [Instrument alpha workflows](instrument-alpha-workflows.md).
See [registered device recovery](registered-device-recovery.md) for explicit, station-authorized retries after a transfer fault.

Keep the layering (`HardwareTest` UI → focused `IOpenTap*` session surfaces → plugins/plans → `HardwareTest.Core`) and replace the sample product pieces below.

Related: [getting-started.md](getting-started.md) (Authoring walkthrough; TUI is an escape hatch), [authoring-app.md](authoring-app.md) (engineer app architecture), [testing.md](testing.md) (suites), [appliance-linux.md](appliance-linux.md) (sealed publish), [README.md](../README.md) (layering rules).

## Author a locked program

This shell does not edit plans. Author in **HardwareTest.Authoring** (TUI / Editor is an optional escape hatch). First-time Authoring steps and each test type: [getting-started.md](getting-started.md). Architecture (still not the operator shell): [authoring-app.md](authoring-app.md). A locked program is `.TapPlan` + `{planId}.program.json` + Presentation on function leaves + TapPackage Dependencies + Typst `reportKinds`. `HardwareTest.Authoring --pack` (or `HardwareTest.PlanValidate --strict` in appliance CI) must fail a bad pack **before bake**. Authoring warnings do not block operator Run.

Typed SCPI lives in **InstrumentComponents.OpenTap** ([user guide](https://josh-hemphill.github.io/instrument-components/csharp/opentap/)). HardwareTest Basic is operator/safety chrome and in-repo demos; Mixins is Presentation/Annotation.

### Deliverables

| Piece | Notes |
| --- | --- |
| `.TapPlan` | [`plans/opentap/`](../plans/opentap/) (copied to `Programs/`). Product plans: library instruments/steps. In-repo sample/board-demo stay Basic for CI. |
| `{planId}.program.json` | Session/DUT/Typst only. Copy [`template.program.json`](../plans/opentap/template.program.json); keep `"$schema": "./program.schema.json"`. |
| Dependencies | Product pack: OpenTAP + HardwareTest Basic + Mixins + **InstrumentComponents.OpenTap** + **Expressions** when used ([not for limits](#opentap-expressions-optional)). This template `package.xml` keeps three live deps (OpenTAP, Basic, Mixins) so CI can load sample/board-demo. |
| Presentation | Mixin on function leaves: unique `ChannelKey`; `scalar`/`passband` + `LimitLow`/`LimitHigh`/`Threshold`. New mixin default `DisplayRole` is `scalar`. |

### Authoring checklist

1. **Bootstrap** Editor packs into the isolated Authoring home (Basic, Mixins, InstrumentComponents.OpenTap when the workspace lists it). Commands: [Authoring packs](#authoring-packs).
2. **Save plan** in Authoring (`{planId}.TapPlan` + `{planId}.program.json`). Hand-copy `template.program.json` only for TUI-authored sidecars.
3. **One instrument resource per box** from *Instrument Components* (DMM, PSU, FGen, scope, switch, counter, power meter, spectrum analyzer). Extra capabilities are nested views on that resource, not a second slot. Keep **`VisaAddress`** writable so Instruments can rebind.
4. **Shape:** three-level groups (`Setup` / measure / `Cleanup`); unique leaf paths.
5. **Setup:** library *Identity Query* when `requireSerial` — DUT serial is the shell confirm, not a `HardwareDut` resource. Operator pauses: Basic `OperatorPromptStep` / `OperatorInputStep`, never `DialogStep`.
6. **Measure:** library function steps (they already publish `Sample` / `Scalar`). Attach **Presentation** (unique `ChannelKey`; band-first `scalar`/`passband` with limits; `timeseries` only for shape). Identity / Prompt / Input / Safe Shutdown / HangForever / RepeatLoop / TestGroup are exempt.
7. **Cleanup:** library *Safe Shutdown*. `selectionIncludesCleanup` defaults to **true** (Run Selected keeps it). Set **false** only when shutdown is suite-scoped and Run Selected is software-only.
8. **Validate / pack / bake.** Template pack (this repo, Basic sample only):

   ```bash
   HardwareTest.Authoring --validate plans/opentap --strict
   HardwareTest.Authoring --compat plans/opentap
   HardwareTest.Authoring --eval-formulas plans/opentap
   HardwareTest.Authoring --pack plans/opentap --out dist/
   ```

   `--pack` writes `package.xml`, runs `tap package create`, copies declared plugin packs, and writes `dist/ship-manifest.json`. It fails closed on plan-contract errors and TUI `BlocksPack`. Product plans that use library steps need that pack on the search path, and declare it on the **product** `package.xml` (do not add a live `PackageDependency` on `InstrumentComponents.OpenTap` to this template).

   Appliance CI can still call `HardwareTest.PlanValidate` (Avalonia-free, Host plan-contract checks):

   ```bash
   HardwareTest.PlanValidate path/to/product-plans --strict --opentap-plugin-dirs path/to/InstrumentComponents.OpenTap
   ```

   Ad-hoc (missing sidecar = warning): `HardwareTest --validate-plan path/to/plan.TapPlan`. Then bake packs onto the appliance and mock-run (`UseMockVisa`).

CLI notes: exit `1` on errors, `0` if only warnings; bare `--validate-plan` prints usage and exits `2` (no UI). `HardwareTest.PlanValidate --opentap-plugin-dirs` trusts those CLI dirs; `HARDWARETEST_OPEN_TAP_PLUGIN_DIRECTORIES` still needs appliance `PluginDirectoryTrust`. `--format json|sarif` is for CI. Authoring `--pack` bootstraps the isolated home; a machine-global `tap package create` still needs the declared authoring packs already installed.

`plans/opentap/fixtures/` are shape examples, not product plans. Top-level `*.TapPlan` are the pack set. Full **Run** always executes the authored plan. Disabled siblings outside a Run Selected mask may show NotExecuted/Invalidated — that is not “cleanup skipped.”

```json
{
  "$schema": "./program.schema.json",
  "displayName": "Power Board Suite",
  "dutFamily": "power",
  "requireSerial": true,
  "requireOperator": true,
  "requirePartNumber": false,
  "requireRevision": false,
  "reportKinds": ["status", "certification"],
  "defaultReportKind": "status",
  "selectionIncludesCleanup": true
}
```

Unknown sidecar keys remain a contract warning (`SIDECAR_UNKNOWN_PROPERTY`). Known station-health keys (`programKind`, `requireStationHealth`, `stationHealthMaxAgeHours`, `stationHealthGate`, `stationHealthProfileId`) are parsed: unknown `programKind` / `stationHealthGate` is an error. Do not put `requireStationHealth` on a `stationHealth` program. DUT sidecar `requireStationHealth` + `warn`|`block` evaluates `{DataDirectory}/station-health/{profileId}.json` before Run (missing/failed/old is stale). `HARDWARETEST_STATION_HEALTH_GATE=off|warn|block` pins or disables the gate. Health programs themselves are never gated. Do not skip the health step via `Enabled`.

Built-in **sample** / **board-demo** / **sweep-demo** stay factories (Basic DMM) so CI does not need the library pack. Disk plans with the same id are not double-listed. Run and Instruments enumerate via `ProgramCatalog`.

| Demo | Operator prompts | Station overrides / Presentation |
| --- | --- | --- |
| **sample** | Confirm → typed fixture install | Acquire `VDC` timeseries, Mean `VDC.mean` scalar |
| **board-demo** | Seat fixture → board sticker | Multi-rail timeseries + mean scalar/passband |
| **sweep-demo** | (none) | Repeat ×3; `sweep.vdc` timeseries |
| **station-health** | (none) | `cal.dc.offset` + `cal.age.hours`; no DUT serial |

### OpenTAP Expressions (optional)

**Do not use expressions for test logic.** When an expression on a setting fails (a misspelled name, `1/0`, text that is not a number), OpenTAP keeps the setting's stored value and the plan can still pass. When the Expressions package is not installed, OpenTAP drops every expression on load without an error. Put pass/fail logic in a [Formula Check](getting-started.md#formula--one-value-one-decision) step, which fails when it cannot calculate.

Plan validation checks the plan, and every plan that a **Test Plan Reference** step loads, and reports:

| Code | Meaning | Physical run |
| --- | --- | --- |
| `EXPRESSION_ON_LIMIT` (error) | An expression sets a limit, threshold or tolerance, a `MaximumError…` setting, `FailWhenOutOfBand`, `SeriesCompliance`, `MaxAgeHours`, `RefuseOtherPublishers` or `Formula`, directly or through a group or plan parameter | Refused |
| `EXPRESSIONS_NOT_LOADED` (warning) | The plan has expressions but the package is not loaded, so none would run | Refused |
| `EXPRESSION_ON_ENABLED` | An expression sets `Enabled`, directly or through a parameter, so it can skip a check. Warning by default; error when the program sets `expressionOnEnabled` to `block` | Allowed, or refused with `block` |
| `EXPRESSION_ON_SETTING` (warning) | An expression sets anything else. Review it: the check recognizes limits by setting name, so a custom step's `MaxRipple`, the text in a device operation's `Arguments`, or a `Value` that a later limit judges only gets this warning | Allowed |

Whether an expression may switch steps on and off depends on the program. Some programs choose the checks for a product variant that way. Where every check must run, add `"expressionOnEnabled": "block"` to its `.program.json` file.

The Authoring editor cannot save expressions, so it refuses to overwrite a plan that has them (`EXPRESSIONS_NOT_KEPT`) and leaves the file unchanged. Only an imported plan that Authoring keeps as its original XML keeps its expressions.

Do not reimplement expression evaluation in Avalonia. If the plan uses expression steps, install **Expressions** in Editor and on the bench and declare `<PackageDependency Package="Expressions" Version="^1.5.0" />` on the **program** pack (`^1.5.0` is OpenTAP’s example, not a CI pin). Sample/board-demo/fixtures stay numeric. Run Selected: expressions that read disabled siblings may see NotExecuted/Invalidated. Station overrides may edit expression **strings** when they are writable primitives.

## Plugins

1. Add an OpenTAP plugin project (see [`HardwareTest.OpenTap.Plugins.Basic`](../src/HardwareTest.OpenTap.Plugins.Basic/) and mixins in [`HardwareTest.OpenTap.Plugins.Mixins`](../src/HardwareTest.OpenTap.Plugins.Mixins/)). Physical execution binds the owned Instrument Components library to Core `IVisaBroker` through the Host SCPI bridge.
2. The host searches Basic and Mixins plugin assembly directories. Physical execution with an explicit broker also loads the owned current Instrument Components library.
3. Extra search paths: `AppSettings.OpenTapPluginDirectories` and `HARDWARETEST_OPEN_TAP_PLUGIN_DIRECTORIES` (`;` or `Path.PathSeparator` separated).
4. On an appliance, drop third-party plugin DLLs under a writable/plugin folder and list that path in settings (see [appliance-linux.md](appliance-linux.md)).
5. Verify installed packages and plugin dirs in **Settings → OpenTAP packages & plugins** (offline list only; install via `tap package install` / bake).

### Authoring packs

**HardwareTest.Authoring --bootstrap** (or the GUI **Bootstrap** button) installs the same **HardwareTest Basic**, **HardwareTest Mixins**, and **InstrumentComponents.OpenTap** versions the bench uses into `{workspace}/.authoring/opentap/`. Prefer that isolated home:

```bash
HardwareTest.Authoring --bootstrap plans/opentap --offline
```

For a machine-global TUI/Editor tree, build and `tap package install` the same packs:

```bash
dotnet build src/HardwareTest.OpenTap.Plugins.Basic -c Release -r linux-x64 -p:CreateOpenTapPackage=true -p:InstallCreatedOpenTapPackage=false
dotnet build src/HardwareTest.OpenTap.Plugins.Mixins -c Release -r linux-x64 -p:CreateOpenTapPackage=true -p:InstallCreatedOpenTapPackage=false
# Library pack (from the instrument-components repo; NuGet publish is not in this template):
dotnet build path/to/InstrumentComponents.OpenTap.csproj -c Release -p:CreateOpenTapPackage=true
tap package install path/to/HardwareTest\ Basic*.TapPackage
tap package install path/to/HardwareTest\ Mixins*.TapPackage
tap package install path/to/InstrumentComponents.OpenTap*.TapPackage
```

HardwareTest `package.xml` files list the plugin DLL (no `HardwareTest.Core`); Basic also lists `HardwareTest.FormulaEngine.dll` and `Parlot.dll`, which its analysis steps need. Formula Check needs a Basic package built from the same source as Authoring, so deploy them together. The VISA adapter is bench-only. Default HardwareTest builds keep `CreateOpenTapPackage=false` so CI does not run `tap package create`. The bench injects `IVisaBroker` as the library pack's SCPI session (`OpenTapDevices.Provider` / `RegisteredDevices.Connector`); the pack does not open a vendor VISA resource manager. See the [OpenTAP pack guide](https://josh-hemphill.github.io/instrument-components/csharp/opentap/).

## Station bindings (Instruments)

1. Load programs → OpenTAP slots appear on Instruments.
2. Discover resources from either column, then set per-plan slot overrides (`PlanSlotOverrides` in settings):
   - **VISA** — IVI `GlobalResourceManager.Find` (or mock catalog when `UseMockVisa`), with parsed interface hints (USB/TCPIP/…). Toggling `UseMockVisa` in Settings takes effect immediately when no run is active and no VISA sessions are open; refused flips revert the checkbox.
   - **OpenTAP** — `IDeviceDiscovery` plugins for `VisaAddress` (`IOpenTapHostCatalog.ListDiscoveredDeviceAddresses`).
   - **Query *IDN?** — opt-in; opens the selected address briefly to confirm manufacturer/model/serial. Not run on Discover.
3. Slots come from any OpenTAP `Instrument` referenced by step properties. Resource strings prefer **`VisaAddress`**, then `ResourceName`, then `Address` ([`InstrumentResourceAccess`](../src/HardwareTest.OpenTap.Host/InstrumentResourceAccess.cs)). Instruments without a writable resource property show on the page but cannot be rebound from the UI.
4. The Host does **not** call `Instrument.Open`/`Close` — OpenTAP opens instruments during plan execution.

### Third-party SCPI instrument

1. Author a TapPlan that references your SCPI plugin instrument (`VisaAddress` preferred). Validate with `HardwareTest.Authoring --validate`, `HardwareTest --validate-plan`, or `HardwareTest.PlanValidate` before installing it on the bench.
2. Ship the plugin DLL via offline package install or `OpenTapPluginDirectories` (see [appliance-linux.md](appliance-linux.md)). Prefer plugins that implement `IDeviceDiscovery` so **Discover OpenTAP** lists their addresses.
3. On the bench, open **Instruments**, load the program, pick a discovered VISA or OpenTAP resource (or type one), save the slot override.
4. On **Run**, `ApplyStationAndDutAsync` writes the override onto the instrument before execute. The shell does not edit OpenTAP ComponentSettings / bench profiles. Product SCPI maps and typed steps come from **InstrumentComponents.OpenTap**; HardwareTest injects broker-backed SCPI I/O so that pack never calls IVI. Third-party instruments still work if they expose writable `VisaAddress`.

DUT serial is the operator session. Library *Identity Query* does not need `HardwareDut`. Basic `IdentityCheckStep` (in-repo demos) still stamps `HardwareDut` when present.

## Plan contract

`PlanContractValidator` (and the CLIs in [Author a locked program](#author-a-locked-program)) checks this contract. It does not replace a mock Run. Test coverage: [testing.md](testing.md#plan-contract).

| Check | Error unless noted |
| --- | --- |
| Unique leaf paths | Duplicate path |
| Nest depth > 3 | Warning (still runs) |
| Safe Shutdown present | Error when `selectionIncludesCleanup` is true (HardwareTest **or** Instrument Components type name) |
| Writable `VisaAddress` / `ResourceName` / `Address` | Error |
| `DialogStep` / OS dialog | Error — use Basic operator steps |
| Presentation on function leaves | Warning if missing; empty/duplicate `ChannelKey` is an error; band roles without limits warn |
| Sidecar | Missing: warning, or **error** under `--strict`. Invalid JSON and malformed declarations are errors. A custom report kind with no program template requires a station mapping. |
| `requireSerial` | Needs *Identity Query* or `IdentityCheckStep`. `HardwareDut` required only on Basic Identity Check |

Repeat/Sweep loops show innermost `iter i/N` on the Run hero; edit bounds in Authoring (or TUI) or station overrides — not in the operator Avalonia shell.

### Operator session

- Confirm DUT (and operator when `requireOperator` is true) once per session; sticky strip on Run shows last activity and time remaining to soft-warn / Stale.
- Idle uses **last operator activity** (`LastActivityAt`), not confirm time — reviewing Results / reports / navigating between pages refreshes activity.
- Soft-warn (default 80% of idle window) then hard Stale; resolutions are **Same DUT** / **Change Session** (in-panel only). Idle is checked on an interval, not only at Run.
- Idle setting: **`OperatorSessionIdleMinutes`** (default 240), with file, environment and CLI precedence.
- Optional station policy **`RequireDutConfirmEveryRun`**: after each terminal run, session goes Stale until Same DUT / Change Session.
- Technician required indicator and Same DUT validation follow program `requireOperator`.
- The shell is a single operator session (one DUT confirm at a time).

## Operator interactions and parameters

Use Avalonia-owned mid-run prompts only:

- **Confirm-only:** `OperatorPromptStep` or `IStepRuntime.RequestOperatorAttention(message)`.
- **Typed input:** `OperatorInputStep` (string + optional number) or a custom step calling `IStepRuntime.RequestInteraction` with `OperatorInteractionField`s.
- **Timed wait:** `TimedWaitStep` holds the procedure for a fixed time and shows a countdown. [Timed waits](#timed-waits)
- **Session confirmation:** Use typed `sessionFields` in the program sidecar for values needed before the run. The confirmed values go to the worker and are available in `run.json` and Typst. [Session fields and reports](session-fields-and-reports.md)

- The Run board shows the prompt, fields and actions in the current window. Enter and scanner suffixes submit normal and Caution prompts. Set `Severity = OperatorPromptSeverity.Safety` on a request for a physical intervention. Read the instruction, verify the setup, then click **Acknowledge and continue** or focus that button and press Space. Enter and the transport bar cannot accept it. Use **Cancel prompt** to decline. For a continue-only handoff, use the station stop procedure if you cannot proceed safely.
- A custom host must submit an explicit response for the current Safety request ID. An ordinary resume only resumes transport. For isolated simulation, [script each Safety handoff](../src/HardwareTest.Deployment/README.md) by producer ID and severity. A mock VISA setting cannot isolate arbitrary plugin I/O.

Keep technician prompts separate from engineer overrides:

- **Operator prompts:** mid-run `OperatorInputStep` / `RequestInteraction` — values entered in the orange interaction host and returned to the step. Not saved as station overrides.
- **Station overrides (Engineer/Debug only):** Run board **Station overrides** panel for limits/channels/`Enabled`. **Apply & save** → `TrySetParameter` + `PlanParameterOverrides`. Re-applied on program load / before run. Does not rewrite the TapPlan.
- Prompt-schema properties on interaction steps (Message, field ids/labels) are not station overrides; only `Enabled` is overridable there.
- Prefer `EnumerateParameters` / `TrySetParameter` for new product code. `TrySetAcquireSettings` / `TrySetMeanGteThreshold` remain sample-only adapters.
- OpenTAP **Expressions** strings are station-overridable when they are writable primitives. An expression on a limit is refused before a physical run.

Field editors (`InteractionFieldViewModel`) are shared widgets; override and prompt collections stay separate.

### Timed waits

Add a **Timed Wait** step (`TimedWaitStep`) when the procedure must wait and nothing else should happen, such as a warm-up or settling time. The countdown ends on the host clock and the procedure continues without operator input. The step performs no hardware operation and publishes no sample, scalar or event. The run records only how long it was meant to wait, how long it did, and whether it finished.

| Setting | Effect |
| --- | --- |
| Message | Tells the technician what the procedure is waiting for. |
| Duration | 0.001 to 1,800 seconds. All waits and timed acquisitions in one program, repeats included, can take 1,800 seconds together. Authoring reports a longer program before you compile it. See [execution limits](execution-resource-limits.md). |
| Operator can skip | **Not allowed** makes the wait mandatory. **Before it starts** asks the operator to start or skip the wait, then runs it to the end. The card says so before the operator decides. **While waiting** starts the countdown immediately and offers **Skip wait**. **Before it starts or while waiting** allows both. |
| Operator can pause | **Not allowed** keeps the program going. **Finish the wait, then pause** lets the countdown reach zero and then holds the program before the next step. Use it when the time must pass anyway, such as cooling or a soak. **Freeze the countdown** stops the clock until the operator resumes, and the program then waits the remaining time. |

- Either pause choice gives the operator a place to stop the program that is not between two measurements. The wait card and the transport bar both offer it while the countdown runs. After the wait, **Resume** in the transport bar continues. Starting or skipping a wait does not cancel a requested pause.
- The run records `Pass` if the full wait elapsed and `Skipped` if the operator skipped it. A skipped wait is neither a pass nor a failure and does not change the result of the other steps. A group, loop or run in which every step was a skipped wait is `Skipped`, because nothing in it ran. An empty group inside a skipped group or run is `Skipped` as well. This includes OpenTAP's own steps that hold other steps, such as **Sequence**, **Lock** and **Time Guard**. Steps that are turned off do not count. A custom parent step that does work of its own keeps its result. If the run also skipped a measurement, it needs a reading to pass, whatever its waits did. See [intentionally skipped observations](#record-an-intentionally-skipped-observation).
- Every wait that started or was offered records its planned and waited seconds. A wait that an earlier pause held back until the run was stopped is recorded too, with 0 waited seconds. The numbers appear on the Run board and in Results, in a **Timed waits** section of the built-in reports, in the suite report under the name of each program, in `run.json` as `timedWait` on the step and on each attempt, and in the `OperatorWait` table of an OpenTAP results export. A custom Typst template gets the same lines by printing `sys.inputs.at("timedWaits", default: "")`. The text is empty if the run has no waits.

  ```json
  "timedWait": { "plannedSeconds": 600, "waitedSeconds": 2.4, "outcome": "Skipped" }
  ```

  The outcome is `Completed`, `Skipped`, or `Stopped` when the operator, the run's time limit or a **Time Guard** ended the wait. Stopping the run after a wait has finished, for example while a pause holds the program, does not change the finished wait. Waited seconds count what the countdown counted, to the millisecond. Time with a frozen countdown is not included, and neither is the time an offered wait stood unanswered, so skipping before the start records 0. If the Worker process is lost, the run keeps its loss record instead.
- **Parallel branches, requests.** Steps in parallel branches can ask the operator at the same time. The Run board shows one request at a time, the newest first, and each one that it covered returns after that. Entries in a covered prompt are kept, except in a Safety instruction. A countdown never covers a request that needs an answer. It keeps counting behind that request and returns with its current time, unless it has finished.
- **Parallel branches, held steps.** An open request or countdown holds the steps that have not started yet, also in the other branches, so two parallel waits can run one after the other. Starting an offered wait keeps that hold until its countdown has ended. The steps of this template check for that hold when they start, and so does each operation of a registered instrument. An acquisition that is already running in another branch, such as **Acquire Voltage** or **Mean GTE**, stops before its next reading and goes on after the hold. Its `ElapsedMs` counts the set interval only, so the saved series does not show the gap. An instrument workflow that is already running keeps its own time limit during the hold, so a long countdown can end it with an error.
- **Parallel branches, custom steps.** To keep reading during a wait, use a custom step that does not call `WaitIfPaused()` and does not go through a registered instrument. Prompts still open, and Safe Shutdown always runs. A custom step is held only if it derives from `RuntimeAwareTestStep` and calls `WaitIfPaused()`. One that asks the operator twice can keep the others held in between with `HoldOtherSteps()`. Child steps count as other steps: a parent that runs its children inside `HoldOtherSteps()` blocks the ones that call `WaitIfPaused()`, and the run cannot go on. Release the hold before running child steps. Any other custom step in another branch still starts.
- **Parallel branches, pauses.** An answer to an ordinary prompt also ends a pause, as it does without parallel branches. The card says so while the run is paused. A guarded prompt that is due during a pause opens after **Resume**. A pause also stops the live reading of one that is already open, so that card and the transport bar offer **Resume** first. Resume ends the pause without answering the prompt, and Continue then needs a new reading.
- An offer to start or skip holds the procedure until the operator chooses. Use **While waiting** if the station can be unattended.
- A pause or skip counts only if it reaches the Worker before the countdown ends. A later skip changes nothing, and the wait is recorded as completed. A later pause works like any other pause: the program stops before the next step that checks for a hold and has not started yet, so one step can still run first. A pause that reaches the Worker just as a wait opens holds the program after that wait, even if the wait offers no pause. If the wait freezes its countdown, the countdown starts paused instead. The card says so and offers **Don't pause** to withdraw it. The transport bar offers the same once the countdown runs.
- The buttons respond one second after a wait card appears or changes, after a wait card gives way to a prompt, and after a prompt covers another one that is still open. A click meant for one card can therefore not answer the next. A wait shorter than two seconds uses half its length instead, so its actions stay usable. **Continue** in the transport bar follows the same delay. A double-click on any button of the card or on the transport bar's pause button counts as one click.
- In a small window, the step list hides its stage and filter controls while a wait card is open, so the waiting step stays visible. An active filter stays on screen. The card shows two lines of the message there. **Read all**, or Up, Down, Page Up and Page Down on the title, shows the rest. **Show this step** makes the message short again, so the list has room.
- Enter, scanner suffixes and the transport bar cannot start or skip a wait. Enter does not press the pause button of the card either; Space does. **Stop Run** ends it at any time, including during a pause. The moment the stop arrives decides for every open countdown whether it was over. A countdown that ends just then no longer lets the next step start.
- A **Time Guard** around a wait ends it when the guard's own time is up, also while the countdown is frozen or an offer is unanswered. The wait is recorded as `Stopped` with the time it reached, and the guard's settings decide how the program goes on. A pause that already holds the program still lasts until **Resume**. Time spent in a pause after the wait counts toward the guard too, but it does not change the finished wait. The same applies in parallel branches: a finished wait stays held while another branch has an open request or countdown, and that time counts toward its guard. The guard can then run out although the wait is recorded as `Completed`. Allow for the waits and prompts of the other branches in the guard's time, or put the guard around the whole parallel step.
- A countdown that opens leaves the keyboard with a control that is in use, such as **Search steps**. An offer takes it, like any prompt. **View wait** moves it to the card.
- To leave a wait out at one station, an engineer can turn off its `Enabled` override. A disabled step does not run and has no record. The message, duration, skip and pause settings belong to the author and cannot be overridden at a station. To let a station adjust one, forward it as an OpenTAP plan parameter in the compiled TapPlan. The duration is still checked. The Authoring source does not hold plan parameters, so forward it again after each compile.
- Deployment smoke lets a running wait elapse, so allow for it in `timeoutSeconds`. `confirmPrompts` also starts an offered wait.
- A pause has no time limit of its own. It counts toward the maximum run duration.
- In Authoring, choose **Add step → Timed Wait**. It goes next to the selected step, so it can sit in Setup, between test steps, in a section or in a loop. A new or copied wait gets a name that no other step has, such as "Timed Wait 2", because Operator blocks a program in which two steps share a path. To add the first step to an empty Setup, choose the insertion point **End of Setup**. Older Authoring versions cannot open a source document that contains one; they leave the file unchanged. Deploy matching versions of Authoring, Basic, Worker and Operator together.

### Physical restoration after a handoff

When a fixture change must be undone, choose **Operator Prompt** in Authoring, enable **Require physical restoration after this handoff**, and fill in both fields. Use a stable action ID of 1–64 ASCII letters, numbers, dots, underscores or hyphens. Give single-line instructions of up to 512 characters that a different operator can follow after a crash. Keep the actual intervention in the prompt message. The authoring document stores a distinct restoration setup and compiles it to `PhysicalInterventionStep`. Deploy matching versions of Authoring, Basic, Worker and Operator together.

For custom steps require an attached `IPhysicalInterventionRuntime` in `PrePlanRun`, as in `PhysicalInterventionStep`. Give every intervention a new request ID and stop the step when cancelled. Never issue physical instructions through an earlier log message, step title or progress event.

```csharp
var prompt = OperatorInteractionRequest.ConfirmOnly("Install the J9 loopback.") with
{
    Severity = OperatorPromptSeverity.Safety,
    Restoration = new("j9-loopback", "Remove the loopback and replace the protective cover on J9."),
};
var reply = RequestInteraction(prompt);
TapThread.ThrowIfAborted();
if (reply.Cancelled)
{
    UpgradeVerdict(Verdict.Aborted);
    return;
}
```

The OpenTAP host in the executing process takes an exclusive station lease before a full or selected run. It flushes a receipt to the shared station directory and reads it back before exposing the prompt or its progress. A positive response requires another receipt check. A declined or failed handoff stops forward execution even in nested groups with break-on-error disabled. Lost delivery can therefore leave a pending item even if the operator never saw the prompt. Inspect the actual fixture before signing. Up to 32 actions can be outstanding for one attempt. Use a stable absolute station data directory on a local Windows or Linux filesystem with exclusive file locks. An unconfigured host cannot offer a restoration prompt. All processes using a physical station must use the same directory. Protect it with station access controls and include the restoration directories in backup and recovery. Changing the directory, deleting evidence or using an older host can defeat the admission check.

After a pass, failure, cancellation or Worker loss, independently verify electrical safety under the station procedure. Open **Settings → Physical restoration**. If a run is active, wait for it to finish and refresh the checklist. Select the action, restore and verify the fixture, check the confirmation box and sign. The Operator locks the station before requesting a badge and holds that lock until it has recorded the clearance. If the prompt was interrupted before the change, verify the original state. A badge signature records the physical verification only. It cannot prove power is off or clear a separate hardware interlock or serial fence. If a record is damaged or the lease is still held, stop and contact station support. Both the example runner and deployment smoke reject restoration-bearing prompts. Use an isolated interactive station for this workflow.

Station administrators configure authorization in the Operator process environment, with comma- or semicolon-separated SHA-256 digests as 64 hexadecimal characters each. Restart Operator after changing policy. Configure a physical signing backend and [check the PIV 9C certificate profile](windows-smart-card-signing-validation.md#piv-9c-profile-preflight) before deploying a restoration prompt. Without an approved physical signer the checklist stays visible and clearance is blocked. Obtain the certificate fingerprint by hashing the DER-encoded leaf certificate. Verify the producer ID, action ID and exact instructions with the procedure owner before approving the policy key shown on the checklist.

| Setting | Effect |
| --- | --- |
| `HARDWARETEST_RESTORATION_CERT_SHA256` | Approved signer certificates for any restoration at this station. |
| `HARDWARETEST_ROUTINE_RESTORATIONS` | Approved action keys, each covering an exact step ID, action ID and restoration instructions. |
| `HARDWARETEST_ROUTINE_RESTORATION_CERT_SHA256` | Additional operators permitted to sign only those routine actions. |
| `HARDWARETEST_RESTORATION_REASON_WAIVERS` | Action keys for which a reason may be omitted. Each key must also be approved as routine. |

For a repeated approved fixture change, add its key to both action lists and approve the operator certificate in the routine list. A changed instruction or step ID needs a new approval. An operator must still explicitly verify and sign every occurrence. Standard actions require a reason. A signed receipt in `physical-restoration-audit` records the badge certificate, decision time, reason policy, optional reason and exact station, run, attempt, prompt and action identity before removal from `physical-restoration`. A failed write keeps the action pending. A repeated attempt with the same run ID receives a new identity.

## Presentation and reports

Publish tables `Sample` (Channel, Index, Value, optional LimitLow/LimitHigh, **ElapsedMs**) and `Scalar` (Name, Value, Unit, optional LimitLow/LimitHigh). **Acquire Voltage** always publishes `ElapsedMs` as `IntervalMs * index` (even with no limits) so MATLAB identification and `ApplyTransferFunctionStep` share a uniform clock. **Publish Timed Sample** still leaves `ElapsedMs` optional (`NaN` when unset). **HardwareTest.Authoring** writes **Presentation** (`ChannelKey`, `DisplayRole`, `YUnit`, optional history thresholds) on Save plan; TUI/Editor authors attach the mixin by hand. Results lines show `MetricKey [role] value unit`. Run maps `timeseries` → Focus trend when earned, `scalar`/`passband` → Band gauges; Results prefers gauges then charts.

| Recipe | What to publish | Role | Limits | When to also publish timeseries |
| --- | --- | --- | --- | --- |
| Rail / mean in band | `rail.X.mean` (or equivalent) final value | `passband` | LimitLow / LimitHigh = spec | Acquire series optional for Focus/debug |
| Scalar threshold (GTE/LTE) | Mean / computed value | `scalar` or `passband` | One-sided or two-sided limits | Only if shape matters |
| Bump / pulse timing | Derived: `bump.rise.ms`, `bump.width.ms`, `bump.peak` | `scalar` / `passband` | Window bounds as limits | Raw series only for Focus |
| Hi → Low return | Derived: `return.high.at.ms`, `return.low.at.ms`, or excursion | `scalar` / `passband` | Timing + amplitude limits | Raw series only for Focus |
| Envelope / return bounds | Derived: `envelope.error` / `overshoot` / `undershoot` | `passband` | Spec envelope | Raw series for Focus |
| Series stays in band | `Sample` + `LimitLow`/`LimitHigh` + `ElapsedMs`; Scalar `series.inband.pct` | acquire = `timeseries`; summary = `passband` | Every sample in band (`SeriesCompliance=allSamples`) | Event marks when bits/GPIB config change |
| Average of a channel | Formula `mean(x)` → Channel Average | `scalar` | Threshold | Preview/eval against `recordings/` |
| Any other calculated value or condition | [Formula](getting-started.md#formula--one-value-one-decision) → Formula Check | `scalar` / `passband` | Limits for a number; none for a condition | Same calculator in preview, `--eval-formulas` and on the bench |
| Discrete transfer function | Filtered series `VDC.filt` | `timeseries` | Shape-only unless a derived scalar has limits | Sibling analyze; needs uniform `elapsedMs` |
| Station health / daily cal | `cal.dc.offset` + `cal.age.hours` | `scalar` (unique ChannelKeys; no single mixin) | Age `LimitHigh` = max hours | Catalog `station-health`; DUT `requireStationHealth` warn\|block. Do not skip via Enabled |

Rules of thumb: write pass criteria in words first; publish **one Scalar per criterion** with limits; keep `ChannelKey` stable; add `timeseries` only when Focus trend is useful. Demo: **Timing / Envelope Demo (Band-first)** (`timing-demo`) plus Sample/Board.

### Discrete transfer functions

Interchange is coefficient JSON, not MATLAB source. MATLAB remains the design tool; Authoring and the bench share `TransferFunctionFilter` (Direct Form II transposed) in HardwareTest Basic. Authoring never launches MATLAB and does not ship a toolbox.

Copy a Results `run.json` into `recordings/{planId}/{runId}/run.json`. Engineers paste this export (required keys, `timeBase` = `elapsedMs`, `method` lowercase `filter` or `filtfilt`):

```matlab
raw = jsondecode(fileread('recordings/sample/<runId>/run.json'));
mask = arrayfun(@(s) strcmp(s.metricKey, 'VDC') || strcmp(s.channel, 'VDC'), raw.samples);
samples = raw.samples(mask);
missingClock = arrayfun(@(s) ~isfield(s, 'elapsedMs') ...
    || isempty(s.elapsedMs) || ~isscalar(s.elapsedMs) || ~isfinite(s.elapsedMs), samples);
if isempty(samples) || any(missingClock) || numel(samples) < 2
    error('TF export needs >=2 VDC samples with finite elapsedMs (timestamp-only run.json cannot identify).');
end
t_ms = arrayfun(@(s) double(s.elapsedMs), samples)';
u    = arrayfun(@(s) double(s.value), samples)';
Ts   = median(diff(t_ms)) / 1000;   % must equal TfModelJson.tsSeconds or RequireUniform fails

% Design (typical): discrete b,a you will apply to the recorded series.
[b, a] = butter(2, 0.2);            % already discrete at this Ts
% Identify (optional): needs a known stimulus x aligned with u — u alone is not enough.
% sysId = tfest(iddata(u, x, Ts), 2, 2); [b, a] = tfdata(sysId, 'v');
% Continuous design: sys = c2d(tf(numC, denC), Ts); do not paste continuous b,a.
sys = tf(b, a, Ts);
[num, den] = tfdata(sys, 'v');
model = struct( ...
    'schemaVersion', 1, ...
    'inputChannelKey', 'VDC', ...
    'outputChannelKey', 'VDC.filt', ...
    'tsSeconds', Ts, ...
    'numerator', num, ...
    'denominator', den, ...
    'method', 'filter', ...
    'timeBase', 'elapsedMs', ...
    'initialConditions', 'zero');
fid = fopen('models/VDC.filt.tf.json', 'w'); fwrite(fid, jsonencode(model)); fclose(fid);
y = filter(num, den, u);            % check in y as golden beside the JSON
```

Import `models/*.tf.json` in Authoring (output channel key becomes the metric ChannelKey). `filtfilt` is post-acquire analyze only. Preview and `--eval-formulas` use the same IIR as the packed plan. Discretize in MATLAB (`c2d`) before export; do not paste continuous-time `tf(num,den)` into a formula.

### Typst PDFs

The application embeds `test-report.typ` (status), `certification-report.typ`, and the report modules under `lib/`.

Override without recompiling:

1. Set `AppSettings.DataDirectory` to your writable root.
2. Place the main template under `{DataDirectory}/reports/`. Put reusable Typst modules and their assets under `reports/lib/`. Subdirectories keep their import paths, and station files override bundled modules at the same relative path.
3. Optionally set `AppSettings.ReportTemplateName` (default `test-report.typ`). A file with that name under `{DataDirectory}/reports/` wins over the embedded template.

Compile inputs: `run.json` (camelCase `TestRunRecord`), Typst inputs (`title`, `runId`, `planName`, `planSha256`, `programSidecarSha256`, `dutSerial`, `operatorName`, `attestationKind`, `attestationDetail`, `attestationAt`, `result`, …), and optional sample-driven vector charts. External runs carry the hashes of the exact plan and optional sidecar buffers admitted by the worker; an external plan without a sidecar renders `Not present`, while legacy and built-in runs render missing identities as `Not recorded`. `EmbedPlotsInReport` controls plotted figures in the built-in reports. The plotting module supports numeric linear and logarithmic axes, engineering units, reference traces, and limit masks. [Report libraries and plotting examples](typst-report-chart-generation.md)

Certification **export and print** can require a badge attestation when `RequireAttestationBeforeExport` is on; opening and preview stay available so the operator can review the unsigned PDF first. Physical PAdES certification also requires the PIV 9C certificate's SHA-1 thumbprint in the machine-policy signer list. An empty list fails closed for embedded signatures while configured mock and permitted presence attestations remain available. Review historical PDFs from Results. Certified export and print apply the effective machine policy to the signing certificate.

Before deployment, [check the PIV 9C profile](windows-smart-card-signing-validation.md#piv-9c-profile-preflight) for both report signing and physical restoration. **A pinned badge with Content Commitment (Non Repudiation) and only emailProtection or clientAuth extended usage is rejected.** Key Usage must include Digital Signature or Content Commitment. If Extended Key Usage is present it must include document signing or anyExtendedKeyUsage. Report and restoration approvals are independent. Neither overrides certificate usage. Windows and PKCS#11 check the captured leaf's UTC validity interval (both endpoints included) during preparation and again at signing. Synchronize the station clock. A policy failure stops signing without silently issuing a presence attestation. Verify chain trust, revocation status and trusted timestamps separately under site policy. Existing issued bytes retain their original evidence.

For custom Typst templates, print `sys.inputs.at("proofInstructions", default: "")` next to the attestation. The application supplies the selected proof before signing. `proofFormat` distinguishes embedded PAdES from detached mock training evidence. A presence sidecar records identity and a document digest only. A working report is unsigned. Check the original issued PDF in a signature-aware reader for embedded signatures and retain its evidence with the report. Never infer the proof from the reader type or the presence of a sidecar.

Chip/tap signing captures the badge, **recompiles** the certification PDF in memory with that party's name/serial/transport (so example reports show who certified), then freezes that attested document as `runs/{runId}/issued/{kind}/{revisionId}/{kind}-{revisionId}.pdf` (`RunReportArtifact.Role` = `issued`). The regenerable working copy at `runs/{runId}/{kind}.pdf` (`Role` = `working`) is left unchanged. For real credentials, OpenSC/vendor PKCS#11 middleware performs the on-card PIV 9C operation and miPDFlib creates an ISO 32000 **PAdES Baseline-B** embedded signature (`ETSI.CAdES.detached`) over the PDF `ByteRange`; no application-built raw APDU signature is used. The signer binds to the 9C certificate thumbprint captured with the badge, and the private key never leaves the card. A detached sidecar remains available when site policy allows presence-only attestation. A same-stem `{kind}-{revisionId}.attestation.json` sidecar beside the issued PDF stores the attestation metadata; for PAdES it also carries the same CMS plus certificate metadata. PIN prompts, failed signs, and Cancel leave both PDFs and the previous attestation in place. Results detail shows the same Certification summary from `run.Attestations`.

Results **Regenerate reports** recompiles those Typst templates to **working** PDFs from the persisted `run.json` (full PDF generation, not a lighter intermediate-only refresh). Captured samples/events in `run.json` are the durable record. Regenerating working does not delete issued PDFs or invalidate an attestation whose hash is bound to issued bytes. Immutable issued revisions retain their exact pre-issuance run snapshot and evidence; regeneration preserves their history. Storage pressure is handled by run retention / free-space gates, not by skipping PDF compile.

Programs declare `reportKinds` in `{planId}.program.json` (default `["status"]`). Optional `defaultReportKind` chooses which PDF Results opens on double-click (default `status`). Sample and Board demos generate **status** (includes DUT history when available) and **certification** (pass/fail + measurements only). Each generated working PDF gets its own file under `runs/{runId}/`. The `Reports` entries in `run.json` identify current files by kind and role, including existing runs with files named `status.pdf` or `certification.pdf`. Issued copies live under `runs/{runId}/issued/`. Results: click a run for detail, double-click for the default (working) report, or Open a specific artifact.

Loop samples stamp `IterationIndex` / `LoopPath` on `StoredSample` for report charts (last value per iteration); live Run plot stays chronological.

For an OpenTAP `Capture` table, publish `CaptureId` to identify one acquisition within the step execution. Use the same ID for its streamed batches and a new ID for a separate acquisition of the same metric. Publish `Coordinate` and `CoordinateUnit` for a physical X axis such as frequency in `Hz`. Keep the same coordinate unit on every row, including rows with missing coordinates. `CoordinateBasis` identifies what that coordinate means, and matching bases are required to overlay physical sweeps. `TimestampUtc` accepts a round-trip ISO 8601 timestamp. A missing capture value is retained as a plot gap. [Stored sample fields](../src/HardwareTest.Core/Runs/TestRunModels.cs)

### MES / QA file export

Set `AppSettings.ExportOpenTapResults` (Settings → **Export OpenTAP results (CSV)**). During each run the host writes published OpenTAP tables to `{DataDirectory}/runs/{runId}/opentap-results/{TableName}.csv`. These operator-facing CSV files are a transformed-text export: formula-like text headers, metadata, and cells are prefixed with an apostrophe so spreadsheet applications treat them as inert text, while typed numeric cells remain numeric. They are not an exact raw-text format; integrations requiring original plugin text should publish a separate non-spreadsheet artifact. Typst PDFs and `run.json` are unchanged. Default is off.

### Record instrument commands

To see what a run sent to its instruments, turn on Engineer / debug mode, open **Settings → Engineer tools and run options** and select **Record instrument commands during runs**. The checkbox applies from the next run, without a restart or program reload. Turning Engineer / debug mode on or off does unload the selected program, so reload it before you run. Recording stays on after you leave the mode, until you clear the checkbox. Default is off.

The Worker writes `{DataDirectory}/runs/{runId}/instrument-io.txt`. Scripted runs use `training-runs`. Each message has its local time, a number, the instrument address and the direction:

```text
2026-12-31 10:00:00.118 -06:00 -- step: Identify source
2026-12-31 10:00:00.121 -06:00 #2 GPIB0::10::INSTR > query "*IDN?"
2026-12-31 10:00:00.134 -06:00 #2 GPIB0::10::INSTR < 12.9 ms "Agilent Technologies,33220A,…"
2026-12-31 10:00:05.140 -06:00 #3 GPIB0::10::INSTR ! 5000.4 ms IOTimeoutException: "…"
```

`>` is written before the message goes out, `<` after it succeeds and `!` after it fails. A `>` without a matching line names the message that an instrument never finished. If the last line is not `-- end of run`, the Worker ended first or recording stopped after a file error.

Recording cannot fail or hold up a run. If the disk cannot keep up, lines are left out and counted in the file. After a file error, recording stops for that run. It does not start while free space is at or below `DataFreeSpaceWarnBytes`. In both cases Operator's log has a warning, unless its level is above `Warning`. Recording uses a changed threshold after Operator restarts. Text is cut after 2,048 characters and binary replies after 256 bytes. At about 4 MB the file becomes `instrument-io.previous.txt` and a new one begins, so a long run keeps its latest messages. If another program holds a file open at that point, the current file can grow to about 8 MB, and then recording stops for that run. Run retention deletes both files with the run.

**Export package** includes these files when they can be read, and its result message says so. There is no package for a run that lost its Worker, a diagnostic selection or a simulation. Copy the files from the run folder for those. The files contain whatever the instruments return, including serial numbers, so check them before you send a package outside your organization.

The record covers managed VISA sessions and commissioned native GPIB routes. It leaves out native GPIB status polls, scripted native GPIB, station serial ports, the standalone VISA runner and custom plugins that open their own connections. For those, or for what the driver puts on the wire, use the VISA vendor's own trace tool.

### Record an intentionally skipped observation

Use an explicit row for every optional check that the approved procedure permits the operator to skip. Keep the numbered metric in `Name`, even when the step publishes a separate `DisplayName`. For example, a procedure that already allows a refurbished unit to bypass an erase check can publish this table.

```csharp
Results.PublishTable("Evaluated", ["Name", "DisplayName", "Verdict", "SkipReason"],
    new[] { "12.4" }, new[] { "Memory erase" }, new[] { "Skipped" },
    new[] { "Operator declined erase on refurbished unit" });
```

The host recognizes `NA`, `N/A` and `Skipped` after trimming and ignoring case. It also reads `RowVerdict` in place of `Verdict` and `Reason` in place of `SkipReason`. Use one verdict and one reason column. If an `Evaluated` table has both `Verdict` and `RowVerdict` and they differ, a run that contains skips ends as an error. A table that itself contains a skip must have only one of them. The same explicit markers work on legacy `Scalar` rows. Only a skipped observation can omit `Value` or use a null or NaN placeholder without counting as a missing reading. In a mixed table publish finite values and the original verdicts for the other rows. A missing name or blank reason blocks acceptance. Empty text, invalid values and OpenTAP `NotSet` never signal a skip.

Beside a skip, a step's own `Pass` counts as an observation only when that step published a reading or an evaluated table, when its spectrum envelope passed, or when it published an `Analyze` table and the run holds a reading for it to judge. A step with child steps must publish an evaluated table, because its `Pass` can come from a child, unless all of them are skipped waits. A row in any `Scalar` table whose verdict says `Fail`, `Error` or `Cancelled` counts against the run, even when its step passed. A run with skips therefore needs at least one passing row, or a reading together with a passing step. A completed `NotSet` step beside skips is neutral. It neither passes nor blocks the group. A malformed or missing reading in a table that contains skips is an error, and its row stays in the record. So is a `Scalar`, `Sample` or `Capture` table without a `Value` column, or an `Analyze` table without a finite `Mean` in every row, in a run that contains skips. The same applies to a Boolean or a named state published as a `Value` or `Mean`. Publish a digital reading as 0 or 1. An empty cell in a `Sample`, `Scalar` or `Capture` table without skips is stored as `NaN` and is not a reading. The step that publishes it decides whether one may be missing, so give it a verdict other than `Pass` when none may. **Channel Average** and **Apply Transfer Function** refuse an empty reading, and a result that is not finite.

Run and Results show skips separately from failures. Search Results by number or reason and clear **Failed results only** to see them alongside failed readings. CSV retains the published name, reason and execution ID, with `Skipped` and a dash for the value and any limit cells. The run document uses `rowVerdict: "Skipped"`, `skipReason` and the existing named `"NaN"` value representation. Treat the verdict as authoritative. A finite placeholder also contributes no reading, limits, history, chart point or reference mean. Authoring preserves a schema 9 recording with named, explained skips during import and excludes skips from formulas. All actual measurements must remain finite. A skipped required reference input prevents acceptance and a station check containing skips cannot qualify the station.

A group needs at least one pass, all siblings complete and no failure, error or cancellation to pass. A group of skips finishes as **Skipped**. An all-skipped run never qualifies or triggers automatic certification. Review the evaluated and skipped counts and each numbered skip in the built-in PDF. A skip grants no permission to bypass mandatory procedures, operator confirmations, cleanup or other gates.

**Upgrade and rollback.** Back up the station data and drain active runs. Install the matching Operator, OpenTAP Worker (protocol 15), report worker, Authoring tools and report library before deploying a publishing plugin. The table itself does not advertise a minimum host version. Keep these plugins and data separate from older installations. Schema 9 introduced explicit skips. New runs use schema 11. Older readers can lose the reason or reject the new verdict. Update custom templates to call `observation-summary` and `evaluated-results` from the current `lib/sample-chart.typ` and verify a reloaded mixed report before production. Preserve frozen templates and issued artifacts. To roll back, remove the updated publisher from service, drain both workers and follow [the station rollback procedure](#preserve-diagnostic-evidence-during-upgrade-and-rollback). Keep schema 9 to 11 evidence with the matching software. Never relabel or down-convert it.

### DUT history and compare

After Pass/Fail, the shell compares channel means on the current run to the last 10 local runs with the same DUT serial + plan ([`DutHistoryService`](../src/HardwareTest.Core/Runs/DutHistoryService.cs)). Metrics group by Presentation `MetricKey` when set (else Channel). Watch/Alert thresholds default to 5%/10%, or per-metric via Presentation `HistoryWatchPercent` / `HistoryAlertPercent` / `HistoryEnabled`. Absent `HistoryEnabled` (legacy records) means **no comparison**, not default thresholds. History detail lives on **Results**; when `ShowDutHistoryOnRun` is on, the one-line operator summary goes to the **shell notification strip**.

Opening a run also shows **Compare with previous**: the latest earlier run with the same DUT serial + plan ([`RunComparisonService`](../src/HardwareTest.Core/Runs/RunComparisonService.cs)). Missing metrics are listed as unavailable. Comparison never blocks Run. Export packages include `diagnostics.txt`; Settings **Copy diagnostics** includes catalog sidecar self-check.

### Check debug settings before upgrading a station

Earlier releases ignored the saved log settings. `LogMinimumLevel`, `EnableOsEventSink` and `EnableSyslogOnUnix` now take effect, so a switch that someone turned on long ago starts to write or send the log. Run `HardwareTest --print-config` on the station and correct them before you upgrade.

Operator protects shutdown, physical intervention, identity and reference acceptance steps when an engineer changes which steps are enabled. The same restriction applies to a group containing those steps. A registered `Shutdown` or `QueryIdentity` operation also keeps its authored operation in a custom group. If an external parameter controls several targets and one is protected, Operator refuses the whole edit. In Authoring, give the ordinary measurement its own parameter if it needs independent adjustment.

Before rolling out the paired Operator and Worker, back up the station settings and check saved parameter overrides for protected steps. An earlier Operator may have saved an `Enabled` setting even when the engineer only edited another field. A direct `Enabled` setting that matches the authored state (true or false) or an unchanged registered operation needs no edit. Operator accepts these without writing. Forwarded or conflicting protected values still fail. If program loading reports a rejected override, close Operator, inspect the named program and member in `planParameterOverrides`, remove the obsolete entry and reload the program. Verify the required steps in the compiled plan. Preserve unrelated station settings. Drain the bench before rolling back both applications together and keep any protected-step overrides removed.

**Apply & save** leaves blank optional numeric fields unset. You can change Sample Count without supplying limits. To remove a configured limit, correct the saved override or recompile the plan. Clearing an existing number in the editor is refused. Use finite numbers with a decimal point where needed. For Basic measurements use at least one sample or bit, nonnegative intervals and dwell limits, and a supported series compliance mode (`none`, `allSamples` or `dwell`). A fractional count, an overflowing value or a non-finite limit blocks saving. Check existing station overrides for these values before upgrading. In the temporary overlay, leave a field blank to keep its current value. Acquire Voltage shows Sample count and Interval (ms). Mean GTE shows Mean threshold. Changing a resource alone preserves the active measurement settings. For example, after saving 24 samples and temporarily applying 7, leave the count blank and choose another resource. **Run Selected** uses 7. Your saved station count remains 24. Reopening the plan restores saved values. The temporary controls clamp counts to 1–4096 and intervals to 1–60000 ms. Use **Apply & save** to configure a zero interval. Moving to another step clears the temporary measurement fields. Install matching Operator and Worker versions together. If the Worker cannot identify the applicable controls, Operator refuses the overlay before making changes.

For **Run Selected**, leave the debug slot unselected to use the saved resource bindings. When you choose a slot, Operator checks the requested step and binding again before it starts the run. The selected ID and full path must still match, even without a debug slot. Give sibling steps distinct names, including when compared without regard to case. When a step name includes a slash, use its current full path. For example, address a step named `Group/A` under `Other` as `Other/Group/A`. Short-name lookup applies only to names without a slash. Renaming a top-level step reserves its old path until reload. If you rename `A` to `Temp`, address a different step named `A` as `Other/A`. After extensive renaming, use full paths or reload the plan. If an embedded program generates new step IDs on reload, save a plan with stable IDs before using the overlay. A read-only resource cannot be rebound. A commissioning warning alone does not prevent a binding. A refused overlay stops preparation. If a step, parameter or binding write fails, the Worker may still finish the edit after a timeout. Operator blocks both Run commands until you use **Reload programs** and the plan loads successfully. Recheck the step, resource and settings before trying again. A forwarded rename also changes the paths of child steps. Reload and reselect the step if its path changed. If a program fails to load, any steps left on screen from the previous program cannot supply settings for the new one. Restore the program and use **Reload programs** before editing. **Apply & save** checks the owner of each field and waits for every parameter write to succeed before updating saved overrides. These editing checks do not validate an authored plan, establish electrical isolation or make a diagnostic run eligible for qualification. A selection, or a run with a step switched off, never changes the result of the whole program. After a run that failed, had an error or was stopped, **Entire program** keeps that result until the program runs again with every step on. When a selection leaves a skipped step out, its group stays **Skipped** until a step in the group takes a reading and passes. It says *last full run* when no step shows the reason any more. A run with every step on starts with all of them pending again. Before the first full run, **Entire program** follows the same rule as a group.

### Run part of a program for diagnosis

After changing Engineer/Debug mode, use **Reload programs**. The next idle Worker starts with the saved mode and requires a fresh plan load. In Engineer/Debug mode, open **Steps**, choose a test or group and open **Diagnostics**. Select **Add to diagnostics**. Dismiss the panel to choose another row. To run five of 35 suites, add those five groups. Review their full paths in the list, choose a path and use **Remove** to drop it, or use **Clear list** to start over. **Run diagnostics** executes the listed subtrees in program order. Adding a parent replaces any of its listed children. A repeated path runs once. Authored loop behavior still applies.

The list survives a refresh of the same program with matching files, step IDs and paths. Switching programs or leaving Engineer/Debug mode clears it. The list does not change enabled states or the targets of **Run** and **Run Selected**. Diagnostics use the current station profile and enabled states. The temporary overlay for the focused step applies only through the existing single-step controls.

Turn off reference acquisition and select compatible references for the included measurements. Include each required frequency producer or its enclosing suite. Diagnostic lists retain ancestors, enabled guards, reference checks and shutdown. Existing physical readiness, equipment admission and cleanup requirements still apply. Every list run is non-certifying, even if the list covers the entire plan or collapses to one step.

Custom Operator sessions must implement `IOpenTapAdmissionSession` alongside `IOpenTapRunSession`. Prepare the run against the loaded plan, verify that selection again at dispatch and return the same selection in the summary. Whole-program runs require `includeCleanup: true`. Only a single-step request can ask to omit cleanup. The saved selection records the request. Physical stations still require cleanup even when the request sets `includeCleanup` to false. Check the recorded shutdown steps for what actually ran. When switching between a list, another list or the whole program, prepare station readiness again.

For integrations, pass 1–64 full paths to the `RunSelectionAsync(IReadOnlyList<string> stepPaths, …)` overload. Paths are case-insensitive and limited to 1,024 UTF-16 code units each and 8,192 total before deduplication. A missing, ambiguous, empty or disabled path rejects the entire request. To record the request before execution, call `PrepareDiagnosticAsync` and pass that admission to `RunVerifiedAsync`. The string overload keeps its existing scope and cleanup options.

Use **Apply** to change which steps are enabled. A disabled parent excludes all its children. Operator keeps the changes while preparing the same program and when you refresh its catalog entry. **Run Selected** still targets one enabled step or group. It cannot select a child under a disabled parent. Temporary instrument addresses clear when you switch programs or exit Engineer/Debug mode. Check the binding before each run.

Operator and Worker check the selected IDs and enabled states against the authored plan before execution. For a file program they also compare the exact plan and sidecar contents. If either file changes, reload the complete program and choose the steps again. If the Worker reports different steps, a missing execution scope or an incompatible protocol, stop using that pair and reinstall both applications from the same build. The [Worker deployment guide](advanced-instrument-workflows.md#diagnose-an-unresponsive-worker-after-a-stop) covers startup and rollback.

Any difference from the authored enabled states makes the attempt a **Diagnostic selection**, even if you use the ordinary **Run** command. Operator records the requested changes and a digest of the effective selection when it first saves the attempt. A diagnostic run can produce an unsigned status report. It cannot renew station health or acquire a reference. To resume full testing, restore all authored states, remove conflicting saved Enabled overrides, reload, verify the complete program and use **Run**. On leaving Engineer/Debug mode, reload before running if prompted.

For spectrum checks, bind captures to their producing step IDs. A disabled producer has no capture requirement. An unknown producer, a missing required capture from an enabled producer or a missing frequency input still blocks a pass. Unbound captures remain required for the whole program. Single-step and diagnostic list runs check unbound captures only when observed.

### Preserve diagnostic evidence during upgrade and rollback

Before upgrading, back up the plan and station settings. Check each program’s `planParameterOverrides` in `settings.json` for entries that change a step’s authored `Enabled` value, including linked plan parameters. Operator mode refuses these changes. Reloading alone reapplies the saved values. Close Operator, correct or remove the conflicting entries and reopen it. If the change belongs in production, update and recompile the authored program and repeat station acceptance. Overrides that leave the authored selection unchanged remain compatible.

Upgrade Operator, Worker and evidence readers together. Schema 6 list runs add `selection.roots.items` with each retained step ID and full path in execution order. The single-step fields remain empty. The mask digest covers the ordered roots and effective enabled set, including support steps. Existing full-suite, enabled-state edit and single-step digests are unchanged. Reopen a test run in Results and check the diagnostic label and listed paths in the run details. Before rolling back, preserve these runs and recordings with their matching reader. Earlier schema 6 tools can reject or discard the list, so use a separate pre-upgrade data copy as described below.

A run recorded as `diagnostic-selection` can pass the checks it performed without qualifying a DUT. Results shows **Diagnostic selection** on the original attempt and in history. DUT history and comparisons keep diagnostic and ordinary measurements separate. To share the outcome, open the unsigned status PDF in Preview and save a copy. The built-in template keeps the diagnostic label visible even on a station that supplies a custom template. A suite status report carries the same warning if a member is diagnostic. Authoring also marks these recordings as preview only in the workspace and in `--eval-formulas` output. Certification, badge presence attestation, package export and promotion to a bench reference are unavailable for these runs.

Use one runs directory for both the file run store and the file suite store. Keep production and scripted evidence in separate directories. When either store requires a specific mode, every member of the suite must match it, including members retained only in the suite. Split mixed batches before saving or reporting. Even a recovery store that accepts either mode requires one mode per suite. If an older suite mixes modes, preserve the original and use separate new suite IDs for each mode. A saved attempt keeps its original production or scripted mode, even in a shared recovery directory or when only the suite retains its record. Use a new run ID and suite ID for a new attempt in another mode. The report service checks saved membership there even if constructed without an explicit suite store. Use `FileSuiteRunStore` to save the suite link and refresh its members. Reporting without an explicit suite store records new members but leaves existing members and the suite link unchanged. New member records are saved before PDF rendering and can remain if rendering fails. A member saved only inside a suite still counts as existing. A failed render leaves its previous verdict intact and does not recreate its separate run file. After a rendering failure, retry with the revised suite. If you have closed it, reopen the last saved suite and reapply unsaved changes before regenerating. A custom store without this coordination cannot publish suite PDFs.

Use unique IDs across suites and their members, including after filename sanitization, case folding and removing trailing dots and spaces. On case-sensitive filesystems, older IDs that differ only by case can block new saves and reports. Preserve the originals and start new attempts with distinct IDs. Looking up a missing run or suite or previewing an unsaved run leaves its folder uncreated. If a save or report asks for a different spelling of a retained member’s ID, the file store rejects it before creating the conflicting folder. Reload the original suite to regenerate it. A folder left by a previous release may have different capitalization on Windows. If the store reports a spelling mismatch, preserve that folder and start a fresh attempt with a distinct ID. A saved suite reserves its ID before its first PDF. Generate that first report from the suite. The file store uses `RunId` as the identity of an attempt. Reusing it with the same schema and scope updates that attempt. Always generate a fresh ID for an unrelated run.

Before each suite save or report, the store checks whether another suite already uses the proposed suite ID for a member. If legacy suites share an ID this way, preserve both originals and use a fresh suite ID. A suite reserves each member’s ID, diagnostic scope and schema version even after retention removes the separate run file. A recovery copy alone can reserve them. If the store cannot read a suite file or its recovery copy, close any program holding the file, restore access and retry. Preserve both copies until the store can confirm membership. A read-only suite report blocks regeneration before any new member is saved. Open it with a compatible release or start a new suite with fresh run IDs. If a direct save or report conflicts with a retained member’s schema, reopen the suite and regenerate from there. If the separate run file and the suite already disagree, preserve both and resolve the discrepancy before regenerating.

When adapting a store, keep the suite report’s `suiteHealthVariances` map even when it is empty. The file store uses this field to recognize an aggregate created without a separate suite link. On the first new ID or suite update after opening a store, allow time to read membership from saved suites. The store caches member IDs, scopes and schema versions and refreshes them when a suite file changes. Both the primary suite document and its recovery copy reserve member IDs. Keep the role of each saved run intact. To regenerate a legacy aggregate, use the suite report action.

Empty directories do not count toward the completed-run limit and may still expire by age. Reload a stale suite before reporting. If adding a diagnostic member would change an existing ordinary report, start a new suite. Use a single writer per data directory. These checks coordinate operations within one process and do not provide a crash transaction across files.

Back up the data directory and upgrade Operator and the station tools together before using diagnostic records. New runs use schema 11, which records the planned and waited seconds of [timed waits](#timed-waits). Schema 10 introduced [explicit spectrum frequency modes](advanced-instrument-workflows.md#frequency-dependent-spectrum-acceptance). Schema 9 introduced [explicit skips](#record-an-intentionally-skipped-observation). Schema 8 introduced the [initial report plot policy](session-fields-and-reports.md#set-plot-defaults-for-one-program). Ordinary runs retain their original schema 5, 6, 7, 8, 9 or 10 when saved or regenerated from a suite. Schema 4 remains read-only. Supply writable versions for all members and use schema 6 or later for diagnostic selections. Use empty lists for absent report, attestation and reference data. Supply a report kind for every artifact and keep diagnostic artifacts in the working role. A missing reference value is invalid, even if a zero would be a valid reading. Verify that a reopened diagnostic attempt still has its original scope and that a normal full-suite attempt can follow the approved signing policy.

**Keep older readers away from the upgraded data directory.** Schema 5 software blocks writes to schema 6 runs but can still include diagnostic samples in ordinary history or exports. To roll back, drain Operator and its workers. Resolve pending restoration duties and serial fences using the current tools before switching. Keep the upgraded directory intact, including all run evidence, signatures, duties and fences. Use matching current software for access to those records. Restore the prior software and programs with a separate copy of the pre-upgrade data. Reconcile intervening station changes and requalify before resuming production. Never use an older snapshot to bypass a pending duty or change a run version or scope to make it signable.

### Recover progress after Worker loss

If a dispatched Worker exits before returning a valid summary, open **Results → Measurements** for the cancelled or error attempt. **Partial diagnostics** opens at the last retained frames. Use **Earlier** and **Later** to inspect progress in receipt order. **Status** includes the original failure. Preserve the attempt directory and crash dossier when investigating the loss. Follow the [Worker recovery procedure](advanced-instrument-workflows.md#diagnose-an-unresponsive-worker-after-a-stop) before starting another attempt.

For example, a Worker may deliver 600 readings and six traces, then lose the connection. If the final trace had 130 points and only its first 128 arrived, Results shows those 128 points. It cannot establish the intended length, the missing values, a final verdict or a completed step. The listener can coalesce readings and may send only a message for an overload. Even a “Completed” progress message leaves the summary missing. A matching terminal summary takes precedence, including one received with a delivery error.

If delivery or Worker retirement fails after a matching terminal summary arrives, **Worker delivery failed** identifies the attempt. Open **Results** to see the measurements, steps, comparison results and original error. The optional field `workerDeliveryResult` introduced in schema 7 records the original Worker result. For a physical run with failed delivery, that original result does not confirm terminal safety. Physical reuse remains blocked until fresh independent recovery feedback. A Worker pass becomes an error unless reference acceptance failed, in which case the saved verdict is failed. Other terminal results are retained. This evidence is for review only. The attempt cannot qualify station health or references, enter DUT history, supply a waveform comparison or Authoring recording, join a suite, or generate reports. It never reuses prior attempts to fill the summary.

When per-run DUT confirmation is enabled, confirm the DUT again after a completed run, including an inconclusive result. Completed inconclusive steps count toward session attempt history. A missing terminal reply, failed delivery or cancellation before the first step adds no attempts. Authoring cannot preview comparisons or procedure rows from interrupted attempts. Saved reference comparisons after a delivery failure must agree with the measurements and frozen reference values for that attempt.

For integrations, read the optional `workerLoss` object in run schema 7 or later with a compatible reader. Version 1 identifies the public run, Worker generation and private attempt. Frame sequences start at one and preserve the received order within each batch. `receivedFrames` and `receivedSamples` count progress deliveries, including ones beyond retention. The separate `readoutUpdates` count covers display-only prompt updates excluded from frame numbering and retention. A refresh that carries a sample, event or terminal result still counts as progress. `missingTerminalSummary` is always true. `truncated` means the host could not retain all delivered frames. Check `limitReached`, `spoolFailed` and `projectionFailed`. A false truncation flag says nothing about data that never arrived. Startup cancellation does not replay earlier observations.

Operator keeps a prefix of up to 32,768 frames, 65,536 samples and 16 MiB of encoded frames, with a 256 KiB per-frame limit and at most 128 points per capture batch. It spills chunks once they reach 256 KiB to an attempt-local temporary file and removes it on close. Reserve additional space for final JSON publication. A storage warning calls for checking disk space and permissions. If the final save itself fails, the provisional run may be all that remains. A crashed Operator can leave a `.progress-*.tmp` file behind. The temporary file does not provide recovery after an Operator or station crash.

The original selection, simulation identity and station admission stay attached. In schema 9, a recovered sample can carry `skipped: true`, `skipReason` and `metricDisplayName`. The Results view shows the skip in the progress log only. The normal sample, event, step, attempt and commissioning collections stay empty. Partial diagnostics cannot qualify station health or a bench reference, enter a suite, generate reports, be signed or be exported as a report package. Do not map their readings into complete evidence. Schema 6 tools treat schema 7 and later records as read-only and cannot display these frames. Schema 7 tools treat schema 8 and later records as read-only and cannot reproduce the initial plot policy. Schema 8 tools treat schema 9 and later as read-only and may not understand skips. Schema 9 tools treat schema 10 and later as read-only and cannot apply explicit frequency modes. Schema 10 tools treat schema 11 as read-only and do not show the times of timed waits. Keep the upgraded directory with its matching software when rolling back.

## What stays demo-specific

- Basic plugin steps (`AcquireVoltageStep`, `MeanGteStep`, `OperatorInputStep`, …).
- Engineer/Debug overlays `TrySetAcquireSettings` / `TrySetMeanGteThreshold` (sample step types only; prefer the parameter bridge). Prefer `TryGetStepConditionSummary` for read-only display of unknown steps.
- `LoadSampleProgramAsync` / `LoadBoardDemoProgramAsync` / `LoadTimingDemoProgramAsync` on `IOpenTapSession` — ignore once you only ship disk plans.

Plan-shape fixtures (`LoadPlanShapeAsync`) live on the concrete `OpenTapSession` / `FakeOpenTapSession` for tests, not on `IOpenTapSession`.

## Operator shell applications

The Avalonia exe is a shell. Built-in Home / Run / Results / Settings (plus engineer Inspect / Instruments) stay the test pack. Extra planning or analysis UIs are `IShellApplication` class libraries that share that shell.

1. Implement `IShellApplication` in a separate project that references `HardwareTest.Shell.Abstractions` (and Avalonia for views). Do not add a second `Window`.
2. Use a page id that is not in `ShellBuiltInPageIds` (Home, RunTest, Inspect, Results, ReportPreview, Instruments, Settings).
3. Set `ShellPagePlacement.Operator` for standing operator nav, `Engineer` for debug-only, `Contextual` for pages opened from a parent.
4. Optionally contribute `HomeTiles` (same placement rules) and `WarmAsync` for deferred start work while the startup overlay is visible. A faulted `WarmAsync` does not skip other apps.
5. Bake by calling `services.AddShellApplications(new YourApplication())` from host composition (see in-repo [`HardwareTest.ShellApps.Notes`](../src/HardwareTest.ShellApps.Notes/)). The host does not scan directories or load extra DLLs at launch.
6. Guest pages take exclusive bench I/O through Core (`IBenchOperationCoordinator`); they must not open a second VISA resource manager. `BenchOperation.DeviceTransfer` fails closed against Run, Instruments `*IDN?`, and VISA mode swap.
7. Persist under `IShellHost.GetAppDataDirectory(app.Id)` (`{DataDirectory}/shell-apps/{appId}/`). App ids must be a single segment (`letter`, digit, `.`, `-`, `_`). Do not write outside that folder. App data (`shell-apps`) is distinct from OpenTAP `plugins/`.

The in-repo Notes app is engineer-only so operator nav stays Home / Run / Results / Settings. Settings → About lists baked app title and version; Copy diagnostics includes that list.

## Rename checklist

1. Rename solution/projects/namespaces from `HardwareTest` to your product id.
2. Update OpenTAP `[Display(..., Groups: ["HardwareTest"])]` on plugins.
3. Update CI paths, `dirs.proj`, publish output names, and Typst “Generated by …” strings.
4. Update env var prefix if desired (`HARDWARETEST_*` including `HARDWARETEST_OPEN_TAP_PLUGIN_DIRECTORIES`).
5. Re-run ViewModels, OpenTAP host, and E2E smoke tests with `-r win-x64`.

## Configuration reference

Precedence (low → high): **built-in defaults → `settings.json` → environment → command line**.

See [Native GPIB, spectrum acceptance and operator handoffs](station-transport-and-acceptance.md) to commission a physical route, declare golden spectrum limits, or package a guided operator interaction.

Env alone is enough for a sealed install. Missing or read-only `settings.json` is degraded, not fatal. Operator does not start while another program locks the file, because it cannot tell whether the station is scripted. Settings UI save writes the file only for keys **not** overridden by env/CLI. Diagnostics table + `--print-config` show provenance.

| Setting | Environment | CLI |
| --- | --- | --- |
| `DataDirectory` | `HARDWARETEST_DATA_DIRECTORY` | `--data-directory` |
| `UseMockVisa` | `HARDWARETEST_USE_MOCK_VISA` | `--mock-visa` |
| `LogMinimumLevel` | `HARDWARETEST_LOG_MINIMUM_LEVEL` | `--log-level` |
| `EnableOsEventSink` | `HARDWARETEST_ENABLE_OS_EVENT_SINK` | `--enable-os-event-sink` |
| `EnableSyslogOnUnix` | `HARDWARETEST_ENABLE_SYSLOG_ON_UNIX` | `--enable-syslog` |
| `SyslogHost` | `HARDWARETEST_SYSLOG_HOST` | `--syslog-host` |
| `SyslogPort` | `HARDWARETEST_SYSLOG_PORT` | `--syslog-port` |
| `PlotRefreshHz` | `HARDWARETEST_PLOT_REFRESH_HZ` | `--plot-refresh-hz` |
| `ThemePreference` | `HARDWARETEST_THEME_PREFERENCE` | `--theme` |
| `EmbedPlotsInReport` | `HARDWARETEST_EMBED_PLOTS_IN_REPORT` | `--embed-plots` |
| `ExportOpenTapResults` | `HARDWARETEST_EXPORT_OPENTAP_RESULTS` | `--export-opentap-results` |
| `TraceInstrumentIo` | `HARDWARETEST_TRACE_INSTRUMENT_IO` | `--trace-instrument-io` |
| `ShowDutHistoryOnRun` | `HARDWARETEST_SHOW_DUT_HISTORY_ON_RUN` | `--show-dut-history-on-run` |
| `OperatorSessionIdleMinutes` | `HARDWARETEST_OPERATOR_SESSION_IDLE_MINUTES` | `--session-idle-minutes` |
| `OperatorSessionIdleWarnPercent` | `HARDWARETEST_OPERATOR_SESSION_IDLE_WARN_PERCENT` | `--session-idle-warn-percent` |
| `RequireDutConfirmEveryRun` | `HARDWARETEST_REQUIRE_DUT_CONFIRM_EVERY_RUN` | `--require-dut-confirm-every-run` |
| `IsEngineerDebugMode` | `HARDWARETEST_ENGINEER_DEBUG` | `--engineer-debug` |
| `OpenTapPluginDirectories` | `HARDWARETEST_OPEN_TAP_PLUGIN_DIRECTORIES` *(`;` / `Path.PathSeparator`)* | `--opentap-plugin-dirs` |
| `ReportTemplateName` | `HARDWARETEST_REPORT_TEMPLATE_NAME` | `--report-template` |
| `CrashEnabled` | `HARDWARETEST_CRASH_ENABLED` | `--crash-enabled` |
| `CrashDirectory` | `HARDWARETEST_CRASH_DIRECTORY` | `--crash-directory` |
| `CrashRetentionCount` | `HARDWARETEST_CRASH_RETENTION_COUNT` | `--crash-retention` |
| `RedactIdentifiersInDiagnostics` | `HARDWARETEST_REDACT_IDENTIFIERS` | `--redact-identifiers` |
| `ExportDirectory` | `HARDWARETEST_EXPORT_DIRECTORY` | `--export-directory` |
| `PreferRemovableExport` | `HARDWARETEST_PREFER_REMOVABLE_EXPORT` | `--prefer-removable-export` |
| `RunRetentionDays` | `HARDWARETEST_RUN_RETENTION_DAYS` | `--run-retention-days` |
| `RunRetentionMaxRuns` | `HARDWARETEST_RUN_RETENTION_MAX_RUNS` | `--run-retention-max-runs` |
| `DataFreeSpaceWarnBytes` | `HARDWARETEST_DATA_FREE_SPACE_WARN_BYTES` | `--data-free-space-warn-bytes` |
| `DataFreeSpaceCriticalBytes` | `HARDWARETEST_DATA_FREE_SPACE_CRITICAL_BYTES` | `--data-free-space-critical-bytes` |
| `AllowOsFolderBrowse` | `HARDWARETEST_ALLOW_OS_FOLDER_BROWSE` | `--allow-os-folder-browse` |
| `ClockSkewWarnThresholdMinutes` | `HARDWARETEST_CLOCK_SKEW_WARN_THRESHOLD_MINUTES` | `--clock-skew-warn-threshold-minutes` |
| `NtpHost` | `HARDWARETEST_NTP_HOST` | `--ntp-host` |
| `UseMockOperatorCredential` | `HARDWARETEST_USE_MOCK_OPERATOR_CREDENTIAL` | `--mock-operator-credential` |
| `RequireCredentialForOperator` | `HARDWARETEST_REQUIRE_CREDENTIAL_FOR_OPERATOR` | `--require-credential-for-operator` |
| `RequireAttestationBeforeExport` | `HARDWARETEST_REQUIRE_ATTESTATION_BEFORE_EXPORT` | `--require-attestation-before-export` |
| `AllowPresenceInLieuOfSigning` | `HARDWARETEST_ALLOW_PRESENCE_IN_LIEU_OF_SIGNING` | `--allow-presence-in-lieu-of-signing` |
| `ProbeBadgeWhenTechnicianFocused` | `HARDWARETEST_PROBE_BADGE_WHEN_TECHNICIAN_FOCUSED` | `--probe-badge-when-technician-focused` |

Also: `--settings <path>`, `--print-config` (dump effective config + provenance and exit 0), `--validate-plan <path>` (validate and exit; `1` on errors, `0` if only warnings; bare path exits `2` with usage and does not start the UI), `--version` / `-v`. Avalonia-free equivalent: `HardwareTest.PlanValidate <path> [...] [--strict] [--format text|json|sarif] [--opentap-plugin-dirs <dir>]` (explicit plugin dirs are trusted for that process; `--strict` fails a missing sidecar). Debug builds: `--simulate-crash {fatal|recoverable|command}`. Nested lists use `HARDWARETEST_<LIST>__{n}__<PROP>` (e.g. `HARDWARETEST_PLAN_SLOT_OVERRIDES__0__RESOURCE`).

Bootstrap is two-stage: stage 1 resolves `DataDirectory` + `LogMinimumLevel` from env/CLI before logging; stage 2 loads `settings.json`, re-applies overlays and uses the resulting `LogMinimumLevel` from then on. A level changed in Settings applies at the next Operator start. Warnings and errors of the Worker appear in Operator's log at their own level. Its other lines appear at `Debug`.

**System log.** Operator can also write its log to the Windows Event Log (`EnableOsEventSink`) or, on other systems, to a syslog server (`EnableSyslogOnUnix`, `SyslogHost`, `SyslogPort`). Both are off by default and apply at the next Operator start. To change them, turn on Engineer / debug mode and open **Settings → Engineer tools and run options**. They stay on after you leave that mode. Entries below `Information` stay in the log files, whatever the log level. Operator connects in the background, so the system log misses the first entries, and a start that is refused because of its settings or machine policy does not appear there at all. If Operator cannot connect, it starts as usual and the newest file in `{DataDirectory}/logs/` has a warning with the reason, unless the log level is above `Warning`.

* **Windows Event Log:** an administrator must register the source once per computer, best when the station is set up. Open **Windows PowerShell** (not PowerShell 7) with **Run as administrator**, run `New-EventLog -LogName Application -Source HardwareTest`, then restart Operator. Entries appear in Event Viewer under **Windows Logs → Application**.
* **Syslog:** Operator sends RFC 5424 messages over UDP. The server must accept UDP. Many local syslog services do not by default, so the default address `127.0.0.1` may reach nothing. UDP gives no answer, so Operator cannot tell. An IP address is safer than a name: a name is looked up once at start, and if that fails, syslog stays off until the next start. Messages are not encrypted and can contain serial numbers and names, so use a network you trust. Entries too long for one UDP message (about 64 KB) are only in the log files.

Crash dossiers land under `{DataDirectory}/crashes/` (or `CrashDirectory`): `crash.json`, `log-tail.txt`, `config.json`, `session.json`. Unreviewed dossiers and recoverable faults publish to the **shell notification strip** with Export / Open folder / Dismiss. Settings → **Open crashes folder** is hidden when `AllowOsFolderBrowse` is false and Engineer debug is off.

**Export / storage:** Results **Export to…** copies working and issued PDFs + `run.json` + optional `*.attestation.json` (+ optional CSV and [instrument command records](#record-instrument-commands)) to a chosen destination. When an issued copy exists it is exported as `{kind}.pdf` and the regenerable working PDF nests under `working/`. Print uses the issued PDF when present. Results lists both copies in-app (Working / Issued) so appliances do not need a file browser. The Export package dropdown is filled from (1) inserted removable media (`DriveType.Removable` on Windows; `/media/*/*` and `/run/media/*/*` on Linux), (2) Settings **Export directory** (`ExportDirectory` / `HARDWARETEST_EXPORT_DIRECTORY` / `--export-directory`), then (3) `{DataDirectory}/exports` labeled **Local exports** when nothing else is listed. Each row shows the kind and the path. Settings **Prefer removable media for export** (`PreferRemovableExport`) controls whether removable volumes are listed first. Home crash **Export support bundle** uses the same targets. Retention prunes completed `runs/` folders by age/count using the injected clock; free-space warn/critical gates Run and surfaces on the shell strip (Critical is non-dismissible).

**Clock:** Idle/stale, retention, and run-complete stamps use `IClock` (`SystemClock` → `TimeProvider`). Startup compares the clock to optional `NtpHost` (500ms timeout) or `{DataDirectory}/clock-last-good.json`. Skew above `ClockSkewWarnThresholdMinutes` (default 5) publishes a dismissible Warning on the shell strip and **does not block Run**. Safety Stop / worker kill must not wait on NTP. Appliance time sync: [appliance-linux.md](appliance-linux.md).

**Shell notifications:** MainWindow keeps a reserved-height strip above page content (idle caption **Ready**). Run severity, storage health, suite completion, DUT history one-liners, Home crash recovery, and clock-skew warnings publish into [`ShellNotificationViewModel`](../src/HardwareTest/Features/Shell/ShellNotificationViewModel.cs). Precedence: Critical > Error > Warning > Info. Session confirm and operator interaction stay on the Run board.

**Operator touch:** Interactive operator controls use a **MinHeight ≥ 40** floor; compact nav Pause/Stop are **48×48**. The Run page uses mutually exclusive **Steps / Details / Chart** tabs. Hierarchical plans can keep an optional **Overview** sidebar (hidden on compact boards). Disabled Run / Run Selected show the blocking reason as an inline tip. Double-tap remains an accelerator (select + **Details** / **Open report** / **Chart**). Constants: [`OperatorTouchDensity`](../src/HardwareTest/Features/Shell/OperatorTouchDensity.cs). Full kiosk image bake is not in this repo; container rails are in [containers.md](containers.md).

### Schema versions

Every persisted JSON document carries an integer `schemaVersion`. Bumps are deliberate (see [`SchemaVersions`](../src/HardwareTest.Core/Serialization/SchemaVersions.cs)). Absent/`0` = legacy; greater than current = load read-only (never overwrite). Golden fixtures live under `tests/fixtures/schema/`.

| Document | Current | Changelog |
| --- | --- | --- |
| `AppSettings` (`settings.json`) | 1 | Initial stamped shape. |
| `UiState` (`ui-state.json`) | 1 | Initial stamped shape. |
| `TestRunRecord` (`runs/{id}/run.json`) | 11 | Version 11 adds the optional `timedWait` with planned and waited seconds. Version 10 adds explicit spectrum frequency modes. Version 9 adds explicit skipped observations and reasons. Version 8 adds the optional `initialPlotPolicy`. Version 7 adds optional `workerLoss` diagnostics and the original outcome in `workerDeliveryResult` when terminal delivery fails. Version 6 distinguishes non-certifying diagnostic selections. Working and issued artifacts retain admitted plan and optional program-sidecar SHA-256 identities. Missing identities stay unknown for legacy and built-in plans. Versions 5 through 10 keep their original schema and reference evidence when saved. Version 4 supports read-only inspection. Older versions require external conversion. |
| `SuiteRunRecord` (`runs/suites/{id}/suite-run.json`) | 1 | Initial stamped shape. |
| `CrashReport` (`crashes/{id}/crash.json`) | 1 | Initial crash dossier. |
| `StationHealthRecord` (`station-health/{profileId}.json`) | 1 | Station-scoped cal / health snapshot. |

Each new issued report lives under `runs/{id}/issued/{kind}/{revisionId}/` with its PDF, attestation sidecar, and exact pre-issuance `run.snapshot.json`. Regenerating the working report preserves issued history. Suite members use the same run schema gate; future-schema members prevent suite saves. Per-run locks coordinate writers within one process; shared directories used by multiple processes require separate coordination.

## Custom mixins

Use mixins for product-specific step settings without forking every step type.

1. Create a plugin class library (OpenTAP package reference matching Basic) with:
   - An embed type implementing `IMixin` and `[Display]` properties.
   - An `IMixinBuilder` marked `[MixinBuilder(typeof(ITestStep))]` that returns `MixinMemberData` with `EmbedPropertiesAttribute`.
2. Ship the DLL beside Basic or add its folder to `OpenTapPluginDirectories`.
3. Attach in **HardwareTest.Authoring** (Presentation on Save plan) or in **OpenTAP Editor / TUI** (right-click / mixin menu → Add Mixin). The operator Avalonia shell does not add mixins.
4. On the Run board (Engineer/Debug), select the step → **Station overrides** shows grouped mixin fields → **Apply & save** persists `PlanParameterOverrides` (TapPlan unchanged).
5. Demo reference: `AnnotationMixin` / `AnnotationMixinBuilder`; sample Identity Check is pre-attached for CI/UI demos.

### Smart-card signing provider setup

`PhysicalSigningBackend` is a read-only projection of [HardwareTest machine policy v1](machine-policy-v1.md). The administrator selects Disabled, Pkcs11, or Windows in protected `policy.json`; settings, environment, command line, and files in the release kit have no authority. Selection is explicit and failures never substitute another backend. Windows uses the exact captured 9C certificate in the current user's Personal store and acquires a hardware CSP/KSP key on a retained STA/OLE worker. Middleware owns PIN dialogs, attached to the current application window; headless hosts cannot open them. RSA CSP/KSP and ECDSA P-256/P-384 KSP create embedded PDFs through the same certification verifier and immutable issuance store. See [Windows acceptance](windows-smart-card-signing-validation.md).

A PKCS#11 policy pins an absolute administrator-owned module root, module path, and SHA-256. Missing, moved, tampered, linked, network/removable, writable, or mismatched-architecture modules fail before native loading. Linux loads a sealed approved snapshot; Windows retains target and ancestor leases through loading. macOS PKCS#11 is disabled pending protected-chain and platform-signature validation.

On Windows, approved modules must be on a fixed local volume and their PE machine architecture must match the running process (x86, x64, or ARM64). HID documents the default ActivClient directory as `%ProgramFiles%\HID Global\ActivClient` and its PKCS#11 library as `acpkcs211.dll`: [ActivClient files and processes](https://docs.hidglobal.com/activid-activclient-v8.2/activid-activclient/getting-started/activclient-files-and-processes.htm). Copy vendor middleware into a dedicated administrator-owned root before pinning it.

Settings > Operator credential > **Check signing setup** reports effective policy, resolved module, process architecture, availability, and stage. Windows diagnostics check only Personal-store access; PKCS#11 diagnostics verify policy, path leases, architecture, and sealed bytes without native loading. Neither check enumerates cards, authenticates, signs a probe, or includes PINs, card serials, or certificate subjects. Backend and middleware fields remain read-only.

Signing preparation reads public certificate objects across tokens without login, requires exactly one certificate matching the captured 9C thumbprint, then authenticates only that selected token. Private keys may remain hidden until login; binding uses the selected certificate's `CKA_ID` after authentication. For ActivClient or another token declaring a protected authentication path, middleware owns the authentication UI and receives a NULL PIN; the application does not request an app PIN. Ordinary tokens request an app PIN after selection. Keys declaring `CKA_ALWAYS_AUTHENTICATE` authenticate again in the context-specific signing operation after `SignInit`. UTF-8 PIN buffers are cleared after use. A selected authenticated session stays open through report compilation, one PDF signing operation, and revision commit; settings changes do not retarget it.

Wrong PIN, locked PIN, cancellation, removed card, certificate mismatch, configuration errors, and signing failure are terminal for the operation and do not trigger automatic retries or presence fallback. Only explicit capability unavailability (including missing captured 9C thumbprint) may use the site's presence fallback policy; explicit Skip signing remains a policy-controlled action.

Hardware acceptance remains **unrun**. Before production use, test ActivClient and OpenSC with the installed middleware architecture, two inserted cards, hidden private keys, an already logged-in token, protected-path token/key authentication, PIN cancellation, wrong/locked PIN behavior, reader removal during compilation/signing, RSA and ECC PAdES verification, and cancellation before issuance. Use synthetic certificates for automated tests and keep real identities and PINs out of logs.
