# HardwareTest test-set starter

Keep the test workspace, procedure tables, and optional DUT plugin source in this repository. A release starter includes `hardwaretest-release.json` with the exact HardwareTest release and SHA-256 for each supported app archive. A starter generated from source uses the archive and lock you build locally. [Build and deploy from source](https://github.com/josh-hemphill/dotnet-avalonia-hardwaretest-template/blob/latest/docs/source-deployment.md)

## Get the matching apps

Find this starter and the matching app archive in [HardwareTest Releases](https://github.com/josh-hemphill/dotnet-avalonia-hardwaretest-template/releases). Choose Windows x64 or Linux x64. Review and agree to the [IVI Foundation VISA terms](https://www.nuget.org/packages/IviFoundation.Visa/8.0.2/License) before downloading or running the workflow that downloads an application archive. Compare the archive SHA-256 with the corresponding entry in `hardwaretest-release.json` before extracting it. On Linux use `tar -xf` to preserve executable permissions. Keep the extracted app tree together. Operator is at its root and Authoring is in `authoring/`.

## Run your first test

1. Open the starter's `workspace/` in Authoring. Go to **Environment → Prepare environment**, then **Validate saved plans**. Preview the sample or edit its threshold and **Save and check draft**.
2. With the Operator idle, use **Build → Prepare bench files** and select the extracted Operator's `Programs/` folder. Keep the generated files together and reload programs in Operator.
3. Use a separate station data directory with Mock VISA enabled. On Linux from the app folder, run `HARDWARETEST_USE_MOCK_VISA=true ./HardwareTest --data-directory /absolute/path/to/station-data`. On Windows PowerShell set `$env:HARDWARETEST_USE_MOCK_VISA = "true"` before launching `HardwareTest.exe --data-directory C:\path\to\station-data`.
4. Select **Starter Voltage Test (Demo)**, confirm the demo DUT and technician, and run the program. Open Results and export evidence for that run.

Create your own plan or edit the sample in Authoring. Give your test-set package a distinct name and version before shipping it. Commit the workspace source and the assets its plans read. Keep generated output and production station data outside the test-set source.

## Build and deploy

The included Linux GitHub Actions workflow downloads the pinned app archive, checks its digest and build identity, prepares an isolated OpenTAP home, validates saved plans, and creates a program `.TapPackage`. Run the same operations with Authoring's `--bootstrap`, `--validate --strict`, and `--pack` CLI. Packing uses the .NET SDK pinned in `global.json`.

Build optional DUT plugins separately and import the approved TapPackage into Authoring's **Environment** before validating. On a real bench install the matching plugin packages, stage the plan with its sidecar and required assets, and qualify the station with its physical hardware. Use the full program package or qualified staging for table-backed plans. [Offline bench delivery](https://github.com/josh-hemphill/dotnet-avalonia-hardwaretest-template/blob/latest/docs/offline-bench-delivery.md)

### Assemble a station

Put the pinned platform archive in `release/`. Invoke `HardwareTest.Deploy` from the extracted release's `tooling/deploy/` directory (`HardwareTest.Deploy.exe` on Windows). Run the commands below from the starter root. `assemble` uses the saved workspace named by `station-deployment.json`.

```text
HardwareTest.Deploy assemble station-deployment.json ../station-payload
HardwareTest.Deploy install ../station-payload ../station
HardwareTest.Deploy smoke ../station ../station-evidence
HardwareTest.Deploy launch ../station
```

Use fresh output directories. `launch` opens Operator with that station's data and plugin paths. Qualify the production station separately. The simulated run writes its evidence in the separate directory you supplied.

### Install the two-program simulation

The [paired recipe](station-pair.json) combines the compiled `bench-check` simulation in `bench/` and the separate `starter-voltage` Authoring project in `paired-workspace/`. It leaves the original `workspace/` and single-program recipe unchanged. Prepare the approved build host and workspace package inputs before assembly. Use a fresh installation and a dedicated simulation data directory. Both smoke and launch of installed apps require the administrator's matching machine policy and release evidence.

```text
HardwareTest.Deploy assemble station-pair.json ../pair-payload
HardwareTest.Deploy install ../pair-payload ../pair-station
HardwareTest.Deploy verify ../pair-station
```

After the site provisions that installation, run the whole smoke suite or select a program by ID.

```text
HardwareTest.Deploy smoke ../pair-station ../pair-evidence
HardwareTest.Deploy smoke ../pair-station ../dut-evidence starter-voltage
```

Read the batch `smoke-receipt.json` in each evidence directory. Check `schemaVersion` is 2 and use `batchId` to identify the batch. In the first example, two successful runs produce `complete: true` and `result: "Passed"`. In the second, `bench-check` is `Omitted`. A successful subset exits zero with `complete: false` and `result: "Partial"`. Any selected failure produces `Failed` and a nonzero exit. `complete` only tells you whether every program was selected.

Read `programs` in recipe order. Each selected program writes evidence under its ID. Its `runId`, when available, identifies the individual run. A timeout or early failure can leave it empty. The batch records a short error for each failure and totals only passing programs. Single-program v1 receipts and individual child receipts keep the original flat format. Smoke uses mock transports and creates no station qualification.

### Qualify a profile in Operator

The example uses a four-hour blocking gate and the shared profile `starter-demo`. The profile associates a check with the programs that use its result. It does not identify a DUT or a fixture. Choose each program's inputs in its sidecar. The optional `fixtureId` is an example of a separate string in `sessionFields`. Remove it or define other fields to fit your procedure. Update the corresponding smoke inputs when changing those definitions.

1. Keep Mock VISA enabled for the supplied plans. Run **Bench check (simulation)** in Operator with an identified simulated reference DUT. Interactive file-based programs require a DUT serial and operator name, even when the sidecar permits an empty serial in smoke. Use the separate fixture field for fixture identity. Never substitute a station or fixture ID for a DUT serial. The built-in **Station Health (Demo)** supports serial-free training under the `default` profile.
2. After the full check passes, choose **Gated voltage test (simulation)**. Start a new session for the DUT and enter its own serial. Missing, failed, expired or mismatched health blocks the ordinary run. Repeat the check to refresh it. Training records stay separate from production.
3. For a real installation, replace both demos with approved procedures and qualify the actual hardware under the intended profile before the first DUT. Keep the gate and age settings appropriate for that procedure. A program without a DUT cannot use the current external physical execution path.

### Replace a single-program station

Keep the old release, its receipt, site data and approval evidence together. Assemble and verify the new payload in a separate directory. Install it into a fresh location, provision the matching policy and run the initial checks there. Switch over only after the assigned programs appear and qualification succeeds. Retain previous history and unresolved recovery records under the site's migration procedure. Roll back the complete release and its evidence with a fresh policy generation. [Machine policy and rollback](https://github.com/josh-hemphill/dotnet-avalonia-hardwaretest-template/blob/latest/src/HardwareTest.Deployment/README.md#machine-policy-v1-migration-and-rollback)

### Package delivery artifacts

The recipe also contains two explicit build and verification adapters. Use the matching host platform and install the adapter's prerequisites.

| Artifact | Command | Verification |
| --- | --- | --- |
| Windows unattended install kit | `HardwareTest.Deploy artifact station-deployment.json windows-install-kit ../station-payload ../windows-kit` | Unpacks the ZIP into an isolated directory, runs `Install-Station.ps1 -Destination <new-folder>`, then smoke-tests the freshly installed station. Use an existing Windows VM if the installer needs a clean machine. |
| Linux bootable system image | `HardwareTest.Deploy artifact station-deployment.json linux-system-image ../station-payload ../linux-image` | Copies the image, boots the copy in QEMU with networking disabled, installs on first boot and checks for a successful Worker smoke test. |

The Windows example uses PowerShell and packages the payload and an unattended installer script together. Extract it and run `Install-Station.ps1` with a new destination on the target. Site packaging can substitute a signed MSI or another installer at the same build and verification entry points.

The Linux example takes a prepared Linux x64 QCOW2 image with systemd, BIOS boot, a working serial console at `ttyS0`, and the app's OS prerequisites already installed. Set `HT_STATION_BASE_IMAGE` to its path and `HT_STATION_BASE_SHA256` to its verified SHA-256. The build host needs `qemu-img`, `qemu-system-x86_64`, `virt-customize` from libguestfs, and `jq`. The output image installs the payload on first boot. The verification marker and evidence are scoped to the verification copy. `HT_STATION_BOOT_TIMEOUT` can extend the default 300-second boot limit.

An adapter's two commands run from the recipe folder. `{payload}` identifies the verified payload, `{artifact}` identifies the expected output file, and `{work}` identifies the fresh build directory. Pass arguments as an array. The verification command should inspect or install the artifact it receives and return a nonzero exit code on failure. The output includes a receipt with the artifact and station inventory hashes, plus the adapter logs. [Deployment SDK and recipe](https://github.com/josh-hemphill/dotnet-avalonia-hardwaretest-template/blob/latest/src/HardwareTest.Deployment/README.md)

Use `HardwareTest.Deploy verify-artifact station-deployment.json <name> <payload> <artifact-directory> <approved-sha256>` to re-run verification against an existing artifact. Obtain the approved digest from an authenticated build or release channel outside the artifact directory; never copy it from the colocated artifact receipt.

### Replay the same station with two approved GPIB scripts

[The scripted station recipe](native-scenarios/station.json) includes eight native routes and a separate SHA-256 per program. Use the same assembly, installation, provisioning and smoke steps as the paired example with this recipe and fresh output directories. Supply the matching release lock beside the archive with `--release-lock`. Keep the two plans, sidecars and scripts together under `native-scenarios`.

The mock smoke request for the first program checks the identity meter with an empty DUT serial. The second checks identity and measures −0.1 V with a different meter. Interactive file-based runs still require the operator name and an identified DUT or simulated reference DUT. Keep station and fixture identifiers separate from the DUT serial. If a procedure needs those inputs, declare its own session fields in the sidecar and supply corresponding smoke values. Each script explicitly marks the remaining routes unused. Review each program's status PDF under `training-runs` in its smoke folder. These mock runs cannot qualify the production bench.
