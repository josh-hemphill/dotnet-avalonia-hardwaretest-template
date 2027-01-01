using HardwareTest.Core.Engine;

namespace HardwareTest.Core.Hardware;

/// Controls the effective VISA mock/real mode and enables in-process swapping of factories.
/// Registered as the singleton for IVisaModeController, IVisaSessionFactory, IVisaResourceDiscovery, and IVisaBroker.
public interface IVisaModeController
{
    /// The mode the active factories are actually using (may differ from AppSettings during a refused flip).
    bool EffectiveUseMockVisa { get; }

    /// Raised (synchronously) after a successful in-process mode swap.
    event EventHandler? ModeApplied;

    /// Tries to swap mock↔real factories in-process.
    /// Returns true when the mode is now applied; false when the swap was refused.
    /// <paramref name="statusMessage"/> always carries a human-readable explanation suitable for the Status bar.
    bool TryApply(bool wantMock, out string statusMessage);
}

/// <summary>Execution hosts freeze a controller when native route declarations
/// require one immutable mock/real selection for the Worker lifetime.</summary>
public interface IStableVisaModeConfiguration { void FreezeMode(bool expectedUseMockVisa); }

/// Builds the active factory/discovery pair for a mock-or-real mode.
/// Tests inject stubs for the real branch so CI never loads the IVI native runtime.
public delegate (IVisaSessionFactory Factory, IVisaResourceDiscovery Discovery) VisaModeInnerBuilder(
    bool useMock,
    VisaSessionGate gate,
    Action<string>? onIviError);

/// Delegating façade that forwards IVisaSessionFactory / IVisaResourceDiscovery calls to swappable
/// inners. Swaps are allowed only when no run is active and no broker sessions are open.
public sealed class VisaModeController : IStableVisaModeConfiguration, IVisaModeController, IVisaSessionFactory, IVisaResourceDiscovery, IVisaBroker, IHostClaimedVisaBroker
{
    private readonly VisaSessionGate _gate;
    private readonly IRunControl _runControl;
    private readonly IBenchOperationCoordinator? _bench;
    private readonly Action<string>? _onIviError;
    private readonly VisaModeInnerBuilder _buildInners;
    private readonly object _sync = new();
    private int _openSessions;
    private bool _swapping;

    private bool? _frozenMode;
    private IVisaSessionFactory _factory;
    private IVisaResourceDiscovery _discovery;

    public VisaModeController(
        bool initialUseMockVisa,
        VisaSessionGate gate,
        IRunControl runControl,
        Action<string>? onIviError = null,
        VisaModeInnerBuilder? buildInners = null,
        IBenchOperationCoordinator? bench = null)
    {
        _gate = gate;
        _runControl = runControl;
        _bench = bench;
        _onIviError = onIviError;
        _buildInners = buildInners ?? DefaultBuildInners;
        EffectiveUseMockVisa = initialUseMockVisa;
        (_factory, _discovery) = _buildInners(initialUseMockVisa, gate, onIviError);
    }

    /// <inheritdoc/>
    public bool EffectiveUseMockVisa { get; private set; }

    /// <inheritdoc/>
    public event EventHandler? ModeApplied;

    /// True when at least one broker session has not been disposed.
    public bool HasOpenSessions => Volatile.Read(ref _openSessions) > 0;

    /// <summary>Commissioned route composition holds this controller's mode for its
    /// lifetime. Recreate the execution Worker to change it.</summary>
    public void FreezeMode(bool expectedUseMockVisa)
    {
        lock (_sync)
        {
            if (_swapping || EffectiveUseMockVisa != expectedUseMockVisa)
                throw new InvalidOperationException("VISA mode changed during route composition. Recreate the Worker.");
            if (_frozenMode is { } previous && previous != expectedUseMockVisa)
                throw new InvalidOperationException("VISA mode is already frozen for another configuration.");
            _frozenMode = expectedUseMockVisa;
        }
    }

    /// <inheritdoc/>
    public bool TryApply(bool wantMock, out string statusMessage)
    {
        lock (_sync)
        {
            if (!_swapping && wantMock == EffectiveUseMockVisa)
            { statusMessage = wantMock ? "Mock VISA already effective." : "Real VISA already effective."; return true; }
        }
        IDisposable? lease = null;
        if (_bench is not null && !_bench.TryEnter(BenchOperation.ModeSwap, out lease, out statusMessage))
        {
            return false;
        }

        using (lease)
        {
            return TryApplyCore(wantMock, out statusMessage);
        }
    }

