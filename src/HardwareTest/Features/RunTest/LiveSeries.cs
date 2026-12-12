using HardwareTest.Core.Runs;
using HardwareTest.Features.Presentation;
using HardwareTest.Widgets.MeasurementPlot;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.RunTest;

/// Identifies a live series by step path, metric key, physical unit and acquisition.
public readonly record struct LiveSeriesKey(string StepPath, string MetricKey, bool IsCapture = false, Guid? CaptureRunId = null,
    string? TraceUnit = null, string? CoordinateBasis = null, string? CaptureId = null, string? CoordinateUnit = null,
    int Segment = 0, bool TimestampIsHostReceipt = false)
{
    public string DisplayName
    {
        get
        {
            var step = StepPath;
            var slash = step.LastIndexOf('/');
            if (slash >= 0 && slash < step.Length - 1)
            {
                step = step[(slash + 1)..];
            }

            return string.IsNullOrWhiteSpace(step) ? MetricKey : $"{MetricKey} · {step}";
        }
    }
}

/// Bounded ring buffer for one live metric and its original coordinates and point limits.
public sealed class LiveSeriesBuffer(LiveSeriesKey key)
{
    public const int Capacity = 2048;

    private readonly double[] _values = new double[Capacity];
    private readonly double[] _elapsed = new double[Capacity];
    private readonly double[] _sampleIndices = new double[Capacity];
    private readonly double[] _coordinates = new double[Capacity];
    private readonly (double Start, double End, double? Maximum)?[] _intervals = new (double, double, double?)?[Capacity];
    private readonly DateTimeOffset[] _timestamps = new DateTimeOffset[Capacity];
    private readonly double[] _lower = new double[Capacity];
    private readonly double[] _upper = new double[Capacity];
    private int _write;
    private DateTimeOffset? _t0;
    private bool _hasCaptureTime = true;
    private bool _hasCaptureIndices = true;
    private bool _hasCoordinates;
    private bool _hasIntervals;

    public LiveSeriesKey Key { get; } = key;
    public string? Unit { get; private set; }
    public double? LimitLow { get; private set; }
    public double? LimitHigh { get; private set; }
    public double LatestValue { get; private set; }
    internal double? LatestCoordinate { get; private set; }
    public DateTimeOffset? LatestTimestamp { get; private set; }
    public int Count { get; private set; }
    public long SamplesReceived { get; private set; }
    public PlotAxis Axis => Key.IsCapture
        ? CaptureTrace.Axis(_hasCoordinates || _hasIntervals || CaptureCoordinateContract.RequiresIncreasingFrequency(Key.CoordinateUnit, Key.CoordinateBasis),
            _hasCaptureTime, _hasCaptureIndices, Key.CoordinateUnit, Key.CoordinateBasis)
        : new(PlotAxisKind.Elapsed);
    public bool UsesTimeAxis => Axis.IsElapsed;

    public bool IsOutOfBand
        => (LimitLow is { } lo && LatestValue < lo) || (LimitHigh is { } hi && LatestValue > hi);

    /// Appends one sample, dropping the oldest when the ring is full.
    public void Append(
        double value,
        DateTimeOffset timestamp,
        double? limitLow,
        double? limitHigh,
        string? unit,
        double? elapsedMs = null,
        int? sampleIndex = null,
        double? coordinate = null,
        (double Start, double End, double? Maximum)? interval = null)
    {
        _t0 ??= timestamp;
        elapsedMs = CaptureTrace.Finite(elapsedMs);
        coordinate = CaptureTrace.Finite(coordinate);
        LatestCoordinate = coordinate ?? LatestCoordinate;
        var elapsed = elapsedMs is { } ms
            ? ms / 1000.0
            : Math.Max(0, (timestamp - _t0.Value).TotalSeconds);
        _values[_write] = value;
        _elapsed[_write] = elapsed;
        _sampleIndices[_write] = sampleIndex ?? double.NaN;
        _coordinates[_write] = coordinate ?? double.NaN;
        _intervals[_write] = interval;
        _hasIntervals |= interval.HasValue;
        _timestamps[_write] = timestamp;
        _lower[_write] = limitLow ?? double.NaN;
        _upper[_write] = limitHigh ?? double.NaN;
        _hasCaptureTime &= elapsedMs.HasValue;
        _hasCaptureIndices &= sampleIndex.HasValue;
        _hasCoordinates |= coordinate.HasValue;
        _write = (_write + 1) % Capacity;
        SamplesReceived++;
        if (Count < Capacity)
        {
            Count++;
        }

        LatestValue = value;
        LatestTimestamp = timestamp;
        LimitLow = Key.IsCapture ? limitLow : limitLow ?? LimitLow;
        LimitHigh = Key.IsCapture ? limitHigh : limitHigh ?? LimitHigh;
        if (!string.IsNullOrWhiteSpace(unit))
        {
            Unit = unit;
        }
    }

