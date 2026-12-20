using System.Globalization;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Text;
using HardwareTest.Features.Presentation;
using HardwareTest.Reporting.Pdf;
using HardwareTest.Widgets.MeasurementPlot;

namespace HardwareTest.Features.Results;

public partial class ResultsViewModel
{
    private IReadOnlyList<PresentationTileViewModel> _comparisonWaveforms = [];
    private TestRunRecord? _waveformComparisonRun;
    private int _waveformLoadVersion;

    public WaveformOverlayViewModel WaveformOverlay { get; } = new();

    private void ConfigureWaveformOverlay(TestRunRecord? run)
    {
        _waveformLoadVersion++;
        _comparisonWaveforms = [];
        _waveformComparisonRun = null;
        WaveformOverlay.ClearLayers();
        WaveformOverlay.SelectedReferenceRun = null;
        WaveformOverlay.ReferenceStatus = string.Empty;
        WaveformOverlay.ReferenceRuns = run is not { HasWorkerLoss: false } ? [] : _allRuns
            .Where(candidate => !candidate.HasWorkerLoss
                && candidate.Result is RunResult.Passed or RunResult.Failed
                && !string.Equals(candidate.RunId, run.RunId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.PlanId, run.PlanId, StringComparison.OrdinalIgnoreCase))
            .Select(candidate =>
            {
                var reference = run.ReferenceUses.FirstOrDefault(use =>
                    string.Equals(use.SourceRunId, candidate.RunId, StringComparison.OrdinalIgnoreCase));
                var id = ShortId.Display(candidate.RunId);
                var name = reference is null ? candidate.DutSerial ?? candidate.PlanName : $"Golden source · {reference.ReferenceName}";
                var date = candidate.StartedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
                return new WaveformReferenceRun(candidate.RunId, $"{id} · {name} · {date}", reference is not null);
            })
            .OrderByDescending(candidate => candidate.IsGoldenSource)
            .ToArray();
    }

