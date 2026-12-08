namespace HardwareTest.Core.Hardware.Safety;

// A single exact local operation. Once retired it cannot be rebound to another
// attempt, even if no emergency ever changes the shared epoch.
internal interface IBenchForwardCheck { bool TryCommit(); }
internal sealed class BenchForwardGrant : IDisposable, IBenchForwardCheck
{
    private readonly BenchEpochPage.Pin _page;
    private readonly long _expectedEpoch;
    private readonly ParentLifetimeWitness? _parent;
    private readonly object? _ownerKey;
    private int _retired;
    private int _released;
    internal Guid OperationId { get; } = Guid.NewGuid();
    private BenchForwardGrant(BenchEpochPage.Pin page, long expectedEpoch, ParentLifetimeWitness? parent, object? ownerKey = null)
    {
        if (expectedEpoch <= 0 || (expectedEpoch & 1) != 0) throw new ArgumentOutOfRangeException(nameof(expectedEpoch));
        _page = page; _expectedEpoch = expectedEpoch; _parent = parent; _ownerKey = ownerKey;
    }
    internal static BenchForwardGrant ForParent(BenchEpochWriter writer, object? ownerKey = null)
    {
        if (BenchSafetyCoordinator.DeniesOrdinaryAuthority) throw new InvalidOperationException("Unprivileged callbacks cannot mint a forward grant.");
        var pin = writer.RetainLifetime();
        try { return new(pin, writer.OpenEpoch, null, ownerKey); }
        catch { pin.Dispose(); throw; }
    }
    internal static BenchForwardGrant ForChild(BenchEpochPage page, long expectedEpoch, ParentLifetimeWitness parent)
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (BenchSafetyCoordinator.DeniesOrdinaryAuthority) throw new InvalidOperationException("Unprivileged callbacks cannot mint a forward grant.");
        if (!parent.IsAlive) throw new InvalidOperationException("Parent lifetime is not confirmed.");
        if (page.CreatorProcessId != parent.ParentProcessId) throw new InvalidDataException("Admission page and parent lifetime differ.");
        var pin = page.Acquire();
        try
        {
            if (!pin.TryRead(out var actual) || actual != expectedEpoch || actual <= 0 || (actual & 1) != 0)
                throw new InvalidDataException("Admission descriptor is not the exact current open epoch.");
            return new(pin, expectedEpoch, parent);
        }
        catch { pin.Dispose(); throw; }
    }
    internal void Retire()
    {
        if (BenchSafetyCoordinator.DeniesOrdinaryAuthority) throw new InvalidOperationException("Callbacks cannot retire ordinary forward authority.");
        _ = Interlocked.Exchange(ref _retired, 1);
    }
    internal bool TryCommit()
    {
        if (BenchSafetyCoordinator.DeniesOrdinaryAuthority) return false;
        return SourceStillOpen();
    }
    // Root-only bookkeeping, keyed before the grant is issued. Neither method
    // grants forwarding permission to a denial-origin caller. In particular,
    // SourceStillOpen is used only to settle the preaccepted startup result.
    internal bool ValidateOwnedSource(object key) { RequireOwner(key); return SourceStillOpen(); }
    internal void RetireOwned(object key) { RequireOwner(key); _ = Interlocked.Exchange(ref _retired, 1); }
    private void RequireOwner(object key)
    {
        if (_ownerKey is null || !ReferenceEquals(_ownerKey, key))
            throw new InvalidOperationException("Forward-grant bookkeeping has no matching parent owner.");
    }
    private bool SourceStillOpen()
    {
        if (Volatile.Read(ref _retired) != 0) return false;
        if (!_page.TryRead(out var epoch)) return false;
        if (epoch != _expectedEpoch) return false;
        if (_parent is not null && !_parent.IsAlive) return false;
        // This ordered postcheck is mandatory: an earlier Active check alone
        // misses retirement between that check and an unchanged epoch sample.
        return _page.IsAvailable && Volatile.Read(ref _retired) == 0;
    }
    bool IBenchForwardCheck.TryCommit() => TryCommit();
    public void Dispose()
    {
        Retire();
        if (Interlocked.Exchange(ref _released, 1) == 0) _page.Dispose();
    }
}
