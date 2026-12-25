using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.Tests.Fixtures;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class TimedWaitTests
{
    [Fact]
    public async Task Required_wait_elapses_without_an_operator_and_ignores_early_answers()
    {
        var closed = new List<string>();
        var remaining = new List<double?>();
        OperatorInteractionRequest? shown = null;
        var run = await RunAsync(new() { Name = "Settle", DurationSeconds = 1.2 }, (context, value) =>
        {
            if (value.ClosedInteractionId is { } id) closed.Add(id);
            if (value.InteractionRequest is not { } request) return;
            shown ??= request;
            remaining.Add(request.Readout?.Value);
            context.Resume(null);
            context.Resume(OperatorInteractionResponse.Continue(request.Id));
            context.Resume(OperatorInteractionResponse.Skip(request.Id));
            context.Resume(OperatorInteractionResponse.Cancel(request.Id));
            Assert.Equal(request.Id, context.PendingInteraction?.Id);
        });

        Assert.Equal(RunResult.Passed, run.Result);
        Assert.Equal([2d, 1d], remaining);
        Assert.Equal([shown!.Id], closed);
        var step = Assert.Single(run.Steps);
        Assert.Equal("Pass", step.OutcomeLabel);
        Assert.True(step.CompletedAt - step.StartedAt >= TimeSpan.FromSeconds(1.2));
        AssertNoMeasurements(run);
    }

    [Theory]
    [InlineData(WaitSkipPolicy.BeforeStart)]
    [InlineData(WaitSkipPolicy.WhileWaiting)]
    [InlineData(WaitSkipPolicy.BeforeStartOrWhileWaiting)]
    public async Task Skipped_wait_is_recorded_as_skipped_and_the_procedure_continues(WaitSkipPolicy policy)
    {
        var step = new TimedWaitStep { Name = "Warm up", DurationSeconds = 600, Skip = policy };
        var requests = new List<OperatorWait>();
        var live = new List<string?>();
        var run = await RunAsync(step, (context, value) =>
        {
            if (value.StepId == step.Id.ToString() && value.Verdict is not null) live.Add(value.Verdict);
            if (value.InteractionRequest is not { Wait: { } wait } request || value.IsInteractionUpdate) return;
            requests.Add(wait);
            context.Resume(OperatorInteractionResponse.Skip(request.Id));
        }, new PublishBandScalarStep { Name = "Measure" });

        Assert.Equal(RunResult.Passed, run.Result);
        Assert.Equal(policy == WaitSkipPolicy.WhileWaiting, Assert.Single(requests).Running);
        Assert.Equal(["Skipped", "Pass"], run.Steps.Select(row => row.OutcomeLabel));
        Assert.False(run.Steps[0].Passed);
        Assert.Equal("Skipped", live[^1]);
        _ = Assert.Single(run.Samples);
        // A skipped wait is neither a pass nor a failure in the triage counts.
        var triage = RunTriageSummary.FromRecord(new TestRunRecord { Steps = run.Steps });
        Assert.Null(triage.FirstFail);
        Assert.Equal(1, triage.PathPassCount);
    }

    [Fact]
    public async Task Wait_skippable_only_before_it_starts_cannot_be_skipped_once_started()
    {
        var phases = new List<bool>();
        var run = await RunAsync(new() { Name = "Soak", DurationSeconds = 0.5, Skip = WaitSkipPolicy.BeforeStart }, (context, value) =>
        {
            if (value.InteractionRequest is not { Wait: { } wait } request || value.IsInteractionUpdate) return;
            phases.Add(wait.Running);
            context.Resume(wait.Running
                ? OperatorInteractionResponse.Skip(request.Id)
                : OperatorInteractionResponse.Continue(request.Id));
        });
        Assert.Equal([false, true], phases);
        Assert.Equal("Pass", Assert.Single(run.Steps).OutcomeLabel);
    }

    [Fact]
    public async Task Stop_ends_a_required_wait()
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var run = await RunAsync(new() { Name = "Soak", DurationSeconds = 600 }, (context, value) =>
        {
            if (value.InteractionRequest is not null) context.Abort();
        });
        Assert.NotEqual(RunResult.Passed, run.Result);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(15));
    }

    [Fact]
    public void Elapsed_wait_keeps_a_manual_pause()
    {
        using var control = new OpenTapRunControlState();
        control.BeginRun(CancellationToken.None);
        var request = OperatorInteractionRequest.ForWait("Settle", "Settle", 0.05, canSkip: false, running: true);
        control.BeginPendingInteraction(request);
        control.Pause();
        var response = control.WaitForElapsed(request.Id, TimeSpan.FromSeconds(0.05), _ => { });
        Assert.True(response.WaitElapsed);
        Assert.False(control.IsAwaitingOperator);
        Assert.True(control.IsPaused);
        control.Resume(transportOnly: true);
        Assert.False(control.IsPaused);
    }

    [Theory]
    [InlineData(WaitPausePolicy.AfterWait, false)]
    [InlineData(WaitPausePolicy.AfterWait, true)]
    [InlineData(WaitPausePolicy.FreezeCountdown, true)]
    public async Task Pause_during_a_wait_holds_the_program_before_the_next_step(WaitPausePolicy policy, bool skip)
    {
        var step = new TimedWaitStep { Name = "Soak", DurationSeconds = skip ? 600 : 0.6, Skip = WaitSkipPolicy.WhileWaiting, Pause = policy };
        var held = Task.CompletedTask;
        var measuredAt = DateTime.MaxValue;
        var resumedAt = DateTime.MinValue;
        var run = await RunAsync(step, (context, value) =>
        {
            if (value.Sample is not null) measuredAt = DateTime.UtcNow;
            if (value.InteractionRequest is not { Wait: { } wait } request || value.IsInteractionUpdate) return;
            Assert.Equal(policy, wait.Pause);
            context.Pause();
            if (skip) context.Resume(OperatorInteractionResponse.Skip(request.Id));
            held = Task.Run(async () =>
            {
                while (context.IsAwaitingOperator) await Task.Delay(20);
                await Task.Delay(300);
                Assert.True(context.Control.IsPaused);
                resumedAt = DateTime.UtcNow;
                context.Resume(null, transportOnly: true);
            });
        }, new PublishBandScalarStep { Name = "Measure" });
        await held;

        Assert.Equal(RunResult.Passed, run.Result);
        Assert.Equal([skip ? "Skipped" : "Pass", "Pass"], run.Steps.Select(row => row.OutcomeLabel));
        Assert.True(resumedAt > DateTime.MinValue && measuredAt >= resumedAt, "The next step ran while the program was paused.");
    }

    [Fact]
    public async Task Stop_ends_a_program_held_after_a_wait()
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var run = await RunAsync(new() { Name = "Soak", DurationSeconds = 0.3, Pause = WaitPausePolicy.AfterWait }, (context, value) =>
        {
            if (value.InteractionRequest is not null && !value.IsInteractionUpdate) context.Pause();
            if (value.ClosedInteractionId is not null) _ = Task.Delay(200).ContinueWith(_ => context.Abort(), TaskScheduler.Default);
        }, new PublishBandScalarStep { Name = "Measure" });
        Assert.NotEqual(RunResult.Passed, run.Result);
        Assert.Empty(run.Samples);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(15));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_a_freezing_pause_stops_the_countdown(bool freezes)
    {
        using var control = new OpenTapRunControlState();
        control.BeginRun(CancellationToken.None);
        var request = OperatorInteractionRequest.ForWait("Soak", "Soak", 0.5, canSkip: false, running: true,
            freezes ? WaitPausePolicy.FreezeCountdown : WaitPausePolicy.AfterWait);
        control.BeginPendingInteraction(request);
        control.Pause();
        var wait = Task.Run(() => control.WaitForElapsed(request.Id, TimeSpan.FromSeconds(0.5), _ => { }, freezes));
        if (!freezes)
        {
            Assert.True((await wait.WaitAsync(TimeSpan.FromSeconds(10))).WaitElapsed);
            Assert.True(control.IsPaused);
            return;
        }

        await Task.Delay(1_200);
        Assert.False(wait.IsCompleted);
        control.Resume(transportOnly: true);
        Assert.Equal(request.Id, control.PendingInteraction?.Id);
        var response = await wait.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(response.WaitElapsed);
        // Frozen time is not reported as time waited.
        Assert.InRange(response.WaitedSeconds, 0.5, 1.1);
        Assert.False(control.IsPaused);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(1801)]
    public void Preflight_rejects_an_unusable_duration(double seconds)
        => Assert.Throws<InvalidDataException>(() => PlanExecutionBudget.Validate(Plan(new TimedWaitStep { DurationSeconds = seconds }), physical: true));

    [Fact]
    public void Preflight_accepts_physical_waits_and_counts_repeated_time()
    {
        PlanExecutionBudget.Validate(Plan(new TimedWaitStep { DurationSeconds = 1800 }), physical: true);
        var repeat = new RepeatLoopStep { Count = 4 };
        repeat.ChildTestSteps.Add(new TimedWaitStep { DurationSeconds = 600 });
        Assert.Contains("scheduled dwell",
            Assert.Throws<InvalidDataException>(() => PlanExecutionBudget.Validate(Plan(repeat), physical: true)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Worker_client_closes_an_elapsed_wait_and_forwards_a_skip()
    {
        using var temp = new TempDataDirectory();
        using var worker = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, DataDirectory = temp.Path });
        OpenTapPluginSearch.SearchSerialized();
        var path = Path.Combine(temp.Path, "wait.TapPlan");
        Plan(new TimedWaitStep { Name = "Settle", DurationSeconds = 1 },
            new TimedWaitStep { Name = "Warm up", DurationSeconds = 600, Skip = WaitSkipPolicy.WhileWaiting }).Save(path);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await worker.LoadPlanAsync(path, timeout.Token);
        var openAfterClose = true;
        var skip = Task.FromResult(false);
        var run = await worker.RunAsync(new Observer(value =>
        {
            if (value.ClosedInteractionId is not null) openAfterClose = worker.IsAwaitingOperator || worker.PendingInteraction is not null;
            if (value.InteractionRequest is { Wait.CanSkip: true } request && !value.IsInteractionUpdate)
                skip = worker.SubmitOperatorResponseAsync(OperatorInteractionResponse.Skip(request.Id));
        }), timeout.Token);
        Assert.False(openAfterClose);
        Assert.True(await skip);
        Assert.Equal(RunResult.Passed, run.Result);
        Assert.Equal(["Pass", "Skipped"], run.Steps.Select(row => row.OutcomeLabel));
        Assert.Equal(["Pass", "Skipped"], worker.StepTree.Select(node => node.StatusText));
        AssertNoMeasurements(run);
    }

    private static void AssertNoMeasurements(OpenTapRunSummary run)
    {
        Assert.Empty(run.Samples);
        Assert.Empty(run.Events);
        Assert.All(run.Steps, step => Assert.Null(step.OutcomeDetail));
    }

    private static TestPlan Plan(params ITestStep[] steps)
    {
        var plan = new TestPlan();
        foreach (var step in steps) plan.ChildTestSteps.Add(step);
        return plan;
    }

    private static async Task<OpenTapRunSummary> RunAsync(TimedWaitStep step, Action<OpenTapRunContext, OpenTapProgress> observe, params ITestStep[] rest)
    {
        using var temp = new TempDataDirectory();
        OpenTapPluginSearch.SearchSerialized();
        using var context = new OpenTapRunContext(new AppSettings { UseMockVisa = true, DataDirectory = temp.Path }, Serilog.Log.Logger);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        return await context.ExecuteAsync(Plan([step, .. rest]), "wait", null, null, new Observer(value => observe(context, value)), timeout.Token,
            "wait-run", (_, _, _, _, _) => { }, (_, name) => name, null, null, null);
    }

    private sealed class Observer(Action<OpenTapProgress> report) : IProgress<OpenTapProgress>
    {
        public void Report(OpenTapProgress value) => report(value);
    }
}
