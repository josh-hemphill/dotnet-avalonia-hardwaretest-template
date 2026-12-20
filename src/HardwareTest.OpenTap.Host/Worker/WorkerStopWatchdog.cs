using System.Diagnostics;
using StreamJsonRpc;

namespace HardwareTest.OpenTap.Host.Worker;

// Private RPC on a single local process pipe. Both ends use the same OS monotonic
// counter (Stopwatch), never a wall clock or an operator-supplied public run ID.
public sealed record WorkerStopNotice(long Id, string RunAttempt, long StartedAt, long TimeoutTicks);
public sealed record WorkerStopReceipt(WorkerStopNotice Notice, long ArmedAt);

/// One stop lifetime per admitted execution. No device or cancellation callbacks
/// run on the deadline thread. Only the isolated executable supplies an exit action.
internal sealed class WorkerStopWatchdog
{
    private readonly long _id;
    private readonly string _attempt;
    private readonly TimeSpan _timeout;
    private readonly Func<WorkerStopNotice, CancellationToken, Task<WorkerStopReceipt?>> _request;
    private readonly Action? _expire;
    private readonly long _admittedAt;
    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan SafetyGrace = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ReceiptTimeout = TimeSpan.FromMilliseconds(250);
    private readonly object _sync = new();
    private readonly TaskCompletionSource<bool> _confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _shutdown;
    private long _started;
    private long _requestedAt;
    private bool _terminal;
    private bool _expired;
    private bool _disconnected;

    internal WorkerStopWatchdog(long id, string attempt, TimeSpan timeout,
        Func<WorkerStopNotice, CancellationToken, Task<WorkerStopReceipt?>> request, Action? expire,
        long admittedAt = 1, Action<Thread>? launch = null)
    {
        _id = id;
        _attempt = attempt;
        _timeout = timeout;
        _request = request;
        _expire = expire;
        _admittedAt = admittedAt;

        // Reserve the thread before admission. Thread creation can fail under
        // load and must never stand between a stop and ordinary cancellation.
        var thread = new Thread(Watch) { IsBackground = true, Name = "Worker stop deadline" };
        if (launch is null) thread.UnsafeStart();
        else launch(thread);
    }

    internal Task<bool> Confirmation => _confirmation.Task;
    internal bool IsIsolated => _expire is not null;

    // Normal completion and spontaneous failure need the same parent fence
    // as Stop. Join any earlier origin, including time already spent draining.
    internal CancellationToken? ConfirmShutdown()
    {
        if (!IsIsolated) return null;
        Start();
        TimeSpan wait;
        lock (_sync)
        {
            if (_terminal || _expired || _disconnected) return null;
            wait = TimeSpan.FromTicks(Math.Min(
                (ReceiptTimeout - Stopwatch.GetElapsedTime(_requestedAt)).Ticks,
                (Budget - Stopwatch.GetElapsedTime(_started)).Ticks));
        }
        if (!Confirmation.IsCompleted && wait > TimeSpan.Zero) _ = Confirmation.Wait(wait);
        lock (_sync)
        {
            var left = Remaining;
            if (left <= TimeSpan.Zero) return null;
            _shutdown ??= new(left);
            return _shutdown.Token;
        }
    }

    // Only a live, timely receipt can establish a budget. This is not a
    // teardown authorization. No electrical actions are enabled by a receipt.
    internal TimeSpan Remaining
    {
        get
        {
            lock (_sync)
            {
                if (_terminal || _expired || _disconnected || _shutdown?.IsCancellationRequested == true
                    || !Confirmation.IsCompletedSuccessfully || !Confirmation.Result)
                {
                    return TimeSpan.Zero;
                }

                var left = Budget - Stopwatch.GetElapsedTime(_started);
                return left > TimeSpan.Zero ? left : TimeSpan.Zero;
            }
        }
    }

    private TimeSpan Budget => TimeSpan.FromTicks(Math.Min(_timeout.Ticks / 2, 4 * TimeSpan.TicksPerSecond));

    internal void Disconnect()
    {
        lock (_sync)
        {
            _disconnected = true;
            _shutdown?.CancelAfter(TimeSpan.Zero);
            _ = _confirmation.TrySetResult(false);
        }
        Start();
    }

