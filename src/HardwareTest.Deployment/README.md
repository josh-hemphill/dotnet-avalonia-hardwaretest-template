# HardwareTest.Deployment

The SDK assembles a verified platform release and its test programs, installs the staged payload into a fresh directory, and runs the release's matching Worker with a simulation recipe. Installer and system-image builders consume the same staged payload.

Use `StationDeployment` in an application that needs to extend the release CLI. Operator, Authoring, and the Worker come from the pinned platform archive. Pass a locally built kit lock to `AssembleFromLocalReleaseAsync` or `assemble … --release-lock <lock>` to use the archive beside that lock. [Build and deploy from source](../../docs/source-deployment.md)

## C# entry points

```csharp
using HardwareTest.Deployment;

var deployment = new StationDeployment("station-deployment.json");
await deployment.AssembleAsync("station-payload", cancellationToken);
await StationDeployment.InstallAsync("station-payload", "station", cancellationToken);
// Administrator provisioning activates machine policy v1 for this installation.
await StationDeployment.LaunchAsync("station", cancellationToken);
var evidence = await StationDeployment.SmokeAsync("station", "evidence", cancellationToken);
```

A custom runner can inspect the smoke receipt and the full `run.json` and apply its own acceptance checks. Tooling that creates an installer or system image can call `BuildArtifactAsync`. To reverify a supplied artifact, call `VerifyArtifactAsync` with a SHA-256 obtained from an authenticated channel outside the artifact directory; the colocated receipt is not an approval source. Adapter commands receive the same staged payload that `InstallAsync` consumes. The CLI calls these SDK entry points too.

