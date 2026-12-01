using System.Globalization;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Text;
using HardwareTest.Features.Presentation;

namespace HardwareTest.Features.Results;

public partial class ResultsViewModel
{
    private IReadOnlyList<PresentationTileViewModel> _comparisonWaveforms = [];
    private int _waveformLoadVersion;

    public WaveformOverlayViewModel WaveformOverlay { get; } = new();

    private void ConfigureWaveformOverlay(TestRunRecord? run)
    {
        _waveformLoadVersion++;
        _comparisonWaveforms = [];
        WaveformOverlay.ClearLayers();
        WaveformOverlay.SelectedReferenceRun = null;
        WaveformOverlay.ReferenceStatus = string.Empty;
        WaveformOverlay.ReferenceRuns = run is null ? [] : _allRuns
            .Where(candidate => candidate.Result is RunResult.Passed or RunResult.Failed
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
        RefreshWaveformOverlay();
        if (candidate is null)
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

        var tiles = comparison is null ? [] : PresentationRoleMap.BuildFromStoredSamples(comparison.Samples)
            .Where(tile => tile.IsChart && tile.IsCapture).ToArray();
        await RunOnUiAsync(() =>
        {
            if (version != _waveformLoadVersion) return;
            _comparisonWaveforms = tiles;
            RefreshWaveformOverlay();
            if (comparison is null)
            {
                WaveformOverlay.ReferenceStatus = "The selected run is unavailable.";
                return;
            }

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
        if (primary?.IsCapture != true)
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
            () => new(tile.Xs, tile.Ys), tile.CaptureCoordinateBasis);
}
