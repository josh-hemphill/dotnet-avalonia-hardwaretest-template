using HardwareTest.Features.Presentation;
using HardwareTest.Widgets.MeasurementPlot;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.RunTest;

/// Operator-placed vertical readout on the live Chart workspace.
public partial class LivePresentationViewModel
{
    public const string CursorHint = "Tap the plot to place a readout line for an exact sample.";
    [Reactive] private bool _hasCursor;

    /// Elapsed-seconds (or sample index) of the snapped readout, if any.
    public double? CursorX { get; private set; }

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
                out var sampleX,
                out var sampleY))
        {
            return;
        }

        CursorX = sampleX;
        HasCursor = true;
        FollowLive = false;
        ApplyCursorReadout(index, sampleX, sampleY);
    }

    /// Restores latest-sample toolbar text, drops the readout, and resumes follow-live.
    public void ClearCursor()
    {
        if (!HasCursor && CursorX is null)
        {
            return;
        }

        CursorX = null;
        HasCursor = false;
        FollowLive = true;
        PublishSelectedSnapshot();
    }

    private void EnsureCursorCommand() => ClearCursorCommand = ReactiveCommand.Create(ClearCursor);

    private void ResetCursorState()
    {
        var hadCursor = HasCursor || CursorX is not null;
        CursorX = null;
        HasCursor = false;
        if (hadCursor)
        {
            FollowLive = true;
        }
    }

    private void ResnapCursorAfterPublish()
    {
        if (CursorX is not { } x)
        {
            return;
        }

        if (!PlotCursorReadout.TryNearestSample(
                PlotXs.AsSpan(0, PlotYsLength),
                PlotYs.AsSpan(0, PlotYsLength),
                PlotYsLength,
                x,
                out var index,
                out var sampleX,
                out var sampleY))
        {
            CursorX = null;
            HasCursor = false;
            FollowLive = true;
            return;
        }

        CursorX = sampleX;
        HasCursor = true;
        ApplyCursorReadout(index, sampleX, sampleY);
    }

    private void ApplyCursorReadout(int index, double sampleX, double sampleY)
    {
        ChartValueText = PlotCursorReadout.FormatValue(sampleY, PlotYLabel == "Value" ? null : PlotYLabel);
        ChartElapsedText = PlotUsesTimeAxis ? SeriesTimingChrome.FormatElapsed(sampleX * 1000.0)
            : FormattableString.Invariant($"Sample {sampleX:G}");
        ChartEventLabel = SelectedSeries?.Key.IsCapture == true
            ? string.Empty
            : SeriesTimingChrome.FormatEventLabel(SeriesTimingChrome.LatestEventAt(Events, sampleX * 1000.0));
        var low = PlotPointLimits is { } limits ? limits.At(index, lower: true) : PlotLimitLow;
        var high = PlotPointLimits is { } upperLimits ? upperLimits.At(index, lower: false) : PlotLimitHigh;
        ChartBandText = PlotCursorReadout.FormatBand(sampleY, low, high, PlotYLabel == "Value" ? null : PlotYLabel);
        ChartAgeText = "Readout";
    }
}
