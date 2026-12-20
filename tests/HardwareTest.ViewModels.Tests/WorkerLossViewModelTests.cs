using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Features.RunTest;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.ViewModels.Tests.Fakes;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed class WorkerLossViewModelTests
{
    [Theory]
    [InlineData("partial")]
    [InlineData("diagnostic")]
    [InlineData("delivery")]
    [InlineData("inconclusive")]
    [InlineData("foreign")]
    [InlineData("unfinished")]
    [InlineData("startup")]
    public async Task Preserve_only_this_admitted_attempt_when_an_exception_carries_a_summary(string mode)
    {
        using var store = new FakeRunStore();
        var tap = new FakeOpenTapSession();
        var reports = new FakeReportService();
        var digest = new string('c', 64);
        var settings = new AppSettings { IsEngineerDebugMode = true, UseMockVisa = true, NativeGpibSimulation = new("scenario.json", digest) };
        var vm = new RunTestViewModel(tap, tap, tap, new OperatorSession(), new FakeRunControl(),
            reports, store, settings)
        { UiScheduler = action => action() };
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        vm.SessionPanel.DutSerialInput = "LOSS";
        vm.SessionPanel.OperatorInput = "Fixture";
        await vm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
        await vm.Run.RunCommand.ExecuteAsync();
        var first = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
        Assert.NotEmpty(first.Steps);
        var before = reports.GenerateCount;
        var partial = mode is "partial" or "diagnostic";
        if (mode == "diagnostic")
        {
            vm.IsEngineerDebugMode = true;
            Assert.True(tap.TrySetStepEnabled("Sample Hardware Suite/Voltage Sweep", false));
        }

        tap.RunResponse = id =>
        {
            var provisional = store.LoadAsync(id).GetAwaiter().GetResult()!;
            var summary = new OpenTapRunSummary
            {
                RunId = mode == "foreign" ? first.RunId : id,
                PlanName = "Loss",
                Selection = provisional.Selection,
                Simulation = new RunSimulationEvidence("native-gpib", digest, partial ? null : "scripted"),
                StartedAt = provisional.StartedAt,
                CompletedAt = mode == "unfinished" ? default : provisional.StartedAt.AddSeconds(1),
                Result = partial || mode == "startup" ? RunResult.Cancelled : mode == "inconclusive" ? RunResult.Unknown : RunResult.Passed,
                Verdict = mode == "inconclusive" ? "Inconclusive" : "NotSet",
                ErrorMessage = "primary outcome",
                Samples = mode is "delivery" or "foreign" or "inconclusive" or "unfinished" ? [new() { Channel = "terminal", Value = 45 }] : [],
                WorkerLoss = !partial ? null : new WorkerLossDiagnostics
                {
                    Version = 1,
                    RunId = id,
                    Generation = 5,
                    Attempt = 2,
                    MissingTerminalSummary = true,
                    SawTerminalProgress = false,
                    ReceivedFrames = 2,
                    ReceivedSamples = 0,
                    LimitReached = false,
                    SpoolFailed = true,
                    Truncated = true,
                    ProjectionFailed = false,
                    Frames = [new(1, "last observed", "step", "path", "id", null, "Running", null, 50,
                        false, null, null, null, null, null, null, null)],
                },
            };
            if (mode == "startup") return summary;
            throw new OpenTapWorkerRunException(summary, new IOException("retirement failed"));
        };
        await vm.Run.RunCommand.ExecuteAsync();
        var saved = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
        Assert.NotEqual(first.RunId, saved.RunId);
        Assert.Equal(digest, saved.Simulation?.Digest);
        if (mode == "diagnostic")
        {
            Assert.True(saved.IsDiagnosticSelection);
            Assert.Equal("-sweep", saved.Selection?.ChangedStepIds);
        }
        else
        {
            Assert.Equal(first.Selection, saved.Selection);
        }

        if (mode is "delivery" or "inconclusive")
        {
            Assert.Equal(mode == "delivery" ? RunResult.Passed : RunResult.Unknown, saved.Result);
            Assert.Contains("delivery failed", vm.Status);
            if (mode == "inconclusive") Assert.Empty(saved.StepAttempts);
            Assert.Equal("terminal", Assert.Single(saved.Samples).Channel);
            Assert.Contains("retirement failed", saved.ErrorMessage);
            Assert.Null(saved.WorkerLoss);
            return;
        }

        Assert.Empty(saved.Samples);
        Assert.Empty(saved.Steps);
        Assert.Empty(saved.StepAttempts);
        if (mode is "foreign" or "unfinished") Assert.Equal(RunResult.Error, saved.Result);
        else Assert.Equal(RunResult.Cancelled, saved.Result);
        if (!partial)
        {
            Assert.Null(saved.WorkerLoss);
            return;
        }
        Assert.Equal(before, reports.GenerateCount);
        Assert.Contains("primary outcome", saved.ErrorMessage);
        Assert.Contains("retirement failed", saved.ErrorMessage);
        Assert.Contains("Partial diagnostics", vm.Status);
        Assert.Contains("disk space", vm.Status);
        Assert.True(saved.WorkerLoss?.SpoolFailed);
        RunExecutionScopes.RequireConsistentEvidence(saved);
        var results = new Features.Results.ResultsViewModel(store, reports) { UiScheduler = action => action() };
        await results.OpenRunByIdAsync(saved.RunId);
        Assert.Contains("last observed", results.RecoveryText);
        await results.OpenRunByIdAsync(first.RunId);
        Assert.Empty(results.RecoveryText);
    }
}
