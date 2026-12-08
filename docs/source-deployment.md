# Build and deploy a station from source

Build the Operator, Authoring, OpenTAP Worker, and deployment CLI from a reviewed Git commit, then deploy your test set with the same recipe used for a GitHub release. Keep the source kit separate from the test-set repository so multiple test sets can reuse it.

## Provide approved build inputs

| Input | Where to get it |
| --- | --- |
| HardwareTest source | An approved Git checkout or mirror containing the full commit you plan to build. Use a commit that includes the source deployment tooling. |
| Tools | Git, Node.js 26, `tar` (Windows includes `tar.exe`), and the .NET SDK listed in the pinned commit's `global.json`. Install them through your approved workstation or CI setup. The commands below run on Linux or Windows x64. |
| NuGet packages | An approved internal mirror or a local NuGet feed containing the committed dependency graph and the SDK runtime/app-host packs for your target. Use the original package bytes for the committed locks. Rebuilding a NuGet dependency that changes its content hash requires reviewing and committing the updated locks in your source fork. |
| Instrument Components | The approved `InstrumentComponents.OpenTap.0.4.0-alpha.3.TapPackage` and corresponding NuGet packages from the same qualified cohort. [Instrument workflows](instrument-alpha-workflows.md) |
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

This checkout still validates the candidate cohort for local builds. Use the `instrument-candidate` artifact from a successful CI run for your checkout, or obtain the equivalent verified files through your approved dependency mirror. For the future public restore path, see [public package cutover](instrument-helper-adoption.md#move-the-application-to-the-public-packages). Unpack it as a directory so `candidate.json`, `NuGet.Config`, the `nuget/` feed and the TAP archive stay together. Use the values printed by the verifier to set these variables in the terminal where you will build and launch the apps or the Advanced Procedure demo.

```sh
python tools/ci/verify_instrument_cohort.py --manifest /approved/instrument-candidate/candidate.json
export RestoreConfigFile=/approved/instrument-candidate/NuGet.Config
export InstrumentComponentsReleaseArchive=/approved/instrument-candidate/InstrumentComponents.OpenTap.0.4.0-alpha.3.TapPackage
export ApprovedInstrumentComponentsArchiveSha256='<sha256 printed by the verifier>'
export ApprovedInstrumentComponentsBundleVersion=0.4.0-alpha.3
dotnet build
```

In PowerShell, set each variable with `$env:Name = 'value'` and use absolute paths. The shared CI tasks also accept the absolute path to `candidate.json` in `HARDWARETEST_CI_COHORT_MANIFEST` and pass these inputs to the .NET CLI. Keep the package set and digest with the reviewed source revision for repeatable builds.

## Build the native kit

From the HardwareTest checkout, replace `<commit>` with the full reviewed Git SHA. These commands are shown on single lines so they work in both Bash and PowerShell. Change paths to suit the host.

```text
node tools/ci/source-deployment.ts build ../hardwaretest-kit --commit <commit> --nuget-config /approved/NuGet.Config --instrument-archive /approved/InstrumentComponents.OpenTap.0.4.0-alpha.3.TapPackage --instrument-version 0.4.0-alpha.3 --instrument-sha256 <approved-sha256> --instrument-source <reviewed-cohort-reference>
```

The current preproduction API requires one explicitly approved archive, version, SHA-256 and source/cohort reference. This replaces the former implicit historical alpha.2 pin. Use the shared `instrument-candidate` artifact's `NuGet.Config`, original `nuget/` feed and TAP file together; read the version and digest from its `candidate.json`. Run `python tools/ci/verify_instrument_cohort.py --manifest /approved/candidate.json` before building. The verifier checks the original SDK and five driver archives and the TAP's five exact NuGet assembly payloads.

The tool builds the pinned application's source in a fresh temporary directory. The instrument library itself comes from the approved packages. Its hash is checked at build and when the library is loaded; its version, assembly identities and broker contract must also match. The supplied version, source/cohort reference and digest travel with the kit in `source-build.json`. Qualification of these software artifacts does not establish physical instrument validation.

Keep the local kit's `hardwaretest-release.json`, native archive, `deploy/`, and `source-build.json` together. The lock binds the archive bytes and app version to the source commit. `source-build.json` records the configuration hash and SHA-256 of every restored NuGet archive, including SDK packs. Keep your dependency intake records with the build. The kit is labeled for local deployment and can be reviewed or signed through your organization's distribution process. The kit’s `sdk/` directory is a local NuGet source for `HardwareTest.Deployment` and `HardwareTest.Reporting.Pdf`. The build record includes each package’s SHA-256. [PDF package](../src/HardwareTest.Reporting.Pdf/README.md)

## Build and test a procedure

For a new project, generate the sample workspace and station recipe from the checkout. With an existing test set, keep using its existing recipe.

```text
node tools/ci/source-deployment.ts starter ../my-test-set
node tools/ci/source-deployment.ts station ../hardwaretest-kit ../my-test-set/station-deployment.json ../station-output
```

The output contains `payload/`, the installed `station/`, and `evidence/` if the recipe has a mock scenario. The command performs strict workspace validation and packing offline, verifies the installed files and runs the matching Worker. Open the workspace in the built Authoring application under `station/app/authoring/`. Use the kit's `deploy/HardwareTest.Deploy launch ../station-output/station` command to open Operator (`HardwareTest.Deploy.exe` on Windows).

### Add source projects and approved packages

- For a DUT plugin with a committed NuGet lock, add `--nuget-config /approved/NuGet.Config --build-project path/to/Device.csproj` to the `station` command. Repeat `--build-project` for additional build roots. List the built DLLs and required platform runtime files under `pluginFiles` in the recipe when running a compiled program. The Advanced Procedure is a runnable example. [Advanced Procedure](../examples/AdvancedProcedure/README.md)
- For a workspace that uses OpenTAP plugins, build their `.TapPackage` archives using their own projects and package definitions. Record the approved archive paths, SHA-256 values, and optional RIDs in `workspacePackages`. Include transitive OpenTAP packages and declare dependencies in the workspace manifest. The import checks the package platform and dependency versions and accepts declarative file payloads. Packages that need OS installers or executable installation actions belong in the station installer or image adapter. The same offline home is used to validate and pack, and the approved package payload is staged with the program. [Station recipe](../src/HardwareTest.Deployment/README.md)
- For a workspace that publishes a shell app, populate the approved NuGet cache for its Release graph before packing. Passing its project to `--build-project` keeps the freshly restored cache available to the offline Authoring step. If its publish graph needs additional runtime or reference packs, restore that graph into an approved `NUGET_PACKAGES` cache and call `HardwareTest.Deploy assemble ... --release-lock <kit-lock>` directly with that cache. [Authoring shell inputs](authoring/build-shell-inputs.md)

To edit a package-backed workspace in Authoring, prepare its persistent local home before opening it. From the built Authoring app directory, pass one `--local-package` for each approved archive whose digest you have checked. The CLI uses the workspace's default `.authoring/opentap` folder unless you supply `--opentap-home`.

```text
HardwareTest.Authoring --bootstrap /path/to/workspace --offline --local-package /approved/Device.TapPackage --local-package /approved/DeviceDependency.TapPackage
```

Use `HardwareTest.Deploy artifact` with the generated payload to create a native install kit or a system image. Use a fresh output directory for each attempt. After a failure, the last completed stage remains available for diagnosis. Archive the station receipt and smoke evidence with your approved inputs for repeatable deployment. [Artifact adapters](../starters/test-set/README.md#package-delivery-artifacts)