    private async Task LoadWaveformComparisonAsync(WaveformReferenceRun? candidate)
    {
        var version = ++_waveformLoadVersion;
        _comparisonWaveforms = [];
        _waveformComparisonRun = null;
        RefreshWaveformOverlay();
        if (candidate is null || OpenedRun is not { HasWorkerLoss: false })
        {
            WaveformOverlay.ReferenceStatus = string.Empty;
            return;
        }

        WaveformOverlay.ReferenceStatus = "Loading saved captures…";
        TestRunRecord? comparison;
        try
        {
            comparison = await _runStore.LoadAsync(candidate.RunId).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            comparison = null;
        }

        var tiles = comparison is { HasWorkerLoss: false }
            ? PresentationRoleMap.BuildFromStoredSamples(comparison.Samples)
                .Where(tile => tile.IsChart && tile.IsCapture).ToArray()
            : null;
        await RunOnUiAsync(() =>
        {
            if (version != _waveformLoadVersion) return;
            if (tiles is null)
            {
                WaveformOverlay.ReferenceStatus = comparison is null
                    ? "The selected run is unavailable."
                    : "Captures from interrupted runs are for review only.";
                return;
            }

            _comparisonWaveforms = tiles;
            _waveformComparisonRun = comparison;
            RefreshWaveformOverlay();
            if (tiles.Length == 0)
            {
                WaveformOverlay.ReferenceStatus = "This run has no waveform captures.";
                return;
            }

            if (SelectedWaveform is not { } primary) return;
            var matches = WaveformOverlay.Choices.Where(choice => choice.Identity is PresentationTileViewModel tile
                && tiles.Contains(tile)
                && string.Equals(tile.StepPath, primary.StepPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(tile.MetricKey, primary.MetricKey, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 1 && WaveformOverlay.First is null) WaveformOverlay.First = matches[0];
        }).ConfigureAwait(false);
    }

    private void RefreshWaveformOverlay()
    {
        var primary = SelectedWaveform;
        WaveformOverlay.HasLimits = primary is { LimitLow: not null } or { LimitHigh: not null } or { PointLimits: not null };
        if (primary?.IsCapture != true || OpenedRun is not { HasWorkerLoss: false })
        {
            WaveformOverlay.SetSources(null, []);
            return;
        }

        var reference = WaveformOverlay.SelectedReferenceRun;
        var prefix = reference is null ? string.Empty
            : $"{(reference.IsGoldenSource ? "Golden " : string.Empty)}{ShortId.Display(reference.RunId)} · ";
        var sources = _comparisonWaveforms.Select(tile => ToLayer(tile, prefix))
            .Concat(WaveformTiles.Where(tile => tile.IsCapture).Select(tile => ToLayer(tile, string.Empty)));
        WaveformOverlay.SetSources(ToLayer(primary, string.Empty), sources);
        if (reference is not null && _comparisonWaveforms.Count > 0)
        {
            var hasCompatible = WaveformOverlay.Choices.Any(choice =>
                choice.Identity is PresentationTileViewModel tile && _comparisonWaveforms.Contains(tile));
            WaveformOverlay.ReferenceStatus = !hasCompatible ? "This run has no captures compatible with the selected trace."
                : reference.IsGoldenSource ? "Captures recorded by the golden source run." : "Captures recorded by the comparison run.";
        }
    }

    private static WaveformLayerSource ToLayer(PresentationTileViewModel tile, string prefix)
        => new(tile, prefix + tile.ChartLabel, tile.Unit, tile.UsesTimeAxis, tile.StepPath, tile.MetricKey,
            () => new(tile.Xs, tile.Ys), tile.CaptureCoordinateBasis)
        { Axis = tile.Axis };

    internal (WaveformFigure Figure, string RunId, string? DataDirectory, string? RunsDirectory)? CreateWaveformFigure(bool logX, bool shade)
    {
        if (OpenedRun is not { } run || SelectedWaveform is not { } primary) return null;

        WaveformFigurePoint[] Points(PresentationTileViewModel tile, Func<int, double?> readY)
        {
            var points = new WaveformFigurePoint[tile.YsLength];
            for (var i = 0; i < points.Length; i++)
                points[i] = new(CaptureTrace.Finite(tile.Xs[i]), CaptureTrace.Finite(readY(i)));
            return points;
        }

        WaveformFigureTrace Trace(string label, PresentationTileViewModel tile, TestRunRecord sourceRun)
        {
            var details = new List<string> { $"Run {sourceRun.RunId}", tile.StepPath, tile.MetricKey };
            if (tile.CaptureRunId is { } execution) details.Add($"Execution {execution:D}");
            if (!string.IsNullOrWhiteSpace(tile.CaptureId)) details.Add($"Capture {tile.CaptureId}");
            if (tile.CaptureSegment > 0) details.Add($"Acquisition {tile.CaptureSegment + 1}");
            if (sourceRun.ReferenceContext is { ConfigurationSha256.Length: > 0 } context)
                details.Add($"Bench configuration {context.ConfigurationSha256}");
            var first = PlotCursorReadout.FormatTimestamp(tile.Timestamps.FirstOrDefault(stamp => stamp != default));
            var last = PlotCursorReadout.FormatTimestamp(tile.Timestamps.LastOrDefault(stamp => stamp != default));
            if (first.Length > 0)
            {
                var labelStart = tile.TimestampIsHostReceipt ? "Received" : "Recorded";
                details.Add(first == last ? $"{labelStart} {first}" : $"{labelStart} {first} to {last}");
            }
            var tableEvidence = sourceRun.Events.FirstOrDefault(evt => evt.Name == "tables" && !string.IsNullOrWhiteSpace(evt.Label));
            if (tableEvidence is not null) details.Add(tableEvidence.Label!);
            return new(label, string.Join(" · ", details), Points(tile, i => tile.Ys[i]));
        }

        var traces = new List<WaveformFigureTrace> { Trace("Primary", primary, run) };
        var overlays = new[] { WaveformOverlay.First, WaveformOverlay.Second };
        for (var i = 0; i < overlays.Length; i++)
        {
            if (overlays[i]?.Identity is not PresentationTileViewModel tile) continue;
            var isComparison = _comparisonWaveforms.Contains(tile) && _waveformComparisonRun is not null;
            var label = $"Overlay {i + 1}";
            if (isComparison && WaveformOverlay.SelectedReferenceRun?.IsGoldenSource == true) label += " (golden source)";
            traces.Add(Trace(label, tile, isComparison ? _waveformComparisonRun! : run));
        }

        WaveformFigurePoint[]? Bounds(bool lower)
        {
            var points = Points(primary, i =>
            {
                if (!double.IsFinite(primary.Ys[i])) return null;
                if (primary.PointLimits is { } pointLimits) return pointLimits.At(i, lower);
                return lower ? primary.LimitLow : primary.LimitHigh;
            });
            return points.Any(point => point.Y.HasValue) ? points : null;
        }

        var xLabel = primary.Axis.Kind switch
        {
            PlotAxisKind.Elapsed => "Elapsed time",
            PlotAxisKind.Index => "Sample index",
            PlotAxisKind.Order => "Acquisition row",
            _ => primary.Axis.NumericLabel,
        };
        var figure = new WaveformFigure(primary.ChartSourceLabel, xLabel, primary.Axis.IsElapsed ? "s" : primary.Axis.Unit,
            primary.Unit, primary.CaptureCoordinateBasis, logX, shade, [.. traces], Bounds(true), Bounds(false));
        return (figure, run.RunId, _settings?.DataDirectory, Path.GetDirectoryName(_runStore.GetRunDirectory(run.RunId)));
    }
}
