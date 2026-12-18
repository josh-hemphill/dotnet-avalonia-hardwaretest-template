# Testing

Current split-library setup and migration: [Instrument alpha workflows](instrument-alpha-workflows.md).

UI/board tests stay separate from OpenTAP plan-behavior tests. Both share the OpenTAP session contract (aggregating `IOpenTapSession` and focused surfaces); Avalonia Feature ViewModels inject the narrow `IOpenTap*` surfaces.

| Suite | Purpose | OpenTAP | Emulation |
| --- | --- | --- | --- |
| Architecture | Layering smoke (Avalonia/OpenTAP boundaries, single Window, `AppJsonContext`, plugin source must not use `Ivi.Visa`, no static `StepRuntime` pause/interaction) | Load assemblies only | None |
| Session contracts | Shared `IOpenTapSession` behavior (real + fake) | Real or `FakeOpenTapSession` | MockDmm / canned trees |
| ViewModels | Run board / session / filters / rollup UX | `FakeOpenTapSession` (in-memory trees + optional recording replay) | No real instruments |
| Core/OpenTAP host | Plan load, hierarchy, Run Selected mask, SafeShutdown, progress/samples | Real in-process `OpenTapSession` (documented test-only host) | `MockDmmInstrument` |
| Avalonia E2E | Shell wiring only (DUT → Run → Results/Inspect) | Worker-backed session (`OpenTapWorkerClient`) | MockDmm + `UseMockVisa` |
| Authoring UI | Real authoring window inputs, bindings, welcome state, preferences isolation, and layout/focus at 960×600 and 1280×800 | Offline sample workspace load/save | Temporary workspace + explicit preferences path |

CI preserves the required `test` (Windows) and `test-linux` checks as aggregates. Linux splits the work across four jobs. The host job runs native checks and Authoring (using the selected profile), UI runs headless Authoring UI and advisory E2E, VM runs ViewModels, StandaloneVisa, Core/host and architecture, and quality runs the checks described below. Each blocking test assembly must produce a nonempty TRX. The real provisioning checks run once per OS in Linux quality and Windows core. Local builds keep these checks by default. Windows always runs the complete Core/host and StandaloneVisa suites, native process ownership/cancellation, launcher/literal-path handling, atomic progress replacement, filesystem identity and authoring window/lifecycle smoke. Windows E2E is blocking; Linux E2E remains advisory. Host tests run without Coverlet; Linux collects Core-safe coverage and checks its floors once.

On Windows, full validation runs the VM, host, StandaloneVisa and architecture checks together, with separate jobs for Authoring UI, E2E and four groups of Authoring tests. Each group uses its own runner so OpenTAP tests remain serial within a process. Fast runs keep the same core and E2E jobs and run the existing Authoring and UI smoke tests together. The native process check still runs once per workflow. The Windows aggregate requires the entire matrix to succeed.

The Linux host job builds the Authoring test project with `--host-part authoring` and seeds the locked Notes dependencies. Windows UI and E2E build their own test projects. Windows core and Linux VM still build the full traversal. Publish jobs build the shipped applications directly and run verification, including the relocated CLI fixture and repeated StandaloneVisa generation. The separate release workflow keeps its archive and deployment checks and cancels superseded PR runs only.

Authoring package rejection tests copy a prepared installation per case. Fresh-install, repair and cold-process checks still exercise the real bootstrapper. The GUI build journey checks each invalid source separately before carrying all exclusions through the same import, pack and cancellation sequence.

To reproduce a full Authoring group locally, use `pnpm exec node tools/ci/main.ts build --host-part build`, followed by `pnpm exec node tools/ci/main.ts test:host --host-part build`. Substitute `library`, `workflows` or `other` for the final argument to select a different group. These group builds restore the locked Notes sample dependencies for offline shell tests before building the Authoring test project. New classes run in `other` automatically. The unfiltered `test:host` still runs the complete host and Authoring suites after a normal build. Review the slowest classes in the uploaded TRX files when rebalancing the groups in `tools/ci/lib/windows.ts`.

