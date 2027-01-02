using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;
using HardwareTest.Widgets.MeasurementPlot;

namespace HardwareTest.Features.Presentation;

/// Operator wrapper around Host DisplayRole mapping plus Run/Results sample ingest.
public static class PresentationRoleMap
{
    public const string Timeseries = PresentationRoles.Timeseries;
    public const string Scalar = PresentationRoles.Scalar;
    public const string Passband = PresentationRoles.Passband;
    public const string Timing = PresentationRoles.Timing;

    public const int MaxRunGaugeTiles = 4;

    /// Resolves a known role to a tile kind; unknown roles return null (text-only degradation).
    public static PresentationTileKind? TryMapRole(string? displayRole)
        => PresentationRoles.TryMapRole(displayRole);

    /// True when the live sample should append to the chronological Run plot.
    public static bool IsTimeseriesPlotSample(MeasurementSampleEvent sample)
    {
        if (sample.IsSkipped) return false;
        var kind = TryMapRole(sample.DisplayRole);
        if (kind == PresentationTileKind.Timeseries)
        {
            return true;
        }

        // Backward-compatible Sample publishes with no DisplayRole still drive the live plot.
        return string.IsNullOrWhiteSpace(sample.DisplayRole);
    }

    /// True when the live sample should upsert a Run gauge tile (scalar/passband only).
    public static bool IsRunGaugeSample(MeasurementSampleEvent sample)
        => !sample.IsSkipped && TryMapRole(sample.DisplayRole) is PresentationTileKind.Scalar or PresentationTileKind.Passband;

    /// Creates or updates a Run gauge tile from a scalar/passband sample. Returns null when not a gauge role.
    public static PresentationTileViewModel? UpsertRunGauge(
        IList<PresentationTileViewModel> tiles,
        MeasurementSampleEvent sample,
        string? stepPath)
    {
        if (!IsRunGaugeSample(sample))
        {
            return null;
        }

        var kind = TryMapRole(sample.DisplayRole)!.Value;
        var key = sample.EffectiveMetricKey;
        var path = stepPath ?? string.Empty;
        var existing = tiles.FirstOrDefault(t =>
            string.Equals(t.MetricKey, key, StringComparison.OrdinalIgnoreCase)
            && string.Equals(t.StepPath, path, StringComparison.OrdinalIgnoreCase)
            && string.Equals(t.Unit ?? string.Empty, sample.Unit ?? string.Empty, StringComparison.Ordinal));
        if (existing is null)
        {
            existing = new PresentationTileViewModel(key, kind, sample.DisplayRole, sample.Unit, path);
            tiles.Add(existing);
        }
        else
        {
            existing.StepPath = path;
        }

        existing.Apply(sample.Value, sample.LimitLow, sample.LimitHigh, sample.InstrumentValueText);
        return existing;
    }

