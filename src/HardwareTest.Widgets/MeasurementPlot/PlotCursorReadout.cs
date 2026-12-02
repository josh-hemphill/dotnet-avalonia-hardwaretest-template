using System.Globalization;

namespace HardwareTest.Widgets.MeasurementPlot;

/// Nearest-sample readout for a vertical chart cursor. Avalonia-free so unit tests can cover it.
public static class PlotCursorReadout
{
    /// Pointer movement of this many pixels (inclusive) is a pan, not a tap.
    public const double TapSlopPx = 10;

    /// True when the press-to-release delta is strictly inside the tap slop.
    public static bool IsTap(double dx, double dy)
        => (dx * dx) + (dy * dy) < TapSlopPx * TapSlopPx;

    /// Finds the sample whose X (elapsed seconds, or index when <paramref name="xs"/> is short) is closest to <paramref name="x"/>.
    public static bool TryNearestSample(
        ReadOnlySpan<double> xs,
        ReadOnlySpan<double> ys,
        int length,
        double x,
        out int index,
        out double sampleX,
        out double sampleY,
        bool logX = false)
    {
        index = -1;
        sampleX = 0;
        sampleY = 0;
        var n = Math.Min(length, ys.Length);
        if (n <= 0)
        {
            return false;
        }

        var timed = xs.Length >= n;
        var best = double.PositiveInfinity;
        for (var i = 0; i < n; i++)
        {
            var xi = timed ? xs[i] : i;
            if (!double.IsFinite(xi) || !double.IsFinite(ys[i]) || (logX && xi <= 0)) continue;
            var distance = logX ? Math.Abs(Math.Log10(xi) - Math.Log10(x)) : Math.Abs(xi - x);
            if (!double.IsFinite(distance) || distance >= best)
            {
                continue;
            }

            best = distance;
            index = i;
            sampleX = xi;
            sampleY = ys[i];
        }

        return index >= 0;
    }

    /// Formats a snapped Y with an optional unit, matching live toolbar style.
    public static string FormatValue(double y, string? unit)
    {
        var value = y.ToString("G6", CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(unit) ? value : $"{value} {unit}";
    }

    public static string FormatElapsedSeconds(double seconds)
    {
        if (!double.IsFinite(seconds)) return string.Empty;
        var magnitude = Math.Abs(seconds);
        if (magnitude is > 0 and < 0.001) return FormattableString.Invariant($"{seconds * 1e6:G15} µs");
        if (magnitude < 1) return FormattableString.Invariant($"{seconds * 1000:G15} ms");
        return FormattableString.Invariant($"{seconds:G15} s");
    }

    public static string FormatTimestamp(DateTimeOffset timestamp)
        => timestamp == default ? string.Empty : timestamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    public static PlotSampleReadout Inspect(double y, double? limitLow, double? limitHigh, string? unit)
    {
        var low = limitLow is { } l && double.IsFinite(l) ? l : (double?)null;
        var high = limitHigh is { } h && double.IsFinite(h) ? h : (double?)null;
        var valid = double.IsFinite(y);
        var comparableValue = valid ? y : (double?)null;
        var digits = 6;
        while (digits < 17 && (Collides(comparableValue, low, digits) || Collides(comparableValue, high, digits)
               || Collides(low, high, digits)))
        {
            digits++;
        }

        var status = string.Empty;
        if (!valid) status = "Sample unavailable";
        else if (low is { } lo && y < lo) status = "Below lower limit";
        else if (high is { } hi && y > hi) status = "Above upper limit";
        else if (low.HasValue || high.HasValue) status = "Within limits";

        var suffix = string.IsNullOrWhiteSpace(unit) ? string.Empty : $" {unit}";
        var format = $"G{digits}";
        string Text(double? value)
        {
            return value is { } number ? number.ToString(format, CultureInfo.InvariantCulture) + suffix : "—";
        }

        return new(Text(comparableValue), Text(low), Text(high), status, low.HasValue || high.HasValue);
    }

    private static bool Collides(double? first, double? second, int digits)
    {
        if (first is null || second is null || first == second) return false;
        var format = $"G{digits}";
        return first.Value.ToString(format, CultureInfo.InvariantCulture) == second.Value.ToString(format, CultureInfo.InvariantCulture);
    }

    /// Formats cursor Y against the same limit band copy the latest-sample toolbar uses.
    public static string FormatBand(double y, double? limitLow, double? limitHigh, string? unit)
    {
        if (limitLow is null && limitHigh is null)
        {
            return "No limits";
        }

        var oob = (limitLow is { } lo && y < lo) || (limitHigh is { } hi && y > hi);
        var suffix = string.IsNullOrWhiteSpace(unit) ? string.Empty : $" {unit}";
        if (limitLow is { } low && limitHigh is { } high)
        {
            var range =
                $"{low.ToString("G6", CultureInfo.InvariantCulture)}–{high.ToString("G6", CultureInfo.InvariantCulture)}{suffix}";
            return oob ? $"Out of band {range}" : $"Within {range}";
        }

        if (limitLow is { } onlyLow)
        {
            var text = onlyLow.ToString("G6", CultureInfo.InvariantCulture) + suffix;
            return oob ? $"Below {text}" : $"≥ {text}";
        }

        var highText = limitHigh!.Value.ToString("G6", CultureInfo.InvariantCulture) + suffix;
        return oob ? $"Above {highText}" : $"≤ {highText}";
    }
}

public readonly record struct PlotSampleReadout(string Value, string Lower, string Upper, string Status, bool HasLimits);

/// Raised when the operator places, moves, or clears the plot readout cursor.
public sealed class PlotCursorChangedEventArgs : EventArgs
{
    public double? X { get; init; }
    public double? Y { get; init; }
    public int? SampleIndex { get; init; }
}
