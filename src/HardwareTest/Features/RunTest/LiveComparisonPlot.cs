using Avalonia;
using Avalonia.Controls;
using HardwareTest.Widgets.MeasurementPlot;

namespace HardwareTest.Features.RunTest;

public sealed class LiveComparisonPlot : ContentControl
{
    public static readonly StyledProperty<LiveSeriesSnapshot?> SnapshotProperty =
        AvaloniaProperty.Register<LiveComparisonPlot, LiveSeriesSnapshot?>(nameof(Snapshot));

    private readonly MeasurementPlotView _plot = new() { IsHitTestVisible = false };

    public LiveComparisonPlot()
    {
        _plot.SetKeyboardInspectionEnabled(false);
        Content = _plot;
    }

    public LiveSeriesSnapshot? Snapshot
    {
        get => GetValue(SnapshotProperty);
        set => SetValue(SnapshotProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SnapshotProperty && Snapshot is { } sample)
        {
            _plot.SetLabels(string.Empty, sample.Unit ?? "Value", sample.Key.MetricKey);
            _plot.SetLimits(sample.PointLimits is null ? sample.LimitLow : null, sample.PointLimits is null ? sample.LimitHigh : null);
            _plot.SetPointLimits(sample.PointLimits);
            _plot.UpdateSeries(sample.Xs, sample.Ys, sample.Length, sample.Axis);
        }
    }
}
