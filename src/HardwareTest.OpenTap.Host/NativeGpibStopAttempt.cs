namespace HardwareTest.OpenTap.Host;

/// Attempt-owned stop work. The next run cannot start while a vendor stop call is outstanding.
internal sealed class NativeGpibStopAttempt(Action<uint> clearBoard, Action retire) : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly Dictionary<uint, int> _active = [];
    private Task? _work;
    private bool _retired;

    internal Action? Track(uint board)
    {
        lock (_sync)
        {
            if (_retired || _work is not null) return null;
            _active[board] = _active.GetValueOrDefault(board) + 1;
        }
        return () => Release(board);
    }

    internal void RequestStop()
    {
        lock (_sync)
        {
            if (_retired || _work is not null) return;
            _work = Task.WhenAll(_active.Keys.Select(board => Task.Run(() => ClearIfOwned(board))));
        }
    }

    private void ClearIfOwned(uint board)
    {
        lock (_sync)
        {
            if (_retired || !_active.ContainsKey(board)) return;
        }
        clearBoard(board);
    }

    private void Release(uint board)
    {
        lock (_sync)
        {
            if (_active[board] == 1) _ = _active.Remove(board);
            else _active[board]--;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? work;
        lock (_sync)
        {
            _retired = true;
            work = _work;
        }
        try { if (work is not null) await work.ConfigureAwait(false); }
        finally { retire(); }
    }
}
