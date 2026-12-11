using System.Globalization;
using ScottPlot.TickGenerators;

namespace HardwareTest.Widgets.MeasurementPlot;

public sealed partial class MeasurementPlotView
{
    private PlotAxis _axis;
    private (double Divisor, string Unit) _engineeringScale = (1, string.Empty);
    private (double Divisor, string Unit) _yScale = (1, string.Empty);
    private string _scaledYLabel = "Value";
    private bool _logX;

    public void SetLogarithmicX(bool enabled) => _logX = enabled;

    private double DisplayX(double x)
    {
        if (!_logX) return x;
        return x > 0 ? Math.Log10(x) : double.NaN;
    }

    private void ConfigureXAxis(PlotAxis axis, bool followLive)
    {
        if (axis != _axis || followLive)
        {
            var unit = axis.IsElapsed ? "s" : axis.Unit ?? string.Empty;
            if (axis != _axis || _logX) _engineeringScale = (1, unit);
            if (!_logX) _engineeringScale = EngineeringScale(unit, Magnitude(_xs), _engineeringScale);
        }
        _axis = axis;
        _xLabel = axis.Kind switch
        {
            PlotAxisKind.Elapsed => $"Time ({_engineeringScale.Unit})",
            PlotAxisKind.Order => "Acquisition row",
            PlotAxisKind.Numeric when _logX => $"{axis.NumericLabel} ({axis.Unit}, log)",
            PlotAxisKind.Numeric => $"{axis.NumericLabel} ({_engineeringScale.Unit})",
            _ => "Sample index",
        };
    }

    private void ApplyAxisLabels()
    {
        if (FollowLive || !_useExplicitCoordinates || _scaledYLabel != _yLabel)
        {
            if (_scaledYLabel != _yLabel) _yScale = (1, _yLabel);
            var magnitude = Math.Max(YMagnitude(_xs, _ys), Math.Max(Math.Abs(_limitLow ?? 0), Math.Abs(_limitHigh ?? 0)));
            if (_pointLimits is { } limits)
            {
                magnitude = Math.Max(magnitude, Math.Max(YMagnitude(_xs, limits.Lower), YMagnitude(_xs, limits.Upper)));
            }
            foreach (var layer in _layers)
            {
                if (layer is not null) magnitude = Math.Max(magnitude, YMagnitude(layer.Xs, layer.Ys));
            }
            _yScale = EngineeringScale(_yLabel, magnitude, _yScale);
            _scaledYLabel = _yLabel;
        }

        _plot.Plot.YLabel(_yScale.Unit.Length > 0 ? _yScale.Unit : _yLabel);
        if (_plot.Plot.Axes.Bottom.TickGenerator is NumericAutomatic xTicks)
            xTicks.LabelFormatter = _logX ? FormatLogTick : FormatXTick;
        if (_plot.Plot.Axes.Left.TickGenerator is NumericAutomatic yTicks)
            yTicks.LabelFormatter = FormatYTick;
    }

    private double YMagnitude(double[] xs, double[] ys)
    {
        if (!_logX) return Magnitude(ys);
        var largest = 0d;
        for (var i = 0; i < Math.Min(xs.Length, ys.Length); i++)
        {
            if (xs[i] > 0 && double.IsFinite(xs[i]) && double.IsFinite(ys[i])) largest = Math.Max(largest, Math.Abs(ys[i]));
        }
        return largest;
    }

    private static double Magnitude(double[] values)
    {
        var largest = 0d;
        foreach (var value in values)
        {
            if (double.IsFinite(value)) largest = Math.Max(largest, Math.Abs(value));
        }
        return largest;
    }

    private static (double Divisor, string Unit) EngineeringScale(string unit, double magnitude, (double Divisor, string Unit) previous)
    {
        if (unit is not ("s" or "Hz" or "V" or "VRMS" or "Vpp" or "A" or "Ω" or "W" or "F" or "H") || !double.IsFinite(magnitude) || magnitude == 0)
            return (1, unit);

        // Hold the existing prefix around a transition so following a stream does not flicker.
        if (magnitude / previous.Divisor is >= 0.9 and < 1100) return previous;
        return magnitude switch
        {
            < 1e-9 => (1e-12, "p" + unit),
            < 1e-6 => (1e-9, "n" + unit),
            < 1e-3 => (1e-6, "µ" + unit),
            < 1 => (1e-3, "m" + unit),
            < 1e3 => (1, unit),
            < 1e6 => (1e3, "k" + unit),
            < 1e9 => (1e6, "M" + unit),
            _ => (1e9, "G" + unit),
        };
    }

    private static string FormatLogTick(double value) => Math.Pow(10, value).ToString("G5", CultureInfo.InvariantCulture);

    private string FormatXTick(double value) => (value / _engineeringScale.Divisor).ToString("G15", CultureInfo.InvariantCulture);

    private string FormatYTick(double value) => (value / _yScale.Divisor).ToString("G15", CultureInfo.InvariantCulture);
}
