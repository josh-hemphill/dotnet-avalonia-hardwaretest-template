# Avalonia Hardware Test Template

Avalonia 12 desktop shell for **OpenTAP-sequenced hardware tests**, **IVI VISA discovery**, **ScottPlot live plots**, and **Typst PDF reports**. Self-contained (non-NativeAOT) publishes target sealed Linux appliance images.

**License:** [MIT](LICENSE). See [third-party notices](THIRD-PARTY-NOTICES.md) for bundled dependency licenses.

## Install or start a test set

Get a matching Authoring and Operator build and the test-set starter from [GitHub Releases](https://github.com/josh-hemphill/dotnet-avalonia-hardwaretest-template/releases). See [release and adoption instructions](docs/releases.md) for verification, workspace setup, and packaging.

## Migrate an existing procedure

[Procedure Review](tools/procedure-review/README.md) is an offline checklist and source comparison app. Build it with `node tools/procedure-review/build.cjs` and open `artifacts/procedure-review/index.html`. Start with test names or import a cited draft from an agent. Keep bench qualification and release approval in your existing process.

## Layout

```
src/
  HardwareTest/                      # Avalonia exe — App / Features / Widgets
  HardwareTest.Authoring.Core/       # Avalonia-free workspace, compile, pack, TUI compat
  HardwareTest.Authoring/            # Engineer workstation WinExe + headless CLI
  HardwareTest.Shell.Abstractions/   # Avalonia-free page catalog, shell-app contracts
  HardwareTest.ShellApps.Notes/      # Bake-time sample shell app (engineer Notes page)
  HardwareTest.FormulaEngine/        # Formula language + series statistics shared by bench, preview, and history
  HardwareTest.Core/                 # Avalonia-free: logging, settings, VISA, and run evidence
  HardwareTest.Reporting/            # Operator integration for report generation and certification
  HardwareTest.Reporting.Pdf/        # Standalone NuGet package for Typst, waveform PDFs, and PAdES
  HardwareTest.OpenTap.Host/         # OpenTAP session façade (load / run / pause / abort)
  HardwareTest.OpenTap.Plugins.Basic/# Operator/safety/measure steps (Editor pack)
  HardwareTest.OpenTap.Plugins.Mixins/# Presentation + Annotation mixins (Editor pack)
plans/opentap/                       # Locked .TapPlan programs + template program TapPackage
docs/authoring-app.md                # Engineer authoring app architecture (not the operator shell)
docs/getting-started.md              # New-user Authoring walkthrough + TUI escape hatch
docs/adapting.md                     # Productize plans, plugins, station bindings, reports
docs/testing.md                      # UI vs OpenTAP suite separation
docs/containers.md                   # Local CI tasks, Podman, appliance image rails
docs/appliance-linux.md              # Appliance layout + publish notes
tools/ci/                            # Node.js CI tasks shared by Actions + local runs
tests/
  HardwareTest.Architecture.Tests/   # Layering smoke (Avalonia/OpenTAP boundaries)
  HardwareTest.Authoring.Tests/      # Workspace, compiler, pack, TUI compat
  HardwareTest.Session.Contracts/    # Shared IOpenTapSession contract (real + fake)
  HardwareTest.Tests/                # Core + OpenTAP host unit tests
  HardwareTest.ViewModels.Tests/     # ViewModel unit tests (fakes)
  HardwareTest.E2E.Tests/            # Avalonia Headless UI flows
templates/reports/                   # Typst templates (embedded)
```

**Hard separation** (architecture tests cite these rules):

- `HardwareTest.Core` is Avalonia-free and OpenTAP-free.
- `HardwareTest.Shell.Abstractions` is Avalonia-free and OpenTAP-free (page catalog, navigation rules, shell-app contracts).
- Operator shell apps (`HardwareTest.ShellApps.*`) may reference Avalonia; they must not add a second `Window`.
- Operator shell apps are baked via `AddShellApplications` in `App/Composition.cs`. They must not load from OpenTAP `plugins/` or scan directories at launch.
- OpenTAP Host and OpenTAP Worker are Avalonia-free. Do not call `TapThread.Abort` in the UI process.
- Features call services via explicit DI in `App/Composition.cs` and take focused `IOpenTap*` surfaces — not the aggregating `IOpenTapSession`.
- Plugins must not reference Avalonia/ScottPlot or call `Ivi.Visa`; Core owns `IVisaBroker`.
- Operator flow stays in-panel on `MainWindow` (no WinForms/WPF dialogs).
- Feature files stay under 600 lines; split into a child ViewModel or a partial rather than raising the cap.
- Pause/interaction is per `OpenTapRunContext`, not static on `StepRuntime`.
- Idle/retention/run-complete use `IClock`; Safety Stop must not wait on NTP.
- `HardwareTest.Authoring.Core` is Avalonia-free. Operator `HardwareTest` must not reference Authoring.

## Docs

| Guide | Use when |
| --- | --- |
| [docs/authoring-app.md](docs/authoring-app.md) | Engineer authoring app architecture: metric-first plans, pack/ship, TUI compat |
| [docs/bench-reference-walkthrough.md](docs/bench-reference-walkthrough.md) | Author, transfer, capture/select golden references, execute and review returned evidence |
| [docs/offline-bench-delivery.md](docs/offline-bench-delivery.md) | Ship a program with pinned packages and prepare a separate offline bench installation |
| [docs/getting-started.md](docs/getting-started.md) | First HardwareTest.Authoring plan; TUI is an optional escape hatch |
| [docs/adapting.md](docs/adapting.md) | Replacing sample plans, plugins, station bindings, reports, or settings |
| [docs/testing.md](docs/testing.md) | Adding or choosing a test suite |
| [Source builds and station deployment](docs/source-deployment.md) | Build from reviewed source with approved package feeds and deploy a test set |
| [Advanced fixture procedure](examples/AdvancedProcedure/README.md#open-the-demo-from-source) | Launch the simulation from source in Authoring or Operator |
| [docs/containers.md](docs/containers.md) | Running the Node.js CI matrix locally or in Podman |
| [docs/appliance-linux.md](docs/appliance-linux.md) | Publishing a sealed Linux bench image |

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download) (pinned via `global.json`)
- [pnpm](https://pnpm.io/installation) for the shared CI task runner (`tools/ci/`); `pnpm install --frozen-lockfile` provisions the pinned Node.js 26 runtime
- Optional: vendor VISA runtime for real instruments — mock instruments are the default
- Optional for real PIV signing: [OpenSC](https://github.com/OpenSC/OpenSC) (PKCS#11 module) and a PC/SC/CCID reader; mock credentials remain the default
- Optional: [Podman](https://podman.io/) for Linux container CI / appliance rails — [docs/containers.md](docs/containers.md)

## Build & run

Ordinary builds restore the published Instrument Components packages from NuGet and verify the official TAP archive from GitHub Releases. [Build from approved local copies](docs/source-deployment.md#use-the-cohort-for-local-builds)

```bash
dotnet build
dotnet run --project src/HardwareTest -c Debug
```

Only the .NET CLI build workflow is supported. `dirs.proj` is the repository-wide
MSBuild entry point, so `dotnet build` works from the repository root without a file
argument. `HardwareTest.slnx` has been retired; keep any IDE-generated solutions and
Visual Studio-specific configuration local. Do not commit Visual Studio-specific
controls or build requirements to this repository.

The repository defaults the runtime identifier to the current .NET SDK host so TypstInterop's
native engine is available for ordinary build, run, and test commands. Use `-r <rid>` when
cross-building or when you need a specific deployment target.

```bash
# Full CI-shaped matrix (preferred):
pnpm --dir tools/ci run all --rid win-x64

# Or individual suites:
dotnet test tests/HardwareTest.Architecture.Tests -r win-x64
dotnet test tests/HardwareTest.Tests -r win-x64
dotnet test tests/HardwareTest.ViewModels.Tests -r win-x64
dotnet test tests/HardwareTest.E2E.Tests -r win-x64
```

## Operator session / DUT

- Confirm DUT serial once per session (sticky strip on Run shows last activity + idle countdown).
- **Change DUT** clears and blocks Run until re-confirmed.
- Idle uses **last activity** (default 240 minutes); soft-warn then Stale — Same DUT / Change Session.
- Optional station policy: confirm DUT every run (`RequireDutConfirmEveryRun`).
- Technician required UI follows program `requireOperator`.

## OpenTAP programs

Author structure in **HardwareTest.Authoring** (`dotnet run --project src/HardwareTest.Authoring -r win-x64 -- plans/opentap`); OpenTAP TUI / Editor is an optional escape hatch. Algorithms are a closed recipe, a formula that calculates one value or condition from recorded channels (Formula Check; `filter(b,a,x)` → native IIR), or discrete transfer-function coefficients exported from MATLAB as JSON — there is no MATLAB Runtime on the bench. Check formulas/TFs against `recordings/**/run.json` (`--eval-formulas`). Ship locked `.TapPlan` files under `plans/opentap/` (copied to `Programs/` on build). Product plans use registered vendor devices from **Instrument Components 0.4.0-alpha.4**, shared capability operations and HardwareTest Mixins Presentation ([alpha workflow](docs/instrument-alpha-workflows.md)); pack with `HardwareTest.Authoring --pack <workspace> --out dist/` (appliance CI can still call `HardwareTest.PlanValidate --strict`). Walkthrough: [docs/getting-started.md](docs/getting-started.md). Contract: [docs/adapting.md](docs/adapting.md#author-a-locked-program). MATLAB export: [docs/adapting.md](docs/adapting.md#discrete-transfer-functions). Architecture (not baked into the operator shell): [docs/authoring-app.md](docs/authoring-app.md).

## Appliance publish

See [docs/appliance-linux.md](docs/appliance-linux.md). CI `publish-win` / `test-linux` smoke self-contained publishes via Node.js tasks.

```bash
pnpm exec node tools/ci/main.ts publish --rid win-x64
pnpm exec node tools/ci/main.ts publish --rid linux-x64
```

NativeAOT is **not** a product gate for the OpenTAP host.
