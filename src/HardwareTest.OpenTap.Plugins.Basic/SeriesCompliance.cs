using System.Globalization;
using HardwareTest.FormulaEngine;

namespace HardwareTest.OpenTap.Plugins.Basic;

/// Series-wide in-band modes (Phase M). Not a DisplayRole.
public static class SeriesComplianceModes
{
    public const string None = "none";
    public const string AllSamples = "allSamples";
    public const string Dwell = "dwell";

    public static IEnumerable<string> Choices { get; } = [None, AllSamples, Dwell];

    public const string InBandPercentMetric = "series.inband.pct";
    public const string ExcursionMetric = "series.excursion.max";
    public const string OutOfBandMetric = "series.outband.ms";

    /// Results that summarize a series. They are not samples of it.
    public static IReadOnlyList<string> SummaryMetrics { get; } = [InBandPercentMetric, ExcursionMetric, OutOfBandMetric];

    /// True when the mode evaluates samples against limits.
    public static bool IsEnabled(string? mode)
        => string.Equals(mode, AllSamples, StringComparison.OrdinalIgnoreCase)
           || string.Equals(mode, Dwell, StringComparison.OrdinalIgnoreCase);

    /// Inclusive band check; missing bound is ignored. A sample that is not a finite number is outside any bound.
    public static bool IsOutOfBand(double value, double? limitLow, double? limitHigh)
        => !SeriesStatistics.IsInBand(value, limitLow, limitHigh);

    /// Updates contiguous out-of-band dwell. True when this sample should Fail the step.
    public static bool ShouldFailSample(
        string? mode,
        bool failWhenOutOfBand,
        double value,
        double? limitLow,
        double? limitHigh,
        double? dwellLimitMs,
        int intervalMs,
        ref double dwellMs)
    {
        var outOfBand = IsOutOfBand(value, limitLow, limitHigh);
        if (outOfBand)
        {
            dwellMs += Math.Max(0, intervalMs);
        }
        else
        {
            dwellMs = 0;
        }

        if (!failWhenOutOfBand || !IsEnabled(mode))
        {
            return false;
        }

        // No sample can meet a bound that is not a number, so it is not just out-of-band time.
        if (double.IsNaN(limitLow ?? 0) || double.IsNaN(limitHigh ?? 0))
        {
            return true;
        }

        if (string.Equals(mode, AllSamples, StringComparison.OrdinalIgnoreCase) && outOfBand)
        {
            return true;
        }

        return string.Equals(mode, Dwell, StringComparison.OrdinalIgnoreCase)
               && dwellLimitMs is { } dwellLimit
               && !(dwellMs <= dwellLimit); // A limit that is not a number fails.
    }

    /// True when the text has an entry that cannot be read as a number. A step that judges limits must fail then.
    public static bool HasInvalidEntry(string? raw) => Entries(raw).Any(entry => !double.TryParse(entry, NumberStyles.Float, CultureInfo.InvariantCulture, out _));

    /// One trailing comma is allowed; an empty entry anywhere else is a missing number.
    private static string[] Entries(string? raw)
    {
        var entries = (raw ?? string.Empty).Split(',', StringSplitOptions.TrimEntries);
        return entries[^1].Length == 0 ? entries[..^1] : entries;
    }

    /// Parses comma-separated scripted voltages. An entry that is not a number keeps its place as a missing number (NaN), so no later check decides without it.
    public static IReadOnlyList<double> ParseScriptedValues(string? raw) =>
        [.. Entries(raw).Select(entry => double.TryParse(entry, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : double.NaN)];

    /// Worst distance outside the band (0 when in band or no limits). A sample that is not a finite number has no distance, so the result is none either.
    public static double MaxExcursion(IReadOnlyList<double> values, double? limitLow, double? limitHigh)
    {
        var max = 0.0;
        if ((limitLow is not null || limitHigh is not null) && !values.All(double.IsFinite)) return double.NaN;
        foreach (var value in values)
        {
            if (limitLow is { } lo && value < lo)
            {
                max = Math.Max(max, lo - value);
            }

            if (limitHigh is { } hi && value > hi)
            {
                max = Math.Max(max, value - hi);
            }
        }

        return max;
    }

    /// Percent of samples inside the band (100 when empty or no limits).
    public static double InBandPercent(IReadOnlyList<double> values, double? limitLow, double? limitHigh)
    {
        if (values.Count == 0 || (limitLow is null && limitHigh is null))
        {
            return 100;
        }

        return SeriesStatistics.InBandPercent(values, limitLow, limitHigh);
    }

    /// Longest contiguous out-of-band run in milliseconds (interval * count).
    public static double MaxOutOfBandMs(IReadOnlyList<double> values, double? limitLow, double? limitHigh, int intervalMs)
    {
        var span = Math.Max(0, intervalMs);
        var best = 0;
        var run = 0;
        foreach (var value in values)
        {
            if (IsOutOfBand(value, limitLow, limitHigh))
            {
                run++;
                best = Math.Max(best, run);
            }
            else
            {
                run = 0;
            }
        }

        return best * span;
    }
}
