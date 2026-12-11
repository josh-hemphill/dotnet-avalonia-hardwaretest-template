using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using HardwareTest.Features.Presentation;
using HardwareTest.Widgets.MeasurementPlot;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.RunTest;

/// Live measurement feed: per-metric series buffers and per-step gauge tiles.
public partial class LivePresentationViewModel : ReactiveObject
{
    private readonly List<PresentationTileViewModel> _gaugeTiles = [];
    private readonly HashSet<LiveSeriesKey> _announcedOutOfBand = [];
    private HierarchyStepViewModel? _lastSelectedStep;
    private LiveSeriesKey? _manualSeries;
    private LiveSeriesKey? _publishedKey;
    private int _seriesSyncDepth;

    public LivePresentationViewModel()
    {
        ResetViewCommand = ReactiveCommand.Create(ResetView);
        SelectSeriesCommand = ReactiveCommand.Create<LiveSeriesItemViewModel?>(SelectSeries);
        SelectTimeWindowCommand = ReactiveCommand.Create<ChartTimeWindow>(SelectTimeWindow);
        EnsureCursorCommand();
        PropertyChanged += OnLivePropertyChanged;
        Overlay.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is not (nameof(WaveformOverlayViewModel.First) or nameof(WaveformOverlayViewModel.Second))) return;
            var changedLayer = change.PropertyName == nameof(WaveformOverlayViewModel.First) ? Overlay.First : Overlay.Second;
            if (changedLayer is not null) CompareMetrics = false;
            PlotDataChanged?.Invoke(this, EventArgs.Empty);
        };
    }

    public ObservableCollection<PresentationTileViewModel> PresentationTiles { get; } = [];
    public ObservableCollection<LiveSeriesItemViewModel> AvailableSeries { get; } = [];
    public ObservableCollection<ChartTimeWindow> TimeWindows { get; } = new(ChartTimeWindow.AllWindows);
    public WaveformOverlayViewModel Overlay { get; } = new();
    public bool PlotUsesTimeAxis => PlotAxis.IsElapsed;
    public PlotAxis PlotAxis { get; private set; }
    public PlotPointLimits? PlotPointLimits { get; private set; }

    /// Raised after the publish buffer changes so the plot widget can pull without binding to an array.
    public event EventHandler? PlotDataChanged;

    public int PlotYsLength { get; private set; }

    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> ResetViewCommand { get; }
    public ReactiveCommand<LiveSeriesItemViewModel?, ReactiveUI.Primitives.RxVoid> SelectSeriesCommand { get; }
    public ReactiveCommand<ChartTimeWindow, ReactiveUI.Primitives.RxVoid> SelectTimeWindowCommand { get; }

    [Reactive] private double[] _plotXs = new double[LiveSeriesBuffer.Capacity];
    [Reactive] private double[] _plotYs = new double[LiveSeriesBuffer.Capacity];
    [Reactive] private bool _hasPlotData;
    [Reactive] private bool _hasChartData;
    [Reactive] private bool _hasChartAttention;
    [Reactive] private bool _compareMetrics;
    [Reactive] private LiveSeriesItemViewModel? _comparisonSeries;
    [Reactive] private bool _offerOpenChart;
    [Reactive] private bool _hasPresentationTiles;
    [Reactive] private bool _followLive = true;
    [Reactive] private string _plotLegendText = "Channel";
    [Reactive] private string _plotYLabel = "Value";
    [Reactive] private string _plotTitle = "Live measurements";
    [Reactive] private string _focusTrendTip = string.Empty;
    [Reactive] private string _chartValueText = "—";
    [Reactive] private string _chartBandText = "No limits";
    [Reactive] private string _chartAgeText = string.Empty;
    [Reactive] private string _chartLowerText = string.Empty;
    [Reactive] private string _chartUpperText = string.Empty;
    [Reactive] private string _chartPointStatus = string.Empty;
    [Reactive] private string _chartBufferText = string.Empty;
    [Reactive] private string _chartEmptyText = "No live measurements yet.";
    [Reactive] private LiveSeriesItemViewModel? _selectedSeries;
    [Reactive] private ChartTimeWindow _selectedTimeWindow = ChartTimeWindow.ThirtySeconds;
    [Reactive] private double? _plotLimitLow;
    [Reactive] private double? _plotLimitHigh;

    public bool CanCompareMetrics => AvailableSeries.Count > 1;
    public bool ShowComparisonCharts => CompareMetrics && CanCompareMetrics;

    /// Clears every live artifact so a new run does not inherit the previous run's feed.
    public void ResetForRun()
    {
        HasPlotData = false;
        HasChartData = false;
        HasChartAttention = false;
        OfferOpenChart = false;
        FollowLive = true;
        FocusTrendTip = string.Empty;
        ClearChartReadout();
        ChartBufferText = string.Empty;
        ChartAgeText = string.Empty;
        ChartElapsedText = string.Empty;
        ChartEventLabel = string.Empty;
        ChartEmptyText = "No live measurements yet.";
        ResetCursorState();
        _lastSelectedStep = null;
        _manualSeries = null;
        _publishedKey = null;
        CompareMetrics = false;
        Overlay.SetSources(null, []);
        Overlay.HasLimits = false;
        PlotPointLimits = null;
        _gaugeTiles.Clear();
        _series.Clear();
        _captureSequences.Clear();
        _captureShapes.Clear();
        _outOfOrderCaptures.Clear();
        _seriesOrder.Clear();
        _announcedOutOfBand.Clear();
        ClearTimingChrome();
        BeginSeriesSync();
        try
        {
            PresentationTiles.Clear();
            AvailableSeries.Clear();
            RaiseComparisonAvailability();
            HasPresentationTiles = false;
            SelectedSeries = null;
        }
        finally
        {
            EndSeriesSync();
        }
        SelectedTimeWindow = ChartTimeWindow.ThirtySeconds;
        PlotLegendText = "Channel";
        PlotYLabel = "Value";
        PlotTitle = "Live measurements";
        PlotLimitLow = null;
        PlotLimitHigh = null;
        PlotYsLength = 0;
        PlotDataChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RefreshPlotVisibility(HierarchyStepViewModel? selectedStep)
        => RefreshChrome(selectedStep);

    public void RefreshPresentationTiles(string? stepPath)
    {
        PresentationTiles.Clear();
        if (string.IsNullOrWhiteSpace(stepPath))
        {
            HasPresentationTiles = false;
            return;
        }

        foreach (var tile in _gaugeTiles
                     .Where(t => string.Equals(t.StepPath, stepPath, StringComparison.OrdinalIgnoreCase))
                     .Take(PresentationRoleMap.MaxRunGaugeTiles))
        {
            PresentationTiles.Add(tile);
        }

        HasPresentationTiles = PresentationTiles.Any(t => !t.IsStrip);
    }

    /// Recomputes chart availability and attention from selection and out-of-band gauges.
    public void RefreshChrome(HierarchyStepViewModel? selectedStep)
    {
        if (!string.Equals(_lastSelectedStep?.Path, selectedStep?.Path, StringComparison.OrdinalIgnoreCase))
        {
            _manualSeries = null;
        }

        _lastSelectedStep = selectedStep;
        BeginSeriesSync();
        try
        {
            RefreshSeriesList();
            PublishSelectedSnapshot();
        }
        finally
        {
            EndSeriesSync();
        }

        HasChartData = AvailableSeries.Count > 0;
        OfferOpenChart = HasChartData;

        var attention = HasChartData
            && (PresentationTiles.Any(t => t.IsOutOfBand)
                || AvailableSeries.Any(s => _series[s.Key].IsOutOfBand)
                || ChartBandText.Contains("Out of band", StringComparison.OrdinalIgnoreCase));
        if (attention)
        {
            FocusTrendTip = "Out of band — open Chart for waveform detail.";
        }
        else if (HasChartData)
        {
            FocusTrendTip = "Open Chart for waveform detail.";
        }
        else
        {
            FocusTrendTip = string.Empty;
        }

        HasChartAttention = attention;
    }

    private void SelectSeries(LiveSeriesItemViewModel? item)
    {
        if (item is null || !AvailableSeries.Contains(item))
        {
            return;
        }

        _manualSeries = item.Key;
        SelectedSeries = item;
        PublishSelectedSnapshot();
    }

    private void SelectTimeWindow(ChartTimeWindow window) => SelectedTimeWindow = window;

    private void OnLivePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HasTimingStrip)) this.RaisePropertyChanged(nameof(ShowChartTimingStrip));
        if (e.PropertyName == nameof(SelectedSeries))
        {
            this.RaisePropertyChanged(nameof(ShowChartTimingStrip));
            OnUserSelectedSeries(SelectedSeries);
            return;
        }

        if (e.PropertyName == nameof(SelectedTimeWindow))
        {
            PublishSelectedSnapshot(windowChanged: true);
            return;
        }

        if (e.PropertyName is nameof(CompareMetrics) or nameof(ComparisonSeries))
        {
            if (e.PropertyName == nameof(CompareMetrics) && CompareMetrics) Overlay.ClearLayers();
            RaiseComparisonAvailability();
            RefreshComparisonCharts(SelectedSeries?.Key);
            return;
        }

        if (e.PropertyName == nameof(FollowLive) && FollowLive && HasCursor)
        {
            CursorX = null;
            _cursorOrdinal = null;
            CursorIndex = null;
            ChartTimestampText = string.Empty;
            HasCursor = false;
            PublishSelectedSnapshot();
        }
    }

    private void OnUserSelectedSeries(LiveSeriesItemViewModel? item)
    {
        if (IsSyncingSeries || item is null || !AvailableSeries.Contains(item))
        {
            return;
        }

        var alreadyLocked = _manualSeries is { } existing && existing.Equals(item.Key);
        _manualSeries = item.Key;
        if (!alreadyLocked)
        {
            PublishSelectedSnapshot();
        }
    }

    private void ResetView()
    {
        FollowLive = true;
        ClearCursor();
        PlotDataChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshSeriesList()
    {
        var desired = new List<LiveSeriesKey>();
        var groupPrefix = _lastSelectedStep is { Children.Count: > 0 } group ? group.Path + "/" : null;
        foreach (var key in _seriesOrder)
        {
            if (_lastSelectedStep is { } selected
                && !string.Equals(selected.Path, key.StepPath, StringComparison.OrdinalIgnoreCase)
                && !(key.IsCapture && groupPrefix is not null && key.StepPath.StartsWith(groupPrefix, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            desired.Add(key);
        }

        if (SeriesKeysMatch(AvailableSeries, desired))
        {
            return;
        }

        AvailableSeries.Clear();
        foreach (var key in desired)
        {
            var buffer = _series[key];
            AvailableSeries.Add(new LiveSeriesItemViewModel(key, buffer.Unit, buffer.IsOutOfBand));
        }
        RaiseComparisonAvailability();
    }

    private void RaiseComparisonAvailability()
    {
        this.RaisePropertyChanged(nameof(CanCompareMetrics));
        this.RaisePropertyChanged(nameof(ShowComparisonCharts));
    }

    private void RefreshComparisonCharts(LiveSeriesKey? primary)
    {
        var comparison = ShowComparisonCharts
            ? AvailableSeries.FirstOrDefault(series => series.Key != primary && ReferenceEquals(series, ComparisonSeries))
                ?? AvailableSeries.FirstOrDefault(series => series.Key != primary)
            : null;
        if (!ReferenceEquals(ComparisonSeries, comparison))
        {
            ComparisonSeries = comparison;
            return;
        }
        foreach (var series in AvailableSeries)
        {
            series.Comparison = ReferenceEquals(series, comparison)
                ? _series[series.Key].Snapshot(SelectedTimeWindow.Duration)
                : null;
        }
    }

    private static bool SeriesKeysMatch(
        ObservableCollection<LiveSeriesItemViewModel> current,
        IReadOnlyList<LiveSeriesKey> desired)
    {
        if (current.Count != desired.Count)
        {
            return false;
        }

        for (var i = 0; i < desired.Count; i++)
        {
            if (!current[i].Key.Equals(desired[i]))
            {
                return false;
            }
        }

        return true;
    }

    private void PublishSelectedSnapshot(bool windowChanged = false)
    {
        var item = _manualSeries is { } manual
            ? AvailableSeries.FirstOrDefault(series => series.Key.Equals(manual))
            : null;
        item ??= AvailableSeries.LastOrDefault(series => series.Key.IsCapture) ?? AvailableSeries.LastOrDefault();
        if (item is null)
        {
            if (!HasPlotData)
            {
                return;
            }

            HasPlotData = false;
            SelectedSeries = null;
            PlotYsLength = 0;
            ClearChartReadout();
            ChartBufferText = string.Empty;
            ChartAgeText = string.Empty;
            ChartElapsedText = string.Empty;
            ChartEventLabel = string.Empty;
            PlotOutOfBandSpans = [];
            PlotDurationSec = 0;
            PlotLimitLow = null;
            PlotLimitHigh = null;
            PlotPointLimits = null;
            Overlay.SetSources(null, []);
            Overlay.HasLimits = false;
            _publishedKey = null;
            ResetCursorState();
            PlotDataChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        var key = item.Key;
        if (_publishedKey != key) ResetCursorState();
        _publishedKey = key;
        var buffer = _series[key];
        var snapshot = buffer.Snapshot(SelectedTimeWindow.Duration, windowChanged ? null : _cursorOrdinal);
        if (snapshot.Length > PlotXs.Length)
        {
            PlotXs = new double[snapshot.Length];
            PlotYs = new double[snapshot.Length];
        }
        Array.Copy(snapshot.Xs, PlotXs, snapshot.Length);
        Array.Copy(snapshot.Ys, PlotYs, snapshot.Length);
        PlotYsLength = snapshot.Length;
        PlotLegendText = key.MetricKey;
        PlotTitle = key.DisplayName;
        PlotYLabel = string.IsNullOrWhiteSpace(snapshot.Unit) ? "Value" : snapshot.Unit!;
        PlotLimitLow = snapshot.LimitLow;
        PlotLimitHigh = snapshot.LimitHigh;
        PlotAxis = snapshot.Axis;
        PlotPointLimits = snapshot.PointLimits;
        UpdateReadout(snapshot.LatestValue, snapshot.LimitLow, snapshot.LimitHigh);
        ChartBufferText = snapshot.WasTruncated ? $"Run retains the latest {LiveSeriesBuffer.Capacity:N0} samples per trace" : string.Empty;
        ChartAgeText = FormatAge(snapshot.LatestTimestamp);
        RefreshTimingChrome(snapshot);
        ChartEmptyText = snapshot.Length == 0 ? "No samples in this window." : string.Empty;
        HasPlotData = snapshot.Length > 0;
        _publishedOrdinals = snapshot.Ordinals;
        _publishedTimestamps = snapshot.Timestamps;
        ResnapCursorAfterPublish(windowChanged);
        if (!ReferenceEquals(SelectedSeries, item))
        {
            BeginSeriesSync();
            try
            {
                SelectedSeries = item;
            }
            finally
            {
                EndSeriesSync();
            }
        }

        Overlay.HasLimits = PlotPointLimits is not null || PlotLimitLow is not null || PlotLimitHigh is not null;
        RefreshOverlaySources(item);
        RefreshComparisonCharts(key);
        PlotDataChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshOverlaySources(LiveSeriesItemViewModel primary)
    {
        if (!primary.Key.IsCapture || string.IsNullOrWhiteSpace(primary.Unit))
        {
            Overlay.SetSources(null, []);
            return;
        }

        WaveformLayerSource Source(LiveSeriesItemViewModel item)
        {
            return new(item.Key, item.DisplayName, item.Unit, _series[item.Key].UsesTimeAxis, item.Key.StepPath, item.Key.MetricKey, () =>
            {
                if (!_series.TryGetValue(item.Key, out var buffer)) return new([], []);
                var snapshot = buffer.Snapshot(SelectedTimeWindow.Duration);
                return new(snapshot.Xs[..snapshot.Length], snapshot.Ys[..snapshot.Length]);
            }, item.Key.CoordinateBasis)
            { Axis = _series[item.Key].Axis };
        }

        Overlay.SetSources(Source(primary), AvailableSeries.Where(item => item.Key.IsCapture).Select(Source));
    }

    private bool IsSyncingSeries => _seriesSyncDepth > 0;

    private void BeginSeriesSync() => _seriesSyncDepth++;

    private void EndSeriesSync() => _seriesSyncDepth--;

    private static string FormatAge(DateTimeOffset? timestamp)
    {
        if (timestamp is null)
        {
            return string.Empty;
        }

        var age = DateTimeOffset.UtcNow - timestamp.Value;
        if (age < TimeSpan.Zero)
        {
            age = TimeSpan.Zero;
        }

        if (age.TotalSeconds < 1)
        {
            return "Sample age <1 s";
        }

        return $"Sample age {age.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s";
    }
}
