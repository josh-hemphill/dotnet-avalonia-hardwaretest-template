# Native GPIB, spectrum acceptance and operator handoffs

See [Configure advanced instrument workflows](advanced-instrument-workflows.md) for station presets, scripted GPIB, serial discovery, spectrum inputs and report plots.

## Commission native GPIB on a station

Install the vendor VISA runtime and confirm the instrument's resource address in the vendor utility. In Operator, open **Settings**, enable **Engineer / debug mode**, and expand **Native GPIB endpoints**. Add each address that needs native framing, set its message bound and line endings, and fill in station driver defaults if needed. Turn off **Use mock VISA**, use **Save all settings**, and restart Operator before running.

For automated deployment, supply `nativeGpibEndpoints` in the station recipe. Deployment writes the list into the packaged `settings.json`, preserving the other fields in the optional `stationSettings` seed. An omitted list inherits the seed's list. An empty list clears it. Set `useMockVisa: false` in the versioned seed for a physical station.

A directly managed station can set the following fields alongside the existing settings.

```json
{
  "useMockVisa": false,
  "nativeGpibEndpoints": [
    {
      "address": "GPIB0::7::INSTR",
      "maxMessageBytes": 65536,
      "ioTimeoutMilliseconds": 30000,
      "appendLineFeed": false,
      "requireTrailingLineFeed": false
    }
  ]
}
```

Use a canonical `GPIB<n>::<primary>::INSTR` or `GPIB<n>::<primary>::<secondary>::INSTR` address. Bind the plan instrument or station slot to the same address. Choose an existing Instrument Components driver and supply its required inventory or commissioning settings. For library OpenTAP instruments, the station entry can also declare `driverId`, `channels`, `outputs` and `commissioning` to supply the driver's station-specific configuration.

### Check saved slot assignments

**Instruments → Refresh slots** and the initial **Run** view apply saved addresses by program ID and slot name. An override keeps its original spelling. The preview shows the resolved address, configuration warnings and identity support. **Clear override** checks the authored address again. Manage named serial connections in Station Settings.

Two slots using the same model can use different addresses. If enabled registered slots share an address, compare their driver, channels, outputs, commissioning, execution policy and effective I/O timeouts. A mismatch warns on both rows. Match the declarations or assign separate devices before running them together. Run evaluates the steps that will participate, including required cleanup. Verify the resulting equipment before operating it.

Saving a changed address in Instruments reloads the selected idle program in Run. After a change, check its bindings and reselect any temporary diagnostic settings. Other programs retain their assignments. Before a full run, Operator replaces temporary debug bindings with the saved assignments or authored defaults and checks readiness again. Use the same approved aliases in Operator and each Worker. Alias registration is local to each process. For portable programs use explicit device addresses when the installations differ.

#### Upgrade an existing station

Back up the settings, station identity history and bench references. If a program has repeated overrides for one slot, including names differing only by case, it cannot load until the conflict is resolved. In **Instruments**, save unrelated edits first or discard them with **Refresh slots**. Under **Repeated station overrides**, review the program, slot and address, select the entry to keep and choose **Keep selected entry and save**. This removes the other nonblank entries for that program and slot. Repeat for any remaining conflicts. For managed settings, correct the deployment source instead.

Use up to 1,024 distinct overrides per program. Each slot name and address must be nonblank, trimmed and at most 1,024 characters long. Older role-only assignments cannot identify a slot. Interactive loading ignores them and native deployment validation rejects them. In **Instruments → Invalid station overrides**, select the obsolete or malformed entry and choose **Remove selected entry and save**. For a program over the limit, all assignments appear until the count is within bounds. Remove only entries that you have confirmed are unnecessary. If the settings are managed, fix the deployment source. Review each restored plan default and bind any missing address to an explicit slot before running.

Operator displays a saved identity only when its exact resolved address and mock or physical mode match. Earlier records without a mode stay in `station-idn.json` until replaced. Query again on a supported connection. Discovery checks all programs sharing the address even when the program list is filtered. Run checks the resolved address for a saved alias and uses it for bench reference comparisons. Review and reacquire affected references after upgrading or changing an alias target, even if its name stays the same. For rollback, restore the paired binaries and the matching settings and identity history backup. Retain newer run evidence separately.

