using System.ComponentModel;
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

    private const string TapHint = "Tap the chart or use Left and Right while it has focus.";
    private const string InteractionHint = "Enable interaction to inspect chart values.";

    private readonly MeasurementPlotView _plot = new() { MinHeight = 96, IsHitTestVisible = false };
    private readonly CheckBox _interaction = new() { Content = "Interact with chart" };
    private readonly Button _options = new() { Content = "Plot options" };
    private readonly CheckBox _logX = new() { Content = "Logarithmic X axis" };
    private readonly CheckBox _limitMask = new() { Content = "Shade outside primary point limits" };
    private readonly TextBlock _logExcluded = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 300 };
    private readonly Button _saveFigure = new() { Content = "Save waveform PDF" };
    private readonly TextBlock _exportStatus = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 320, IsVisible = false };
    private readonly TextBlock _rangeReadout = new() { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
    private readonly TextBlock _valueReadout = new() { FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _lowerReadout = new();
    private readonly TextBlock _upperReadout = new();
    private readonly TextBlock _pointStatus = new();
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
    internal Func<bool, bool, Task<string?>>? SaveFigureAsync { get; set; }

    public ResultsChartHost()
    {
        var panel = new DockPanel();
        AutomationProperties.SetName(_interaction, "Interact with saved results chart");
        ToolTip.SetTip(_interaction, InteractionHint);
        _plot.SetKeyboardInspectionEnabled(false);
        _interaction.IsCheckedChanged += (_, _) =>
        {
            _plot.IsHitTestVisible = _interaction.IsChecked == true;
            _plot.SetKeyboardInspectionEnabled(_plot.IsHitTestVisible);
            if (!_plot.IsHitTestVisible) _plot.ClearCursor();
            SyncReadout();
        };
        var readout = new WrapPanel { ItemSpacing = 12 };
        readout.Children.Add(_interaction);
        readout.Children.Add(_options);
        readout.Children.Add(_rangeReadout);
        readout.Children.Add(_valueReadout);
        readout.Children.Add(_lowerReadout);
        readout.Children.Add(_upperReadout);
        readout.Children.Add(_pointStatus);
        readout.Children.Add(_cursorReadout);
        readout.Children.Add(_exportStatus);
        _options.Flyout = new Flyout
        {
            Content = new StackPanel
            {
                Spacing = 6,
                Children = { _logX, _logExcluded, _limitMask, _saveFigure },
            }
        };
        AutomationProperties.SetLiveSetting(_exportStatus, AutomationLiveSetting.Polite);
        _saveFigure.Click += OnSaveFigureClicked;
        _logX.IsCheckedChanged += (_, _) =>
        {
            _plot.ClearCursor();
            Refresh();
        };
        _limitMask.IsCheckedChanged += (_, _) => Refresh();
        DockPanel.SetDock(readout, Dock.Bottom);
        panel.Children.Add(readout);
        panel.Children.Add(_plot);
        Content = panel;
        DataContextChanged += (_, _) => HookDataContext();
        _plot.CursorChanged += OnCursorChanged;
    }

    private async void OnSaveFigureClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (SaveFigureAsync is null) return;
        var tile = DataContext;
        _saveFigure.IsEnabled = false;
        _exportStatus.IsVisible = false;
        try
        {
            var saved = await SaveFigureAsync(_logX.IsVisible && _logX.IsChecked == true, _limitMask.IsVisible && _limitMask.IsChecked == true);
            if (saved is not null && ReferenceEquals(tile, DataContext)) SetExportStatus($"Saved {saved}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            if (ReferenceEquals(tile, DataContext)) SetExportStatus(error.Message);
        }
        finally
        {
            _saveFigure.IsEnabled = true;
        }
    }

    private void SetExportStatus(string message)
    {
        _exportStatus.Text = message;
        _exportStatus.IsVisible = true;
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
        _exportStatus.IsVisible = false;
        _logX.IsChecked = false;
        _limitMask.IsChecked = false;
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
            var layers = Overlay?.ReadLayers() ?? [];
            var numeric = tile.Axis.Kind == PlotAxisKind.Numeric;
            bool Nonpositive(double value)
            {
                return double.IsFinite(value) && value <= 0;
            }

            _logX.IsVisible = numeric && tile.Xs.Any(x => double.IsFinite(x) && x > 0);
            var logX = _logX.IsVisible && _logX.IsChecked == true;
            var excluded = tile.Xs.Count(Nonpositive) + layers.OfType<PlotTrace>().Sum(trace => trace.Xs.Count(Nonpositive));
            _logExcluded.IsVisible = logX && excluded > 0;
            _logExcluded.Text = $"{excluded:N0} nonpositive X values appear as gaps. Switch to linear to inspect them.";
            _limitMask.IsVisible = tile.PointLimits is not null;
            _saveFigure.IsVisible = SaveFigureAsync is not null && tile.Xs.Zip(tile.Ys)
                .Any(point => double.IsFinite(point.First) && double.IsFinite(point.Second));
            _options.IsVisible = _logX.IsVisible || _limitMask.IsVisible || _saveFigure.IsVisible;
            _plot.SetLabels(string.Empty, unit, tile.MetricKey);
            _plot.SetLimits(tile.PointLimits is null ? tile.LimitLow : null, tile.PointLimits is null ? tile.LimitHigh : null);
            _plot.SetPointLimits(tile.PointLimits);
            _plot.SetLayers(layers);
            _plot.SetLogarithmicX(logX);
            _plot.SetPointLimitMask(_limitMask.IsVisible && _limitMask.IsChecked == true);
            var paused = _plot.CursorX is not null;
            _plot.SetEvents(tile.IsCapture || !tile.UsesTimeAxis ? [] : SeriesTimingChrome.ToPlotTicks(tile.TimingMarks));
            _plot.SetOutOfBandSpans(tile.IsCapture || !tile.UsesTimeAxis ? [] : tile.OutOfBandSpans);
            _plot.UpdateSeries(tile.Xs, tile.Ys, tile.YsLength, tile.Axis, followLive: !paused, force: true);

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
        if (_plot.CursorIndex is { } index && DataContext is PresentationTileViewModel tile && index < tile.YsLength)
        {
            OnCursorChanged(_plot, new PlotCursorChangedEventArgs { X = tile.Xs[index], Y = tile.Ys[index], SampleIndex = index });
            return;
        }

        _rangeReadout.IsVisible = true;
        _valueReadout.IsVisible = false;
        _lowerReadout.IsVisible = false;
        _upperReadout.IsVisible = false;
        _pointStatus.IsVisible = false;
        _cursorReadout.Text = TapHint;
        ToolTip.SetTip(_cursorReadout, null);
        AutomationProperties.SetHelpText(_cursorReadout, null);
        _cursorReadout.IsVisible = _interaction.IsChecked == true;
    }

    private void OnCursorChanged(object? sender, PlotCursorChangedEventArgs e)
    {
        if (e.X is not { } x || e.Y is not { } y || e.SampleIndex is not { } index
            || DataContext is not PresentationTileViewModel tile)
        {
            SyncReadout();
            return;
        }

        var low = tile.PointLimits is { } limits ? limits.At(index, lower: true) : tile.LimitLow;
        var high = tile.PointLimits is { } highLimits ? highLimits.At(index, lower: false) : tile.LimitHigh;
        var sample = PlotCursorReadout.Inspect(y, low, high, tile.Unit);
        _rangeReadout.IsVisible = false;
        _valueReadout.Text = $"Value {sample.Value}";
        _valueReadout.IsVisible = true;
        _lowerReadout.Text = $"Lower {sample.Lower}";
        _upperReadout.Text = $"Upper {sample.Upper}";
        _lowerReadout.IsVisible = sample.HasLimits;
        _upperReadout.IsVisible = sample.HasLimits;
        _pointStatus.Text = sample.Status;
        _pointStatus.IsVisible = sample.Status.Length > 0;
        _cursorReadout.Text = tile.Axis.FormatPosition(x);
        var timestamp = index < tile.Timestamps.Length ? PlotCursorReadout.FormatTimestamp(tile.Timestamps[index]) : string.Empty;
        if (timestamp.Length > 0 && tile.TimestampIsHostReceipt) timestamp = "Received " + timestamp;
        ToolTip.SetTip(_cursorReadout, timestamp.Length > 0 ? timestamp : null);
        AutomationProperties.SetHelpText(_cursorReadout, timestamp);
        _cursorReadout.IsVisible = true;
    }
}
