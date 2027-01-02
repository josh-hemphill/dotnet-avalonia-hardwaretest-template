using System.Collections.Concurrent;
using System.Diagnostics;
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
        // Each second is reported once. A busy computer may miss one.
        Assert.Equal(2, remaining[0]);
        Assert.Equal(remaining.Distinct(), remaining);
        Assert.All(remaining, value => Assert.Contains(value, new double?[] { 2, 1 }));
        Assert.Equal([shown!.Id], closed);
        var step = Assert.Single(run.Steps);
        Assert.Equal("Pass", step.OutcomeLabel);
        Assert.True(_test.Elapsed >= TimeSpan.FromSeconds(1.2));
        AssertRecorded(step, 1.2, TimedWaitResult.Completed, minimum: 1.2);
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
        Assert.Equal(policy == WaitSkipPolicy.BeforeStartOrWhileWaiting, requests[0].CanSkipLater);
        Assert.Equal(["Skipped", "Pass"], run.Steps.Select(row => row.OutcomeLabel));
        Assert.False(run.Steps[0].Passed);
        AssertRecorded(run.Steps[0], 600, TimedWaitResult.Skipped);
        Assert.Matches("^Skipped after [0-9.]+ of 600 s$", run.Steps[0].OutcomeDetail);
        if (policy != WaitSkipPolicy.WhileWaiting) Assert.Equal(0, run.Steps[0].TimedWait!.WaitedSeconds);
        Assert.Equal("Skipped", live[^1]);
        _ = Assert.Single(run.Samples);
        // A skipped wait is neither a pass nor a failure in the triage counts.
        var triage = RunTriageSummary.FromRecord(new TestRunRecord { Steps = run.Steps });
        Assert.Null(triage.FirstFail);
        Assert.Equal(1, triage.PathPassCount);
    }

    [Fact]
    public async Task Exported_results_list_the_planned_and_waited_seconds_of_every_wait()
    {
        string[] tables = [], rows = [];
        var run = await RunPlanAsync(Plan(new TimedWaitStep { Name = "Warm up", DurationSeconds = 600, Skip = WaitSkipPolicy.BeforeStart },
            new TimedWaitStep { Name = "Settle", DurationSeconds = 0.05 }, new PublishBandScalarStep { Name = "Measure" }), (context, value) =>
        {
            if (value.InteractionRequest is { Wait.Running: false } offer) context.Resume(OperatorInteractionResponse.Skip(offer.Id));
        }, exported: folder =>
        {
            tables = [.. Directory.GetFiles(folder, "*.csv").Select(file => Path.GetFileNameWithoutExtension(file)).Order(StringComparer.Ordinal)];
            rows = File.ReadAllLines(Path.Combine(folder, "OperatorWait.csv"));
        });
        Assert.Equal(["OperatorWait", "Scalar"], tables);
        Assert.Equal("StepRunId,Outcome,PlannedSeconds,WaitedSeconds", rows[0]);
        var waited = run.Steps[1].TimedWait!.WaitedSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(["Skipped,600,0", "Completed,0.05," + waited], rows[1..].Select(row => row[(row.IndexOf(',', StringComparison.Ordinal) + 1)..]));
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
    public async Task Stop_ends_a_wait_and_records_how_long_it_ran()
    {
        foreach (var offered in new[] { false, true })
        {
            var run = await RunAsync(new() { Name = "Soak", DurationSeconds = 600, Skip = offered ? WaitSkipPolicy.BeforeStart : WaitSkipPolicy.Never },
                (context, value) => { if (value.InteractionRequest is not null) context.Abort(); },
                new QuietStep { Name = "Next", Act = () => Assert.Fail("A step ran after the stop.") });
            Assert.Equal(RunResult.Cancelled, run.Result);
            var step = Assert.Single(run.Steps);
            Assert.Equal("Cancelled", step.OutcomeLabel);
            AssertRecorded(step, 600, TimedWaitResult.Stopped);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_time_limit_ends_an_unanswered_offer_and_a_frozen_wait(bool frozen)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var run = await RunPlanAsync(Plan(new TimedWaitStep { Name = "Soak", DurationSeconds = 600, Skip = frozen ? WaitSkipPolicy.Never : WaitSkipPolicy.BeforeStart, Pause = WaitPausePolicy.FreezeCountdown }),
            (context, value) => { if (frozen && value.InteractionRequest is not null) context.Pause(); },
            new() { MaximumRunDuration = TimeSpan.FromSeconds(1) });
        Assert.Equal(RunResult.Error, run.Result);
        Assert.Contains("execution-duration budget", run.ErrorMessage, StringComparison.Ordinal);
        var step = Assert.Single(run.Steps);
        Assert.Equal("Cancelled", step.OutcomeLabel);
        AssertRecorded(step, 600, TimedWaitResult.Stopped);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(15));
    }

    [Theory]
    [InlineData(WaitPausePolicy.AfterWait, false)]
    [InlineData(WaitPausePolicy.AfterWait, true)]
    [InlineData(WaitPausePolicy.FreezeCountdown, true)]
    // The step's own setting must reach the clock: only a freezing wait excludes the held time.
    public async Task Pause_during_a_wait_holds_the_program_before_the_next_step(WaitPausePolicy policy, bool skip)
    {
        var step = new TimedWaitStep { Name = "Soak", DurationSeconds = skip ? 600 : 0.6, Skip = WaitSkipPolicy.WhileWaiting, Pause = policy };
        // This step never looks at the pause itself, like a step that goes straight to its instrument.
        var next = new QuietStep { Name = "Next" };
        var held = Task.CompletedTask;
        var resumedAt = DateTime.MinValue;
        var run = await RunAsync(step, (context, value) =>
        {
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
        }, next, new PublishBandScalarStep { Name = "Measure" });
        await held;

        Assert.Equal(RunResult.Passed, run.Result);
        Assert.Equal([skip ? "Skipped" : "Pass", "NotSet", "Pass"], run.Steps.Select(row => row.Message));
        Assert.True(resumedAt > DateTime.MinValue && next.RanAt >= resumedAt, "The next step ran while the program was paused.");
    }

    [Theory]
    [InlineData(WaitPausePolicy.FreezeCountdown)]
    [InlineData(WaitPausePolicy.AfterWait)]
    [InlineData(WaitPausePolicy.Never)]
    public async Task Pause_asked_for_while_a_wait_is_offered_does_what_the_card_says(WaitPausePolicy policy)
    {
        var time = new ManualTime();
        using var control = new OpenTapRunControlState(time);
        var shown = new TaskCompletionSource();
        var closed = new TaskCompletionSource();
        var next = new QuietStep { Name = "Next" };
        var running = RunPlanAsync(Plan(new TimedWaitStep { Name = "Soak", DurationSeconds = 60, Skip = WaitSkipPolicy.BeforeStart, Pause = policy }, next), (context, value) =>
        {
            if (value.InteractionRequest is { Wait.Running: false } offer)
            {
                // The card needs the authored choice to say what the pause will do.
                Assert.Equal(policy, offer.Wait!.Pause);
                context.Pause();
                context.Resume(OperatorInteractionResponse.Continue(offer.Id));
            }

            if (value.InteractionRequest is { Wait.Running: true }) _ = shown.TrySetResult();
            if (value.ClosedInteractionId is not null) _ = closed.TrySetResult();
        }, control: control);
        await shown.Task.WaitAsync(TimeSpan.FromSeconds(20));
        if (policy == WaitPausePolicy.FreezeCountdown)
        {
            time.Advance(1_000);
            await Task.Delay(200);
            Assert.False(closed.Task.IsCompleted);
            control.Resume(transportOnly: true);
            await time.Counting.WaitAsync(TimeSpan.FromSeconds(20));
            time.Advance(60);
        }
        else
        {
            await time.Counting.WaitAsync(TimeSpan.FromSeconds(20));
            time.Advance(60);
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Delay(200);
            Assert.True(control.IsPaused);
            Assert.Equal(DateTime.MinValue, next.RanAt);
            control.Resume(transportOnly: true);
        }

        var run = await running;
        Assert.Equal(RunResult.Passed, run.Result);
        Assert.Equal(60, run.Steps[0].TimedWait!.WaitedSeconds);
        Assert.NotEqual(DateTime.MinValue, next.RanAt);
    }

    [Theory]
    [InlineData(WaitPausePolicy.FreezeCountdown, 60)]
    [InlineData(WaitPausePolicy.AfterWait, 110)]
    public async Task Plan_pause_choice_decides_whether_held_time_counts(WaitPausePolicy policy, double counted)
    {
        var time = new ManualTime();
        using var control = new OpenTapRunControlState(time);
        var closed = new TaskCompletionSource();
        var step = new TimedWaitStep { Name = "Soak", DurationSeconds = 60, Pause = policy };
        var running = RunPlanAsync(Plan(step), (context, value) =>
        {
            if (value.ClosedInteractionId is not null) _ = closed.TrySetResult();
        }, control: control);
        await time.Counting.WaitAsync(TimeSpan.FromSeconds(20));
        time.Advance(10);
        control.Pause();
        time.Advance(100);
        if (policy == WaitPausePolicy.AfterWait) await closed.Task.WaitAsync(TimeSpan.FromSeconds(20));
        control.Resume(transportOnly: true);
        if (policy == WaitPausePolicy.FreezeCountdown) time.Advance(50);
        var run = await running;
        Assert.Equal(RunResult.Passed, run.Result);
        Assert.Equal(counted, Assert.Single(run.Steps).TimedWait!.WaitedSeconds);
    }

    [Theory]
    [InlineData(true, 20)]
    [InlineData(false, 0)]
    public async Task Skip_that_arrives_after_a_stop_leaves_the_wait_stopped(bool running, double waited)
    {
        var time = new ManualTime();
        using var stop = new CancellationTokenSource();
        using var control = new OpenTapRunControlState(time);
        var accepted = new List<bool>();
        var asked = new TaskCompletionSource<OperatorInteractionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var step = new TimedWaitStep { Name = "Soak", DurationSeconds = 60, Skip = running ? WaitSkipPolicy.WhileWaiting : WaitSkipPolicy.BeforeStart };
        var pending = RunPlanAsync(Plan(step), (context, value) =>
        {
            if (value.InteractionRequest is { } request) _ = asked.TrySetResult(request);
        }, control: control, stop: stop.Token);
        var open = await asked.Task.WaitAsync(TimeSpan.FromSeconds(20));
        if (running) await time.Counting.WaitAsync(TimeSpan.FromSeconds(20));
        time.Advance(20);
        // The stop has reached the countdown, but has not closed the card yet.
        using var late = control.Token.Register(() =>
        {
            time.Advance(5);
            accepted.Add(control.TryResume(OperatorInteractionResponse.Skip(open.Id), transportOnly: false));
        });
        stop.Cancel();
        var run = await pending;
        Assert.Equal([false], accepted);
        Assert.Equal(RunResult.Cancelled, run.Result);
        var recorded = Assert.Single(run.Steps);
        Assert.Equal("Cancelled", recorded.OutcomeLabel);
        Assert.Equal((TimedWaitResult.Stopped, 60, waited), (recorded.TimedWait!.Outcome, recorded.TimedWait.PlannedSeconds, recorded.TimedWait.WaitedSeconds));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Wait_that_ends_as_a_stop_arrives_does_not_let_the_next_step_start(bool throughToken)
    {
        var time = new ManualTime();
        using var stop = new CancellationTokenSource();
        using var control = new OpenTapRunControlState(time);
        var finished = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new QuietStep { Name = "Next", Act = () => started.TrySetResult() };
        var running = RunPlanAsync(Plan(new TimedWaitStep { Name = "Soak", DurationSeconds = 60 }, next), (_, _) => { }, control: control,
            update: (_, name, status, _) => { if (name == "Soak" && status is not "Running") _ = finished.TrySetResult(status); }, stop: stop.Token);
        await time.Counting.WaitAsync(TimeSpan.FromSeconds(20));

        // The time is up when the stop reads the clock, so the wait is over. The stop then takes a while to reach the program.
        var stopping = Environment.CurrentManagedThreadId;
        time.BeforeRead = () => { if (Environment.CurrentManagedThreadId == stopping) time.Advance(60); };
        var held = false;
        control.StopArrived = () => held = finished.Task.Wait(TimeSpan.FromSeconds(20)) && !started.Task.Wait(500) && !control.WaitPauseGate(0);
        if (throughToken) stop.Cancel();
        else control.Abort();
        Assert.True(held);
        var run = await running;
        Assert.False(started.Task.IsCompleted);
        Assert.Equal(RunResult.Cancelled, run.Result);
        var step = Assert.Single(run.Steps);
        Assert.Equal("Pass", step.OutcomeLabel);
        Assert.Equal((TimedWaitResult.Completed, 60d), (step.TimedWait!.Outcome, step.TimedWait.WaitedSeconds));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pause_after_the_last_wait_holds_the_run_open(bool stop)
    {
        using var control = new OpenTapRunControlState();
        var published = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = RunPlanAsync(Plan(new TimedWaitStep { Name = "Soak", DurationSeconds = 0.3, Pause = WaitPausePolicy.AfterWait }), (_, value) =>
        {
            if (value.InteractionRequest is not null && !value.IsInteractionUpdate) control.Pause();
        }, control: control, update: (_, name, status, _) => { if (name == "Soak" && status is not "Running") _ = published.TrySetResult(status); });
        Assert.Equal("Pass", await published.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        // The outcome is known, and nothing follows it, but the operator's pause still holds the run.
        Assert.NotSame(running, await Task.WhenAny(running, Task.Delay(500)));
        Assert.True(control.IsPaused);
        if (stop) control.Abort();
        else control.Resume(transportOnly: true);
        var run = await running;
        Assert.Equal(stop ? RunResult.Cancelled : RunResult.Passed, run.Result);
        var step = Assert.Single(run.Steps);
        Assert.Equal("Pass", step.OutcomeLabel);
        AssertRecorded(step, 0.3, TimedWaitResult.Completed, minimum: 0.3);
    }

    [Fact]
    public async Task Group_or_loop_of_skipped_waits_is_skipped_and_so_is_a_run_that_did_nothing_else()
    {
        var group = new TestGroupStep { Name = "Warm up" };
        group.ChildTestSteps.Add(Skippable("Oven"));
        var loop = new RepeatLoopStep { Name = "Soaks", Count = 2 };
        loop.ChildTestSteps.Add(Skippable("Soak"));
        var final = new Dictionary<string, string>();
        var run = await RunPlanAsync(Plan(group, loop), SkipAll, update: (_, name, status, _) => final[name!] = status);
        Assert.Equal(RunResult.Skipped, run.Result);
        Assert.All(run.Steps, step => Assert.Equal(("Skipped", false), (step.OutcomeLabel, step.Passed)));
        Assert.All(["Warm up", "Soaks"], name => Assert.Equal("Skipped", final[name]));

        // The saved record accepts a run that only skipped waits, and rejects one that shows none.
        var record = new TestRunRecord { Result = run.Result, Steps = run.Steps };
        RunExecutionScopes.RequireConsistentEvidence(record);
        foreach (var step in run.Steps) step.TimedWait = null;
        _ = Assert.Throws<InvalidDataException>(() => RunExecutionScopes.RequireConsistentEvidence(record));
    }

    [Fact]
    public async Task Any_other_work_keeps_the_group_and_run_verdict()
    {
        var group = new TestGroupStep { Name = "Mixed" };
        group.ChildTestSteps.Add(Skippable("Oven"));
        group.ChildTestSteps.Add(new PublishBandScalarStep { Name = "Measure" });
        var loop = new RepeatLoopStep { Name = "Soaks", Count = 2 };
        loop.ChildTestSteps.Add(Skippable("Soak", seconds: 0.2));
        var loops = 0;
        var reported = new List<string?>();
        var mirrored = new List<string?>();
        var run = await RunPlanAsync(Plan(group, loop), (context, value) =>
        {
            if (value.Message == "Running Soak") reported.Add(value.KeyValue);
            if (value.InteractionRequest is not { } request || value.IsInteractionUpdate) return;
            if (request.ProducerStepName == "Oven" || loops++ == 0) context.Resume(OperatorInteractionResponse.Skip(request.Id));
        }, update: (_, name, status, detail) => { if ((name, status) == ("Soak", "Running")) mirrored.Add(detail); });
        // Each round starts without the outcome of the one before, in Operator and in the host's own tree.
        Assert.Equal(2, reported.Count);
        Assert.All(reported.Concat(mirrored), detail => Assert.Equal(string.Empty, detail));
        Assert.Equal(2, mirrored.Count);
        Assert.Equal(RunResult.Passed, run.Result);
        Assert.Equal(["Skipped", "Pass", "Pass", "Skipped", "Pass", "Pass"], run.Steps.Select(step => step.OutcomeLabel));

        // An older step without a verdict is work too. The skip changes nothing about it.
        var legacy = await RunPlanAsync(Plan(Skippable("Oven"), new QuietStep { Name = "Legacy" }), SkipAll);
        Assert.Equal(RunResult.Unknown, legacy.Result);
        Assert.Equal(["Skipped", "NotSet"], legacy.Steps.Select(step => step.Message));
    }

    [Fact]
    public async Task Skipped_wait_does_not_change_how_the_other_steps_are_judged()
    {
        static Task<OpenTapRunSummary> Run(WaitSkipPolicy skip)
        {
            return RunPlanAsync(Plan(new TimedWaitStep { Name = "Oven", DurationSeconds = 0.1, Skip = skip },
                new LenientStep { Name = "Trend", Judged = Verdict.Pass }, new LenientStep { Name = "Legacy", Row = "Pass" }), SkipAll);
        }

        var full = await Run(WaitSkipPolicy.Never);
        var skipped = await Run(WaitSkipPolicy.BeforeStart);
        Assert.Equal(["Pass", "Pass", "NotSet"], full.Steps.Select(step => step.Message));
        Assert.Equal(["Skipped", "Pass", "NotSet"], skipped.Steps.Select(step => step.Message));
        Assert.Equal((full.Result, full.Verdict), (skipped.Result, skipped.Verdict));
    }

    [Fact]
    public async Task Time_Guard_that_ran_out_keeps_its_own_verdict_around_a_skipped_wait()
    {
        using var control = new OpenTapRunControlState();
        var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = new TimedWaitStep { Name = "Soak", DurationSeconds = 600, Skip = WaitSkipPolicy.WhileWaiting, Pause = WaitPausePolicy.AfterWait };
        var plan = Plan(Guard(wait));
        // The engine raises this on the thread of the step, and the guard ends that thread when its time is up.
        plan.BreakOffered += (_, offered) =>
        {
            if (offered.TestStepRun.TestStepName == "Soak") _ = TapThread.Current.AbortToken.Register(() => expired.TrySetResult());
        };
        var running = RunPlanAsync(plan, (context, value) =>
        {
            if (value.InteractionRequest is null || value.IsInteractionUpdate) return;
            context.Pause();
            SkipAll(context, value);
        }, control: control);
        await expired.Task.WaitAsync(TimeSpan.FromSeconds(20)); // The hold after the wait uses up the time that the guard allows.
        control.Resume(transportOnly: true);
        var run = await running;
        Assert.Equal(["Skipped", "Inconclusive"], run.Steps.Select(step => step.Message));
        Assert.Equal(RunResult.Unknown, run.Result);
    }

    [Fact]
    public async Task Parent_step_keeps_the_result_of_its_own_work_when_its_wait_was_skipped()
    {
        var parent = new WorkingParent { Name = "Vendor check" };
        parent.ChildTestSteps.Add(Skippable("Oven"));
        var run = await RunPlanAsync(Plan(parent), SkipAll);
        Assert.Equal(RunResult.Passed, run.Result);
        Assert.Equal(["Skipped", "Pass"], run.Steps.Select(step => step.OutcomeLabel));
        Assert.Equal("Pass", Assert.Single(run.Samples).RowVerdict);
    }

    [Theory]
    [InlineData("group", false, RunResult.Skipped)]
    [InlineData("loop", false, RunResult.Skipped)]
    [InlineData("group", true, RunResult.Passed)]
    [InlineData("sequence", false, RunResult.Passed)]
    public async Task Pass_of_a_group_of_skipped_waits_does_not_judge_the_reading_of_its_parent(string inside, bool judged, RunResult expected)
    {
        // The group and the loop of this template pass whatever they hold, and the engine hands that Pass to the parent.
        // The engine's own sequence passes nothing on, so there the Pass can only be the parent's.
        var group = inside switch
        {
            "group" => new TestGroupStep { Name = "Soaks" },
            "loop" => new RepeatLoopStep { Name = "Soaks", Count = 2 },
            _ => EngineStep("SequenceStep"),
        };
        group.ChildTestSteps.Add(Skippable("Oven"));
        ITestStep parent = judged ? new WorkingParent { Name = "Vendor check" } : new RepeatStep { Name = "Vendor check" };
        parent.ChildTestSteps.Add(group);
        var run = await RunPlanAsync(Plan(parent, new NotApplicableStep { Name = "Option" }), SkipAll);
        Assert.Equal(expected, run.Result);
        // The parent keeps the result of its own work either way. Only the run needs a judged reading.
        Assert.Equal("Pass", Assert.Single(run.Steps, step => step.StepType == "Vendor check").OutcomeLabel);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Skipped_measurement_elsewhere_does_not_erase_the_work_beside_a_skipped_wait(bool worked)
    {
        // This parent publishes a value without a verdict of its own. Only its Pass says that it worked,
        // and the wait inside it cannot be where that Pass comes from.
        ITestStep parent = worked ? new RepeatStep { Name = "Vendor check" } : new TestGroupStep { Name = "Vendor check" };
        parent.ChildTestSteps.Add(Skippable("Oven"));
        var run = await RunPlanAsync(Plan(parent, new NotApplicableStep { Name = "Option" }), SkipAll);
        Assert.Equal(worked ? RunResult.Passed : RunResult.Skipped, run.Result);
        Assert.Equal(["Skipped", worked ? "Pass" : "Skipped", "Skipped"], run.Steps.Select(step => step.OutcomeLabel));
    }

    [Fact]
    public async Task Groups_that_did_something_keep_their_pass_in_a_run_that_measured_nothing()
    {
        static TestGroupStep Group(string name, params ITestStep[] steps)
        {
            var group = new TestGroupStep { Name = name };
            foreach (var step in steps) group.ChildTestSteps.Add(step);
            return group;
        }

        var run = await RunPlanAsync(Plan(new NotApplicableStep { Name = "Option" },
            Group("Prepared", Skippable("Oven"), new QuietStep { Name = "Confirm", Judged = Verdict.Pass }),
            Group("Confirmed", new QuietStep { Name = "Check", Judged = Verdict.Pass }), Group("Empty")), SkipAll);
        Assert.Equal(RunResult.Skipped, run.Result);
        Assert.Equal(["Option=Skipped", "Oven=Skipped", "Confirm=Pass", "Prepared=Pass", "Check=Pass", "Confirmed=Pass", "Empty=Skipped"],
            run.Steps.Select(step => $"{step.StepType}={step.OutcomeLabel}"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Vendor_step_that_shares_the_name_of_a_loop_is_work(bool beside)
    {
        var steps = beside ? new ITestStep[] { Skippable("Oven"), new NotApplicableStep { Name = "Option" } } : [Skippable("Oven")];
        var run = await RunPlanAsync(Plan([new RepeatStep { Name = "Vendor check" }, .. steps]), SkipAll);
        Assert.Equal(RunResult.Passed, run.Result);
        Assert.Equal("Pass", run.Steps[0].OutcomeLabel);
    }

    [Fact]
    public void Only_steps_that_do_nothing_but_run_their_children_count_as_groups()
    {
        OpenTapPluginSearch.SearchSerialized();
        var engine = EngineStep("SequenceStep").GetType().Assembly.GetExportedTypes().Where(type => !type.IsAbstract && typeof(ITestStep).IsAssignableFrom(type));
        // A new engine step that holds children must be looked at before it counts as a group.
        Assert.Equal(["IfStep", "LockStep", "ParallelStep", "RepeatStep", "SequenceStep", "SweepLoop", "SweepLoopRange", "SweepParameterRangeStep",
            "SweepParameterStep", "TestPlanReference", "TimeGuardStep"],
            engine.Where(type => OpenTapStepKinds.IsGrouping(EngineStep(type.Name))).Select(type => type.Name).Order(StringComparer.Ordinal));
        Assert.All(new ITestStep[] { new TestGroupStep(), new RepeatLoopStep() }, step => Assert.True(OpenTapStepKinds.IsGrouping(step)));
        Assert.All(new ITestStep[] { new RepeatStep(), new WorkingParent(), new TimedWaitStep() }, step => Assert.False(OpenTapStepKinds.IsGrouping(step)));
        Assert.False(OpenTapStepKinds.IsGrouping(null));
    }

    private static ITestStep EngineStep(string name) => (ITestStep)TypeData.GetTypeData("OpenTap.Plugins.BasicSteps." + name).CreateInstance();

    [Theory]
    [InlineData("LockStep", false)]
    [InlineData("LockStep", true)]
    [InlineData("TimeGuardStep", false)]
    [InlineData("TimeGuardStep", true)]
    [InlineData("SequenceStep", true)]
    public async Task Engine_step_around_a_skipped_wait_is_skipped_too(string name, bool measuredBeside)
    {
        OpenTapPluginSearch.SearchSerialized();
        var holder = EngineStep(name);
        holder.Name = "Holder";
        holder.ChildTestSteps.Add(Skippable("Oven"));
        var group = new TestGroupStep { Name = "Soaks" };
        group.ChildTestSteps.Add(holder);
        var run = await RunPlanAsync(Plan(measuredBeside ? [group, new PublishBandScalarStep { Name = "Measure" }] : [group]), SkipAll);
        Assert.Equal(measuredBeside ? RunResult.Passed : RunResult.Skipped, run.Result);
        Assert.All(run.Steps.Where(step => step.StepType != "Measure"), step => Assert.Equal("Skipped", step.OutcomeLabel));
    }

    [Theory]
    [InlineData(WaitSkipPolicy.Never)]
    [InlineData(WaitSkipPolicy.BeforeStart)]
    public async Task Time_Guard_that_runs_out_ends_the_wait_and_the_program_goes_on(WaitSkipPolicy skip)
    {
        var guard = Guard(new TimedWaitStep { Name = "Soak", DurationSeconds = 600, Skip = skip });
        using var control = new OpenTapRunControlState();
        var ids = new ConcurrentBag<string>();
        var closed = new ConcurrentBag<string>();
        var open = true;
        var run = await RunPlanAsync(Plan(guard, new QuietStep { Name = "Next", Act = () => open = control.PendingInteraction is not null || control.IsPaused }), (_, value) =>
        {
            if (value.InteractionRequest is { } request && !value.IsInteractionUpdate) ids.Add(request.Id);
            if (value.ClosedInteractionId is { } id) closed.Add(id);
        }, control: control);
        Assert.False(open);
        Assert.Equal(Assert.Single(ids), Assert.Single(closed));
        var wait = run.Steps.Single(step => step.StepType == "Soak");
        Assert.Equal((TimedWaitResult.Stopped, "Cancelled"), (wait.TimedWait!.Outcome, wait.OutcomeLabel));
        // The guard's second also covers the start of its step. Another test checks the counted time with a clock of its own.
        if (skip == WaitSkipPolicy.Never) Assert.InRange(wait.TimedWait.WaitedSeconds, 0, 30);
        else Assert.Equal(0, wait.TimedWait.WaitedSeconds);
    }

    [Fact]
    public async Task Identity_check_does_not_start_while_the_program_is_held()
    {
        using var control = new OpenTapRunControlState();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var meter = new QuietMeter();
        var running = RunPlanAsync(Plan(new QuietStep
        {
            Name = "Before",
            Act = () =>
            {
                control.Pause();
                held.SetResult();
            },
        }, new IdentityCheckStep { Name = "Identity", Instrument = meter, Dut = new HardwareDut() }), (_, _) => { }, control: control);
        _ = await Task.WhenAny(running, held.Task).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotSame(running, await Task.WhenAny(running, Task.Delay(500)));
        Assert.Equal(0, meter.Queries);
        control.Resume(transportOnly: true);
        _ = await running;
        Assert.Equal(1, meter.Queries);
    }

    /// A Time Guard that lets the program go on when its time is up. Its real clock also counts the start of the child,
    /// so the time leaves room for a slow machine. Tests that need an exact order use <see cref="EndedBranch"/>.
    private static ITestStep Guard(ITestStep child, double seconds = 5)
    {
        OpenTapPluginSearch.SearchSerialized();
        var guard = EngineStep("TimeGuardStep");
        guard.Name = "Guard";
        void Set(string property, object value)
        {
            guard.GetType().GetProperty(property)!.SetValue(guard, value);
        }

        Set("Timeout", seconds);
        Set("StopOnTimeout", false);
        Set("TimeoutVerdict", Verdict.Inconclusive); // An error would end the plan by its default break condition.
        guard.ChildTestSteps.Add(child);
        return guard;
    }

    [Theory]
    [InlineData(WaitSkipPolicy.Never, false)]
    [InlineData(WaitSkipPolicy.Never, true)]
    [InlineData(WaitSkipPolicy.BeforeStart, false)]
    public async Task Pause_still_holds_the_program_when_a_Time_Guard_runs_out(WaitSkipPolicy skip, bool stop)
    {
        using var control = new OpenTapRunControlState();
        TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously), opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = 0;
        var guard = new EndedBranch { Name = "Guard", When = opened.Task };
        guard.ChildTestSteps.Add(new TimedWaitStep { Name = "Soak", DurationSeconds = 600, Skip = skip, Pause = WaitPausePolicy.FreezeCountdown });
        var running = RunPlanAsync(Plan(guard, new QuietStep { Name = "Next", Act = () => next++ }), (context, value) =>
        {
            if (value.InteractionRequest is not null && !value.IsInteractionUpdate)
            {
                context.Pause();
                _ = opened.TrySetResult();
            }

            if (value.ClosedInteractionId is not null) _ = closed.TrySetResult();
        }, control: control);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotSame(running, await Task.WhenAny(running, Task.Delay(500)));
        Assert.Equal((0, true), (next, control.IsPaused));
        if (stop) control.Abort();
        else control.Resume(transportOnly: true);
        var run = await running;
        Assert.Equal((stop ? 0 : 1, stop), (next, run.Result == RunResult.Cancelled));
        Assert.Equal(TimedWaitResult.Stopped, run.Steps.Single(step => step.StepType == "Soak").TimedWait!.Outcome);
    }

    [Theory]
    [InlineData(WaitSkipPolicy.Never)]
    [InlineData(WaitSkipPolicy.BeforeStart)]
    [InlineData(WaitSkipPolicy.WhileWaiting)]
    public async Task Time_Guard_that_runs_out_during_a_later_pause_leaves_the_finished_wait_alone(WaitSkipPolicy skip)
    {
        var skipped = skip != WaitSkipPolicy.Never;
        var time = new ManualTime();
        using var control = new OpenTapRunControlState(time);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishedFirst = false; // Noted by the event itself, because the test can continue much later.
        var next = 0;
        var wait = new TimedWaitStep { Name = "Soak", DurationSeconds = 600, Skip = skip, Pause = WaitPausePolicy.AfterWait };
        // Ends its branch as a Time Guard does, but only once the wait is over.
        var guard = new EndedBranch { Name = "Guard", When = finished.Task, Ended = () => expired.TrySetResult() };
        guard.ChildTestSteps.Add(wait);
        var running = RunPlanAsync(Plan(guard, new QuietStep { Name = "Next", Act = () => next++ }), (context, value) =>
        {
            if (value.Verdict is "Pass" or "Skipped" && !finished.Task.IsCompleted)
            {
                finishedFirst = !expired.Task.IsCompleted;
                _ = finished.TrySetResult();
            }

            if (value.InteractionRequest is not { } request || value.IsInteractionUpdate) return;
            context.Pause();
            if (skipped) context.Resume(OperatorInteractionResponse.Skip(request.Id));
        }, control: control);
        if (!skipped)
        {
            await time.Counting.WaitAsync(TimeSpan.FromSeconds(20));
            time.Advance(600);
        }

        await Task.WhenAll(finished.Task, expired.Task).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(finishedFirst);
        Assert.NotSame(running, await Task.WhenAny(running, Task.Delay(300)));
        Assert.Equal((0, true), (next, control.IsPaused));
        control.Resume(transportOnly: true);
        var run = await running;
        Assert.Equal(1, next);
        var step = run.Steps.Single(step => step.StepType == "Soak");
        Assert.Equal((skipped ? "Skipped" : "Pass", !skipped), (step.OutcomeLabel, step.Passed));
        Assert.Equal(skipped ? TimedWaitResult.Skipped : TimedWaitResult.Completed, step.TimedWait!.Outcome);
        Assert.NotEqual(RunResult.Cancelled, run.Result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Group_that_the_station_emptied_does_not_make_a_skipped_run_pass(bool measured)
    {
        var emptied = new TestGroupStep { Name = "Warm up" };
        emptied.ChildTestSteps.Add(new TimedWaitStep { Name = "Oven", Enabled = false });
        var loop = new RepeatLoopStep { Name = "Rounds", Count = 2 };
        loop.ChildTestSteps.Add(new TimedWaitStep { Name = "Rest", Enabled = false });
        var group = new TestGroupStep { Name = "Soaks" };
        group.ChildTestSteps.Add(Skippable("Soak"));
        ITestStep[] steps = [emptied, loop, group];
        var run = await RunPlanAsync(Plan(measured ? [.. steps, new PublishBandScalarStep { Name = "Measure" }] : steps), SkipAll);
        Assert.Equal(measured ? RunResult.Passed : RunResult.Skipped, run.Result);
        Assert.DoesNotContain(run.Steps, step => step.StepType is "Oven" or "Rest");
        // A Pass on the emptied groups would make the Run board show a skipped program as passed.
        Assert.All(run.Steps.Where(step => step.StepType is "Warm up" or "Rounds"), step => Assert.Equal(measured ? "Pass" : "Skipped", step.OutcomeLabel));
        Assert.Equal("Skipped", run.Steps.Single(step => step.StepType == "Soaks").OutcomeLabel);
        RunExecutionScopes.RequireConsistentEvidence(new() { Result = run.Result, Steps = run.Steps, Samples = run.Samples });
    }

    /// The Run board adds up the steps by itself, so an empty group must not be the one that passed.
    /// What happened in another part of the program makes no difference to the group.
    [Theory]
    [InlineData(false, null, RunResult.Skipped)]
    [InlineData(false, "skipped", RunResult.Skipped)]
    [InlineData(false, "measured", RunResult.Passed)]
    [InlineData(true, null, RunResult.Passed)]
    [InlineData(true, "skipped", RunResult.Passed)]
    public async Task Empty_group_beside_a_skipped_wait_does_not_pass_on_the_Run_board(bool measured, string? elsewhere, RunResult result)
    {
        var inner = new TestGroupStep { Name = "Later" };
        inner.ChildTestSteps.Add(new TestGroupStep { Name = "Empty" });
        var outer = new TestGroupStep { Name = "Soaks" };
        outer.ChildTestSteps.Add(inner);
        outer.ChildTestSteps.Add(Skippable("Soak"));
        if (measured) outer.ChildTestSteps.Add(new PublishBandScalarStep { Name = "Measure" });
        var shown = new ConcurrentDictionary<string, string>();
        ITestStep[] steps = elsewhere switch
        {
            "skipped" => [outer, new NotApplicableStep { Name = "Option" }],
            "measured" => [outer, new PublishBandScalarStep { Name = "Rail" }],
            _ => [outer],
        };
        var run = await RunPlanAsync(Plan(steps), SkipAll, update: (_, name, status, _) => shown[name!] = status);
        var expected = measured ? "Pass" : "Skipped";
        Assert.Equal(result, run.Result);
        Assert.Equal(("Skipped", expected, expected, expected), (shown["Soak"], shown["Empty"], shown["Later"], shown["Soaks"]));
        Assert.Equal((expected, expected, expected), (Label("Empty"), Label("Later"), Label("Soaks")));
        RunExecutionScopes.RequireConsistentEvidence(new() { Result = run.Result, Steps = run.Steps, Samples = run.Samples });

        string Label(string name)
        {
            return run.Steps.Single(step => step.StepType == name).OutcomeLabel;
        }
    }

    [Fact]
    public async Task Wait_skipped_at_the_last_moment_does_not_read_as_a_full_one()
    {
        var time = new ManualTime();
        using var control = new OpenTapRunControlState(time);
        var shown = new TaskCompletionSource<string>();
        var running = RunPlanAsync(Plan(Skippable("Soak", seconds: 60)), (context, value) =>
        {
            if (value.InteractionRequest is { } request) _ = shown.TrySetResult(request.Id);
        }, control: control);
        var id = await shown.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await time.Counting.WaitAsync(TimeSpan.FromSeconds(20));
        time.Advance(59.9997);
        Assert.True(control.TryResume(OperatorInteractionResponse.Skip(id), transportOnly: false));
        var wait = Assert.Single((await running).Steps).TimedWait!;
        Assert.Equal((59.999, "Skipped after 59.999 of 60 s"), (wait.WaitedSeconds, wait.Describe()));
    }

    [Fact]
    public async Task Full_wait_with_more_decimals_than_the_record_does_not_read_as_cut_short()
    {
        var time = new ManualTime();
        using var control = new OpenTapRunControlState(time);
        var running = RunPlanAsync(Plan(new TimedWaitStep { Name = "Soak", DurationSeconds = 1.0004 }), (_, _) => { }, control: control);
        await time.Counting.WaitAsync(TimeSpan.FromSeconds(20));
        time.Advance(1.0004);
        var wait = Assert.Single((await running).Steps).TimedWait!;
        Assert.Equal((TimedWaitResult.Completed, 1.0004), (wait.Outcome, wait.WaitedSeconds));
    }

    [Fact]
    public void Record_rejects_invalid_or_older_wait_evidence()
    {
        static TestRunRecord Record(TimedWaitResult wait, int schema)
        {
            return new() { SchemaVersion = schema, Steps = [new() { StepPath = "Soak", Message = "Pass", Passed = true, TimedWait = wait }] };
        }

        var valid = new TimedWaitResult(90, 90.02, TimedWaitResult.Completed);
        Assert.Equal("Waited 90 of 90 s", valid.Describe());
        // A short wait must not read as no wait at all.
        Assert.Equal("Waited 0.0412 of 0.04 s", new TimedWaitResult(0.04, 0.04123, TimedWaitResult.Completed).Describe());
        Assert.Equal("Skipped after 0.52 of 1.25 s", new TimedWaitResult(1.25, 0.5213, TimedWaitResult.Skipped).Describe());
        Assert.Equal("Skipped after 0 of 1.2 s", new TimedWaitResult(1.2, 0, TimedWaitResult.Skipped).Describe());
        Assert.Equal("Stopped after 12.5 of 600 s", new TimedWaitResult(600, 12.53, TimedWaitResult.Stopped).Describe());
        Assert.Equal("Stopped after 0.04 of 600 s", new TimedWaitResult(600, 0.041, TimedWaitResult.Stopped).Describe());
        Assert.Equal("Skipped after 59.96 of 60 s", new TimedWaitResult(60, 59.96, TimedWaitResult.Skipped).Describe());
        RunExecutionScopes.RequireConsistentEvidence(Record(valid, 11));
        _ = Assert.Throws<InvalidDataException>(() => RunExecutionScopes.RequireConsistentEvidence(Record(valid, 10)));
        foreach (var invalid in new[] { valid with { PlannedSeconds = 0 }, valid with { WaitedSeconds = -1 }, valid with { WaitedSeconds = double.NaN }, valid with { Outcome = "Later" } })
            _ = Assert.Throws<InvalidDataException>(() => RunExecutionScopes.RequireConsistentEvidence(Record(invalid, 11)));
    }

    [Fact]
    public void Station_can_leave_a_wait_out_but_not_change_it()
    {
        OpenTapPluginSearch.SearchSerialized();
        var step = Skippable("Soak");
        var plan = Plan(step);
        Assert.False(OpenTapParameterBridge.TrySet(step, nameof(TimedWaitStep.DurationSeconds), "1", out _));
        Assert.False(OpenTapParameterBridge.TrySet(step, nameof(TimedWaitStep.Message), "Go", out _));
        Assert.Equal(600, step.DurationSeconds);
        Assert.Equal([nameof(ITestStep.Enabled)], OpenTapParameterBridge.Enumerate(step, "s", step.Id.ToString(), "Soak", includeReadOnly: true)
            .Select(item => item.MemberKey[(item.MemberKey.LastIndexOf('/') + 1)..]));
        Assert.True(OpenTapParameterBridge.TrySet(step, nameof(ITestStep.Enabled), "false", out _));
        Assert.False(step.Enabled);
        // The author can still forward the duration on purpose, within its limits.
        _ = TypeData.GetTypeData(step).GetMember(nameof(TimedWaitStep.DurationSeconds)).Parameterize(target: plan, source: step, name: "Soak time");
        Assert.False(OpenTapParameterBridge.TrySet(plan, "Soak time", "1801", out _));
        Assert.True(OpenTapParameterBridge.TrySet(plan, "Soak time", "30", out _));
        Assert.Equal(30, step.DurationSeconds);
    }

    [Fact]
    public async Task Disabled_wait_neither_holds_the_program_nor_leaves_a_record()
    {
        var prompts = 0;
        var run = await RunAsync(new() { Name = "Soak", DurationSeconds = 600, Enabled = false },
            (_, value) => { if (value.InteractionRequest is not null) prompts++; }, new PublishBandScalarStep { Name = "Measure" });
        Assert.Equal(0, prompts);
        Assert.Equal("Measure", Assert.Single(run.Steps).StepType);
    }

    [Fact]
    public void Host_that_only_acknowledges_a_wait_cannot_pass_it()
    {
        var step = new TimedWaitStep { Name = "Soak", DurationSeconds = 600 };
        StepRuntimeBinder.Attach(step, new AcknowledgingRuntime());
        var failure = Assert.Throws<InvalidOperationException>(step.Run);
        Assert.Contains("supports timed waits", failure.Message, StringComparison.Ordinal);
        Assert.Equal(Verdict.NotSet, step.Verdict);
    }

    [Fact]
    public async Task Wait_request_cannot_carry_a_Safety_instruction()
    {
        var prompts = 0;
        var run = await RunPlanAsync(Plan(new SafetyWaitStep { Name = "Unsafe" }), (_, value) => { if (value.InteractionRequest is not null) prompts++; });
        Assert.Equal((0, RunResult.Error), (prompts, run.Result));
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
        Assert.Equal(RunResult.Cancelled, run.Result);
        var step = Assert.Single(run.Steps);
        Assert.Equal(("Pass", true), (step.OutcomeLabel, step.Passed));
        AssertRecorded(step, 0.3, TimedWaitResult.Completed, minimum: 0.3);
        Assert.Empty(run.Samples);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(15));
    }

    [Theory]
    [InlineData(WaitSkipPolicy.Never)]
    [InlineData(WaitSkipPolicy.BeforeStart)]
    [InlineData(WaitSkipPolicy.WhileWaiting)]
    public async Task Stop_right_after_a_wait_ends_keeps_the_finished_wait(WaitSkipPolicy policy)
    {
        // Stop lands between the accepted answer and the step's own record of it.
        var skipped = policy != WaitSkipPolicy.Never;
        var run = await RunAsync(new() { Name = "Soak", DurationSeconds = skipped ? 600 : 0.3, Skip = policy, Pause = WaitPausePolicy.FreezeCountdown }, (context, value) =>
        {
            if (value.ClosedInteractionId is not null) context.Abort();
            if (!skipped || value.InteractionRequest is not { } request || value.IsInteractionUpdate) return;
            context.Pause();
            context.Resume(OperatorInteractionResponse.Skip(request.Id));
            context.Abort();
        }, new PublishBandScalarStep { Name = "Measure" });
        Assert.Equal(RunResult.Cancelled, run.Result);
        var step = Assert.Single(run.Steps);
        Assert.Equal((skipped ? "Skipped" : "Pass", !skipped), (step.OutcomeLabel, step.Passed));
        AssertRecorded(step, skipped ? 600 : 0.3, skipped ? TimedWaitResult.Skipped : TimedWaitResult.Completed);
        Assert.Empty(run.Samples);
    }

    [Fact]
    public async Task Stop_before_a_started_wait_counts_records_a_stopped_wait()
    {
        // Accepting the offer and stopping at once, and stopping a program already paused at the wait.
        foreach (var offered in new[] { true, false })
        {
            using var control = new OpenTapRunControlState();
            var before = new QuietStep { Name = "Before", Act = offered ? null : control.Pause };
            var run = await RunPlanAsync(Plan(before, new TimedWaitStep { Name = "Soak", DurationSeconds = 600, Skip = offered ? WaitSkipPolicy.BeforeStart : WaitSkipPolicy.Never }), (context, value) =>
            {
                if (offered)
                {
                    if (value.InteractionRequest is not { } request) return;
                    context.Resume(OperatorInteractionResponse.Continue(request.Id));
                    context.Abort();
                }
                else if (value.StepName == "Soak" && value.StatusText == "Running")
                {
                    _ = Task.Delay(200).ContinueWith(_ => context.Abort(), TaskScheduler.Default);
                }
            }, control: control);
            Assert.Equal(RunResult.Cancelled, run.Result);
            Assert.Equal(["Before", "Soak"], run.Steps.Select(row => row.StepType));
            var step = run.Steps[1];
            Assert.Equal("Cancelled", step.OutcomeLabel);
            AssertRecorded(step, 600, TimedWaitResult.Stopped);
            Assert.Equal(0, step.TimedWait!.WaitedSeconds);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.0009)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(1801)]
    public void Preflight_rejects_an_unusable_duration(double seconds)
        => Assert.Throws<InvalidDataException>(() => PlanExecutionBudget.Validate(Plan(new TimedWaitStep { DurationSeconds = seconds }), physical: true));

    [Fact]
    public void Preflight_accepts_physical_waits_and_counts_repeated_time()
    {
        PlanExecutionBudget.Validate(Plan(new TimedWaitStep { DurationSeconds = 0.001 }), physical: true);
        PlanExecutionBudget.Validate(Plan(new TimedWaitStep { DurationSeconds = 1800 }), physical: true);
        PlanExecutionBudget.Validate(Plan(new TimedWaitStep { DurationSeconds = 16.1 }, new TimedWaitStep { DurationSeconds = 1783.9 }), physical: true);
        _ = Assert.Throws<InvalidDataException>(() => PlanExecutionBudget.Validate(
            Plan(new TimedWaitStep { DurationSeconds = 16.1001 }, new TimedWaitStep { DurationSeconds = 1783.9 }), physical: true));
        var repeat = new RepeatLoopStep { Count = 4 };
        repeat.ChildTestSteps.Add(new TimedWaitStep { DurationSeconds = 600 });
        Assert.Contains("scheduled dwell",
            Assert.Throws<InvalidDataException>(() => PlanExecutionBudget.Validate(Plan(repeat), physical: true)).Message, StringComparison.Ordinal);
    }

    private static ITestStep EngineRepeat(string action, uint count, uint? most, params ITestStep[] children)
    {
        OpenTapPluginSearch.SearchSerialized();
        var repeat = (ITestStep)TypeData.GetTypeData("OpenTap.Plugins.BasicSteps.RepeatStep").CreateInstance();
        repeat.Name = "Engine repeat";
        void Set(string name, object value)
        {
            repeat.GetType().GetProperty(name)!.SetValue(repeat, value);
        }

        Set("Action", Enum.Parse(repeat.GetType().GetProperty("Action")!.PropertyType, action));
        Set("Count", count);
        Set("MaxCount", new Enabled<uint> { IsEnabled = most is not null, Value = most ?? 1 });
        foreach (var child in children) repeat.ChildTestSteps.Add(child);
        if (action != "Fixed_Count") Set("TargetStep", children[0]);
        return repeat;
    }

    [Theory]
    [InlineData("Fixed_Count", 2, null)]
    [InlineData("While", 9, 2)]
    [InlineData("Until", 9, 2)]
    public async Task Preflight_counts_a_wait_as_often_as_the_engine_repeats_it(string action, int count, int? most)
    {
        ITestStep Repeat(ITestStep child)
        {
            return EngineRepeat(action, (uint)count, (uint?)most, child);
        }

        PlanExecutionBudget.Validate(Plan(Repeat(new TimedWaitStep { DurationSeconds = 900 })));
        Assert.Contains("scheduled dwell", Assert.Throws<InvalidDataException>(() => PlanExecutionBudget.Validate(
            Plan(Repeat(new TimedWaitStep { DurationSeconds = 1000 })))).Message, StringComparison.Ordinal);

        // The engine itself says how often it repeats a step that never reaches the target verdict or never leaves it.
        var times = 0;
        var repeat = Repeat(new QuietStep { Name = "Child", Act = () => times++ });
        var verdict = repeat.GetType().GetProperty("TargetVerdict")!;
        verdict.SetValue(repeat, action == "While" ? Verdict.NotSet : Verdict.Error);
        _ = await RunPlanAsync(Plan(repeat), (_, _) => { });
        Assert.Equal(2, times);
    }

    [Theory]
    [InlineData("Within_Run", 2)]
    [InlineData("Within_Run", 0)]
    [InlineData("Across_Runs", 1)]
    public async Task Preflight_counts_the_rows_that_a_sweep_runs(string behaviour, int rows)
    {
        // One swept setting with three rows, one or all of them switched off.
        ITestStep Sweep(ITestStep child)
        {
            OpenTapPluginSearch.SearchSerialized();
            var sweep = (ITestStep)TypeData.GetTypeData("OpenTap.Plugins.BasicSteps.SweepLoop").CreateInstance();
            sweep.ChildTestSteps.Add(child);
            object? Property(string name, object? value = null)
            {
                var property = sweep.GetType().GetProperty(name)!;
                if (value is not null) property.SetValue(sweep, value);
                return property.GetValue(sweep);
            }

            var parameters = (System.Collections.IList)Property("SweepParameters")!;
            _ = parameters.Add(Activator.CreateInstance(parameters.GetType().GetGenericArguments()[0],
                [new[] { TypeData.GetTypeData(child).GetMember("Name") }, new object[] { "One", "Two", "Three" }]));
            _ = Property("SweepParameters", parameters);
            _ = Property("EnabledRows", new[] { rows > 0, false, rows > 0 });
            _ = Property("CrossPlan", Enum.Parse(sweep.GetType().GetProperty("CrossPlan")!.PropertyType, behaviour));
            return sweep;
        }

        PlanExecutionBudget.Validate(Plan(Sweep(new TimedWaitStep { DurationSeconds = 900 })));
        if (rows > 0) PlanExecutionBudget.Validate(Plan(Sweep(new TimedWaitStep { DurationSeconds = 1800d / rows })));
        else PlanExecutionBudget.Validate(Plan(Sweep(new TimedWaitStep { DurationSeconds = 1800 }), new TimedWaitStep { DurationSeconds = 1800 }));
        Assert.Equal(rows == 2, Record.Exception(() => PlanExecutionBudget.Validate(Plan(Sweep(new TimedWaitStep { DurationSeconds = 1000 })))) is InvalidDataException);
        var times = 0;
        _ = await RunPlanAsync(Plan(Sweep(new QuietStep { Name = "Child", Act = () => times++ })), (_, _) => { });
        Assert.Equal(rows, times);
    }

    [Fact]
    public void Preflight_refuses_a_wait_in_a_repeat_without_a_limit_and_leaves_other_repeats_alone()
    {
        var error = Assert.Throws<InvalidDataException>(() => PlanExecutionBudget.Validate(
            Plan(EngineRepeat("Until", 2, null, new TimedWaitStep { DurationSeconds = 1 }))));
        Assert.Contains("'Engine repeat' repeats a timed wait without a limit", error.Message, StringComparison.Ordinal);
        PlanExecutionBudget.Validate(Plan(EngineRepeat("Until", 2, null, new TimedWaitStep { DurationSeconds = 1, Enabled = false })));
        PlanExecutionBudget.Validate(Plan(EngineRepeat("Until", 2, null, new QuietStep())));

        // Without a wait, a plan that ran before this step existed is still accepted. With one, everything in the loop counts.
        var long40 = EngineRepeat("Fixed_Count", 40, null, new AcquireVoltageStep { SampleCount = 100, IntervalMs = 500 });
        PlanExecutionBudget.Validate(Plan(long40));
        PlanExecutionBudget.Validate(Plan(EngineRepeat("Until", 9, 2000, new AcquireVoltageStep { SampleCount = 60, IntervalMs = 0 })));
        long40.ChildTestSteps.Add(new TimedWaitStep { DurationSeconds = 1 });
        _ = Assert.Throws<InvalidDataException>(() => PlanExecutionBudget.Validate(Plan(long40)));

        var sweep = (ITestStep)TypeData.GetTypeData("OpenTap.Plugins.BasicSteps.SweepLoopRange").CreateInstance();
        sweep.ChildTestSteps.Add(new TimedWaitStep { DurationSeconds = 600 });
        var points = sweep.GetType().GetProperty("SweepPoints")!;
        points.SetValue(sweep, Convert.ChangeType(3, points.PropertyType, null));
        PlanExecutionBudget.Validate(Plan(sweep));
        points.SetValue(sweep, Convert.ChangeType(4, points.PropertyType, null));
        _ = Assert.Throws<InvalidDataException>(() => PlanExecutionBudget.Validate(Plan(sweep)));
        points.SetValue(sweep, 2_147_483_648u); // More than an int holds.
        _ = Assert.Throws<InvalidDataException>(() => PlanExecutionBudget.Validate(Plan(sweep)));
    }

    [Theory]
    [InlineData("SequenceStep")]
    [InlineData("LockStep")]
    public async Task Emptied_engine_group_beside_a_skipped_measurement_and_wait_does_not_hold_up_the_result(string name)
    {
        OpenTapPluginSearch.SearchSerialized();
        var emptied = EngineStep(name);
        emptied.ChildTestSteps.Add(new TimedWaitStep { Name = "Rest", Enabled = false });
        var run = await RunPlanAsync(Plan(emptied, new NotApplicableStep { Name = "Option" }, Skippable("Oven")), SkipAll);
        Assert.Equal(RunResult.Skipped, run.Result);
    }

    [Fact]
    public async Task Referenced_plan_counts_its_waits_and_is_skipped_with_them()
    {
        using var temp = new TempDataDirectory();
        OpenTapPluginSearch.SearchSerialized();
        var path = Path.Combine(temp.Path, "referenced.TapPlan");
        Plan(Skippable("Oven", seconds: 1_000)).Save(path);
        var first = Reference();
        PlanExecutionBudget.Validate(Plan(first));
        _ = Assert.Throws<InvalidDataException>(() => PlanExecutionBudget.Validate(Plan(first, Reference())));
        var run = await RunPlanAsync(Plan(first), SkipAll);
        Assert.Equal((RunResult.Skipped, "Skipped"), (run.Result, run.Steps.Single(step => step.StepType == "Oven").OutcomeLabel));

        ITestStep Reference()
        {
            var step = EngineStep("TestPlanReference");
            step.Name = "Shared soak";
            ((MacroString)step.GetType().GetProperty("Filepath")!.GetValue(step)!).Text = path;
            _ = step.GetType().GetMethod("LoadTestPlan")!.Invoke(step, null);
            _ = Assert.Single(step.ChildTestSteps);
            return step;
        }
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
        AssertRecorded(run.Steps[0], 1, TimedWaitResult.Completed, minimum: 1);
        AssertRecorded(run.Steps[1], 600, TimedWaitResult.Skipped);
        Assert.Equal(["Pass", "Skipped"], worker.StepTree.Select(node => node.StatusText));
        AssertNoMeasurements(run);
    }

    [Theory]
    [InlineData(WaitSkipPolicy.WhileWaiting)]
    [InlineData(WaitSkipPolicy.BeforeStart)]
    [InlineData(null)]
    public async Task Client_learns_from_the_frames_alone_that_an_answer_ended_the_last_request(WaitSkipPolicy? skip)
    {
        // The Worker accepts the answer, but its reply never reaches this client.
        using var client = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true });
        using var control = new OpenTapRunControlState();
        var closed = new TaskCompletionSource<(bool Awaiting, string? Pending)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = 0;
        ITestStep first = skip is { } policy
            ? new TimedWaitStep { Name = "Soak", DurationSeconds = 600, Skip = policy, Pause = WaitPausePolicy.FreezeCountdown }
            : new ParallelInteractionTests.AskStep { Name = "Door", Request = OperatorInteractionRequest.ConfirmOnly("Close the door") };
        var running = RunPlanAsync(Plan(first, new QuietStep { Name = "Next", Act = () => next++ }), (context, value) =>
        {
            client.ApplyFromProgress(value);
            if (value.ClosedInteractionId is not null) _ = closed.TrySetResult((client.IsAwaitingOperator, client.PendingInteraction?.Id));
            if (value.InteractionRequest is not { } request || value.IsInteractionUpdate) return;
            Assert.Equal(request.Id, client.PendingInteraction?.Id);
            context.Pause();
            context.Resume(skip is null ? OperatorInteractionResponse.Continue(request.Id) : OperatorInteractionResponse.Skip(request.Id));
        }, control: control);
        Assert.Equal((false, null), await closed.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        if (skip is not null)
        {
            // The skip keeps the pause, and Resume now belongs to the program.
            Assert.NotSame(running, await Task.WhenAny(running, Task.Delay(300)));
            Assert.Equal((0, true), (next, control.IsPaused));
            control.Resume(transportOnly: true);
        }

        var run = await running;
        Assert.Equal((1, skip is null ? "Pass" : "Skipped"), (next, run.Steps[0].OutcomeLabel));
    }

    [Fact]
    public async Task Losing_the_worker_during_a_wait_closes_the_card_and_never_passes()
    {
        using var temp = new TempDataDirectory();
        using var worker = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, DataDirectory = temp.Path, CrashEnabled = false });
        OpenTapPluginSearch.SearchSerialized();
        var path = Path.Combine(temp.Path, "wait.TapPlan");
        Plan(new TimedWaitStep { Name = "Soak", DurationSeconds = 600, Pause = WaitPausePolicy.FreezeCountdown }).Save(path);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await worker.LoadPlanAsync(path, timeout.Token);
        var process = (OpenTapWorkerProcess)typeof(OpenTapWorkerClient)
            .GetField("_process", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(worker)!;
        var run = await worker.RunAsync(new Observer(value =>
        {
            if (value.IsInteractionUpdate) process.KillTree();
        }), timeout.Token);
        Assert.NotNull(run.WorkerLoss);
        Assert.Equal(RunResult.Cancelled, run.Result); // The usual result for a simulated run.
        Assert.Null(worker.PendingInteraction);
        Assert.False(worker.IsAwaitingOperator);
    }

    [Fact]
    public void A_late_control_reply_cannot_reopen_a_closed_wait()
    {
        using var worker = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true });
        var wait = OperatorInteractionRequest.ForWait("Soak", "Soak", 5, canSkip: false, running: true);
        worker.ApplyFromProgress(new() { Message = "Soak", AwaitingOperator = true, InteractionRequest = wait });
        var update = wait with { Readout = new("Time remaining", "s", 1), ReadoutSequence = 4 };
        worker.ApplyFromProgress(new() { Message = "", AwaitingOperator = true, IsInteractionUpdate = true, InteractionRequest = update });
        Assert.Equal(4, worker.PendingInteraction?.ReadoutSequence);
        worker.ApplyFromProgress(new() { Message = "", ClosedInteractionId = "earlier" });
        Assert.Equal(wait.Id, worker.PendingInteraction?.Id);
        var asked = worker.InteractionVersion;
        worker.ApplyFromProgress(new() { Message = "", ClosedInteractionId = wait.Id });
        worker.ApplySnapshot(new WorkerSnapshot { IsExecuting = true, IsAwaitingOperator = true, PendingInteraction = update }, asked);
        Assert.Null(worker.PendingInteraction);
        worker.ApplyFromProgress(new() { Message = "", AwaitingOperator = true, IsInteractionUpdate = true, InteractionRequest = update with { ReadoutSequence = 5 } });
        Assert.Null(worker.PendingInteraction);
    }

    [Fact]
    public void A_late_control_reply_cannot_bring_back_a_wait_that_ended_behind_another_prompt()
    {
        using var worker = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true });
        var wait = OperatorInteractionRequest.ForWait("Soak", "Soak", 5, canSkip: false, running: true);
        var door = OperatorInteractionRequest.ConfirmOnly("Close the door");
        void Show(OperatorInteractionRequest request)
        {
            worker.ApplyFromProgress(new() { Message = request.Message, AwaitingOperator = true, OperatorPromptMessage = request.Message, InteractionRequest = request });
        }

        WorkerSnapshot Reply()
        {
            return new() { IsExecuting = true, IsAwaitingOperator = true, OperatorPromptMessage = wait.Message, PendingInteraction = wait };
        }

        // The answer to the door prompt and the end of the covered wait cross each other.
        Show(door);
        var asked = worker.InteractionVersion;
        worker.ApplyFromProgress(new() { Message = "", ClosedInteractionId = wait.Id });
        Assert.Equal(door.Id, worker.PendingInteraction?.Id);
        worker.ApplySnapshot(Reply(), asked);
        Assert.Null(worker.PendingInteraction);
        Assert.False(worker.IsAwaitingOperator);
        Assert.Null(worker.OperatorPromptMessage);

        // The same reply shows a covered wait that is still running.
        var running = wait with { Id = "still-running" };
        Show(door);
        worker.ApplySnapshot(new() { IsExecuting = true, IsAwaitingOperator = true, PendingInteraction = running }, worker.InteractionVersion);
        Assert.Equal(running.Id, worker.PendingInteraction?.Id);
    }

    // The step's own times come from the listener, which can lag behind the plan. This clock covers the whole test.
    private readonly Stopwatch _test = Stopwatch.StartNew();

    private void AssertRecorded(StepResultRecord step, double planned, string outcome, double minimum = 0)
    {
        var wait = Assert.IsType<TimedWaitResult>(step.TimedWait);
        Assert.Equal((planned, outcome), (wait.PlannedSeconds, wait.Outcome));
        Assert.InRange(wait.WaitedSeconds, minimum, _test.Elapsed.TotalSeconds);
        Assert.Equal(wait.Describe(), step.OutcomeDetail);
    }

    private static void AssertNoMeasurements(OpenTapRunSummary run)
    {
        Assert.Empty(run.Samples);
        Assert.Empty(run.Events);
    }

    private static TimedWaitStep Skippable(string name, double seconds = 600)
        => new() { Name = name, DurationSeconds = seconds, Skip = WaitSkipPolicy.WhileWaiting };

    private static void SkipAll(OpenTapRunContext context, OpenTapProgress value)
    {
        if (value.InteractionRequest is { } request && !value.IsInteractionUpdate) context.Resume(OperatorInteractionResponse.Skip(request.Id));
    }

    private static TestPlan Plan(params ITestStep[] steps)
    {
        var plan = new TestPlan();
        foreach (var step in steps) plan.ChildTestSteps.Add(step);
        return plan;
    }

    private static Task<OpenTapRunSummary> RunAsync(TimedWaitStep step, Action<OpenTapRunContext, OpenTapProgress> observe, params ITestStep[] rest)
        => RunPlanAsync(Plan([step, .. rest]), observe);

    private static async Task<OpenTapRunSummary> RunPlanAsync(TestPlan plan, Action<OpenTapRunContext, OpenTapProgress> observe,
        ExecutionResourceLimits? limits = null, OpenTapRunControlState? control = null, Action<string, string?, string, string?>? update = null,
        CancellationToken stop = default, Action<string>? exported = null)
    {
        using var temp = new TempDataDirectory();
        OpenTapPluginSearch.SearchSerialized();
        using var context = new OpenTapRunContext(new AppSettings { UseMockVisa = true, DataDirectory = temp.Path, ExportOpenTapResults = exported is not null }, Serilog.Log.Logger,
            cancelExecuteWithToken: true, clock: null, referenceAcceptancePrepared: false, referenceAcquisition: false, control, limits);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var run = await context.ExecuteAsync(plan, "wait", null, null, new Observer(value => observe(context, value)), timeout.Token,
            "wait-run", (id, name, status, _, detail) => update?.Invoke(id, name, status, detail), (_, name) => name, null, null, null);
        exported?.Invoke(Path.Combine(temp.Path, "runs", "wait-run", "opentap-results"));
        return run;
    }

    [AllowAnyChild]
    public sealed class WorkingParent : TestStep
    {
        public override void Run()
        {
            _ = RunChildSteps();
            Results.PublishTable("Evaluated", ["Name", "Verdict", "Value"], new[] { "Leakage" }, new[] { "Pass" }, new[] { 1.5 });
            UpgradeVerdict(Verdict.Pass);
        }
    }

    /// Its own verdict can differ from what its row says.
    public sealed class LenientStep : TestStep
    {
        internal string Row { get; init; } = "Fail";
        internal Verdict Judged { get; init; }

        public override void Run()
        {
            Results.PublishTable("Evaluated", ["Name", "Verdict", "Value"], new[] { "Drift" }, new[] { Row }, new[] { 1.5 });
            UpgradeVerdict(Judged);
        }
    }

    /// Named like an engine loop, but it measures something itself.
    [AllowAnyChild]
    public sealed class RepeatStep : TestStep
    {
        public override void Run()
        {
            _ = RunChildSteps();
            Results.PublishTable("Scalar", ["Name", "Value"], new[] { "Leakage" }, new[] { 1.5 });
            UpgradeVerdict(Verdict.Pass);
        }
    }

    public sealed class NotApplicableStep : TestStep
    {
        public override void Run()
        {
            Results.PublishTable("Evaluated", ["Name", "Verdict", "SkipReason"], new[] { "12.4" }, new[] { "NA" }, new[] { "Option not fitted" });
            UpgradeVerdict(Verdict.Pass);
        }
    }

    private sealed class QuietMeter : HardwareDmm
    {
        internal int Queries { get; private set; }

        public override string QueryIdn()
        {
            Queries++;
            return "QUIET";
        }

        public override void ConfigureDcVolts() { }
        public override double ReadVoltage() => 0;
        public override void OutputOff() { }
        public override void Reset() { }
    }

    /// Runs its children on a thread of their own and ends that thread on request, like a Time Guard whose time is up.
    [AllowAnyChild]
    public sealed class EndedBranch : TestStep
    {
        internal Task When { get; init; } = Task.CompletedTask;
        internal Action Ended { get; init; } = () => { };

        public override void Run()
        {
            using var done = new ManualResetEventSlim();
            var branch = TapThread.Start(() =>
            {
                try
                {
                    _ = RunChildSteps();
                }
                catch (OperationCanceledException)
                {
                    // Ended below.
                }
                finally
                {
                    done.Set();
                }
            }, "Branch");
            _ = When.Wait(TimeSpan.FromSeconds(20));
            branch.Abort();
            Ended();
            done.Wait();
            Verdict = Verdict.Inconclusive; // Instead of what its children reported, as a Time Guard does.
        }
    }

    public sealed class QuietStep : TestStep
    {
        internal DateTime RanAt { get; private set; }
        internal Action? Act { get; init; }
        internal Verdict Judged { get; init; }

        public override void Run()
        {
            RanAt = DateTime.UtcNow;
            Act?.Invoke();
            UpgradeVerdict(Judged);
        }
    }

    /// Answers every prompt at once, like a host that knows nothing about waits.
    private sealed class AcknowledgingRuntime : IStepRuntime
    {
        public void WaitIfPaused() { }
        public OperatorInteractionResponse RequestInteraction(OperatorInteractionRequest request) => OperatorInteractionResponse.Continue(request.Id);
    }

    public sealed class SafetyWaitStep : RuntimeAwareTestStep
    {
        public override void Run()
        {
            var wait = OperatorInteractionRequest.ForWait("Remove the shorting bar", Name, 1, canSkip: true, running: true);
            _ = RequestInteraction(wait with { Severity = OperatorPromptSeverity.Safety });
        }
    }

    private sealed class Observer(Action<OpenTapProgress> report) : IProgress<OpenTapProgress>
    {
        public void Report(OpenTapProgress value) => report(value);
    }
}
