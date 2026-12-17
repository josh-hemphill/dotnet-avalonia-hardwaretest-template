using HardwareTest.Core.Runs;
using HardwareTest.Core.StationHealth;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.Tests.Fixtures;
using HardwareTest.Tests.Time;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class StationHealthHostTests
{
    [Theory]
    [InlineData("Sample", "cal.dc.offset", null)]
    [InlineData("Sample", "cal.age.hours", null)]
    [InlineData("Evaluated", "cal.dc.offset", null)]
    [InlineData("Evaluated", "cal.age.hours", "Skipped")]
    [InlineData("Evaluated", "cal.age.hours", "Pass")]
    [InlineData("Scalar", "cal.age.hours", null)]
    [InlineData("Scalar", "other", null)]
    public void Raw_or_unverified_calibration_names_do_not_qualify(string table, string name, string? verdict)
    {
        var rows = new List<StoredSample>();
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        var listener = new ProgressResultListener(null, rows, [], [], [], (_, _, _, _, _) => { }, (_, _) => null, new TestPlan(), clock);
        var columns = new List<ResultColumn>
        {
            new("Name", new[] { name }), new("Channel", new[] { name }), new("Value", new[] { 1.0 }),
            new("ResultSource", new[] { "cached" }),
        };
        if (verdict is not null) columns.Add(new("Verdict", new[] { verdict }));
        listener.OnResultPublished(Guid.NewGuid(), new ResultTable(table, [.. columns]));
        _ = Assert.Single(rows);
        Assert.False(StationHealthRecorder.ShouldPersist(ProgramKinds.StationHealth, RunResult.Passed, rows));
    }

    [Theory]
    [InlineData(null, "Pass")]
    [InlineData("Pass", "Pass")]
    [InlineData("Fail", "Fail")]
    [InlineData("Skipped", null)]
    [InlineData("", null)]
    public async Task Legacy_scalar_preserves_declared_verdict(string? verdict, string? expected)
    {
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        var rows = new List<StoredSample>();
        var listener = new ProgressResultListener(null, rows, [], [], [], (_, _, _, _, _) => { }, (_, _) => null, new TestPlan(), clock);
        var columns = new List<ResultColumn> { new("Name", new[] { "cal.dc.offset" }), new("Value", new[] { 0.001 }) };
        if (verdict is not null) columns.Add(new("Verdict", new[] { verdict }));
        listener.OnResultPublished(Guid.NewGuid(), new ResultTable("Scalar", [.. columns]));
        using var temp = new TempDataDirectory();
        var store = new FileStationHealthStore(temp.Path);
        await StationHealthRecorder.TryWriteAsync(store, clock, ProgramKinds.StationHealth, "rack", "p", "r", RunResult.Passed, rows);
        Assert.Equal(expected, store.ReadForAdmission("rack")?.Verdict);
    }

    [Fact]
    public void Missing_evaluated_value_cannot_become_a_passing_zero()
    {
        var rows = new List<StoredSample>();
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        var listener = new ProgressResultListener(null, rows, [], [], [], (_, _, _, _, _) => { }, (_, _) => null, new TestPlan(), clock);
        listener.OnResultPublished(Guid.NewGuid(), new ResultTable("Evaluated",
            [new("Name", new[] { "rail" }), new("Value", new object?[] { null }), new("Verdict", new[] { "Pass" })]));
        Assert.DoesNotContain(rows, row => row.Value == 0);
        Assert.Equal(StationHealthVerdicts.Error, StationHealthRecorder.Create("a", "p", "r", RunResult.Passed, rows, clock).Verdict);
    }

    [Theory]
    [InlineData("2026-09-10T10:00:00.0000000+00:00", "2026-09-10T13:00:00.0000000+00:00", "Pass")]
    [InlineData("2026-09-10T11:00:00.0000000+01:00", "2026-09-10T13:00:00.0000000Z", "Pass")]
    [InlineData("2026-09-10T10:00:00.0000000", "2026-09-10T13:00:00.0000000Z", "Error")]
    [InlineData("2026-09-10T10:00:00.0000000Z", "2026-09-10T13:00:00.0000000", "Error")]
    [InlineData("bad", "2026-09-10T13:00:00.0000000+00:00", "Error")]
    [InlineData("2026-09-10T10:00:00.0000000+00:00", "", "Error")]
    public void Recalled_rows_never_substitute_host_time(string acquired, string expiry, string expected)
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero));
        var rows = new List<StoredSample>();
        var listener = new ProgressResultListener(null, rows, [], [], [], (_, _, _, _, _) => { }, (_, _) => null, new TestPlan(), clock);
        listener.OnResultPublished(Guid.NewGuid(), new ResultTable("Evaluated",
        [
            new("Name", new[] { "custom.rail" }), new("Value", new[] { 3.31 }), new("Verdict", new[] { "Pass" }),
            new("ResultSource", new[] { "cached" }), new("TimestampUtc", new[] { acquired }), new("ExpiresAtUtc", new[] { expiry }),
        ]));
        var result = StationHealthRecorder.Create("station", "program", "run", RunResult.Passed, rows, clock);
        Assert.Equal(expected, result.Verdict);
        if (expected == "Pass")
        {
            Assert.Equal(clock.UtcNow.AddHours(-2), result.MeasuredAt);
            Assert.Equal(clock.UtcNow.AddHours(1), result.ExpiresAt);
        }
    }

    [Fact]
    public async Task Station_health_demo_publishes_cal_scalars_and_writes_store()
    {
        var session = new OpenTapSession();
        await session.LoadStationHealthDemoProgramAsync();
        await session.ApplyStationAndDutAsync(
            new StationProfile(new Dictionary<string, string> { ["dmm"] = "MOCK::INSTR0" }),
            new DutIdentity("", Family: "demo"));

        var summary = await session.RunAsync();
        Assert.Equal(RunResult.Passed, summary.Result);

        var offset = Assert.Single(summary.Samples, s =>
            string.Equals(s.MetricKey, StationHealthRecorder.OffsetMetric, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0.002, offset.Value);
        Assert.Equal(-0.01, offset.LimitLow);
        Assert.Equal(0.01, offset.LimitHigh);
        Assert.Equal(SampleResultSources.Measured, offset.ResultSource);

        var age = Assert.Single(summary.Samples, s =>
            string.Equals(s.MetricKey, StationHealthRecorder.AgeMetric, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, age.Value);
        Assert.Equal(24, age.LimitHigh);
        Assert.Equal(SampleResultSources.Measured, age.ResultSource);

        using var temp = new TempDataDirectory();
        var store = new FileStationHealthStore(temp.Path);
        var clock = new FakeClock(new DateTimeOffset(2026, 9, 10, 18, 0, 0, TimeSpan.Zero));
        await StationHealthRecorder.TryWriteAsync(
            store,
            clock,
            ProgramKinds.StationHealth,
            FileStationHealthStore.DefaultProfileId,
            StationHealthDemoProgramFactory.CatalogId,
            summary.RunId,
            summary.Result,
            summary.Samples);

        var record = store.TryRead("default");
        Assert.NotNull(record);
        Assert.Equal(StationHealthVerdicts.Pass, record.Verdict);
        Assert.Equal(StationHealthSources.Queried, record.Source);
        Assert.Equal(clock.UtcNow, record.MeasuredAt);
        Assert.Equal(2, record.Metrics.Count);
    }

    [Fact]
    public async Task Isolated_health_step_fails_when_offset_out_of_band()
    {
        var summary = await RunIsolatedAsync(offset: 0.05, ageHours: 0, failWhenOutOfBand: true);
        Assert.Equal(RunResult.Failed, summary.Result);
        Assert.Contains(summary.Samples, s =>
            string.Equals(s.MetricKey, StationHealthRecorder.OffsetMetric, StringComparison.OrdinalIgnoreCase)
            && s.Value is { } v
            && Math.Abs(v - 0.05) < 1e-9);
    }

    [Fact]
    public async Task Fail_when_out_of_band_false_still_passes()
    {
        var summary = await RunIsolatedAsync(offset: 0.05, ageHours: 40, failWhenOutOfBand: false);
        Assert.Equal(RunResult.Passed, summary.Result);
    }

    private static async Task<OpenTapRunSummary> RunIsolatedAsync(
        double offset,
        double ageHours,
        bool failWhenOutOfBand)
    {
        OpenTapPluginSearch.SearchSerialized();
        var instrument = new MockDmmInstrument { Name = "DMM", ResourceName = "MOCK::INSTR0" };
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new ReportStationHealthStep
        {
            Name = "Report station cal",
            OffsetVolts = offset,
            OffsetLimitLow = -0.01,
            OffsetLimitHigh = 0.01,
            AgeHours = ageHours,
            MaxAgeHours = 24,
            FailWhenOutOfBand = failWhenOutOfBand,
        });
        plan.ChildTestSteps.Add(new SafeShutdownStep { Name = "Safe Shutdown", Instrument = instrument });

        using var temp = new TempDataDirectory();
        var planPath = Path.Combine(temp.Path, "isolated-health.TapPlan");
        plan.Save(planPath);

        var session = new OpenTapSession();
        await session.LoadPlanAsync(planPath);
        await session.ApplyStationAndDutAsync(
            new StationProfile(new Dictionary<string, string> { ["dmm"] = "MOCK::INSTR0" }),
            new DutIdentity("", Family: "demo"));
        return await session.RunAsync();
    }
}
