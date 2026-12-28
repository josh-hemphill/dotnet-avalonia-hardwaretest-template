namespace HardwareTest.Tests.OpenTap;

/// A clock that moves only when the test says so.
internal sealed class ManualTime : TimeProvider
{
    private readonly TaskCompletionSource _counting = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _ticks;
    private int _reads;

    /// A wait reads the time once to start its clock. Its second read shows that the control owns that clock.
    public Task Counting => _counting.Task;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp()
    {
        BeforeRead?.Invoke();
        if (Interlocked.Increment(ref _reads) == 2) _ = _counting.TrySetResult();
        var ticks = Interlocked.Add(ref _ticks, PerRead.Ticks) - PerRead.Ticks;
        AfterRead?.Invoke();
        return ticks;
    }

    /// Runs before a read returns, to stop a thread at that point.
    public Action? BeforeRead { get; set; }

    /// Runs after the time is taken and before the caller has it.
    public Action? AfterRead { get; set; }

    /// Time that passes after every read, so that two reads for one decision disagree.
    public TimeSpan PerRead { get; set; }

    public void Advance(double seconds) => _ = Interlocked.Add(ref _ticks, TimeSpan.FromSeconds(seconds).Ticks);
}
