using HardwareTest.Core.Hardware;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;
using InstrumentComponents.Workflows;
using OpenTap;

namespace HardwareTest.OpenTap.Plugins.Instruments;

// An opened generation is distinct from a saved slot, even after a close and reopen
// at exactly the same address. The host owns eligibility and the final verdict.
internal sealed class RegisteredConnection(string owner, DeviceBinding binding, IDeviceOperationJournal? journal)
{
    internal Guid Id { get; } = Guid.NewGuid();
    internal string Owner { get; } = owner;
    internal string Endpoint { get; } = HostBusOwnership.CanonicalEndpoint(binding.Address);
    internal string DriverId { get; } = binding.DriverId;
    internal IDeviceOperationJournal? Journal { get; } = journal;
    internal int Active;
    internal bool Recovering;
}

internal interface IDeviceOperationJournal
{
    T Execute<T>(RegisteredConnection connection, Guid? reservation, CatalogRequest request, string slot,
        CancellationToken stop, Func<CancellationToken, T> invoke, Func<T, CatalogReply> reply, WorkflowOptions? options);
    CancellationTokenSource EnterForward(CancellationToken stop, WorkflowOptions options);
    void TrackManual(RegisteredConnection connection, DeviceReservation reservation);
    bool FirstWorkflowFailure(object report);
    void ReportPermanent(string operation, Exception error);
    void ReportLifecycle(string operation, Exception error, bool opening);
    void Interrupt(RegisteredConnection connection);
    void Recover(RegisteredConnection connection, Guid? reservation, Exception cause, CancellationToken stop, Func<Action, Guid?> clear, WorkflowOptions? options);
}

public static partial class RegisteredDevices
{
    private static readonly SessionLocal<IDeviceOperationJournal?> Audit = new(null, autoDispose: false);
    internal static IDeviceOperationJournal? Journal { get => Audit.Value; set => Audit.Value = value; }

    // A built-in workflow step requires the same report already observed on
    // the registered client. Keep custom caught reports fatal without doubling it.
    internal static WorkflowExecutionException ReportWorkflow<T>(string owner, WorkflowReport<T> report, IDeviceOperationJournal? journal = null)
    {
        var error = new WorkflowExecutionException(report.Termination, report.CallerCancellationAtPrimaryFailure, report.PrimaryFailure);
        journal ??= Journal;
        if (journal?.FirstWorkflowFailure(report) != false)
        {
            var primary = report.PrimaryFailure is { } cause ? " / " + cause.Message : "";
            var cleanup = string.Concat(report.Cleanup.Where(item => !item.Succeeded).Select(item =>
                $" / cleanup {item.Step} {item.Disposition} {item.Failure?.Message ?? item.SkipReason}"));
            ReportFailure(owner + " / workflow" + primary + cleanup, error, journal);
        }
        return error;
    }

    internal static void ReportFailure(string operation, Exception error, IDeviceOperationJournal? journal = null)
    {
        (journal ?? Journal)?.ReportPermanent(operation, error);
        NotifyObservers(operation, error);
    }

    // The public callback remains usable for product diagnostics, including
    // multicast observers. The internal ledger is authoritative even if a
    // product replaces that callback or an observer throws.
    internal static void NotifyObservers(string operation, Exception error)
    {
        if (OperationFailure is not { } observers) return;
        foreach (Action<string, Exception> observer in observers.GetInvocationList().Cast<Action<string, Exception>>())
        {
            if (observer.Target is IDeviceOperationJournal) continue;
            try { observer(operation, error); }
            catch { /* A diagnostic cannot replace the actual provider failure. */ }
        }
    }
}

public sealed partial class RegisteredInstrument
{
    private RegisteredConnection? _connection;

    private void EnsureAvailable()
    {
        EnsureUnchanged();
        if (_shutdown is { Sealed: true } || _opening || _closing || _connection is null || _connection.Recovering)
            throw new InvalidOperationException("Device must be open and outside recovery.");
    }

    /// <summary>Explicitly clear this opened device after a supported direct operation failed.
    /// Pass the original exception. The executing host must authorize the operation.
    /// This does not retry anything or establish a safe physical state.</summary>
    public void RecoverSession(Exception failure, CancellationToken cancellationToken = default)
        => Recover(failure, null, null, cancellationToken);

