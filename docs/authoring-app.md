# Engineer authoring application

Current split-library setup and migration: [Instrument alpha workflows](instrument-alpha-workflows.md).

Status: **shipped**. The operator shell still does not edit plans. Primary path: [getting-started.md](getting-started.md). OpenTAP TUI / Editor is an optional escape hatch. This document is the architecture and stack record for `HardwareTest.Authoring` (not an `IShellApplication` on the appliance).

This document records the architecture and stacked implementation for that **separate workstation app**. Walkthrough and commands live in [getting-started.md](getting-started.md).

An empty workspace offers **Create test plan** directly on Overview and Sequence. Once a plan exists, Sequence exposes **Plan title** and **Device family**, plus **Add your first step** and **Configure instruments** for an empty sequence. The first-step palette starts with an operator prompt that needs no hardware and uses **End of matching phase** so the cleanup placeholder cannot block insertion. This insertion option also appends subsequent setup or measurement recipes to their own phase. Imported plans with a blank display name show their stable plan ID in the picker until a title is supplied; edits use normal draft, undo/redo and Save All behavior.

## Goal

An engineer can open a test-set planning directory, author **only the metrics they want to measure and the algorithms that run over those measurements**, and see how those metrics will appear on the operator Run / Results board (Presentation mixins, gauges, charts, prompts). The app bootstraps an isolated OpenTAP tree with HardwareTest Basic, Mixins, **InstrumentComponents.OpenTap**, and any other declared packs so TUI/Editor and our UI share the same step catalog. `HardwareTest.PlanValidate --strict` plus a TUI compatibility check gate a **pack/ship** step that compiles that directory into TapPackages (and optional plugin / shell-app artifacts) a product test-set repo can install on the bench. The operator `HardwareTest` exe stays a locked runner.

## Why a separate app

Today the path without Authoring is: install OpenTAP + TUI, manually build/install our TapPackages, author a three-level TapPlan, attach Presentation by hand, copy a sidecar, validate, `tap package create`. That leaks OpenTAP plumbing (groups, mixins, package.xml, Dialog vs Operator Prompt) onto every new engineer. The shipped walkthrough is [getting-started.md](getting-started.md).

Constraints this repo already encodes:

