using System.Globalization;
using HardwareTest.Widgets.MeasurementPlot;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.RunTest;

/// Identifies one live timeseries by step path and metric key.
public readonly record struct LiveSeriesKey(string StepPath, string MetricKey, bool IsCapture = false, Guid? CaptureRunId = null,
    string? TraceUnit = null, string? CoordinateBasis = null)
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

/// Bounded ring buffer for one live metric (values + elapsed seconds from first sample).
public sealed class LiveSeriesBuffer(LiveSeriesKey key)
{
    public const int Capacity = 2048;

    private readonly double[] _values = new double[Capacity];
    private readonly double[] _elapsed = new double[Capacity];
    private readonly double[] _sampleIndices = new double[Capacity];
    private readonly double[] _lower = new double[Capacity];
    private readonly double[] _upper = new double[Capacity];
    private int _write;
    private DateTimeOffset? _t0;
    private bool _hasCaptureTime = true;

    public LiveSeriesKey Key { get; } = key;
    public string? Unit { get; private set; }
    public double? LimitLow { get; private set; }
    public double? LimitHigh { get; private set; }
    public double LatestValue { get; private set; }
    public DateTimeOffset? LatestTimestamp { get; private set; }
    public int Count { get; private set; }
    public bool UsesTimeAxis => !Key.IsCapture || _hasCaptureTime;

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
        int? sampleIndex = null)
    {
        _t0 ??= timestamp;
        var elapsed = elapsedMs is { } ms
            ? ms / 1000.0
            : Math.Max(0, (timestamp - _t0.Value).TotalSeconds);
        _values[_write] = value;
        _elapsed[_write] = elapsed;
        _sampleIndices[_write] = sampleIndex ?? 0;
        _lower[_write] = limitLow ?? double.NaN;
        _upper[_write] = limitHigh ?? double.NaN;
        _hasCaptureTime &= elapsedMs.HasValue;
        _write = (_write + 1) % Capacity;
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
    public LiveSeriesSnapshot Snapshot(TimeSpan? window)
    {
        if (Count == 0)
        {
            return LiveSeriesSnapshot.Empty(Key, Unit);
        }

        var start = Count == Capacity ? _write : 0;
        var coordinates = UsesTimeAxis ? _elapsed : _sampleIndices;
        var lastElapsed = coordinates[(start + Count - 1) % Capacity];
        var minElapsed = UsesTimeAxis && window is { } span ? lastElapsed - span.TotalSeconds : double.NegativeInfinity;

        var xs = new double[Count];
        var ys = new double[Count];
        var lower = Key.IsCapture ? new double[Count] : [];
        var upper = Key.IsCapture ? new double[Count] : [];
        var n = 0;
        var hasLimits = false;
        for (var i = 0; i < Count; i++)
        {
            var idx = (start + i) % Capacity;
            if (coordinates[idx] < minElapsed)
            {
                continue;
            }

            xs[n] = coordinates[idx];
            ys[n] = _values[idx];
            if (Key.IsCapture)
            {
                lower[n] = _lower[idx];
                upper[n] = _upper[idx];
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
            UsesTimeAxis = UsesTimeAxis,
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
    public bool UsesTimeAxis { get; init; } = true;
    public PlotPointLimits? PointLimits { get; init; }

    public static LiveSeriesSnapshot Empty(LiveSeriesKey key, string? unit)
        => new(key, [], [], 0, unit, null, null, 0, null, false);

    public string ValueText
    {
        get
        {
            if (Length == 0)
            {
                return "—";
            }

            var v = LatestValue.ToString("G6", CultureInfo.InvariantCulture);
            return string.IsNullOrWhiteSpace(Unit) ? v : $"{v} {Unit}";
        }
    }

    public string BandText
    {
        get
        {
            if (LimitLow is null && LimitHigh is null)
            {
                return "No limits";
            }

            var suffix = string.IsNullOrWhiteSpace(Unit) ? string.Empty : $" {Unit}";
            if (LimitLow is { } lo && LimitHigh is { } hi)
            {
                var range = $"{lo.ToString("G6", CultureInfo.InvariantCulture)}–{hi.ToString("G6", CultureInfo.InvariantCulture)}{suffix}";
                return IsOutOfBand ? $"Out of band {range}" : $"Within {range}";
            }

            if (LimitLow is { } onlyLow)
            {
                return IsOutOfBand
                    ? $"Below {onlyLow.ToString("G6", CultureInfo.InvariantCulture)}{suffix}"
                    : $"≥ {onlyLow.ToString("G6", CultureInfo.InvariantCulture)}{suffix}";
            }

            return IsOutOfBand
                ? $"Above {LimitHigh!.Value.ToString("G6", CultureInfo.InvariantCulture)}{suffix}"
                : $"≤ {LimitHigh!.Value.ToString("G6", CultureInfo.InvariantCulture)}{suffix}";
        }
    }
}

/// One selectable series in the Chart workspace toolbar.
public sealed partial class LiveSeriesItemViewModel(LiveSeriesKey key, string? unit, bool isOutOfBand) : ReactiveObject
{
    public LiveSeriesKey Key { get; } = key;
    public string DisplayName { get; } = (key.IsCapture ? key.MetricKey : key.DisplayName) + (string.IsNullOrWhiteSpace(unit) ? "" : $" ({unit})")
        + (key.CaptureRunId is { } id ? $" · {HardwareTest.Core.Text.ShortId.Display(id.ToString("D"))}" : "");
    public string Unit { get; } = unit ?? string.Empty;
    public bool IsOutOfBand { get; } = isOutOfBand;
    [Reactive] private LiveSeriesSnapshot? _comparison;
}
