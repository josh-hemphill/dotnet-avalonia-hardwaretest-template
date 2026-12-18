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
        CancellationToken stop, Func<CancellationToken, T> invoke, Func<T, CatalogReply> reply);
    void TrackManual(RegisteredConnection connection, DeviceReservation reservation);
    void Interrupt(RegisteredConnection connection);
    void Recover(RegisteredConnection connection, Guid? reservation, Exception cause, Func<Guid?> clear);
}

public static partial class RegisteredDevices
{
    private static readonly SessionLocal<IDeviceOperationJournal?> Audit = new(null, autoDispose: false);
    internal static IDeviceOperationJournal? Journal { get => Audit.Value; set => Audit.Value = value; }

    internal static void ReportFailure(string operation, Exception error)
    {
        try { OperationFailure?.Invoke(operation, error); }
        catch { /* Diagnostic callbacks must not mask the provider error. */ }
    }
}

public sealed partial class RegisteredInstrument
{
    private RegisteredConnection? _connection;

    private void EnsureAvailable()
    {
        EnsureUnchanged();
        if (_opening || _closing || _connection is null || _connection.Recovering)
            throw new InvalidOperationException("Device must be open and outside recovery.");
    }

    /// <summary>Explicitly clear this opened device after a supported direct operation failed.
    /// Pass the original exception. The executing host must authorize the operation.
    /// This does not retry anything or establish a safe physical state.</summary>
    public void RecoverSession(Exception failure, CancellationToken cancellationToken = default)
        => Recover(failure, null, null, cancellationToken);

    internal void Recover(Exception failure, Guid? reservation, Func<CancellationToken, Guid>? replace,
        CancellationToken cancellationToken)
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
                throw new InvalidOperationException("Recovery requires the idle, owning resource in its execution session.");
            connection.Recovering = true;
            handle = _handle;
            client = _client;
        }
        try
        {
            connection.Journal.Recover(connection, reservation, failure, () =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                    RegisteredDevices.RunCancellation, TapThread.Current.AbortToken, cancellationToken);
                var stop = linked.Token;
                stop.ThrowIfCancellationRequested();
                lock (_sync) EnsureUnchanged();
                Guid? next = null;
                if (client is not null)
                {
                    if (client.Snapshot is not { Health: ClientHealth.Quarantined, CallActive: false })
                        throw new InvalidOperationException("No idle quarantined session to retire.");
                    if (replace is not null) next = replace(stop);
                    else client.RetireOwnedState(addressedDeviceClearAuthorized: true, stop);
                    if (client.Snapshot is not { Backend: BackendOwnership.None, CallActive: false } state
                        || state.Health != (next.HasValue ? ClientHealth.Reserved : ClientHealth.Idle))
                        throw new InvalidOperationException("Retirement did not establish a fresh device state.");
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
            });
        }
        finally { lock (_sync) connection.Recovering = false; }
    }

    internal T ExecuteTracked<T>(CatalogRequest request, string slot, Guid? reservation, CancellationToken stop,
        Func<RegisteredConnection, CancellationToken, T> dispatch, Func<T, CatalogReply> reply)
    {
        RegisteredConnection connection;
        lock (_sync)
        {
            EnsureAvailable();
            connection = _connection!;
            connection.Active++;
        }
        try
        {
            if (connection.Journal is { } journal)
                return journal.Execute(connection, reservation, request, slot, stop, token => dispatch(connection, token), reply);
            return dispatch(connection, stop);
        }
        finally { lock (_sync) connection.Active--; }
    }

    // Neither a manual reservation nor a composite is a retry of a single
    // catalog request. Capture the client and evidence from one generation.
    private T WithOwnedClient<T>(Func<SyncDeviceClient, DeviceBinding, T> invoke)
    {
        RegisteredConnection connection;
        SyncDeviceClient client;
        DeviceBinding binding;
        lock (_sync)
        {
            client = Owned();
            binding = _openedBinding!;
            connection = _connection!;
            connection.Active++;
        }
        try
        {
            connection.Journal?.Interrupt(connection);
            var result = invoke(client, binding);
            if (result is DeviceReservation reservation) connection.Journal?.TrackManual(connection, reservation);
            return result;
        }
        catch (Exception error)
        {
            RegisteredDevices.ReportFailure(connection.Owner + " / workflow", error);
            throw;
        }
        finally { lock (_sync) connection.Active--; }
    }

    private WorkflowReport<T> Observe<T>(WorkflowReport<T> report)
    {
        if (report.Termination != WorkflowTermination.Complete
            && !(report.Termination == WorkflowTermination.Cancelled && report.CallerCancellationAtPrimaryFailure != false
                && RegisteredDevices.RunCancellation.IsCancellationRequested && report.Cleanup.All(outcome => outcome.Succeeded)))
            RegisteredDevices.ReportFailure(Name + " / workflow",
                new WorkflowExecutionException(report.Termination, report.CallerCancellationAtPrimaryFailure, report.PrimaryFailure));
        return report;
    }

    internal void InterruptRetry()
    {
        RegisteredConnection? active;
        lock (_sync) active = _connection;
        active?.Journal?.Interrupt(active);
    }
}
