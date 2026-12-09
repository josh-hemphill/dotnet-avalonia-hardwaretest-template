# AdvancedProcedure test set

This product source tree uses the HardwareTest checkout that created it. Keep it at `examples/AdvancedProcedure` within that pinned checkout for builds. Commit the three product directories and recipe to your own source control and record the exact HardwareTest commit alongside them. To reproduce the build, use `git worktree add --detach <worktree> <reviewed-commit>` in an approved HardwareTest clone and place the product tree at `<worktree>/examples/AdvancedProcedure`. Keep the checkout's `global.json`, central build properties and NuGet locks. Review changes to the HardwareTest pin together with locked dependencies.

- `Plugin/` owns the simulated DUT transport, switch routes and measurement steps, verdict algorithms and Authoring profile. The platform-matched plugin and its approved runtime dependencies go on the bench.
- `Runner/` builds the initial plan and provides inspection, Authoring workspace preparation and simulator checks. It is a developer and CI tool.
- `Program/` owns the plan, editable station and test tables, prompt diagram, and the versioned Typst report with its nested library. The station recipe lists the runtime assets and plugin files explicitly.

## Seed and inspect the plan

Use the checkout's pinned .NET SDK and approved instrument cohort. These commands assume Linux x64. On Windows substitute `win-x64` and use the matching application kit.

```text
dotnet build Runner/AdvancedProcedure.csproj -c Release -r linux-x64 -p:RestoreLockedMode=true
dotnet Runner/bin/Release/net10.0/linux-x64/AdvancedProcedure.Runner.dll generate-product Program
dotnet Runner/bin/Release/net10.0/linux-x64/AdvancedProcedure.Runner.dll inspect Program/advanced-procedure.TapPlan
```

Run `generate-product` once. It seeds the shallow product exercise with stable step IDs. Choose one editor for the plan structure. To own it in Authoring, commit the imported workspace, preserve the IDs on save and verify the diff before promoting the saved plan. Keep external or generator-owned structure with its existing tool and transfer only the explicitly assigned tables or assets. Generate candidate plans into scratch when testing generator changes.

## Install and check the baseline

Place the matching release lock and native app archive in `release/`. Use the released deployment CLI with the compiled Program and Plugin recipe.

```text
HardwareTest.Deploy assemble station-deployment.json <new-payload>
HardwareTest.Deploy install <new-payload> <baseline-station>
HardwareTest.Deploy verify <baseline-station>
HardwareTest.Deploy smoke <baseline-station> <new-evidence>
```

This smoke expects a passing baseline. Keep the matching station receipt and the completed run. The engineering check `verify-product <baseline-station> <new-evidence>/runs/<run-id>` uses the generated Runner to check the installed chart, fault gates and report replay.

## Edit and compare a measurement

Use the matching Authoring build and the same Runner to open a package-backed workspace. The default bootstrap places the isolated home inside the new workspace. Run the commands from the product directory and use fresh output paths.

```text
dotnet Runner/bin/Release/net10.0/linux-x64/AdvancedProcedure.Runner.dll authoring-workspace Program <workspace>
HardwareTest.Authoring --lock-packages <workspace> --out <lock-directory> --package-folder <workspace>
HardwareTest.Authoring --bootstrap <workspace> --package-lock <lock-directory>/opentap-packages.lock.json
HardwareTest.Authoring <workspace>
```

In Sequence → Data tables → Test configuration, find `diff-response` and set `referenceDelta` to `[0, 0.003] V` in a disposable variant. Bump the test revision, then choose **Review changes → Apply to draft → Save all** and reopen the workspace. Inspect the saved table hash and confirm the case and criterion IDs stayed the same. Validate with `HardwareTest.Authoring --validate <workspace> --strict` and pack with `HardwareTest.Authoring --pack <workspace> --offline --out <new-dist>`. For the compiled recipe, promote the saved plan, sidecar and declared relative assets from the workspace's `plans/` into `Program/` together. Assemble and install again using different payload and station paths. Keep the baseline station as a verified recovery point.

Run `HardwareTest.Deploy launch <edited-station>` to use the installed data and plugin settings. Choose the product program, enter the required DUT and operator details, then run the full plan and confirm both simulated fixture handoffs. Open **Differential and Loaded Analog → Waveform and curve results → Chart** for the measured and golden ladder. In **Results → Waveforms**, choose `diff-response.capture.ladder.measured`, overlay `diff-response.capture.ladder.golden`, then select **Plot options → Shade outside primary point limits → Save waveform PDF**. The edited fixture has out-of-band points while its curve score passes. The separate **Ladder** report deliberately selects that capture and prints the point bounds and independent score from the saved run. It travels with `reports/lib/fixture/ladder.typ` and the run freezes those report assets for regeneration. Retain the original issued report, signed run and attestation when the station uses report signing.

An edited smoke run returns a failure exit code and saves its measured point results and report. If an asset is missing, assembly stops before running the station. Restore the approved input and retry into a fresh output.

For a reviewed native source kit, use the [source deployment instructions](../../docs/source-deployment.md). After building the source kit, run this from the checkout root. The recipe locates the compiled Plugin under its RID-specific output directory.

```text
node tools/ci/source-deployment.ts station <kit> examples/AdvancedProcedure/station-deployment.json <new-output> --nuget-config <approved-config> --build-project examples/AdvancedProcedure/Plugin/HardwareTest.Examples.AdvancedProcedure.csproj
```

This fixture uses simulated I/O. A real station requires site approval for its instruments, fixture, calibration and safety checks.

When adding assets, keep the recipe inventory and the Runner's workspace asset list in sync. The generated Runner knows the worked ladder entry point and its nested library. The compiled deployment recipe can list additional approved program-relative assets.
