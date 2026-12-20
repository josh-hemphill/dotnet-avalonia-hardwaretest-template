using HardwareTest.Core.Runs;
using HardwareTest.Features.Results;
using HardwareTest.ViewModels.Tests.Fakes;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

public sealed class ResultsPagingTests
{
    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(12, 1, 1)]
    [InlineData(13, 1, 2)]
    [InlineData(800, 16, 67)]
    public async Task Every_row_and_gauge_is_reachable_once_and_navigation_stays_in_bounds(int count, int rowPages, int gaugePages)
    {
        using var store = new FakeRunStore();
        var run = Run("all", count);
        store.Seed(run);
        var vm = new ResultsViewModel(store, new FakeReportService());
        await vm.OpenRunByIdAsync(run.RunId);

        Assert.Equal(count > 0, vm.HasEvaluatedRows);
        Assert.Equal(count > 0, vm.HasMeasurementTiles);
        Assert.Equal(rowPages, vm.EvaluatedPager.PageCount);
        Assert.Equal(gaugePages, vm.GaugePager.PageCount);
        Assert.False(vm.EvaluatedPager.HasPrevious);
        Assert.False(vm.GaugePager.HasPrevious);
        var rows = new List<string>();
        var gauges = new List<string>();
        for (var page = 1; page <= rowPages; page++)
        {
            vm.EvaluatedPager.GoToPage(page);
            Assert.InRange(vm.EvaluatedRows.Count, 1, 50);
            rows.AddRange(vm.EvaluatedRows.Select(row => row.Name));
        }
        for (var page = 1; page <= gaugePages; page++)
        {
            vm.GaugePager.GoToPage(page);
            Assert.InRange(vm.MeasurementTiles.Count, 1, 12);
            gauges.AddRange(vm.MeasurementTiles.Select(tile => tile.MetricKey));
        }
        Assert.Equal(run.Samples.Select(sample => sample.MetricKey), rows);
        Assert.Equal(rows, gauges);
        vm.EvaluatedPager.GoToPage(int.MaxValue);
        vm.GaugePager.GoToPage(int.MaxValue);
        Assert.Equal(rowPages, vm.EvaluatedPager.Page);
        Assert.Equal(gaugePages, vm.GaugePager.Page);
        Assert.False(vm.EvaluatedPager.HasNext);
        Assert.False(vm.GaugePager.HasNext);
        vm.EvaluatedPager.GoToPage(-1);
        vm.GaugePager.GoToPage(-1);
        Assert.Equal(count == 0 ? 0 : 1, vm.EvaluatedPager.Page);
        Assert.Equal(count == 0 ? 0 : 1, vm.GaugePager.Page);
        Assert.Equal(Math.Min(count, 50), vm.EvaluatedRows.Count);
        Assert.Equal(Math.Min(count, 12), vm.MeasurementTiles.Count);
    }

    [Fact]
    public async Task Filter_and_run_changes_reset_the_pages_without_losing_execution_trace_or_failure_order()
    {
        using var store = new FakeRunStore();
        var run = Run("mixed", 800);
        run.Result = RunResult.Failed;
        var first = Guid.NewGuid();
        var retry = Guid.NewGuid();
        for (var i = 1; i <= 800; i++)
        {
            var row = run.Samples[i - 1];
            if ((i <= 100 && i % 2 == 0) || i == 614) row.RowVerdict = "Fail";
            row.StepRunId = i == 1 ? first : retry;
        }
        run.Samples[613].StepPath = "Sweep / Peak";
        run.Samples[613].MetricDisplayName = "Peak excursion";
        run.Samples.AddRange([
            new() { StepRunId = first, SampleIndex = 0, MetricKey = "other" },
            new() { StepRunId = retry, SampleIndex = 0, MetricKey = "input" },
            new() { StepRunId = retry, SampleIndex = 1, MetricKey = "input" },
            new() { StepRunId = retry, IsCapture = true, MetricKey = "output" }
        ]);
        run.Events = [
            new() { StepRunId = retry, Name = "case.route", Label = "Port A" },
            new() { StepRunId = retry, Name = "case.configuration", Label = "Gain" },
            new() { Name = "tables", Label = "Calibration r5" }
        ];
        store.Seed(run);
        store.Seed(Run("small", 12));
        var vm = new ResultsViewModel(store, new FakeReportService());
        await vm.OpenRunByIdAsync(run.RunId);

        Assert.True(vm.ShowFailedMetricsOnly);
        Assert.Equal(51, vm.EvaluatedPager.Total);
        Assert.Equal("metric-002", vm.EvaluatedRows[0].Name);
        var firstTrace = vm.EvaluatedRows[0].Trace;
        vm.EvaluatedPager.GoToPage(2);
        var failure = Assert.Single(vm.EvaluatedRows);
        Assert.Equal("Peak excursion", failure.Name);
        Assert.Equal("Attempt 2 · Gain", failure.AttemptSummary);
        Assert.Contains("metric-614", failure.Trace);
        Assert.Contains(retry.ToString("D"), failure.Trace);
        Assert.Contains("Port A", failure.Trace);
        Assert.Contains("Calibration r5", failure.Trace);
        Assert.Contains("3 capture points · input, output", failure.Trace);
        Assert.Contains("3 capture points · input, output", firstTrace);
        Assert.DoesNotContain("other", failure.Trace);
        Assert.Contains("51 failed of 800 evaluated", vm.EvaluatedSummary);
        vm.GaugePager.GoToPage(67);
        Assert.Equal("metric-800", vm.MeasurementTiles[^1].MetricKey);

        vm.ShowFailedMetricsOnly = false;
        Assert.Equal(1, vm.EvaluatedPager.Page);
        Assert.Equal(1, vm.GaugePager.Page);
        Assert.Equal(800, vm.EvaluatedPager.Total);
        vm.EvaluatedPager.GoToPage(2);
        Assert.Equal("Peak excursion", vm.EvaluatedRows[0].Name);
        Assert.Equal("metric-001", vm.EvaluatedRows[1].Name);
        vm.EvaluatedPager.GoToPage(16);
        foreach (var search in new[] { " PEAK EXCURSION ", "metric-614", "sweep / peak" })
        {
            vm.EvaluatedSearch = search;
            Assert.Equal(1, vm.EvaluatedPager.Page);
            Assert.Equal(failure.Trace, Assert.Single(vm.EvaluatedRows).Trace);
            Assert.StartsWith("1 match.", vm.EvaluatedSummary);
        }
        vm.EvaluatedSearch = "missing";
        Assert.True(vm.HasEvaluatedRows);
        Assert.Empty(vm.EvaluatedRows);
        Assert.Equal(0, vm.EvaluatedPager.Page);
        Assert.Contains("0 matches", vm.EvaluatedSummary);
        vm.EvaluatedSearch = retry.ToString("D");
        Assert.Equal(799, vm.EvaluatedPager.Total);
        vm.EvaluatedPager.GoToPage(16);
        vm.GaugePager.GoToPage(67);
        await vm.CloseDetailCommand.ExecuteAsync();
        await vm.OpenSelectedRunAsync();
        Assert.True(vm.ShowFailedMetricsOnly);
        Assert.Equal(string.Empty, vm.EvaluatedSearch);
        Assert.Equal(1, vm.EvaluatedPager.Page);
        Assert.Equal(1, vm.GaugePager.Page);
        vm.EvaluatedSearch = retry.ToString("D");
        vm.EvaluatedPager.GoToPage(2);
        vm.GaugePager.GoToPage(67);
        await vm.OpenRunByIdAsync("small");
        Assert.Equal(string.Empty, vm.EvaluatedSearch);
        Assert.False(vm.ShowFailedMetricsOnly);
        Assert.Equal(1, vm.EvaluatedPager.Page);
        Assert.Equal(1, vm.GaugePager.Page);
        Assert.Equal(12, vm.EvaluatedRows.Count);
        Assert.Equal(12, vm.MeasurementTiles.Count);
        Assert.All(vm.EvaluatedRows, row => Assert.False(row.HasTrace));
        await vm.OpenRunByIdAsync("missing");
        Assert.Empty(vm.EvaluatedRows);
        Assert.Empty(vm.MeasurementTiles);
        Assert.Equal(0, vm.EvaluatedPager.Total);
        Assert.Equal(0, vm.GaugePager.Total);
    }

    [Fact]
    public async Task Gauge_count_uses_the_mapped_tiles_including_unevaluated_metrics()
    {
        using var store = new FakeRunStore();
        var run = Run("roles", 13);
        run.Samples[0].DisplayRole = null;
        run.Samples[1].MetricKey = run.Samples[2].MetricKey;
        run.Samples.Add(new() { MetricKey = "raw", DisplayRole = "passband" });
        store.Seed(run);
        var vm = new ResultsViewModel(store, new FakeReportService());
        await vm.OpenRunByIdAsync(run.RunId);

        Assert.Equal(13, vm.EvaluatedPager.Total);
        Assert.Equal(12, vm.GaugePager.Total);
        Assert.False(vm.GaugePager.CanPage);
        Assert.Equal("raw", vm.MeasurementTiles[^1].MetricKey);
    }

    private static TestRunRecord Run(string id, int count) => new()
    {
        RunId = id,
        Result = RunResult.Passed,
        Samples = [.. Enumerable.Range(1, count).Select(i => new StoredSample
        {
            MetricKey = $"metric-{i:D3}", RowVerdict = "Pass", DisplayRole = "scalar", Value = i,
            Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(i)
        })]
    };
}
