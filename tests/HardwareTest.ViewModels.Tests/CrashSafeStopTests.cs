using System.Collections.Concurrent;
using HardwareTest.Core.Crash;
using HardwareTest.Core.Diagnostics;
using HardwareTest.Core.Engine;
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
        var observation = new SafetyAttemptObservation();
        var root = Directory.CreateTempSubdirectory("ht-crash-stop-").FullName;
        var store = new SettingsStore(root);
        var ended = false;
        try
        {
            CrashHandler.Configure(store, BuildInfo.FromEntryAssembly(), safeStopWithEvidence: _ =>
            {
                var outcome = CrashSafeStop.Attempt(observation,
                    () => new Adapter(() => { started.Enqueue("adapter"); release.Wait(); }),
                    () => { started.Enqueue("run stop"); release.Wait(); },
                    () => started.Enqueue("abort"));
                Volatile.Write(ref ended, true);
                return outcome;
            });

            _ = CrashHandler.Capture(new InvalidOperationException("crash"), isFatal: true, source: "test");

            // The crash handler has given up waiting, and the process would end here.
            Assert.False(Volatile.Read(ref ended));
            Assert.Equal(["adapter", "run stop", "abort"], started);
            Assert.Equal(SafetyAttemptStatus.Unverified, observation.Status);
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
            () => new Adapter(() => { steps.Enqueue("adapter"); Thread.Sleep(50); steps.Enqueue("adapter done"); }),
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

    private sealed class Adapter(Action safeIdle) : ISafetyController
    {
        public bool IsArmed => true;
        public string StatusText => "test";
        public IReadOnlyList<string> Channels => [];
        public void SafeIdle() => safeIdle();
    }
}
