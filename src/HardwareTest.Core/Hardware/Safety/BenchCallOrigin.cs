namespace HardwareTest.Core.Hardware.Safety;

internal enum BenchOriginKind { SafetyCallback, StopControl, Teardown, CallbackDelivery }

// Denial-only provenance. It grants no transport permission. A stale captured
// context stays unable to mint ordinary work or a new central safety action.
internal sealed class BenchCallOrigin(BenchOriginKind kind, object? lifetimeOwner = null, object? acceptedAction = null)
{
    private static readonly AsyncLocal<BenchCallOrigin?> Flowed = new();
    [ThreadStatic] private static PhysicalLink? _physical;
    [ThreadStatic] private static int _publicationDepth;
    internal static PublicationScope EnterPublication()
    {
        var previous = _publicationDepth; _publicationDepth++;
        return new(previous);
    }
    internal readonly ref struct PublicationScope(int previous)
    { public void Dispose() => _publicationDepth = previous; }
    internal static bool IsOwnedFlow(BenchCallOrigin expected)
    {
        if (_publicationDepth != 0 || !expected.Active || !ReferenceEquals(Flowed.Value, expected)) return false;
        for (var link = _physical; link is not null; link = link.Previous)
            if (!ReferenceEquals(link.Origin, expected)) return false;
        return true;
    }
    internal static bool IsSynchronousOwned(BenchCallOrigin expected)
    {
        if (_publicationDepth != 0 || !expected.Active || !ReferenceEquals(Flowed.Value, expected) || _physical is null) return false;
        for (var link = _physical; link is not null; link = link.Previous)
            if (!ReferenceEquals(link.Origin, expected)) return false;
        return true;
    }
    private int _active = 1;
    internal BenchOriginKind Kind { get; } = kind;
    private readonly object? _lifetimeOwner = lifetimeOwner;
    private readonly object? _acceptedAction = acceptedAction;
    internal bool Active => Volatile.Read(ref _active) != 0;
    internal void Retire() => Volatile.Write(ref _active, 0);
    internal static bool DeniesNewAuthority => _publicationDepth != 0 || _physical is not null || Flowed.Value is not null;
    internal static bool CanReportRetirement(object owner)
    {
        if (_publicationDepth != 0) return false;
        static bool Matches(BenchCallOrigin origin, object expected)
        {
            return origin.Active && origin.Kind is BenchOriginKind.StopControl or BenchOriginKind.SafetyCallback
            && ReferenceEquals(origin._lifetimeOwner, expected);
        }

        for (var link = _physical; link is not null; link = link.Previous)
            if (!Matches(link.Origin, owner)) return false;
        return Flowed.Value is not { } flowed || Matches(flowed, owner);
    }
    internal static bool IsSynchronousTarget(object owner)
    {
        if (_publicationDepth != 0) return false;
        static bool Matches(BenchCallOrigin origin, object expected)
        {
            return origin.Active && origin.Kind == BenchOriginKind.SafetyCallback
            && ReferenceEquals(origin._lifetimeOwner, expected);
        }

        if (_physical is null) return false;
        for (var link = _physical; link is not null; link = link.Previous)
            if (!Matches(link.Origin, owner)) return false;
        return Flowed.Value is not { } flowed || Matches(flowed, owner);
    }
    internal static bool CanCloseAcceptedAction(object action)
    {
        if (_publicationDepth != 0) return false;
        static bool Matches(BenchCallOrigin origin, object expected)
        {
            return origin.Active && origin.Kind == BenchOriginKind.SafetyCallback
            && ReferenceEquals(origin._acceptedAction, expected);
        }

        if (_physical is null) return false;
        for (var link = _physical; link is not null; link = link.Previous)
            if (!Matches(link.Origin, action)) return false;
        return Flowed.Value is not { } flowed || Matches(flowed, action);
    }
    internal static bool DeniesWait
    {
        get
        {
            if (_publicationDepth != 0) return true;
            for (var link = _physical; link is not null; link = link.Previous)
                if (link.Origin.Active) return true;
            return Flowed.Value?.Active == true;
        }
    }
    internal static void EnsureCanWait()
    {
        if (DeniesWait) throw new InvalidOperationException("A bench callback or teardown cannot join a completion that may depend on it.");
    }

