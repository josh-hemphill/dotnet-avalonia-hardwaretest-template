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
    public void Safety_abort_runs_SafeIdle_immediately()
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

        Assert.Equal(1, safety.SafeIdleCount);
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