The PR policy allows fast validation for documentation, operator ViewModel tests and the existing operator feature directories `Home`, `Inspect`, `Instruments`, `Presentation`, `ReportPreview`, `Results`, `RunTest` and `Settings` under `src/HardwareTest/Features`. Startup/composition, shell infrastructure and newly introduced feature directories remain full. Shared Core/OpenTAP/authoring dependencies, plans, linked fixtures, shell apps, project or lock files, SDK/build configuration, CI tooling and unfamiliar paths require full validation. Missing or invalid PR diffs also require full. Renames include both old and new paths. Integration-branch pushes, the nightly run and manual dispatch always run full on both platforms and verify/upload both self-contained publishes. Superseded PR runs cancel; full integration runs finish.

`test:host --profile fast` retains logical authoring tests and safety guards, excluding tests explicitly tagged `Category=AuthoringIntegration`. The tagged SDK snapshot and real child-process cases still run on relevant PRs and every full run. `test:host --profile windows-smoke` selects the essential Windows authoring cases; `test:authoring-ui --profile windows-smoke` selects window, lifecycle and process-close smoke. Defaults remain full, and `all` always selects full. The standalone `test:authoring-compat` command remains available; CI avoids repeating compatibility and progress tests already selected by its suites.

`test:authoring-ui` is a required full Linux task and runs full on Windows in full validation. Its dedicated assembly owns a serial Avalonia Headless lifecycle with a Fluent/Inter test application, constructs `MainWindow(viewModel)` directly, and never starts the production authoring `App`. Each fixture copies the sample workspace and supplies its own preferences file, then closes windows, drains the dispatcher, and deletes temporary files. Keep CLI-before-Avalonia coverage in the existing CLI tests. Jobs isolate process-global OpenTAP state; the existing serial test collections remain intact.

Formatting checks each project in the evaluated `dirs.proj` graph and the auxiliary projects individually. Formatting, vulnerability audit, coverage floors and Node.js policy/catalog tests run once on Linux. Each suite logs command durations and uploads TRX, coverage and OpenTAP SessionLogs even after failure. Full/manual runs also provide verified publish artifacts. The required aggregates reject failed, cancelled or missing children; publishing can skip only when the policy selected fast.

NuGet caches are shared by OS and project graph. On integration pushes and nightly runs, one successful job per graph saves a missing cache. Linux quality and Windows core populate the full builds, and the Windows Authoring build group populates all four Authoring groups. PRs, manual runs, release qualification and UI captures only restore caches. Release jobs reuse the publish cache. The usual locked NuGet restore still runs on a miss.

PR builds keep verified CI binaries and the intermediate `release-*` archives for two days. If those archives expire, rerun the full release workflow for that PR so both platforms produce fresh inputs for assembly. Test diagnostics, native evidence, UI screenshots, assembled `hardwaretest-release` downloads and all non-PR artifacts retain their 14-day window.

Where coverage lives:

- Build/version (`BuildInfo`, `AppVersion`, Settings **Copy diagnostics**, `--version`) — Core + ViewModels
- Schema gates and goldens under `tests/fixtures/schema/` — Core
- Crash dossiers (writer, ring sink, redaction, dangling-run reconciliation) — Core `Crash/`
- Session contracts (`HardwareTest.Session.Contracts`) — host + ViewModel suites against real and fake `IOpenTapSession`
- Export, retention, free-space — Core `Storage/`
- Clock skew — Core `Time/` (`IClock` / `FakeClock`; production idle/retention must not use `DateTimeOffset.UtcNow`)

First plan in Authoring: [getting-started.md](getting-started.md). Productizing plans, plugins, and reports: [adapting.md](adapting.md). Authoring test split (Core vs Avalonia vs TUI compat): [authoring-app.md](authoring-app.md).

## When to add which test

### Session contract (both implementations)

