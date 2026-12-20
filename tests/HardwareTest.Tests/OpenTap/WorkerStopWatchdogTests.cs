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
    public async Task Safety_thread_refusal_cannot_suppress_stop_or_retirement(bool safetyStop)
    {
        using var temp = new TempDataDirectory();
        var safety = new Safety();
        var scheduler = new RefusingScheduler();
        using var client = new OpenTapWorkerClient(Settings(temp.Path), safety: safety, killTimeout: TimeSpan.FromSeconds(1))
        {
            SafetyScheduler = scheduler
        };
        await client.LoadPlanShapeAsync(PlanShapeFixtures.HangForeverName);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = client.RunAsync(new Progress<OpenTapProgress>(message =>
        {
            if (message.Event?.Name == "hang-entered") _ = entered.TrySetResult();
        }));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        client.Abort(safetyStop);
        Assert.Equal(RunResult.Cancelled, (await run.WaitAsync(TimeSpan.FromSeconds(15))).Result);
        Assert.Equal(1, scheduler.Attempts);
        Assert.Equal(1, safety.Calls);
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        Assert.Equal(RunResult.Passed, (await client.RunAsync()).Result);
        Assert.Equal(1, safety.Calls);
    }

    [Fact]
    public async Task Connection_loss_cannot_observe_exit_before_the_safety_wrapper_enters()
    {
        using var temp = new TempDataDirectory();
        var safety = new Safety();
        var scheduler = new GatedScheduler();
        using var client = new OpenTapWorkerClient(Settings(temp.Path), safety: safety, killTimeout: TimeSpan.FromMilliseconds(200))
        {
            SafetyScheduler = scheduler
        };
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var process = (OpenTapWorkerProcess)typeof(OpenTapWorkerClient).GetField("_process", flags)!.GetValue(client)!;
        var generation = process.Generation;
        var retire = typeof(OpenTapWorkerClient).GetMethod("RetireLostConnectionAsync", flags)!;

        var retirement = (Task)retire.Invoke(client, [generation])!;
        await scheduler.Queued.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        Assert.Equal(0, safety.Calls); Assert.True(process.IsAlive); Assert.Equal(generation, process.Generation); Assert.False(retirement.IsCompleted);

        scheduler.RunQueued();
        await retirement.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, safety.Calls); Assert.False(process.IsAlive); Assert.NotEqual(generation, process.Generation);
    }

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
    public async Task Earlier_worker_notice_shortens_an_existing_parent_timer_without_replacing_its_owner()
    {
        using var temp = new TempDataDirectory();
        var timeout = TimeSpan.FromSeconds(6);
        var safety = new Safety();
        using var client = new OpenTapWorkerClient(Settings(temp.Path), safety: safety, killTimeout: timeout);
        await client.LoadPlanShapeAsync(PlanShapeFixtures.HangForeverName);
        var entered = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = client.RunAsync(new Progress<OpenTapProgress>(message =>
        {
            if (message.Event?.Name == "hang-entered") _ = entered.TrySetResult(Stopwatch.GetTimestamp());
        }));
        var earlier = await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        object Field(string name)
        {
            return typeof(OpenTapWorkerClient).GetField(name, flags)!.GetValue(client)!;
        }

        var process = (OpenTapWorkerProcess)Field("_process");
        var id = (long)typeof(OpenTapWorkerProcess).GetField("_nextId", flags)!.GetValue(process)!;
        var notice = new WorkerStopNotice(id, (string)Field("_runAttempt"), earlier, timeout.Ticks);
        await Task.Delay(TimeSpan.FromSeconds(4));
        client.Abort();
        var owner = Field("_killCts");
        var timer = Field("_killTimer");
        Assert.True((long)Field("_killStarted") > earlier);
        Assert.Equal(earlier, process.ArmStopWatchdog(process.Generation, notice)?.ArmedAt);
        Assert.Same(owner, Field("_killCts"));
        Assert.Same(timer, Field("_killTimer"));
        Assert.Equal(RunResult.Cancelled, (await run.WaitAsync(TimeSpan.FromSeconds(5))).Result);
        Assert.Equal(1, safety.Calls);
    }

    [Fact]
    public async Task Isolated_worker_exits_after_losing_the_parent_pipe_during_a_hung_run()
    {
        using var temp = new TempDataDirectory();
        using var process = await HangingWorker(temp.Path);
        var generation = process.Generation;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = process.RequestGeneration(generation, WorkerProtocol.Run, await WorkerAdmissionFixture.RequestAsync(process),
            WorkerJsonContext.Default.WorkerRunRequest, CancellationToken.None, message =>
            {
                if (IsHang(message)) _ = entered.TrySetResult();
            }, "1", TimeSpan.FromSeconds(1));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var child = (Process)typeof(OpenTapWorkerProcess).GetField("_process", flags)!.GetValue(process)!;
        Assert.Null(process.LostConnectionRetirement);
        var start = Stopwatch.GetTimestamp();
        child.StandardInput.Close();
        Assert.True(await process.WaitForExitGenerationAsync(generation, TimeSpan.FromSeconds(12)));
        Assert.True(Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(5));
        Assert.False(process.IsAlive);
        _ = await Assert.ThrowsAsync<OpenTapWorkerProcessException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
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
        var run = process.RequestGeneration(generation, WorkerProtocol.Run, await WorkerAdmissionFixture.RequestAsync(process),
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
        var run = process.RequestGeneration(process.Generation, WorkerProtocol.Run, await WorkerAdmissionFixture.RequestAsync(process),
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delayed_stop_charges_transit_even_when_parent_never_acknowledges(bool safety)
    {
        using var temp = new TempDataDirectory();
        using var process = await HangingWorker(temp.Path);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var generation = process.Generation;
        var run = process.RequestGeneration(generation, WorkerProtocol.Run, await WorkerAdmissionFixture.RequestAsync(process),
            WorkerJsonContext.Default.WorkerRunRequest, CancellationToken.None, message =>
            {
                if (IsHang(message)) _ = entered.TrySetResult();
            }, "5", TimeSpan.FromSeconds(1), _ => null);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var armed = Stopwatch.GetTimestamp();
        await Task.Delay(TimeSpan.FromSeconds(4));
        var abort = process.RequestGeneration(generation, WorkerProtocol.Abort,
            new WorkerAbortRequest { SafetyStop = safety, WatchdogArmedAt = armed },
            WorkerJsonContext.Default.WorkerAbortRequest, CancellationToken.None, runAttempt: "5");
        _ = await Assert.ThrowsAsync<OpenTapWorkerProcessException>(() => run.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.True(await process.WaitForExitGenerationAsync(generation, TimeSpan.FromSeconds(5)));
        Assert.False(process.IsAlive);
        // The stuck plan may also have prevented the control snapshot reply.
        try { Assert.True((await abort).Ok); }
        catch (OpenTapWorkerProcessException) { }
    }

    [Theory]
    [InlineData("receipt")]
    [InlineData("abort")]
    [InlineData("duplicate")]
    public async Task Parent_origin_is_charged_to_expiry_even_if_budget_is_already_exhausted(string source)
    {
        var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Simulate five seconds of transit. Only one of the six seconds of
        // outer time should remain, and no cleanup budget.
        var earlier = Stopwatch.GetTimestamp() - (5 * Stopwatch.Frequency);
        var watchdog = new WorkerStopWatchdog(2, "1", TimeSpan.FromSeconds(1), (notice, _) =>
            Task.FromResult<WorkerStopReceipt?>(source == "receipt" ? new(notice, earlier) : null),
            () => expired.TrySetResult());
        watchdog.Start(source == "abort" ? earlier : null);
        Assert.False(await watchdog.Confirmation.WaitAsync(TimeSpan.FromSeconds(3)));
        if (source == "duplicate") watchdog.Start(earlier);
        watchdog.Start(Stopwatch.GetTimestamp());
        Assert.Equal(TimeSpan.Zero, watchdog.Remaining);
        await expired.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Pre_admission_stamps_cannot_authorize_cleanup_or_trigger_early_exit()
    {
        var admitted = Stopwatch.GetTimestamp();
        var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale = admitted - (10 * Stopwatch.Frequency);
        var watchdog = new WorkerStopWatchdog(2, "1", TimeSpan.FromSeconds(1),
            (notice, _) => Task.FromResult<WorkerStopReceipt?>(new(notice, stale)), () => expired.TrySetResult(), admitted);
        watchdog.Start(stale);
        Assert.False(await watchdog.Confirmation.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(TimeSpan.Zero, watchdog.Remaining);
        watchdog.Complete();
        Assert.False(expired.Task.IsCompleted);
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
        var watchdog = new WorkerStopWatchdog(3, "42", TimeSpan.FromMilliseconds(timeout), (request, token) =>
        {
            _ = Interlocked.Increment(ref calls);
            return Task.FromResult<WorkerStopReceipt?>(new(request, request.StartedAt - (Stopwatch.Frequency / 10)));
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task In_process_expired_origin_denies_budget_without_failing_completion(bool racing)
    {
        var now = Stopwatch.GetTimestamp();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<WorkerStopReceipt?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchdog = new WorkerStopWatchdog(2, "2", TimeSpan.FromSeconds(1), (_, _) =>
        {
            _ = sent.TrySetResult();
            return pending.Task;
        }, expire: null, admittedAt: now - (10 * Stopwatch.Frequency));
        if (racing)
        {
            watchdog.Start();
            await sent.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        watchdog.Start(now - (7 * Stopwatch.Frequency));
        Assert.False(await watchdog.Confirmation.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(TimeSpan.Zero, watchdog.Remaining);
        watchdog.Complete();
        _ = pending.TrySetResult(null);
        Assert.Equal(TimeSpan.Zero, watchdog.Remaining);
    }

    [Fact]
    public void Normal_completion_releases_the_reserved_thread_without_contacting_the_parent()
    {
        Thread? deadline = null;
        var calls = 0;
        var watchdog = new WorkerStopWatchdog(2, "2", TimeSpan.FromSeconds(1), (_, _) =>
        {
            _ = Interlocked.Increment(ref calls);
            return Task.FromResult<WorkerStopReceipt?>(null);
        }, () => Interlocked.Increment(ref calls), launch: thread =>
        {
            deadline = thread;
            thread.UnsafeStart();
        });
        Assert.NotNull(deadline);
        Assert.True(deadline.IsAlive);
        watchdog.Complete();
        Assert.True(deadline.Join(TimeSpan.FromSeconds(3)));
        watchdog.Start();
        Assert.Equal(0, Volatile.Read(ref calls));
        Assert.Equal(TimeSpan.Zero, watchdog.Remaining);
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

    internal sealed class RefusingScheduler : TaskScheduler
    {
        internal int Attempts;
        protected override void QueueTask(Task task)
        {
            _ = Interlocked.Increment(ref Attempts);
            throw new OutOfMemoryException("Injected dedicated thread refusal");
        }
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
        protected override IEnumerable<Task> GetScheduledTasks() => [];
    }

    private sealed class GatedScheduler : TaskScheduler
    {
        private Task? _queued;
        internal TaskCompletionSource Queued { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override void QueueTask(Task task)
        {
            _queued = task;
            _ = Queued.TrySetResult();
        }
        internal void RunQueued()
        {
            if (_queued is not { } task || !TryExecuteTask(task)) throw new InvalidOperationException("No safety task was queued.");
        }
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
        protected override IEnumerable<Task> GetScheduledTasks() => _queued is { } task ? [task] : [];
    }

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