    private bool TryApplyCore(bool wantMock, out string statusMessage)
    {
        if (_runControl.IsRunning)
        {
            statusMessage =
                "Cannot switch VISA mode while a run is active. " +
                "Finish or safety-stop the run, then save again.";
            return false;
        }

        lock (_sync)
        {
            if (!_swapping && wantMock == EffectiveUseMockVisa)
            {
                statusMessage = wantMock ? "Mock VISA already effective." : "Real VISA already effective.";
                return true;
            }
            if (_frozenMode is not null)
            {
                statusMessage = "Commissioned native routes fix this Worker's VISA mode. Recreate the Worker to change it.";
                return false;
            }
            if (_swapping || HasOpenSessions || _gate.IsBusy)
            {
                statusMessage = "Cannot switch VISA mode while VISA opens or sessions are pending, live or unresolved.";
                return false;
            }
            _swapping = true;
        }
        try
        {
            var (newFactory, newDiscovery) = _buildInners(wantMock, _gate, _onIviError);
            lock (_sync)
            {
                _factory = newFactory;
                _discovery = newDiscovery;
                EffectiveUseMockVisa = wantMock;
            }
        }
        finally { lock (_sync) _swapping = false; }

        statusMessage = wantMock
            ? "Mock VISA applied — Instruments will reflect mock resources."
            : "Real VISA applied — Instruments will discover hardware resources.";

        if (ModeApplied is { } observers)
        {
            foreach (EventHandler observer in observers.GetInvocationList().Cast<EventHandler>())
            {
                try { observer(this, EventArgs.Empty); }
                catch (Exception error) { try { _onIviError?.Invoke("VISA mode observer failed: " + error.Message); } catch {/* Preserve committed mode. */} }
            }
        }

        return true;
    }

