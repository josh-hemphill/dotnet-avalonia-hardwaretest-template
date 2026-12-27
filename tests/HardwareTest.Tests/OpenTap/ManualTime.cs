namespace HardwareTest.Tests.OpenTap;

/// A clock that moves only when the test says so.
internal sealed class ManualTime : TimeProvider
{
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    public void Advance(double seconds) => _ = Interlocked.Add(ref _ticks, TimeSpan.FromSeconds(seconds).Ticks);
}
