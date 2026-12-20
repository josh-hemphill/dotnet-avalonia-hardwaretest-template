using System.Collections.ObjectModel;
using HardwareTest.Features.Presentation;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.Results;

public partial class ResultsViewModel
{
    private PresentationTileViewModel[] _gauges = [];

    public ResultsPager GaugePager => field ??= new("gauges", 12, ShowGaugePage);
    public ObservableCollection<PresentationTileViewModel> MeasurementTiles { get; } = [];
    [Reactive] private bool _hasMeasurementTiles;
    [Reactive] private string _gaugeSummary = string.Empty;

    private void ResetGauges()
    {
        _gauges = [.. PresentationTiles.Where(tile => tile.IsGauge)];
        HasMeasurementTiles = _gauges.Length > 0;
        GaugePager.Reset(_gauges.Length);
    }

    private void ShowGaugePage(ResultsPager page)
    {
        MeasurementTiles.Clear();
        foreach (var tile in _gauges.Skip(page.Offset).Take(page.PageSize))
            MeasurementTiles.Add(tile);

        GaugeSummary = page.Describe("gauge", "gauges");
    }
}
