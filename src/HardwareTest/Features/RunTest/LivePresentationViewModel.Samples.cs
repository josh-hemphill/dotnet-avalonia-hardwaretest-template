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
        var key = new LiveSeriesKey(stepPath ?? string.Empty, sample.EffectiveMetricKey, capture,
            capture ? sample.StepRunId : null, capture ? sample.Unit : null, capture ? sample.CaptureCoordinateBasis : null,
            capture ? sample.CaptureId : null, capture ? sample.CaptureCoordinateUnit : null);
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

        var buffer = GetOrCreateSeries(key);
        if (sample.CaptureIntervalStart is { } start && sample.CaptureCoordinateEnd is { } end)
        {
            foreach (var (x, y) in CaptureTrace.Interval(start, end, sample.Value, sample.CaptureMaximum))
                buffer.Append(y, sample.Timestamp, null, null, sample.Unit, sampleIndex: sample.SampleIndex, coordinate: x);
        }
        else
        {
            buffer.Append(sample.Value, sample.Timestamp, sample.LimitLow, sample.LimitHigh, sample.Unit,
                sample.ElapsedMs, sample.SampleIndex, sample.CaptureCoordinate);
        }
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