This inspection opens no equipment. Ordinary mock VISA ignores physical route defaults. An approved scripted native simulation uses its configured routes and mock serial mappings. A ready slot describes the installation settings only. Run still checks the selected steps and station policy. Changes to the station connection invalidate pending identity replies. Refresh the slots before trying again. Generic VISA identity queries are unavailable on native boards or for mock targets in physical mode. The resolved address must support message queries even when the discovery list shows a USB or other message-based alias. Verify the model and asset label manually using the device procedure.

### Query a registered instrument

For a physical connection, first select the program in **Run** and confirm the DUT serial, operator and required program inputs. In **Instruments**, select the matching program and slot, check its effective address and choose **Query identity**. A private Worker checks the program, station assignment and native capabilities. Under exclusive bench ownership it opens just that resource, calls the configured driver’s `QueryIdentity` and closes the resource. The selected Run plan stays loaded. This operation produces no test result.

A physical query asserts the station's enable for as long as it runs, like a run does. The status bar shows **Querying identity** and **Stop** ends the query. Afterwards the station must confirm its terminal safe state. If it does not, the page says so, also after **Stop**, and physical runs stay unavailable until recovery is confirmed. A silent or unreadable instrument only fails the query.

Saving a different address for a slot, or a different driver, address or option for a native connection in **Settings**, forgets the identities recorded for the old connection. Query them again. Operator also checks for such changes when it starts and when you refresh the slots, so an address changed by the environment, the command line or an edited settings file has the same effect. If another program keeps `station-idn.json` locked during one of these checks, Operator cannot tell which identities still apply. It then retires the whole file as `station-idn.json.old` and every instrument needs a new query. A damaged file is kept as `station-idn.json.damaged` when the next identity is recorded. Slots that share one address are named and cannot be queried until each has its own binding.

For scripted programs with required session fields, confirm those inputs in **Run** first. The station and fixture IDs remain separate from the DUT serial. An approved simulation needs a script for that exact exchange, such as [the meter identity example](../starters/test-set/native-scenarios/meter-id.json). A script that expects additional operations cannot confirm a standalone identity query. Simulated identities are kept separate from physical commissioning. If multiple slots in the same program resolve to one address, select a unique binding before retrying. For an unsupported model, unresolved binding or unavailable Worker, verify the model and asset label manually using the device procedure.

### Set a transfer timeout

For a slow scope acquisition or counter reading, enter the per-transfer **I/O timeout** under the endpoint in Operator or set `ioTimeoutMilliseconds` in the recipe or settings. Use 100 through 120000 whole milliseconds. The example allows 30 seconds on GPIB0 address 7. The plan can supply the driver even when the station declares only the address and timeout. Save and restart Operator after editing a route.

Use digits only in Operator. Authoring also accepts surrounding whitespace and a leading plus sign. The Authoring hardware editor now checks the 100–120000 ms range for every adapter, including adapters that previously accepted any positive value. Review older bindings outside that range before editing them.

In Authoring, leave the registered instrument's **I/O timeout** blank to inherit that endpoint's value. A blank station field, omitted JSON member or JSON `null` leaves the plan in control. With both omitted, the effective timeout is 5000 ms. Existing XML such as `<IoTimeoutMilliseconds>5000</IoTimeoutMilliseconds>` remains explicit. When both sides specify a value they must agree. Clear the plan field and recompile to make the plan portable, or match the station value. The published Instrument Components provider always supplies a concrete timeout, so its bounded value must agree with an explicit station setting.

Other legacy VISA instruments have no shared way to apply an endpoint timeout. Preflight and Run reject an explicit station value for those slots, even 5000 ms. Leave the endpoint timeout blank or use a registered or published instrument that supports it.

