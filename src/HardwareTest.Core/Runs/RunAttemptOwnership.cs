namespace HardwareTest.Core.Runs;

/// A process-owned lease covers the interval from provisional save to terminal persistence.
public static class RunAttemptOwnership
{
    public static IDisposable? TryAcquire(string runDirectory)
    {
        _ = Directory.CreateDirectory(runDirectory);
        try
        {
            return new FileStream(Path.Combine(runDirectory, ".active-run.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }
}
