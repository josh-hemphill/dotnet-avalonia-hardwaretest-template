# Build and deploy a station from source

Build the Operator, Authoring, OpenTAP Worker, and deployment CLI from a reviewed Git commit, then deploy your test set with the same recipe used for a GitHub release. Keep the source kit separate from the test-set repository so multiple test sets can reuse it.

## Provide approved build inputs

| Input | Where to get it |
| --- | --- |
| HardwareTest source | An approved Git checkout or mirror containing the full commit you plan to build. Use a commit that includes the source deployment tooling. |
| Tools | Git, Node.js 26, `tar` (Windows includes `tar.exe`), and the .NET SDK listed in the pinned commit's `global.json`. Install them through your approved workstation or CI setup. The commands below run on Linux or Windows x64. |
| NuGet packages | An approved internal mirror or a local NuGet feed containing the committed dependency graph and the SDK runtime/app-host packs for `linux-x64`, `win-x64` and `osx-arm64`. All three are needed whatever your target is. Every project is restored for each of them, and the PDF package carries a report worker for each. Use the original package bytes for the committed locks. Rebuilding a NuGet dependency that changes its content hash requires reviewing and committing the updated locks in your source fork. |
| Instrument Components | The approved `InstrumentComponents.OpenTap.0.4.0-alpha.5.TapPackage` and corresponding NuGet packages from the same qualified cohort. [Instrument workflows](instrument-alpha-workflows.md) |
| Station prerequisites | Your approved OS libraries, vendor VISA middleware for physical runs, and, if applicable, an installer toolchain or approved OS image. [Platform prerequisites](releases.md) · [Installer and image adapters](../starters/test-set/README.md#package-delivery-artifacts) |

A local-only `NuGet.Config` can use a folder of `.nupkg` files. Use an absolute path if the same configuration will be used by several checkouts. Replace `/approved/nuget` with the folder on your build host.

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="approved" value="/approved/nuget" />
  </packageSources>
</configuration>
```

The build uses a fresh NuGet cache and locked restore against the supplied configuration. Allow several GB of free space for the cache and native publish outputs. It disables the separate online NuGet audit so the restore can run disconnected. Scan and approve package inputs during intake. Missing packages fail restore against the supplied feed. Use a file feed and your usual network controls for a disconnected build. Build commands execute the reviewed MSBuild projects and package targets.

## Use the cohort for local builds

An ordinary build obtains the pinned packages from NuGet and the official TAP archive from GitHub Releases. To build from reviewed local copies, mirror the NuGet packages and use the release asset and SHA-256 from the [public cohort receipt](../tools/instruments/cohort.json). Set these inputs in the terminal used to build and run the apps or the Advanced Procedure demo.

The retained alpha.3 candidate evidence belongs to its original dependency graph. To reproduce that qualification, use its historical source revision and matching locks. The current build checks the selected cohort version before restore. Start a clean terminal and use a fresh `NUGET_PACKAGES` directory when switching between candidate and published graphs. The native-kit builder creates its own fresh cache. [Historical candidate checkout](https://github.com/josh-hemphill/dotnet-avalonia-hardwaretest-template/tree/5752f392972a7ab5c21b5a8a31a017a98d1770ea)

```sh
export RestoreConfigFile=/approved/NuGet.Config
export InstrumentComponentsReleaseArchive=/approved/InstrumentComponents.OpenTap.0.4.0-alpha.5.TapPackage
dotnet build
```

In PowerShell, set each variable with `$env:Name = 'value'` and use absolute paths. The build checks the local archive against the same pinned digest as the GitHub download.

## Build the native kit

From the HardwareTest checkout, replace `<commit>` with the full reviewed Git SHA. These commands are shown on single lines so they work in both Bash and PowerShell. Change paths to suit the host.

```text
node tools/ci/source-deployment.ts build ../hardwaretest-kit --commit <commit> --nuget-config /approved/NuGet.Config --instrument-archive /approved/InstrumentComponents.OpenTap.0.4.0-alpha.5.TapPackage --instrument-version 0.4.0-alpha.5 --instrument-sha256 <approved-sha256> --instrument-source <reviewed-cohort-reference>
```

For the published cohort, use the archive, version and SHA-256 from the public cohort receipt. Use the release URL for `--instrument-source`. For an approved rebuild, supply its reviewed source reference, digest and matching locked NuGet packages.

The tool builds the pinned application's source in a fresh temporary directory. The instrument library itself comes from the approved packages. Its hash is checked at build and when the library is loaded; its version, assembly identities and broker contract must also match. The supplied version, source/cohort reference and digest travel with the kit in `source-build.json`. Qualification of these software artifacts does not establish physical instrument validation.

Keep the local kit's `hardwaretest-release.json`, native archive, `deploy/`, and `source-build.json` together. The lock binds the archive bytes and app version to the source commit. `source-build.json` records the configuration hash and SHA-256 of every restored NuGet archive, including SDK packs. Keep your dependency intake records with the build. The kit is labeled for local deployment and can be reviewed or signed through your organization's distribution process. The kit’s `sdk/` directory is a local NuGet source for `HardwareTest.Deployment` and `HardwareTest.Reporting.Pdf`. The build record includes each package’s SHA-256. [PDF package](../src/HardwareTest.Reporting.Pdf/README.md)

## Build and test a procedure

For a new project, generate the sample workspace and station recipe from the checkout. With an existing test set, keep using its existing recipe.

```text
node tools/ci/source-deployment.ts starter ../my-test-set
node tools/ci/source-deployment.ts station ../hardwaretest-kit ../my-test-set/station-deployment.json ../station-output
```

The output contains `payload/`, the installed `station/`, and `evidence/` if the recipe has a mock scenario. The command performs strict workspace validation and packing offline, verifies the installed files and runs the matching Worker. Open the workspace in the built Authoring application under `station/app/authoring/`. Use the kit's `deploy/HardwareTest.Deploy launch ../station-output/station` command to open Operator (`HardwareTest.Deploy.exe` on Windows).

The verified launcher removes inherited `HARDWARETEST_*` overrides and supplies the verified plug-in paths. [Addressed device recovery](registered-device-recovery.md#commission-the-route) therefore stays disabled on this launch path. Keep the verified launcher in place for these installations.

Station recipes, station receipts and individual Operator smoke receipts have a 4 MiB limit, including for v1. Remove duplicate recipe keys before upgrading. Give each baked shell app a unique ID across the station, even if two workspaces build identical app files. A protected v2 build extracts a fresh copy of the pinned release for each workspace pack and each plan inspection. It reuses that scratch space sequentially, so allow extra build time for larger stations.

### Pair a bench check with a DUT program

The generated starter includes [station-pair.json](../starters/test-set/station-pair.json), a compiled mock bench check and a separate gated Authoring project. Use the matching SDK and platform deployment tool. If installation and administrator provisioning are separate operations, run them in stages.

```text
../hardwaretest-kit/deploy/HardwareTest.Deploy assemble ../my-test-set/station-pair.json ../pair-payload --release-lock ../hardwaretest-kit/hardwaretest-release.json
../hardwaretest-kit/deploy/HardwareTest.Deploy install ../pair-payload ../pair-station
../hardwaretest-kit/deploy/HardwareTest.Deploy verify ../pair-station
```

The approved build host must cover the release, Authoring inputs and package pins. Provision the matching [machine policy](machine-policy-v1.md) on the installed station before smoke or launch. The combined `station` command reads the verified installation receipt and requests all v2 smoke tests automatically. Later edits to the source recipe apply only to the next assembly. For an external product retain its source pin, build receipt and `productPlugin` identity at station scope. Each program can have a different ID and input fields. [Run the paired example and qualify a profile](../starters/test-set/README.md#install-the-two-program-simulation)

### Replay two scripted native GPIB scenarios

Use the generated starter's [native-scenarios/station.json](../starters/test-set/native-scenarios/station.json) with the same kit and provisioning steps as the paired example. On a provisioned build and smoke host use the combined command.

```text
node tools/ci/source-deployment.ts station ../hardwaretest-kit ../my-test-set/native-scenarios/station.json ../simulation-output
```

The source tool checks each scenario and digest in the batch receipt against the verified installation receipt and the matching `evidence/<program>/training-runs/<run-id>/run.json`. Both scripts must pass. Only diagnostic status reports are allowed. See [script limits and migration](advanced-instrument-workflows.md#use-a-different-script-for-each-program).

### Start an advanced product test set

From an approved HardwareTest checkout, run `node tools/ci/advanced-test-set.ts SignalBoard` to create `examples/SignalBoard`. The generated guide walks through the Plugin, Runner and Program builds, signed-limit editing in Authoring, the measured/golden comparison and the nested Typst report. Use the same checkout-relative layout for locked builds and pass the generated Plugin project to `station --build-project`. Keep the full Advanced Procedure as the scale reference. [Advanced Procedure](../examples/AdvancedProcedure/README.md#start-a-product-test-set)

### Add source projects and approved packages

- For a DUT plugin with a committed NuGet lock, add `--nuget-config /approved/NuGet.Config --build-project path/to/Device.csproj` to the `station` command. Repeat `--build-project` for additional build roots. List the built DLLs and required platform runtime files under `pluginFiles` in the recipe when running a compiled program. The Advanced Procedure is a runnable example. [Advanced Procedure](../examples/AdvancedProcedure/README.md)
- For a workspace that uses OpenTAP plugins, declare the required packages and version ranges in `authoring.json`. Use the package lock workflow below to collect the archives for Authoring and deployment.
- For a workspace that publishes a shell app, populate the approved NuGet cache for its Release graph before packing. Passing its project to `--build-project` keeps the freshly restored cache available to the offline Authoring step. If its publish graph needs additional runtime or reference packs, restore that graph into an approved `NUGET_PACKAGES` cache and call `HardwareTest.Deploy assemble ... --release-lock <kit-lock>` directly with that cache. [Authoring shell inputs](authoring/build-shell-inputs.md)

### Prepare an OpenTAP package lock

Use the matching Authoring build on each target platform (Windows x64 or Linux x64). Run `--lock-packages` to resolve the workspace's required and transitive packages, check their declared payloads, and write the archives and SHA-256 pins into a new directory. HardwareTest supplies its bundled runtime and adapters. Declare bundled instrument adapters in `authoring.json` when your workspace needs them.

To acquire packages from a repository you approve, specify its HTTPS URL explicitly. The source checkout command can use `dotnet run --project src/HardwareTest.Authoring --` in place of the built executable.

```text
HardwareTest.Authoring --lock-packages workspace --out opentap/linux-x64 --package-repository https://packages.opentap.io
```

For disconnected builds or source-built plugins, omit `--package-repository` and point to a directory of approved `.TapPackage` archives with `--package-folder /approved/opentap`. You can supply both options during intake to use local candidates and fill missing requirements from the selected repository. Packages with executable installation actions or OS prerequisites still belong in the station installer or image adapter.

Review `opentap-packages.lock.json` and keep it under version control with the station recipe. Retain the matching `packages/` directory in your approved artifact store or checkout so builds can use it offline. Paths inside the lock are relative to the lock file. To update versions, generate into a new directory and review the lock diff before switching the recipe to the replacement.

To edit a package-backed workspace, use the same lock to prepare an Authoring home before opening it. Each locked bootstrap requires a new home path so every dependency comes from the lock or the matching HardwareTest runtime. Open the workspace with the prepared home for subsequent editing. The CLI uses `.authoring/opentap` unless you supply `--opentap-home`.

```text
HardwareTest.Authoring --bootstrap workspace --package-lock opentap/linux-x64/opentap-packages.lock.json
```

Add the path to `workspacePackageLocks` in the station recipe. Both Authoring bootstrap and station assembly check each archive's name, version, and checksum against the lock and import the packages offline. [Station recipe](../src/HardwareTest.Deployment/README.md#approved-opentap-dependencies)

Use `HardwareTest.Deploy artifact` with the generated payload to create a native install kit or a system image. Use a fresh output directory for each attempt. After a failure, the last completed stage remains available for diagnosis. Archive the station receipt and smoke evidence with your approved inputs for repeatable deployment. [Artifact adapters](../starters/test-set/README.md#package-delivery-artifacts)

## Separate advanced product repositories

From a reviewed HardwareTest checkout, export a product starter to a new directory. Use the pinned Node runtime.

```text
node tools/ci/source-deployment.ts product init SignalBoard ../SignalBoard --namespace Acme.Devices.SignalBoard
git -C ../SignalBoard init
```

The starter records the checkout's committed HardwareTest revision and product namespace in `hardwaretest-source.json`. It takes its template from that commit. The generated `dirs.proj` coordinates Plugin, Runner and xUnit Tests projects with the installed MSBuild. Commit the generated graph, Program assets, build settings and locks. Follow its README to use `source-deployment.ts product` for restore, build, tests and deployment preparation. The tool exports the selected local Git commit and uses the approved feed and local instrument archive.

Use the product command's `--action refresh-locks` to initialize the test lock or update product-only dependencies. Review and commit the refreshed locks, then run `--action test` with the same approved inputs. The build action uses locked restore and emits a deployment receipt from the production graph.

For products created with an earlier starter, merge the `StampHardwareTestSourceReferences` target from the [external product build settings](../examples/AdvancedProcedure/Product/External/Directory.Build.props) into the **product repository’s** `Directory.Build.props`. Keep your other settings. This gives indirect HardwareTest dependencies the same pinned source revision as direct dependencies and prevents two compiler processes from writing the same assembly.

Build the native kit from the same HardwareTest commit with the same instrument archive approval. Use `station --product-build` with the product recipe to verify the Plugin build receipt, kit commit and native RID. It also checks the actual instrument TAP bytes staged from the pinned kit before publishing the station payload. The kit and HardwareTest source checkout can live anywhere on the build host. The Plugin, Program and Runner remain editable in the product repository.