Put an assertion in `OpenTapSessionContractTests` only when it must hold for **both** the real session and `FakeOpenTapSession` (load/run/abort/pause/parameters/catalog). Implementation-specific edges (fake-only `BeginInteraction` / `LoadTreeFromNodes`, real instrument timing) stay in the host or ViewModel suite. Changing `IOpenTapSession` or a focused surface requires updating the matching `*.approved.txt` snapshot(s) in the same commit.

### Architecture (layering smoke)

Put a rule here only when it is a short, stable layering claim already written in README / adapting.md (e.g. "Core must not reference Avalonia"). Failure messages must name the rule and the doc. Behavioral coverage stays in the suites below.

- Physical execution uses the Host SCPI bridge over Core `IVisaBroker`; Basic and Mixins must not access vendor VISA APIs directly — `ArchitectureRulesTests.Plugin_source_must_not_use_Ivi_Visa` scans `Plugins.Basic` / `Plugins.Mixins`.
- Pause/interaction must not be process-global statics — `ArchitectureRulesTests.StepRuntime_must_not_expose_static_pause_or_interaction`.
- Idle/retention/run-complete must not call `DateTime.UtcNow` / `DateTimeOffset.UtcNow`; Safety Stop / worker kill must not wait on NTP.

### UI / board (ViewModels)

