using System.Collections.Concurrent;
using System.Text.Json;
using HardwareTest.Core.Crash;
using HardwareTest.Core.Diagnostics;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Crash;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

// Configures the process-wide crash handler, so nothing may run beside it.
[Collection("OpenTAP catalog fixtures")]
public sealed class CrashSafeStopTests
{
    [Fact]
    public void Hanging_adapter_and_run_stop_do_not_keep_a_crash_from_aborting_the_run()
    {
        using var release = new ManualResetEventSlim();
        var started = new ConcurrentQueue<string>();
        var pooled = true;
        var root = Directory.CreateTempSubdirectory("ht-crash-stop-").FullName;
        var store = new SettingsStore(root);
        var ended = false;
        try
        {
            CrashHandler.Configure(store, BuildInfo.FromEntryAssembly(), safeStopWithEvidence: observation =>
            {
                pooled = Thread.CurrentThread.IsThreadPoolThread;
                var outcome = CrashSafeStop.Attempt(observation,
                    () => new Adapter(() => { started.Enqueue("adapter"); release.Wait(); }),
                    () => { started.Enqueue("run stop"); release.Wait(); },
                    () => started.Enqueue("abort"));
                Volatile.Write(ref ended, true);
                return outcome;
            });

            var dossier = CrashHandler.Capture(new InvalidOperationException("crash"), isFatal: true, source: "test");

            // The crash handler has given up waiting, and the process would end here.
            Assert.False(Volatile.Read(ref ended));
            Assert.Equal(["adapter", "run stop", "abort"], started);
            Assert.False(pooled);
            var report = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(dossier!, "crash.json")), AppJsonContext.Default.CrashReportDocument)!;
            Assert.Equal((SafeStopOutcome.TimedOut, SafetyAttemptStatus.Unverified), (report.SafeStopOutcome, report.SafetyAttempt));
        }
        finally
        {
            release.Set();
            store.AppSettings.CrashEnabled = false;
            CrashHandler.Configure(store, BuildInfo.FromEntryAssembly());
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Working_adapter_finishes_before_the_run_is_stopped()
    {
        var steps = new ConcurrentQueue<string>();
        var observation = new SafetyAttemptObservation();

        var outcome = CrashSafeStop.Attempt(observation,
            () => new Adapter(() => { steps.Enqueue("adapter"); _ = Thread.Yield(); steps.Enqueue("adapter done"); }),
            () => steps.Enqueue("run stop"),
            () => steps.Enqueue("abort"));

        Assert.Equal(["adapter", "adapter done", "run stop", "abort"], steps);
        // The adapter cannot confirm the physical state.
        Assert.Equal((SafeStopOutcome.Failed, SafetyAttemptStatus.Unverified), (outcome, observation.Status));
    }

    [Fact]
    public void Failing_steps_do_not_stop_the_later_ones()
    {
        var aborted = false;
        var observation = new SafetyAttemptObservation();

        var outcome = CrashSafeStop.Attempt(observation,
            () => new Adapter(() => throw new IOException("adapter")),
            () => throw new InvalidOperationException("run stop"),
            () => aborted = true);

        Assert.True(aborted);
        Assert.Equal((SafeStopOutcome.Failed, SafetyAttemptStatus.Failed), (outcome, observation.Status));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Station_without_an_adapter_still_stops_the_run(bool registered)
    {
        var steps = new ConcurrentQueue<string>();
        var observation = new SafetyAttemptObservation();

        var outcome = CrashSafeStop.Attempt(observation,
            () => registered ? new NoOpSafetyController() : throw new InvalidOperationException("not registered"),
            () => steps.Enqueue("run stop"),
            () => steps.Enqueue("abort"));

        Assert.Equal(["run stop", "abort"], steps);
        Assert.Equal((SafeStopOutcome.NotAttempted, SafetyAttemptStatus.NotAttempted), (outcome, observation.Status));
    }

    [Fact]
    public void Crash_from_a_lack_of_threads_still_attempts_every_step()
    {
        var steps = new ConcurrentQueue<string>();

        _ = CrashSafeStop.Attempt(new SafetyAttemptObservation(),
            () => new Adapter(() => { steps.Enqueue("adapter"); throw new IOException("adapter"); }),
            () => steps.Enqueue("run stop"),
            () => steps.Enqueue("abort"),
            new NoThreads());

        Assert.Equal(["adapter", "run stop", "abort"], steps);
    }

    /// Refuses as the default scheduler does when the system cannot create a thread.
    private sealed class NoThreads : TaskScheduler
    {
        protected override void QueueTask(Task task) => throw new OutOfMemoryException();
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
        protected override IEnumerable<Task> GetScheduledTasks() => [];
    }

    private sealed class Adapter(Action safeIdle) : ISafetyController
    {
        public bool IsArmed => true;
        public string StatusText => "test";
        public IReadOnlyList<string> Channels => [];
        public void SafeIdle() => safeIdle();
    }
}