Typed results record the effective `IoTimeoutMilliseconds` and `IoTimeoutSource` in `HostDeclaredCommissioning`. Sources are `Plan`, `Station`, `PlanAndStation` and `Unspecified` (the 5000 ms fallback). Distinct registered slots can share a device when their effective timeouts and other device settings agree. Each typed result retains the source for its own logical slot, even when another slot owns the connection. This setting leaves sweep, workflow, cleanup, interface-clear and worker stop deadlines unchanged.

Use a matched Authoring, deployment, Operator and Worker build. Deployment checks the pinned release for station timeout support before staging a configured value, including one inherited from saved settings. Operator and Worker require matching protocol versions before loading a plan. Older settings readers can silently ignore a configured timeout, so keep each release’s settings in a separate directory.

Before upgrading, back up the station settings, compiled program, plugins and recipe. Authoring writes a blank registered timeout as an empty XML element. A previous release that expects an integer can reject that TapPlan. Removing the element by hand can silently select the older 5000 ms default.

To roll back, stop the run, secure equipment, drain the Worker and restore the previous release, its compiled program and its configuration together. Preserve run evidence and any pending recovery duties. Revalidate the station and its timing before returning it to service.

### Configure sweep and framing

For an HP 3585B, choose **Scalar and markers** (`QualifiedNativeScalarConfirmed`) for its scalar and marker subset, or **Scalar, markers and spectrum traces** (`QualifiedNativeTraceNormalModeConfirmed`) once normal-mode trace acquisition has been qualified. Authoring's hardware editor exposes these choices. The host catalog lists their operation sets in `DeviceDriverCatalog.Find("keysight.hp3585b").CommissioningOptions`. The same values apply to the station's `commissioning` field. The catalog's `SweepBindingOptions` lists the sweep timeout range, the default and the operations enabled by ungated zero-span confirmation. The sweep budget is separate from the per-transfer I/O timeout. The optional `sweepTimeoutMilliseconds` and `ungatedZeroSpanNormalModeConfirmed` fields are available in the deployment recipe, Operator settings and Authoring instrument forms. A blank timeout inherits the station or driver default. A mixed confirmation state leaves the setting unspecified. An explicit false denies ungated zero-span acquisition, and conflicting station and plan declarations are rejected.

Host and Worker load the Instrument Components adapters from the embedded VISA package for EOI framing, bounded raw responses, status-byte reads, addressed device clear and exclusive transactions on configured endpoints. Plan preflight checks the selected driver's operations against the route and size bound before opening the instrument. Incoming complete messages use native END indication and retain any embedded LF byte. `appendLineFeed` controls the outgoing text suffix. `requireTrailingLineFeed` adds a validation requirement for text responses. The station's managed text route serves other VISA resources. Device clear acts on the addressed instrument and only when a driver operation calls for it. Qualify each configured route, message size and shared-bus workflow on the physical station before putting it into service.

### Validate the deployed inventory and find its evidence

On Windows x64, use the optional [VISA runtime check](windows-visa-preflight.md) in Instruments or during installed validation to diagnose provider and GPIB controller problems.

When the station seed contains native endpoints, assembly runs a passive inventory check before loading the plan. It constructs every declared driver factory, including unused ones, and checks the plan with its own file ID and saved slot overrides. A bare transport route can serve raw VISA or use the plan's model. If the route supplies driver settings, supply the driver and its required commissioning together. Resolve missing bindings and conflicting inventory before deployment. Portable authoring can still warn about settings that a station will provide later. The passive check never opens equipment or confirms the hardware actually installed.

Registered operations and workflows use a bounded `sha256:` reference in step metadata and a `CommissioningSha256` digest in typed instrument claims. In `run.json`, `commissioning` stores the original text once per endpoint, driver and SHA-256. Separate `commissioningUses` entries link it to step executions and typed publication IDs. Commands with no rows and legacy scalars still retain the declaration. Custom runners copying an OpenTAP summary to a run must copy both lists alongside steps and samples. Use `CommissioningKey.Resolve(run)` to verify and look up definitions. Legacy inline publications still load. Reports validate the references and include this evidence in the template's run data. Changing whitespace also changes the digest. Every reading from a commissioned step must retain the producer and execution IDs. Flattened suite reports keep child boundaries in `suiteCommissioningScopes` so separate plans can reuse the same step IDs.