1. Build or load a tree via `FakeOpenTapSession` (`LoadSampleProgramAsync`, `LoadBoardDemoProgramAsync`, Fake-only `LoadPlanShapeAsync` / `LoadTreeFromNodes`).
2. Drive `RunTestViewModel` / `InspectViewModel` and assert StepRows, rollup chips, filters, or Inspect parity.
3. For a captured edge case offline: `ReplayRecording(dir, "cassette-name")` then refresh hierarchy/Inspect. Authoring formula/TF preview is a separate offline path: copy operator `run.json` into `recordings/{planId}/` (see [getting-started.md](getting-started.md#5-check-formulas-and-transfer-functions-against-recordings)).

`RunTestViewModel` is a coordinator that owns one child ViewModel per panel (`StepDetail`, `Interaction`, `SessionPanel`, `ProgramSelection`, `StationOverrides`, `Live`, `StepTree`, `Run`). Children are constructed by the parent — not registered in DI — and receive services plus small `Func`/`Action` callbacks instead of a back-reference to the parent. The run pipeline takes the coordinator through `IRunBoardHost` so a stub can replace it. The UI flush pump (`IngestProgress`, `UiScheduler`, `RunOnUiAsync`) stays on the coordinator. Feature files are capped at 600 lines; split into another child or a partial rather than raising the cap.

Pick the narrowest suite:

- **One panel's own behavior** → construct the child directly with fakes/no-op callbacks (`RunBoardChildViewModelTests`). No dispatcher and no parent needed.
- **Cross-panel coordination** → build the whole `RunTestViewModel`, set `UiScheduler = action => action()`, and assert through child paths such as `vm.StepTree.SelectedStep`.
- **AXAML bindings** use the same child paths (`{Binding StepDetail.DetailLines}`).
- **Operator chrome / a11y** — type floor, compact Pause/Stop captions, live regions, and Settings headings live in `Phase21OperatorChromeTests`. Do not announce plot-sample floods; Engineer/debug tables may stay tighter than the Run operational floor.
- **Operator prompt / session (900×600)** — Continue stays docked outside `PromptBodyScroller`; session Enter confirms DUT; typed fields bind `TwoWay` + `PropertyChanged`. Contracts: `OperatorPromptChromeTests`; bind/focus: E2E `RunFlowE2ETests`.
- **Operator vs engineer nav** — default left nav is Home / Run / Results / Settings. Inspect and Instruments appear after saving Engineer / debug mode (presentation, not auth). Report Preview is contextual from Results. Compact Run board is `IsCompactLayout` below `ShellLayoutBreakpoints.CompactBoardWidth`.
- **Guided commissioning** — Run blocks unbound / demo-only slots via `StationReadinessEvaluator` and deep-links to Instruments. *IDN? writes `station-idn.json` (not AppSettings).
- **QA failure triage** — `RunTriageSummary.FromRecord` uses `StepAttempts` chronology (legacy `Steps` fallback). Opening a failed run sets `ResultFilter` to Failed and defaults the detail pane to failed steps.
- **Compare with previous** — Opening a run compares channel means to the latest earlier same DUT + plan. Missing metrics are listed as unavailable. Do not block Run on comparison failures.
- **Station health gate** — DUT sidecar `requireStationHealth` + `warn`|`block` evaluates `{DataDirectory}/station-health/{profileId}.json` with `IClock` (`StationHealthGateTests`). Missing/failed/old is stale. `HARDWARETEST_STATION_HEALTH_GATE=off` disables a sidecar block. Health programs are never gated. Do not skip the health step via `Enabled`.

### Plan behavior (OpenTAP host)

1. Prefer a C# factory in `PlanShapeFixtures` / `SampleProgramFactory` / `BoardDemoProgramFactory` / `SweepDemoProgramFactory` (optionally `SaveBeside` under `plans/opentap/fixtures/`).
2. Load with concrete `OpenTapSession.LoadPlanShapeAsync(...)` (not on `IOpenTapSession`) or the sample / board-demo / sweep-demo loaders. The in-process `OpenTapSession` is the **test-only host** for the serial `OpenTapSerial` suite. The Operator runs plans in a separate Worker.
3. Assert `StepTree` shape, unique paths, Run Selected enable-mask behavior, or SafeShutdown presence.
4. Keep in-process host tests that call `TestPlan.Execute` in the `OpenTapSerial` collection (`DisableParallelization`). Serial is required because TapThread / PluginManager are still process-global.
5. **Abort isolation.** An ordinary in-process `Abort` signals the run token and releases pause and interaction gates. The Worker also registers engine cancellation on the token. If a physical intervention is declined or its handoff fails, both hosts explicitly abort the isolated plan thread before OpenTAP can dispatch another step. This applies even with break-on-error disabled or cancellation callbacks still running. Keep the UI outside the engine context. Drain run tasks in `finally` after aborting a test.
6. **Worker kill:** `OpenTapWorkerKillTests` loads `HangForeverStep` through `OpenTapWorkerClient` (not `IOpenTapSession`). Abort then kill-timeout must run `ISafetyController.SafeIdle` and leave the client able to start a second run. ViewModels stay on `FakeOpenTapSession`.
7. **Run context isolation:** `OpenTapRunContextTests` may run in parallel. Two `OpenTapRunContext` / `IStepRuntime` instances must not share pause or interaction. Pause/Resume mutate the live control gate; `BeginRun` must not re-apply a snapshot.

Named templates live in `PlanDiagnosticsTests` (`PlanDiagnostics_*`).

### Record and adapt (progress/summary cassette)

Not a full SCPI VCR. Capture what the board already consumes:

1. Wrap `IProgress<OpenTapProgress>` with `OpenTapRunRecorder`, run via `OpenTapSession`, then `WriteBeside(dir, baseName, summary)`.
2. Commit `*.progress.json` + `*.summary.json` under `tests/fixtures/opentap/recordings/`.
3. Assert offline with `OpenTapRunRecorder.LoadBeside` (host) or `FakeOpenTapSession.ReplayRecording` (ViewModels).

To regenerate the checked-in `sample-pass` cassette, build host tests with `/p:DefineConstants=RECORD_OPENTAP_RUN` and run `Record_sample_pass_cassette` (see `#if RECORD_OPENTAP_RUN` in `OpenTapRunRecorderTests`).

## Plan contract

Host `PlanContractValidator` encodes the authoring checks for Authoring / TUI / Editor authors (`HardwareTest.Authoring --validate`, `HardwareTest --validate-plan`, `HardwareTest.PlanValidate`). The check table lives in [adapting.md](adapting.md#plan-contract). Warnings do not block operator Run.

Coverage lives in `PlanContractValidatorTests` (OpenTapSerial), including a strict gate over committed top-level `Programs/*.TapPlan` (fixtures excluded). `ConfigurationArgs` parse covers `--validate-plan` (including the bare flag). Named shape templates remain in `PlanDiagnosticsTests`. `HardwareTest.Authoring.Tests` covers workspace load, compile, pack, `--validate`, formula parse/eval, recordings, and transfer-function IIR goldens under `tests/fixtures/authoring/`; `test:authoring-compat` filters `TuiCompat`. `--eval-formulas` walks `{workspace}/recordings/**/run.json`.

## Local commands

```bash
# Same tasks CI runs (RID defaults to the host):
pnpm --dir tools/ci run all --rid win-x64

# Or individual suites (OpenTAP host + E2E share process-global TapThread state):
pnpm exec node tools/ci/main.ts test:arch --rid win-x64
pnpm exec node tools/ci/main.ts test:host --rid win-x64
pnpm exec node tools/ci/main.ts test:authoring-compat --rid win-x64
pnpm exec node tools/ci/main.ts test:authoring-ui --rid win-x64
pnpm exec node tools/ci/main.ts test:vm --rid win-x64
pnpm exec node tools/ci/main.ts test:e2e --rid win-x64
pnpm exec node tools/ci/main.ts coverage --rid win-x64
pnpm exec node tools/ci/main.ts audit

# Raw dotnet still works:
dotnet test dirs.proj -r win-x64 -m:1
```

Instrument Components catalog, editor, lifecycle serialization, cold-import and wrapped recovery tests run against the bundled published 0.4.0-alpha.4 archive by default, without an upstream build. `HARDWARETEST_LIBRARY_TEST_PACKAGE_ROOT` and `HARDWARETEST_LIBRARY_TEST_ARCHIVE` remain optional fixture overrides for compatibility investigations.

### Station health evidence and expired results

A full `stationHealth` program may publish a named `Evaluated` row with finite Value and Verdict `Pass` or `Fail`. Ordinary channels, raw captures and skipped rows cannot qualify the bench. The legacy `Scalar` publication requires the original name `cal.dc.offset`. Age alone cannot qualify the station. Use the optional `cal.age.hours` upper limit to set the profile's maximum age. A DUT sidecar can set its own maximum age.

For every recalled row publish `ResultSource = cached`, `TimestampUtc` and `ExpiresAtUtc` as round-trip ISO 8601 timestamps with offsets (the .NET `O` format). Use the original measurement time, never the lookup time. The producer remains responsible for authenticating the source. HardwareTest checks the original interval, rejects future measurements and never extends expiry on replay. A mixed check uses the oldest measurement and the earliest applicable deadline. Marked but unverifiable cache inputs cannot qualify a station. Current-run measurements may omit ResultSource.

On an expired passing check, choose Run to review the evidence. Cancel to repeat the check, or record the operator and reason and choose **Use for this run**. Both warn and block policies require this explicit action to use expired evidence. It applies once. The run stores the original profile, source run, measurement, expiry and approval. Generated reports include a variance review page even with a custom template. Product templates should check `sys.inputs.stationHealthVariance == "pending"` before making any acceptance claim. When approval is pending the report input `result` changes a pass to `Variance pending`. Use `measurementResult` for the underlying verdict. Measurement success alone does not resolve the exception. Engineering disposition is external. An expired exception cannot qualify a new bench reference. Missing or failed checks retain the site's normal enforcement and never offer this approval.

The file store keeps a small `.qualification` file beside each profile. A check reserves and invalidates the prior qualification before dispatch and commits the digest of the completed record after the run is saved. Interrupted checks or a mismatched backup require another check. Existing records without a digest remain readable for history. **Repeat the health check once after upgrading** before using a blocking gate. The digest detects inconsistent files, not malicious replacement of both files. Ordinary mock runs and the built-in demo use a separate training store. Scripted simulation, selected runs and reference acquisition cannot refresh physical qualification.

The run records the admission time separately from the measurement and report times. Regenerating a report after an originally valid check expires does not require a retroactive approval. Saved runs with health evidence include a separate digest of that evidence. If a required check, approval or suite member is incomplete, restore an intact copy before generating a report or qualifying a reference. The digest detects inconsistent records. Plugins and sites remain responsible for authenticating the source.
