# Recover one failed registered operation

A product step can handle a transient timeout or transport error on an open registered device. Recovery is off by default. The worker checks a station grant, issues one addressed device clear, then waits for the step to repeat the exact operation. The step decides when a retry is safe and evaluates its result. The worker never replays a command automatically.

## Commission the route

1. Verify the driver, inventory, endpoint, transfer timeout and addressed-clear support on an isolated, interlocked bench. Check the instrument's post-clear state, especially outputs, relay position, queued data and trigger state. Ensure the specific operation is safe to repeat after an uncertain transfer. A successful transfer alone cannot establish physical state.
2. Configure the **executing worker's launch environment** under station administration. Leave recovery disabled if control of the environment or the loaded plug-ins cannot be assured. Use a JSON array of exact triples in `HARDWARETEST_ADDRESSED_RECOVERY`. Each triple contains the canonical GPIB instrument address, driver ID and catalog operation. For example, this grants a one-shot DC voltage measurement on a single meter.

   ```json
   [["GPIB0::7::INSTR","keysight.34401a","DmmMeasureVoltageDc"]]
   ```

3. Restart the worker. First use a scripted transport and inspect the saved events. Then test the actual route under supervision, including a failed clear, a lost transfer and a stop. Verify undisturbed neighboring endpoints and independently confirm the safe state. Commission the exact hardware and procedure before production use.

The host reads the policy once per attempt. It accepts up to 256 unique triples and 32,768 characters. Invalid JSON, invalid addresses, duplicates and unsupported operation names deny the entire list. For a malformed nonblank list, look for the worker warning naming `HARDWARETEST_ADDRESSED_RECOVERY`. The warning omits the configured value. Addresses and driver IDs must match the opened binding exactly. No wildcards or plan-level overrides exist. The device must already support both operations. A managed broker without addressed clear cannot recover through this API. The API does not request interface clear.

Eligible operations are `DmmMeasureVoltageDc`, `DmmMeasureVoltageAc`, `DmmMeasureCurrentDc`, `DmmMeasureCurrentAc`, `DmmMeasureResistance`, `DmmMeasureResistance2Wire`, `DmmMeasureResistance4Wire`, `SwitchChannelIsClosed`, `SwitchOpenChannel` and `SwitchCloseChannel`. A switch grant applies to all commissioned single channels on that binding. Only grant it if every such path is safe to repeat. A relay can energize a circuit even if the first transfer timed out. Verify the commanded position separately.

## Handle the exception in the executing step

Pause holds admission of forward calls, even if the caller changes the request or slot after a clear. Stop cancels that wait. Cleanup and resource release remain separate. A caught failure to open or release another registered instrument still prevents a passing result.

Use the original exception, resource and request. Keep the retry in the same synchronous OpenTAP step execution. This example assumes a station-approved one-shot measurement and an already opened `RegisteredInstrument meter`.

```csharp
using var stop = RegisteredDevices.LinkStepCancellation();
var request = new DmmMeasureVoltageDcRequest(null);
CatalogReply reply;
try
{
    reply = meter.Execute(request, stop.Token).Reply;
}
catch (DriverException failure) when (failure.Kind == DriverErrorKind.Timeout)
{
    meter.RecoverSession(failure, stop.Token);
    reply = meter.Execute(request, stop.Token).Reply;
}
// Check measurement status and apply the product's limits before assigning the verdict.
```

For a participant held by a `DeviceProcedure`, use `procedure.Invoke(meter, request, stop.Token)` on both calls and `procedure.RecoverSession(meter, failure, stop.Token)` in the handler. Successful retirement invalidates the old reservation and its subordinate claims. The procedure acquires a fresh reservation with the original requirements, cancellation and forward deadline. It checks the original deadline after a pause and before any clear. It retains dispatch receipts across retirement. If a clear succeeds but replacement fails, the procedure keeps exclusive control until disposal. Complete and dispose the procedure normally. Let any recovery or retry error propagate.