    internal void Recover(Exception failure, Guid? reservation, Func<CancellationToken, Action, Guid>? replace,
        CancellationToken cancellationToken, WorkflowOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(failure);
        RegisteredConnection connection;
        DeviceHandle? handle;
        SyncDeviceClient? client;
        lock (_sync)
        {
            EnsureAvailable();
            connection = _connection!;
            if (connection.Active != 0 || _procedurePins != (reservation.HasValue ? 1 : 0)
                || connection.Journal is null || !ReferenceEquals(connection.Journal, RegisteredDevices.Journal))
            {
                throw new InvalidOperationException("Recovery requires the idle, owning resource in its execution session.");
            }

            connection.Recovering = true;
            handle = _handle;
            client = _client;
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                RegisteredDevices.RunCancellation, TapThread.Current.AbortToken, cancellationToken);
            var stop = linked.Token;
            connection.Journal.Recover(connection, reservation, failure, stop, retired =>
            {
                stop.ThrowIfCancellationRequested();
                lock (_sync) EnsureUnchanged();
                Guid? next = null;
                if (client is not null)
                {
                    if (client.Snapshot is not { Health: ClientHealth.Quarantined, CallActive: false })
                        throw new InvalidOperationException("No idle quarantined session to retire.");
                    if (replace is not null) next = replace(stop, retired);
                    else client.RetireOwnedState(addressedDeviceClearAuthorized: true, stop);
                    if (client.Snapshot is not { Backend: BackendOwnership.None, CallActive: false } state
                        || state.Health != (next.HasValue ? ClientHealth.Reserved : ClientHealth.Idle))
                    {
                        throw new InvalidOperationException("Retirement did not establish a fresh device state.");
                    }
                }
                else
                {
                    if (handle is not { RecoveryRequired: true } || !handle.Operations.Contains(Operation.CatalogDeviceClear))
                        throw new InvalidOperationException("The device needs a supported addressed clear.");
                    _ = handle.Invoke(new DeviceClearRequest(), stop);
                    if (handle.RecoveryRequired) throw new InvalidOperationException("Device recovery is incomplete.");
                }
                stop.ThrowIfCancellationRequested();
                lock (_sync) EnsureUnchanged();
                return next;
            }, options);
        }
        finally { lock (_sync) { connection.Recovering = false; _shutdown?.ObserveDrain(); } }
    }

    // The SDK releases its owner on retirement. The host pin spans the
    // replacement gap, including failure and cleanup, until procedure disposal.
    private void RequireUnpinned()
    {
        if (_procedurePins != 0)
            throw new WorkflowException(WorkflowErrorCode.Reserved, "An active procedure owns this registered device.");
    }

    internal T ExecuteTracked<T>(CatalogRequest request, string slot, Guid? reservation, CancellationToken stop, out bool journaled,
        Func<RegisteredConnection, CancellationToken, T> dispatch, Func<T, CatalogReply> reply, WorkflowOptions? options = null)
    {
        journaled = false;
        ArgumentNullException.ThrowIfNull(request);
        RegisteredConnection connection;
        lock (_sync)
        {
            EnsureAvailable();
            if (!reservation.HasValue) RequireUnpinned();
            if (_shutdown is not null && _connection!.Active != 0)
                throw new InvalidOperationException("An enrolled output requires serial operations.");
            connection = _connection!;
            connection.Active++;
        }
        try
        {
            if (connection.Journal is { } journal)
            {
                journaled = true;
                return journal.Execute(connection, reservation, request, slot, stop, token => dispatch(connection, token), reply, options);
            }
            return dispatch(connection, stop);
        }
        finally { lock (_sync) { connection.Active--; _shutdown?.ObserveDrain(); } }
    }

    // Neither a manual reservation nor a composite is a retry of a single
    // catalog request. Capture the client and evidence from one generation.
    private T WithOwnedClient<T>(CancellationToken stop, WorkflowOptions options,
        Func<SyncDeviceClient, DeviceBinding, RegisteredConnection, CancellationToken, T> invoke)
    {
        ArgumentNullException.ThrowIfNull(options);
        RegisteredConnection connection;
        SyncDeviceClient client;
        DeviceBinding binding;
        lock (_sync)
        {
            RequireUnpinned();
            client = Owned();
            binding = _openedBinding!;
            connection = _connection!;
            connection.Active++;
        }
        try
        {
            connection.Journal?.Interrupt(connection);
            using var linked = connection.Journal?.EnterForward(stop, options);
            var result = invoke(client, binding, connection, linked?.Token ?? stop);
            if (result is DeviceReservation reservation) connection.Journal?.TrackManual(connection, reservation);
            return result;
        }
        catch (Exception error)
        {
            RegisteredDevices.ReportFailure(connection.Owner + " / workflow", error, connection.Journal);
            throw;
        }
        finally { lock (_sync) connection.Active--; }
    }

    private static WorkflowReport<T> Observe<T>(RegisteredConnection connection, WorkflowReport<T> report)
    {
        if (connection.Journal is not null && report.Termination != WorkflowTermination.Complete
            && !(report.Termination == WorkflowTermination.Cancelled && report.CallerCancellationAtPrimaryFailure != false
                && RegisteredDevices.RunCancellation.IsCancellationRequested && report.Cleanup.All(outcome => outcome.Succeeded)))
        {
            _ = RegisteredDevices.ReportWorkflow(connection.Owner, report, connection.Journal);
        }

        return report;
    }

    internal void InterruptRetry()
    {
        RegisteredConnection? active;
        lock (_sync) active = _connection;
        active?.Journal?.Interrupt(active);
    }
}