    // Context-restoring callbacks need a physical guard at their ACTUAL
    // synchronous delivery boundary, including after an owned async suspension.
    // Ambient flow alone cannot protect CancellationToken registration contexts.
    internal static void DeliverCancellation(CancellationTokenSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var delivery = EnterDelivery(); source.Cancel();
    }
    internal static void DisposeResource(IDisposable resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        using var delivery = EnterDelivery(); resource.Dispose();
    }
    internal static bool IsSynchronousDelivery(object owner)
    {
        if (_publicationDepth != 0) return false;
        static bool Matches(BenchCallOrigin origin, object expected)
        {
            return origin.Active && origin.Kind == BenchOriginKind.CallbackDelivery
            && ReferenceEquals(origin._lifetimeOwner, expected);
        }

        if (_physical is null) return false;
        for (var link = _physical; link is not null; link = link.Previous)
        {
            if (ReferenceEquals(link, _physical)) { if (!Matches(link.Origin, owner)) return false; }
            else if (!link.Origin.Active || link.Origin.Kind != BenchOriginKind.Teardown)
            {
                return false;
            }
        }
        return Flowed.Value is { } flowed && Matches(flowed, owner);
    }
    internal static IDisposable EnterDelivery(object? lifetimeOwner = null)
    {
        _ = RequireLiveOrigin();
        var delivery = new BenchCallOrigin(BenchOriginKind.CallbackDelivery, lifetimeOwner);
        var scope = new DeliveryScope(delivery);
        try
        {
            scope.Flowed = delivery.EnterFlowed(); scope.Physical = delivery.EnterPhysical(); return scope;
        }
        catch { scope.Dispose(); throw; }
    }
    private static BenchCallOrigin RequireLiveOrigin()
    {
        if (_publicationDepth != 0) throw new InvalidOperationException("Trusted failure publication cannot deliver callbacks or disposal.");
        var origin = Flowed.Value ?? _physical?.Origin;
        if (origin is null || !origin.Active) throw new InvalidOperationException("This operation requires its actual live denial-only owner.");
        return origin;
    }

    internal IDisposable EnterFlowed()
    {
        var previous = Flowed.Value;
        var scope = new FlowedScope(previous);
        Flowed.Value = this;
        return scope;
    }
    internal IDisposable EnterPhysical()
    {
        var previous = _physical;
        var link = new PhysicalLink(this, previous); var scope = new PhysicalScope(previous);
        _physical = link;
        return scope;
    }

    // Queue ownership is provided by the caller's preallocated obligation. No
    // inherited station/SDK execution context reaches this entry. The dedicated
    // initial thread keeps synchronous cancellation independent of an adapter.
    // Supported starters and teardown code use the concrete guarded delivery
    // methods above for context-restoring callbacks after any async suspension.
    // Only private observation registration belongs here. Restore the caller's
    // flow BEFORE any actual worker handoff, so restoration failure cannot race
    // a running worker against a caller-side no-entry receipt.
    internal static Task PrepareObserver(Func<Task> observer)
    {
        if (ExecutionContext.IsFlowSuppressed()) return observer();
        using (ExecutionContext.SuppressFlow()) return observer();
    }

    internal static void QueueOwned(Func<Task> action, BenchOriginKind kind, object? lifetimeOwner = null, object? acceptedAction = null, Action<Exception>? entryFailure = null)
    {
        void Entry()
        {
            try { _ = RunOwned(action, kind, lifetimeOwner, acceptedAction, entryFailure); }
            catch (Exception error) when (entryFailure is not null) { entryFailure(error); }
        }
        // Allocate/configure before launch. UnsafeStart carries no caller EC
        // and requires no allocating flow restoration after the worker starts.
        // A synchronous failure therefore cannot race a caller-side restore
        // failure against a worker that already owns the same completion.
        var thread = new Thread(Entry) { IsBackground = true };
        thread.UnsafeStart();
    }
    private static async Task RunOwned(Func<Task> action, BenchOriginKind kind, object? lifetimeOwner, object? acceptedAction, Action<Exception>? entryFailure)
    {
        try
        {
            var origin = new BenchCallOrigin(kind, lifetimeOwner, acceptedAction);
            try
            {
                using var flowed = origin.EnterFlowed();
                Task owned;
                using (origin.EnterPhysical()) owned = action() ?? throw new InvalidOperationException("Owned work returned no task.");
                await owned.ConfigureAwait(false);
            }
            finally { origin.Retire(); }
        }
        catch (Exception error) when (entryFailure is not null) { entryFailure(error); }
    }
    private sealed record PhysicalLink(BenchCallOrigin Origin, PhysicalLink? Previous);
    private sealed class DeliveryScope(BenchCallOrigin origin) : IDisposable
    {
        internal IDisposable? Flowed, Physical;
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Physical?.Dispose(); } finally { try { Flowed?.Dispose(); } finally { origin.Retire(); } }
        }
    }
    private sealed class PhysicalScope(PhysicalLink? previous) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) _physical = previous;
        }
    }
    private sealed class FlowedScope(BenchCallOrigin? previous) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Flowed.Value = previous;
        }
    }
}
