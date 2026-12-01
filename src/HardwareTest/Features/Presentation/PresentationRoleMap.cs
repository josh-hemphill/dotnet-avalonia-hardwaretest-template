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
        => TryMapRole(sample.DisplayRole) is PresentationTileKind.Scalar or PresentationTileKind.Passband;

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
            && string.Equals(t.StepPath, path, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            existing = new PresentationTileViewModel(key, kind, sample.DisplayRole, sample.Unit, path);
            tiles.Add(existing);
        }
        else
        {
            existing.StepPath = path;
        }

        existing.Apply(sample.Value, sample.LimitLow, sample.LimitHigh);
        return existing;
    }

    /// Builds Results tiles from stored samples grouped by EffectiveMetricKey.
    public static IReadOnlyList<PresentationTileViewModel> BuildFromStoredSamples(
        IEnumerable<StoredSample> samples)
    {
        var groups = samples
            .GroupBy(s => s.StepPath ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .SelectMany(step => step.GroupBy(s => s.EffectiveMetricKey, StringComparer.OrdinalIgnoreCase))
            .SelectMany(metric => metric.GroupBy(s => (Capture: s.SampleIndex.HasValue,
                Execution: s.SampleIndex.HasValue ? s.StepRunId : null, s.Unit, s.CaptureCoordinateBasis)))
            .ToArray();

        var tiles = new List<PresentationTileViewModel>();
        foreach (var group in groups)
        {
            var ordered = group
                .OrderBy(s => s.SampleIndex ?? s.IterationIndex ?? int.MaxValue)
                .ThenBy(s => s.Timestamp)
                .ToArray();
            if (ordered.Length == 0)
            {
                continue;
            }

            var last = ordered[^1];
            var kind = TryMapRole(last.DisplayRole);
            // No role: treat multi-point as timeseries, single as text skip for widgets.
            kind ??= string.IsNullOrWhiteSpace(last.DisplayRole) && ordered.Length > 1
                ? PresentationTileKind.Timeseries
                : null;

            if (kind is null)
            {
                continue;
            }

            if (kind == PresentationTileKind.Timeseries)
            {
                ordered = [.. ordered.Where(s => double.IsFinite(s.Value)
                    && (TryMapRole(s.DisplayRole) == PresentationTileKind.Timeseries
                        || string.IsNullOrWhiteSpace(s.DisplayRole)))];
                if (ordered.Length < 2)
                {
                    continue;
                }

                last = ordered[^1];
            }

            var tile = new PresentationTileViewModel(
                last.EffectiveMetricKey,
                kind.Value,
                last.DisplayRole,
                last.Unit,
                last.StepPath)
            {
                IsCapture = group.Key.Capture,
                CaptureRunId = group.Key.Execution,
                CaptureCoordinateBasis = group.Key.CaptureCoordinateBasis,
                PointLimits = group.Key.Capture && ordered.Any(sample => sample.LimitLow.HasValue || sample.LimitHigh.HasValue)
                    ? new PlotPointLimits(
                        [.. ordered.Select(sample => sample.LimitLow ?? double.NaN)],
                        [.. ordered.Select(sample => sample.LimitHigh ?? double.NaN)])
                    : null,
            };
            tile.Apply(last.Value, last.LimitLow, last.LimitHigh);
            if (kind == PresentationTileKind.Timeseries)
            {
                var usesTimeAxis = ordered.All(s => s.ElapsedMs is { } elapsed && double.IsFinite(elapsed));
                var xs = new double[ordered.Length];
                var ys = new double[ordered.Length];
                for (var i = 0; i < ordered.Length; i++)
                {
                    ys[i] = ordered[i].Value;
                    xs[i] = usesTimeAxis ? ordered[i].ElapsedMs!.Value / 1000.0 : ordered[i].SampleIndex ?? i;
                }

                tile.SetSeries(xs, ys, usesTimeAxis);
            }

            tiles.Add(tile);
        }

        return tiles
            .OrderByDescending(t => t.IsGauge)
            .ThenBy(t => t.MetricKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
