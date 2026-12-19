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
