# Instrument Components alpha workflows

HardwareTest integrates the **Instrument Components 0.4.0-alpha.3** software preview from a verified cohort of SDK and five vendor packages. Catalog construction and validation are passive. Physical bench qualification remains separate from this integration. [Prepare the cohort for local builds](source-deployment.md#use-the-cohort-for-local-builds)

## Prepare and author a mixed bench

1. Create a Product hardware scaffold or open your workspace. In **Environment**, declare Instrument Components, **Save all**, then **Prepare authoring environment**. The tools install the bundled, SHA256-verified TAP release and the HardwareTest execution counterpart offline. Compatible selected homes are reused. Import/download errors preserve the selected home.
2. In **Hardware → Add instrument**, choose **Registered vendor device**, search/select the exact vendor and model, name the logical slot and enter its resource address. Repeat for other boxes. The catalog contains 57 model choices from the five independently published vendor packages, including the commissioned legacy subsets.
3. Use **one slot per physical box**. A Keithley 2602B's DMM and PSU operations and a 34980A's switch/digital module operations share one resource, one connection and one serialized handle.
4. **Load selected binding** to edit address, timeout, confirmed channel/output inventory or commissioning. Review and apply the change. The review preserves the logical slot and checks existing operation/cleanup bindings. Undo/redo and save/reopen preserve model, address, settings and step identities. Reusable hardware templates keep these same settings.
5. Select the instrument slot in the sequence, then **Add step** and choose an advertised **Device operation**. The argument help identifies operations that require a commissioned connector beyond the built-in VISA text session. Configure the station route for these operations before running the saved plan. The Worker checks framing, status, clear, transaction and response-size requirements against that route before opening station connections. Enter named arguments such as `range=10` or `channel=1; volts=0`. Optional arguments may be omitted; duplicate/unknown names and nonfinite numbers are rejected. Result channels, physical units and optional inclusive limits travel through normal operator presentation and Results.
6. Save the source, check/compile, then use the normal **Build** and **Pack** receipt workflow. Missing package, invalid model/inventory or incompatible operations block execution before broker allocation. A prepared environment is required for a deployment build.

## Inventory and commissioning

Empty channel/output fields retain the published profile inventory. Unknown outputs do not grant shutdown coverage. After checking every physical output, enter `fgen` or a complete list such as `psu:1,psu:2`, with the corresponding confirmed channels such as `1,2`. `none` asserts an outputless device; it is rejected when it contradicts the model's PSU/generator capabilities. Shutdown disables every confirmed applicable output. Close releases a connection; it does not claim output shutdown.

Specialized factories require host assertions and, where applicable, frozen module/firmware/probe inventory. These inputs do not perform discovery and do not establish physical qualification:

| Models | Required configuration |
| --- | --- |
| Agilent/HP/Keysight 34401A, 53132A | `GpibScpiConfirmed`. The 34401A accepts `GpibScpiRevision2Confirmed` for the extended firmware-dependent options. |
| Agilent/Keysight 33210A, 33220A | `NormalModeOutputProgrammingAuthorized` and an exclusive-session transport for guarded source programming. |
| Agilent/HP 33120A | `ContinuousSine50OhmVppOutputChangesAuthorized`. The qualified source has a fixed live output. Use independent station safety controls and keep output enable, shutdown and high-impedance requests out of this binding. |
| HP 5334A/B | `NativeInternalGatingConfirmed` — native language, internal gating and exclusive REMOTE |
| HP 3585B | `QualifiedNativeScalarConfirmed`, or `QualifiedNativeTraceNormalModeConfirmed` with verified END/EOI, status-byte and exclusive-session transport. |
| Tektronix TDS1002 | `QualifiedGpibNormalModeConfirmed;Tds2Cm;X10;X10`, replacing the communication module and both probe factors with the actual configuration. Accepted modules: Tds2Cm/Tds2Cma/Tds2Cmax; probe factors: X1/X10/X100/X1000. |
| HP 3497A | JSON with confirmed Option001, normal DVM routing and each channel's slot, local input, module and compensation. |
| Agilent/Keysight 34980A | JSON confirming no autonomous actions and the exact switch/module, port, clock and counter inventory. Set `chassisOpenAllAuthorized` only after confirming chassis-wide effects. Form C OpenAll selects COM–NC. |
| HP 8920A/B, 8921A | JSON containing exact model, firmware, attenuator, input-power option, source port, receiver input and commissioning. Confirm native GPIB, initial Manual RX/TX, independent frequency display, inhibited external PTT, exclusive access and qualified carrier. |

Hardware shows copyable JSON skeletons for complex configurations. Their `Unknown`/false values deliberately require completion; they cannot authorize execution. The released factory validates firmware ranges, module/channel mappings, probe factors and capability subsets. Only configured operations are available; for example, an input-only digital port does not grant digital output. Specialized model subsets may lack identity, reset or shutdown operations. Do not add lifecycle steps that their configured descriptor does not advertise.

After the public-package cutover, a commissioned 33210A or 33220A can use
**Function Generator Set Load** with `ohms=9.9e37` for high impedance. In typed
C# code, use `Source332xFactory.HighImpedanceLoadOhms`. This selects the
instrument's voltage scaling. Its physical output impedance is 50 Ω.
[Keysight source and load guidance](https://github.com/josh-hemphill/instrument-components-keysight/blob/driver-v0.4.0-alpha.3/README.md)

## Operator and service workflow

**Instruments** shows the saved vendor/model, capabilities, package version, logical slot, effective resource and readiness. Discover addresses when needed, apply/save a station override, and explicitly query identity when appropriate. Discovery is optional for already confirmed addresses. Identification is an active diagnostic, not a catalog side effect. Configuration/commissioning errors route back to Authoring; station resource overrides preserve the model and its configuration.

Recorded identity belongs to the address that was queried. Editing a binding clears its current identity; refresh/reopen only restores an identity whose recorded address matches the effective address. The commissioning strip recommends identity queries only for configurations that advertise support. Specialized native-language subsets instead show model-appropriate manual verification guidance, and the generic diagnostic refuses a query to a known unsupported saved configuration before opening transport.

Confirm the DUT/session and run normally. Each result belongs to its producer step, including asynchronous result delivery. Scalar values retain their published physical units and limits; trace samples retain their unit and execution scope. The production Worker routes commissioned native GPIB endpoints through Instrument Components and uses the process-owned HardwareTest VISA broker for managed text resources. Device errors retain their message and require appropriate repair/recovery; an unsupported operation is rejected before allocating a connection.

Pause lets an in-flight device operation finish and holds the next operation until Resume. It does not interrupt a command or change instrument outputs. Stop cancels the run and releases a paused gate so owned resources can close; use explicit supported shutdown operations where output changes are required. Refresh plan slots retains the commissioning program and selected logical slot even when the Run session uses another program.

Step rows and Results distinguish a measured **Fail**, an execution/protocol **Error**, and **Cancelled** work. A cancelled waiting operation has no invented measurement failure. Needs attention includes all three outcomes; failure counts include measurement failures, while errors and cancellations retain separate terminal counts and attempt labels.

An SDK **Overload** reply is an invalid reading, even when its numeric carrier is zero. The adapter publishes no ordinary sample for it: charts, statistics and sample exports exclude the placeholder. The failing step instead retains an explicit outcome detail with channel, unit, driver, resource, operation and recovery guidance. That detail persists into Results, attempt history and the standard status/certification reports. A genuine valid 0 V remains an ordinary measurement. The simulated `MOCK::AGILENT-OVERLOAD` and `MOCK::AGILENT-ZERO` resources exercise those two qualified 34401A paths without physical hardware.

Standalone/TUI execution uses `dotnet HardwareTest.OpenTap.StandaloneVisa.dll ...` in the prepared home. Its synchronous registration runs before CLI dispatch. HardwareTest Host and Worker support commissioned native GPIB endpoints alongside their managed broker. Physical execution requires an appropriate separately installed vendor VISA runtime. [Station transport configuration](station-transport-and-acceptance.md)

Each HardwareTest Main or Worker process uses one shared gate for its managed broker sessions. It covers physical session open and configuration, complete registered-device operations, individual diagnostic queries, and session close. An address alias shares that gate with explicit addresses on every board in the process. The Operator bench coordinator keeps its Instruments identity query and worker execution from overlapping. A queued open or timeout configuration can be canceled before reaching the vendor runtime. An in-flight native call has to return before the gate is released, and queued session cleanup survives safety-stop preemption.

Operations requiring native GPIB framing, status bytes, addressed clear, or exclusive-session ownership require a host configured with the upstream native provider and commissioned canonical board and device bindings. Host preflight checks managed text operation availability before sending traffic. Keep diagnostics and recovery under the same physical owner when composing a native provider. Board-wide clear requires explicit authorization.

## Counter stop delay and unit-aware spectrum

- The HP 53132A **Counter Set Time Interval Stop Delay** operation stages a 1 ms to 10 s holdoff for the CH1-start, CH2-stop time-interval measurement. For example, use `seconds=0.002` to ignore the first 2 ms of stop events. Omit `seconds` to restore immediate stop arming. Set the transfer timeout separately to cover the holdoff, expected interval and overhead.
- The HP 3585B with normal-mode trace commissioning can configure sweep time and use **Spectrum Analyzer Set Reference Level** with `level=-20; amplitude_unit=Dbv` or `Dbm`. **Spectrum Analyzer Fetch Spectrum** publishes the actual unit, reference level, sweep time when reported, and the representation in `InstrumentComponents.Spectrum.v2`. Set span and bandwidth before setting sweep time. Use a separate analysis with limits expressed in the captured unit.
- Saved **Spectrum Analyzer Fetch Trace** actions and the bundled OpenTAP **Spectrum Analyzer Fetch Spectrum** step retain the `Spectrum.v1` dBm format. The bundled **Capture Unit-aware Spectrum** step produces v2. The legacy marker amplitude stays in dBm and marker frequency stays in Hz. [Upstream counter and spectrum guide](https://github.com/josh-hemphill/instrument-components/blob/v0.4.0-alpha.2/docs-site/docs/csharp/counter-spectrum-migration.md)

## Typed results and the Advanced Procedure

| Area | Application coverage |
| --- | --- |
| Acquisition | Calibrated waveform pairs retain time in seconds. Scope envelopes retain interval start, end, minimum and maximum. Spectrum retains nominal frequency, the reported dBm or dBV unit, bin width and analyzer metadata. Displays draw separate intervals and bins so they do not imply sampled extrema or interpolation between peaks. |
| Scalar results | Quantity retains its actual unit and overload status. Count and Boolean retain their native values. Amplitude retains the observed setting, requested value and programming tolerance. Per-step limits only qualify the actual scalar returned. |
| Traceability | `run.json` links captures by publication and step-run ID. Typed CSV files retain the original columns and add `PublicationId`. `InstrumentComponents.Publications.csv` joins each publication to its parameters, including requested arguments and host commissioning. SDK result timestamps are identified as host receipt times. Relative coordinates remain the supplied acquisition coordinates. |
| Example and acceptance | The Advanced Procedure adds a scripted 33220A programming operation, waveform samples, scope min/max bins, dBm and dBV spectrum captures, a DMM quantity, a route check and an exact totalizer value. Worker smoke tests check saved-plan execution and report/CSV output. The waveform and device readings are simulated. Physical instruments and installed VISA providers require separate acceptance. |

## Existing workspaces and homes

The 0.1 API and the alpha graph are incompatible. Preparation rejects an installed old library or an incompatible manifest requirement transactionally; it preserves selected bytes and source bindings. Keep the previous application/home for unchanged 0.1.1 plans. For an explicit alpha migration, preserve a copy of the workspace, select a fresh authoring home, change the library requirement to exact `0.4.0-alpha.3`, prepare, then deliberately select each vendor/model and re-author/check its supported operation bindings. For a 0.3 workspace, keep the old application/home for rollback. Copy the saved plans, update the exact package requirement, prepare a fresh 0.4 home and revalidate the stored commissioning and operation selections before using hardware. Legacy step types and result readers remain available. A saved 33220A binding without commissioning preserves the legacy identity and frequency queries. Revalidate saved programming and reset operations under the extended source profile. The extended source profile requires explicit commissioning and a transport with exclusive-session support. Imported unsupported source remains available for preservation/export; the application does not silently infer a model, drop its settings or replace physical resources with demo hardware.

For an existing `0.4.0-alpha.1` or `0.4.0-alpha.2` workspace, change the saved requirement to `0.4.0-alpha.3` and prepare a fresh home. Keep the previous home for rollback. Existing capture steps and stored dBm results retain their original schema. Rebuild the deployment package with the new exact dependency after validating its saved plans.

## Package and validation provenance

The alpha.3 source build still uses the TAP archive and NuGet packages verified together against the [candidate cohort](../tools/instruments/candidate-cohort.json). The official alpha.3 packages and TAP release are public. Updating the approved product inputs and proving a public-package build are separate application work. [Public package cutover](instrument-helper-adoption.md#move-the-application-to-the-public-packages) Release checks retain the selected archive digest and cohort provenance. The genuine TAP plugin bytes remain isolated from NuGet copies of the facade and OpenTAP plugin. The owned standalone archive carries the wrapper, registered-device plugin, SCPI, VISA and five vendor payloads. The selected home supplies the genuine base and OpenTAP runtime.

The alpha.2 public release is recorded in its [consumer cohort manifest](../tools/instruments/cohort.json). Its [upstream handoff](https://github.com/josh-hemphill/instrument-components/blob/2d94891806d73233a0a424e6c44de33b662275cd/INTEGRATION.md) describes device-specific transport, recovery and commissioning prerequisites.

Representative tests use strict in-memory transcripts for all five vendors, shared multifunction access, commissioned 34401A behavior, broker execution and the production worker. Avalonia persona checks render production views and drive actual input at authoring 960×600/1280×800 and operator 900×600/1280×800. Software simulation results must be reported separately from physical instrument qualification.
