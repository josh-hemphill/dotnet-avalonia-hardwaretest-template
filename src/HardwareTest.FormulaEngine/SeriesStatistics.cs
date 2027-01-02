namespace HardwareTest.FormulaEngine;

/// The one definition of each statistic used by bench steps, previews, run history and reports.
/// A non-finite sample makes an average, deviation or median non-finite; callers that decide pass or fail must refuse it.
public static class SeriesStatistics
{
    /// Arithmetic mean. What the additions round away is added back at the end, so readings of 1, 0 and 5 give exactly 2 and meet a limit of 2.
    /// Dividing by a power of two adds no rounding and avoids overflow near double.MaxValue.
    public static double Mean(IReadOnlyList<double> values)
    {
        RequireSamples(values, 1, "mean");
        if (Largest(values) is not { } largest) return double.NaN;
        var scale = PowerOfTwo(largest);
        double sum = 0, lost = 0;
        foreach (var value in values)
        {
            var part = value / scale;
            var next = sum + part;
            lost += Math.Abs(sum) >= Math.Abs(part) ? sum - next + part : part - next + sum;
            sum = next;
        }

        var mean = sum / values.Count;
        lost += Math.FusedMultiplyAdd(-mean, values.Count, sum);
        return (mean + (lost / values.Count)) * scale;
    }

    /// The mean for a step or formula that has always decided on the plain sum. Where that is too large for a number, there is still no mean that could pass.
    public static double MeanOfPlainSum(IReadOnlyList<double> values) => double.IsFinite(values.Sum()) ? Mean(values) : double.NaN;

    /// Sample standard deviation (n - 1), for a set of readings that estimates a wider population.
    public static double StandardDeviation(IReadOnlyList<double> values)
    {
        RequireSamples(values, 2, "standard deviation");
        // A formula never passed where the plain calculation is too large for a number, so there is still no deviation there.
        var plainMean = values.Sum() / values.Count;
        if (!double.IsFinite(values.Sum(value => (value - plainMean) * (value - plainMean)))) return double.NaN;
        // Distances from one of the samples stay exact when small changes sit on a large offset, where the mean itself is rounded.
        var distances = values.Select(value => value - values[0]).ToArray();
        var mean = Mean(distances);
        return RootOfSquares([.. distances.Select(distance => distance - mean)], values.Count - 1);
    }

    public static double Median(IReadOnlyList<double> values)
    {
        RequireSamples(values, 1, "median");
        if (values.Any(value => !double.IsFinite(value))) return double.NaN;
        var ordered = values.Order().ToArray();
        var middle = ordered.Length / 2;
        if (ordered.Length % 2 != 0) return ordered[middle];
        return (ordered[middle - 1] + ordered[middle]) / 2;
    }

    public static double RootMeanSquare(IReadOnlyList<double> values)
    {
        RequireSamples(values, 1, "root mean square");
        return RootOfSquares(values, values.Count);
    }

    /// The square root of the sum of squares over `count`. Squaring a very small or very large number gives zero or infinity,
    /// so values are first divided by a power of two near the largest one, which adds no rounding.
    private static double RootOfSquares(IReadOnlyList<double> values, int count)
    {
        if (Largest(values) is not { } largest) return double.NaN;
        var scale = PowerOfTwo(largest);
        var sum = 0d;
        foreach (var value in values) sum += value / scale * (value / scale);
        return Math.Sqrt(sum / count) * scale;
    }

    /// The largest size, or null when a value is not a finite number.
    private static double? Largest(IReadOnlyList<double> values)
    {
        var largest = 0d;
        foreach (var value in values)
        {
            if (!double.IsFinite(value)) return null;
            largest = Math.Max(largest, Math.Abs(value));
        }

        return largest;
    }

    /// The power of two just below a size.
    private static double PowerOfTwo(double size) => size == 0 ? 1 : Math.ScaleB(1, Math.ILogB(size));

    /// Inclusive. A missing bound is open. When there is a bound, a NaN or infinite sample is outside it, on either side.
    public static bool IsInBand(double value, double? low, double? high)
        => (low is null && high is null)
            || (double.IsFinite(value) && (low is not { } lower || value >= lower) && (high is not { } upper || value <= upper));

    /// Percent of samples inside the band.
    public static double InBandPercent(IReadOnlyList<double> values, double? low, double? high)
    {
        RequireSamples(values, 1, "in-band percent");
        return 100.0 * values.Count(value => IsInBand(value, low, high)) / values.Count;
    }

    private static void RequireSamples(IReadOnlyList<double> values, int minimum, string statistic)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count < minimum)
            throw new InvalidOperationException($"{statistic} needs at least {minimum} sample{(minimum == 1 ? "" : "s")}, not {values.Count}");
    }
}
