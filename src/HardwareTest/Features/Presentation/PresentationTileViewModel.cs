using System.Globalization;
using HardwareTest.OpenTap.Host;
using HardwareTest.Widgets.MeasurementPlot;
using HardwareTest.Widgets.Presentation;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.Presentation;

/// Role-mapped tile for Run gauges and Results charts.
public partial class PresentationTileViewModel(
    string metricKey,
    PresentationTileKind kind,
    string? displayRole,
    string? unit,
    string? stepPath) : ReactiveObject, IMetricGaugeSource
{
    public string MetricKey { get; } = metricKey;
    public PresentationTileKind Kind { get; } = kind;
    public string? DisplayRole { get; } = displayRole;
    public string? Unit { get; } = unit;
    public string StepPath { get; set; } = stepPath ?? string.Empty;
    public bool IsCapture { get; init; }
    public Guid? CaptureRunId { get; init; }
    public string? CaptureId { get; init; }
    public int CaptureSegment { get; init; }
    public string? CaptureCoordinateBasis { get; init; }
    public PlotAxis Axis { get; private set; }
    public bool TimestampIsHostReceipt { get; init; }
    public DateTimeOffset[] Timestamps { get; private set; } = [];
    public string? InstrumentValueText { get; private set; }
    public PlotPointLimits? PointLimits { get; init; }
    public string ChartLabel => MetricKey + (string.IsNullOrWhiteSpace(Unit) ? "" : $" ({Unit})")
        + (CaptureRunId is { } id ? $" · {HardwareTest.Core.Text.ShortId.Display(id.ToString("D"))}" : "")
        + CaptureTrace.Caption(CaptureId, CaptureSegment);
    public string ChartSourceLabel => string.IsNullOrEmpty(StepPath) ? ChartLabel : $"{ChartLabel} · {ChartStepLabel}";
    private string ChartStepLabel
    {
        get
        {
            var segments = StepPath.Split('/');
            return string.Join(" / ", segments.TakeLast(2));
        }
    }

    public string ChartRangeText { get; private set; } = string.Empty;

    [Reactive] private double _value;
    [Reactive] private double? _limitLow;
    [Reactive] private double? _limitHigh;
    [Reactive] private double[] _xs = [];
    [Reactive] private double[] _ys = [];
    [Reactive] private int _ysLength;
    [Reactive] private string _valueText = string.Empty;
    [Reactive] private string _limitsText = string.Empty;
    [Reactive] private bool _showBand;
    [Reactive] private bool _usesTimeAxis;
    [Reactive] private IReadOnlyList<MeasurementEventMark> _timingMarks = [];
    [Reactive] private IReadOnlyList<(double T0, double T1)> _outOfBandSpans = [];

    public bool IsGauge => Kind is PresentationTileKind.Scalar or PresentationTileKind.Passband;
    public bool IsChart => Kind == PresentationTileKind.Timeseries;
    public bool IsStrip => Kind == PresentationTileKind.Timing;

    /// True when Value sits outside LimitLow / LimitHigh (used to auto-promote Focus trend).
    public bool IsOutOfBand
        => (LimitLow is { } lo && Value < lo) || (LimitHigh is { } hi && Value > hi);

    /// Applies a live or stored value and optional limits.
    public void Apply(double value, double? limitLow, double? limitHigh, string? instrumentValue = null)
    {
        InstrumentValueText = instrumentValue;
        Value = value;
        LimitLow = limitLow;
        LimitHigh = limitHigh;
        ValueText = FormatValue(value, Unit, instrumentValue);
        ShowBand = Kind == PresentationTileKind.Passband && (limitLow is not null || limitHigh is not null);
        LimitsText = FormatLimits(limitLow, limitHigh, Unit);
        this.RaisePropertyChanged(nameof(IsOutOfBand));
    }

    /// Event ticks and OOB spans for Results charts (notifies so ResultsChartHost can refresh).
    public void SetTimingChrome(
        IReadOnlyList<MeasurementEventMark> marks,
        IReadOnlyList<(double T0, double T1)> spans)
    {
        TimingMarks = marks;
        OutOfBandSpans = spans;
    }

    /// Replaces the timeseries Y buffer for Results charts (index X).
    public void SetSeries(double[] ys)
    {
        var xs = new double[ys.Length];
        for (var i = 0; i < xs.Length; i++)
        {
            xs[i] = i;
        }

        SetSeries(xs, ys, usesTimeAxis: false);
    }

    /// Replaces the timeseries X/Y buffers for Results charts (elapsed-second X when known).
    public void SetSeries(double[] xs, double[] ys, bool usesTimeAxis = false)
        => SetSeries(xs, ys, new PlotAxis(usesTimeAxis ? PlotAxisKind.Elapsed : PlotAxisKind.Index), []);

    public void SetSeries(double[] xs, double[] ys, PlotAxis axis, DateTimeOffset[] timestamps)
    {
        var finiteValues = ys.Where(double.IsFinite).ToArray();
        ChartRangeText = finiteValues.Length > 0
            ? $"Min {FormatValue(finiteValues.Min(), Unit)} · Max {FormatValue(finiteValues.Max(), Unit)}"
            : string.Empty;
        Axis = axis;
        Timestamps = timestamps;
        UsesTimeAxis = axis.IsElapsed;
        Xs = xs;
        Ys = ys;
        YsLength = ys.Length;
        if (ys.Length > 0)
        {
            Apply(ys[^1], LimitLow, LimitHigh);
        }
    }

    private static string FormatValue(double value, string? unit, string? instrumentValue = null)
    {
        var v = instrumentValue ?? value.ToString("G6", CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(unit) ? v : $"{v} {unit}";
    }

    private static string FormatLimits(double? low, double? high, string? unit)
    {
        if (low is null && high is null)
        {
            return string.Empty;
        }

        var suffix = string.IsNullOrWhiteSpace(unit) ? string.Empty : $" {unit}";
        if (low is not null && high is not null)
        {
            return $"[{low.Value.ToString("G6", CultureInfo.InvariantCulture)} … {high.Value.ToString("G6", CultureInfo.InvariantCulture)}]{suffix}";
        }

        if (low is not null)
        {
            return $"≥ {low.Value.ToString("G6", CultureInfo.InvariantCulture)}{suffix}";
        }

        return $"≤ {high!.Value.ToString("G6", CultureInfo.InvariantCulture)}{suffix}";
    }
}
