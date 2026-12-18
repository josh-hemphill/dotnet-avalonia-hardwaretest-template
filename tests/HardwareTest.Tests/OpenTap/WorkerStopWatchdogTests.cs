using System.Diagnostics;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class WorkerStopWatchdogTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejected_progress_arms_the_parent_without_an_operator_stop(bool selected)
    {
        using var temp = new TempDataDirectory();
        var safety = new Safety();
        using var client = new OpenTapWorkerClient(Settings(temp.Path), safety: safety, killTimeout: TimeSpan.FromSeconds(1));
        await client.LoadPlanShapeAsync(PlanShapeFixtures.HangForeverName);
        var observer = new RejectHang();
        var run = selected
            ? client.RunSelectionAsync(Assert.Single(client.StepTree).Path, observer, runId: "same-label")
            : client.RunAsync(observer, runId: "same-label");
        await observer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var result = await run.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(RunResult.Cancelled, result.Result);
        Assert.Equal("same-label", result.RunId);
        Assert.Equal(1, safety.Calls);
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        Assert.Equal(RunResult.Passed, (await client.RunAsync(runId: "same-label")).Result);
        Assert.Equal(1, safety.Calls);
    }

    [Fact]
    public async Task Stop_rpc_is_bound_to_the_active_request_and_can_pass_blocked_progress()
    {
        using var temp = new TempDataDirectory();
        using var process = await HangingWorker(temp.Path);
        var generation = process.Generation;
        var timeout = TimeSpan.FromSeconds(1);
        var entered = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var calls = 0;
        var run = process.RequestGeneration(generation, WorkerProtocol.Run, new WorkerRunRequest(),
            WorkerJsonContext.Default.WorkerRunRequest, CancellationToken.None, message =>
            {
                if (IsHang(message) && entered.TrySetResult(message.Id))
                    Assert.True(release.Wait(TimeSpan.FromSeconds(30)));
            }, "27", timeout, origin =>
            {
                _ = Interlocked.Increment(ref calls);
                _ = armed.TrySetResult();
                return origin;
            });
        var id = await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var notice = new WorkerStopNotice(id, "27", Stopwatch.GetTimestamp(), timeout.Ticks);
        try
        {
            Assert.Null(process.ArmStopWatchdog(generation - 1, notice));
            Assert.Null(process.ArmStopWatchdog(generation, notice with { Id = id + 1 }));
            Assert.Null(process.ArmStopWatchdog(generation, notice with { RunAttempt = "26" }));
            Assert.Null(process.ArmStopWatchdog(generation, notice with { RunAttempt = "027" }));
            Assert.Null(process.ArmStopWatchdog(generation, notice with { TimeoutTicks = timeout.Ticks + 1 }));
            Assert.Null(process.ArmStopWatchdog(generation, notice with { StartedAt = long.MaxValue }));
            Assert.Null(process.ArmStopWatchdog(generation, notice with { StartedAt = 1 }));
            Assert.Null(process.ArmStopWatchdog(generation, null));
            Assert.Equal(0, calls);
            for (var i = 0; i < 2; i++)
            {
                var reply = await process.RequestGeneration(generation, WorkerProtocol.Abort, new WorkerAbortRequest(),
                    WorkerJsonContext.Default.WorkerAbortRequest, CancellationToken.None, runAttempt: "27").WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(reply.Ok, reply.Error);
            }
            await armed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, calls);
            Assert.False(run.IsCompleted);
        }
        finally
        {
            release.Set();
            process.KillTree();
        }
        _ = await Assert.ThrowsAsync<OpenTapWorkerProcessException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Null(process.ArmStopWatchdog(generation, notice));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Isolated_worker_exits_when_parent_does_not_enforce_a_stop(bool acknowledge)
    {
        using var temp = new TempDataDirectory();
        using var process = await HangingWorker(temp.Path);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = process.RequestGeneration(process.Generation, WorkerProtocol.Run, new WorkerRunRequest(),
            WorkerJsonContext.Default.WorkerRunRequest, CancellationToken.None, message =>
            {
                if (!IsHang(message)) return;
                _ = entered.TrySetResult();
                throw new InvalidOperationException("Prompt observer failed");
            }, "1", TimeSpan.FromSeconds(1), started =>
            {
                _ = requested.TrySetResult();
                // Even a confirmed arm must not strand a worker if the parent then hangs.
                return acknowledge ? started : null;
            });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _ = await Assert.ThrowsAsync<OpenTapWorkerProcessException>(() => run.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.True(await process.WaitForExitGenerationAsync(process.Generation, TimeSpan.FromSeconds(5)));
        Assert.False(process.IsAlive);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-id")]
    [InlineData("wrong-attempt")]
    [InlineData("wrong-timeout")]
    [InlineData("wrong-origin")]
    [InlineData("future")]
    [InlineData("expired")]
    [InlineData("lost")]
    [InlineData("late")]
    public async Task Only_a_matching_timely_receipt_can_establish_a_budget(string scenario)
    {
        var pending = new TaskCompletionSource<WorkerStopReceipt?>(TaskCreationOptions.RunContinuationsAsynchronously);
        WorkerStopNotice? actual = null;
        var watchdog = new WorkerStopWatchdog(3, "42", TimeSpan.FromSeconds(1), (request, _) =>
        {
            actual = request;
            if (scenario == "lost") throw new IOException("Parent disconnected");
            if (scenario == "late") return pending.Task;
            return Task.FromResult<WorkerStopReceipt?>(scenario switch
            {
                "missing" => null,
                "wrong-id" => new(request with { Id = 7 }, request.StartedAt),
                "wrong-attempt" => new(request with { RunAttempt = "43" }, request.StartedAt),
                "wrong-timeout" => new(request with { TimeoutTicks = 1 }, request.StartedAt),
                "wrong-origin" => new(request with { StartedAt = 1 }, request.StartedAt),
                "future" => new(request, long.MaxValue),
                "expired" => new(request, request.StartedAt - Stopwatch.Frequency),
                _ => throw new ArgumentOutOfRangeException(nameof(scenario))
            });
        }, null);
        watchdog.Start();
        Assert.False(await watchdog.Confirmation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.NotNull(actual);
        pending.SetResult(new(actual, actual.StartedAt));
        watchdog.Start();
        Assert.False(await watchdog.Confirmation);
        Assert.Equal(TimeSpan.Zero, watchdog.Remaining);
        watchdog.Complete();
    }

    [Theory]
    [InlineData(1000, 500)]
    [InlineData(120000, 4000)]
    public async Task Internal_abort_joins_the_earlier_parent_clock_and_completion_revokes_the_budget(int timeout, int maximum)
    {
        var calls = 0;
        var watchdog = new WorkerStopWatchdog(3, "42", TimeSpan.FromMilliseconds(timeout), (request, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult<WorkerStopReceipt?>(new(request, request.StartedAt - Stopwatch.Frequency / 10));
        }, null);
        using var state = new OpenTapRunControlState { StopWatchdog = watchdog };
        state.BeginRun(CancellationToken.None);
        state.Abort();
        Assert.True(await watchdog.Confirmation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(state.IsCancellationRequested);
        var first = watchdog.Remaining;
        Assert.InRange(first, TimeSpan.FromTicks(1), TimeSpan.FromMilliseconds(maximum - 99));
        state.Abort();
        Assert.True(watchdog.Remaining <= first);
        watchdog.Disconnect();
        Assert.Equal(TimeSpan.Zero, watchdog.Remaining);
        watchdog.Complete();
        watchdog.Start();
        Assert.Equal(TimeSpan.Zero, watchdog.Remaining);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Completion_cannot_be_reopened_by_a_late_reply_or_stop()
    {
        var pending = new TaskCompletionSource<WorkerStopReceipt?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource<WorkerStopNotice>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchdog = new WorkerStopWatchdog(1, "3", TimeSpan.FromSeconds(8), (notice, _) =>
        {
            sent.SetResult(notice);
            return pending.Task;
        }, null);
        watchdog.Start();
        var notice = await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        watchdog.Complete();
        pending.SetResult(new(notice, notice.StartedAt));
        watchdog.Start();
        Assert.False(await watchdog.Confirmation);
        Assert.Equal(TimeSpan.Zero, watchdog.Remaining);
    }

    private static bool IsHang(WorkerEnvelope message)
        => WorkerProtocol.ReadPayload(message, WorkerJsonContext.Default.OpenTapProgress)?.Event?.Name == "hang-entered";

    private static async Task<OpenTapWorkerProcess> HangingWorker(string directory)
    {
        var process = new OpenTapWorkerProcess();
        try
        {
            await process.StartAsync(Settings(directory), CancellationToken.None);
            var loaded = await process.Request(WorkerProtocol.LoadPlanShape, new WorkerFixtureRequest
            {
                FixtureFileName = PlanShapeFixtures.HangForeverName
            }, WorkerJsonContext.Default.WorkerFixtureRequest, CancellationToken.None);
            Assert.True(loaded.Ok, loaded.Error);
            return process;
        }
        catch { process.Dispose(); throw; }
    }

    private static AppSettings Settings(string directory) => new()
    {
        UseMockVisa = true,
        CrashEnabled = false,
        DataDirectory = directory,
        OpenTapWorkerKillTimeoutMilliseconds = AppSettings.MaxOpenTapWorkerKillTimeoutMilliseconds
    };

    private sealed class RejectHang : IProgress<OpenTapProgress>
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Report(OpenTapProgress progress)
        {
            if (progress.Event?.Name == "hang-entered" && Entered.TrySetResult())
                throw new InvalidOperationException("Progress observer failed");
        }
    }

    private sealed class Safety : ISafetyController
    {
        internal int Calls;
        public bool IsArmed => false;
        public string StatusText => "Test only";
        public IReadOnlyList<string> Channels => [];
        public void SafeIdle() => _ = Interlocked.Increment(ref Calls);
    }
}
