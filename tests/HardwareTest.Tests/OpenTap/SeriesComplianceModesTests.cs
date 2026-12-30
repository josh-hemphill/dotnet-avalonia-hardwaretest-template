using System.Globalization;
using HardwareTest.OpenTap.Plugins.Basic;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

public sealed class SeriesComplianceModesTests
{
    [Fact]
    public void IsOutOfBand_is_inclusive()
    {
        Assert.False(SeriesComplianceModes.IsOutOfBand(3.2, 3.2, 3.5));
        Assert.False(SeriesComplianceModes.IsOutOfBand(3.5, 3.2, 3.5));
        Assert.True(SeriesComplianceModes.IsOutOfBand(3.19, 3.2, 3.5));
        Assert.True(SeriesComplianceModes.IsOutOfBand(3.51, 3.2, 3.5));
        Assert.False(SeriesComplianceModes.IsOutOfBand(0, null, null));
    }

    [Fact]
    public void ParseScriptedValues_keeps_the_place_of_an_entry_that_is_not_a_number()
    {
        Assert.Empty(SeriesComplianceModes.ParseScriptedValues(""));
        var culture = CultureInfo.CurrentCulture;
        try
        {
            // A list is a setting of the plan, so it means the same on a German station, where "3.3" as text would be 33.
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal([3.3, double.NaN, double.NaN, 3.6], SeriesComplianceModes.ParseScriptedValues("3.3, nope, , 3.6,"));
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    [Fact]
    public void Summaries_match_scripted_envelope_demo()
    {
        double[] values = [3.30, 3.32, 3.60, 3.31];
        Assert.Equal(75, SeriesComplianceModes.InBandPercent(values, 3.2, 3.5));
        Assert.Equal(0.10, SeriesComplianceModes.MaxExcursion(values, 3.2, 3.5), 6);
        Assert.Equal(5, SeriesComplianceModes.MaxOutOfBandMs(values, 3.2, 3.5, 5));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void A_sample_that_is_not_a_finite_number_does_not_look_in_band(double sample)
    {
        Assert.Equal(50, SeriesComplianceModes.InBandPercent([3.3, sample], 3.2, null));
        Assert.Equal(double.NaN, SeriesComplianceModes.MaxExcursion([3.3, sample], 3.2, null));
        Assert.Equal(double.NaN, SeriesComplianceModes.MaxExcursion([3.6, sample], null, 3.5));
        Assert.Equal(0, SeriesComplianceModes.MaxExcursion([3.3, sample], null, null));
    }

    [Fact]
    public void InBandPercent_is_100_when_empty_or_unlimited()
    {
        Assert.Equal(100, SeriesComplianceModes.InBandPercent([], 0, 1));
        Assert.Equal(100, SeriesComplianceModes.InBandPercent([9], null, null));
    }

    [Fact]
    public void ShouldFailSample_allSamples_and_dwell()
    {
        var dwell = 0.0;
        Assert.True(SeriesComplianceModes.ShouldFailSample(
            SeriesComplianceModes.AllSamples, true, 3.6, 3.2, 3.5, null, 5, ref dwell));
        Assert.Equal(5, dwell);

        dwell = 0;
        Assert.False(SeriesComplianceModes.ShouldFailSample(
            SeriesComplianceModes.AllSamples, false, 3.6, 3.2, 3.5, null, 5, ref dwell));

        dwell = 0;
        Assert.False(SeriesComplianceModes.ShouldFailSample(
            SeriesComplianceModes.Dwell, true, 3.6, 3.2, 3.5, 5, 5, ref dwell));
        Assert.True(SeriesComplianceModes.ShouldFailSample(
            SeriesComplianceModes.Dwell, true, 3.61, 3.2, 3.5, 5, 5, ref dwell));
        Assert.Equal(10, dwell);

        dwell = 0;
        Assert.True(SeriesComplianceModes.ShouldFailSample(
            SeriesComplianceModes.Dwell, true, 3.3, 3.2, 3.5, double.NaN, 5, ref dwell));
    }

    // One sample of 5 ms never exceeds the 100 ms dwell limit, so only an unusable limit can fail here.
    [Theory]
    [InlineData(SeriesComplianceModes.Dwell, true, 3.3, double.NaN, true)]
    [InlineData(SeriesComplianceModes.AllSamples, true, 3.3, double.NaN, true)]
    [InlineData(SeriesComplianceModes.Dwell, false, 3.3, double.NaN, false)]
    [InlineData(SeriesComplianceModes.None, true, 3.3, double.NaN, false)]
    [InlineData(SeriesComplianceModes.Dwell, true, double.NaN, 3.2, false)]
    [InlineData(SeriesComplianceModes.Dwell, true, 3.3, double.NegativeInfinity, false)]
    public void A_bound_that_is_not_a_number_fails_when_judged(string mode, bool judged, double value, double low, bool expected)
    {
        foreach (var upper in new[] { false, true })
        {
            var dwell = 0.0;
            Assert.Equal(expected, SeriesComplianceModes.ShouldFailSample(mode, judged, value, upper ? null : low, upper ? -low : null, 100, 5, ref dwell));
        }
    }

    [Fact]
    public void Dwell_counts_a_sample_that_is_not_a_number_as_time_out_of_band()
    {
        var dwell = 0.0;
        Assert.False(SeriesComplianceModes.ShouldFailSample(SeriesComplianceModes.Dwell, true, double.NaN, 3.2, 3.5, 5, 5, ref dwell));
        Assert.True(SeriesComplianceModes.ShouldFailSample(SeriesComplianceModes.Dwell, true, double.NaN, 3.2, 3.5, 5, 5, ref dwell));
    }
}
