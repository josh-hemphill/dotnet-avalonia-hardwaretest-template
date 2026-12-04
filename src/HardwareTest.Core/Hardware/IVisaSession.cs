namespace HardwareTest.Core.Hardware;

public readonly record struct MeasurementSample(string Channel, DateTimeOffset Timestamp, double Value);

public interface IVisaSession : IAsyncDisposable
{
    string ResourceName { get; }

    /// Bounds blocking IVI FormattedIO; cancellation tokens do not abort a mid-call Write/Query.
    int IoTimeoutMilliseconds { get; set; }

    /// Applies a timeout with cancellable admission when the session uses an I/O gate.
    Task ConfigureTimeoutAsync(int milliseconds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IoTimeoutMilliseconds = milliseconds;
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    Task WriteAsync(string command, CancellationToken cancellationToken = default);
    Task<string> QueryAsync(string command, CancellationToken cancellationToken = default);
}

/// A scope held over a complete SDK operation against the same station VISA gate.
public interface IVisaOperationScope
{
    IDisposable? BeginOperation(CancellationToken cancellationToken);
}

public interface IBoundedVisaQuery
{
    bool SupportsBoundedQuery { get; }
    Task<string> QueryBoundedAsync(string command, int maxBytes, CancellationToken cancellationToken);
}

public interface IVisaSessionFactory
{
    Task<IVisaSession> OpenAsync(string resourceName, CancellationToken cancellationToken = default);
}

/// Serializes all VISA I/O through a single gate so sessions are never used concurrently.
/// Safety stop preempts waiting (not mid-call) acquirers; critical scope is used for safe-shutdown I/O.
public sealed class VisaSessionGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AsyncLocal<bool> _critical = new();
    private readonly AsyncLocal<OperationScope?> _operation = new();
    private CancellationTokenSource _waiterCts = new();
    private readonly object _waiterSync = new();

    /// Cancels tokens used by low-priority WaitAsync callers so Safety Stop can take the gate ASAP.
    public void PreemptWaiters()
    {
        lock (_waiterSync)
        {
            var previous = _waiterCts;
            _waiterCts = new CancellationTokenSource();
            try
            {
                previous.Cancel();
            }
            finally
            {
                previous.Dispose();
            }
        }
    }

    /// Marks the current async flow as critical (safe-shutdown) and preempts waiters.
    public IDisposable BeginCriticalScope()
    {
        PreemptWaiters();
        _critical.Value = true;
        return new CriticalScope(this);
    }

    public IDisposable BeginOperation(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (OwnsOperation) throw new InvalidOperationException("A VISA operation already owns this gate.");
        EnterAsync(cancellationToken).GetAwaiter().GetResult();
        var scope = new OperationScope(this);
        _operation.Value = scope;
        return scope;
    }

    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        if (OwnsOperation)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await action(cancellationToken).ConfigureAwait(false);
        }
        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await action(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    public async Task RunAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        if (OwnsOperation)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await action(cancellationToken).ConfigureAwait(false);
            return;
        }
        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await action(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    internal T RunMaintenance<T>(Func<T> action)
    {
        if (OwnsOperation) return action();
        _gate.Wait();
        try
        {
            return action();
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    // A safety stop may preempt data I/O, but closing an owned session must still drain.
    internal async ValueTask RunCleanupAsync(Func<ValueTask> cleanup)
    {
        if (OwnsOperation)
        {
            await cleanup().ConfigureAwait(false);
            return;
        }
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await cleanup().ConfigureAwait(false);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    /// Waits for the gate using only the caller token (after preempting waiters). Prefer BeginCriticalScope for nested session I/O.
    public async Task<T> RunCriticalAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using (BeginCriticalScope())
        {
            return await RunAsync(action, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task RunCriticalAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        using (BeginCriticalScope())
        {
            await RunAsync(action, cancellationToken).ConfigureAwait(false);
        }
    }

    /// True when a VISA session is actively holding the gate.
    public bool IsBusy => _gate.CurrentCount == 0;

    private async Task EnterAsync(CancellationToken cancellationToken)
    {
        if (_critical.Value)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        CancellationToken waiterToken;
        lock (_waiterSync)
        {
            waiterToken = _waiterCts.Token;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, waiterToken);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
    }

    private bool OwnsOperation => _operation.Value is { Active: true } scope
        && scope.ThreadId == Environment.CurrentManagedThreadId;

    private sealed class OperationScope(VisaSessionGate gate) : IDisposable
    {
        private int _released;
        public int ThreadId { get; } = Environment.CurrentManagedThreadId;
        public bool Active => Volatile.Read(ref _released) == 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            gate._operation.Value = null;
            _ = gate._gate.Release();
        }
    }

    private sealed class CriticalScope(VisaSessionGate owner) : IDisposable
    {
        public void Dispose() => owner._critical.Value = false;
    }
}
