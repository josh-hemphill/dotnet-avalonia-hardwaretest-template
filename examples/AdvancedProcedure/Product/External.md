# AdvancedProcedure test set

This repository owns the Plugin, Runner and Program. Its `hardwaretest-source.json` pins a HardwareTest commit. Provision a local HardwareTest clone or checkout with that commit and its objects through your approved source intake process. Keep it anywhere on the build host. Run the build tool from a reviewed HardwareTest checkout. It exports committed source from the supplied repository into temporary storage. The supplied repository's working files and the relative location of the two repositories do not affect the build. The exported HardwareTest dependencies carry the pin's revision stamp. Product projects use the product repository's revision.

Commit `dirs.proj`, `Plugin/`, `Runner/`, `Tests/`, `Program/`, the station recipe, lock files and generated build settings. The traversal project uses the installed MSBuild to coordinate restore, build, and tests. Review the upstream pin, pinned SDK in `global.json`, and dependency lock changes together when updating. The Runtime Worker and Operator come from the matching native kit. The Runner and tests stay on the engineering host.

## Build and seed

Use the .NET SDK specified by this repo's `global.json`, Node.js 26, Git, and native `tar`. This example shows Linux x64. For a Windows build, run on Windows x64, use `win-x64` in the Runner paths and use the Windows executables from the kit.

From the product repository, supply a reviewed NuGet configuration and the local instrument TAP archive with its approved version, SHA-256 digest and upstream identity:

```text
node <HardwareTest>/tools/ci/source-deployment.ts product . --hardwaretest-source <HardwareTest> --nuget-config <approved-config> --instrument-archive <archive> --instrument-version <version> --instrument-sha256 <sha256> --instrument-source <reviewed-cohort>
dotnet Runner/bin/Release/net10.0/linux-x64/AdvancedProcedure.Runner.dll generate-product Program
dotnet Runner/bin/Release/net10.0/linux-x64/AdvancedProcedure.Runner.dll inspect Program/advanced-procedure.TapPlan
```

Use a file-only NuGet configuration and your usual network controls for a disconnected build. The product build uses a fresh cache and locked restore. It requires the named Git object and supplied TAP bytes locally. Keep the approved feed available for each rebuild. The build receipt in `artifacts/` records the approved inputs and staged plugin file digests. Rebuild after changing the plugin or its deployment inventory. A rebuild invalidates the prior receipt before using its approved inputs.

## Develop and test

The starter contains xUnit tests for valid and malformed DUT replies. Use the same approved inputs as the build command and pass `--action refresh-locks` once to create the Tests lockfile, then pass `--action test` to run the tests with locked restore. The deployment build skips the Tests project and its dependencies. To add a project, add a `ProjectReference` to `dirs.proj`. Set `Test="true"` on test projects and use the existing release condition for development-only projects.

Declare a product-only version in this repository's `Directory.Packages.props` and add a `PackageReference` to the project that uses it. Place the approved package and its dependencies in your local feed. Run `--action refresh-locks` and review and commit the product lock diffs. Refresh uses a scratch graph, checks the pinned HardwareTest locks, and repeats the restore with locked mode before publishing the product locks.

If the Plugin needs an additional dependency on the station, add the required files to `pluginFiles` in `station-deployment.json`. Use product-relative build-output paths and destinations inside the product plugin directory, with `/` as the separator. Use separate entries for platform-specific files. The Runner reads that same inventory for its Authoring package, so include the runtime closure there. Leave build, test and Runner dependencies in those projects.

With a schema 2 station recipe, keep `productPlugin` and `pluginFiles` at the station level. The Runner commands `authoring-workspace`, `stage` and `prepare-point-failure` select this product by its exact program ID (`advanced-procedure`) anywhere in `programs`. They refuse a missing ID or a different product plugin before writing output. When migrating an older product, update the Runner and its HardwareTest source pin together.

Seed the plan once. Authoring or the generator can own its structure. For moving an existing in-tree product, generate an external starter with the same product name, preserve the existing Program plan and assets, then reconcile your Plugin and Runner changes with the external project references, lock files and root build settings. Commit that result to the product repository.

For a new product, pass `--namespace Company.Devices.ProductName` to `product init` to choose its code, assemblies and OpenTAP package names. The product name determines the program ID. An older generated product can build with its existing pin and identities. To adopt the new graph, scaffold the same product name without `--namespace` and reconcile its `dirs.proj`, `Tests/`, central build settings and Plugin project with your files. Include the generated `InternalsVisibleTo` item in the Plugin project so the tests can exercise the internal codec. To adopt the shared plugin inventory, also reconcile `ProcedureWorkspace.cs` and the recipe's `productPlugin` entry. Use the new scaffold's HardwareTest source pin when adopting these changes. Preserve saved TapPlans and program IDs. Changing an existing namespace requires a type migration or regeneration of generator-owned plans, followed by reopening and validating them before deployment.

## Install and exercise the station

Build a native source kit using the same pinned commit and approved instrument inputs. See the [HardwareTest source deployment guide](https://github.com/josh-hemphill/dotnet-avalonia-hardwaretest-template/blob/latest/docs/source-deployment.md). Use the matching host kit with this product's compiled recipe:

```text
node <HardwareTest>/tools/ci/source-deployment.ts station <kit> station-deployment.json <new-output> --product-build
```

The station command checks the build receipt, source pin, native RID and instrument TAP bytes carried in the kit before publishing the payload. It runs the baseline simulator and writes evidence to the output directory. A missing or mismatched input leaves that destination available for retry. Use the kit's deployment tool to launch the installed station.

The Runner command `authoring-workspace Program <workspace>` makes a workspace with the same Plugin and relative assets. Use the installed Authoring executable to lock the local TAP archive, bootstrap its local home, open the workspace, and validate and pack it offline. To try a point failure, edit `diff-response/referenceDelta` to `[0, 0.003] V` in Authoring, review and apply the draft, save all, and promote the saved plan and declared assets into `Program/`. Assemble a fresh station for the variant. This simulation fails three point limits while its curve score passes. Use Operator's Waveforms comparison for the measured and golden traces, and the program's Ladder report for its vector plot, recorded bounds and run identity. The compiled recipe expects the baseline smoke to pass. The edited smoke saves its failed results and report for inspection.

Keep the station recipe and Runner's workspace asset inventory in sync when adding product-relative assets. Commission any physical station with the approved instruments, calibration and site safety checks.