Keep `InstrumentComponents.Commissioning.csv` and `InstrumentComponents.CommissioningUses.csv` with the result tables. Join a step by StepRunId in the uses file, including commands with a blank PublicationId. Join typed results through `InstrumentComponents.Publications.csv`. Parse CSV quoting, decode each definition using `CommissioningEvidence.FromCsv` with the five columns following StepRunId, and index by Key. Use `CommissioningKey.FromClaims` with each publication's parsed ParametersJson to join it to the definition. Reject missing keys. The base64 field preserves UTF-8 bytes including line endings. These checks detect inconsistent evidence. They cannot authenticate a replacement of all files.

## Add golden spectrum acceptance to a program

In Authoring, open the program's **Instruments** page and expand **Spectrum acceptance envelopes**. Select an existing envelope and choose **Open envelope**, or choose **Add envelope**. Enter the capture metric key, amplitude unit, editor and reason. Paste frequency knots and scoring bands from a spreadsheet as tab-separated rows, or enter comma-separated rows with decimal points. **Apply envelope** checks the complete declaration, records the edit time and stages it in the program. **Save all** writes it to the selected program's `*.program.json`.

Each `spectrumEnvelopes` entry declares a stable `id`, a positive integer `revision`, the published `metricKey` and `unit` (`dBm` or `dBV`), and `editedBy`, `editedAt` and `changeReason`. The station matches one frequency capture in Hz per metric and unit. Assign a unique channel to the acceptance capture if a procedure uses several acquisitions.

- Enter ordered `knots`, with `hz`, `golden`, `lower` and `upper` at each knot. Values between knots are interpolated in Hz.
- Enter ordered `bands`, with `name`, `startHz`, `endHz`, `maximumDeviationDb`, `maximumGapHz` and optional `minimumPoints` (default 2). Set the spacing limit for the sweep's frequency resolution. Adjacent bands can share an endpoint.
- Each band passes when every measured point is inside its limits and the largest absolute deviation from the golden curve is within the band threshold. Missing, ambiguous or insufficiently sampled captures produce an Error. A measured limit or deviation breach produces a Fail.
- Increment the revision and update the editor, timestamp and reason whenever you change a published envelope. The station saves each accepted revision in its data directory under `spectrum-envelopes/` and rejects changes to a revision it already recorded. Review and retain that directory with other station evidence.