    internal void Start(long? parentOrigin = null)
    {
        lock (_sync)
        {
            if (_terminal || _expired) return;
            var now = Stopwatch.GetTimestamp();
            var origin = parentOrigin is { } stamp && stamp >= _admittedAt && stamp <= now ? stamp : now;
            if (_started != 0)
            {
                if (origin < _started)
                {
                    _started = origin;
                    // Shorten even an in-flight transfer. CancelAfter never
                    // executes a provider callback under the watchdog lock.
                    _shutdown?.CancelAfter(Remaining);
                    Monitor.PulseAll(_sync);
                }
                return;
            }
            _started = origin;
            _requestedAt = now;
            Monitor.PulseAll(_sync);
        }
        if (Confirmation.IsCompleted) return;
        // Receipt submission is optional. Keep it off the deadline thread and
        // never let a failed submission prevent cancellation.
        try { _ = ConfirmAsync(); }
        catch (Exception) { _ = _confirmation.TrySetResult(false); }
    }

    private async Task ConfirmAsync()
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var notice = new WorkerStopNotice(_id, _attempt, _requestedAt, _timeout.Ticks);
        WorkerStopReceipt? response = null;
        try
        {
            var wait = ReceiptTimeout - Stopwatch.GetElapsedTime(notice.StartedAt);
            if (wait > TimeSpan.Zero && !Confirmation.IsCompleted)
            {
                using var deadline = new CancellationTokenSource(wait);
                response = await _request(notice, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) { /* An unsupported, dropped or refused request grants no budget. */ }

        lock (_sync)
        {
            if (_terminal || _expired) return;
            var now = Stopwatch.GetTimestamp();
            // The exit deadline can only shrink, even when receipt or budget
            // has expired. A late reply cannot enable future cleanup.
            var matched = response is not null && response.Notice == notice
                && response.ArmedAt >= _admittedAt && response.ArmedAt <= notice.StartedAt;
            if (matched) _started = Math.Min(_started, response!.ArmedAt);
            var confirmed = matched
                && Stopwatch.GetElapsedTime(notice.StartedAt, now) < ReceiptTimeout
                && Stopwatch.GetElapsedTime(_started, now) < Budget;
            _ = _confirmation.TrySetResult(confirmed);
            Monitor.PulseAll(_sync);
        }
    }

    private void Watch()
    {
        lock (_sync)
        {
            while (!_terminal && _started == 0) _ = Monitor.Wait(_sync);
            if (_terminal) return;
            // Leave the existing parent probe and station interlock grace intact,
            // even if its acknowledgement was lost. Never restart on disconnect.
            var limit = _timeout + ProbeTimeout + SafetyGrace;
            while (true)
            {
                if (_terminal) return;
                var now = Stopwatch.GetTimestamp();
                var receiptLeft = ReceiptTimeout - Stopwatch.GetElapsedTime(_requestedAt, now);
                var remaining = limit - Stopwatch.GetElapsedTime(_started, now);
                if (receiptLeft <= TimeSpan.Zero || remaining <= TimeSpan.Zero)
                    _ = _confirmation.TrySetResult(false);
                if (_expire is null)
                {
                    // An in-process host only bounds confirmation. An elapsed
                    // parent deadline cannot kill it or block terminal drain.
                    if (Confirmation.IsCompleted) return;
                    remaining = receiptLeft;
                }
                else if (remaining <= TimeSpan.Zero)
                {
                    _expired = true;
                    break;
                }
                if (!Confirmation.IsCompleted && receiptLeft < remaining) remaining = receiptLeft;
                _ = Monitor.Wait(_sync, (int)Math.Clamp(Math.Ceiling(remaining.TotalMilliseconds), 1, int.MaxValue));
            }
        }
        _expire();
    }

    internal void Complete()
    {
        lock (_sync)
        {
            if (_expired) throw new TimeoutException("Worker execution exceeded its stop deadline.");
            _terminal = true;
            _shutdown?.Dispose();
            _shutdown = null;
            _ = _confirmation.TrySetResult(false);
            Monitor.PulseAll(_sync);
        }
    }

    internal static Task<WorkerStopReceipt?> RequestAsync(JsonRpc rpc, WorkerStopNotice notice, CancellationToken stop)
        => rpc.InvokeWithCancellationAsync<WorkerStopReceipt?>(WorkerProtocol.ArmStopWatchdog, [notice], stop);
}
