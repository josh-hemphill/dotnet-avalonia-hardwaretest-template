using HardwareTest.Core.Hardware;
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
public sealed class RestorationWorkerTests
{
    private const BreakCondition NoBreaks = 0;

    [Fact]
    public async Task Rejected_delivery_keeps_the_obligation_and_blocks_selected_runs()
    {
        using var temp = new TempDataDirectory();
        using var worker = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, DataDirectory = temp.Path });
        OpenTapPluginSearch.SearchSerialized();
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new PhysicalInterventionStep
        {
            Name = "Select",
            Message = "Install plug",
            RestorationActionId = "j9",
            RestorationInstructions = "Restore J9",
        });
        var path = Path.Combine(temp.Path, "selected.TapPlan");
        plan.Save(path);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await worker.LoadPlanAsync(path, timeout.Token);
        var selected = Assert.Single(worker.StepTree).Path;
        var dropped = await Record.ExceptionAsync(() => worker.RunSelectionAsync(selected, new Observer(value =>
        {
            if (value.InteractionRequest is not null)
                throw new InvalidOperationException("Lost operator delivery");
        }), timeout.Token));
        Assert.Contains("Lost operator delivery", Assert.IsType<OpenTapWorkerRunException>(dropped).Message, StringComparison.Ordinal);
        var notice = Assert.Single(RestorationRecovery.Inspect(temp.Path));
        var blocked = await Record.ExceptionAsync(() => worker.RunSelectionAsync(selected, cancellationToken: timeout.Token));
        Assert.Contains("restoration pending", blocked?.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(notice, Assert.Single(RestorationRecovery.Inspect(temp.Path)));
    }

    [Fact]
    public async Task Invalid_obligation_cannot_reach_operator_or_grant_the_change()
    {
        using var temp = new TempDataDirectory();
        using var worker = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, DataDirectory = temp.Path });
        OpenTapPluginSearch.SearchSerialized();
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new PhysicalInterventionStep
        {
            Name = "Invalid",
            RestorationActionId = "j9",
            Message = "Install plug",
            RestorationInstructions = "",
        });
        BreakConditionProperty.SetBreakCondition(plan.ChildTestSteps[0], NoBreaks);
        plan.ChildTestSteps.Add(new OperatorPromptStep { Name = "Unreachable", Message = "Downstream marker" });
        var path = Path.Combine(temp.Path, "invalid.TapPlan");
        plan.Save(path);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await worker.LoadPlanAsync(path, timeout.Token);
        var invited = false;
        var failed = await worker.RunAsync(new Observer(value =>
        {
            if (value.InteractionRequest is null) return;
            invited = true;
            worker.Abort();
        }), timeout.Token);
        Assert.False(invited);
        Assert.NotEqual(RunResult.Passed, failed.Result);
        Assert.Empty(RestorationRecovery.Inspect(temp.Path));
    }

    private sealed class InvalidLiveHandoff : RuntimeAwareTestStep
    {
        public bool MissingReader { get; set; }
        public bool Attempted { get; private set; }

        public override void Run()
        {
            var prompt = OperatorInteractionRequest.ConfirmOnly("Connect the loopback") with
            {
                Severity = OperatorPromptSeverity.Safety,
                Restoration = new("j9", "Remove loopback"),
            };
            Attempted = true;
            _ = RequestInteraction(prompt, MissingReader ? null! : _ => 1.0);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_custom_live_intervention_stops_before_forward_work(bool missingReader)
    {
        using var temp = new TempDataDirectory();
        OpenTapPluginSearch.SearchSerialized();
        var step = new InvalidLiveHandoff { Name = "Live", MissingReader = missingReader };
        BreakConditionProperty.SetBreakCondition(step, NoBreaks);
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(step);
        var marker = new ForwardMarker { Name = "Unreachable" };
        plan.ChildTestSteps.Add(marker);
        var settings = new AppSettings { UseMockVisa = true, DataDirectory = temp.Path };
        using var context = new OpenTapRunContext(settings, Serilog.Log.Logger);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var invited = false;
        var observer = new Observer(value =>
        {
            if (value.InteractionRequest is null) return;
            invited = true;
            context.Abort();
        });
        var failed = await context.ExecuteAsync(plan, "custom", null, null, observer, timeout.Token,
            "live-check", (_, _, _, _, _) => { }, (_, name) => name, null, null, null);
        Assert.True(step.Attempted);
        Assert.False(marker.Executed);
        Assert.False(invited);
        Assert.False(timeout.IsCancellationRequested);
        Assert.NotEqual(RunResult.Passed, failed.Result);
        Assert.DoesNotContain(failed.Steps, row => row.StepPath.Contains("Unreachable", StringComparison.Ordinal));
        Assert.Empty(RestorationRecovery.Inspect(temp.Path));
        var next = new TestPlan();
        next.ChildTestSteps.Add(new PublishBandScalarStep { Name = "Next" });
        var recovered = await context.ExecuteAsync(next, "next", null, null, null, timeout.Token,
            "live-recovery", (_, _, _, _, _) => { }, (_, name) => name, null, null, null);
        Assert.Equal(RunResult.Passed, recovered.Result);
    }

    private sealed class ForwardMarker : TestStep
    {
        public bool Executed { get; private set; }
        public override void Run() => Executed = true;

        internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void PostPlanRun()
        {
            _ = Finished.TrySetResult();
            base.PostPlanRun();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Direct_host_stops_the_owned_engine_on_failed_receipt_and_can_run_again(bool lostObserver, bool cancelWithToken)
    {
        using var temp = new TempDataDirectory();
        OpenTapPluginSearch.SearchSerialized();
        var step = new PhysicalInterventionStep { Name = "Invalid", Message = "Install", RestorationActionId = "j9" };
        _ = Assert.Throws<InvalidOperationException>(step.PrePlanRun);
        BreakConditionProperty.SetBreakCondition(step, NoBreaks);
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(step);
        var marker = new ForwardMarker { Name = "Unreachable" };
        plan.ChildTestSteps.Add(marker);
        var settings = new AppSettings { UseMockVisa = true, DataDirectory = temp.Path };
        using var context = new OpenTapRunContext(settings, Serilog.Log.Logger, cancelExecuteWithToken: cancelWithToken);
        var notified = false;
        context.OperatorStateChanged += () =>
        {
            if (!context.Control.IsCancellationRequested) return;
            notified = true;
            if (lostObserver) throw new IOException("Lost state observer");
        };
        Task<OpenTapRunSummary> Run(TestPlan testPlan)
        {
            return context.ExecuteAsync(testPlan, "direct", null, null, null, CancellationToken.None,
                Guid.NewGuid().ToString("N"), (_, _, _, _, _) => { }, (_, name) => name, null, null, null);
        }

        var failed = await Run(plan);
        Assert.True(notified);
        Assert.False(marker.Executed);
        Assert.NotEqual(RunResult.Passed, failed.Result);
        Assert.DoesNotContain(failed.Steps, row => row.StepPath.Contains("Unreachable", StringComparison.Ordinal));
        var next = new TestPlan();
        next.ChildTestSteps.Add(new PublishBandScalarStep { Name = "Next" });
        Assert.Equal(RunResult.Passed, (await Run(next)).Result);
    }

    [Fact]
    public async Task Stop_during_a_blocked_cancellation_callback_cannot_release_forward_work()
    {
        using var temp = new TempDataDirectory();
        OpenTapPluginSearch.SearchSerialized();
        var step = new PhysicalInterventionStep
        {
            Name = "Handoff",
            Message = "Install plug",
            RestorationActionId = "j9",
            RestorationInstructions = "Restore J9",
        };
        BreakConditionProperty.SetBreakCondition(step, NoBreaks);
        var marker = new ForwardMarker { Name = "Unreachable" };
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(step);
        plan.ChildTestSteps.Add(marker);
        var settings = new AppSettings { UseMockVisa = true, DataDirectory = temp.Path };
        using var context = new OpenTapRunContext(settings, Serilog.Log.Logger, cancelExecuteWithToken: true);
        using var external = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new Observer(value =>
        {
            if (value.InteractionRequest is not null) _ = ready.TrySetResult();
        });
        var run = context.ExecuteAsync(plan, "overlap", null, null, observer, external.Token,
            "overlap", (_, _, _, _, _) => { }, (_, name) => name, null, null, null);
        await ready.Task.WaitAsync(deadline.Token);
        using var registration = context.Control.Token.Register(() =>
        {
            _ = blocked.TrySetResult();
            release.Wait(deadline.Token);
        });
        var cancelling = Task.Run(external.Cancel);
        try
        {
            await blocked.Task.WaitAsync(deadline.Token);
            context.Abort();
            // CompleteRun releases the linked source, which joins the cancellation callback.
            // Keep that callback suspended through the last possible forward dispatch.
            await marker.Finished.Task.WaitAsync(deadline.Token);
        }
        finally
        {
            release.Set();
            await cancelling;
        }

        var stopped = await run.WaitAsync(deadline.Token);
        Assert.NotEqual(RunResult.Passed, stopped.Result);
        Assert.False(marker.Executed);
        _ = Assert.Single(RestorationRecovery.Inspect(temp.Path));
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("damaged")]
    [InlineData("granted")]
    public async Task Only_a_confirmed_nested_handoff_allows_forward_work(string decision)
    {
        using var temp = new TempDataDirectory();
        using var worker = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, DataDirectory = temp.Path });
        OpenTapPluginSearch.SearchSerialized();
        var plan = new TestPlan();
        var group = new TestGroupStep { Name = "Setup" };
        var step = new PhysicalInterventionStep
        {
            Name = "Connect",
            Message = "Install plug",
            RestorationActionId = "j9",
            RestorationInstructions = "Restore J9",
        };
        BreakConditionProperty.SetBreakCondition(step, NoBreaks);
        BreakConditionProperty.SetBreakCondition(group, NoBreaks);
        group.ChildTestSteps.Add(step);
        group.ChildTestSteps.Add(new PublishBandScalarStep { Name = "Inside", MetricName = "inside" });
        plan.ChildTestSteps.Add(group);
        plan.ChildTestSteps.Add(new PublishBandScalarStep { Name = "Outside", MetricName = "outside" });
        var path = Path.Combine(temp.Path, "nested.TapPlan");
        plan.Save(path);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await worker.LoadPlanAsync(path, timeout.Token);
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = worker.RunAsync(new Observer(value =>
        {
            if (value.InteractionRequest is { } request) _ = ready.TrySetResult(request.Id);
        }), timeout.Token);
        var id = await ready.Task.WaitAsync(timeout.Token);
        if (decision == "damaged")
        {
            var receipt = Assert.Single(Directory.GetFiles(Path.Combine(temp.Path, "physical-restoration"), "*.json"));
            File.WriteAllText(receipt, "{}");
        }

        var response = decision == "decline" ? OperatorInteractionResponse.Cancel(id) : OperatorInteractionResponse.Continue(id);
        Assert.True(await worker.SubmitOperatorResponseAsync(response));
        var result = await run.WaitAsync(timeout.Token);
        Assert.Equal(decision == "granted", result.Result == RunResult.Passed);
        Assert.Equal(decision == "granted", result.Steps.Any(row => row.StepPath.Contains("Inside", StringComparison.Ordinal)));
        Assert.Equal(decision == "granted", result.Steps.Any(row => row.StepPath.Contains("Outside", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("kill")]
    [InlineData("cancel")]
    [InlineData("complete")]
    public async Task Durable_receipt_precedes_prompt_and_blocks_new_worker_after_interruption(string outcome)
    {
        using var temp = new TempDataDirectory();
        var settings = new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path };
        OpenTapPluginSearch.SearchSerialized();
        var plan = new TestPlan();
        var step = new PhysicalInterventionStep
        {
            Name = "Fixture",
            Message = "Install loopback",
            RestorationActionId = "j9",
            RestorationInstructions = "Remove loopback",
        };
        plan.ChildTestSteps.Add(step);
        var path = Path.Combine(temp.Path, "restore.TapPlan");
        plan.Save(path);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var token = timeout.Token;
        RestorationNotice notice;
        using (var worker = new OpenTapWorkerClient(settings))
        {
            await worker.LoadPlanAsync(path, token);
            var received = new TaskCompletionSource<RestorationNotice>(TaskCreationOptions.RunContinuationsAsynchronously);
            var run = worker.RunAsync(new Observer(value =>
            {
                if (value.InteractionRequest is not { } prompt) return;
                var recorded = Assert.Single(RestorationRecovery.Inspect(temp.Path));
                Assert.Equal(prompt.Id, recorded.PromptId);
                _ = received.TrySetResult(recorded);
            }), token, "fixture-run");
            notice = await received.Task.WaitAsync(token);
            Assert.Equal(step.Id, notice.StepId);
            Assert.Equal("fixture-run", notice.RunId);
            Assert.Equal("Remove loopback", notice.Instructions);
            Assert.Equal("j9", worker.PendingInteraction?.Restoration?.ActionId);
            worker.Resume();
            worker.ResumeTransport();
            if (outcome == "kill")
            {
                const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var process = (OpenTapWorkerProcess)typeof(OpenTapWorkerClient).GetField("_process", flags)!.GetValue(worker)!;
                process.KillTree();
            }
            else if (outcome == "cancel")
            {
                worker.Abort();
            }
            else
            {
                Assert.True(await worker.SubmitOperatorResponseAsync(OperatorInteractionResponse.Continue(notice.PromptId)));
            }

            OpenTapRunSummary? completion = null;
            var error = await Record.ExceptionAsync(async () => { completion = await run.WaitAsync(token); });
            Assert.False(token.IsCancellationRequested);
            if (outcome == "kill")
            {
                Assert.True(error is not null || completion?.Result is RunResult.Cancelled or RunResult.Error);
            }
            else
            {
                Assert.Null(error);
                Assert.Equal(outcome == "complete" ? RunResult.Passed : RunResult.Cancelled, completion?.Result);
            }
        }
        Assert.Equal(notice, Assert.Single(RestorationRecovery.Inspect(temp.Path)));
        using var restarted = new OpenTapWorkerClient(settings);
        await restarted.LoadPlanAsync(path, token);
        var blocked = await Record.ExceptionAsync(() => restarted.RunAsync(cancellationToken: token));
        Assert.Contains("restoration pending", blocked?.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(restarted.IsAwaitingOperator);
        Assert.Equal(notice, Assert.Single(RestorationRecovery.Inspect(temp.Path)));
    }

    private sealed class Observer(Action<OpenTapProgress> report) : IProgress<OpenTapProgress>
    {
        public void Report(OpenTapProgress value) => report(value);
    }
}
