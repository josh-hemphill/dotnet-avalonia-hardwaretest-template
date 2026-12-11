using HardwareTest.Core.Runs;

namespace HardwareTest.Widgets.MeasurementPlot;

public enum PlotAxisKind
{
    Elapsed,
    Index,
    Order,
    Numeric,
}

public readonly record struct PlotAxis(PlotAxisKind Kind, string? Unit = null)
{
    public string? CoordinateLabel { get; init; }
    public string NumericLabel => CoordinateLabel ?? (CaptureCoordinateContract.IsFrequencyUnit(Unit) ? "Frequency" : "Coordinate");
    public bool IsElapsed => Kind == PlotAxisKind.Elapsed;
    public bool IsComparable => Kind != PlotAxisKind.Order;

    public string FormatPosition(double x) => Kind switch
    {
        PlotAxisKind.Elapsed => PlotCursorReadout.FormatElapsedSeconds(x),
        PlotAxisKind.Order => $"Acquisition row {PlotCursorReadout.FormatValue(x, null)}",
        PlotAxisKind.Numeric => PlotCursorReadout.FormatValue(x, Unit),
        _ => $"Sample {PlotCursorReadout.FormatValue(x, null)}",
    };
}
