# Configure advanced instrument workflows

## Frequency-dependent spectrum acceptance

In Authoring, open the program's **Spectrum acceptance envelopes** editor. Define the capture metric and amplitude unit, then enter knots and scoring bands. Set **Capture producer step ID** to require that capture when running its step or suite as a selection. Older envelopes without a producer are applied to matching captures published during a selected attempt. A full run requires every declared envelope. A selected capture using a measured frequency input needs its earlier scalar producer in the same selection. Each envelope has its own ID and revision. Advance the revision when changing a definition already used at the station.

To move the envelope, open **Frequency input** and enter a [numeric program session field ID](session-fields-and-reports.md#keep-the-station-fixture-and-dut-separate). For example, set `f_ref` to an integer from 50 to 500 Hz and choose Hz in the binding. Preview checks both the field and the binding. Existing number fields continue to work. To use a measurement, enter the scalar metric key and its producer step ID. Publish one qualifying scalar in the same execution attempt before the spectrum capture. A producer inside a loop must publish in the same loop iteration as the capture. If the producer repeats or publishes several values under the same metric, publish the chosen value once under a unique key. Mark cached, fallback or unverified measurements accordingly. Registered scalar publishers that omit a source column are treated as direct publications from the declared producer. Supply matching units and a permitted input range.

Choose **Frequency mode** to match how the instrument sweep changes. Use **Preview resolved bands** at the extremes of the DUT range before applying the revision. The procedure still configures acquisition. Envelope resolution changes how the captured trace is scored.

- **offset** is the default when `mode` is absent. Each resolved frequency equals `input in Hz × reference multiplier + (authored frequency - anchor Hz) × scale`. The multiplier must be finite and positive and defaults to `1`. Set it to `0.8` to place the anchor at 80% of the input frequency. Maximum sample gap stays fixed in Hz.
- **proportional** follows harmonics. Author knots, band edges and maximum gaps at a positive `anchorHz`. Leave scale at 1 and the reference multiplier blank or 1. Each frequency and gap is multiplied by `input in Hz / anchorHz`. Amplitudes, limits and minimum point counts stay fixed. Invalid units, nonpositive inputs, overflow, underflow or collapsed frequency positions prevent scoring.

For example, add this `frequencyBinding` to an envelope that uses a required integer session field `f_ref` in Hz.

```json
{
  "key": "f_ref",
  "mode": "proportional",
  "unit": "Hz",
  "minimum": 50,
  "maximum": 500,
  "anchorHz": 100
}
```

| Confirmed input | Authored band 196–200 Hz | Authored maximum gap 2 Hz |
| --- | --- | --- |
| 50 Hz | 98–100 Hz | 1 Hz |
| 300 Hz | 588–600 Hz | 6 Hz |

A gap exactly at the resolved maximum is allowed, compared by the decimal numbers as published. A larger gap gives a coverage error. A coordinate calculated as start + index × step can be off in its last digit (3 × 0.1 gives 0.30000000000000004), so round calculated coordinates before publishing them, or leave a small margin in the maximum gap. Publish the original physical coordinates in Hz, including on log-frequency plots. The resolved band and maximum gap appear in the report. The run stores the authored revision and the resolved physical geometry. For a measured input, add `producerStepId` and set `key` to the scalar metric. Its value is converted from the declared Hz, kHz, MHz or GHz before scaling.

**Upgrade and rollback.** Keep existing offsets unchanged by omitting `mode`. Publish a new envelope revision when changing mode. Explicit modes require a matched Authoring, Deployment, Operator and Worker release with `spectrum-frequency-v2` support, Worker protocol 15 and run schema 10 or later. Prepare and replace the entire program folder, including its receipt. Older readers reject the new sidecar member. Preserve the upgraded station data separately when rolling back to a prior matched installation and its programs. Use a compatible reader for the new evidence.

For a qualified point-sample trace, set a maximum mean excursion in dB to integrate the distance outside the limits in physical Hz and divide it by the full band width. Leave the maximum deviation blank to score by mean excursion alone. Set a peak limit or maximum deviation to apply either as an additional gate. Maximum deviation measures distance from the golden curve. With no mean threshold, a maximum deviation is required and every evaluated point must be within the envelope. Publish custom point traces with the `PointSamples` coordinate basis and a frequency coordinate in Hz for acceptance.

For the HP 3585B frequency sweep, select **Score published peak bins** (`scoringBasis: "publishedPeakBins"` in the sidecar). Each limit compares the published peak statistic at its nominal frequency. Require observations bracketing the band and enforce the full neighboring gap at either edge. The minimum point count includes only actual in-band observations. The weighted mean assigns each in-band observation the fraction of the band nearest to it, with boundaries at neighboring midpoints and the declared band edges. The result describes the reported peaks. Certification of a continuous upper mask or lower floor requires evidence of the measured response between nominal positions. Historical deviation-only profiles continue to compare observed peaks at their published frequencies.

Publish scored captures in increasing frequency order. Set a gap limit that accommodates floating-point rounding in the instrument's published grid. A custom OpenTAP `Capture` table can publish `IntervalStart` and `CoordinateEnd` in the coordinate unit, and `Maximum` in the amplitude unit for min/max intervals. For custom `PeakBins`, an end with no start uses the nominal coordinate as the interval start. An explicit interval affects the plot and is checked for overlap. The published-peak score still uses the actual nominal observations and their spacing.

## Review stored evidence

Use **Report plot settings** in Operator Settings to configure the built-in reports. Set a shared plot limit from 0 to 64 across all capture sources. The default is four. Optionally prioritize spectrum acceptance captures and choose log frequency where supported. Each report lists eligible plots and identifies captures omitted by the cap. The golden nominal overlays the exact scored capture when its acceptance evidence identifies the envelope revision. Nominal peaks appear as individual marks at the published frequencies. DC and nonpositive frequencies use a linear axis with an explanation.

An explicit station setting overrides the corresponding [program plot default](session-fields-and-reports.md#set-plot-defaults-for-one-program). Operator saves the resolved policy at run start. Preview, regeneration and signing keep the working revision's plot choices. Changed settings apply to new runs. Issued PDFs remain fixed. For optional axis labels and verdicts see [stored plots](typst-report-chart-generation.md#plot-stored-run-data).

## Script a native GPIB training scenario

Configure the station's `nativeGpibEndpoints` and keep `useMockVisa` enabled. In station settings, supply `nativeGpibSimulation.path` as the absolute station-local transcript file and `nativeGpibSimulation.sha256` as the approved SHA-256 of its exact bytes. For a portable station, put the transcript beside the approved-source project and set the deployment recipe's `nativeGpibSimulation` to an object with `source` and `sha256`. Declare all native routes in `nativeGpibEndpoints`. Assembly copies the digest-verified transcript into the station seed and installation copies that seed into station data. The resulting relative path resolves inside the installed station's data directory.

Declare the expected `nativeGpibSimulationScenario` in the program sidecar. Restart Operator after editing the profile. For a deployment smoke recipe, set `smoke.useApprovedNativeGpibSimulation` to run with the packaged Worker. Smoke verifies the installed profile and transcript against the station receipt.

A version 1 transcript has one script per configured address. The operations include `open`, `write`, `query`, `status`, `clear` and `close`. Requests and replies are base64-encoded bytes, including any configured LF. This script describes a single identity exchange on a route without an appended LF.

```json
{
  "version": 1,
  "scenario": "native-idn",
  "routes": [
    {
      "address": "GPIB0::18::INSTR",
      "operations": [
        { "kind": "open" },
        { "kind": "query", "request": "KklETj8=", "reply": "S0VZU0lHSFQgVEVDSE5PTE9HSUVTLDM0NDYxQSxNWTAwMDAsMS4w" },
        { "kind": "close" }
      ]
    }
  ]
}
```

Run the procedure through the normal Worker. The transcript starts over for each attempt and checks the exact bytes and operation order. A missing script, mismatched command or unconsumed operation stops acceptance. A scripted query can set `waitForSafetyStop` to exercise a blocked simulated transfer. Scripted runs carry the scenario and digest and produce a labeled diagnostic Status report. Operator stores this evidence under `training-runs` so production Operators and older releases continue to read `runs`. Scripted results cannot populate production station health, DUT history, or bench references. An approved simulation profile locks mock VISA and its native routes in Operator Settings. Update the profile and routes together in the station deployment. Custom hardware plugins still require their own simulation and station isolation.

### Use a different script for each program

The [scripted station](../starters/test-set/native-scenarios/station.json) runs a meter identity check and a voltage acceptance test on one inventory of eight GPIB addresses. Each program has its own file, scenario and SHA-256. The [identity script](../starters/test-set/native-scenarios/meter-id.json) uses one meter. The [voltage script](../starters/test-set/native-scenarios/measure-voltage.json) uses two.

For an existing single script, keep `nativeGpibSimulation` and transcript version 1. The limit remains 2,000,000 bytes with 1–10,000 operations on **each** of up to 256 routes. There is no overall operation count limit for v1.

To migrate, use recipe schema 2 and remove `nativeGpibSimulation`. Add a `nativeGpibSimulations` entry for every program. Set `programId` to the exact program ID and `scenario` to the exact `nativeGpibSimulationScenario` in its sidecar. Set `source` to a regular file under the recipe directory and `sha256` to its independently approved SHA-256. Each ID and scenario must be unique even when compared without regard to case. Set `smoke.useApprovedNativeGpibSimulation` to true in each program. Use mock VISA, only mock serial mappings and no physical interface clear. Keep the data directory local to this installation.

Set each transcript's `version` to 2. Its `scenario` must match the approval. List each commissioned address exactly once. Mark idle routes explicitly, for example `{"address":"GPIB247::1::INSTR","unused":true,"operations":[]}`. Any access to that address fails the run. An active route needs a nonempty sequence with all replies consumed and sessions closed. V2 allows 32 MiB (33,554,432 bytes) and 100,000 operations **per file** across up to 256 routes. One route may consume the entire operation budget.

Operator selects the program before starting its Worker. Changing the program or approved script starts a new Worker. A repeated run of the same program restarts its cursors. For a diagnostic such as `Native GPIB 'GPIB247::6::INSTR', operation 2: request byte mismatch.`, compare the second operation on that address against the driver's exact command including line termination. Review and approve any replacement bytes before rebuilding the station.

Use the matching deployment tool, Operator and Worker (protocol 15). Older deployment tools reject the plural recipe or its receipt. A release must confirm each approved digest during validation. Roll back by stopping the Worker and restoring the matching earlier release, recipe, settings and scripts together in a separate installation. Retain training evidence separately.

## Qualify native GPIB safety stop on a bench

Use a dedicated, station-controlled GPIB board for this qualification. Interface clear affects the whole board. In the station recipe or station settings seed, set `enableInterfaceClearOnSafetyStop: true` for every route on that board and `useMockVisa: false` in the seed. Deploy the matching Operator and Worker and restart Operator. The Worker acknowledges the enabled feature at startup.

With a capture blocked in a vendor read, press **Stop run**. The Worker logs the attempted interface clear and whether the VISA call returned. Check that the read unblocks promptly, shutdown and resource release finish in the same Worker, and no late samples appear. Verify the physical safe state independently. If the provider stays blocked, the parent watchdog terminates the Worker after a bounded grace period for the station safety callback. The bench stays reserved while that callback is outstanding. Qualify both paths on each intended driver and board. Keep the station's independent safety interlock in service.

## Stage station endpoints

To configure a native HP 3585B route, enter its actual address in the **HP 3585B preset** section of Operator Settings and stage the preset. Review the new endpoint, qualify the actual instrument for the intended operations, and enter the commissioning assertions separately. Save and restart Operator to apply. Staging a conflicting address leaves the existing row intact.

Under **Station serial ports**, use **Discover serial ports** to list OS-reported addresses without opening a port, or enter a canonical address manually. Add a named mapping for an instrument that opts into the station serial contract. Set baud rate and timeout, then save and restart. The Advanced Procedure example's `SerialDutPort` consumes the mapping when `StationSerialSlot` is set and physical operation has been explicitly authorized in the procedure. The plugin retains its own framing, exchanges and decoder.

To replay a scripted native GPIB plan with a named serial slot, map the slot to an explicit mock address in the approved simulation station. For the Advanced Procedure adapter, use `MOCK::SERIAL`. A custom resource can implement `SupportsMockSerialEndpoint` for addresses its local mock provider recognizes. The Worker checks this capability and any per-run address override before applying the mapping. The simulator restarts its GPIB transcript on every run, and serial exchanges use the resource's mock provider. Physical COM and tty mappings are refused during scripted replay.

A physical serial connection in the example records its ownership before opening a device. An uncertain framing fault or loss of the owning Worker keeps the canonical COM or tty endpoint fenced across restarts. In Operator Settings, open **Station serial fence recovery** and refresh to inspect the endpoint, exact generation, and owner lease. A released lease makes that generation eligible for recovery. Active, unreadable, and legacy fences require the station's recovery authority.

Provision Operator with the approved supervisor certificate fingerprints as comma-separated SHA-256 hashes of the signer certificates in `HARDWARETEST_SERIAL_RECOVERY_CERT_SHA256`. Apply the station's qualified peer-boundary procedure, accounting for cable changes, port renumbering and remapping. Select the released fence, confirm that procedure, enter a reason, and sign with an approved physical supervisor badge. Operator saves a signed authorization receipt in `serial-recovery-audit` under its station data directory before clearing the fence. If marker removal fails, Operator reports the error and the fence continues to block the port. Restart Operator after successful clearance to retire any in-memory ownership record.

## Diagnose an unresponsive Worker after a stop

Deploy Operator and Worker together and restart Operator after updating them. Startup requires version 15 of the private Worker protocol (verified execution scope, station I/O timeouts, explicit skips, saved slot assignments on each plan load, native GPIB scenario acknowledgement, a dedicated commissioning request, explicit spectrum frequency modes, guarded readouts, timed waits and the instrument command record) and confirmation of the isolated stop watchdog. If either check fails, verify that the deployed Worker executable and Operator came from the same build. For rollback, drain active runs and restore the previous pair and its [matching station configuration](station-transport-and-acceptance.md#set-a-transfer-timeout) together. Slot assignments use the existing plan and station file formats.

See [electrical shutdown recovery](electrical-shutdown-recovery.md) for the inspection checklist and the limits of the worker shutdown simulation.

Before accepting each run the Worker reserves one background thread to enforce the exit deadline independently of device calls. The thread waits until Stop or completion. If the Worker cannot start it, the run is refused before dispatch. Check available memory and process thread limits, then restart Operator before trying again.

When an operator declines a physical intervention or a progress callback fails during execution, the Worker can start cancellation without a button press. It now asks Operator to arm the same watchdog used by **Stop run**, even while a progress handler is blocked. A repeated stop joins the earliest deadline for that execution. The watchdog uses the client's effective timeout (normally eight seconds). At expiry Operator allows up to one second to check for completed execution and up to four seconds for the station safety callback before forced termination. Completed execution can still be waiting for a progress acknowledgement. Keep callbacks short and return from them promptly.

When a run hits an [execution resource limit](execution-resource-limits.md), the host normally runs enabled, bounded cleanup steps that have yet to start. Only the isolated Worker test fixture enrolls simulated supplies for automatic shutdown. With owners enrolled, the Worker uses its reserved shutdown operations and skips independent cleanup. The run still ends in `Error` after successful shutdown.

Even after normal plan completion, the Worker starts the same watchdog for enrolled supplies before waiting for outstanding transfers to drain. The kill timeout runs from that point or from an earlier stop. To clear the duty, the Worker must confirm the timer, drain transfers, verify shutdown and release all owners within half that timeout, capped at four seconds. A stalled release can outlast this window and trigger forced termination.

When Operator cannot start a dedicated thread for a custom station safety callback, it queues the callback on the thread pool after submitting Stop. The same grace period applies. The station stays reserved until the callback returns, even if the Worker has already exited. A warning after the callback identifies this fallback. Check the station’s memory and thread limits before resuming.

On RPC connection loss, Operator commits one host safety attempt for the exact Worker generation and dispatches it before checking child exit or stopping that child. Watchdog expiry, Safety Stop, connection loss and disposal join that generation-owned attempt, and the station remains reserved until its callback completes. This is a dispatch guarantee, not evidence that physical outputs reached a safe state; continue to follow the bench verification and recovery procedure below.

If an active Worker cannot confirm the parent timer within 250 ms, it has no confirmed shutdown budget. The isolated executable independently enforces a final exit deadline at the stop timeout plus the probe and safety grace, even after a lost reply or parent failure. Operator sends the original timer start with Stop and Safety Stop so time spent delivering the request counts against that deadline. In-process hosts never terminate their process this way.

**Treat hardware state as unknown after a forced exit.** No new shutdown commands or interface clears are issued by this handshake. Keep the independent interlock in service, verify power, relay and serial state at the bench, and resolve any pending restoration notices and serial fences before resuming. A cancelled run or a restarted Worker cannot establish safe output state.

After a forced exit, open the saved attempt in **Results → Measurements** and check for **Partial diagnostics**. Use **Status** for the error and retain the crash dossier separately. The [recovery guide](adapting.md#recover-progress-after-worker-loss) explains missing batches, disk warnings, schema compatibility and the limits of replay. Use a fresh run for qualification.
