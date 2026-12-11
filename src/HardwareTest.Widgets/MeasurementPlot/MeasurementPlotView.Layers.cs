using ScottPlot;

namespace HardwareTest.Widgets.MeasurementPlot;

public sealed record PlotTrace(double[] Xs, double[] Ys);

/// Bounds at the primary trace's own coordinates. Nonfinite entries are gaps.
public sealed record PlotPointLimits(double[] Lower, double[] Upper)
{
    public double? At(int index, bool lower)
    {
        var bounds = lower ? Lower : Upper;
        return index >= 0 && index < bounds.Length && double.IsFinite(bounds[index]) ? bounds[index] : null;
    }
}

public sealed partial class MeasurementPlotView
{
    private IReadOnlyList<PlotTrace?> _layers = [];
    private PlotPointLimits? _pointLimits;
    private bool _showLimitMask;

    public void SetLayers(IReadOnlyList<PlotTrace?> layers) => _layers = layers;

    public void SetPointLimits(PlotPointLimits? limits) => _pointLimits = limits;

    public void SetPointLimitMask(bool enabled) => _showLimitMask = enabled;

    private void DrawLayers()
    {
        for (var i = 0; i < _layers.Count; i++)
        {
            if (_layers[i] is not { } layer || layer.Xs.Length != layer.Ys.Length) continue;
            DrawTrace(layer.Xs, layer.Ys, Color.FromHex(i == 0 ? "#9165BF" : "#178B74"),
                i == 0 ? LinePattern.Dashed : LinePattern.Dotted, 2.5f);
        }
    }

    private void DrawPointLimits()
    {
        if (_pointLimits is not { } limits || !_useExplicitCoordinates) return;
        DrawBoundary(limits.Lower);
        DrawBoundary(limits.Upper);
    }

    private void DrawBoundary(double[] values)
    {
        if (values.Length != _xs.Length) return;
        // Missing measurements break their scoring boundary as well as the trace.
        var visible = values.Select((value, index) => double.IsFinite(_ys[index]) ? value : double.NaN).ToArray();
        DrawTrace(_xs, visible, PlotTheme.LimitColor, LinePattern.Dashed, 1.5f);
    }

    private void DrawTrace(double[] xs, double[] ys, Color color, LinePattern pattern, float width, string? label = null)
    {
        var displayXs = _logX ? [.. xs.Select(DisplayX)] : xs;
        var markerXs = new List<double>();
        var markerYs = new List<double>();
        for (var i = 0; i < ys.Length;)
        {
            if (!double.IsFinite(displayXs[i]) || !double.IsFinite(ys[i]))
            {
                i++;
                continue;
            }
            var start = i++;
            while (i < ys.Length && double.IsFinite(displayXs[i]) && double.IsFinite(ys[i])) i++;
            if (i - start == 1)
            {
                markerXs.Add(displayXs[start]);
                markerYs.Add(ys[start]);
                continue;
            }
            var whole = start == 0 && i == ys.Length;
            var scatter = _plot.Plot.Add.Scatter(whole ? displayXs : displayXs[start..i], whole ? ys : ys[start..i]);
            if (label is not null)
            {
                scatter.LegendText = label;
                label = null;
            }
            scatter.Color = color;
            scatter.LinePattern = pattern;
            scatter.LineWidth = width;
            scatter.MarkerSize = 0;
        }
        if (markerXs.Count == 0) return;
        double[] isolatedXs = [.. markerXs];
        double[] isolatedYs = [.. markerYs];
        var markers = _plot.Plot.Add.Scatter(isolatedXs, isolatedYs);
        if (label is not null) markers.LegendText = label;
        markers.Color = color;
        markers.LineWidth = 0;
        markers.MarkerSize = 6;
    }

    private void DrawLimitMask()
    {
        if (!_showLimitMask || !_useExplicitCoordinates || _pointLimits is not { } limits) return;
        var min = double.PositiveInfinity;
        var max = double.NegativeInfinity;
        void Include(double value)
        {
            if (!double.IsFinite(value)) return;
            min = Math.Min(min, value);
            max = Math.Max(max, value);
        }
        for (var i = 0; i < _xs.Length; i++)
        {
            if (!CanInspect(i)) continue;
            Include(_ys[i]);
            Include(limits.At(i, lower: true) ?? double.NaN);
            Include(limits.At(i, lower: false) ?? double.NaN);
        }
        foreach (var layer in _layers.OfType<PlotTrace>())
        {
            if (layer.Xs.Length != layer.Ys.Length) continue;
            for (var i = 0; i < layer.Xs.Length; i++)
            {
                if (double.IsFinite(DisplayX(layer.Xs[i]))) Include(layer.Ys[i]);
            }
        }
        var pad = (max - min) * 0.05;
        if (pad <= 0 || !double.IsFinite(pad)) return;
        ShadeSide(limits.Lower, min - pad);
        ShadeSide(limits.Upper, max + pad);
    }

    private void ShadeSide(double[] bound, double edge)
    {
        if (!double.IsFinite(edge) || bound.Length != _xs.Length) return;
        bool Valid(int index)
        {
            return CanInspect(index) && double.IsFinite(bound[index]);
        }

        for (var i = 0; i < bound.Length;)
        {
            if (!Valid(i))
            {
                i++;
                continue;
            }
            var start = i++;
            var direction = 0;
            while (i < bound.Length && Valid(i))
            {
                var nextDirection = _xs[i].CompareTo(_xs[i - 1]);
                if (direction != 0 && nextDirection != 0 && nextDirection != direction) break;
                if (nextDirection != 0) direction = nextDirection;
                i++;
            }
            if (direction != 0)
            {
                var points = new Coordinates[i - start + 2];
                points[0] = new(DisplayX(_xs[start]), edge);
                for (var j = start; j < i; j++) points[j - start + 1] = new(DisplayX(_xs[j]), bound[j]);
                points[^1] = new(DisplayX(_xs[i - 1]), edge);
                var region = _plot.Plot.Add.Polygon(points);
                region.FillColor = PlotTheme.OutOfBandFillColor;
                region.LineWidth = 0;
            }
            if (i < bound.Length && Valid(i) && i - start > 1) i--;
        }
    }
}