    /// Copies the windowed series into a snapshot (oldest → newest).
    public LiveSeriesSnapshot Snapshot(TimeSpan? window, long? includeOrdinal = null)
    {
        if (Count == 0)
        {
            return LiveSeriesSnapshot.Empty(Key, Unit);
        }

        var start = Count == Capacity ? _write : 0;
        var axis = Axis;
        var firstOrdinal = SamplesReceived - Count;
        var lastElapsed = _elapsed[(start + Count - 1) % Capacity];
        var minElapsed = axis.IsElapsed && window is { } span ? lastElapsed - span.TotalSeconds : double.NegativeInfinity;
        if (axis.IsElapsed && includeOrdinal is { } ordinal && ordinal >= firstOrdinal && ordinal < SamplesReceived)
            minElapsed = Math.Min(minElapsed, _elapsed[(start + (int)(ordinal - firstOrdinal)) % Capacity]);

        var isolated = CaptureTrace.DrawIsolated(Key.CoordinateBasis);
        var size = _hasIntervals ? Count * 6 : isolated ? Count * 2 : Count;
        var xs = new double[size];
        var ys = new double[size];
        var ordinals = new long[size];
        var timestamps = new DateTimeOffset[size];
        var lower = Key.IsCapture ? new double[size] : [];
        var upper = Key.IsCapture ? new double[size] : [];
        var n = 0;
        var hasLimits = false;
        for (var i = 0; i < Count; i++)
        {
            var idx = (start + i) % Capacity;
            if (axis.IsElapsed && _elapsed[idx] < minElapsed)
            {
                continue;
            }

            if (_intervals[idx] is { } interval)
            {
                foreach (var (x, y) in CaptureTrace.Interval(interval.Start, interval.End, _values[idx], interval.Maximum))
                    AddPoint(x, y, idx, firstOrdinal + i);
            }
            else
            {
                var x = axis.Kind switch
                {
                    PlotAxisKind.Elapsed => _elapsed[idx],
                    PlotAxisKind.Index => _sampleIndices[idx],
                    PlotAxisKind.Numeric => _coordinates[idx],
                    _ => firstOrdinal + i + 1,
                };
                AddPoint(x, CaptureCoordinateContract.RequiresInterval(Key.CoordinateBasis) ? double.NaN : _values[idx], idx, firstOrdinal + i);
                if (isolated) AddPoint(x, double.NaN, idx, firstOrdinal + i);
            }
        }

        void AddPoint(double x, double y, int index, long ordinal)
        {
            ordinals[n] = ordinal;
            timestamps[n] = _timestamps[index];
            xs[n] = x;
            ys[n] = y;
            if (Key.IsCapture)
            {
                lower[n] = _lower[index];
                upper[n] = _upper[index];
                hasLimits |= double.IsFinite(lower[n]) || double.IsFinite(upper[n]);
            }
            n++;
        }

        return new LiveSeriesSnapshot(
            Key,
            xs,
            ys,
            n,
            Unit,
            LimitLow,
            LimitHigh,
            LatestValue,
            LatestTimestamp,
            IsOutOfBand)
        {
            Axis = axis,
            Ordinals = ordinals,
            Timestamps = timestamps,
            WasTruncated = SamplesReceived > Count,
            PointLimits = hasLimits ? new(lower[..n], upper[..n]) : null,
        };
    }
}

/// Immutable plot-ready slice of a live series.
public sealed record LiveSeriesSnapshot(
    LiveSeriesKey Key,
    double[] Xs,
    double[] Ys,
    int Length,
    string? Unit,
    double? LimitLow,
    double? LimitHigh,
    double LatestValue,
    DateTimeOffset? LatestTimestamp,
    bool IsOutOfBand)
{
    public PlotAxis Axis { get; init; }
    public bool UsesTimeAxis => Axis.IsElapsed;
    public long[] Ordinals { get; init; } = [];
    public DateTimeOffset[] Timestamps { get; init; } = [];
    public bool WasTruncated { get; init; }
    public PlotPointLimits? PointLimits { get; init; }

    public static LiveSeriesSnapshot Empty(LiveSeriesKey key, string? unit)
        => new(key, [], [], 0, unit, null, null, 0, null, false);
}

/// One selectable series in the Chart workspace toolbar.
public sealed partial class LiveSeriesItemViewModel(LiveSeriesKey key, string? unit, bool isOutOfBand) : ReactiveObject
{
    public LiveSeriesKey Key { get; } = key;
    public string DisplayName { get; } = (key.IsCapture ? key.MetricKey : key.DisplayName) + (string.IsNullOrWhiteSpace(unit) ? "" : $" ({unit})")
        + (key.CaptureRunId is { } id ? $" · {HardwareTest.Core.Text.ShortId.Display(id.ToString("D"))}" : "")
        + CaptureTrace.Caption(key.CaptureId, key.Segment);
    public string Unit { get; } = unit ?? string.Empty;
    public bool IsOutOfBand { get; } = isOutOfBand;
    [Reactive] private LiveSeriesSnapshot? _comparison;
}
