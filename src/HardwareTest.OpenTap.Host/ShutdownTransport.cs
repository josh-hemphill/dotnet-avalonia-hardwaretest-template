using HardwareTest.Core.Hardware;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Instruments;

namespace HardwareTest.OpenTap.Host;

// One instance per retained connector. Never flow authority via AsyncLocal,
// the run token or a public callback. Only the synchronous SDK call on the
// drained private handle can use this path.
internal sealed class ShutdownTransport(WorkerStopWatchdog watchdog)
{
    private Thread? _thread;
    private CancellationToken _deadline;
    internal bool OnOwnerThread => ReferenceEquals(_thread, Thread.CurrentThread);

    internal bool DisableAndVerify(RegisteredInstrument.ShutdownLease lease, CancellationToken deadline)
    {
        if (watchdog.Remaining <= TimeSpan.Zero) throw new TimeoutException();
        _deadline = deadline;
        _thread = Thread.CurrentThread;
        try
        {
            var verified = lease.DisableAndVerify(_deadline);
            _deadline.ThrowIfCancellationRequested();
            return verified && watchdog.Remaining > TimeSpan.Zero;
        }
        finally { _thread = null; }
    }

    internal CancellationTokenSource BeginTransfer(IVisaSession session, int configured)
    {
        var timeout = Math.Min(configured, (int)watchdog.Remaining.TotalMilliseconds);
        if (timeout < IviVisaSessionFactory.MinIoTimeoutMilliseconds)
            throw new TimeoutException("Insufficient shutdown time for another transfer.");
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_deadline);
        try
        {
            cancellation.CancelAfter(timeout);
            session.ConfigureTimeoutAsync(timeout, cancellation.Token).GetAwaiter().GetResult();
            cancellation.Token.ThrowIfCancellationRequested();
            if (watchdog.Remaining <= TimeSpan.Zero) throw new TimeoutException();
            return cancellation;
        }
        catch { cancellation.Dispose(); throw; }
    }
}
