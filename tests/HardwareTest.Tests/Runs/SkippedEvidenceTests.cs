using HardwareTest.Core.BenchReferences;
using HardwareTest.Core.Runs;
using HardwareTest.Core.StationHealth;
using HardwareTest.Tests.BenchReferences;
using HardwareTest.Tests.Fixtures;
using HardwareTest.Tests.Time;
using Xunit;

namespace HardwareTest.Tests.Runs;

public sealed class SkippedEvidenceTests
{
    [Fact]
    public void A_skipped_required_repeat_cannot_qualify_a_reference_or_station_health()
    {
        var source = BenchReferenceEvaluatorTests.Source(6, 6);
        var now = BenchReferenceEvaluatorTests.Now;
        var golden = BenchReferenceEvaluator.Capture("Golden", source, source.ReferenceRules, now);
        var use = BenchReferenceEvaluator.Freeze(source.ReferenceRules.Single(), golden, source.ReferenceContext!, now);
        source.Samples[0].RowVerdict = "Pass";
        source.Samples[1].RowVerdict = "Skipped";
        source.Samples[1].SkipReason = "No second reading";
        _ = Assert.Throws<InvalidOperationException>(() => BenchReferenceEvaluator.Capture("Partial", source, source.ReferenceRules, now));
        var rejected = Assert.Single(BenchReferenceEvaluator.Evaluate(source, [use]));
        Assert.False(rejected.Passed);
        Assert.Contains("skipped", rejected.Message);
        var health = StationHealthRecorder.Create("bench", source.PlanId, source.RunId, RunResult.Passed, source.Samples, new FakeClock(now));
        Assert.Equal(StationHealthVerdicts.Error, health.Verdict);
        _ = Assert.Single(health.Metrics);
        Assert.False(StationHealthRecorder.HasHealthMetrics([source.Samples[1]]));
        source.Samples[1].MetricKey = "unrelated";
        Assert.True(Assert.Single(BenchReferenceEvaluator.Evaluate(source, [use])).Passed);
    }

    [Fact]
    public async Task A_finite_placeholder_cannot_change_means_units_or_history_policy()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        static TestRunRecord Reading(string id, int hour, double value)
        {
            return new()
            {
                RunId = id,
                PlanId = "acceptance",
                PlanName = "Acceptance",
                DutSerial = "SN-2",
                StartedAt = DateTimeOffset.UnixEpoch.AddHours(hour),
                Result = RunResult.Passed,
                Samples =
            [
                new() { MetricKey = "rail", Unit = "V", Value = value, RowVerdict = "Pass", HistoryEnabled = true },
                new() { MetricKey = "rail", Unit = "mV", Value = 900, RowVerdict = "Skipped", SkipReason = "Optional", HistoryEnabled = false }
            ],
            };
        }

        var current = Reading("current", 1, 12);
        await store.SaveAsync(Reading("prior", 0, 10));
        await store.SaveAsync(current);
        var comparison = Assert.Single((await new RunComparisonService(store).CompareAsync("current", "prior")).Metrics);
        Assert.Equal(12, comparison.CurrentMean);
        Assert.Equal(10, comparison.PreviousMean);
        var delta = Assert.Single((await new DutHistoryService(store).AnalyzeAsync(current)).Metrics);
        Assert.Equal(12, delta.CurrentMean);
        Assert.Equal(10, delta.PriorMean);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task Earlier_run_schemas_round_trip_without_a_version_change(int version)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = BenchReferenceEvaluatorTests.Source();
        run.SchemaVersion = version;
        await store.SaveAsync(run);
        var saved = (await store.LoadAsync(run.RunId))!;
        Assert.False(saved.IsSchemaReadOnly);
        Assert.Equal(version, saved.StoredSchemaVersion);
        _ = BenchReferenceEvaluator.Capture("Golden", saved, saved.ReferenceRules, BenchReferenceEvaluatorTests.Now);
        await store.SaveAsync(saved);
        Assert.Equal(version, (await store.LoadAsync(run.RunId))!.SchemaVersion);
    }
}
