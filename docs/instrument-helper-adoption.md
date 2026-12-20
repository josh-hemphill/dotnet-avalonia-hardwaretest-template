# Adopting the published instrument helpers

HardwareTest restores the public SDK, drivers and OpenTAP integration at
`0.4.0-alpha.4` and IO, Analysis and Workflows at `0.1.0-alpha.2`. The
bundled TAP archive is checked against its published digest, internal manifest
and five neutral payload DLLs. The default build keeps the installed OpenTAP
plugin separate from NuGet-only compile references. [Public cohort receipt](../tools/instruments/cohort.json) · [SDK and helpers](https://github.com/josh-hemphill/instrument-components/releases/tag/driver-sdk-v0.4.0-alpha.4)

## Migrate resources and steps deliberately

1. Preserve the original plan and its measurements. Omitted saved execution policy
   means `LegacySeparateCalls`. Explicitly choose `OwnedWorkflows` for migrated
   resources and new composite steps. Publication policy is a separate setting.
2. Compose one `RegisteredInstrument` for every physical endpoint. Share compatible
   named/canonical endpoint resources. Confirm channel/output/module inventory,
   commissioning and authorization independently from the device model selector.
3. Replace hand-written arm/read loops with scalar-series, configured DC polling,
   scope-group or zero-span composite steps. Single operation steps remain useful
   for atomic/configuration operations; owned session lifecycle calls require a
   composite or an explicit reservation.
4. For an application-specific multi-device sequence, use `DeviceProcedure.Reserve`
   with all opened owned resources and all requirements. It pins actual generations
   before preflight, reserves in stable order and retains private custody between
   proof and output enable. Do not expose participant clients or a raw-I/O escape.
5. Consume the returned complete report or the paired capture/presentation result.
   Reject incomplete/late output, preserve primary and cleanup diagnoses, and use
   actual returned units. Typed results retain representation, metadata and host
   receipt provenance. Host timing brackets are not instrument sample timestamps.
6. Round-trip old and migrated plans through the real serializer and Worker. Check
   live measurements, saved run JSON, typed/legacy CSV files, cancellation before
   and during provider access, and close/cleanup failures before bench use.

The advanced example's `OwnedStationPilot` is a bounded source/switch/DMM pilot.
It requires explicit topology and maximum source limits, defaults to MOCK-only
addresses, verifies source-off and contact state before enable, and performs fresh
finite source-off/readback/contact cleanup. Command-state acknowledgments never
certify electrical isolation. Inspect `PrimaryFailure`, `Cleanup` and
`CleanupFailure`; `RequireSuccess` refuses an unresolved report. The plain helper
is available for product-specific steps; callers must integrate its failed outcome
with their run/error reporting and must not turn a later abort into success.

## Preserve omitted and denied settings

`SweepTimeoutMilliseconds` is optional and separate from the bounded transfer
`IoTimeoutMilliseconds`. Sweep/completion budget accepts 1..600000 ms; transfer
budget remains 100..120000 ms. The registered resource and the raw
`DeviceBinding.TimeoutMilliseconds` now accept null. Rebuild consumers of these
properties with the matching plugin. Leave a plan timeout unset to inherit
`nativeGpibEndpoints[].ioTimeoutMilliseconds` and use the resolved binding for
execution. A saved 5000 ms is explicit. The host uses 5000 ms by default only
when both declarations are absent. Different explicit values for either budget
block opening. See [transfer configuration and rollback](station-transport-and-acceptance.md#set-a-transfer-timeout).

`UngatedZeroSpanNormalModeConfirmed` on the registered resource is nullable:
omitted/null inherits, false explicitly denies, true is a host declaration. The
zero-span step's own `UngatedNormalModeConfirmed` assertion is separate and is
also required. Do not OR declarations or fill a draft's omitted field from the
model example. Authoring distinguishes a possible model feature from unresolved
station authority; actual execution requires the resolved factory and opened
operations. Passive compatibility checks do not grant installed plugin availability.

## Keep low-level details at the adapter boundary

The advanced serial DUT resource exposes typed identity/status/current/counter
operations using one private codec over the neutral bounded line session. Its
mock and physical routes share that codec. Physical access remains explicit opt-in;
a failed or ambiguous open/transfer must not be retried into a new generation
without actual release and the supervised, audited boundary procedure.

Declare approved VISA aliases at startup, before native board declarations or any
open. Approved non-GPIB targets preserve case-sensitive resource spelling. One
process owns a native board declaration, and managed routes cannot bypass it.
Unknown opens and failed closes retain claims. This is process-local ownership;
it does not exclude unrelated programs or prove physical bus/electrical state.

Use typed spectrum/waveform/envelope values instead of raw transfer decoding in
procedures. Optional `InstrumentComponents.Analysis` supplies explicit-unit
statistics, known-wrap counter deltas, impedance-aware log conversions and aligned
point subtraction. Fixture-specific correction curves, tolerances and decisions
remain in the application. Envelope and sweep bins must not be treated as sampled
voltage points for RMS or timing checks.

## Release and bench evidence

Before promotion, require the same immutable SDK/vendor cohort to pass native
Windows/Linux .NET 8/10 package-only helper consumers, installed OpenTAP validation,
actual Worker old/new/save-reload/abort tests, generated-source checks and the
Council review threshold. Local source tests and simulated transfers support
software correctness; they do not establish calibration, physical safe state,
hardware compatibility or transition timing. Keep physical execution disabled
until station commissioning and a separately recorded bench validation are ready.

The upstream Native AOT checks cover the standalone SDK consumers listed in the
alpha.4 handoff. HardwareTest exercises the managed OpenTAP path through saved
plans and the Worker. [Alpha.4 integration handoff](https://github.com/josh-hemphill/instrument-components/blob/bab635813b40b88782fee1d9217f53ca39aa3398/docs/releases/0.4.0-alpha.4/INTEGRATION.md)

### Completion, cancellation, and diagnostics

A terminal progress frame follows execution-resource and plan-restoration cleanup. The admitted attempt remains reserved while its progress acknowledgements and accepted controls drain. Use the completed summary as the outcome; an `OpenTapProgressDeliveryException` retains that summary when a direct terminal observer fails, and `OpenTapWorkerRunException` retains the Worker outcome when delivery also failed. A callback failure cannot turn a completed run into an invented cancellation. Cleanup failure prevents an earlier `Passed` terminal frame.

Parameter enumeration, parameter reads, and step-condition lookups can execute plugin getters. They refuse while an attempt owns the plan, including pre-dispatch and acknowledgement drain. The private Worker `GetSnapshot` operation reads the already materialized tree, slots, and operator state; use it or the progress stream for monitoring. It never invokes a step lookup or driver query. Exact private attempt state remains available independently of a blocked progress observer.

Crash dossiers retain the schema-v1 `safeStopOutcome` vocabulary so previous readers can still list new records. The optional `safetyAttempt` field distinguishes `NotAttempted`, `Unverified`, and `Failed`. A void adapter call and process exit cannot confirm physical state. An unverified adapter attempt therefore has legacy outcome `Failed` (safe-state confirmation was not established) and precise detail `Unverified`. These software diagnostics are not hardware validation evidence.

Candidate qualification requires the original staged package graph. Build helpers explicitly clear the developer `InstrumentComponentsSourceRoot` override, including explicitly supplied restore configurations. Operator-selected custom source deployments retain their separate provenance. Windows and Linux provisioning exercise malformed ZIP headers with matching transfer digests so both structure validators must reject them; a transfer checksum alone does not establish a valid instrument package.
