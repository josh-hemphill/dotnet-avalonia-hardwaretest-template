using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using HardwareTest.Features.Presentation;
using HardwareTest.Widgets.MeasurementPlot;

namespace HardwareTest.Features.Results;

/// Hosts a MeasurementPlotView bound to a timeseries PresentationTileViewModel.
public sealed class ResultsChartHost : UserControl
{
    public static readonly StyledProperty<WaveformOverlayViewModel?> OverlayProperty =
        AvaloniaProperty.Register<ResultsChartHost, WaveformOverlayViewModel?>(nameof(Overlay));

    public WaveformOverlayViewModel? Overlay
    {
        get => GetValue(OverlayProperty);
        set => SetValue(OverlayProperty, value);
    }

    private const string TapHint = "Tap the plot to place a readout line.";
    private const string InteractionHint = "Enable interaction to inspect chart values.";

    private readonly MeasurementPlotView _plot = new() { MinHeight = 96, IsHitTestVisible = false };
    private readonly CheckBox _interaction = new() { Content = "Interact with chart" };
    private readonly TextBlock _rangeReadout = new() { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
    private readonly TextBlock _cursorReadout = new()
    {
        Opacity = 0.85,
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        Text = TapHint,
        IsVisible = false,
    };
    private INotifyPropertyChanged? _tileNotify;
    private WaveformOverlayViewModel? _subscribedOverlay;

    public ResultsChartHost()
    {
        var panel = new DockPanel();
        AutomationProperties.SetName(_interaction, "Interact with saved results chart");
        ToolTip.SetTip(_interaction, InteractionHint);
        _interaction.IsCheckedChanged += (_, _) =>
        {
            _plot.IsHitTestVisible = _interaction.IsChecked == true;
            if (!_plot.IsHitTestVisible) _plot.ClearCursor();
            SyncReadout();
        };
        var readout = new WrapPanel { ItemSpacing = 12 };
        readout.Children.Add(_rangeReadout);
        readout.Children.Add(_interaction);
        readout.Children.Add(_cursorReadout);
        DockPanel.SetDock(readout, Dock.Bottom);
        panel.Children.Add(readout);
        panel.Children.Add(_plot);
        Content = panel;
        DataContextChanged += (_, _) => HookDataContext();
        _plot.CursorChanged += OnCursorChanged;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        HookDataContext();
        HookOverlay(Overlay);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        UnhookTile();
        HookOverlay(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == OverlayProperty) HookOverlay(Overlay);
    }

    private void HookOverlay(WaveformOverlayViewModel? model)
    {
        if (ReferenceEquals(_subscribedOverlay, model)) return;
        _subscribedOverlay?.PropertyChanged -= OnOverlayPropertyChanged;
        _subscribedOverlay = model;
        _subscribedOverlay?.PropertyChanged += OnOverlayPropertyChanged;
        if (model is not null) Refresh();
    }

    private void OnOverlayPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WaveformOverlayViewModel.First) or nameof(WaveformOverlayViewModel.Second))
            Refresh();
    }

    private void HookDataContext()
    {
        UnhookTile();
        _plot.ClearCursor();
        if (DataContext is INotifyPropertyChanged notify)
        {
            _tileNotify = notify;
            notify.PropertyChanged += OnTilePropertyChanged;
        }

        Refresh();
    }

    private void UnhookTile()
    {
        if (_tileNotify is null)
        {
            return;
        }

        _tileNotify.PropertyChanged -= OnTilePropertyChanged;
        _tileNotify = null;
    }

    private void OnTilePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PresentationTileViewModel.TimingMarks)
            or nameof(PresentationTileViewModel.OutOfBandSpans)
            or nameof(PresentationTileViewModel.Xs)
            or nameof(PresentationTileViewModel.Ys)
            or nameof(PresentationTileViewModel.YsLength)
            or nameof(PresentationTileViewModel.UsesTimeAxis)
            or nameof(PresentationTileViewModel.LimitLow)
            or nameof(PresentationTileViewModel.LimitHigh))
        {
            Refresh();
        }
    }

    private void Refresh()
    {
        if (DataContext is not PresentationTileViewModel tile || !tile.IsChart)
        {
            IsVisible = false;
            return;
        }

        IsVisible = true;
        void Apply()
        {
            var unit = string.IsNullOrWhiteSpace(tile.Unit) ? "Value" : tile.Unit;
            _rangeReadout.Text = tile.ChartRangeText;
            _plot.SetLabels(string.Empty, unit, tile.MetricKey);
            _plot.SetLimits(tile.PointLimits is null ? tile.LimitLow : null, tile.PointLimits is null ? tile.LimitHigh : null);
            _plot.SetPointLimits(tile.PointLimits);
            _plot.SetLayers(Overlay?.ReadLayers() ?? []);
            var paused = _plot.CursorX is not null;
            _plot.SetEvents(tile.IsCapture || !tile.UsesTimeAxis ? [] : SeriesTimingChrome.ToPlotTicks(tile.TimingMarks));
            _plot.SetOutOfBandSpans(tile.IsCapture || !tile.UsesTimeAxis ? [] : tile.OutOfBandSpans);
            _plot.UpdateSeries(tile.Xs, tile.Ys, tile.YsLength, tile.UsesTimeAxis, followLive: !paused, force: true);

            SyncReadout();
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Apply);
            return;
        }

        Apply();
    }

    private void SyncReadout()
    {
        if (_plot.CursorX is not null)
        {
            _plot.SetCursor(_plot.CursorX, announce: true);
            if (_plot.CursorX is not null)
            {
                return;
            }
        }

        _cursorReadout.Text = TapHint;
        _cursorReadout.IsVisible = _interaction.IsChecked == true;
    }

    private void OnCursorChanged(object? sender, PlotCursorChangedEventArgs e)
    {
        if (e.X is not { } x || e.Y is not { } y)
        {
            _cursorReadout.Text = TapHint;
            _cursorReadout.IsVisible = _interaction.IsChecked == true;
            return;
        }

        var tile = DataContext as PresentationTileViewModel;
        var unit = tile is not null && !string.IsNullOrWhiteSpace(tile.Unit) ? tile.Unit : null;
        var value = PlotCursorReadout.FormatValue(y, unit);
        var band = tile?.PointLimits is { } limits && e.SampleIndex is { } index
            ? PlotCursorReadout.FormatBand(y, limits.At(index, lower: true), limits.At(index, lower: false), unit)
            : PlotCursorReadout.FormatBand(y, tile?.LimitLow, tile?.LimitHigh, unit);
        var at = tile is { UsesTimeAxis: true }
            ? SeriesTimingChrome.FormatElapsed(x * 1000.0)
            : $"sample {x.ToString("G", CultureInfo.InvariantCulture)}";
        _cursorReadout.Text = string.IsNullOrWhiteSpace(band)
            ? $"Readout: {value} at {at} — tap to move."
            : $"Readout: {value} at {at}. {band} — tap to move.";
        _cursorReadout.IsVisible = true;
    }
}
