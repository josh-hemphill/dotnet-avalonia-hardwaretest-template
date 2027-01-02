using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.Tests.Fixtures;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class WorkerProgressOrderingTests
{
    private static long _nextAttempt;
    [Fact]
    public void Late_listener_telemetry_keeps_the_pending_prompt_until_authoritative_completion()
    {
        using var temp = new TempDataDirectory();
        using var client = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path });
        var request = OperatorInteractionRequest.ConfirmOnly("Keep this prompt");
        client.ApplyFromProgress(new()
        {
            Message = request.Message,
            AwaitingOperator = true,
            OperatorPromptMessage = request.Message,
            InteractionRequest = request
        });
        client.ApplyFromProgress(new() { Message = "Operator prompt noted", OperatorPromptMessage = request.Message });
        client.ApplyFromProgress(new() { Message = "Step started", StatusText = "Running" });
        Assert.True(client.IsAwaitingOperator);
        Assert.Same(request, client.PendingInteraction);
        Assert.Equal(request.Message, client.OperatorPromptMessage);
        client.ApplyFromProgress(new() { Message = "Completed", IsCompleted = true });
        Assert.False(client.IsAwaitingOperator);
        Assert.Null(client.PendingInteraction);
        Assert.Null(client.OperatorPromptMessage);
    }

    [Fact]
    public void Older_resume_snapshot_cannot_clear_the_next_operator_prompt()
    {
        using var client = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false });
        var first = OperatorInteractionRequest.ConfirmOnly("First fixture");
        client.ApplyFromProgress(new() { Message = first.Message, AwaitingOperator = true, InteractionRequest = first });
        var resumeVersion = client.InteractionVersion;
        var next = OperatorInteractionRequest.ConfirmOnly("Next fixture");
        client.ApplyFromProgress(new() { Message = next.Message, AwaitingOperator = true, InteractionRequest = next });

        client.ApplySnapshot(new WorkerSnapshot { IsExecuting = true }, resumeVersion);

        Assert.Same(next, client.PendingInteraction);
        Assert.True(client.IsAwaitingOperator);
        client.ApplySnapshot(new WorkerSnapshot { IsExecuting = true }, client.InteractionVersion);
        Assert.Null(client.PendingInteraction);
        Assert.False(client.IsAwaitingOperator);
    }

    [Fact]
    public void Delayed_prompt_and_refresh_cannot_replace_a_newer_guarded_control_snapshot()
    {
        using var client = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false });
        var prompt = OperatorInteractionRequest.ConfirmOnly("Adjust") with
        {
            Readout = new("Meter", "V") { LimitLow = 1, RequireInRange = true },
        };
        var latest = prompt with { Readout = prompt.Readout! with { Value = 0 }, ReadoutSequence = 2 };
        client.ApplySnapshot(new WorkerSnapshot { IsExecuting = true, IsAwaitingOperator = true, PendingInteraction = latest });
        var version = client.InteractionVersion;
        client.ApplyFromProgress(new() { Message = prompt.Message, AwaitingOperator = true, InteractionRequest = prompt });
        client.ApplyFromProgress(new()
        {
            Message = "",
            IsInteractionUpdate = true,
            AwaitingOperator = true,
            InteractionRequest = prompt with { Readout = prompt.Readout! with { Value = 1 }, ReadoutSequence = 1 },
        });
        Assert.Equal(version, client.InteractionVersion);
        Assert.Same(latest, client.PendingInteraction);
        Assert.False(client.PendingInteraction!.CanContinueWithReadout());
    }

    [Fact]
    public void Live_readouts_do_not_invalidate_resume_or_reopen_a_completed_prompt()
    {
        using var client = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true, CrashEnabled = false });
        var prompt = OperatorInteractionRequest.ConfirmOnly("Align fixture") with { Readout = new("Alignment", "V") };
        client.ApplyFromProgress(new() { Message = prompt.Message, AwaitingOperator = true, InteractionRequest = prompt });
        var resumeVersion = client.InteractionVersion;
        var readout = new OpenTapProgress
        {
            Message = string.Empty,
            AwaitingOperator = true,
            IsInteractionUpdate = true,
            InteractionRequest = prompt with { ReadoutSequence = 1, Readout = prompt.Readout with { Value = 2.0 } },
        };
        client.ApplyFromProgress(readout);
        Assert.Equal(2.0, client.PendingInteraction?.Readout?.Value);
        Assert.Equal(resumeVersion, client.InteractionVersion);
        client.ApplySnapshot(new WorkerSnapshot { IsExecuting = true, IsAwaitingOperator = true, PendingInteraction = prompt }, resumeVersion);
        Assert.Equal(1, client.PendingInteraction?.ReadoutSequence);
        Assert.Equal(2.0, client.PendingInteraction?.Readout?.Value);

        client.ApplySnapshot(new WorkerSnapshot { IsExecuting = true }, resumeVersion);
        client.ApplyFromProgress(readout);

        Assert.Null(client.PendingInteraction);
        Assert.False(client.IsAwaitingOperator);
    }

    [Fact]
    public async Task Blocked_callback_delays_terminal_response_without_blocking_worker_controls()
    {
        using var temp = new TempDataDirectory();
        using var process = StartWorker(temp.Path);
        await LoadFlatLeavesAsync(process);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var items = new List<OpenTapProgress>();
        var active = 0;
        var concurrent = 0;
        var count = 0;
        var run = RunAsync(process, envelope =>
        {
            if (Interlocked.Increment(ref active) != 1)
            {
                _ = Interlocked.Exchange(ref concurrent, 1);
            }
            try
            {
                if (Interlocked.Increment(ref count) == 1)
                {
                    entered.SetResult();
                    release.Wait();
                }
                var progress = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.OpenTapProgress);
                Assert.NotNull(progress);
                lock (items)
                {
                    items.Add(progress);
                }
            }
            finally
            {
                _ = Interlocked.Decrement(ref active);
                _ = callbackExited.TrySetResult();
            }
        }, attempt: "1");

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(60));
            var ping = await process.Request(WorkerProtocol.Ping, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(ping.Ok, ping.Error);
            // Executable getters are fenced for the whole admitted attempt.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            Assert.False((await process.Request(WorkerProtocol.TryGetStepConditionSummary,
                new WorkerPathRequest { Path = "1" }, WorkerJsonContext.Default.WorkerPathRequest, deadline.Token)).Ok);

            WorkerSnapshot snapshot;
            do
            {
                var snapshotReply = await process.Request(WorkerProtocol.GetSnapshot, deadline.Token);
                Assert.True(snapshotReply.Ok, snapshotReply.Error);
                snapshot = WorkerProtocol.ReadPayload(snapshotReply, WorkerJsonContext.Default.WorkerSnapshot)!;
            } while (snapshot.IsExecuting);

            WorkerEnvelope state;
            do
            {
                state = await process.Request(WorkerProtocol.GetRunAttemptState, new WorkerResumeRequest(),
                    WorkerJsonContext.Default.WorkerResumeRequest, deadline.Token, runAttempt: "1");
                Assert.True(state.Ok, state.Error);
            }
            while (WorkerProtocol.ReadPayload(state, WorkerJsonContext.Default.WorkerBoolResult)?.Ok != true);
            foreach (var method in new[] { WorkerProtocol.Abort, WorkerProtocol.Pause, WorkerProtocol.Resume })
                Assert.False((await process.Request(method, new WorkerResumeRequest(), WorkerJsonContext.Default.WorkerResumeRequest, deadline.Token, runAttempt: "1")).Ok);
            Assert.False((await process.Request(WorkerProtocol.LoadSample, deadline.Token)).Ok);
            Assert.False((await process.Request(WorkerProtocol.Shutdown, deadline.Token)).Ok);
            var settings = await process.Request(WorkerProtocol.ApplySettings, new AppSettings { UseMockVisa = true }, WorkerJsonContext.Default.AppSettings, deadline.Token);
            Assert.False(WorkerProtocol.ReadPayload(settings, WorkerJsonContext.Default.WorkerSettingsApplyResult)!.Applied);
            var overlapping = await process.Request(WorkerProtocol.Run, new WorkerRunRequest(), WorkerJsonContext.Default.WorkerRunRequest, deadline.Token, runAttempt: "2");
            Assert.False(overlapping.Ok);
            Assert.False(run.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref count));
            release.Set();
            var response = await run.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(response.Ok, response.Error);
            Assert.Equal(0, Volatile.Read(ref concurrent));
            lock (items)
            {
                Assert.NotEmpty(items);
                Assert.True(items[^1].IsCompleted);
                _ = Assert.Single(items, p => p.IsCompleted);
            }
        }
        finally
        {
            release.Set();
            process.Stop(writeDossier: false);
            if (entered.Task.IsCompleted)
            {
                await callbackExited.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejected_terminal_progress_keeps_the_completed_run_and_loaded_plan(bool selected)
    {
        using var temp = new TempDataDirectory();
        using var client = new OpenTapWorkerClient(
            new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path });
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        var name = client.LoadedPlanName;
        var tree = client.StepTree;
        Assert.NotEmpty(tree);
        var progress = new CallbackProgress(value =>
        {
            if (value.IsCompleted) throw new InvalidOperationException("terminal progress rejected");
        });

        var run = selected
            ? client.RunSelectionAsync(tree[0].Path, progress, runId: "completed-run")
            : client.RunAsync(progress, runId: "completed-run");
        var failure = await Assert.ThrowsAsync<OpenTapWorkerRunException>(() => run.WaitAsync(TimeSpan.FromSeconds(60)));

        Assert.Contains("terminal progress rejected", failure.Message, StringComparison.Ordinal);
        Assert.Equal("completed-run", failure.Summary.RunId);
        Assert.Equal(selected ? 4 : 8, failure.Summary.Samples.Count);
        Assert.Equal(name, client.LoadedPlanName);
        Assert.Same(tree, client.StepTree);
        Assert.False(client.IsExecuting);
    }

    [Fact]
    public async Task Throwing_callback_fails_request_and_next_run_has_fresh_progress_lifetime()
    {
        using var temp = new TempDataDirectory();
        using var process = StartWorker(temp.Path);
        await LoadFlatLeavesAsync(process);

        var failed = await RunAsync(process, _ => throw new InvalidOperationException("progress callback rejected"))
            .WaitAsync(TimeSpan.FromSeconds(60));
        Assert.False(failed.Ok);
        Assert.Contains("progress callback rejected", failed.Error, StringComparison.Ordinal);
        Assert.True(process.IsAlive);
        var items = new List<OpenTapProgress>();
        var next = await RunAsync(process, envelope =>
        {
            var progress = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.OpenTapProgress);
            Assert.NotNull(progress);
            items.Add(progress);
        }).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(next.Ok, next.Error);
        Assert.NotEmpty(items);
        Assert.True(items[^1].IsCompleted);
    }

    [Fact]
    public async Task Rejected_operator_prompt_aborts_execution_before_error_response_and_worker_reuse()
    {
        using var temp = new TempDataDirectory();
        using var process = StartWorker(temp.Path);
        OpenTapPluginSearch.SearchSerialized();
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new OperatorPromptStep { Message = "Await rejection", Name = "Operator prompt" });
        var planPath = Path.Combine(temp.Path, "operator-rejection.TapPlan");
        plan.Save(planPath);
        var loaded = await process.Request(WorkerProtocol.LoadPlan,
            new WorkerPathRequest { Path = planPath }, WorkerJsonContext.Default.WorkerPathRequest, CancellationToken.None);
        Assert.True(loaded.Ok, loaded.Error);
        var rejectedPrompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var response = await RunAsync(process, envelope =>
        {
            var progress = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.OpenTapProgress);
            Assert.NotNull(progress);
            if (progress.AwaitingOperator)
            {
                _ = rejectedPrompt.TrySetResult();
                throw new InvalidOperationException("operator prompt delivery rejected");
            }
        }).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(rejectedPrompt.Task.IsCompleted);
        Assert.False(response.Ok);
        Assert.Contains("operator prompt delivery rejected", response.Error, StringComparison.Ordinal);
        var control = await process.Request(WorkerProtocol.TryGetStepConditionSummary,
            new WorkerPathRequest { Path = "missing" }, WorkerJsonContext.Default.WorkerPathRequest,
            CancellationToken.None);
        Assert.True(control.Ok, control.Error);
        var snapshot = WorkerProtocol.ReadPayload(control, WorkerJsonContext.Default.WorkerBoolResult)?.Snapshot;
        Assert.NotNull(snapshot);
        Assert.False(snapshot.IsExecuting);
        Assert.False(snapshot.IsAwaitingOperator);
        Assert.True(process.IsAlive);
        await LoadFlatLeavesAsync(process);
        var items = new List<OpenTapProgress>();
        var next = await RunAsync(process, envelope =>
        {
            var progress = WorkerProtocol.ReadPayload(envelope, WorkerJsonContext.Default.OpenTapProgress);
            Assert.NotNull(progress);
            items.Add(progress);
        }).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(next.Ok, next.Error);
        Assert.NotEmpty(items);
        Assert.True(items[^1].IsCompleted);
    }

    [Fact]
    public async Task Client_clears_operator_state_after_rejected_prompt_and_can_run_again()
    {
        using var temp = new TempDataDirectory();
        using var client = new OpenTapWorkerClient(
            new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path });
        OpenTapPluginSearch.SearchSerialized();
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new OperatorPromptStep { Message = "Client prompt", Name = "Operator prompt" });
        var planPath = Path.Combine(temp.Path, "client-operator-rejection.TapPlan");
        plan.Save(planPath);
        await client.LoadPlanAsync(planPath);
        var rejected = false;
        var progress = new CallbackProgress(value =>
        {
            if (value.AwaitingOperator)
            {
                Assert.True(client.IsAwaitingOperator);
                Assert.NotNull(client.OperatorPromptMessage);
                Assert.NotNull(client.PendingInteraction);
                rejected = true;
                throw new InvalidOperationException("client prompt delivery rejected");
            }
        });

        var error = await Record.ExceptionAsync(() => client.RunAsync(progress).WaitAsync(TimeSpan.FromSeconds(60)));

        Assert.True(rejected);
        var delivery = Assert.IsType<OpenTapWorkerRunException>(error);
        Assert.NotNull(delivery.Summary);
        Assert.Contains("client prompt delivery rejected", error.Message, StringComparison.Ordinal);
        Assert.False(client.IsExecuting);
        Assert.False(client.IsAwaitingOperator);
        Assert.Null(client.OperatorPromptMessage);
        Assert.Null(client.PendingInteraction);
        Assert.Equal(planPath, client.LoadedPlanPath);
        await client.LoadPlanShapeAsync(PlanShapeFixtures.FlatLeavesName);
        var items = new List<OpenTapProgress>();
        _ = await client.RunAsync(new CallbackProgress(items.Add)).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.NotEmpty(items);
        Assert.True(items[^1].IsCompleted);
        Assert.False(client.IsExecuting);
        Assert.False(client.IsAwaitingOperator);
        Assert.Null(client.OperatorPromptMessage);
        Assert.Null(client.PendingInteraction);
    }

    [Fact]
    public async Task Overlapping_client_run_does_not_clear_active_operator_interaction()
    {
        using var temp = new TempDataDirectory();
        using var client = new OpenTapWorkerClient(
            new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = temp.Path });
        OpenTapPluginSearch.SearchSerialized();
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new OperatorPromptStep { Message = "Keep this prompt", Name = "Operator prompt" });
        var planPath = Path.Combine(temp.Path, "overlapping-run.TapPlan");
        plan.Save(planPath);
        await client.LoadPlanAsync(planPath);
        var awaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = client.RunAsync(new CallbackProgress(value =>
        {
            if (value.AwaitingOperator)
            {
                _ = awaiting.TrySetResult();
            }
        }));
        try
        {
            await awaiting.Task.WaitAsync(TimeSpan.FromSeconds(60));
            var pending = client.PendingInteraction;
            Assert.NotNull(pending);

            var secondError = await Record.ExceptionAsync(() => client.RunAsync().WaitAsync(TimeSpan.FromSeconds(10)));

            _ = Assert.IsType<InvalidOperationException>(secondError);
            Assert.Contains("already in progress", secondError.Message, StringComparison.Ordinal);
            Assert.True(client.IsExecuting);
            Assert.True(client.IsAwaitingOperator);
            Assert.Equal("Keep this prompt", client.OperatorPromptMessage);
            Assert.Same(pending, client.PendingInteraction);
            client.Resume();
            _ = await first.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.False(client.IsExecuting);
            Assert.False(client.IsAwaitingOperator);
            Assert.Null(client.OperatorPromptMessage);
            Assert.Null(client.PendingInteraction);
        }
        finally
        {
            if (!first.IsCompleted)
            {
                client.Abort();
                _ = await first.WaitAsync(TimeSpan.FromSeconds(30));
            }
        }
    }

    [Fact]
    public async Task Stopping_connection_waits_for_the_entered_local_progress_callback_to_drain()
    {
        using var temp = new TempDataDirectory();
        using var process = StartWorker(temp.Path);
        await LoadFlatLeavesAsync(process);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = RunAsync(process, unused =>
        {
            _ = entered.TrySetResult();
            try
            {
                release.Wait();
            }
            finally
            {
                _ = exited.TrySetResult();
            }
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(60));
            process.Stop(writeDossier: false);
            Assert.False(process.IsAlive);
            Assert.False(run.IsCompleted);
            release.Set();
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var error = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
            _ = Assert.IsType<OpenTapWorkerProcessException>(error);
            Assert.False(process.IsAlive);
        }
        finally
        {
            release.Set();
            process.Stop(writeDossier: false);
            if (entered.Task.IsCompleted)
            {
                await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    private static OpenTapWorkerProcess StartWorker(string directory)
    {
        var process = new OpenTapWorkerProcess();
        process.Start(new AppSettings { UseMockVisa = true, CrashEnabled = false, DataDirectory = directory });
        return process;
    }

    private static async Task LoadFlatLeavesAsync(OpenTapWorkerProcess process)
    {
        var response = await process.Request(WorkerProtocol.LoadPlanShape,
            new WorkerFixtureRequest { FixtureFileName = PlanShapeFixtures.FlatLeavesName },
            WorkerJsonContext.Default.WorkerFixtureRequest, CancellationToken.None);
        Assert.True(response.Ok, response.Error);
    }

    private static async Task<WorkerEnvelope> RunAsync(OpenTapWorkerProcess process, Action<WorkerEnvelope> callback, string? attempt = null)
        => await process.Request(WorkerProtocol.Run, await WorkerAdmissionFixture.RequestAsync(process),
            WorkerJsonContext.Default.WorkerRunRequest, CancellationToken.None, callback, runAttempt: attempt ?? Interlocked.Increment(ref _nextAttempt).ToString(System.Globalization.CultureInfo.InvariantCulture));

    private sealed class CallbackProgress(Action<OpenTapProgress> callback) : IProgress<OpenTapProgress>
    {
        public void Report(OpenTapProgress value) => callback(value);
    }
}
