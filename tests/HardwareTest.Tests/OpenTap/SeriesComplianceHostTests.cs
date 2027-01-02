using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class SeriesComplianceHostTests
{
    [Fact]
    public async Task Envelope_sweep_demo_publishes_events_and_passes_when_fail_flag_off()
    {
        var session = new OpenTapSession();
        await session.LoadEnvelopeSweepDemoProgramAsync();
        await session.ApplyStationAndDutAsync(
            new StationProfile(new Dictionary<string, string> { ["dmm"] = "MOCK::INSTR0" }),
            new DutIdentity("DUT-ENV-SWEEP", Family: "demo"));

        var summary = await session.RunAsync();
        Assert.Equal(RunResult.Passed, summary.Result);
        Assert.Equal(4, summary.Events.Count);
        Assert.Equal(["bit0", "bit1", "bit2", "bit3"], summary.Events.Select(e => e.Label).ToList());
        Assert.All(summary.Events, e =>
        {
            Assert.Equal("cfg", e.Name);
            Assert.True(e.Value is >= 1);
        });

        var samples = summary.Samples.Where(s =>
            string.Equals(s.MetricKey, "rail.x", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(4, samples.Count);
        Assert.Contains(samples, s => s.ElapsedMs is 10 && s.Value is { } v && Math.Abs(v - 3.60) < 1e-9);
        Assert.All(samples, s =>
        {
            Assert.Equal(3.2, s.LimitLow);
            Assert.Equal(3.5, s.LimitHigh);
            _ = Assert.NotNull(s.ElapsedMs);
        });

        Assert.Contains(summary.Samples, s =>
            string.Equals(s.MetricKey, "series.inband.pct", StringComparison.OrdinalIgnoreCase)
            && s.Value is { } pct
            && Math.Abs(pct - 75) < 1e-9
            && s.LimitLow is { } lo
            && Math.Abs(lo - 100) < 1e-9);
        Assert.Contains(summary.Samples, s =>
            string.Equals(s.MetricKey, "series.excursion.max", StringComparison.OrdinalIgnoreCase)
            && s.Value is { } exc
            && Math.Abs(exc - 0.10) < 1e-9);
        Assert.Contains(summary.Samples, s =>
            string.Equals(s.MetricKey, "series.outband.ms", StringComparison.OrdinalIgnoreCase)
            && s.Value is { } ms
            && Math.Abs(ms - 5) < 1e-9);
    }

    [Fact]
    public async Task AllSamples_fails_when_flag_on_and_keeps_publishing()
    {
        var summary = await RunIsolatedBitSweepAsync(
            SeriesComplianceModes.AllSamples,
            failWhenOutOfBand: true,
            scripted: "3.30,3.32,3.60,3.31",
            dwellLimitMs: null);

        Assert.Equal(RunResult.Failed, summary.Result);
        Assert.Equal(4, summary.Events.Count);
        Assert.Equal(4, summary.Samples.Count(s =>
            string.Equals(s.MetricKey, "rail.x", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains(summary.Samples, s =>
            string.Equals(s.MetricKey, "series.inband.pct", StringComparison.OrdinalIgnoreCase)
            && s.Value is { } pct
            && Math.Abs(pct - 75) < 1e-9);
    }

    [Fact]
    public async Task Dwell_fails_after_contiguous_out_of_band_exceeds_limit()
    {
        var summary = await RunIsolatedBitSweepAsync(
            SeriesComplianceModes.Dwell,
            failWhenOutOfBand: true,
            scripted: "3.60,3.61,3.30",
            dwellLimitMs: 5,
            bitCount: 3);

        Assert.Equal(RunResult.Failed, summary.Result);
        Assert.Equal(3, summary.Events.Count);
        Assert.Contains(summary.Samples, s =>
            string.Equals(s.MetricKey, "series.outband.ms", StringComparison.OrdinalIgnoreCase)
            && s.Value is { } ms
            && Math.Abs(ms - 10) < 1e-9);
    }

    [Fact]
    public async Task FailWhenOutOfBand_false_stays_pass_with_excursion()
    {
        var summary = await RunIsolatedBitSweepAsync(
            SeriesComplianceModes.AllSamples,
            failWhenOutOfBand: false,
            scripted: "3.30,3.32,3.60,3.31",
            dwellLimitMs: null);

        Assert.Equal(RunResult.Passed, summary.Result);
        Assert.Equal(4, summary.Events.Count);
    }

    // Both numbers are in band, so only the text that is not a number can fail the step.
    [Theory]
    [InlineData(SeriesComplianceModes.AllSamples, true, RunResult.Failed)]
    [InlineData(SeriesComplianceModes.Dwell, true, RunResult.Failed)]
    [InlineData(SeriesComplianceModes.AllSamples, false, RunResult.Passed)]
    [InlineData(SeriesComplianceModes.None, true, RunResult.Passed)]
    public async Task Bit_sweep_never_passes_limits_on_text_that_is_not_a_number(string compliance, bool judged, RunResult expected)
        => Assert.Equal(expected, (await RunIsolatedBitSweepAsync(compliance, judged, "3.30,oops,3.32", dwellLimitMs: 100, bitCount: 2)).Result);

    [Fact]
    public async Task Dwell_limit_that_is_not_a_number_never_passes()
        => Assert.Equal(RunResult.Failed, (await RunIsolatedBitSweepAsync(SeriesComplianceModes.Dwell, true, "3.30,3.32", dwellLimitMs: double.NaN, bitCount: 2)).Result);

    [Theory]
    [InlineData(1, 1d, 3d, Verdict.Pass)]
    [InlineData(3, 1d, 3d, Verdict.Pass)]
    [InlineData(0.9, 1d, null, Verdict.Fail)]
    [InlineData(3.1, null, 3d, Verdict.Fail)]
    [InlineData(double.NaN, 1d, null, Verdict.Fail)]
    [InlineData(double.NaN, null, 3d, Verdict.Fail)]
    [InlineData(double.PositiveInfinity, 1d, null, Verdict.Fail)]
    [InlineData(double.NegativeInfinity, null, 3d, Verdict.Fail)]
    [InlineData(2, 1d, double.NaN, Verdict.Fail)]
    public void Band_scalar_never_passes_a_value_that_is_not_a_finite_number(double value, double? low, double? high, Verdict expected)
    {
        OpenTapPluginSearch.SearchSerialized();
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new PublishBandScalarStep { MetricName = "band", Value = value, LimitLow = low, LimitHigh = high });
        Assert.Equal(expected, plan.Execute([], []).Verdict);
    }

    [Theory]
    [InlineData("3.3, 3.4", true, true, Verdict.Pass)]
    [InlineData("", true, true, Verdict.Fail)]
    [InlineData("3.3, nope, 3.4", true, true, Verdict.Fail)]
    [InlineData("3.3, , 3.4", true, true, Verdict.Fail)]
    [InlineData("3.3, 3.4,", true, true, Verdict.Pass)]
    [InlineData("3.3, NaN", true, true, Verdict.Fail)]
    [InlineData("", false, true, Verdict.Pass)]
    [InlineData("", true, false, Verdict.Pass)]
    public void Series_compliance_never_passes_limits_on_missing_values(string values, bool limited, bool judged, Verdict expected)
    {
        OpenTapPluginSearch.SearchSerialized();
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new PublishSeriesComplianceStep { Values = values, LimitLow = limited ? 3.2 : null, FailWhenOutOfBand = judged });
        var rows = new Rows();
        Assert.Equal(expected, plan.Execute([rows], []).Verdict);
        // A refused list must not publish "100% in band". A NaN is a number that is out of band, so it is still summarized.
        Assert.Equal(expected == Verdict.Pass || values.Contains("NaN", StringComparison.Ordinal), rows.Count > 0);
    }

    [Fact]
    public async Task PublishSeriesComplianceStep_fails_on_scripted_out_of_band()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ht-series-pub-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        try
        {
            OpenTapPluginSearch.SearchSerialized();
            var instrument = new MockDmmInstrument { Name = "DMM", ResourceName = "MOCK::INSTR0" };
            var step = new PublishSeriesComplianceStep
            {
                Name = "Series summaries",
                Values = "3.30,3.60",
                LimitLow = 3.2,
                LimitHigh = 3.5,
                IntervalMs = 5,
                FailWhenOutOfBand = true,
            };
            var plan = new TestPlan();
            plan.ChildTestSteps.Add(step);
            plan.ChildTestSteps.Add(new SafeShutdownStep { Name = "Safe Shutdown", Instrument = instrument });
            var path = Path.Combine(dir, "series-pub.TapPlan");
            plan.Save(path);

            var session = new OpenTapSession();
            await session.LoadPlanAsync(path);
            await session.ApplyStationAndDutAsync(
                new StationProfile(new Dictionary<string, string> { ["dmm"] = "MOCK::INSTR0" }),
                new DutIdentity("DUT-SERIES-PUB", Family: "demo"));

            var summary = await session.RunAsync();
            Assert.Equal(RunResult.Failed, summary.Result);
            Assert.Contains(summary.Samples, s =>
                string.Equals(s.MetricKey, "series.inband.pct", StringComparison.OrdinalIgnoreCase)
                && s.Value is { } pct
                && Math.Abs(pct - 50) < 1e-9);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // temp cleanup
            }
        }
    }

    private sealed class Rows : ResultListener
    {
        public int Count { get; private set; }
        public override void OnResultPublished(Guid stepRunId, ResultTable result) => Count += result.Rows;
    }

    private static async Task<OpenTapRunSummary> RunIsolatedBitSweepAsync(
        string compliance,
        bool failWhenOutOfBand,
        string scripted,
        double? dwellLimitMs,
        int bitCount = 4)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ht-bitsweep-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        try
        {
            OpenTapPluginSearch.SearchSerialized();
            var instrument = new MockDmmInstrument { Name = "DMM", ResourceName = "MOCK::INSTR0" };
            var step = new BitSweepAcquireStep
            {
                Name = "Bit walk",
                Instrument = instrument,
                Channel = "rail.x",
                BitCount = bitCount,
                IntervalMs = 5,
                LimitLow = 3.2,
                LimitHigh = 3.5,
                SeriesCompliance = compliance,
                DwellLimitMs = dwellLimitMs,
                FailWhenOutOfBand = failWhenOutOfBand,
                ScriptedValues = scripted,
                PublishSummaries = true,
            };
            var plan = new TestPlan();
            plan.ChildTestSteps.Add(step);
            plan.ChildTestSteps.Add(new SafeShutdownStep { Name = "Safe Shutdown", Instrument = instrument });
            var path = Path.Combine(dir, "bitsweep.TapPlan");
            plan.Save(path);

            var session = new OpenTapSession();
            await session.LoadPlanAsync(path);
            await session.ApplyStationAndDutAsync(
                new StationProfile(new Dictionary<string, string> { ["dmm"] = "MOCK::INSTR0" }),
                new DutIdentity("DUT-BITSWEEP", Family: "demo"));
            return await session.RunAsync();
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // temp cleanup
            }
        }
    }
}