    /// Forwards to the active inner factory (thread-safe snapshot of current inner).
    public async Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IVisaSessionFactory factory;
        HostBusOwnership.HostSessionClaim claim;
        lock (_sync)
        {
            if (_swapping) throw new InvalidOperationException("A VISA mode swap is in progress.");
            factory = _factory;
            claim = HostBusOwnership.BeginManagedOpen(resourceName);
            // Include pending and unresolved opens in the mode-swap gate.
            _ = Interlocked.Increment(ref _openSessions);
        }
        var trace = InstrumentIoTrace.Begin(claim.OpenAddress, "open");
        try
        {
            var inner = await factory.OpenAsync(claim.OpenAddress, cancellationToken).ConfigureAwait(false);
            claim.MarkLive();
            // A provider that completed despite cancellation still has a real resource to close.
            if (cancellationToken.IsCancellationRequested)
            {
                await inner.DisposeAsync().ConfigureAwait(false);
                claim.ReleaseAfterSuccessfulClose(); ReleaseSession();
                cancellationToken.ThrowIfCancellationRequested();
            }
            trace.Complete();
            return TrackSession(inner, ReleaseSession, claim);
        }
        catch (Exception error) { claim.MarkUnresolved(); trace.Fail(error); throw; }
    }

    private void ReleaseSession() => Interlocked.Decrement(ref _openSessions);

    /// Forwards to the active inner discovery (thread-safe snapshot of current inner).
    public Task<IReadOnlyList<VisaResourceInfo>> FindAsync(CancellationToken cancellationToken = default)
    {
        IVisaResourceDiscovery discovery;
        lock (_sync)
        {
            discovery = _discovery;
        }

        return discovery.FindAsync(cancellationToken);
    }

    private static (IVisaSessionFactory Factory, IVisaResourceDiscovery Discovery) DefaultBuildInners(
        bool useMock,
        VisaSessionGate gate,
        Action<string>? onIviError)
    {
        if (useMock)
        {
            return (new MockVisaSessionFactory(gate), new MockVisaResourceDiscovery());
        }

        return (new IviVisaSessionFactory(gate), new IviVisaResourceDiscovery(onIviError));
    }

    internal static IVisaSession TrackSession(IVisaSession inner, Action released, HostBusOwnership.HostSessionClaim claim)
        => (inner is IVisaOperationScope, inner is IBoundedVisaQuery) switch
        {
            (true, true) => new TrackedFullSession(inner, released, claim),
            (true, false) => new TrackedScopedSession(inner, released, claim),
            (false, true) => new TrackedBoundedSession(inner, released, claim),
            _ => new TrackedVisaSession(inner, released, claim),
        };

    private class TrackedVisaSession(IVisaSession inner, Action released, HostBusOwnership.HostSessionClaim claim) : IVisaSession
    {
        private readonly object _closeSync = new();
        private Task? _close;

        protected IVisaSession Inner { get; } = inner;
        public string ResourceName => Inner.ResourceName;

        public int IoTimeoutMilliseconds
        {
            get => Inner.IoTimeoutMilliseconds;
            set => Inner.IoTimeoutMilliseconds = value;
        }

        public Task ConfigureTimeoutAsync(int milliseconds, CancellationToken cancellationToken = default)
            => Inner.ConfigureTimeoutAsync(milliseconds, cancellationToken);

        public Task WriteAsync(string command, CancellationToken cancellationToken = default)
            => Inner.WriteAsync(command, cancellationToken);

        public Task<string> QueryAsync(string command, CancellationToken cancellationToken = default)
            => Inner.QueryAsync(command, cancellationToken);

        public ValueTask DisposeAsync()
        {
            // Exactly one actual close. Concurrent/reentrant callers refuse while it is active;
            // after terminal every caller observes the cached actual result.
            TaskCompletionSource? start = null;
            Task task;
            lock (_closeSync)
            {
                if (_close is null) { start = new(TaskCreationOptions.RunContinuationsAsynchronously); _close = start.Task; }
                else if (!_close.IsCompleted)
                {
                    return ValueTask.FromException(new InvalidOperationException("Resource close is still active; retain the original close task or retry after terminal."));
                }

                task = _close;
            }
            if (start is not null) _ = CloseInto(start);
            return new(task);
        }
        private async Task CloseInto(TaskCompletionSource terminal)
        {
            var trace = InstrumentIoTrace.Begin(claim.OpenAddress, "close");
            try
            {
                await Inner.DisposeAsync().ConfigureAwait(false);
                trace.Complete();
                claim.ReleaseAfterSuccessfulClose(); released(); _ = terminal.TrySetResult();
            }
            catch (Exception error) { claim.MarkUnresolved(); trace.Fail(error); _ = terminal.TrySetException(error); }
        }
    }
    private sealed class TrackedScopedSession(IVisaSession inner, Action released, HostBusOwnership.HostSessionClaim claim)
        : TrackedVisaSession(inner, released, claim), IVisaOperationScope
    { public IDisposable? BeginOperation(CancellationToken cancellationToken) => ((IVisaOperationScope)Inner).BeginOperation(cancellationToken); }
    private sealed class TrackedBoundedSession(IVisaSession inner, Action released, HostBusOwnership.HostSessionClaim claim)
        : TrackedVisaSession(inner, released, claim), IBoundedVisaQuery
    {
        public bool SupportsBoundedQuery => ((IBoundedVisaQuery)Inner).SupportsBoundedQuery;
        public Task<string> QueryBoundedAsync(string command, int maxBytes, CancellationToken cancellationToken)
            => ((IBoundedVisaQuery)Inner).QueryBoundedAsync(command, maxBytes, cancellationToken);
    }
    private sealed class TrackedFullSession(IVisaSession inner, Action released, HostBusOwnership.HostSessionClaim claim)
        : TrackedVisaSession(inner, released, claim), IBoundedVisaQuery, IVisaOperationScope
    {
        public IDisposable? BeginOperation(CancellationToken cancellationToken) => ((IVisaOperationScope)Inner).BeginOperation(cancellationToken);
        public bool SupportsBoundedQuery => ((IBoundedVisaQuery)Inner).SupportsBoundedQuery;
        public Task<string> QueryBoundedAsync(string command, int maxBytes, CancellationToken cancellationToken)
            => ((IBoundedVisaQuery)Inner).QueryBoundedAsync(command, maxBytes, cancellationToken);
    }
}
