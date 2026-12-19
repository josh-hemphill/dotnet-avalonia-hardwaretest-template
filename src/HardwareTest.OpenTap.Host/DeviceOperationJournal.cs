using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Time;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Instruments;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Workflows;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

/// <summary>Per-attempt accounting. Broker observations are evidence, not another
/// vote against the same operation. An unmatched observation remains fatal.</summary>
internal sealed class DeviceOperationJournal(TestPlan plan, Guid attempt, DeviceRecoveryPolicy policy, IClock clock,
    DateTimeOffset started, CancellationToken runStop, OpenTapRunControlState control, Action<string> permanentFailure,
    Action<int> reserveHardwareOperations, ResultRetentionBudget retentionBudget, Action<string> resourceLimitFailure) : IDeviceOperationJournal
{
    private readonly object _sync = new();
    private readonly List<Failure> _failures = [];
    private readonly List<StoredEvent> _events = [];
    private readonly HashSet<(Guid Generation, CatalogOperation Operation)> _deniedReadouts = [];
    private readonly Dictionary<Guid, Failure> _latest = [];
    private readonly Dictionary<RegisteredConnection, DeviceReservation> _manual = [];
    private readonly HashSet<object> _workflowFailures = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Exception> _brokerLifecycle = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Guid, long> _lastStarted = [];
    private sealed record Frame(TestStepRun Run, Frame? Parent);
    private readonly ConcurrentDictionary<Thread, Frame> _running = new();
    private readonly Dictionary<Guid, ITestStep> _steps = OpenTapStepTree.Flatten(plan)
        .GroupBy(step => step.Id).Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single());
    private long _sequence;
    private bool _finished;
    internal bool RecoveredStepFailed { get; private set; }

    // BreakOffered is synchronous. Listener callbacks are queued and can lag
    // behind a later iteration or a sibling on another thread.
    internal void Starting(object? sender, BreakOfferedEventArgs args)
    {
        if (!args.IsTestStepStarting) return;
        var thread = Thread.CurrentThread;
        var run = args.TestStepRun;
        // Keep only the active ancestry on this thread, never a sibling or
        // an earlier loop iteration. Parallel branches have their own stack.
        var parent = _running.GetValueOrDefault(thread);
        while (parent is not null && parent.Run.Id != run.Parent) parent = parent.Parent;
        _running[thread] = new(run, parent);
    }

    private TestStepRun? CurrentStep()
    {
        for (var frame = _running.GetValueOrDefault(Thread.CurrentThread); frame is not null; frame = frame.Parent)
        {
            var run = frame.Run;
            if (!_steps.TryGetValue(run.TestStepId, out var step)) return null;
            if (step.StepRun is null) continue; // RunChildSteps returned to the parent.
            return run.StepThread == TapThread.Current && ReferenceEquals(step.StepRun, run) ? run : null;
        }
        return null;
    }

    private sealed class Failure(RegisteredConnection owner, long sequence, TestStepRun? step, CatalogRequest request,
        string slot, Guid? reservation, Exception cause, string message)
    {
        internal RegisteredConnection Owner => owner;
        internal long Sequence => sequence;
        internal TestStepRun? Step => step;
        internal CatalogRequest Request => request;
        internal string Slot => slot;
        internal Guid? Reservation => reservation;
        internal Exception Cause => cause;
        internal string Message => message;
        internal Guid? Replacement;
        internal bool Cleared;
        internal bool Retried;
    }

    // The broker's synchronous boundary observes errors on the calling thread.
    // Never flow this scope to queued tasks, nested clients or observer contexts.
    [ThreadStatic] private static TransferScope? _transfer;
    private sealed class TransferScope(DeviceOperationJournal journal, RegisteredConnection owner)
    {
        internal DeviceOperationJournal Journal => journal;
        internal RegisteredConnection Owner => owner;
        internal Exception? Error;
        internal string? Diagnostic;
    }

    internal static bool ObserveTransfer(string address, Exception error, string diagnostic)
    {
        if (_transfer is not { Error: null } transfer || !ReferenceEquals(RegisteredDevices.Journal, transfer.Journal)
            || HostBusOwnership.CanonicalEndpoint(address) != transfer.Owner.Endpoint) return false;
        transfer.Error = error;
        transfer.Diagnostic = diagnostic;
        return true;
    }

    // A raw SDK reservation has no per-dispatch callback. A later successful
    // reservation proves the previous owner has ended, so keep only the last
    // one per generation and reconcile it after the engine drains.
    public void TrackManual(RegisteredConnection connection, DeviceReservation reservation)
    {
        lock (_sync)
        {
            if (_manual.TryGetValue(connection, out var old)) CheckManual(connection, old);
            _manual[connection] = reservation;
        }
    }

    private void CheckManual(RegisteredConnection owner, DeviceReservation reservation)
    {
        foreach (var receipt in reservation.Dispatches)
        {
            if (receipt is { Disposition: DispatchDisposition.Completed, ValueValidated: true, RuntimeRecoveryRequired: false }) continue;
            if (runStop.IsCancellationRequested && receipt.CallerCancellation && !receipt.RuntimeRecoveryRequired) continue;
            permanentFailure($"{owner.Owner} [{owner.Endpoint}] / manual {receipt.Operation}: {receipt.Disposition}, recovery required: {receipt.RuntimeRecoveryRequired}.");
        }
    }

    public void ReportPermanent(string operation, Exception error)
    {
        if (error is not WorkflowExecutionException && runStop.IsCancellationRequested && IsCancellation(error.GetBaseException()))
            return;
        permanentFailure(operation + ": " + error.Message);
    }

    // The broker can be used without a registered wrapper. Record its own
    // diagnostic immediately, then fold only the exact cause if it surfaces
    // again through the registered resource (possibly wrapped by the SDK).
    internal void BrokerLifecycle(Exception error, string diagnostic)
    {
        lock (_sync) _brokerLifecycle.Add(error);
        permanentFailure(diagnostic);
    }

    public void ReportLifecycle(string operation, Exception error, bool opening)
    {
        if (error is AggregateException { InnerExceptions.Count: > 0 } multiple)
        {
            foreach (var cause in multiple.InnerExceptions) ReportLifecycle(operation, cause, opening);
            return;
        }
        lock (_sync)
        {
            for (Exception? current = error; current is not null; current = current.InnerException)
                if (_brokerLifecycle.Contains(current)) return;
        }
        if (opening && runStop.IsCancellationRequested && IsCancellation(error.GetBaseException())) return;
        var detail = error.GetBaseException().Message;
        permanentFailure(operation + ": " + error.Message + (error.Message.Contains(detail, StringComparison.Ordinal) ? "" : " / " + detail));
    }

    public bool FirstWorkflowFailure(object report)
    {
        lock (_sync) return _workflowFailures.Add(report);
    }

    public void Interrupt(RegisteredConnection connection)
    {
        lock (_sync)
        {
            _latest.Remove(connection.Id);
            _lastStarted.Remove(connection.Id);
        }
    }

    public CancellationTokenSource EnterForward(CancellationToken stop, WorkflowOptions options)
        => EnterForward(stop, measurement: false, options);

    private CancellationTokenSource EnterForward(CancellationToken stop, bool measurement, WorkflowOptions? options)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, runStop, TapThread.Current.AbortToken);
        try
        {
            control.WaitForDevice(linked.Token, measurement, options);
            CheckCancellation(linked.Token);
            return linked;
        }
        catch { linked.Dispose(); throw; }
    }

    public T Execute<T>(RegisteredConnection connection, Guid? reservation, CatalogRequest request, string slot,
        CancellationToken stop, Func<CancellationToken, T> invoke, Func<T, CatalogReply> reply, WorkflowOptions? options)
    {
        ArgumentNullException.ThrowIfNull(request);
        var step = CurrentStep();
        Failure? retry = null;
        var readout = control.InReadout;
        long sequence;
        lock (_sync)
        {
            if (_finished) throw new InvalidOperationException("Device attempt already ended.");
            sequence = ++_sequence;
            // Live callbacks never claim a recovery. Even a rejected or expired
            // polling tick must leave the original fault for the procedure.
            if (!readout)
            {
                _lastStarted[connection.Id] = sequence;
                _latest.Remove(connection.Id, out var previous);
                if (previous is { Cleared: true }
                    && previous.Replacement == reservation && step is not null && ReferenceEquals(previous.Step, step)
                    && previous.Request == request && previous.Slot == slot)
                {
                    retry = previous;
                    Record(previous, "DeviceRetryStarted", sequence);
                }
                else if (previous is { Cleared: true })
                    Record(previous, "DeviceRetryRejected", sequence, "Next operation did not match the original step, request, slot or reservation.");
            }
        }

        var dispatched = false;
        var suppressedRefresh = false;
        var outer = _transfer;
        var transfer = _transfer = new(this, connection);
        try
        {
            // Forward admission is independent of whether this call qualifies
            // as a retry. A changed channel or slot must still honor Pause/Stop.
            using var linked = EnterForward(stop, readout && outer is null && IsReadout(connection.DriverId, request), options);
            if (readout)
            {
                lock (_sync)
                {
                    // The last eligible cause can be retired or superseded.
                    // Consult unresolved evidence on every tick, even after a
                    // failed clear or a different, ineligible request.
                    if (_finished) throw new InvalidOperationException("Device attempt already ended.");
                    if (_failures.Any(fault => fault.Owner == connection && !fault.Retried))
                    {
                        suppressedRefresh = true;
                        throw new InvalidOperationException("Finish the prompt and resolve the device fault before measuring again.");
                    }
                    _lastStarted[connection.Id] = sequence;
                }
            }
            reserveHardwareOperations(1);
            dispatched = true;
            var result = invoke(linked.Token);
            if (retry is not null)
            {
                CheckCancellation(stop);
                lock (_sync)
                {
                    retry.Retried = transfer.Error is null && _lastStarted.GetValueOrDefault(connection.Id) == sequence
                        && ReferenceEquals(step, CurrentStep())
                        && reply(result) is not CatalogReply.Numeric { Value.Status: not MeasurementStatus.Valid };
                    Record(retry, retry.Retried ? "DeviceRetrySucceeded" : "DeviceRetryRejected", sequence);
                }
            }
            return result;
        }
        catch (Exception error)
        {
            // A suppressed tick is evidence of the original fault only. Keep
            // the same recovery candidate even when the prompt stays open.
            if (suppressedRefresh || (!dispatched && error is OpenTapRunControlState.ReadoutEndedException)) throw;
            if (runStop.IsCancellationRequested && IsCancellation(error))
            {
                if (retry is not null) lock (_sync) Record(retry, "DeviceRetryFailed", sequence, error.Message);
                throw;
            }
            var operation = $"{slot} (owner {connection.Owner}) [{connection.Endpoint}] / {request.Operation}";
            var diagnostic = operation + ": " + error.Message;
            if (ReferenceEquals(error, transfer.Error))
            {
                diagnostic += "; " + transfer.Diagnostic;
                transfer.Diagnostic = null;
            }
            var fault = new Failure(connection, sequence, step, request, slot, reservation, error, diagnostic);
            lock (_sync)
            {
                // An actual admission violation remains fatal. Record the first
                // denial per opened generation and operation, not every tick.
                if (readout && !dispatched && !_deniedReadouts.Add((connection.Id, request.Operation))) throw;
                if (retry is not null) Record(retry, "DeviceRetryFailed", sequence, diagnostic);
                _failures.Add(fault);
                Record(fault, "DeviceOperationFailed", sequence, diagnostic);
                if (step is not null && !stop.IsCancellationRequested && _lastStarted.GetValueOrDefault(connection.Id) == sequence
                    && error is DriverException { Kind: DriverErrorKind.Transport or DriverErrorKind.Timeout })
                    _latest[connection.Id] = fault;
            }
            // Do not associate any observer work with this transfer.
            _transfer = null;
            RegisteredDevices.NotifyObservers(operation, error);
            throw;
        }
        finally
        {
            _transfer = outer;
            if (transfer.Diagnostic is { } orphan) permanentFailure(orphan);
        }
    }

    // Match the reviewed driver and concrete recipe. A scalar reply can
    // hide source-off, counter reset or a full acquisition sequence. The
    // dedicated 34401A alignment meter either takes a default DCV reading
    // or uses the polling mode already established before the prompt.
    internal static bool IsReadout(string driverId, CatalogRequest request) =>
        driverId == "keysight.34401a" && request is DmmMeasureVoltageDcRequest { Range: null } or DmmPollVoltageDcRequest;

    private static bool IsSetupOrCleanup(ITestStep step)
    {
        for (ITestStep? current = step; current is not null; current = current.Parent as ITestStep)
            if (OpenTapStepKinds.IsSafeShutdown(current) || OpenTapStepKinds.IsIdentity(current)
                || current is TestGroupStep { Name: "Setup" or "Cleanup" }) return true;
        return false;
    }

    public void Recover(RegisteredConnection connection, Guid? reservation, Exception cause, CancellationToken stop,
        Func<Action, Guid?> clear, WorkflowOptions? options)
    {
        Failure fault;
        lock (_sync)
        {
            if (_finished || !_latest.TryGetValue(connection.Id, out var candidate)
                || candidate.Cleared || candidate.Reservation != reservation || !ReferenceEquals(candidate.Cause, cause)
                || candidate.Step is null || !ReferenceEquals(candidate.Step, CurrentStep()))
                throw new InvalidOperationException("Recovery requires this step's original, current device fault.");
            fault = candidate;
            _latest.Remove(connection.Id);
            Record(fault, "DeviceRecoveryRequested", fault.Sequence);
        }

        try
        {
            CheckCancellation(runStop);
            if (IsSetupOrCleanup(_steps[fault.Step!.TestStepId]) || !policy.Allows(connection.Endpoint, connection.DriverId, fault.Request.Operation))
                throw new UnauthorizedAccessException("The station has not authorized addressed recovery for this endpoint, driver and operation.");
            control.WaitForDevice(stop, false, options);
            CheckCancellation(stop);
            var replacement = clear(() =>
            {
                lock (_sync) Record(fault, "DeviceReservationRetired", fault.Sequence);
            });
            CheckCancellation(stop);
            lock (_sync)
            {
                fault.Replacement = replacement;
                fault.Cleared = true;
                Record(fault, "DeviceRecoverySucceeded", fault.Sequence);
                _latest[connection.Id] = fault;
            }
        }
        catch (Exception error)
        {
            lock (_sync) Record(fault, "DeviceRecoveryFailed", fault.Sequence, error.Message);
            throw;
        }
    }

    private void CheckCancellation(CancellationToken stop)
    {
        if (!ReferenceEquals(RegisteredDevices.Journal, this))
            throw new InvalidOperationException("A recovery cannot cross execution sessions.");
        stop.ThrowIfCancellationRequested();
        runStop.ThrowIfCancellationRequested();
        TapThread.Current.AbortToken.ThrowIfCancellationRequested();
    }

    private static bool IsCancellation(Exception error) => error is OperationCanceledException
        or DriverException { Kind: DriverErrorKind.Cancelled or DriverErrorKind.CancelledBeforeDispatch };

    private void Record(Failure fault, string name, long sequence, string? detail = null)
    {
        var now = clock.UtcNow;
        uint? channel = fault.Request switch
        {
            SwitchOpenChannelRequest open => open.Channel,
            SwitchCloseChannelRequest close => close.Channel,
            SwitchChannelIsClosedRequest query => query.Channel,
            _ => null
        };
        double? range = fault.Request switch
        {
            DmmMeasureVoltageDcRequest dc => dc.Range,
            DmmMeasureVoltageAcRequest ac => ac.Range,
            DmmMeasureCurrentDcRequest dc => dc.Range,
            DmmMeasureCurrentAcRequest ac => ac.Range,
            DmmMeasureResistanceRequest resistance => resistance.Range,
            DmmMeasureResistance2WireRequest twoWire => twoWire.Range,
            DmmMeasureResistance4WireRequest fourWire => fourWire.Range,
            _ => null
        };
        var data = new DeviceAuditEvent(attempt, fault.Owner.Id, fault.Owner.Owner, fault.Owner.Endpoint, fault.Owner.DriverId,
            fault.Slot, fault.Request.Operation.ToString(), fault.Sequence, sequence, fault.Reservation, fault.Replacement, detail, channel, range);
        var estimatedBytes = PlanExecutionBudget.SaturatingAdd(
            512,
            PlanExecutionBudget.SaturatingMultiply(name.Length + (long)(detail?.Length ?? 0), 2));
        if (!retentionBudget.TryReserve(1, estimatedBytes))
        {
            resourceLimitFailure(
                $"Run exceeded the retained-result budget of {retentionBudget.MaximumRows} rows or {retentionBudget.MaximumBytes} estimated bytes.");
            return;
        }

        _events.Add(new()
        {
            Name = name, Timestamp = now, ElapsedMs = (now - started).TotalMilliseconds,
            ProducerStepId = fault.Step?.TestStepId, StepRunId = fault.Step?.Id,
            Label = JsonSerializer.Serialize(data, DeviceAuditJson.Default.DeviceAuditEvent)
        });
    }

    internal void Finish(ProgressResultListener listener, List<StoredEvent> events, List<string> abortedRetries)
    {
        lock (_sync)
        {
            if (_finished) return;
            _finished = true;
            // A raw SDK cleanup can fail after a validated transfer or skip
            // without dispatching. Its result is invisible to the host, even
            // on a different device or in a step preceding the retry.
            var usedManualReservation = _manual.Count != 0;
            foreach (var (owner, reservation) in _manual) CheckManual(owner, reservation);
            _manual.Clear();
            foreach (var failure in _failures)
            {
                if (failure.Retried && failure.Step is { } step && listener.RecoveryVerdict(step) is { } verdict)
                {
                    if (usedManualReservation)
                    {
                        const string reason = "ReserveManual cleanup cannot be verified on this attempt. Use DeviceProcedure for all reservations when recovering faults.";
                        Record(failure, "DeviceRecoveryUnverified", failure.Sequence, reason);
                        permanentFailure(failure.Message + " " + reason);
                    }
                    else
                    {
                        // Resolving the transfer is independent of the DUT verdict.
                        RecoveredStepFailed |= verdict == Verdict.Fail;
                        Record(failure, "DeviceFaultResolved", failure.Sequence, verdict.ToString());
                    }
                }
                else if (failure.Retried && failure.Step is { Verdict: Verdict.Aborted })
                {
                    Record(failure, "DeviceRetryAborted", failure.Sequence);
                    abortedRetries.Add(failure.Message);
                }
                else permanentFailure(failure.Message);
            }
            foreach (var mark in _events)
            {
                if (mark.StepRunId is { } step) listener.StampDeviceEvent(mark, step);
                events.Add(mark);
            }
        }
    }
}

internal sealed record DeviceAuditEvent(Guid Attempt, Guid Generation, string Owner, string Endpoint, string Driver,
    string Slot, string Operation, long FaultSequence, long Sequence, Guid? Reservation, Guid? Replacement, string? Detail, uint? Channel,
    [property: JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)] double? Range);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DeviceAuditEvent))]
internal sealed partial class DeviceAuditJson : JsonSerializerContext;
