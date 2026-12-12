using HardwareTest.Core.Runs;
using HardwareTest.Features.Presentation;
using HardwareTest.OpenTap.Host;

namespace HardwareTest.Features.RunTest;

/// Routes incoming measurements and manages the bounded live series buffers.
public partial class LivePresentationViewModel
{
    public const int MaximumLiveSeries = 8;
    private const int MaximumLiveCaptureSeries = 96;

    private readonly Dictionary<LiveSeriesKey, LiveSeriesBuffer> _series = [];
    private readonly List<LiveSeriesKey> _seriesOrder = [];
    private readonly Dictionary<LiveSeriesKey, CaptureTraceProgress> _captureSequences = [];
    private readonly Dictionary<(string Step, string Metric, Guid Execution, string Capture), LiveSeriesKey?> _captureShapes = [];
    private readonly HashSet<LiveSeriesKey> _outOfOrderCaptures = [];

    /// Routes one sample to the plot buffer or gauge tiles. Returns true when it buffered a plot sample.
    public bool ApplySample(
        MeasurementSampleEvent sample,
        string? sampleStepPath,
        string? fallbackStepPath,
        HierarchyStepViewModel? selectedStep)
    {
        var plotted = AppendPlotSample(sample, sampleStepPath ?? fallbackStepPath);

        if (PresentationRoleMap.IsRunGaugeSample(sample))
        {
            _ = PresentationRoleMap.UpsertRunGauge(_gaugeTiles, sample, sampleStepPath ?? fallbackStepPath);
            RefreshPresentationTiles(selectedStep?.Path);
        }

        RefreshChrome(selectedStep);
        return plotted;
    }

    public bool ApplyCaptureSamples(
        IReadOnlyList<MeasurementSampleEvent> samples, HierarchyStepViewModel? selectedStep)
    {
        var plotted = false;
        foreach (var sample in samples)
        {
            plotted |= AppendPlotSample(sample, sample.StepPath);
        }

        if (plotted) RefreshChrome(selectedStep);
        return plotted;
    }

    private bool AppendPlotSample(MeasurementSampleEvent sample, string? stepPath)
    {
        if (!PresentationRoleMap.IsTimeseriesPlotSample(sample))
        {
            return false;
        }

        var capture = sample.IsCapture || CaptureTrace.HasCaptureCoordinates(sample.SampleIndex, sample.CaptureId, sample.CaptureCoordinateBasis,
            sample.CaptureCoordinate, sample.CaptureCoordinateUnit);
        var unit = !capture && string.IsNullOrEmpty(sample.Unit) ? null : sample.Unit;
        var key = new LiveSeriesKey(stepPath ?? string.Empty, sample.EffectiveMetricKey, capture,
            capture ? sample.StepRunId : null, unit, capture ? CaptureCoordinateContract.GroupingBasis(sample.CaptureCoordinateBasis) : null,
            capture ? sample.CaptureId : null, capture ? sample.CaptureCoordinateUnit : null, TimestampIsHostReceipt: sample.TimestampIsHostReceipt);
        var compatible = CaptureCoordinateContract.MatchesDomain(key.CoordinateUnit, key.CoordinateBasis);
        if (capture && key.CaptureRunId is { } execution && !string.IsNullOrWhiteSpace(key.CaptureId))
        {
            var identity = (key.StepPath, key.MetricKey, execution, key.CaptureId);
            if (_captureShapes.TryGetValue(identity, out var earlier))
            {
                if (earlier is not { } shape) return false;
                if (shape.TraceUnit != key.TraceUnit || shape.CoordinateBasis != key.CoordinateBasis
                    || shape.CoordinateUnit != key.CoordinateUnit || !compatible)
                {
                    // A later chunk can expose an incoherent publication. Withdraw its prior points.
                    _captureShapes[identity] = null;
                    _ = _series.Remove(shape);
                    return _seriesOrder.Remove(shape);
                }
                key = shape;
            }
            else
            {
                _captureShapes.Add(identity, compatible ? key : null);
            }
        }
        if (!compatible) return false;
        if (capture && string.IsNullOrWhiteSpace(key.CaptureId))
        {
            _ = _captureSequences.TryGetValue(key, out var sequence);
            key = key with { Segment = sequence.Observe(sample.ElapsedMs, sample.SampleIndex) };
            _captureSequences[key with { Segment = 0 }] = sequence;
        }
        else if (!capture)
        {
            var inferred = new LiveSeriesKey(key.StepPath, key.MetricKey, true, sample.StepRunId, sample.Unit);
            if (_captureSequences.TryGetValue(inferred, out var sequence))
            {
                sequence.MarkAmbiguousRow();
                _captureSequences[inferred] = sequence;
            }
        }

        if (_outOfOrderCaptures.Contains(key)) return false;
        if (CaptureCoordinateContract.RequiresIncreasingFrequency(key.CoordinateUnit, key.CoordinateBasis)
            && CaptureTrace.Finite(sample.CaptureCoordinate) is { } hz
            && _series.TryGetValue(key, out var previous) && previous.LatestCoordinate is { } last && hz <= last)
        {
            _ = _outOfOrderCaptures.Add(key);
            _ = _series.Remove(key);
            return _seriesOrder.Remove(key);
        }

        var buffer = GetOrCreateSeries(key);
        (double Start, double End, double? Maximum)? interval = CaptureCoordinateContract.TryGetDisplayInterval(key.CoordinateBasis,
            sample.CaptureCoordinate, sample.CaptureIntervalStart, sample.CaptureCoordinateEnd, sample.Value, sample.CaptureMaximum, out var bounds)
            ? bounds : null;
        buffer.Append(sample.Value, sample.Timestamp, sample.LimitLow, sample.LimitHigh, sample.Unit,
            sample.ElapsedMs, sample.SampleIndex, sample.CaptureCoordinate, interval);
        return true;
    }

    private LiveSeriesBuffer GetOrCreateSeries(LiveSeriesKey key)
    {
        if (_series.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var budget = key.IsCapture ? MaximumLiveCaptureSeries : MaximumLiveSeries;
        if (_seriesOrder.Count(candidate => candidate.IsCapture == key.IsCapture) >= budget)
        {
            LiveSeriesKey? drop = null;
            foreach (var candidate in _seriesOrder)
            {
                if (candidate.IsCapture != key.IsCapture || (_manualSeries is { } keep && keep.Equals(candidate)))
                {
                    continue;
                }

                drop = candidate;
                break;
            }

            if (drop is { } dropped && _series.ContainsKey(dropped))
            {
                var inferred = dropped with { Segment = 0 };
                if (_captureSequences.TryGetValue(inferred, out var sequence) && sequence.Segment == dropped.Segment)
                {
                    if (_seriesOrder.Any(candidate => candidate != dropped && candidate with { Segment = 0 } == inferred))
                    {
                        sequence.MarkAmbiguousRow();
                        _captureSequences[inferred] = sequence;
                    }
                    else
                    {
                        _ = _captureSequences.Remove(inferred);
                    }
                }
                _ = _series.Remove(dropped);
                _ = _seriesOrder.Remove(dropped);
            }
        }

        var created = new LiveSeriesBuffer(key);
        _series[key] = created;
        _seriesOrder.Add(key);
        return created;
    }
}
