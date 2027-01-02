using HardwareTest.Core.Crash;
using HardwareTest.Core.Engine;

namespace HardwareTest.Crash;

/// The safe stop of a crashing Operator. The crash handler waits at most two seconds for it, and the process ends soon after.
internal static class CrashSafeStop
{
    /// How long a step may hold up the next one. All three start well inside the two seconds, even if each one hangs,
    /// as long as the system can create threads.
    private static readonly TimeSpan HeadStart = TimeSpan.FromMilliseconds(500);

    /// Starts the steps in this order. A step that throws or hangs does not keep the later ones from starting.
    /// Returns when all have ended, so the caller has to limit its wait.
    public static SafeStopOutcome Attempt(
        SafetyAttemptObservation observation,
        Func<ISafetyController> safety,
        Action requestRunStop,
        Action abortWorkerRun,
        TaskScheduler? threads = null)
    {
        Task[] steps =
        [
            Start(() => SafeIdle(observation, safety), threads),
            Start(requestRunStop, threads),
            Start(abortWorkerRun, threads),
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

    private static Task Start(Action step, TaskScheduler? threads)
    {
        void Run()
        {
            try { step(); }
            catch { /* The other steps still have to run. */ }
        }

        Task task;
        try
        {
            // A thread of its own: a crash may leave the thread pool without a free one.
            task = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, threads ?? TaskScheduler.Default);
        }
        catch
        {
            // The system has no thread left, perhaps the reason for the crash. Without one, the steps run one after another.
            Run();
            return Task.CompletedTask;
        }
        _ = task.Wait(HeadStart);
        return task;
    }
}