- The operator shell does not edit plans or add mixins ([adapting.md](adapting.md#author-a-locked-program)).
- Operator shell apps are bake-time `IShellApplication` class libraries, not launch-time plugin scans ([adapting.md](adapting.md#operator-shell-applications)).
- Product plans use **InstrumentComponents.OpenTap** typed instruments/steps; in-repo sample/board-demo stay Basic so CI does not need that pack.
- The VISA adapter is bench-only; Editor/TUI authoring packs are Basic + Mixins (+ library pack).

A guest page on the operator shell would put a plan editor on the appliance and fight those rules. A second Avalonia exe on the engineer workstation can still **reuse** the same presentation mapping and widgets so the preview matches the bench.

Vue is the usual preference for greenfield UI; this app is Avalonia so operator `MetricGaugeView` / plot / timing-strip chrome can be shared instead of reimplemented.

## Two-repo shape

```
dotnet-avalonia-hardwaretest-template/     # this repo
  src/HardwareTest/                        # operator appliance (locked plans)
  src/HardwareTest.Authoring.Core/         # Avalonia-free workspace, compile, pack, TUI compat
  src/HardwareTest.Authoring/              # engineer Avalonia exe + headless CLI flags
  src/HardwareTest.OpenTap.Plugins.*/      # Editor/bench packs
  plans/opentap/                           # in-repo demos only

{product}-testset-{station}/               # separate repo per test set (not in this template)
  authoring.json                           # workspace manifest
  plans/*.TapPlan + *.program.json
  package.xml                              # generated or checked in
  plugins/                                 # optional test-set OpenTAP plugins
  shell-apps/                              # optional IShellApplication projects for that station
```

The authoring app **loads any workspace directory**. This template’s `plans/opentap/` is the built-in example workspace. Product TapPlans and station-specific UI plugins live beside each other in the test-set repo; this app does not clone or host those repos.

Ship output is artifacts for a bake pipeline, not a live load into the operator process:

| Artifact | Goes to |
| --- | --- |
| Program `.TapPackage` (TapPlans + sidecars + `package.xml`) | Bench `tap package install` / `Programs/` |
| Plugin `.TapPackage`s (Basic, Mixins, InstrumentComponents, extra plugins) | Bench OpenTAP tree |
| Optional shell-app binaries | Product `AddShellApplications` bake — still compile-time, never `plugins/` |

## User loop

1. **Open workspace** — `authoring.json` + `plans/`.
2. **Bootstrap** — isolated OpenTAP home; install OpenTAP, TUI, HardwareTest Basic, Mixins, InstrumentComponents.OpenTap (when configured), Expressions when the manifest says so.
3. **Author metrics / algorithms** — not raw OpenTAP step trees. Chrome (Setup / measure / Cleanup groups, Safe Shutdown, unique leaf names, Presentation mixin, sidecar) is generated.
4. **Preview operator UI** — same DisplayRole → gauge / chart / timing mapping as Run / Results.
5. **Validate** — existing `PlanContractValidator` (`--strict` before pack).
6. **TUI compat** — round-trip TapPlan XML through a TUI-equipped PluginManager; catalog-diff step types.
7. **Pack** — write/update `package.xml`, `tap package create`, copy declared plugin packs, write `dist/ship-manifest.json`.

Escape hatch: **Open in TUI** launches `tap tui` against the same isolated home so an engineer can drop to the stock editor without a second package set.

## Non-goals (this stack)

- Editing plans inside the operator `HardwareTest` process or on the sealed appliance.
- Loading shell apps from OpenTAP `plugins/` at operator launch.
- Reimplementing OpenTAP Editor (sweep UI, ComponentSettings bench profiles, feed browser).
- Driving the TUI process as a terminal UI (we compare engines + catalogs).
- Putting InstrumentComponents.OpenTap into this template’s live `plans/opentap/package.xml` (CI demos stay Basic).
- Shipping the VISA broker adapter in the authoring OpenTAP home (Editor pack set only).

## Architecture

```
HardwareTest.Authoring (Avalonia WinExe)
  → HardwareTest.Authoring.Core     (Avalonia-free)
       → HardwareTest.OpenTap.Host  (PlanContractValidator, ProgramSidecar, mixin attach)
       → HardwareTest.OpenTap.Plugins.Basic / Mixins
       → HardwareTest.FormulaEngine (formula language and statistics, shared with Basic)
       → OpenTAP TestPlan.Load / Save / PluginManager
  → shared presentation widgets (extracted from operator Features/Widgets)

HardwareTest (operator)  ──x──  does not reference Authoring*
```

Headless flags on the same exe (`--pack`, `--bootstrap`, `--compat`) exit before Avalonia, matching `HardwareTest --validate-plan`. Keep `HardwareTest.PlanValidate` as the pack-gate CLI for appliance CI; Authoring CLI is for workspace bootstrap/pack/compat.

### Document sessions and editing

`AuthoringDocumentSession` owns a program's isolated snapshots, revision, saved plan/sidecar baselines, stable selected node and `AuthoringHistory`. `AuthoringEditService` commits explicit edits; no-op and failed edits preserve Redo. Snapshots deep-copy mutable sidecars and nested collections. Setup and measure nodes carry stable IDs, imported from OpenTAP step IDs and retained by record updates and supported-step compilation.

The workspace view model coordinates these services with the existing editors and save commands. Dirty state compares current content with the last successful save, independently for plan and sidecar. Full Save advances both baselines, sidecar-only Save advances one, and failures advance neither. New programs remain unsaved until their first full Save.

Workspace catalog transactions capture the manifest and affected program content together. Undo/Redo checks the current content before restoring a transaction, protecting newer edits. Program file deletion clears related history. Selection changes and presentation refreshes do not count as edits; opening another workspace creates fresh sessions.

`AuthoringDependencyIndex` projects nested channel/instrument references with stable node targets and preserves uncertainty for raw content and unresolved legacy bindings. `AuthoringIssueService` supplies editing findings separately from saved-plan contract findings. This package does not change legacy algorithm execution, the compiled-save format, or the build pipeline; durable authoring JSON and recovery remain package 06.

### Program session fields

Open **Instruments → Session fields** for a regular or imported procedure. Use **Add field** or select a field and choose **Edit field**. For example, add an optional string named `fixtureId` with the pattern `FX-[0-9]{3}` and check `FX-007`. Choose **Apply field** before **Save all** or exporting. Existing field IDs stay fixed. Remove dependent spectrum bindings before removing a field. Configure the built-in DUT and operator requirements separately in **Operator & reports**.

Basic declarations keep the original sidecar array format. Integer fields, limits, units, hints, choices and patterns require version 2 support in the matched bench software. See [session examples, migration and receipt compatibility](session-fields-and-reports.md#choose-constraints-and-migrate-existing-programs).

### Isolated OpenTAP home

Not the operator publish tree and not a machine-global `tap` install the engineer already uses for other products.

Default: `{workspace}/.authoring/opentap/` (gitignored in product repos) or `--opentap-home`. Prepare copies bundled authoring prerequisites and installs the release-pinned Instrument Components and standalone VISA archives when declared, entirely offline. Compatible installed libraries are reused. External `--tui-package`, `--instrument-components-package`, downloaded and manually imported archives must match an independently approved `packagePins` entry in protected HardwareTest machine policy. The importer authenticates one bounded archive snapshot before parsing and publishes only that snapshot; invalid overrides fail without replacing the selected home. Production export and deployment packing additionally require an `authoringPins` entry for the exact canonical home inventory. Deployment bootstrap and pack independently bind that inventory to the approved release, runtime identifier, build host, Authoring tool and runtime, and recheck it before publication. Unpacked or unsigned inputs require both `authoring-development` machine mode and explicit API opt-in under the policy's disposable `homeRoot`; development policy cannot issue production home approvals. Such homes cannot be exported, promoted, packed or used for deployed/physical operation, even if their label is removed.

## Workspace contract

`authoring.json` requires the current schemaVersion 2; older manifests are rejected without changes and future manifests load read-only. It uses `additionalProperties: false`. Persist with `AuthoringJsonContext` in Authoring.Core — do not register these types on Core’s `AppJsonContext` (architecture tests only walk Core roots).

Product-workspace example (this template’s golden `authoring.json` **omits** InstrumentComponents.OpenTap so sample/board-demo stay Basic):

```json
{
  "$schema": "./authoring.schema.json",
  "schemaVersion": 2,
  "displayName": "Power Board Test Set",
  "plansDirectory": "plans",
  "package": {
    "name": "PowerBoard Programs",
    "version": "0.1.0",
    "os": "Windows,Linux,MacOS"
  },
  "dependencies": [
    { "package": "OpenTAP", "version": "^9.32.2" },
    { "package": "HardwareTest Basic", "version": "^0.3.0" },
    { "package": "HardwareTest Mixins", "version": "^0.1.0" },
    { "package": "InstrumentComponents.OpenTap", "version": "0.4.0-alpha.4" }
  ],
  "optionalDependencies": [
    { "package": "Expressions", "version": "^1.5.0", "when": "planUsesExpressions" }
  ],
  "instrumentComponentsPackage": null,
  "pluginProjects": [],
  "shellAppProjects": [],
  "includeTui": true
}
```

`instrumentComponentsPackage` optionally overrides the bundled release with a trusted package path. Preparation prefers BootstrapOptions, then this manifest path, then `HARDWARETEST_INSTRUMENT_COMPONENTS_PACKAGE`; otherwise it installs the bundled 0.4.0-alpha.4 release offline or reuses a compatible selected home. Invalid explicit paths fail without fallback. This template workspace omits that dependency so sample/board-demo still validate without the library pack.

Directory rules (same as today, plus the manifest):

- `{plansDirectory}/{planId}.TapPlan` + `{planId}.program.json`
- `plansDirectory` is a workspace-relative path. Absolute paths, parent traversal and links resolving outside the opened workspace are rejected at load, capture and pack boundaries; ordinary nested paths such as `plans/product-a` remain supported.
- Packing pins the workspace and plans directories, opens regular input files relative to those handles, and packages only the resulting private staged snapshot. Replacing a directory, plan, sidecar or declared asset during capture or before publication causes refusal rather than redirecting the package to another tree.
- Sidecar remains session/DUT/Typst only ([program.schema.json](../plans/opentap/program.schema.json)); instrument requirements stay TapPackage Dependencies.
- `package.xml` may be generated on pack; if checked in, pack must not drift from the manifest.
- Enumerate `*.TapPlan` with `SearchOption.TopDirectoryOnly` (same as `PlanContractValidator.ExpandTarget`). `plans/opentap/fixtures/` stays out of the workspace and out of the program pack.

## Metric-first IR

Engineers do not start from Test Group / mixin menus. They edit a draft that **compiles** to a TapPlan (and **decompiles** TUI-authored plans so round-trips stay honest).

Area 1 freezes the **file** workspace. Area 3 adds drafts beside it — do not replace `TapPlanPaths` with `Programs`.

```csharp
// Area 1 — files on disk
public sealed record AuthoringWorkspace(
    string Root,
    AuthoringManifest Manifest,
    IReadOnlyList<string> TapPlanPaths);

// Area 3 — compiled/decompiled programs for those paths
public sealed record DraftWorkspace(
    AuthoringWorkspace Files,
    IReadOnlyList<ProgramDraft> Programs);

public sealed record ProgramDraft(
    string PlanId,
    ProgramSidecar Sidecar,
    IReadOnlyList<InstrumentRef> Instruments,
    IReadOnlyList<SetupAction> Setup,
    IReadOnlyList<MeasureNode> Measure,
    CleanupPolicy Cleanup);

public abstract record MeasureNode;
public sealed record MetricNode(MetricDraft Metric) : MeasureNode;
public sealed record RepeatNode(int Count, IReadOnlyList<MeasureNode> Children) : MeasureNode;
public sealed record WaitNode(TimedWaitDraft Wait) : MeasureNode;   // timed wait between steps
public sealed record RawStepNode(string TypeName, string XmlFragment) : MeasureNode;

public sealed record InstrumentRef(
    string SlotName,
    string TypeId,          // "InstrumentComponents.OpenTap.DmmInstrument" or Basic MockDmm
    string VisaAddress);    // writable; Instruments page rebinds on the bench

public abstract record SetupAction;
public sealed record IdentitySetup(string InstrumentSlot) : SetupAction;
public sealed record OperatorPromptSetup(string Name, string Message) : SetupAction;
public sealed record OperatorInputSetup(
    string Name, string Title, string Message,
    string? StringFieldId, string? NumberFieldId) : SetupAction;
public sealed record TimedWaitSetup(TimedWaitDraft Wait) : SetupAction;

public sealed record TimedWaitDraft(
    string Name, string Message, double DurationSeconds,
    WaitSkipPolicy Skip, WaitPausePolicy Pause);

public sealed record MetricDraft(
    string Name,
    string ChannelKey,
    string DisplayRole,     // scalar | passband | timeseries | timing
    string YUnit,
    LimitSpec? Limits,
    HistorySpec? History,
    MetricSource Source);

public abstract record MetricSource;
public sealed record MeasureSource(
    string InstrumentSlot,
    string FunctionId,      // catalog id, e.g. "IC.Dmm.MeasureVoltageDc" / "Basic.AcquireVoltage"
    IReadOnlyDictionary<string, string> Settings) : MetricSource;

public sealed record AlgorithmSource(
    string AlgorithmId,     // MeanGte, PublishBandScalar, SeriesInBand, Expressions, …
    IReadOnlyList<string> InputChannelKeys,
    IReadOnlyDictionary<string, string> Settings) : MetricSource;

public sealed record LimitSpec(double? Low, double? High, double? Threshold);
public sealed record HistorySpec(bool Enabled, double? WatchPercent, double? AlertPercent);
public sealed record CleanupPolicy(bool IncludeSafeShutdown, string InstrumentSlot);
```

Compile rules (must match [getting-started.md](getting-started.md) / plan contract):

- Emit three-level groups: `Setup` / named measure suite / `Cleanup`.
- One instrument resource per box; extra capabilities are nested views, not a second slot.
- Function leaves get Presentation with unique `ChannelKey`. `Save` writes `LimitSpec` onto the step (`LimitLow` / `LimitHigh` / `Threshold`) and `HistorySpec` onto the mixin (`HistoryEnabled` / `HistoryWatchPercent` / `HistoryAlertPercent`). Extend attach beyond today’s `AttachPresentation(channelKey, displayRole, yUnit)` — that helper does not set limits or history, and skipping them inverts `MISSING_LIMITS`.
- Identity / Prompt / Input / Safe Shutdown / Repeat / Test Group stay Presentation-exempt.
- Never emit `DialogStep`. Product identity is library Identity Query when InstrumentComponents is present; Basic Identity Check + `HardwareDut` only for in-repo demos.
- `timeseries` is opt-in for shape; pass criteria live on `scalar` / `passband` with limits.
- Algorithms that need a prior series reference `InputChannelKeys` (sibling measure steps), not hidden global state.

Decompile: walk `OpenTapStepTree`, read Presentation via `OpenTapPresentation.TryReadMixin`, map known Basic / InstrumentComponents type names through `OpenTapStepKinds`. Unknown or unmodeled steps become `RawStepNode` (preserve type name + inner XML) so TUI-only plugins and Repeat children are not stripped. `RepeatLoopStep` decompiles to `RepeatNode`. A typed node has one name, so a step whose Presentation name differs from its `Channel` takes the Presentation name for both. When a Formula Check, Channel Average or Apply Transfer Function uses either name, the step stays a `RawStepNode` with both, so the plan keeps reading the same channel.

## TUI compatibility

TUI is an OpenTAP package over the same `TestPlan` XML. We do **not** scrape the terminal UI.

```csharp
public sealed record TuiCompatReport(
    IReadOnlyList<CatalogDelta> Catalog,
    IReadOnlyList<RoundTripFinding> RoundTrips);

public sealed record CatalogDelta(
    string TypeName,
    string DisplayName,
    CatalogSide MissingOn);   // AuthoringHome | TuiHome

public sealed record RoundTripFinding(
    string PlanPath,
    string Code,              // TYPE_UNKNOWN, MIXIN_DROPPED, XML_DRIFT, CONTRACT_FAIL
    string Message);

public interface ITuiCompatChecker
{
    TuiCompatReport Compare(AuthoringWorkspace workspace, OpenTapHome authoringHome, OpenTapHome tuiHome);
}

public static class TuiCompatReportExtensions
{
    // Pack/CI fail closed when any of these is true.
    public static bool BlocksPack(this TuiCompatReport report);
}
```

Checks:

1. **Catalog** — `PluginManager` step, instrument, and mixin builder types in the authoring home vs a home that also has the TUI package. Authoring must not offer types TUI cannot load (`CatalogSide.TuiHome` is a pack failure). Types present only in the TUI home are ignored when they live under `OpenTap.TUI*` (the TUI app assembly). Other `TuiHome`-only HardwareTest / InstrumentComponents / BasicSteps types are a catalog warning, not a pack failure.
2. **Round-trip** — Authoring `Save` → `TestPlan.Load` in the TUI home → `Save` → load again in Authoring → structural diff (step types, mixin member names, ChannelKeys, sidecar). Ignore volatile XML noise (formatting) via a normalized tree, not raw string compare. Mixin member names must stay XML-safe (no encoded colons — see existing Mixins fix).
3. **Contract** — `PlanContractValidator.Validate` in both homes with `--strict` semantics for pack.
4. **Optional Open in TUI** — spawn `tap tui` with the isolated `OpenTapHome` as cwd and `tap` on `PATH` pointing at that home (manual; not CI). This repo has no `OPENTAP_PATH` setting.

CI: `npm` task `test:authoring-compat`. Offline when TUI `.TapPackage` is cached; otherwise advisory like Linux E2E. Template plans (Basic only) run in required CI; InstrumentComponents round-trip is required only when that pack path is provided.

## Pack / ship

```text
HardwareTest.Authoring --pack <workspace> --out dist/
  1. Load authoring.json
  2. Bootstrap isolated home if packs missing
  3. PlanContractValidator.Validate(plans, strict: true, trust plugin dirs)
  4. TuiCompatChecker.Compare — fail pack when BlocksPack:
     round-trip TYPE_UNKNOWN / MIXIN_DROPPED / CONTRACT_FAIL, or catalog MissingOn TuiHome
     (authoring type TUI cannot load). XML_DRIFT is a warning.
  5. Render package.xml from manifest + discovered TapPlan/sidecar files
  6. tap package create (cwd = plans dir; File Path relative)
  7. Build/copy pluginProjects TapPackages
  8. dotnet publish shellAppProjects into dist/shell-apps/{id}/ (document bake hook; do not scan at operator launch)
  9. Write dist/ship-manifest.json (package files, versions, OpenTAP ^ pin)
```

`ship-manifest.json` is the handoff a test-set repo CI and the appliance bake both read. It does not install onto a live bench by itself.

## Operator preview

Reuse, do not fork, DisplayRole strings (`timeseries` → Focus chart, `scalar`/`passband` → gauges, `timing` → timing strip). Area 5 moves only `TryMapRole` + role constants (align with Mixins `PresentationDisplayRoles`). Do **not** move `PresentationTileViewModel`, `BuildFromStoredSamples`, or `IsRunGaugeSample` — those take Host `MeasurementSampleEvent` / ReactiveUI VMs. Area 7 preview synthesizes canned `StoredSample`s and maps roles through `TryMapRole`. No `TestPlan.Execute` / `TapThread` in the UI process. Optional later: mock-run via `OpenTapWorkerClient`.

## Layering rules (architecture tests)

- `HardwareTest.Authoring.Core` is Avalonia-free (and may reference Host + OpenTAP).
- Operator `HardwareTest` must not reference `HardwareTest.Authoring*`.
- Authoring must not reference `HardwareTest.OpenTap.Worker` in v1 (no execute in the UI process).
- Authoring is not an `IShellApplication`; it has its own window.
- Authoring OpenTAP home does not install the VISA adapter pack.
- Feature files stay under 600 lines; InternalsVisibleTo for Authoring tests as with Host.

Promote `OpenTapMixinAttach` (and any compile helpers) from `internal` to a documented public authoring surface on Host, or move them into Authoring.Core to avoid leaking demo factories. Prefer a small public `IPlanCompiler` in Authoring.Core that calls today’s attach helpers.

---

## Stack graph

```
latest
  ← Area 1  workspace + Authoring.Core skeleton
       ← Area 2  isolated OpenTAP bootstrap
            ← Area 3  metric IR compile / decompile
                 ← Area 4  pack / ship (Core API)
                      ← Area 5  extract shared presentation map
                           ← Area 6  Authoring Avalonia shell
                                ← Area 7  metric-first UI + operator preview
                 ← Area 8  TUI compat checker + CI   (can start after Area 3; pack failure uses it in Area 4)
  docs in this file land first; getting-started rewrite is Area 9 on top of 7+8
```

Area 8 may proceed in parallel with Areas 5–7 once Area 3’s IR and Area 2’s isolated home exist (little shared UI). Area 4’s pack API accepts an optional `ITuiCompatChecker`; if Area 8 is not merged yet, pack validates contract only. Area 6 owns `src/HardwareTest.Authoring/` (exe + headless flags). Area 4 is Core-only (`WorkspacePacker`).

### Conflict map

| Surface | Areas | Overlap |
| --- | --- | --- |
| `authoring.json` / schema | 1, 4, 9 | Area 1 owns the schema; later areas only add optional keys |
| `AuthoringWorkspace` (files) | 1, 2, 4, 8 | Area 1 freezes it; others consume |
| `DraftWorkspace` / `ProgramDraft` / `MeasureNode` | 3, 7, 8 | Area 3 freezes IR; 7/8 consume |
| Isolated OpenTAP home (`OpenTapHome`) | 2, 4, 8 | Area 2 owns bootstrap; 4/8 consume the home path |
| `package.xml` generation | 4 | only |
| `src/HardwareTest.Authoring/` exe | 6 | only; Area 4 tests pack via Core API |
| `PresentationRoleMap.TryMapRole` | 5, 7 | Area 5 moves the map; 7 binds preview |
| Operator `HardwareTest.csproj` | 5 | usings only — no Authoring reference |
| `dirs.proj` | 1, 6 | Area 1 adds Core + tests; Area 6 adds the exe |
| `tools/ci` TASKS | 6, 8 | Area 6 may add `pack:template` (exe exists); Area 8 adds `test:authoring-compat`. Never both rewrite the catalog in the same PR. |
| `docs/getting-started.md` | 9 | only; earlier areas may add a one-line pointer |

---

### Area 1: Workspace contract + Authoring.Core skeleton

- Goal: Load/save a planning directory against a versioned `authoring.json`; fail closed on unknown schemaVersion; architecture gates exist so later UI cannot leak into Core.
- Depends on: nothing (base `latest`)
- Out of scope: OpenTAP install, compile, UI, pack, TUI
- Likely files / crates: `src/HardwareTest.Authoring.Core/`, `plans/opentap/authoring.json` + `authoring.schema.json`, `tests/HardwareTest.Authoring.Tests/`, `dirs.proj`, `ArchitectureRulesTests.cs`
- Public surface:

```csharp
public sealed class AuthoringManifest { /* schemaVersion, displayName, plansDirectory, package, dependencies, … */ }

public static class AuthoringWorkspaceLoader
{
    public static AuthoringWorkspace Load(string root);
    public static void SaveManifest(string root, AuthoringManifest manifest);
}

public sealed record AuthoringWorkspace(string Root, AuthoringManifest Manifest, IReadOnlyList<string> TapPlanPaths);
```

- Pseudo-code:
  - Discover `authoring.json` at `root` (or `--manifest`).
  - Source-gen JSON (`AuthoringJsonContext`), camelCase, `schemaVersion` required; `> current` → read-only + error on Save; missing file → error (do not invent a product pack).
  - Resolve `plansDirectory` relative to root; enumerate `*.TapPlan` with `SearchOption.TopDirectoryOnly` (fixtures stay out).
  - Golden: this repo’s `plans/opentap/` with a template `authoring.json` that lists OpenTAP + Basic + Mixins only.
- Tests: load template workspace; reject unknown properties / future schemaVersion write; architecture: Core has no Avalonia; operator exe has no Authoring reference (may be vacuous until Area 6 — still add the rule).
- Risks: `dirs.proj` glob already includes `src/**/*.csproj`, so a new project is built in CI immediately — keep Core compiling without tap CLI.
- Conflicts with: Area 4 (manifest fields for pack). Do not add pack fields beyond the schema above.

### Area 2: Isolated OpenTAP bootstrap

- Goal: Given a workspace, produce an OpenTAP home with the declared TapPackages installed (Basic, Mixins, optional InstrumentComponents, optional TUI) without touching the operator publish tree.
- Depends on: Area 1
- Out of scope: compiling metrics, UI, `tap package create` of the **program** pack
- Likely files: `Authoring.Core/OpenTapHomeBootstrapper.cs`, plugin csproj pack targets already used in [adapting.md](adapting.md#authoring-packs)
- Public surface:

```csharp
public sealed record OpenTapHome(string Root);

public interface IOpenTapHomeBootstrapper
{
    OpenTapHome Bootstrap(AuthoringWorkspace workspace, BootstrapOptions options);
}

public sealed class BootstrapOptions
{
    public string? HomeDirectory { get; init; }
    public string? InstrumentComponentsPackagePath { get; init; }
    public string? TuiPackagePath { get; init; }
    public bool Offline { get; init; }
}
```

- Pseudo-code:
  - Build Basic + Mixins with `CreateOpenTapPackage=true` (same commands as docs) into a cache dir, or consume already-built artifacts.
  - `tap package install <file>` into `HomeDirectory` (create if needed). Offline: require file paths; fail with a named error if InstrumentComponents is in `dependencies` but no path/env.
  - Record installed names/versions via existing `OpenTapPackageCatalog` scanning `package.xml`.
  - Do not register `IVisaBroker` / Visa plugin in this home. Authoring PluginManager search dirs must not include the bench Visa assembly even though Host currently project-references it — tests assert Visa types are absent from the authoring catalog, not only from `tap package` listings.
- Tests: temp home; after bootstrap, catalog contains HardwareTest Basic + Mixins; Visa adapter absent; missing IC dependency errors when declared; template workspace succeeds without IC.
- Risks: `tap` not on PATH in CI — wrap via OpenTAP’s bundled CLI next to `OpenTap.dll`, or skip network TUI install when `Offline`.
- Conflicts with: Area 8 (same home). Area 2 owns create/install.

### Area 3: Metric IR compile / decompile

- Goal: Round-trip `ProgramDraft` ↔ `.TapPlan` + sidecar using Host factories/mixin attach; compiled plans pass `PlanContractValidator` for the sample metric recipes.
- Depends on: Area 1 (sidecar/workspace paths). Can run without Area 2 if PluginManager search dirs include in-tree plugin outputs (today’s host tests).
- Out of scope: UI, pack, TUI catalog, InstrumentComponents-only functions in required CI
- Likely files: `Authoring.Core/PlanCompiler.cs`, `MetricDraft.cs`, promote `OpenTapMixinAttach`; tests using Basic `AcquireVoltage` / `MeanGte` / `PublishBandScalar`
- Public surface:

```csharp
public interface IPlanCompiler
{
    void Save(ProgramDraft draft, string tapPlanPath);   // writes TapPlan + sidecar
    ProgramDraft Load(string tapPlanPath);               // decompile + sidecar
    DraftWorkspace LoadAll(AuthoringWorkspace workspace);
}

public static class PresentationAttach
{
    // Limits go on the step; history goes on the mixin. Do not call the 3-arg demo helper alone.
    public static void Apply(ITestStep step, MetricDraft metric);
}
```

- Pseudo-code:
  - `Save`: search plugins (Authoring home or in-tree Basic+Mixins, **not** Visa); build groups; create instruments; emit setup; walk `Measure` (`MetricNode` / `RepeatNode` / `RawStepNode`); `PresentationAttach.Apply` (ChannelKey, DisplayRole, YUnit, HistorySpec on mixin; LimitSpec on LimitLow/LimitHigh/Threshold); `plan.Save`; write sidecar.
  - `Load`: `TestPlan.Load`; classify with `OpenTapStepKinds`; unknown → `RawStepNode`; Repeat → `RepeatNode`.
  - Recipe coverage: timeseries acquire + scalar mean **with limits**; passband with limits; operator prompt/input; safe shutdown; `requireSerial` identity; one Repeat wrapping a metric.
- Tests: compile sample-equivalent draft → validator OK (no `MISSING_LIMITS` on scalar/passband); decompile `plans/opentap/sample.TapPlan` → ChannelKeys `VDC` / `VDC.mean` plus Repeat/Raw if present; compile → decompile preserves ChannelKey/DisplayRole/**limits/history**; Dialog never emitted; duplicate ChannelKey fails before save; Visa step types absent.
- Risks: OpenTAP mixin XML vs flattened EmbedProperties — use the same attach path as `SampleProgramFactory`.
- Conflicts with: Area 7 (UI binds these records). Freeze names here.

### Area 4: Pack / ship (Core API)

- Goal: `WorkspacePacker.Pack` validates, writes `package.xml`, creates the program TapPackage, copies declared plugin packs, writes `dist/ship-manifest.json`. No exe in this area.
- Depends on: Areas 1–3 (validate compiled plans). Optional `ITuiCompatChecker` until Area 8.
- Out of scope: Avalonia, `src/HardwareTest.Authoring/`, appliance bake, publishing to a feed, Node.js TASKS catalog
- Likely files: `Authoring.Core/WorkspacePacker.cs`; tests call the API. Architecture: PlanValidate stays Avalonia-free and remains the operator pack-gate.
- Public surface:

```csharp
public sealed class PackOptions
{
    public OpenTapHome? Home { get; init; }
    public ITuiCompatChecker? Compat { get; init; }  // null until Area 8 — contract-only pack
    public bool Offline { get; init; }
}

public sealed record ShipManifest(string PackageName, string Version, IReadOnlyList<string> Files);

public static class WorkspacePacker
{
    public static ShipManifest Pack(AuthoringWorkspace workspace, string outputDirectory, PackOptions options);
}
```

- Pseudo-code:
  - Strict `PlanContractValidator` on `workspace.TapPlanPaths` (top-level only).
  - If `Compat` is set, fail when `report.BlocksPack()` (see TUI section).
  - Render `package.xml`. **Template pack** (manifest `package.name` == `HardwareTest Template Program`) Files stay the current set: `sample.TapPlan`, `sample.program.json`, `template.program.json`, `program.schema.json` — not every top-level TapPlan (`board-demo` stays a CI factory, not this pack). Product workspaces default to all `TapPlanPaths` + matching sidecars. Do not add a `package.files` schema key in Area 1.
  - Dependencies from manifest (still **no** live IC dep on the template pack).
  - Invoke `tap package create` with cwd = plans directory using Area 2 `OpenTapHome`.
  - Copy extra plugin TapPackages listed in manifest.
  - `shellAppProjects`: `dotnet publish -o dist/shell-apps/{id}` only; ship-manifest notes they are bake-time.
- Tests: pack template workspace → TapPackage exists; listed files match architecture test; deps OpenTAP + Basic + Mixins only; does not include `board-demo.TapPlan`; Core test has no Avalonia reference.
- Risks: `tap package create` requires packs already installed — use Area 2 home.
- Conflicts with: Area 6 (exe `--pack` calls this API). Do not add `HardwareTest.Authoring.csproj` here.

### Area 5: Extract shared presentation map

- Goal: Operator and Authoring share one Avalonia-free DisplayRole → tile-kind function. Operator Run/Results behavior unchanged.
- Depends on: **Recommended base: Area 4** so Core/build churn from Areas 1–4 is done. No Authoring UI.
- Out of scope: Authoring UI, new roles, moving ViewModels
- Likely files: move `TryMapRole` + role constants next to Mixins `PresentationDisplayRoles` (or Host); operator `PresentationRoleMap` becomes a thin wrapper for `IsRunGaugeSample` / `BuildFromStoredSamples` which stay in the operator assembly.
- Public surface: `TryMapRole(string? displayRole)` + `timeseries` / `scalar` / `passband` / `timing` constants. Namespace may change — update operator wrappers in this PR.
- Pseudo-code: move map; keep `PresentationTileViewModel` and sample-ingest helpers in operator Features; no behavior change.
- Tests: existing ViewModel presentation tests; architecture: plugins still have no Avalonia/ScottPlot.
- Risks: do not pull OpenTAP or ReactiveUI into Core.
- Conflicts with: Area 7. Finish the map move before preview UI.

### Area 6: Authoring Avalonia shell

- Goal: Create `src/HardwareTest.Authoring/` WinExe that opens a workspace, lists programs, shows a **read-only** decompile tree + **sidecar-only** editor, contract findings, Bootstrap, Validate, Pack. No metric editor yet.
- Depends on: Areas 1–4
- Out of scope: metric-first editor, operator preview widgets, execute, rewriting TapPlan XML
- Likely files: `src/HardwareTest.Authoring/` (App, MainWindow, WorkspaceViewModel, `Program.cs` headless parse), `HardwareTest.Authoring.csproj` Avalonia 12 same as operator; optional Node.js `pack:template` that runs the exe `--pack` (update CI TASKS in this PR if added)
- Public surface: `dotnet run --project src/HardwareTest.Authoring -r win-x64 -- <workspace>`; flags `--pack` / `--bootstrap` / `--validate` / `--compat` exit 0/1/2 like PlanValidate (usage 2) and **do not start Avalonia**.
- Pseudo-code:
  - Composition separate from operator `App/Composition.cs`.
  - Pages: Workspace | Program (read-only tree from `IPlanCompiler.Load` + sidecar form bound to `ProgramSidecar`) | Findings | Ship.
  - Save in this area writes `{id}.program.json` only. TapPlan Save waits for Area 7.
  - Single window; no WinForms dialogs; folder pick may use Avalonia storage provider (engineer workstation).
- Tests: ViewModel: load template workspace → sample program listed; sidecar save round-trips; validate surfaces `PlanContractFinding`s; `--pack` hits `WorkspacePacker` without loading Avalonia (process-inspect or a dedicated headless test); architecture: operator does not reference Authoring; Authoring does not reference Worker; file size cap.
- Risks: OpenTAP PluginManager process-global — do not run Authoring E2E in parallel with host tests (`BuildInParallel=false` already). Prefer ViewModels + Core tests in v1; Authoring E2E advisory.
- Conflicts with: Area 7 (same ViewModels — 6 stays read-only tree / sidecar-only Save).

### Area 7: Metric-first UI + operator preview

- Goal: Engineer adds a metric (channel key, role, unit, limits, measure vs algorithm) without touching mixin menus; compiler writes Presentation; preview pane shows gauge/chart/timing using the shared map and canned samples.
- Depends on: Areas 3, 5, 6
- Out of scope: full OpenTAP property grid, live instrument execute, Expressions visual designer (string field only)
- Likely files: `MetricEditorViewModel`, preview using `MetricGaugeView` / plot (shared widget project or project-reference operator widgets **only if** extracted; do not reference `HardwareTest` exe)
- Public surface: `DraftWorkspace` editing; `IPlanCompiler.Save` on apply; recipe picker matching getting-started test types (group, identity, prompt, input, acquire, mean/band, series compliance, repeat, station health, shutdown)
- Pseudo-code:
  - Empty workspace: wizard “what do you want to measure?” → `Measure` list of `MetricNode`s.
  - Adding a scalar metric auto-attaches Presentation `DisplayRole=scalar` and requires `LimitSpec`.
  - Repeat uses `RepeatNode`; unknown TUI steps stay `RawStepNode` (advanced inspector, not stripped).
  - Preview: synthesize `StoredSample`s from draft limits/role; `TryMapRole` → gauge vs chart vs timing (not Execute).
- Tests: adding `VDC.mean` scalar + MeanGte algorithm → saved plan validator OK + decompile ChannelKey; preview tile kind is Scalar; Dialog not in palette; Instruments slot VisaAddress remains writable.
- Risks: widget extract from operator exe may need a `HardwareTest.Widgets` project — do that here only if Area 5 left views behind.
- Conflicts with: operator widget namespaces. Prefer `HardwareTest.Widgets` referenced by both exes.

### Area 8: TUI compatibility checker + CI

- Goal: Automated catalog + round-trip report; Node.js task; template workspace required-green without IC; fail pack on unknown types / dropped mixins.
- Depends on: Areas 2–3 (home + IR). Pack (Area 4) should call this when present.
- Out of scope: launching TUI curses UI in CI
- Likely files: `Authoring.Core/TuiCompatChecker.cs`, `tools/ci/main.ts` task `test:authoring-compat`, workflow step
- Public surface: `ITuiCompatChecker.Compare`; `TuiCompatReport.BlocksPack()`; Area 6 `--compat` flag (Area 8 does not create a second exe)
- Pseudo-code:
  - Compare `OpenTapHome` from Area 2 (authoring packs) vs the same home after TUI install, or a second home.
  - Normalized tree diff after Load/Save.
  - `BlocksPack` is true on round-trip TYPE_UNKNOWN / MIXIN_DROPPED / CONTRACT_FAIL **or** catalog `MissingOn: TuiHome` (authoring type TUI cannot load). Ignore `OpenTap.TUI*`. XML_DRIFT warns only.
- Tests: sample plan round-trip findings empty; a plan with a fake unknown type name fails `TYPE_UNKNOWN`; mixin ChannelKey survives save in TUI home; authoring-only type fails pack via `BlocksPack`.
- Risks: TUI package feed in CI — cache a TapPackage under `tests/fixtures/opentap/packages/` if license allows, else advisory.
- Conflicts with: `TASKS` catalog assertion in `.github/workflows/ci.yml` (must update expected list in the same PR).

### Area 9: Docs rewrite

- Goal: Getting-started primary path is the authoring app; TUI is escape hatch + compatibility; adapting.md pack section points at `--pack`.
- Depends on: Areas 6–8 (commands must exist)
- Out of scope: appliance kiosk bake
- Likely files: `docs/getting-started.md`, `docs/adapting.md`, `README.md`, `docs/testing.md`
- Public surface: documented commands only
- Pseudo-code: replace “Install OpenTAP and TUI” as step 1 with “Run HardwareTest.Authoring on the template workspace”; keep TUI install as optional § escape hatch.
- Tests: none beyond link targets; architecture messages that cite adapting.md still match.
- Conflicts with: none if last.

---

## Implementation notes

### Function catalog (Area 3/7)

Start with a **closed table** in Authoring.Core (not reflection over every OpenTAP plugin Display):

| FunctionId / AlgorithmId | Pack | Step type |
| --- | --- | --- |
| `Basic.AcquireVoltage` | Basic | `AcquireVoltageStep` |
| `Basic.MeanGte` | Basic | `MeanGteStep` |
| `Basic.PublishBandScalar` | Basic | `PublishBandScalarStep` |
| `Basic.BitSweepAcquire` | Basic | `BitSweepAcquireStep` |
| `Basic.PublishTimedSample` | Basic | `PublishTimedSampleStep` |
| `Basic.PublishSeriesCompliance` | Basic | `PublishSeriesComplianceStep` |
| `Basic.RepeatLoop` | Basic | `RepeatLoopStep` |
| `Basic.ReportStationHealth` | Basic | `ReportStationHealthStep` |
| `Basic.SafeShutdown` | Basic | `SafeShutdownStep` |
| `Basic.OperatorPrompt` | Basic | `OperatorPromptStep` |
| `Basic.OperatorInput` | Basic | `OperatorInputStep` |
| `Basic.IdentityCheck` | Basic | `IdentityCheckStep` (in-repo demos only) |
| `IC.IdentityQuery` | InstrumentComponents | `IdentityQueryStep` (name match via `OpenTapStepKinds`) |
| `IC.SafeShutdown` | InstrumentComponents | `SafeShutdownStep` |
| `IC.Dmm.MeasureVoltage*` | InstrumentComponents | Display-name catalog at bootstrap |

When InstrumentComponents is absent, hide `IC.*` in the UI and keep demos on Basic. Unknown plugin steps remain `RawStepNode` after decompile.

### Headless CLI shape

Area 6 owns these flags; they call Authoring.Core and **do not start Avalonia**.

```text
HardwareTest.Authoring <workspace>
HardwareTest.Authoring --bootstrap <workspace> [--opentap-home DIR] [--offline]
HardwareTest.Authoring --validate <workspace> [--strict] [--format text|json|sarif]
HardwareTest.Authoring --compat <workspace>
HardwareTest.Authoring --pack <workspace> --out dist/
HardwareTest.Authoring --help
```

`--validate` delegates to `PlanContractCli` (same exit codes as PlanValidate). Do not start Avalonia if any of these flags are present.

### Test-set repo template (documented, not a submodule)

Product repos are expected to look like:

```text
authoring.json
plans/{id}.TapPlan
plans/{id}.program.json
plugins/                 # optional extra OpenTAP plugin csproj(s)
shell-apps/              # optional IShellApplication csproj(s)
.authoring/              # gitignored OpenTAP home
dist/                    # pack output (CI artifact)
```

This template does not create those product repos. Pack’s `ship-manifest.json` is the contract they consume.

## Leftover follow-ups (not in this stack)

- Mock-run from Authoring via Worker for live preview.
- Expressions designer.
- Feed browser / `tap package install` from Keysight repo inside the UI.
- Generating operator `Composition.cs` bake fragments for shell apps.
- macOS authoring RID beyond existing lockfile RIDs.
- Unify Mixins `PresentationDisplayRoles` with operator role constants if Area 5 leaves a wrapper.
- Authoring PluginManager must not inherit Host’s Visa project-reference search path (assert in Areas 2–3).
- Headless `--bootstrap` / `--pack` / `--compat` use `--opentap-home` when set; otherwise `authoring-preferences.json` `OpenTapHomeOverride`. GUI Bootstrap uses the override only when `HomeDirectory` is unset.
- AvaloniaEdit / Monaco formula IDE (a multi-line text box with completions is enough for short calculations).

### Authoring app settings

Environment and Settings offer **Download missing required packages during preparation**, saved per workstation (off by default), and an HTTPS **Package repository** URL (default `https://packages.opentap.io`). **Prepare authoring environment** reuses compatible installed packages and installs bundled prerequisites first, then requests remaining required packages when enabled. **Download missing packages now** enables that request for one preparation without changing the saved preference. Optional packages are skipped unless required transitively by an approved package. A repository adapter must provide a cancellable stream; filename-only repository clients are refused and direct the engineer to bounded manual import. Each streamed archive is captured once in private staging, charged to compressed and expanded operation budgets, hashed, structurally preflighted and approved for that exact digest before package metadata is parsed. The complete dependency closure stays in the owned home clone until publication. The bundled runtime and instrument adapters retain their supported versions; repository packages do not upgrade them. Failed, refused or cancelled operations remove staging and preserve the selected home.

If a repository is unavailable, authentication is required, exposes only an unbounded filename API, or does not offer a version, Environment keeps **Open package repository**, **Open Instrument Components releases**, **Copy package requirements** and **Import offline package** available. Copy requirements includes names, required/installed versions and source URLs. Obtain matching `.TapPackage`/`.zip` archives from the publisher or your team and import them one at a time. Imports reject oversized compressed input, excessive entries or depth, oversized metadata or entries, excessive total expansion and suspicious compression ratios before publishing. Each repository request has a two-minute timeout; caller cancellation remains distinct from timeout, and **Cancel preparation** stops the owned operation. Build and validation remain offline in the GUI. Preferences schema 3 adds `downloadRequiredPackages` and `packageRepositoryUrl`; older preferences retain offline defaults.

If a repository is unavailable, authentication is required, or a version is not offered, Environment keeps **Open package repository**, **Open Instrument Components releases**, **Copy package requirements** and **Import offline package** available. Copy requirements includes names, required/installed versions and source URLs. Obtain matching `.TapPackage`/`.zip` archives from the publisher or your team, have an administrator add their exact digest, identity and signer to protected machine policy, and import them one at a time. One linked two-minute deadline covers repository lookup, bounded transfer, hashing, dependency closure and staging; cancellation remains distinct from timeout. Build and validation remain offline in the GUI. Preferences schema 3 adds `downloadRequiredPackages` and `packageRepositoryUrl`; older preferences retain offline defaults.

On Windows, the inherited PowerShell `__PSLockDownPolicy` variable is accepted as platform state and remains included in the captured build environment identity. It does not disable SDK input/output containment checks.

Workstation preferences for the engineer exe live in `%AppData%/HardwareTest/authoring-preferences.json` (Linux `~/.config/HardwareTest/authoring-preferences.json`). **Do not** reuse operator `settings.json` / `ISettingsStore`. Core `AuthoringPreferencesStore` is Avalonia-free; `AuthoringThemeApplier` maps System/Light/Dark onto `RequestedThemeVariant` in the exe. The toolbar **Settings** button opens a dedicated window (not a Program tab) so workstation prefs stay out of test-planning context. Last workspace is offered on the Programs rail and is never auto-opened.

### Durable authoring sources and recovery

Authoring saves versioned source documents in `authoring-drafts/<programId>.authoring.json` and the workspace catalog in `authoring-drafts/workspace.authoring.json`. Commit these files with the workspace. Source documents preserve stable node identities, raw imported XML, settings, formula deployment intent and incomplete numeric input. Incomplete drafts can be saved and reopened without producing compiled files; validation and packing remain blocked until the saved content compiles successfully.

Edits also produce debounced local checkpoints under `.authoring/recovery`, which is ignored by Git. A checkpoint never clears unsaved changes. The **Draft recovery and reconciliation** section in the Workspace tab offers explicit recover/discard actions; recovery restores editable content against the saved source baseline. Checkpoint failures appear in the status/error area and retain the open draft. Opening another workspace or closing the editor cancels pending checkpoint work.

When compiled plan or sidecar hashes differ from the source baseline, export pauses until an engineer explicitly imports external compiled changes or retains the authoring source for export. Future source schemas open the workspace read-only and preserve their bytes. Corrupt known source documents report an error with a repair/backup path instead of silently importing compiled content over them. Atomic source replacement keeps a `.bak` of the last committed document; abandoned temporary files never supersede the committed source.

If Save All publishes the compiled workspace manifest but cannot publish its matching workspace source, the editor reports the original catalog save failure and retains both files. Reopening detects their differing catalogs before overlaying the source and reports a workspace catalog conflict. Review `authoring.json`, `authoring-drafts/workspace.authoring.json` and their retained backups, restore the intended catalog consistently, then reopen and retry Save All. This prevents a failed second replacement from silently restoring an older catalog.

`--eval-formulas` evaluates the current saved authoring source against recordings, including exploration-only formulas and programs that have no compiled artifact. It does not substitute an older compiled formula. Each repeat in a recording is evaluated on its own samples.

What a formula reads:

- A channel is found by its own name, also when the results show all or some of its samples under a display name. A step that took its display name as its channel when you opened the plan also finds its samples in a recording of the original plan, if they have a time.
- Only samples count. Other results of a step, such as the summaries of a **Bit Sweep**, are never read as samples, also when the step had another function when the recording was made. The rows of a `Capture` table and samples without a channel name belong to no channel, so no formula reads them.
- An exploration formula reads the whole recording, so it gives the same result wherever it stands. It may read any recorded channel, also one from a repeat, one that a later step measures, or one that holds only a scalar. When two repeats recorded the channel, it judges every repeat of both.
- An exploration formula never reads what a filter or formula of the program gave when the recording was made. Place it after the filter or formula that calculates its channel. A **Formula Check** or **Channel Average** that is kept as imported, and everything inside an imported group, is not calculated again. Its output cannot be explored, so read the channel that it reads.
- A formula that reads a filtered channel uses the current filter, not the filtered samples in the recording, also when the filter is kept as imported because the results show it under another name. That filter keeps the sample period of the bench step, so a recording with another period is refused; an exploration filter uses the period of the recording.

What it refuses:

- A channel that two steps published, as on the bench. Only a `filter` can join several steps: the **Publish Timed Sample** steps before it in its own sequence, also when it is only for exploration. A recording that was made before you corrected such a program is refused as well, so record the program again.
- An exploration `filter` that joins several steps, when the recording also has the channel in another repeat, even from a step that you removed since then, and an exploration formula that would read two runs of one step in the same repeat.
- A formula that the current plan could not save, such as one that reads a channel from outside its **Repeat Loop** or one whose output channel another step also publishes.
- An older recording that numbers its repeats but does not say which run of a loop they belong to, for a **Repeat Loop** inside another one. Record the program again.
- A **Formula Check** that was imported inside a plain OpenTAP group or with a filter in its formula, because the command cannot calculate it.
- A `run.json` that cannot be read, that has a sample without a value, whose samples contradict each other about the repeat they belong to, or whose step results do not say which step ran.

A recording cannot show what a step publishes that you add afterwards. Record the program again before you rely on the result. A value that no limit judged is marked `no verdict`; it is not a pass.

Unsupported future schemas and corrupt source documents report an error and preserve their bytes. Validation, compatibility and packing continue to require compiled artifacts matching the saved authoring content.

Channel-average checks, formula checks and transfer-function sample capture support plan-root siblings and Basic Test Group/Repeat Loop execution boundaries. Other composite steps fail with `SAMPLE_SCOPE` because their hidden iteration boundaries cannot establish sample freshness. Keep each producer and its derived check in the same supported sequence. Legacy Mean GTE continues to read the instrument directly.