Full production runs and applicable selected runs save the accepted envelope, its SHA-256 digest and the per-band scores in `run.json` as `spectrumEnvelopes` and `spectrumEnvelopeResults`. Use [advanced spectrum workflows](advanced-instrument-workflows.md#frequency-dependent-spectrum-acceptance) to configure selected-run capture producers, derived frequencies and HP 3585B peak scoring. Built-in Typst reports use the saved envelope for the exact accepted capture. Custom Typst templates can read the same fields or use `lib/spectrum-acceptance.typ`.

## Add a diagram or live reading to a handoff

A `RuntimeAwareTestStep` can supply an `OperatorInteractionRequest` with the usual fields and any of these properties:

- `Diagram` takes a program-relative path such as `prompts/fixture-handoffs.png` and a text description. Package the PNG with the plan in Authoring or deployment. Use a PNG up to 4 MiB with dimensions up to 2,048 by 2,048.
- `Severity` supports `Normal`, `Caution` and `Safety`. Use the message to describe the action and required condition for proceeding.
- `ContinueOnly` keeps the prompt open until the operator continues or uses the station's Stop control.
- `Readout` supplies an operator-facing label and unit. Use the `RequestInteraction(request, read)` overload to supply a bounded, cancellation-aware measurement callback. It runs on the procedure thread while the prompt is open. Return a finite number or null for an unavailable measurement.

For example, a custom step can guide a voltage adjustment. In this snippet, `ReadAlignmentVoltage` is the step's existing approved, bounded measurement callback. Keep the station's measurement permissions, deadlines, operation budgets and cancellation checks in force.

```csharp
var prompt = OperatorInteractionRequest.ConfirmOnly("Adjust the fixture to 1.000 V.") with
{
    Readout = new("Alignment", "V")
    {
        Target = 1.000,
        LimitLow = 0.995,
        LimitHigh = 1.005,
        Format = "F3",
        RequireInRange = true,
    },
};
var reply = RequestInteraction(prompt, ReadAlignmentVoltage);
if (reply.Cancelled)
{
    UpgradeVerdict(Verdict.Aborted);
    return;
}
```

The Worker starts the first read when the prompt becomes live, then waits 250 ms after each call before starting another on the same thread. It discards any initial value or sequence supplied by the step. The gauge shows inclusive limits and the distance to a boundary. Limits can be one-sided. A finite target must lie within any declared limits. Use `F`, `G` or `E` with optional precision 0–17. For example, `F3` shows three decimal places. The gauge adds precision when rounding would hide a difference. Decisions use the unrounded measurement.

Limits are advisory by default. Set `RequireInRange` only with a live callback and at least one finite limit. Give each guarded or Safety prompt a new ID. The Worker checks the ID and exact displayed sequence when it accepts Continue. It retires the previous reading when the next call starts and expires a published reading after one second on the Worker clock. Missing, failed, nonfinite, expired and out-of-range readings block Continue. If a new sample arrives during submission, review it and try again. Entries are retained. If the run is paused when a guarded prompt is due, the prompt waits for **Resume**. If it is paused while one is showing, its readings stop. Select **Resume** on the card or in the transport bar. It ends the pause without answering the prompt, and Continue then needs a new reading. A callback that regularly takes close to a second leaves little time to continue before its reading expires. Keep it short. Cancel and Stop keep their usual behavior. A live reading guides setup only. Keep the procedure's downstream measurement and acceptance checks.

Tap **Enlarge diagram** or focus it and press Space or Enter. Scroll the original image with the scroll bars, arrow keys or Page Up and Page Down. Escape or **Close diagram** returns focus to the thumbnail. Two or three choices appear as separate radio buttons for each field. Select with a tap, Space or the arrow keys. Longer lists use a selector. For Safety, verify the setup and explicitly select **Acknowledge and continue** or focus it and press Space. Enter, scanner suffixes and the transport bar cannot acknowledge Safety.

### Migration and rollback

Existing label and unit prompts, field IDs, choice strings and response dictionaries need no changes. Update custom clients for guarded prompts to send `OperatorInteractionResponse.Continue(request.Id, values, request.ReadoutSequence)` using the reviewed snapshot and wait for `SubmitOperatorResponseAsync` to return true. A deployment smoke run needs an explicit matching `stepId` in `responses` for a guarded prompt, plus `acknowledgeSeverity: "Safety"` for Safety. `confirmPrompts` alone cannot approve one. Smoke waits within its timeout for an eligible sample and stops on rejection. Restoration prompts still require interactive operation. Offline recordings show guarded prompts as informational progress and retain the sequence for ordering. Worker-loss diagnostics retain the ordered interaction markers only. Neither can release a live prompt.

Deploy the Operator, Worker, Basic plugin and program as a matched set. Startup requires Worker protocol 14, which includes the readout metadata, response sequence and Worker acceptance flag. Older builds cannot enforce the new contract. Before rollback, drain the Worker and secure the equipment. Restore the previous verified application, plugins, settings and compatible program together. Preserve runs, signatures, fences and outstanding restoration duties. Resolve pending duties and requalify the station before resuming.

The [Advanced Procedure](../examples/AdvancedProcedure/README.md) provides a packaged wiring diagram, a safety handoff, a changing alignment readout and a three-band `dBV` envelope. After entering the job order number and completing the handoffs, open the stored spectrum in Results and the status PDF to review the limits and scores.

[Program schema](../plans/opentap/program.schema.json) · [Advanced Procedure configuration](../examples/AdvancedProcedure/Program/advanced-procedure.program.json)
