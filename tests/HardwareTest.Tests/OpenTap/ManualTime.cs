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
        if (Interlocked.Increment(ref _reads) == 2) _ = _counting.TrySetResult();
        return Interlocked.Read(ref _ticks);
    }


    public void Advance(double seconds) => _ = Interlocked.Add(ref _ticks, TimeSpan.FromSeconds(seconds).Ticks);
}
