using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;
using InstrumentComponents.Scpi;

namespace HardwareTest.OpenTap.Plugins.Instruments;

public sealed partial class RegisteredInstrument
{
    private ShutdownLease? _shutdown;

    // Only the host can enroll the composed resource. This cannot be serialized,
    // transferred to a replacement connection, or obtained from the plan.
    internal ShutdownLease RetainForShutdown(IScpiConnector connector)
    {
        lock (_sync)
        {
            RequireCompositionOwner();
            if (_compositionOwner is null || _compositionReleased || _shutdown is not null || _opening || _closing
                || IsConnected || _connection is not null || ExecutionPolicy != DeviceExecutionPolicy.LegacySeparateCalls)
            {
                throw new InvalidOperationException("Shutdown requires an unopened, composed direct-call owner.");
            }

            return _shutdown = new(this, connector);
        }
    }

    /// <summary>For plugin finally blocks. Seal this enrolled owner to ordinary work.
    /// The worker decides whether it can perform its predeclared actions after drain.
    /// A request does not execute I/O or confirm shutdown.</summary>
    public void RequestShutdownOnRelease()
    {
        lock (_sync)
        {
            RequireCompositionOwner();
            if (_shutdown is null || _connection is null || _opening || _closing)
                throw new InvalidOperationException("No opened worker shutdown owner.");
            _shutdown.Seal();
        }
    }

    internal sealed class ShutdownLease(RegisteredInstrument owner, IScpiConnector connector)
    {
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private RegisteredConnection? _opened;
        private enum OutputState { Ordinary, DisableAttempted, Disabled, VerificationAttempted, Verified }
        private OutputState _state;
        internal IScpiConnector Connector => connector;
        internal bool Sealed { get; private set; }
        internal Task Drained => _drained.Task;

        // Open, normal dispatch and completion are under the instrument lock.
        internal void Register(RegisteredConnection connection) => _opened = connection;

        internal void BeginNormal(CatalogRequest request)
        {
            if (_state == OutputState.Ordinary)
            {
                if (request is ShutdownRequest or DcPowerSupplyOutputEnableRequest { Channel: 1, Enabled: false })
                    _state = OutputState.DisableAttempted;
                return;
            }
            if (_state == OutputState.Disabled && request is DcPowerSupplyOutputStateQueryRequest { Channel: 1 })
            {
                _state = OutputState.VerificationAttempted;
                return;
            }
            throw new InvalidOperationException("The enrolled output has already entered shutdown.");
        }

        internal void CompleteNormal(CatalogReply reply)
        {
            if (_state == OutputState.DisableAttempted) _state = OutputState.Disabled;
            else if (_state == OutputState.VerificationAttempted && !reply.IntoBoolean()) _state = OutputState.Verified;
        }

        internal void Seal()
        {
            lock (owner._sync)
            {
                Sealed = true;
                ObserveDrain();
            }
        }

        // Called with the owner lock. Only direct calls can enroll, so no
        // manual reservation or procedure can outlive this barrier.
        internal void ObserveDrain()
        {
            if (Sealed && !owner._opening && !owner._closing && owner._procedurePins == 0
                && owner._connection is null or { Active: 0, Recovering: false })
            {
                _ = _drained.TrySetResult();
            }
        }

        // Only these two projected operations can use the shutdown transport.
        // Never call recovery, clear, reopen, retry or dispatch a supplied request.
        internal bool DisableAndVerify(CancellationToken deadline)
        {
            DeviceHandle handle;
            lock (owner._sync)
            {
                if (!Drained.IsCompletedSuccessfully || _opened is null || !ReferenceEquals(_opened, owner._connection)
                    || !ReferenceEquals(this, owner._shutdown) || !owner.IsConnected
                    || owner._handle is not { RecoveryRequired: false, ClosingRequested: false } live)
                {
                    throw new InvalidOperationException("Owner unavailable or quarantined.");
                }

                handle = live;
            }
            deadline.ThrowIfCancellationRequested();
            if (_state == OutputState.Ordinary)
            {
                _state = OutputState.DisableAttempted;
                handle.Invoke(new DcPowerSupplyOutputEnableRequest(1, false), deadline).IntoUnit();
                _state = OutputState.Disabled;
            }
            if (_state == OutputState.Disabled)
            {
                deadline.ThrowIfCancellationRequested();
                _state = OutputState.VerificationAttempted;
                if (!handle.Invoke(new DcPowerSupplyOutputStateQueryRequest(1), deadline).IntoBoolean())
                    _state = OutputState.Verified;
            }
            return _state == OutputState.Verified;
        }

        internal void Release() => owner.CloseCore(this);
    }
}
