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

    public void SetLayers(IReadOnlyList<PlotTrace?> layers) => _layers = layers;

    public void SetPointLimits(PlotPointLimits? limits) => _pointLimits = limits;

    private void DrawLayers()
    {
        for (var i = 0; i < _layers.Count; i++)
        {
            var layer = _layers[i];
            if (layer is null || layer.Xs.Length == 0 || layer.Xs.Length != layer.Ys.Length) continue;
            var scatter = _plot.Plot.Add.Scatter(layer.Xs, layer.Ys);
            scatter.Color = Color.FromHex(i == 0 ? "#9165BF" : "#178B74");
            scatter.LinePattern = i == 0 ? LinePattern.Dashed : LinePattern.Dotted;
            scatter.LineWidth = 2.5f;
            scatter.MarkerSize = layer.Xs.Length == 1 ? 6 : 0;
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
        for (var i = 0; i < values.Length;)
        {
            if (!double.IsFinite(values[i]))
            {
                i++;
                continue;
            }

            var start = i++;
            while (i < values.Length && double.IsFinite(values[i])) i++;
            var boundary = _plot.Plot.Add.Scatter(_xs[start..i], values[start..i]);
            boundary.Color = PlotTheme.LimitColor;
            boundary.LinePattern = LinePattern.Dashed;
            boundary.LineWidth = 1.5f;
            boundary.MarkerSize = i - start == 1 ? 5 : 0;
        }
    }
}
