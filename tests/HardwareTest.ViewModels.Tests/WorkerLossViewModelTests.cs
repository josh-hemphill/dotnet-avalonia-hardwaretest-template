using System.Globalization;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Features.ReportPreview;
using HardwareTest.Features.RunTest;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.ViewModels.Tests.Fakes;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed class WorkerLossViewModelTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoadLatest_explains_worker_failure_without_requesting_a_report(bool partial)
    {
        using var store = new FakeRunStore();
        store.Seed(new TestRunRecord
        {
            RunId = "worker-failure",
            PlanId = "sample",
            Result = RunResult.Error,
            WorkerDeliveryResult = partial ? null : RunResult.Passed,
            WorkerLoss = !partial ? null : new WorkerLossDiagnostics
            {
                Version = WorkerLossDiagnostics.CurrentVersion,
                RunId = "worker-failure",
                Generation = 1,
                Attempt = 1,
                MissingTerminalSummary = true,
                SawTerminalProgress = false,
                ReceivedFrames = 0,
                ReceivedSamples = 0,
                LimitReached = false,
                SpoolFailed = false,
                ProjectionFailed = false,
                Truncated = false,
                Frames = [],
            },
        });
        var reports = new FakeReportService();
        using var vm = new ReportPreviewViewModel(store, reports) { UiScheduler = action => action() };

        await vm.LoadLatestCommand.ExecuteAsync();

        Assert.Equal(0, reports.GenerateCount);
        Assert.Contains("unavailable", vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("worker", vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.True(vm.ShowEmptyState);
        Assert.False(vm.IsBusy);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("mapped")]
    [InlineData("mapped-wrong")]
    [InlineData("diagnostic")]
    [InlineData("delivery")]
    [InlineData("failed-delivery")]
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
        settings.RequireDutConfirmEveryRun = mode is "delivery" or "failed-delivery" or "inconclusive";
        var backendResult = mode switch
        {
            "partial" or "mapped" or "mapped-wrong" or "diagnostic" or "startup" => RunResult.Cancelled,
            "inconclusive" => RunResult.Unknown,
            "failed-delivery" => RunResult.Failed,
            _ => RunResult.Passed,
        };
        var mapped = mode is "mapped" or "mapped-wrong";
        if (mapped)
            settings.NativeGpibSimulation = new() { Version = 2, Scenarios = [new(first.PlanId!, "scripted", digest)] };
        var partial = mapped || mode is "partial" or "diagnostic";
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
                Simulation = new RunSimulationEvidence("native-gpib", digest, mode == "mapped-wrong" ? "wrong" : partial && !mapped ? null : "scripted"),
                StartedAt = provisional.StartedAt,
                CompletedAt = mode == "unfinished" ? default : provisional.StartedAt.AddSeconds(1),
                Result = backendResult,
                Verdict = mode == "inconclusive" ? "Inconclusive" : mode == "failed-delivery" ? "Fail" : "NotSet",
                ErrorMessage = "primary outcome",
                Samples = mode is "delivery" or "failed-delivery" or "foreign" or "inconclusive" or "unfinished" ? [new() { Channel = "terminal", Value = 45 }] : [],
                WorkerLoss = !partial ? null : new WorkerLossDiagnostics
                {
                    Version = 1,
                    RunId = id,
                    Generation = 5,
                    Attempt = 2,
                    MissingTerminalSummary = true,
                    SawTerminalProgress = false,
                    ReceivedFrames = 3,
                    ReceivedSamples = 2,
                    LimitReached = false,
                    SpoolFailed = true,
                    Truncated = true,
                    ProjectionFailed = false,
                    Frames =
                    [
                        new(1, "last observed", "step", "path", "id", null, "Running", null, 50,
                            false, null, null, null, null, null,
                            [new RecoveredSample("CH1", 0, 0.1, DateTimeOffset.UnixEpoch, null, null, "V",
                                null, null, null, null, null, "path", null, null, null, true, 0, "trace",
                                "time", 0.3, "ms", null, null, null, true, null, null, null, null)],
                            new RecoveredEvent("edge", 10.25, "CH1", 1.5, "path", null, null, null, null, null)),
                        new(2, "Observation", "step", "path", "id", null, "passband", null, 60,
                            false, null, null, null, null,
                            new("Erase", 0, 123456, provisional.StartedAt, "12.4", "passband", "V", 0, 5, null,
                                null, null, "path", null, null, null, false, null, null, null, null, null, null,
                                null, null, false, "123456", null, null, null)
                            { Skipped = true, SkipReason = "No connector", MetricDisplayName = "Memory" }, null, null),
                    ],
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

        if (mapped) Assert.Equal("scripted", saved.Simulation?.Scenario);
        if (mode == "mapped-wrong")
        {
            Assert.Equal(RunResult.Error, saved.Result);
            Assert.Null(saved.WorkerLoss);
            return;
        }
        if (mode is "delivery" or "failed-delivery" or "inconclusive")
        {
            Assert.Equal(backendResult == RunResult.Passed ? RunResult.Error : backendResult, saved.Result);
            Assert.Equal(backendResult, saved.WorkerDeliveryResult);
            Assert.True(saved.HasWorkerLoss);
            Assert.False(saved.HasPartialProgress);
            Assert.Empty(saved.StepAttempts);
            Assert.Equal(before, reports.GenerateCount);
            Assert.Empty(saved.Reports);
            Assert.Empty(saved.Attestations);
            RunExecutionScopes.RequireConsistentEvidence(saved);
            var viewer = new Features.Results.ResultsViewModel(store, reports) { UiScheduler = action => action() };
            await viewer.OpenRunByIdAsync(saved.RunId);
            Assert.Contains("Worker delivery failed", viewer.Status);
            Assert.Empty(viewer.RecoveryText);
            Assert.Contains("delivery failed", vm.Status);
            Assert.Equal("terminal", Assert.Single(saved.Samples).Channel);
            Assert.Contains("retirement failed", saved.ErrorMessage);
            Assert.Null(saved.WorkerLoss);
            await CheckNextDutAsync();
            return;
        }

        Assert.Null(saved.WorkerDeliveryResult);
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
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            await results.OpenRunByIdAsync(saved.RunId);
            Assert.Contains("last observed", results.RecoveryText);
            Assert.Contains("12.4 · Memory — Skipped (No connector)", results.RecoveryText);
            Assert.DoesNotContain("123456", results.RecoveryText);
            Assert.Empty(results.EvaluatedRows);
            Assert.Empty(results.MeasurementTiles);
            Assert.Empty(results.StepDetails);
            Assert.Contains("Event edge CH1 1.5 @ 10.25 ms", results.RecoveryText);
            Assert.Contains("CH1 trace[0] @ 0.3 ms = 0.1 V", results.RecoveryText);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
        await results.OpenRunByIdAsync(first.RunId);
        Assert.Empty(results.RecoveryText);
        if (mode == "partial") await CheckNextDutAsync();

        async Task CheckNextDutAsync()
        {
            Assert.Equal("LOSS", saved.DutSerial);
            tap.RunResponse = null;
            if (settings.RequireDutConfirmEveryRun)
            {
                var runs = tap.RunCount;
                Assert.Equal(OperatorSessionState.Stale, vm.SessionPanel.Session.State);
                Assert.True(vm.SessionPanel.SessionBlocked);
                await vm.Run.RunCommand.ExecuteAsync();
                Assert.Equal(runs, tap.RunCount);
                Assert.Equal(saved.RunId, vm.LastRunId);
            }
            vm.SessionPanel.DutSerialInput = "NEXT";
            vm.SessionPanel.OperatorInput = "Next technician";
            await vm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
            await vm.Run.RunCommand.ExecuteAsync();
            var next = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
            Assert.NotEqual(saved.RunId, next.RunId);
            Assert.Equal("NEXT", next.DutSerial);
            Assert.Equal("Next technician", next.OperatorName);
            Assert.Equal(RunResult.Passed, next.Result);
            Assert.False(next.HasWorkerLoss);
            Assert.DoesNotContain(next.Samples, row => row.Channel == "terminal");
            var reopened = Assert.IsType<TestRunRecord>(await store.LoadAsync(saved.RunId));
            Assert.Equal("LOSS", reopened.DutSerial);
            Assert.Equal(saved.WorkerDeliveryResult, reopened.WorkerDeliveryResult);
            Assert.Equal(saved.WorkerLoss?.RetainedSamples, reopened.WorkerLoss?.RetainedSamples);
            Assert.Equal(saved.ErrorMessage, reopened.ErrorMessage);
        }
    }
}
