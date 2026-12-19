using HardwareTest.Core.Engine;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class OpenTapWorkerKillTests
{
    [Theory]
    [InlineData("watchdog-first")]
    [InlineData("eof-first")]
    [InlineData("dispose-in-eof")]
    [InlineData("fallback-in-eof")]
    public async Task Competing_retirement_paths_join_one_committed_safety_callback(string mode)
    {
        using var temp = new TempDataDirectory(); using var progress = new HeldHangProgress(); using var safety = new HeldSafety();
        var bench = new Core.Hardware.BenchOperationCoordinator();
        using var client = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path },
            safety: safety, bench: bench, killTimeout: TimeSpan.FromMilliseconds(750))
        {
            SafetyScheduler = mode == "fallback-in-eof" ? new WorkerStopWatchdogTests.RefusingScheduler() : TaskScheduler.Default
        };
        if (mode is "dispose-in-eof" or "fallback-in-eof") safety.Reenter = client.Dispose;
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var process = (OpenTapWorkerProcess)typeof(OpenTapWorkerClient).GetField("_process", flags)!.GetValue(client)!;
        await client.LoadPlanShapeAsync(PlanShapeFixtures.HangForeverName);
        var launched = (System.Diagnostics.Process)typeof(OpenTapWorkerProcess).GetField("_process", flags)!.GetValue(process)!;
        using var observed = System.Diagnostics.Process.GetProcessById(launched.Id);
        var pipe = (StreamJsonRpc.JsonRpc)typeof(OpenTapWorkerProcess).GetField("_rpc", flags)!.GetValue(process)!;
        var generation = process.Generation; var run = client.RunAsync(progress, runId: mode);
        Task? competingDrain = null;
        try
        {
            await progress.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            if (mode == "watchdog-first") client.Abort(); else pipe.Dispose();
            await safety.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            if (mode == "watchdog-first")
            {
                pipe.Dispose();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while ((long)typeof(OpenTapWorkerProcess).GetField("_lostGeneration", flags)!.GetValue(process)! != generation)
                    await Task.Delay(10, deadline.Token);
                competingDrain = process.WaitForLostConnectionRetirementAsync();
                Assert.False(competingDrain.IsCompleted);
            }
            else if (mode == "eof-first")
            {
                client.Abort();
                competingDrain = (Task)typeof(OpenTapWorkerClient).GetField("_killTask", flags)!.GetValue(client)!;
                Assert.NotSame(Task.CompletedTask, competingDrain); Assert.False(competingDrain.IsCompleted);
            }
            else
            {
                await safety.Reentered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }

            Assert.Equal(1, safety.Calls); Assert.False(observed.HasExited); Assert.False(run.IsCompleted);
            Assert.Equal(Core.Hardware.BenchOperation.Run, bench.Current); Assert.False(safety.Left.Task.IsCompleted);
            safety.Release.Set(); await observed.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(run.IsCompleted); Assert.False(progress.Left.Task.IsCompleted);
        }
        finally { safety.Release.Set(); progress.Release.Set(); }
        if (competingDrain is not null) await competingDrain.WaitAsync(TimeSpan.FromSeconds(15));
        var result = await run.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(observed.HasExited); Assert.NotEqual(generation, process.Generation);
        Assert.Equal(RunResult.Cancelled, result.Result); Assert.Equal(mode, result.RunId); Assert.Null(bench.Current); Assert.Equal(1, safety.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Watchdog_retires_the_child_while_a_stalled_interlock_retains_parent_bench_ownership(bool refuseThread)
    {
        using var temp = new TempDataDirectory();
        using var safety = new HeldSafety();
        var bench = new Core.Hardware.BenchOperationCoordinator();
        using var worker = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path },
            safety: safety, bench: bench, killTimeout: TimeSpan.FromMilliseconds(400))
        {
            SafetyScheduler = refuseThread ? new WorkerStopWatchdogTests.RefusingScheduler() : TaskScheduler.Default
        };
        await worker.LoadPlanShapeAsync(PlanShapeFixtures.HangForeverName);
        var process = (OpenTapWorkerProcess)typeof(OpenTapWorkerClient).GetField("_process",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(worker)!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = worker.RunAsync(new HangEnteredProgress(entered));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(25));
            worker.Abort(safetyStop: true);
            await safety.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitUntilAsync(() => !process.IsAlive, TimeSpan.FromSeconds(12));
            Assert.False(run.IsCompleted);
            Assert.Equal(Core.Hardware.BenchOperation.Run, bench.Current);
            Assert.False(safety.Left.Task.IsCompleted);
        }
        finally { safety.Release.Set(); }
        Assert.Equal(RunResult.Cancelled, (await run.WaitAsync(TimeSpan.FromSeconds(10))).Result);
        Assert.Equal(1, safety.Calls);
        Assert.Null(bench.Current);
    }

    [Fact]
    public async Task Operator_stop_before_worker_admission_cancels_preparation_without_an_idle_interlock_call()
    {
        using var temp = new TempDataDirectory();
        using var safety = new HeldSafety();
        using var cancellation = new CancellationTokenSource();
        var bench = new Core.Hardware.BenchOperationCoordinator();
        IRunControl control = new RunControl(new Core.Hardware.VisaSessionGate());
        using var worker = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path },
            safety: safety, bench: bench);
        await worker.LoadPlanShapeAsync(PlanShapeFixtures.HangForeverName);
        var idleGate = (SemaphoreSlim)typeof(OpenTapWorkerClient).GetField("_idleRequestGate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(worker)!;
        await idleGate.WaitAsync();
        control.AttachRun(cancellation);
        var run = worker.RunAsync(cancellationToken: cancellation.Token);
        try
        {
            Assert.Equal(Core.Hardware.BenchOperation.Run, bench.Current);
            await Task.Run(() => control.RequestSafetyStop(worker.StopRun)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(cancellation.IsCancellationRequested);
            Assert.Equal(0, safety.Calls);
        }
        finally
        {
            _ = idleGate.Release();
            safety.Release.Set();
        }
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(worker.IsExecuting);
        Assert.Null(bench.Current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cooperative_safety_stop_joins_the_same_interlock_before_reopening_the_bench(bool refuseThread)
    {
        using var temp = new TempDataDirectory();
        using var safety = new HeldSafety();
        var bench = new Core.Hardware.BenchOperationCoordinator();
        using var worker = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path },
            safety: safety, bench: bench, killTimeout: TimeSpan.FromSeconds(15))
        {
            SafetyScheduler = refuseThread ? new WorkerStopWatchdogTests.RefusingScheduler() : TaskScheduler.Default
        };
        OpenTapPluginSearch.SearchSerialized();
        var plan = new global::OpenTap.TestPlan();
        plan.ChildTestSteps.Add(new HardwareTest.OpenTap.Plugins.Basic.OperatorPromptStep { Message = "Wait for safety stop" });
        var path = Path.Combine(temp.Path, "stop-while-prompted.TapPlan");
        plan.Save(path);
        await worker.LoadPlanAsync(path);
        var run = worker.RunAsync();
        try
        {
            await WaitUntilAsync(() => worker.IsAwaitingOperator, TimeSpan.FromSeconds(15));
            await Task.Run(() => worker.Abort(safetyStop: true)).WaitAsync(TimeSpan.FromSeconds(5));
            await safety.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitUntilAsync(() => !worker.IsExecuting, TimeSpan.FromSeconds(10));
            worker.Abort(safetyStop: true);

            Assert.False(run.IsCompleted);
            Assert.Equal(1, safety.Calls);
            Assert.Equal(Core.Hardware.BenchOperation.Run, bench.Current);
            Assert.False(bench.TryEnter(Core.Hardware.BenchOperation.SerialRecovery, out _, out _));
        }
        finally { safety.Release.Set(); }
        Assert.Equal(RunResult.Cancelled, (await run.WaitAsync(TimeSpan.FromSeconds(10))).Result);
        Assert.Null(bench.Current);
        Assert.Equal(1, safety.Calls);
    }

    private sealed class HeldSafety : ISafetyController, IDisposable
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public bool IsArmed => false;
        public string StatusText => "Test only";
        public IReadOnlyList<string> Channels => [];
        internal Action? Reenter { get; set; }
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Reentered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Left = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Release = new();
        public void SafeIdle()
        {
            if (Interlocked.Increment(ref _calls) != 1) return;
            _ = Entered.TrySetResult();
            try
            {
                if (Reenter is { } dispose) { dispose(); _ = Reentered.TrySetResult(); }
                if (!Release.Wait(TimeSpan.FromSeconds(60))) throw new TimeoutException("Test safety callback was not released.");
            }
            finally { _ = Left.TrySetResult(); }
        }
        public void Dispose() => Release.Dispose();
    }

    [Fact]
    public async Task Idle_replacement_and_new_requests_refuse_a_pending_retirement_without_resetting_view()
    {
        using var temp = new TempDataDirectory();
        var settings = new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path };
        using var client = new OpenTapWorkerClient(settings);
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var process = (OpenTapWorkerProcess)typeof(OpenTapWorkerClient).GetField("_process", flags)!.GetValue(client)!;
        var original = process.Generation; var plan = client.LoadedPlanPath;
        var retirement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        typeof(OpenTapWorkerProcess).GetField("_lostConnectionDrain", flags)!.SetValue(process, retirement.Task);
        settings.NativeGpibEndpoints.Add(new("GPIB249::7::INSTR"));
        try
        {
            _ = await Assert.ThrowsAsync<OpenTapWorkerProcessException>(() => client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName));
            _ = await Assert.ThrowsAsync<OpenTapWorkerProcessException>(() => process.Request(WorkerProtocol.Ping, CancellationToken.None));
            Assert.Equal(original, process.Generation); Assert.True(process.IsAlive); Assert.Equal(plan, client.LoadedPlanPath);
        }
        finally { _ = retirement.TrySetResult(); }
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        Assert.NotEqual(original, process.Generation); Assert.True(process.IsAlive);
    }

    [Fact]
    public async Task Throwing_safety_and_diagnostics_cannot_skip_the_committed_process_stop()
    {
        using var temp = new TempDataDirectory();
        using var logger = new Serilog.LoggerConfiguration().MinimumLevel.Warning().AuditTo.Sink(new ThrowingDiagnosticSink()).CreateLogger();
        var safety = new ThrowingSafety();
        using var client = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path },
            logger: logger, safety: safety, killTimeout: TimeSpan.FromMilliseconds(400));
        await client.LoadPlanShapeAsync(PlanShapeFixtures.HangForeverName);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = client.RunAsync(new HangEnteredProgress(entered), runId: "throwing-safety");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30)); client.Abort();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(RunResult.Cancelled, result.Result); Assert.Equal("throwing-safety", result.RunId); Assert.Equal(1, safety.Calls);
        var process = (OpenTapWorkerProcess)typeof(OpenTapWorkerClient).GetField("_process", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(client)!;
        Assert.False(process.IsAlive); _ = Assert.NotNull(process.ExitCode);
    }

    private sealed class HangEnteredProgress(TaskCompletionSource entered) : IProgress<OpenTapProgress>
    {
        public void Report(OpenTapProgress progress) { if (progress.Event?.Name == "hang-entered") _ = entered.TrySetResult(); }
    }

    private sealed class ThrowingDiagnosticSink : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent message) => throw new InvalidOperationException("Diagnostic fixture failure.");
    }
    private sealed class CollectingDiagnosticSink : Serilog.Core.ILogEventSink, IDisposable
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _events = new();
        internal IEnumerable<string> Events => _events;
        public void Emit(Serilog.Events.LogEvent message) => _events.Enqueue(message.RenderMessage());
        public void Dispose() { }
    }
    private sealed class ThrowingSafety : ISafetyController
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public bool IsArmed => false;
        public string StatusText => "Test only";
        public IReadOnlyList<string> Channels => [];
        public void SafeIdle() { _ = Interlocked.Increment(ref _calls); throw new InvalidOperationException("Safety fixture failure."); }
    }

    [Fact]
    public async Task Init_connection_loss_does_not_notify_under_startup_ownership()
    {
        using var temp = new TempDataDirectory();
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "exit-during-init.fixture"), "test-only");
        var executable = Path.Combine(AppContext.BaseDirectory, "HardwareTest.OpenTap.WorkerFixture" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        var safety = new RecordingSafetyController();
        using var client = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path },
            safety: safety, executablePath: executable);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var gate = (SemaphoreSlim)typeof(OpenTapWorkerClient).GetField("_startupGate", flags)!.GetValue(client)!;
        var unsafeNotifications = 0;
        client.PropertyChanged += (_, _) => { if (gate.CurrentCount == 0) _ = Interlocked.Increment(ref unsafeNotifications); };
        Assert.NotNull(await Record.ExceptionAsync(() => client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName).WaitAsync(TimeSpan.FromSeconds(15))));
        Assert.Equal("entered", await File.ReadAllTextAsync(Path.Combine(temp.Path, "init-entered.fixture")));
        Assert.Equal(0, Volatile.Read(ref unsafeNotifications));
        Assert.Equal(1, gate.CurrentCount);
        Assert.Equal(1, safety.SafeIdleCount);
    }

    [Fact]
    public async Task Stale_connection_loss_cannot_replace_the_current_generation_retirement_receipt()
    {
        var calls = new System.Collections.Concurrent.ConcurrentQueue<long>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var process = new OpenTapWorkerProcess { LostConnectionRetirement = generation => { calls.Enqueue(generation); return release.Task; } };
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(OpenTapWorkerProcess).GetField("_generation", flags)!.SetValue(process, 2L);
        var begin = typeof(OpenTapWorkerProcess).GetMethod("BeginLostConnectionRetirement", flags)!;
        Task Start(long generation)
        {
            return (Task)begin.Invoke(process, [generation])!;
        }

        var first = Start(2); var stale = Start(1); var second = Start(2);
        try { Assert.Same(first, second); Assert.True(stale.IsCompletedSuccessfully); }
        finally { _ = release.TrySetResult(); }
        await Task.WhenAll(first, stale, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new long[] { 2 }, calls.ToArray());
    }

    [Fact]
    public async Task Connection_loss_starts_safety_before_the_child_exit_budget()
    {
        using var temp = new TempDataDirectory(); using var progress = new HeldHangProgress(); using var safety = new HeldSafety();
        using var client = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path },
            safety: safety, killTimeout: TimeSpan.FromSeconds(10));
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var process = (OpenTapWorkerProcess)typeof(OpenTapWorkerClient).GetField("_process", flags)!.GetValue(client)!;
        await client.LoadPlanShapeAsync(PlanShapeFixtures.HangForeverName);
        var launched = (System.Diagnostics.Process)typeof(OpenTapWorkerProcess).GetField("_process", flags)!.GetValue(process)!;
        using var observed = System.Diagnostics.Process.GetProcessById(launched.Id);
        var channel = (StreamJsonRpc.JsonRpc)typeof(OpenTapWorkerProcess).GetField("_rpc", flags)!.GetValue(process)!;
        var run = client.RunAsync(progress, runId: "immediate-eof-safety");
        try
        {
            await progress.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            channel.Dispose();
            await safety.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(observed.HasExited); Assert.False(run.IsCompleted); Assert.Equal(1, safety.Calls);
        }
        finally { safety.Release.Set(); progress.Release.Set(); }
        Assert.Equal(RunResult.Cancelled, (await run.WaitAsync(TimeSpan.FromSeconds(20))).Result);
        Assert.Equal(1, safety.Calls);
    }

    [Fact]
    public async Task Confirmed_child_exit_still_commits_one_safety_callback()
    {
        using var temp = new TempDataDirectory(); using var progress = new HeldHangProgress(); using var safety = new HeldSafety();
        using var client = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path },
            safety: safety, killTimeout: TimeSpan.FromSeconds(10));
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var process = (OpenTapWorkerProcess)typeof(OpenTapWorkerClient).GetField("_process", flags)!.GetValue(client)!;
        await client.LoadPlanShapeAsync(PlanShapeFixtures.HangForeverName);
        var generation = process.Generation;
        var launched = (System.Diagnostics.Process)typeof(OpenTapWorkerProcess).GetField("_process", flags)!.GetValue(process)!;
        using var observed = System.Diagnostics.Process.GetProcessById(launched.Id);
        var run = client.RunAsync(progress, runId: "exited-worker-safety");
        try
        {
            await progress.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            observed.Kill(entireProcessTree: true);
            await observed.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await safety.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, safety.Calls);
        }
        finally { safety.Release.Set(); progress.Release.Set(); }
        Assert.Equal(RunResult.Cancelled, (await run.WaitAsync(TimeSpan.FromSeconds(10))).Result);
        Assert.Equal(1, safety.Calls); Assert.Equal(generation + 1, process.Generation);
    }

    [Fact]
    public async Task Stale_connection_loss_never_dispatches_safety_to_the_replacement_generation()
    {
        using var temp = new TempDataDirectory();
        var safety = new RecordingSafetyController();
        using var client = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path }, safety: safety);
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var process = (OpenTapWorkerProcess)typeof(OpenTapWorkerClient).GetField("_process", flags)!.GetValue(client)!;
        var generation = process.Generation;
        var retire = typeof(OpenTapWorkerClient).GetMethod("RetireLostConnectionAsync", flags)!;

        await ((Task)retire.Invoke(client, [generation - 1])!).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(0, safety.SafeIdleCount); Assert.Equal(generation, process.Generation); Assert.True(process.IsAlive);
    }

    [Fact]
    public async Task Retirement_after_completed_idle_stop_enters_a_new_safety_callback()
    {
        using var temp = new TempDataDirectory();
        var safety = new RecordingSafetyController();
        using var client = new OpenTapWorkerClient(
            new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path },
            safety: safety, killTimeout: TimeSpan.FromMilliseconds(300));
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        client.Abort(safetyStop: true);
        Assert.Equal(1, safety.SafeIdleCount);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var process = (OpenTapWorkerProcess)typeof(OpenTapWorkerClient).GetField("_process", flags)!.GetValue(client)!;
        var retire = typeof(OpenTapWorkerClient).GetMethod("RetireLostConnectionAsync", flags)!;
        await ((Task)retire.Invoke(client, [process.Generation])!).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, safety.SafeIdleCount);
        Assert.False(process.IsAlive);
    }

    [Fact]
    public async Task Idle_loss_abort_and_dispose_join_the_same_safety_attempt()
    {
        using var temp = new TempDataDirectory(); using var safety = new HeldSafety();
        var client = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path },
            safety: safety, killTimeout: TimeSpan.FromMilliseconds(250));
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var process = (OpenTapWorkerProcess)typeof(OpenTapWorkerClient).GetField("_process", flags)!.GetValue(client)!;
        var retire = typeof(OpenTapWorkerClient).GetMethod("RetireLostConnectionAsync", flags)!;
        var retirement = (Task)retire.Invoke(client, [process.Generation])!;
        Task? abort = null; Task? dispose = null;
        try
        {
            await safety.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            abort = Task.Run(() => client.Abort(safetyStop: true));
            dispose = Task.Run(client.Dispose);
            await Task.Delay(100);
            Assert.Equal(1, safety.Calls); Assert.False(abort.IsCompleted); Assert.False(dispose.IsCompleted);
        }
        finally { safety.Release.Set(); }
        await Task.WhenAll(retirement, abort!, dispose!).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, safety.Calls); Assert.False(process.IsAlive);
    }

    [Fact]
    public async Task Noncooperative_EOF_retires_the_child_while_retaining_local_callback_and_bench_ownership()
    {
        using var temp = new TempDataDirectory(); using var progress = new HeldHangProgress();
        var safety = new RecordingSafetyController(); var bench = new Core.Hardware.BenchOperationCoordinator();
        using var client = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path },
            safety: safety, bench: bench, killTimeout: TimeSpan.FromSeconds(2));
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var process = (OpenTapWorkerProcess)typeof(OpenTapWorkerClient).GetField("_process", flags)!.GetValue(client)!;
        await client.LoadPlanShapeAsync(PlanShapeFixtures.HangForeverName);
        var launched = (System.Diagnostics.Process)typeof(OpenTapWorkerProcess).GetField("_process", flags)!.GetValue(process)!;
        using var observed = System.Diagnostics.Process.GetProcessById(launched.Id);
        var channel = (StreamJsonRpc.JsonRpc)typeof(OpenTapWorkerProcess).GetField("_rpc", flags)!.GetValue(process)!;
        var generation = process.Generation; var run = client.RunAsync(progress, runId: "retained-eof-identity");
        try
        {
            await progress.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(observed.HasExited); Assert.False(run.IsCompleted);
            channel.Dispose(); // EOF only: no caller Abort, Stop or process kill.
            await observed.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(run.IsCompleted); Assert.False(progress.Left.Task.IsCompleted);
            Assert.Equal(Core.Hardware.BenchOperation.Run, bench.Current); Assert.Equal(1, safety.SafeIdleCount);
        }
        finally { progress.Release.Set(); }
        await progress.Left.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var summary = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(RunResult.Cancelled, summary.Result); Assert.Equal("retained-eof-identity", summary.RunId); Assert.Null(bench.Current);
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        Assert.Equal(RunResult.Passed, (await client.RunAsync().WaitAsync(TimeSpan.FromSeconds(20))).Result);
        Assert.NotEqual(generation, process.Generation);
    }

    private sealed class HeldHangProgress : IProgress<OpenTapProgress>, IDisposable
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Left = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Release = new();
        public void Report(OpenTapProgress progress)
        {
            if (progress.Event?.Name != "hang-entered" || !Entered.TrySetResult()) return;
            try { if (!Release.Wait(TimeSpan.FromSeconds(60))) throw new TimeoutException("Test hang acknowledgement was not released."); }
            finally { _ = Left.TrySetResult(); }
        }
        public void Dispose() => Release.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Terminal_progress_drain_does_not_escalate_early_or_late_abort(bool early)
    {
        using var temp = new TempDataDirectory(); using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var safety = new RecordingSafetyController();
        using var client = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path },
            safety: safety, killTimeout: TimeSpan.FromMilliseconds(400));
        if (early)
        {
            OpenTapPluginSearch.SearchSerialized();
            var plan = new global::OpenTap.TestPlan();
            plan.ChildTestSteps.Add(new HardwareTest.OpenTap.Plugins.Basic.OperatorPromptStep { Message = "Wait for abort" });
            var path = Path.Combine(temp.Path, "abort-before-terminal.TapPlan"); plan.Save(path); await client.LoadPlanAsync(path);
        }
        else
        {
            await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        }

        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var process = (OpenTapWorkerProcess)typeof(OpenTapWorkerClient).GetField("_process", flags)!.GetValue(client)!;
        var generation = process.Generation;
        var pid = ((System.Diagnostics.Process)typeof(OpenTapWorkerProcess).GetField("_process", flags)!.GetValue(process)!).Id;
        var run = client.RunAsync(new SynchronousHeldProgress(entered, release, waitForPrompt: early), runId: "same-public-label");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var attempt = (string)typeof(OpenTapWorkerClient).GetField("_runAttempt", flags)!.GetValue(client)!;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            if (early)
            {
                var snapshot = await process.RequestGeneration(generation, WorkerProtocol.GetSnapshot, deadline.Token);
                Assert.True(snapshot.Ok, snapshot.Error);
                Assert.True(WorkerProtocol.ReadPayload(snapshot, WorkerJsonContext.Default.WorkerSnapshot)!.IsAwaitingOperator);
            }
            if (!early)
            {
                while (true)
                {
                    var reply = await process.RequestGeneration(generation, WorkerProtocol.GetRunAttemptState,
                        new WorkerResumeRequest(), WorkerJsonContext.Default.WorkerResumeRequest, deadline.Token, runAttempt: attempt);
                    Assert.True(reply.Ok, reply.Error);
                    if (WorkerProtocol.ReadPayload(reply, WorkerJsonContext.Default.WorkerBoolResult)!.Ok) break;
                }
            }
            client.Abort(safetyStop: false);
            var watchdog = (Task)typeof(OpenTapWorkerClient).GetField("_killTask", flags)!.GetValue(client)!;
            Assert.NotSame(Task.CompletedTask, watchdog);
            await watchdog.WaitAsync(TimeSpan.FromSeconds(5));
            var terminal = await process.RequestGeneration(generation, WorkerProtocol.GetRunAttemptState,
                new WorkerResumeRequest(), WorkerJsonContext.Default.WorkerResumeRequest, deadline.Token, runAttempt: attempt);
            Assert.True(terminal.Ok, terminal.Error); Assert.True(WorkerProtocol.ReadPayload(terminal, WorkerJsonContext.Default.WorkerBoolResult)!.Ok);
            Assert.Equal(0, safety.SafeIdleCount); Assert.Equal(generation, process.Generation); Assert.True(process.IsAlive); Assert.False(run.IsCompleted);
            Assert.Equal(pid, ((System.Diagnostics.Process)typeof(OpenTapWorkerProcess).GetField("_process", flags)!.GetValue(process)!).Id);
        }
        finally { release.Set(); }
        var result = await run.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(early ? RunResult.Cancelled : RunResult.Passed, result.Result);
        Assert.Equal("same-public-label", result.RunId);
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        Assert.Equal(RunResult.Passed, (await client.RunAsync(runId: "same-public-label").WaitAsync(TimeSpan.FromSeconds(15))).Result);
        Assert.Equal(generation, process.Generation);
    }

    private sealed class SynchronousHeldProgress(TaskCompletionSource entered, ManualResetEventSlim release, bool waitForPrompt = false) : IProgress<OpenTapProgress>
    {
        public void Report(OpenTapProgress progress)
        {
            if ((!waitForPrompt || progress.AwaitingOperator) && entered.TrySetResult() && !release.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("Test acknowledgement was not released.");
        }
    }

    [Fact]
    public async Task Every_watchdog_joiner_waits_for_the_same_committed_escalation()
    {
        using var client = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false });
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(OpenTapWorkerClient).GetField("_killTask", flags)!.SetValue(client, held.Task);
        var complete = typeof(OpenTapWorkerClient).GetMethod("CompleteRunKillTimerAsync", flags)!;
        var first = (Task)complete.Invoke(client, null)!;
        var second = (Task)complete.Invoke(client, null)!;
        try { Assert.False(first.IsCompleted); Assert.False(second.IsCompleted); }
        finally { _ = held.TrySetResult(); }
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Worker_rpc_shutdown_replies_before_process_exit()
    {
        using var temp = new TempDataDirectory();
        using var process = new OpenTapWorkerProcess();
        process.Start(new AppSettings
        {
            UseMockVisa = true,
            CrashEnabled = false,
            DataDirectory = temp.Path,
        });

        var response = await process.Request(WorkerProtocol.Shutdown, CancellationToken.None);

        Assert.True(response.Ok, response.Error);
        await WaitUntilAsync(() => !process.IsAlive, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Worker_rpc_forwards_progress_before_the_terminal_response()
    {
        using var temp = new TempDataDirectory();
        using var client = new OpenTapWorkerClient(
            new AppSettings
            {
                UseMockVisa = true,
                CrashEnabled = false,
                DataDirectory = temp.Path,
            });
        var progress = new RecordingProgress();

        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        var summary = await client.RunAsync(progress).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(summary.Result is RunResult.Passed or RunResult.Failed);
        Assert.NotEmpty(progress.Items);
        Assert.True(progress.Items[^1].IsCompleted);
    }

    [Fact]
    public async Task Hung_step_kill_timeout_runs_SafeIdle_and_allows_a_second_run()
    {
        using var temp = new TempDataDirectory();
        var safety = new RecordingSafetyController();
        using var client = new OpenTapWorkerClient(
            new AppSettings
            {
                UseMockVisa = true,
                CrashEnabled = false,
                DataDirectory = temp.Path,
            },
            safety: safety,
            killTimeout: TimeSpan.FromMilliseconds(400));

        await client.LoadPlanShapeAsync(PlanShapeFixtures.HangForeverName);
        var runTask = client.RunAsync();
        await WaitUntilAsync(() => client.IsExecuting, TimeSpan.FromSeconds(15));
        client.Abort(safetyStop: true);
        var summary = await runTask.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(RunResult.Cancelled, summary.Result);
        Assert.True(safety.SafeIdleCount >= 1, "SafeIdle must run before or at worker kill.");

        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        var second = await client.RunAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(
            second.Result is RunResult.Passed or RunResult.Failed,
            $"Second run after worker kill failed: {second.Result} {second.ErrorMessage}");
        Assert.False(client.IsExecuting);
    }

    [Fact]
    public void Consecutive_idle_safety_stops_each_run_SafeIdle_immediately()
    {
        using var temp = new TempDataDirectory();
        var safety = new RecordingSafetyController();
        using var client = new OpenTapWorkerClient(
            new AppSettings
            {
                UseMockVisa = true,
                CrashEnabled = false,
                DataDirectory = temp.Path,
            },
            safety: safety,
            killTimeout: TimeSpan.FromSeconds(30));

        client.Abort(safetyStop: true);
        client.Abort(safetyStop: true);

        Assert.Equal(2, safety.SafeIdleCount);
    }

    [Fact]
    public void Idle_safety_failure_is_reported_and_does_not_consume_the_next_attempt()
    {
        using var sink = new CollectingDiagnosticSink();
        using var logger = new Serilog.LoggerConfiguration().MinimumLevel.Warning().WriteTo.Sink(sink).CreateLogger();
        var safety = new ThrowingSafety();
        using var client = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false }, logger: logger, safety: safety);

        client.Abort(safetyStop: true);
        client.Abort(safetyStop: true);

        Assert.Equal(2, safety.Calls);
        Assert.Equal(2, sink.Events.Count(message => message.Contains("safety abort", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task Kill_callback_can_dispose_client_without_waiting_on_itself()
    {
        using var temp = new TempDataDirectory();
        OpenTapWorkerClient? client = null;
        var safety = new RecordingSafetyController(() => client!.Dispose());
        client = new OpenTapWorkerClient(
            new AppSettings
            {
                UseMockVisa = true,
                CrashEnabled = false,
                DataDirectory = temp.Path,
            },
            safety: safety,
            killTimeout: TimeSpan.FromMilliseconds(400));

        await client.LoadPlanShapeAsync(PlanShapeFixtures.HangForeverName);
        var progress = new RecordingProgress();
        var run = client.RunAsync(progress);
        await WaitUntilAsync(
            () => progress.Items.Any(item => item.Event?.Name == "hang-entered"),
            TimeSpan.FromSeconds(15));
        client.Abort();

        var summary = await run.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(RunResult.Cancelled, summary.Result);
        Assert.True(safety.SafeIdleCount >= 1);
        client.Dispose();
    }

    [Fact]
    public async Task Cancelling_run_token_does_not_abandon_ipc_or_kill_the_next_run()
    {
        using var temp = new TempDataDirectory();
        var safety = new RecordingSafetyController();
        var killTimeout = TimeSpan.FromMilliseconds(800);
        using var client = new OpenTapWorkerClient(
            new AppSettings
            {
                UseMockVisa = true,
                CrashEnabled = false,
                DataDirectory = temp.Path,
            },
            safety: safety,
            killTimeout: killTimeout);

        await client.LoadPlanShapeAsync(PlanShapeFixtures.HangForeverName);
        using var cts = new CancellationTokenSource();
        var first = client.RunAsync(cancellationToken: cts.Token);
        await WaitUntilAsync(() => client.IsExecuting, TimeSpan.FromSeconds(15));
        cts.Cancel();
        client.Abort(safetyStop: true);

        var firstError = await Record.ExceptionAsync(() => first.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Null(firstError);
        var firstSummary = await first;
        Assert.Equal(RunResult.Cancelled, firstSummary.Result);
        Assert.False(client.IsExecuting);

        await client.LoadPlanShapeAsync(PlanShapeFixtures.HangForeverName);
        var second = client.RunAsync();
        await WaitUntilAsync(() => client.IsExecuting, TimeSpan.FromSeconds(15));
        await Task.Delay(killTimeout + TimeSpan.FromMilliseconds(400));
        Assert.True(
            client.IsExecuting,
            "A kill timer armed by the cancelled first run must not tear down the next run.");

        client.Abort(safetyStop: true);
        var secondSummary = await second.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(RunResult.Cancelled, secondSummary.Result);
        Assert.False(client.IsExecuting);
    }

    [Fact]
    public async Task Run_without_plan_surfaces_worker_error_without_killing_process()
    {
        using var temp = new TempDataDirectory();
        var safety = new RecordingSafetyController();
        using var client = new OpenTapWorkerClient(
            new AppSettings
            {
                UseMockVisa = true,
                CrashEnabled = false,
                DataDirectory = temp.Path,
            },
            safety: safety,
            killTimeout: TimeSpan.FromSeconds(30));

        var error = await Record.ExceptionAsync(() => client.RunAsync());
        _ = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("plan", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("terminated", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, safety.SafeIdleCount);
        Assert.False(client.IsExecuting);

        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        var summary = await client.RunAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(
            summary.Result is RunResult.Passed or RunResult.Failed,
            $"Worker was not reusable after a run error: {summary.Result} {summary.ErrorMessage}");
        Assert.Equal(0, safety.SafeIdleCount);
    }

    [Fact]
    public async Task Each_forced_stop_returns_its_admitted_run_identity()
    {
        using var temp = new TempDataDirectory();
        using var client = new OpenTapWorkerClient(new AppSettings
        {
            UseMockVisa = true,
            CrashEnabled = false,
            DataDirectory = temp.Path,
        }, killTimeout: TimeSpan.FromMilliseconds(250));

        foreach (var runId in new[] { "first-stop", "second-stop" })
        {
            await client.LoadPlanShapeAsync(PlanShapeFixtures.HangForeverName);
            var planName = client.LoadedPlanName;
            var run = client.RunAsync(runId: runId);
            await WaitUntilAsync(() => client.IsExecuting, TimeSpan.FromSeconds(15));
            client.Abort(safetyStop: true);

            var stopped = await run.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(RunResult.Cancelled, stopped.Result);
            Assert.Equal(runId, stopped.RunId);
            Assert.Equal(planName, stopped.PlanName);
            Assert.NotEqual(default, stopped.StartedAt);
            Assert.True(stopped.StartedAt <= stopped.CompletedAt);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_launch_or_interrupted_init_releases_the_bench(bool canLaunch)
    {
        using var temp = new TempDataDirectory();
        var launcher = Path.Combine(temp.Path, OperatingSystem.IsWindows() ? "broken.exe" : "broken-worker");
        if (canLaunch && OperatingSystem.IsWindows()) return;
        await File.WriteAllTextAsync(launcher, canLaunch ? "#!/bin/sh\nexit 42\n" : "not a Worker");
        if (canLaunch && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(launcher, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var bench = new Core.Hardware.BenchOperationCoordinator();
        using var client = new OpenTapWorkerClient(new AppSettings { DataDirectory = temp.Path },
            bench: bench, executablePath: launcher);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var error = await Record.ExceptionAsync(async () =>
                await client.RunAsync(runId: "worker-startup").WaitAsync(TimeSpan.FromSeconds(10)));
            if (canLaunch) _ = Assert.IsType<OpenTapWorkerProcessException>(error);
            else _ = Assert.IsType<System.ComponentModel.Win32Exception>(error);
            Assert.False(client.IsExecuting);
            Assert.Null(bench.Current);
            Assert.True(bench.TryEnter(HardwareTest.Core.Hardware.BenchOperation.IdQuery, out var query, out _));
            query!.Dispose();
        }
    }

    [Theory]
    [InlineData("caller")]
    [InlineData("safety-stop")]
    [InlineData("deadline")]
    public async Task Unresponsive_init_stops_the_owned_process_and_readmits_the_bench(string stop)
    {
        if (OperatingSystem.IsWindows()) return;
        using var temp = new TempDataDirectory();
        var launcher = Path.Combine(temp.Path, "stalled-worker");
        var pidFile = launcher + ".pid";
        await File.WriteAllTextAsync(launcher, """
            #!/bin/sh
            echo "$$" > "$0.pid"
            exec sleep 60
            """);
        File.SetUnixFileMode(launcher, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var bench = new Core.Hardware.BenchOperationCoordinator();
        var settings = new AppSettings { DataDirectory = temp.Path, UseMockVisa = true, CrashEnabled = false };
        using var stalled = new OpenTapWorkerClient(settings, bench: bench, executablePath: launcher,
            initializationTimeout: stop == "deadline" ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(15));
        using var cancellation = new CancellationTokenSource();
        const string id = "stalled-init";
        var run = stalled.RunAsync(cancellationToken: cancellation.Token, runId: id);
        await WaitUntilAsync(() => File.Exists(pidFile) && new FileInfo(pidFile).Length > 0, TimeSpan.FromSeconds(5));
        var child = int.Parse(await File.ReadAllTextAsync(pidFile), System.Globalization.CultureInfo.InvariantCulture);
        if (stop == "caller") cancellation.Cancel();
        if (stop == "safety-stop") stalled.Abort(safetyStop: true);

        if (stop == "deadline")
        {
            _ = await Assert.ThrowsAsync<TimeoutException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        else
        {
            var summary = await run.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(id, summary.RunId);
            Assert.Equal(RunResult.Cancelled, summary.Result);
        }

        Assert.False(Directory.Exists($"/proc/{child}"));
        Assert.False(stalled.IsExecuting);
        Assert.Null(bench.Current);
        using var healthy = new OpenTapWorkerClient(settings, bench: bench);
        await healthy.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        var next = await healthy.RunAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(next.Result is RunResult.Passed or RunResult.Failed);
        Assert.Null(bench.Current);
    }

    [Fact]
    public async Task Pause_and_resume_return_control_so_safety_stop_can_kill_a_silent_running_worker()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var temp = new TempDataDirectory();
        var launcher = Path.Combine(temp.Path, "record-worker");
        var pidFile = launcher + ".pid";
        var target = OpenTapWorkerProcess.ResolveExecutablePath().Replace("'", "'\\''", StringComparison.Ordinal);
        await File.WriteAllTextAsync(launcher, "#!/bin/sh\necho \"$$\" > \"$0.pid\"\nexec '" + target + "'\n");
        File.SetUnixFileMode(launcher, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var bench = new Core.Hardware.BenchOperationCoordinator();
        var safety = new RecordingSafetyController();
        using var client = new OpenTapWorkerClient(new AppSettings { DataDirectory = temp.Path, UseMockVisa = true, CrashEnabled = false },
            safety: safety, bench: bench, killTimeout: TimeSpan.FromMilliseconds(300), executablePath: launcher);
        await client.LoadPlanShapeAsync(PlanShapeFixtures.HangForeverName);
        var child = (await File.ReadAllTextAsync(pidFile)).Trim();
        var run = client.RunAsync(runId: "unresponsive-controls");
        await WaitUntilAsync(() => client.IsExecuting, TimeSpan.FromSeconds(10));
        using (var suspend = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("kill")
        { ArgumentList = { "-STOP", child }, UseShellExecute = false }))
        {
            Assert.NotNull(suspend);
            await suspend.WaitForExitAsync();
            Assert.Equal(0, suspend.ExitCode);
        }

        await Task.Run(() =>
        {
            client.Pause();
            client.Resume();
            client.Abort(safetyStop: true);
        }).WaitAsync(TimeSpan.FromSeconds(2));
        var summary = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(RunResult.Cancelled, summary.Result);
        Assert.Equal("unresponsive-controls", summary.RunId);
        Assert.True(safety.SafeIdleCount > 0);
        Assert.Null(bench.Current);
    }

    [Fact]
    public async Task Worker_honors_pause_requested_before_admission_until_transport_resume()
    {
        using var temp = new TempDataDirectory();
        var bench = new Core.Hardware.BenchOperationCoordinator();
        using var client = new OpenTapWorkerClient(new AppSettings { DataDirectory = temp.Path, UseMockVisa = true, CrashEnabled = false },
            bench: bench);
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);

        client.Pause();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = client.RunAsync(cancellationToken: cancellation.Token, runId: "admitted-paused");
        await WaitUntilAsync(() => bench.Current == Core.Hardware.BenchOperation.Run, TimeSpan.FromSeconds(5));
        Assert.False(client.IsExecuting);
        Assert.False(run.IsCompleted);

        client.ResumeTransport();
        var summary = await run.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("admitted-paused", summary.RunId);
        Assert.True(summary.Result is RunResult.Passed or RunResult.Failed);
    }

    [Fact]
    public async Task Abort_from_the_first_execution_notification_cancels_before_worker_dispatch()
    {
        using var temp = new TempDataDirectory();
        using var client = new OpenTapWorkerClient(new AppSettings { DataDirectory = temp.Path, UseMockVisa = true, CrashEnabled = false });
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        var abortNextRun = true;
        client.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(client.IsExecuting) || !client.IsExecuting || !abortNextRun) return;
            abortNextRun = false;
            client.Abort();
        };

        var cancelled = await client.RunAsync(runId: "notification-abort").WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal("notification-abort", cancelled.RunId);
        Assert.Equal(RunResult.Cancelled, cancelled.Result);
        Assert.Empty(cancelled.Samples);
        Assert.Empty(cancelled.Steps);
        Assert.False(client.IsExecuting);

        var retry = await client.RunAsync(runId: "healthy-retry").WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("healthy-retry", retry.RunId);
        Assert.Equal(RunResult.Passed, retry.Result);
        Assert.NotEmpty(retry.Steps);
    }

    [Fact]
    public async Task Cancellation_before_context_execution_keeps_identity_and_executes_no_steps()
    {
        using var temp = new TempDataDirectory();
        var session = new OpenTapSession(new AppSettings { DataDirectory = temp.Path, UseMockVisa = true, CrashEnabled = false });
        await session.LoadSampleProgramAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await session.RunAsync(cancellationToken: cancellation.Token, runId: "abort-before-context");

        Assert.Equal("abort-before-context", result.RunId);
        Assert.Equal(RunResult.Cancelled, result.Result);
        Assert.Empty(result.Samples);
        Assert.Empty(result.Steps);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var start = DateTime.UtcNow;
        while (!condition())
        {
            if (DateTime.UtcNow - start > timeout)
            {
                throw new TimeoutException("Condition was not met in time.");
            }

            await Task.Delay(20);
        }
    }

    private sealed class RecordingProgress : IProgress<OpenTapProgress>
    {
        private readonly object _sync = new();
        private readonly List<OpenTapProgress> _items = [];

        public IReadOnlyList<OpenTapProgress> Items
        {
            get
            {
                lock (_sync)
                {
                    return [.. _items];
                }
            }
        }

        public void Report(OpenTapProgress value)
        {
            lock (_sync)
            {
                _items.Add(value);
            }
        }
    }

    private sealed class RecordingSafetyController(Action? onSafeIdle = null) : ISafetyController
    {
        public int SafeIdleCount;

        public bool IsArmed => false;

        public string StatusText => NoOpSafetyController.NotWiredStatus;

        public IReadOnlyList<string> Channels => [];

        public void SafeIdle()
        {
            _ = Interlocked.Increment(ref SafeIdleCount);
            onSafeIdle?.Invoke();
        }
    }
}
