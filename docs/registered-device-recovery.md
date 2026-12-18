# Recover one failed registered operation

A product step can handle a transient timeout or transport error on an open registered device. Recovery is off by default. The worker checks a station grant, issues one addressed device clear, then waits for the step to repeat the exact operation. The step decides when a retry is safe and evaluates its result. The worker never replays a command automatically.

## Commission the route

1. Verify the driver, inventory, endpoint, transfer timeout and addressed-clear support on an isolated, interlocked bench. Check the instrument's post-clear state, especially outputs, relay position, queued data and trigger state. Ensure the specific operation is safe to repeat after an uncertain transfer. A successful transfer alone cannot establish physical state.
2. Check how Operator starts. The [verified deployment launcher](source-deployment.md#build-and-test-a-procedure) removes `HARDWARETEST_*` variables and restores only the verified plug-in paths. **Recovery stays disabled under `HardwareTest.Deploy launch`.** Keep that launch path and its verification on managed installations. Setting a grant on the deployment shell, recipe, smoke test or station settings cannot enable recovery there.
3. For a separately administered [standalone appliance](appliance-linux.md#layout), set `HARDWARETEST_ADDRESSED_RECOVERY` in the protected launch environment of **Operator**. Leave recovery disabled if control of the environment, executable or loaded plug-ins cannot be assured. Use a JSON array of exact triples. Each triple contains the canonical GPIB instrument address, driver ID and catalog operation. For example, this grants a one-shot DC voltage measurement on a single meter.

   ```json
   [["GPIB0::7::INSTR","keysight.34401a","DmmMeasureVoltageDc"]]
   ```

4. Drain all runs. Exit Operator and wait for every worker to exit. Refresh the account or service environment that starts Operator. Start a new Operator from this environment and let it start a new worker. For example, on the standalone Linux appliance the service starts `/opt/appliance/app/HardwareTest --data-directory /var/lib/hardwaretest` with the site-approved grant already set. Use the actual installed paths. A running Operator passes its **existing** environment to each new worker. Changing an external variable and restarting only the worker can leave an old grant active.
5. Test a scripted timeout and inspect the transcript and run events. Expect exactly one addressed clear followed by the authorized retry. Repeat from a fresh launch without the grant and verify zero clears and an Error result. Restore the approved launch configuration and repeat step 4 before testing the actual route under supervision. Include a failed clear, a lost transfer and a stop. Verify undisturbed neighboring endpoints and independently confirm the safe state. Commission the exact hardware and procedure before production use.

The host reads the policy once per attempt. It accepts up to 256 unique triples and 32,768 characters. Invalid JSON, invalid addresses, duplicates and unsupported operation names deny the entire list. For a malformed nonblank list, look for the worker warning naming `HARDWARETEST_ADDRESSED_RECOVERY`. The warning omits the configured value. Addresses and driver IDs must match the opened binding exactly. No wildcards or plan-level overrides exist. The device must already support both operations. A managed broker without addressed clear cannot recover through this API. The API does not request interface clear.

Eligible operations are `DmmMeasureVoltageDc`, `DmmMeasureVoltageAc`, `DmmMeasureCurrentDc`, `DmmMeasureCurrentAc`, `DmmMeasureResistance`, `DmmMeasureResistance2Wire`, `DmmMeasureResistance4Wire`, `SwitchChannelIsClosed`, `SwitchOpenChannel` and `SwitchCloseChannel`. A switch grant applies to all commissioned single channels on that binding. Only grant it if every such path is safe to repeat. A relay can energize a circuit even if the first transfer timed out. Verify the commanded position separately.

## Handle the exception in the executing step

Pause holds admission of forward calls, even if the caller changes the request or slot after a clear. Stop cancels that wait. Pause does not extend a procedure’s original forward deadline. A paused first call, clear or retry can expire with `WorkflowErrorCode.Deadline` before Resume. Run independent source-off and verification from `finally` using the procedure cleanup budget. Never depend on Resume to reach cleanup. The same pause gate observes explicit workflow origins for composite calls and manual reservation admission. Direct calls without a workflow budget remain paused until Resume or cancellation. A caught failure to open or release another registered instrument still prevents a passing result.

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

For a participant held by a `DeviceProcedure`, use `procedure.Invoke(meter, request, stop.Token)` on both calls and `procedure.RecoverSession(meter, failure, stop.Token)` in the handler. Successful retirement invalidates the old reservation and its subordinate claims. The procedure acquires a fresh reservation with the original requirements, cancellation and forward deadline. It checks the original deadline while paused and again before any clear. It retains dispatch receipts across retirement. If a clear succeeds but replacement fails, the procedure keeps exclusive control until disposal. Complete and dispose the procedure normally. Let any recovery or retry error propagate.

If recovery fails or is cancelled after retirement, the procedure releases any uncommitted replacement and blocks further forward calls. Run cleanup in a `finally` block before disposal. Keep independent source-off and verification actions in the same cleanup plan. If a reservation was retired without a replacement, its cleanup results are unknown. The host skips actions that depend on those results and attempts independent actions under one SDK cleanup budget. Declare all participants and operations up front. An invalid plan is rejected before any cleanup dispatch.

Only a self-contained operation can retry here. Discard previous configuration assumptions. Do not reuse trigger, polling, sweep or capture state. Configured reads, acquisitions, setup, shutdown, composite workflows and raw SDK reservations cannot earn recovery credit. Those operations need their own fresh setup and acquisition sequence. Treat a failed cleanup or unresolved quarantine as an unknown physical state. Follow the station's stop and inspection procedure.

## Keep live prompt readings separate from recovery

For a live alignment reading, call `meter.Execute(request, stop)` or `procedure.Invoke(meter, request, stop)` directly inside the synchronous `RequestInteraction` readout callback. Use the callback token and a bounded transfer timeout. Dedicate a commissioned `keysight.34401a` to the DC voltage adjustment and choose one of these two paths.

- For fixed settings, configure DC voltage integration and begin exclusive voltage polling **before** opening the prompt. Use `DmmPollVoltageDcRequest` in the callback. Each refresh issues one `:READ?` and takes a new sample. End polling after the prompt. Follow the driver requirements for fixed range, autozero, math and zero trigger delay. Use a dedicated legacy handle. The owned procedure API rejects session-managed polling operations.
- For a self-contained reading on a legacy handle, owned device or procedure reservation, use `new DmmMeasureVoltageDcRequest(null)`. Each measurement sends `:MEAS:VOLT:DC? DEF,DEF`, selects DC voltage and applies the meter defaults. This discards previous instrument configuration. Use it only when that change is intended on every refresh. Never mix it with polling or a pending acquisition.

All other registered requests must run outside the callback. Move setup, workflows and other measurements to ordinary procedure steps. Use an already sampled value for a different model if the procedure allows it. Even a numeric reply can involve programming. For example, HP 8920A receiver measurements switch off the RF source, TDS1002 measurements replace the acquisition, and counter reads can reconfigure arming or reset accumulated counts. Repeated attempts to use a prohibited request fail the run and record the first denial for that operation on the opened device.

A second thread waits for ordinary execution permission. An explicit Pause or Stop prevents new measurements, and a readout that loses its prompt before admission cannot dispatch a late query. On a meter error, retain the original exception and return an unavailable reading. Further refreshes on the faulted connection cannot dispatch or consume a retry. Finish the prompt before requesting recovery or repeating the exact one-shot operation. The original failure still counts until resolved. A failed configured poll cannot earn recovery credit.

## Migrate manual reservations before enabling recovery

Use `DeviceProcedure` for **every reservation in a run that may need recovery**. Any successful `ReserveManual` call anywhere in the attempt, even on a different device or in an earlier step, prevents the host from resolving a retried fault. A raw SDK cleanup can be denied without a transfer or can receive a valid reply that says an output is still on. The host sees the transfer receipts alone. A mixed attempt with an otherwise successful retry records `DeviceRecoveryUnverified` and ends in Error.

Replace each `ReserveManual` call with `DeviceProcedure.Reserve`, declare the cleanup operations alongside the forward operations, and run the plan through `procedure.Cleanup` so the host receives every outcome. Check each outcome and follow the station inspection procedure for any uncertainty. Existing manual procedures without recovery still use the original reservation API.

## Check the run record

Use `RegisteredDevices.OperationFailure` for optional diagnostics. Replacing the observer cannot discard host evidence or resolve an unrelated workflow or cleanup failure. Read the run's `Events` by attempt and fault sequence. Each device event carries the step execution and a JSON label with the owner, open generation, endpoint, driver, slot, operation and dispatch sequence. Check the original switch `channel` or meter `range` when diagnosing a rejected retry. The label keeps the original value even if the next call changes it. A default meter range is `null`. Invalid non-finite inputs appear as strings so that they cannot break fault recording. Procedure events also identify the original and replacement reservations.

A successful path records `DeviceOperationFailed`, `DeviceRecoveryRequested`, `DeviceRecoverySucceeded`, `DeviceRetryStarted`, `DeviceRetrySucceeded` and finally `DeviceFaultResolved`. For a procedure, `DeviceReservationRetired` records a successful retirement even if reacquisition subsequently fails. The final resolution event requires a completed Pass or Fail. The resolution event records the step verdict in `detail`. A genuine DUT Fail stays Fail even if a parent changes its aggregate verdict to Pass. An Error, cancellation or unresolved device fault still takes precedence. If the child step aborts after retry, `DeviceRetryAborted` leaves the fault unresolved. A cancelled run stays cancelled in this case. A parent that replaces that abort with Pass or Fail gets a run Error and cannot qualify the station. A failed or denied clear, changed request or slot, overload, missed retry, new execution or unrelated fault prevents a passing run. A stop never certifies a run. A raw device clear cannot resolve the original failure. Aborted or failed attempts may still contain useful diagnostics.

To withdraw or change a grant, drain active work, stop Operator and every worker, and remove or replace the variable in the protected launch environment. Restart the entire chain as in step 4. Before releasing the station, use a scripted timeout to confirm a withdrawn operation issues no clear. If the old processes or launch environment cannot be accounted for, keep the station out of service. To roll back, restore matching host, plug-ins and product assemblies together. Preserve run records, station duties and fences. Revalidate the station before use.
