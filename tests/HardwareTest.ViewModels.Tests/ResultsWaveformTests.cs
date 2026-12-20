using HardwareTest.Core.Runs;
using HardwareTest.Features.Results;
using HardwareTest.ViewModels.Tests.Fakes;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed class ResultsWaveformTests
{
    [Fact]
    public async Task Reference_picker_excludes_worker_loss_but_keeps_ordinary_failed_runs()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new FileRunStore(root.FullName);
            await store.SaveAsync(CaptureRun("primary", RunResult.Passed));
            await store.SaveAsync(CaptureRun("failed", RunResult.Failed));
            await store.SaveAsync(CaptureRun("interrupted", RunResult.Failed, interrupted: true));
            var vm = new ResultsViewModel(store, new FakeReportService()) { UiScheduler = action => action() };

            await vm.OpenRunByIdAsync("primary");

            Assert.Contains(vm.Runs, run => run.RunId == "interrupted" && run.HasWorkerLoss);
            Assert.Equal("failed", Assert.Single(vm.WaveformOverlay.ReferenceRuns).RunId);
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(RunResult.Passed)]
    [InlineData(RunResult.Failed)]
    public async Task Loading_a_reference_rechecks_worker_loss_after_listing(RunResult result)
    {
        using var store = new FakeRunStore();
        store.Seed(CaptureRun("primary", RunResult.Passed));
        store.Seed(CaptureRun("reference", result));
        var vm = new ResultsViewModel(store, new FakeReportService()) { UiScheduler = action => action() };
        await vm.OpenRunByIdAsync("primary");
        var overlay = vm.WaveformOverlay;
        var reference = Assert.Single(overlay.ReferenceRuns);

        overlay.SelectedReferenceRun = reference;
        Assert.Same(Assert.Single(overlay.Choices), overlay.First);

        overlay.SelectedReferenceRun = null;
        store.Seed(CaptureRun("reference", RunResult.Failed, interrupted: true));
        overlay.SelectedReferenceRun = reference;

        Assert.Empty(overlay.Choices);
        Assert.False(overlay.HasLayers);
        Assert.Contains("review only", overlay.ReferenceStatus);
    }

    [Fact]
    public async Task Interrupted_primary_allows_individual_capture_review_without_overlays()
    {
        using var store = new FakeRunStore();
        var run = CaptureRun("interrupted", RunResult.Failed, interrupted: true);
        run.Samples.Add(Capture("second", 2));
        store.Seed(run);
        store.Seed(CaptureRun("reference", RunResult.Passed));
        var vm = new ResultsViewModel(store, new FakeReportService()) { UiScheduler = action => action() };

        await vm.OpenRunByIdAsync(run.RunId);

        Assert.Equal(2, vm.WaveformTiles.Count);
        Assert.Equal(1, vm.SelectedWaveform!.Ys[0]);
        vm.SelectedWaveform = vm.WaveformTiles[1];
        Assert.Equal(2, vm.SelectedWaveform.Ys[0]);
        Assert.Empty(vm.WaveformOverlay.ReferenceRuns);
        Assert.Empty(vm.WaveformOverlay.Choices);
        Assert.False(vm.WaveformOverlay.CanOpen);
    }

    private static TestRunRecord CaptureRun(string id, RunResult result, bool interrupted = false)
        => new()
        {
            RunId = id,
            PlanId = "scope",
            PlanName = "Scope",
            StartedAt = DateTimeOffset.UnixEpoch,
            CompletedAt = DateTimeOffset.UnixEpoch.AddSeconds(1),
            ExecutionScope = RunExecutionScopes.FullSuite,
            Selection = new("", "", new string('a', 64), "", RunExecutionScopes.FullSuite, null, null, true),
            Result = result,
            WorkerDeliveryResult = interrupted ? result : null,
            ErrorMessage = interrupted ? "Worker delivery failed." : null,
            Samples = [Capture("first", 1)],
        };

    private static StoredSample Capture(string id, double value)
        => new() { Channel = "CH1", Unit = "V", IsCapture = true, CaptureId = id, SampleIndex = 0, Value = value };
}