If recovery fails or is cancelled after retirement, the procedure releases any uncommitted replacement and blocks further forward calls. Run cleanup in a `finally` block before disposal. Keep independent source-off and verification actions in the same cleanup plan. If a reservation was retired without a replacement, its cleanup results are unknown. The host skips actions that depend on those results and attempts independent actions under one SDK cleanup budget. Declare all participants and operations up front. An invalid plan is rejected before any cleanup dispatch.

Only a self-contained operation can retry here. Discard previous configuration assumptions. Do not reuse trigger, polling, sweep or capture state. Configured reads, acquisitions, setup, shutdown, composite workflows and raw SDK reservations cannot earn recovery credit. Those operations need their own fresh setup and acquisition sequence. Treat a failed cleanup or unresolved quarantine as an unknown physical state. Follow the station's stop and inspection procedure.

## Keep live prompt readings separate from recovery

For a live alignment reading, call `meter.Execute(request, stop)` or `procedure.Invoke(meter, request, stop)` directly inside the synchronous `RequestInteraction` readout callback. Use the callback token and a bounded measurement. Only reviewed scalar queries and measurements on a healthy path can run during the prompt. See `DeviceOperationJournal.IsReadout` for the catalog list. A numeric reply alone is insufficient because some programming calls also return a value. In particular, run channel counter measurements and totalizer reads outside the prompt. The 34980A can reconfigure the counter or reset accumulated counts during those operations.

Prepare configuration before opening the prompt. The readout does not grant permission to change settings, begin a workflow, clear a device or retry a fault. Each refresh checks for unresolved device faults. Finish the prompt before requesting recovery or issuing the exact retry. A second thread waits for ordinary execution permission. An explicit Pause or Stop prevents new measurements, and a readout that loses its prompt before admission cannot dispatch a late query. A device error during a measurement still counts against the run.

## Migrate manual reservations before enabling recovery

Use `DeviceProcedure` for **every reservation in a run that may need recovery**. Any successful `ReserveManual` call anywhere in the attempt, even on a different device or in an earlier step, prevents the host from resolving a retried fault. A raw SDK cleanup can be denied without a transfer or can receive a valid reply that says an output is still on. The host sees the transfer receipts alone. A mixed attempt with an otherwise successful retry records `DeviceRecoveryUnverified` and ends in Error.

Replace each `ReserveManual` call with `DeviceProcedure.Reserve`, declare the cleanup operations alongside the forward operations, and run the plan through `procedure.Cleanup` so the host receives every outcome. Check each outcome and follow the station inspection procedure for any uncertainty. Existing manual procedures without recovery still use the original reservation API.

## Check the run record

Use `RegisteredDevices.OperationFailure` for optional diagnostics. Replacing the observer cannot discard host evidence or resolve an unrelated workflow or cleanup failure. Read the run's `Events` by attempt and fault sequence. Each device event carries the step execution and a JSON label with the owner, open generation, endpoint, driver, slot, operation and dispatch sequence. For single-channel switch operations, the label records the original channel even if a retry selects a different one. Procedure events also identify the original and replacement reservations.

A successful path records `DeviceOperationFailed`, `DeviceRecoveryRequested`, `DeviceRecoverySucceeded`, `DeviceRetryStarted`, `DeviceRetrySucceeded` and finally `DeviceFaultResolved`. For a procedure, `DeviceReservationRetired` records a successful retirement even if reacquisition subsequently fails. The final resolution event requires a completed Pass or Fail. A genuine DUT Fail stays Fail. A failed or denied clear, changed request or slot, overload, missed retry, new execution or unrelated fault prevents a passing run. A stop never certifies a run. A raw device clear cannot resolve the original failure. Aborted or failed attempts may still contain useful diagnostics.

To disable recovery, drain active work, remove the variable and restart the worker. To roll back, restore matching host, plug-ins and product assemblies together. Preserve run records, station duties and fences. Revalidate the station before use.
