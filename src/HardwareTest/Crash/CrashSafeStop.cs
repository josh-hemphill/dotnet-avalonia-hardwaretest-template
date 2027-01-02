using HardwareTest.Core.Crash;
using HardwareTest.Core.Engine;

namespace HardwareTest.Crash;

/// The safe stop of a crashing Operator. The process ends about two seconds after it starts, whatever still runs.
internal static class CrashSafeStop
{
    /// How long a step may hold up the next one. All three start well inside the two seconds, even if each one hangs.
    private static readonly TimeSpan HeadStart = TimeSpan.FromMilliseconds(500);

    /// Starts the steps in this order. A step that throws or hangs does not keep the later ones from starting.
    /// Returns when all have ended, so the caller has to limit its wait.
    public static SafeStopOutcome Attempt(
        SafetyAttemptObservation observation,
        Func<ISafetyController> safety,
        Action requestRunStop,
        Action abortWorkerRun)
    {
        Task[] steps =
        [
            Start(() => SafeIdle(observation, safety)),
            Start(requestRunStop),
            Start(abortWorkerRun),
        ];
        Task.WaitAll(steps);
        return observation.Status == SafetyAttemptStatus.NotAttempted ? SafeStopOutcome.NotAttempted : SafeStopOutcome.Failed;
    }

    private static void SafeIdle(SafetyAttemptObservation observation, Func<ISafetyController> safety)
    {
        // Without an adapter, the observation stays NotAttempted.
        var adapter = safety();
        var real = adapter is not NoOpSafetyController;
        if (real) observation.MarkUnverified();
        try { adapter.SafeIdle(); }
        catch { if (real) observation.MarkFailed(); }
    }

    private static Task Start(Action step)
    {
        // A thread of its own: a crash may leave the thread pool without a free one.
        var task = Task.Factory.StartNew(() =>
        {
            try { step(); }
            catch { /* The other steps still have to run. */ }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _ = task.Wait(HeadStart);
        return task;
    }
}