    /// Builds Results tiles from stored samples grouped by EffectiveMetricKey.
    public static IReadOnlyList<PresentationTileViewModel> BuildFromStoredSamples(
        IEnumerable<StoredSample> samples)
    {
        var tiles = samples.Where(sample => !sample.IsSkipped)
            .GroupBy(sample => sample.StepPath ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .SelectMany(step => step.GroupBy(sample => sample.EffectiveMetricKey, StringComparer.OrdinalIgnoreCase))
            .SelectMany(GroupByAcquisition)
            .Select(group => BuildTile(group.Key, group.Rows))
            .OfType<PresentationTileViewModel>();
        return tiles.OrderByDescending(tile => tile.IsGauge)
            .ThenBy(tile => tile.MetricKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private readonly record struct SampleStream(bool Capture, Guid? Execution, string? Unit, string? Basis,
        string? CaptureId, string? CoordinateUnit, int Segment = 0);

    private static IEnumerable<(SampleStream Key, List<StoredSample> Rows)> GroupByAcquisition(IEnumerable<StoredSample> samples)
    {
        var groups = new Dictionary<SampleStream, List<StoredSample>>();
        var sequences = new Dictionary<SampleStream, CaptureTraceProgress>();
        var identities = new Dictionary<(Guid Run, string Capture), SampleStream>();
        var conflicts = new HashSet<(Guid Run, string Capture)>();
        foreach (var sample in samples)
        {
            var capture = sample.IsCapture || CaptureTrace.HasCaptureCoordinates(sample.SampleIndex, sample.CaptureId, sample.CaptureCoordinateBasis,
                sample.CaptureCoordinate, sample.CaptureCoordinateUnit);
            var key = new SampleStream(capture, capture ? sample.StepRunId : null, sample.Unit,
                CaptureCoordinateContract.GroupingBasis(sample.CaptureCoordinateBasis), sample.CaptureId, sample.CaptureCoordinateUnit);
            if (capture && sample.StepRunId is { } execution && !string.IsNullOrWhiteSpace(sample.CaptureId))
            {
                var identity = (execution, sample.CaptureId);
                if ((!identities.TryAdd(identity, key) && identities[identity] != key) || !CaptureCoordinateContract.MatchesPublication(sample))
                    _ = conflicts.Add(identity);
            }
            if (capture && string.IsNullOrWhiteSpace(key.CaptureId))
            {
                _ = sequences.TryGetValue(key, out var sequence);
                key = key with { Segment = sequence.Observe(sample.ElapsedMs, sample.SampleIndex) };
                sequences[key with { Segment = 0 }] = sequence;
            }
            else if (!capture && IsTimeseriesOrUnknown(sample.DisplayRole))
            {
                var inferred = new SampleStream(true, sample.StepRunId, sample.Unit, null, null, null);
                if (sequences.TryGetValue(inferred, out var sequence))
                {
                    sequence.MarkAmbiguousRow();
                    sequences[inferred] = sequence;
                }
            }

            if (!groups.TryGetValue(key, out var rows))
            {
                rows = [];
                groups.Add(key, rows);
            }
            rows.Add(sample);
        }

        return groups.Where(group => group.Key.Execution is not { } run || group.Key.CaptureId is not { } id || !conflicts.Contains((run, id)))
            .Select(group => (group.Key, group.Value));
    }

    private static PresentationTileViewModel? BuildTile(SampleStream key, List<StoredSample> rows)
    {
        if (key.Capture && (!CaptureCoordinateContract.MatchesDomain(key.CoordinateUnit, key.Basis)
            || !CaptureCoordinateContract.MatchesFrequencyExtent(rows)))
        {
            return null;
        }
        var ordered = key.Capture ? rows.ToArray() : [.. rows
            .OrderBy(sample => sample.IterationIndex ?? int.MaxValue)
            .ThenBy(sample => sample.Timestamp)];
        var last = ordered[^1];
        var kind = TryMapRole(last.DisplayRole);
        if (kind is null && string.IsNullOrWhiteSpace(last.DisplayRole) && (key.Capture || ordered.Length > 1))
            kind = PresentationTileKind.Timeseries;
        if (kind is null) return null;

        if (kind == PresentationTileKind.Timeseries)
        {
            ordered = [.. ordered.Where(sample => IsTimeseriesOrUnknown(sample.DisplayRole))];
            var finiteCount = ordered.Count(sample => double.IsFinite(sample.Value));
            if (finiteCount < (key.Capture ? 1 : 2)) return null;
            last = ordered[^1];
        }

        List<(double X, double Y, StoredSample Sample)>? points = null;
        var axis = default(PlotAxis);
        if (kind == PresentationTileKind.Timeseries)
        {
            var elapsed = ordered.All(sample => CaptureTrace.Finite(sample.ElapsedMs).HasValue);
            var increasing = key.Capture && CaptureCoordinateContract.RequiresIncreasingFrequency(key.CoordinateUnit, key.Basis);
            var physical = increasing || ordered.Any(sample => CaptureTrace.Finite(sample.CaptureCoordinate).HasValue
                || CaptureCoordinateContract.TryGetDisplayInterval(key.Basis, sample.CaptureCoordinate, sample.CaptureIntervalStart,
                    sample.CaptureCoordinateEnd, sample.Value, sample.CaptureMaximum, out _));
            axis = key.Capture
                ? CaptureTrace.Axis(physical, elapsed, ordered.All(sample => sample.SampleIndex.HasValue), key.CoordinateUnit, key.Basis)
                : new PlotAxis(elapsed ? PlotAxisKind.Elapsed : PlotAxisKind.Index);
            points = new(ordered.Length);
            var lastFrequency = double.NegativeInfinity;
            for (var i = 0; i < ordered.Length; i++)
            {
                var sample = ordered[i];
                if (increasing && CaptureTrace.Finite(sample.CaptureCoordinate) is { } frequency)
                {
                    if (frequency <= lastFrequency) return null;
                    lastFrequency = frequency;
                }
                if (CaptureCoordinateContract.TryGetDisplayInterval(key.Basis, sample.CaptureCoordinate,
                    sample.CaptureIntervalStart, sample.CaptureCoordinateEnd, sample.Value, sample.CaptureMaximum, out var interval))
                {
                    points.AddRange(CaptureTrace.Interval(interval.Start, interval.End, sample.Value, interval.Maximum)
                        .Select(point => (point.X, point.Y, sample)));
                }
                else
                {
                    var x = CaptureTrace.X(axis, sample.CaptureCoordinate, sample.ElapsedMs, key.Capture ? sample.SampleIndex : i, i + 1);
                    points.Add((x, CaptureCoordinateContract.RequiresInterval(key.Basis) ? double.NaN : sample.Value, sample));
                    if (CaptureTrace.DrawIsolated(key.Basis)) points.Add((x, double.NaN, sample));
                }
            }
            if (!points.Any(point => double.IsFinite(point.X) && double.IsFinite(point.Y))) return null;
        }

        var limitRows = points?.Select(point => point.Sample) ?? ordered;
        var tile = new PresentationTileViewModel(last.EffectiveMetricKey, kind.Value, last.DisplayRole, last.Unit, last.StepPath)
        {
            IsCapture = key.Capture,
            CaptureRunId = key.Execution,
            CaptureId = key.CaptureId,
            CaptureSegment = key.Segment,
            CaptureCoordinateBasis = ordered[0].CaptureCoordinateBasis,
            TimestampIsHostReceipt = last.TimestampIsHostReceipt,
            PointLimits = key.Capture && ordered.Any(sample => sample.LimitLow.HasValue || sample.LimitHigh.HasValue)
                ? new PlotPointLimits(
                    [.. limitRows.Select(sample => sample.LimitLow ?? double.NaN)],
                    [.. limitRows.Select(sample => sample.LimitHigh ?? double.NaN)])
                : null,
        };
        tile.Apply(last.Value, last.LimitLow, last.LimitHigh, last.FormatInstrumentValue());
        if (points is not null)
        {
            tile.SetSeries([.. points.Select(point => point.X)], [.. points.Select(point => point.Y)], axis,
                [.. points.Select(point => point.Sample.Timestamp)]);
        }
        return tile;
    }

    private static bool IsTimeseriesOrUnknown(string? role)
        => string.IsNullOrWhiteSpace(role) || TryMapRole(role) == PresentationTileKind.Timeseries;
}
