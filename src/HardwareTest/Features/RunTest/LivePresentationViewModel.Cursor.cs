using HardwareTest.Features.Presentation;
using HardwareTest.Widgets.MeasurementPlot;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.RunTest;

/// Operator-placed vertical readout on the live Chart workspace.
public partial class LivePresentationViewModel
{
    public const string CursorHint = "Tap the plot or use Left and Right while the chart has focus.";
    [Reactive] private bool _hasCursor;

    /// Elapsed-seconds (or sample index) of the snapped readout, if any.
    public double? CursorX { get; private set; }
    public int? CursorIndex { get; private set; }
    private long? _cursorOrdinal;
    private double _cursorY;
    private long[] _publishedOrdinals = [];
    private DateTimeOffset[] _publishedTimestamps = [];
    [Reactive] private string _chartTimestampText = string.Empty;

    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> ClearCursorCommand { get; private set; } = null!;

    /// Snaps the toolbar to the nearest published sample at <paramref name="x"/> and pauses follow-live.
    public void PlaceCursor(double x)
    {
        if (!PlotCursorReadout.TryNearestSample(
                PlotXs.AsSpan(0, PlotYsLength),
                PlotYs.AsSpan(0, PlotYsLength),
                PlotYsLength,
                x,
                out var index,
                out _,
                out _))
        {
            return;
        }

        PlaceCursorAt(index);
    }

    public void PlaceCursorAt(int index)
    {
        if (index < 0 || index >= PlotYsLength || !double.IsFinite(PlotXs[index]) || !double.IsFinite(PlotYs[index])) return;
        CursorX = PlotXs[index];
        CursorIndex = index;
        _cursorOrdinal = _publishedOrdinals[index];
        _cursorY = PlotYs[index];
        HasCursor = true;
        FollowLive = false;
        ApplyCursorReadout(index, PlotXs[index], PlotYs[index]);
    }

    /// Restores latest-sample toolbar text, drops the readout, and resumes follow-live.
    public void ClearCursor()
    {
        if (!HasCursor && CursorX is null) return;
        ResetCursorState();
        PublishSelectedSnapshot();
    }

    private void EnsureCursorCommand() => ClearCursorCommand = ReactiveCommand.Create(ClearCursor);

    private void ResetCursorState()
    {
        var hadCursor = HasCursor || CursorX is not null;
        CursorX = null;
        CursorIndex = null;
        _cursorOrdinal = null;
        ChartTimestampText = string.Empty;
        HasCursor = false;
        if (hadCursor) FollowLive = true;
    }

    private void ResnapCursorAfterPublish(bool windowChanged)
    {
        if (_cursorOrdinal is not { } ordinal || CursorX is not { } x) return;
        var index = Array.IndexOf(_publishedOrdinals, ordinal, 0, PlotYsLength);
        // All vertices of an interval share the same acquisition-row ordinal.
        if (index >= 0)
        {
            for (var vertex = index + 1; vertex < PlotYsLength && _publishedOrdinals[vertex] == ordinal; vertex++)
            {
                if (PlotXs[vertex] == x && PlotYs[vertex] == _cursorY)
                {
                    index = vertex;
                    break;
                }
            }
        }
        if (index >= 0 && double.IsFinite(PlotXs[index]) && double.IsFinite(PlotYs[index]))
        {
            PlaceCursorAt(index);
            return;
        }

        if (windowChanged && PlotCursorReadout.TryNearestSample(PlotXs, PlotYs, PlotYsLength, x, out index, out _, out _))
        {
            PlaceCursorAt(index);
            return;
        }

        ResetCursorState();
        ChartAgeText = "Selected sample is outside the buffer";
    }

    private void ApplyCursorReadout(int index, double sampleX, double sampleY)
    {
        ChartElapsedText = PlotAxis.FormatPosition(sampleX);
        ChartEventLabel = _publishedKey?.IsCapture == true
            ? string.Empty
            : SeriesTimingChrome.FormatEventLabel(SeriesTimingChrome.LatestEventAt(Events, sampleX * 1000.0));
        var low = PlotPointLimits is { } limits ? limits.At(index, lower: true) : PlotLimitLow;
        var high = PlotPointLimits is { } upperLimits ? upperLimits.At(index, lower: false) : PlotLimitHigh;
        UpdateReadout(sampleY, low, high);
        var hostReceipt = _publishedKey?.TimestampIsHostReceipt == true;
        ChartTimestampText = (hostReceipt ? "Received " : "") + PlotCursorReadout.FormatTimestamp(_publishedTimestamps[index]);
        ChartAgeText = "Readout";
    }

    private void UpdateReadout(double value, double? low, double? high)
    {
        var unit = PlotYLabel == "Value" ? null : PlotYLabel;
        var readout = PlotCursorReadout.Inspect(value, low, high, unit);
        ChartValueText = readout.Value;
        ChartLowerText = readout.HasLimits ? $"Lower {readout.Lower}" : string.Empty;
        ChartUpperText = readout.HasLimits ? $"Upper {readout.Upper}" : string.Empty;
        ChartPointStatus = readout.Status;
        ChartBandText = PlotCursorReadout.FormatBand(value, low, high, unit);
    }

    private void ClearChartReadout()
    {
        ChartValueText = "—";
        ChartLowerText = string.Empty;
        ChartUpperText = string.Empty;
        ChartPointStatus = string.Empty;
        ChartBandText = "No limits";
    }
}