`LaunchAsync` is production-only: it requires authenticated [machine policy v1](../../docs/machine-policy-v1.md) in the fixed platform machine directory. The policy and its independent release evidence must select the canonical installation and exact Operator/Worker pair. Launch strips ambient `HARDWARETEST_*` settings and supplies only the verified installed plugin directories. Provision policy and evidence atomically after install. To [restore an earlier release](#machine-policy-v1-migration-and-rollback), publish a new, higher policy generation for the restored files.

The SDK package is available as `HardwareTest.Deployment.<version>.nupkg` alongside the matching GitHub Release. Use an approved NuGet feed or a local package source that contains the verified package. The package targets .NET 10 and deploys applications from the native release archive. The prebuilt release CLI runs directly on Windows or Linux x64.

## Recipe contract

Use `schemaVersion` 1 for the original single-program recipe or 2 for an ordered list of programs. `releaseLock` points at the `hardwaretest-release.json` supplied with the starter. Put the pinned release archive under `archiveDirectory`. Paths are relative to the recipe, and absolute input paths are also supported for CI.

### Scripted native GPIB profiles

To replay different scenarios on one mock station, use [the two-digest recipe](../../starters/test-set/native-scenarios/station.json). Schema 2 accepts either the legacy `nativeGpibSimulation` or `nativeGpibSimulations` with one unique program ID, scenario and digest per program. The plural form requires a relative source file inside the recipe directory and explicit scripted smoke for every program. Use a matched kit that confirms native GPIB v2 during validation and Worker protocol 15 during startup.

Assembly writes a version 2 map under the existing `nativeGpibSimulation` settings key and stores each transcript as `native-gpib-<lowercase sha256>.json` in the seed. The per-program receipt records `simulation.programId`, `scenario` and `sha256`. Verification checks the inventory and installed scripts. Smoke checks the installed settings against the seed and retains a copy of the selected input beside isolated training evidence. A failed program keeps its saved run ID and simulation details in the batch receipt only when its child receipt matches the approved program, scenario and digest. [Limits, idle routes and diagnostics](../../docs/advanced-instrument-workflows.md#use-a-different-script-for-each-program)

### Several programs in one installation

Keep the UTF-8 recipe and the generated station receipt within 4 MiB each, including whitespace. A v2 inventory takes 1 to 4096 programs. Assembly prepares a fresh validation image for each workspace build and each inspection. Measure build time and scratch space on your actual program set before choosing a batch size. Leave room for plan paths, digests, file listings and smoke settings in the receipt. The installer and runtime enforce the receipt limit independently. If assembly exceeds it, trim the inputs or split the inventory, then assemble again into a new directory.

The [paired starter](../../starters/test-set/station-pair.json) uses a compiled check and a saved Authoring workspace. The two selections share a release, native architecture, plugin files, serial and GPIB mappings, station settings, report assets and artifact adapters. Program order determines smoke order. Operator still lets the technician choose the program.

```json
{
  "schemaVersion": 2,
  "releaseLock": "hardwaretest-release.json",
  "archiveDirectory": "release",
  "programs": [
    {
      "id": "bench-check",
      "programDirectory": "bench",
      "smoke": { "dutSerial": "", "sessionFields": { "fixtureId": "DEMO-FIXTURE-01" } }
    },
    {
      "id": "starter-voltage",
      "workspace": "paired-workspace",
      "smoke": {
        "dutSerial": "DEMO-DUT-01",
        "confirmPrompts": true,
        "responses": [
          { "stepId": "841b4681-e5b2-4200-90cf-c0684de0aedd", "values": { "fixtureId": "DEMO-FIXTURE-01" } }
        ]
      }
    }
  ]
}
```

Each entry needs a distinct ID, one source and its own `smoke` object. Use ASCII letters, digits, hyphens or underscores. IDs differing only by case collide. Avoid factory IDs and Windows device names. Move v1 `programId` to each entry as `id`. Move the source, assets, package pins and smoke settings into that entry. A v2 document rejects legacy program fields at the root, even when empty. For a source-built product keep the same pinned `productPlugin` directory and assembly at the root across program IDs.

Assembly checks every staged plan and its settings, handoff, dependencies and catalog resolution before publishing. A conflicting shared file stops the whole build. The v2 receipt records the ordered `programs` with each plan path, smoke expectations and approved plan, sidecar and handoff digests. Use `receipt.Programs` for either schema. The legacy C# properties describe the first program. V1 retains its single-program JSON layout. For physical deployments the existing machine policy must match the complete receipt and every approved program pair.

`SmokeAsync` runs all entries. To select a subset, call `SmokeProgramsAsync(installation, evidenceDirectory, ["starter-voltage"], cancellationToken)` or supply IDs after the evidence directory in the CLI. Unknown and repeated IDs fail before a run. The v2 `smoke-receipt.json` records each outcome in recipe order, including omissions. Each selected program gets its own evidence folder under its ID. The empty `.smoke` file marks the directory as claimed. Choose a new directory for each run. Any failed program fails the batch. Totals and report paths include only passing programs. If either sample or row count would exceed 2,147,483,647, the batch records that program as failed and continues with the others. V1 keeps its original flat evidence layout.

The batch receipt has `schemaVersion` 2 and a `batchId`. A successful subset returns `Partial` with a zero command exit code. Require `complete` and `result` equal to `Passed` to confirm a successful full batch. A program failure gives the batch a `Failed` result even if every program ran. Use the individual program's `runId`, when available, to locate its saved run. The totals cover passing programs.

For a product Runner, use `StationDeployment.ReadPrograms(recipePath).Programs` and select the expected `ProgramId` before calling `StationProductPluginFiles.Capture`. The reader normalizes both recipe versions. Each returned input carries the shared plugin inventory. The generated Runner requires its own product program in the list, in any position.

### Program sources and station settings

Choose one program source. An Authoring `workspace` uses the saved programs and local package requirements through the released `--bootstrap` and strict `--pack` workflows. Use a build host with the repository SDK and the shared framework required by OpenTAP so `dotnet` can create and install the program package. Set `authoringHome` when the workspace needs dependencies from a prepared OpenTAP home. A compiled `programDirectory` supplies `<id>.TapPlan`, its `.program.json` sidecar, and files explicitly listed in `programAssets`. Asset paths are relative to the program and retain their subdirectories. For source-built plugin output, `pluginFiles` lists each source and its destination under the deployed data directory's `plugins/` folder. A `rid` selects platform-specific entries. `stationSettings` can supply a versioned `settings.json` seed. Keep credentials and per-station commissioning records in the site's provisioning system. If the seed turns on `enableOsEventSink`, have an administrator [register the event source](../../docs/adapting.md#configuration-reference) (**System log**) when the station is set up.

Set `nativeGpibEndpoints` to a list of typed native GPIB routes in the recipe. Each route takes a canonical `address`, optional `ioTimeoutMilliseconds`, `maxMessageBytes`, `appendLineFeed` and `requireTrailingLineFeed`, and optional `driverId`, `channels`, `outputs` and `commissioning` defaults. Assembly verifies address uniqueness and message bounds, then writes the list to the installed station settings. With `stationSettings`, the list replaces that field in the seed. Omit it to inherit the seed's list, or use `[]` to clear it. For a registered device, `{"address":"GPIB0::7::INSTR","ioTimeoutMilliseconds":30000}` sets a 30-second transfer budget while the plan supplies the driver. Use 100 through 120000 whole milliseconds. Omit the field to use the plan value or the 5000 ms fallback. Explicit station and plan values must match.

Assembly and verification require the pinned archive to list `native-gpib-io-timeout-v1` in its `station-capabilities.json` whenever an effective station route sets `ioTimeoutMilliseconds`. This includes values inherited from saved settings and an explicit 5000 ms. Older archives can still use routes with omitted or null timeouts. Keep each release with its own settings and matching Worker for rollback.

For HP 3585B, the optional `sweepTimeoutMilliseconds` and `ungatedZeroSpanNormalModeConfirmed` fields are station defaults. A specified sweep timeout ranges from 1 to 600,000 whole milliseconds. Omitting the confirmation leaves it unspecified, and `false` records an explicit denial. Physical stations also need `useMockVisa` set to `false` in their settings seed. [Station transport configuration](../../docs/station-transport-and-acceptance.md)

For physical safety-stop qualification on a dedicated GPIB board, set `enableInterfaceClearOnSafetyStop` consistently across the board's routes. [Bench qualification procedure](../../docs/advanced-instrument-workflows.md#qualify-native-gpib-safety-stop-on-a-bench)

Use `serialEndpoints` to supply each logical `slot`, physical `address`, `baudRate` and `timeoutMilliseconds` in the recipe. An omitted list inherits the seed's mappings. An empty list clears them. Assembly checks that the program's enabled serial resources resolve to the staged mappings. Automated smoke execution uses a simulation plan with mock endpoints. [Operator settings and recovery](../../docs/advanced-instrument-workflows.md)

To set only the capture plot cap in a v1 or v2 recipe, omit `reportPlotPolicy` and add `"stationSettings": "station-settings.json"` at the recipe root. Save this seed beside the recipe in `station-settings.json`.

```json
{ "schemaVersion": 1, "reportTypedPlotCap": 2 }
```

Each program keeps its own [plot defaults](../../docs/session-fields-and-reports.md#set-plot-defaults-for-one-program) for embedding, log frequency and acceptance priority. Omit a seed key to inherit it. An explicit value wins even when it matches the built-in default. The cap accepts integers from 0 through 64.

Use the recipe's `reportPlotPolicy` object to replace all four station settings together. Even `"reportPlotPolicy": { "typedCap": 2 }` sets `embedPlots` to `true`, `logFrequency` to `false` and `prioritizeAcceptance` to `false`. An omitted `typedCap` in that object defaults to 4. A null field is invalid. Ship a matching Operator for programs that require `report-plots-v1`, including when combined with reference acceptance.

For a station-provided Typst template, put the files under `reports/` beside the recipe. List each file relative to that directory in `reportAssets` and map each requested kind to its entry point in the `reportTemplates` object of the `stationSettings` seed. Program-scoped templates travel through `programAssets`. A smoke run supplies custom Operator inputs through `smoke.sessionFields`. [Session fields and reports](../../docs/session-fields-and-reports.md)


The `smoke` record, optional in v1, sets the DUT, mock slot overrides, timeout, required CSV tables, and report kinds. `confirmPrompts` applies only to normal and Caution prompts without fields. List other `responses` in order. For Safety, even without fields, pin the producer and severity explicitly, for example `{"stepId":"d2a08242-6731-14bf-17eb-ba873abad0fb","acknowledgeSeverity":"Safety","values":{}}`. An unexpected prompt stops the mock run. Provide required field values in `values`. Mock VISA does not simulate a plugin's direct protocol access. Use a simulated fixture and isolate physical I/O for automated package qualification.

Use `verify` to check the staged application and seed inventory, executable permissions on Linux, and deployed plugin files. OpenTAP writes its runtime session logs beside the application. Verification allows those diagnostics, and fresh installs copy only the recorded payload files. Full station qualification still includes physical driver checks, instrument discovery, calibration, and golden references. The separately supported **Offline bench bundle** path uses its own exact release and package lock for a site deploying a prepared Authoring bundle.

### Installed programs and smoke inputs

Use a unique custom program ID. Assembly stages the selected plan and its sidecar together in the Operator catalog. For a packed workspace, the program archive must match the package name and version in Authoring’s ship manifest. It must contain the requested plan and its adjacent sidecar. A plugin cannot supply a missing plan. Nested asset paths are preserved. For a compiled directory, an existing adjacent `bench-program.json` is included automatically. Keep that receipt with its original files, or export a new set after editing. A stale receipt stops assembly. When the source has no receipt, assembly creates one for the exact staged bytes.

Use the matching Operator release. Validation and smoke resolve the installed ID through the Operator catalog and check the selected path, both file hashes and the required Operator capability. Legacy loose plans directly under `Programs` remain supported.

### Machine policy v1 migration and rollback

Physical execution additionally requires an administrator-provisioned `policy.json` at `/etc/hardwaretest` on Linux, `/Library/Application Support/HardwareTest` on macOS, or the known `ProgramData/HardwareTest` folder on Windows. Use the existing station policy v1 envelope. Add a `physicalAdmission` section with its own schemaVersion 1, matching generation, stationId, production stationMode, canonical Operator binary directory as installationDirectory, backend, relative modulePath and moduleSha256, current ECDSA feedback signers, and each approved installation-relative plan with its plan and sidecar hashes. Match the applicable stationReceiptSha256 or offlineLockSha256 to an independently approved pin under packages. Operator and Worker validate their installed binaries against the same authenticated release evidence before using this section. A missing, inconsistent or stale section disables physical operation. The managed module must expose exactly one public parameterless `IPhysicalRunInterlockFactory` whose backend matches policy; mock-only stations do not load it. Policy pins exactly one independent `station-receipt.json` or offline lock digest. Settings, recipe seeds, command-line options, environment variables, kit files, and user data cannot supply this authority.

Migrate by installing and verifying the complete release first, provisioning the interlock module and protected policy from an elevated site tool, then restarting Operator so Operator and Worker independently resolve the same policy generation. On Unix, the policy, artifacts, and ancestors must be root-owned without group/other write access; on Windows they must be Administrator/SYSTEM-owned with protected ACLs and no unprivileged write, rename, or delete grant. Do not use links or multiple approvals for one program. Retire the prior signer and policy only after the replacement station reports matched recovery feedback.

Rollback is a complete, administrator-owned release operation: restore the prior application with its original receipt or offline lock and exact program pair, publish a new higher policy generation that pins those restored bytes and current signer, and restart both processes. Never copy only an old plan, sidecar, module, policy, or mutable settings file. If terminal shutdown or recovery feedback is absent, leave physical enable disabled and the station unavailable until independent recovery is confirmed.

The `smoke` object uses the selected program's Operator session rules. Supply required built-in values as `dutSerial`, `dutPartNumber` and `dutRevision`. The default serial is `SMOKE`. Set `"dutSerial": ""` to exercise a serial-free station health program. Send custom fields as strings under `sessionFields`. A mock operator named `Deployment smoke test` satisfies the operator name requirement. This identity provides no physical badge or signing evidence.

```json
{
  "smoke": {
    "dutSerial": "S06",
    "dutPartNumber": "P06",
    "dutRevision": "B",
    "sessionFields": { "jobOrderNumber": "00042" }
  }
}
```

For a program with [version 2 session fields](../../docs/session-fields-and-reports.md#keep-the-station-fixture-and-dut-separate), keep the same string map in the smoke recipe. For example, use `"sessionFields": { "fixtureId": "FX-007", "workOrder": "WO-00042", "f_ref": "250" }`. Omit optional station and lot values when they do not apply. The real DUT serial belongs in `dutSerial`. Smoke confirmation converts the integer to a JSON number and rejects out-of-range or incorrectly formatted entries before execution.

Use matching Deployment, Authoring and Operator/Worker builds for version 2. A receipt with `session-fields-v2` (or `bench-references-v1+session-fields-v2` for a reference program) is required for the staged pair. An existing receipt with a different capability stops assembly. Prepare the program again to upgrade. Existing basic arrays and their receipts remain valid.

Programs with [explicit spectrum frequency modes](../../docs/advanced-instrument-workflows.md#frequency-dependent-spectrum-acceptance) require `spectrum-frequency-v2`. This feature comes last in a combined receipt, for example `bench-references-v1+report-plots-v1+session-fields-v2+spectrum-frequency-v2`. An omitted mode keeps the original offset calculation and needs no new capability. Deploy a matched release with Worker protocol 15 and run schema 10 or later. Rebuild the complete folder and run smoke with a valid reference before deployment.

### Approved OpenTAP dependencies

Generate a lock with `HardwareTest.Authoring --lock-packages`, then add the path for each platform you build. Keep each lock beside its generated `packages/` directory. Deployment selects the lock for the build host's RID, verifies the package names, versions, and archive checksums, and imports the packages into a fresh offline Authoring home. [Prepare an OpenTAP package lock](../../docs/source-deployment.md#prepare-an-opentap-package-lock)

```json
"workspacePackageLocks": {
  "linux-x64": "opentap/linux-x64/opentap-packages.lock.json",
  "win-x64": "opentap/win-x64/opentap-packages.lock.json"
}
```

Existing recipes can continue to use `workspacePackages` entries such as `{ "source": "packages/Device.TapPackage", "sha256": "<64 hex characters>", "rid": "linux-x64" }`. Omit `rid` for a package shared by both platforms and include any transitive packages. Specify one of `workspacePackageLocks`, `workspacePackages`, or `authoringHome` for an Authoring workspace. Use `pluginFiles` for DLLs and runtime dependencies built for a compiled program.
