using System.Diagnostics;
using StreamJsonRpc;

namespace HardwareTest.OpenTap.Host.Worker;

// Private RPC on a single local process pipe. Both ends use the same OS monotonic
// counter (Stopwatch), never a wall clock or an operator-supplied public run ID.
public sealed record WorkerStopNotice(long Id, string RunAttempt, long StartedAt, long TimeoutTicks);
public sealed record WorkerStopReceipt(WorkerStopNotice Notice, long ArmedAt);

/// One stop lifetime per admitted execution. No device or cancellation callbacks
/// run on the deadline thread. Only the isolated executable supplies an exit action.
internal sealed class WorkerStopWatchdog(long id, string attempt, TimeSpan timeout,
    Func<WorkerStopNotice, CancellationToken, Task<WorkerStopReceipt?>> request, Action? expire)
{
    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan SafetyGrace = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ReceiptTimeout = TimeSpan.FromMilliseconds(250);
    private readonly object _sync = new();
    private readonly TaskCompletionSource<bool> _confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _started;
    private bool _terminal;
    private bool _expired;
    private bool _disconnected;

    internal Task<bool> Confirmation => _confirmation.Task;

    // Only a live, timely receipt can establish a budget. This is not a
    // teardown authorization. No electrical actions are enabled by a receipt.
    internal TimeSpan Remaining
    {
        get
        {
            lock (_sync)
            {
                if (_terminal || _expired || _disconnected || !Confirmation.IsCompletedSuccessfully || !Confirmation.Result)
                    return TimeSpan.Zero;
                var left = Budget - Stopwatch.GetElapsedTime(_started);
                return left > TimeSpan.Zero ? left : TimeSpan.Zero;
            }
        }
    }

    private TimeSpan Budget => TimeSpan.FromTicks(Math.Min(timeout.Ticks / 2, 4 * TimeSpan.TicksPerSecond));

    internal void Disconnect()
    {
        lock (_sync)
        {
            _disconnected = true;
            _ = _confirmation.TrySetResult(false);
        }
        Start();
    }

    internal void Start()
    {
        WorkerStopNotice notice;
        lock (_sync)
        {
            if (_started != 0 || _terminal) return;
            _started = Stopwatch.GetTimestamp();
            notice = new(id, attempt, _started, timeout.Ticks);
            // Start before cancellation can enter user code or the RPC can block.
            new Thread(Watch) { IsBackground = true, Name = "Worker stop deadline" }.UnsafeStart();
        }
        if (!Confirmation.IsCompleted) _ = ConfirmAsync(notice);
    }

    private async Task ConfirmAsync(WorkerStopNotice notice)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        WorkerStopReceipt? response = null;
        try
        {
            var wait = ReceiptTimeout - Stopwatch.GetElapsedTime(notice.StartedAt);
            if (wait > TimeSpan.Zero && !Confirmation.IsCompleted)
            {
                using var deadline = new CancellationTokenSource(wait);
                response = await request(notice, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) { /* An unsupported, dropped or refused request grants no budget. */ }

        lock (_sync)
        {
            if (Confirmation.IsCompleted) return;
            var now = Stopwatch.GetTimestamp();
            var confirmed = response is { ArmedAt: > 0 } && response.Notice == notice
                && response.ArmedAt <= notice.StartedAt
                && Stopwatch.GetElapsedTime(notice.StartedAt, now) < ReceiptTimeout
                && Stopwatch.GetElapsedTime(response.ArmedAt, now) < Budget;
            if (confirmed) _started = response!.ArmedAt;
            _ = _confirmation.TrySetResult(confirmed);
            Monitor.PulseAll(_sync);
        }
    }

    private void Watch()
    {
        lock (_sync)
        {
            // Leave the existing parent probe and station interlock grace intact,
            // even if its acknowledgement was lost. Never restart on disconnect.
            var limit = timeout + ProbeTimeout + SafetyGrace;
            while (!_terminal)
            {
                var elapsed = Stopwatch.GetElapsedTime(_started);
                if (!Confirmation.IsCompleted && elapsed >= ReceiptTimeout)
                    _ = _confirmation.TrySetResult(false);
                if (expire is null && Confirmation.IsCompleted) return;
                var remaining = (Confirmation.IsCompleted ? limit : ReceiptTimeout) - elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    _expired = true;
                    break;
                }
                _ = Monitor.Wait(_sync, (int)Math.Clamp(Math.Ceiling(remaining.TotalMilliseconds), 1, int.MaxValue));
            }
            if (_terminal) return;
        }
        expire!();
    }

    internal void Complete()
    {
        lock (_sync)
        {
            if (_expired) throw new TimeoutException("Worker execution exceeded its stop deadline.");
            _terminal = true;
            _ = _confirmation.TrySetResult(false);
            Monitor.PulseAll(_sync);
        }
    }

    internal static Task<WorkerStopReceipt?> RequestAsync(JsonRpc rpc, WorkerStopNotice notice, CancellationToken stop)
        => rpc.InvokeWithCancellationAsync<WorkerStopReceipt?>(WorkerProtocol.ArmStopWatchdog, [notice], stop);
}
