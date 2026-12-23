using System.Collections.Concurrent;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Deployment;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.WorkerFixture;
using OpenTap;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class GuardedReadoutWorkerTests : IDisposable
{
    private readonly DirectoryInfo _data = Directory.CreateTempSubdirectory("guarded-prompt-");

    public void Dispose() => _data.Delete(true);

    private OpenTapWorkerClient CreateWorker(bool diagnostics = false)
        => new(new AppSettings { UseMockVisa = true, DataDirectory = _data.FullName, IsEngineerDebugMode = diagnostics });

    private string SavePlan(GuardedReadoutStep step, bool followUp)
    {
        OpenTapPluginSearch.SearchSerialized();
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(step);
        if (followUp) plan.ChildTestSteps.Add(new OperatorPromptStep { Name = "Next", Message = "Review next setup" });
        var path = Path.Combine(_data.FullName, "readout.TapPlan");
        plan.Save(path);
        return path;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_binds_confirmation_to_exact_live_reading_and_returns_its_actual_decision(bool list)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var stop = timeout.Token;
        using var worker = CreateWorker(list);
        await worker.LoadPlanAsync(SavePlan(new() { Name = "Adjust", StartInRange = true }, followUp: true), stop);
        var observer = new Readings();
        var admission = list
            ? await worker.PrepareDiagnosticAsync(["Next", "Adjust"], stop)
            : await worker.PrepareRunAsync(null, true, stop);
        if (list) Assert.Equal(["Adjust", "Next"], admission.Evidence.Roots!.Paths());
        var run = worker.RunVerifiedAsync(admission, observer, stop, "guarded");
        async Task<OperatorInteractionRequest> WaitAsync(Func<OperatorInteractionRequest, bool> predicate)
        {
            while (!run.IsCompleted)
            {
                if (worker.PendingInteraction is { } current && predicate(current)) return current;
                await Task.Delay(10, stop);
            }
            var result = await run;
            throw new InvalidOperationException($"Exited before expected prompt: {result.Result} {result.ErrorMessage}");
        }
        try
        {
            var latest = await WaitAsync(current => current.ReadoutSequence >= 5);
            var readings = observer.Seen.ToArray();
            Assert.Null(readings[0].Readout!.Value);
            Assert.Equal(0, readings[0].ReadoutSequence);
            Assert.Equal(0.995, readings[1].Readout!.Value);
            Assert.Null(readings[2].Readout!.Value);
            Assert.Null(readings[3].Readout!.Value);
            Assert.Equal(1.010, readings[4].Readout!.Value);
            Assert.Equal(new OperatorPromptReadout("Meter", "V", 1.005)
            {
                Target = 1,
                LimitLow = 0.995,
                LimitHigh = 1.005,
                Format = "F3",
                RequireInRange = true,
            }, latest.Readout);
            worker.Resume();
            worker.ResumeTransport();
            Assert.False(await worker.SubmitOperatorResponseAsync(OperatorInteractionResponse.Continue(latest.Id)));
            Assert.False(await worker.SubmitOperatorResponseAsync(OperatorInteractionResponse.Continue("wrong", null, latest.ReadoutSequence)));
            Assert.False(await worker.SubmitOperatorResponseAsync(OperatorInteractionResponse.Continue(latest.Id, null, 1)));
            Assert.Equal(latest.Id, worker.PendingInteraction?.Id);
            var fresh = await WaitAsync(current => current.ReadoutSequence > latest.ReadoutSequence);
            var reply = OperatorInteractionResponse.Continue(fresh.Id, null, fresh.ReadoutSequence);
            Assert.True(await worker.SubmitOperatorResponseAsync(reply));
            var next = await WaitAsync(current => current.Id != fresh.Id);
            Assert.False(await worker.SubmitOperatorResponseAsync(reply));
            Assert.Equal(next.Id, worker.PendingInteraction?.Id);
            Assert.True(await worker.SubmitOperatorResponseAsync(OperatorInteractionResponse.Continue(next.Id)));
            var finished = await run;
            Assert.Equal(RunResult.Passed, finished.Result);
            Assert.Equal(admission.Evidence, finished.Selection);
            Assert.Equal(list ? RunExecutionScopes.DiagnosticSelection : RunExecutionScopes.FullSuite, finished.ExecutionScope);
        }
        finally
        {
            if (!run.IsCompleted) worker.Abort();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Smoke_waits_for_a_valid_reading_only_for_an_explicit_Safety_step(bool scripted)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var worker = CreateWorker();
        var step = new GuardedReadoutStep { Name = "Adjust" };
        await worker.LoadPlanAsync(SavePlan(step, followUp: false), timeout.Token);
        var smoke = new StationSmoke { ConfirmPrompts = true, Responses = scripted ? [new([], step.Id, "Safety")] : [] };
        var run = DeploymentSmokeCommand.RespondAsync(worker, smoke, timeout.Token);
        if (scripted)
            Assert.Equal(RunResult.Passed, (await run).Result);
        else
            Assert.Contains("Unexpected operator prompt", (await Assert.ThrowsAsync<InvalidDataException>(() => run)).Message, StringComparison.Ordinal);
    }

    private sealed class Readings : IProgress<OpenTapProgress>
    {
        internal ConcurrentQueue<OperatorInteractionRequest> Seen { get; } = new();
        public void Report(OpenTapProgress value)
        {
            if (value.InteractionRequest is { } request) Seen.Enqueue(request);
        }
    }
}
