# Configure advanced instrument workflows

## Frequency-dependent spectrum acceptance

In Authoring, open the program's **Spectrum acceptance envelopes** editor. Define the capture metric and amplitude unit, then enter knots and scoring bands. Each envelope has its own ID and revision. Advance the revision when changing a definition already used at the station.

To move the envelope, open **Frequency input** and enter a numeric program session field ID. To use a measurement, enter the scalar metric key and its producer step ID. Publish one qualifying scalar in the same execution attempt before the spectrum capture. A producer inside a loop must publish in the same loop iteration as the capture. If the producer repeats or publishes several values under the same metric, publish the chosen value once under a unique key. Mark cached, fallback or unverified measurements accordingly. Registered scalar publishers that omit a source column are treated as direct publications from the declared producer. Supply matching units and a permitted input range.

The resolved frequency is the input converted to Hz plus `(authored frequency - anchor Hz) × scale`. The same transform applies to knots and band edges. Maximum sample gap stays in physical Hz. Use **Preview resolved bands** with a representative input before applying the revision. If the value controls the instrument sweep, the procedure must use it to configure acquisition before sending the instrument command. Envelope resolution applies to acceptance after capture.

Each band defaults to strict per-point limits. For a qualified point-sample trace, set a maximum mean excursion in dB. The evaluator integrates the distance outside the limits and divides by the full band width, including in-range points. You can also set a peak cap alongside the mean. The golden deviation limit remains independent. Publish custom point traces with the `PointSamples` coordinate basis. Interval maxima and unknown representations keep their existing strict policy.

## Review stored evidence

Use **Report plot settings** in Operator Settings to configure the built-in reports. The default limit is four typed plots and four legacy plots. Set a typed limit from 0 to 64, optionally prioritize spectrum acceptance captures, and choose log frequency where supported. Each report lists eligible plots and identifies captures omitted by the cap. The golden nominal overlays the exact scored capture when its acceptance evidence identifies the envelope revision. DC and incompatible coordinates use linear frequency with an explanation.

A newly generated working draft captures the current station plot policy. Preview and signing of that draft use its captured policy. Issued PDFs remain fixed. Regenerate a working draft to use a changed station policy. Station custom templates can keep using the existing Typst helpers.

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

Run the procedure through the normal Worker. The transcript starts over for each attempt and checks the exact bytes and operation order. A missing script, mismatched command or unconsumed operation stops acceptance. A scripted query can set `waitForSafetyStop` to exercise a blocked simulated transfer. Scripted runs carry the scenario and digest and produce a labeled diagnostic Status report. Operator stores this evidence under `training-runs` so production Operators and older releases continue to read `runs`. Scripted results cannot populate production station health, DUT history, or bench references. An approved simulation profile locks mock VISA and its native routes in Operator Settings. Update the profile and routes together in the station deployment. Custom hardware plugins still require their own simulation and station isolation. Physical GPIB abort remains subject to vendor capability and bench qualification.

## Stage station endpoints

To configure a native HP 3585B route, enter its actual address in the **HP 3585B preset** section of Operator Settings and stage the preset. Review the new endpoint, qualify the actual instrument for the intended operations, and enter the commissioning assertions separately. Save and restart Operator to apply. Staging a conflicting address leaves the existing row intact.

Under **Station serial ports**, use **Discover serial ports** to list OS-reported addresses without opening a port, or enter a canonical address manually. Add a named mapping for an instrument that opts into the station serial contract. Set baud rate and timeout, then save and restart. The Advanced Procedure example's `SerialDutPort` consumes the mapping when `StationSerialSlot` is set and physical operation has been explicitly authorized in the procedure. The plugin retains its own framing, exchanges and decoder.

A physical serial connection in the example that runs through the station host records its exact ownership before it can open a physical device. An uncertain framing fault or loss of the owning Worker keeps the same canonical COM or tty endpoint fenced across restarts. Station recovery must account for cable changes, port renumbering and remapping. Contact the station's recovery authority for a qualified peer-boundary procedure. Supervisor clearance in Operator requires an authenticated station authority and qualified release and framing evidence.
