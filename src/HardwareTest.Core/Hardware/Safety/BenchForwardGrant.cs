namespace HardwareTest.Core.Hardware.Safety;

// A single exact local operation. Once retired it cannot be rebound to another
// attempt, even if no emergency ever changes the shared epoch.
internal interface IBenchForwardCheck { bool TryCommit(); }
internal sealed class BenchForwardGrant : IDisposable, IBenchForwardCheck
{
    private readonly BenchEpochPage.Pin _page;
    private readonly long _expectedEpoch;
    private readonly ParentLifetimeWitness? _parent;
    private int _retired;
    private int _released;
    internal Guid OperationId { get; } = Guid.NewGuid();
    private BenchForwardGrant(BenchEpochPage.Pin page, long expectedEpoch, ParentLifetimeWitness? parent)
    {
        if (expectedEpoch <= 0 || (expectedEpoch & 1) != 0) throw new ArgumentOutOfRangeException(nameof(expectedEpoch));
        _page = page; _expectedEpoch = expectedEpoch; _parent = parent;
    }
    internal static BenchForwardGrant ForParent(BenchEpochWriter writer)
    {
        if (BenchSafetyCoordinator.DeniesOrdinaryAuthority) throw new InvalidOperationException("Unprivileged callbacks cannot mint a forward grant.");
        var pin = writer.RetainLifetime();
        try { return new(pin, writer.OpenEpoch, null); }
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
