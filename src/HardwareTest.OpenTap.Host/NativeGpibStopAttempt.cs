namespace HardwareTest.OpenTap.Host;

/// Attempt-owned stop work. The next run cannot start while a vendor stop call is outstanding.
internal sealed class NativeGpibStopAttempt(Action<uint> clearBoard, Action retire) : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly Dictionary<uint, Board> _active = [];
    private Task? _work;
    private bool _retired;

    private sealed class Board
    {
        internal int Owners;
        internal TaskCompletionSource? ClearCompleted;
    }

    internal Action? Track(uint board)
    {
        lock (_sync)
        {
            if (_retired || _work is not null) return null;
            if (!_active.TryGetValue(board, out var state)) _active.Add(board, state = new Board());
            state.Owners++;
        }
        return () => Release(board);
    }

    internal void RequestStop()
    {
        lock (_sync)
        {
            if (_retired || _work is not null) return;
            // Provider reads may park the Worker thread pool. Each board needs an independent call.
            _work = Task.WhenAll(_active.Keys.Select(board => Task.Factory.StartNew(() => ClearIfOwned(board),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
        }
    }

    private void ClearIfOwned(uint board)
    {
        TaskCompletionSource completed;
        lock (_sync)
        {
            if (_retired || !_active.TryGetValue(board, out var state)) return;
            state.ClearCompleted = completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        try { clearBoard(board); }
        finally { _ = completed.TrySetResult(); }
    }

    private void Release(uint board)
    {
        Task? clear;
        lock (_sync)
        {
            var state = _active[board];
            clear = state.ClearCompleted?.Task;
            if (--state.Owners == 0) _ = _active.Remove(board);
        }
        // Resource close keeps its native claim until a committed clear finishes.
        clear?.GetAwaiter().GetResult();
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
