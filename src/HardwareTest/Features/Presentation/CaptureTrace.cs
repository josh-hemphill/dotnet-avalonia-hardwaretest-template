using HardwareTest.Core.Runs;
using HardwareTest.Widgets.MeasurementPlot;

namespace HardwareTest.Features.Presentation;

/// Resolves capture membership and axis choice independently of the renderer.
internal static class CaptureTrace
{
    public static bool HasCaptureCoordinates(int? index, string? captureId, string? basis, double? coordinate, string? coordinateUnit)
        => index.HasValue || !string.IsNullOrWhiteSpace(captureId) || !string.IsNullOrWhiteSpace(basis)
            || coordinate.HasValue || !string.IsNullOrWhiteSpace(coordinateUnit);

    public static double? Finite(double? value) => value is { } number && double.IsFinite(number) ? number : null;

    public static string Caption(string? captureId, int segment)
    {
        if (!string.IsNullOrWhiteSpace(captureId))
            return $" · Capture {(Guid.TryParse(captureId, out _) ? HardwareTest.Core.Text.ShortId.Display(captureId) : captureId)}";
        return segment > 0 ? $" · Acquisition {segment + 1}" : string.Empty;
    }

    public static PlotAxis Axis(bool hasCoordinate, bool hasElapsed, bool hasIndices, string? coordinateUnit, string? basis)
    {
        if (hasCoordinate && !string.IsNullOrWhiteSpace(coordinateUnit))
        {
            var label = CaptureCoordinateContract.IsFrequencyUnit(coordinateUnit) && !CaptureCoordinateContract.IsFrequencyAxis(coordinateUnit, basis)
                ? "Coordinate" : null;
            if (coordinateUnit == "s")
            {
                if (CaptureCoordinateContract.IsNominalSweepTime(basis))
                {
                    label = "Nominal sweep position";
                }
                else if (CaptureCoordinateContract.IsWaveformSamples(basis) || CaptureCoordinateContract.RequiresInterval(basis))
                {
                    label = "Acquisition time";
                }
            }
            return new(PlotAxisKind.Numeric, coordinateUnit) { CoordinateLabel = label };
        }
        if (hasElapsed) return new(PlotAxisKind.Elapsed);
        return new(hasIndices ? PlotAxisKind.Index : PlotAxisKind.Order);
    }

    public static bool DrawIsolated(string? basis)
        => CaptureCoordinateContract.IsPeakBins(basis) || CaptureCoordinateContract.IsNominalSweepTime(basis);

    // Each envelope rectangle or peak bin is a separate path. The gap prevents
    // interpolation of extrema or conversion of bins into a point-sampled trace.
    public static (double X, double Y)[] Interval(double start, double end, double minimum, double? maximum)
        => maximum is { } high
            ? [(start, minimum), (end, minimum), (end, high), (start, high), (start, minimum), (end, double.NaN)]
            : [(start, minimum), (end, minimum), (end, double.NaN)];

    public static double X(PlotAxis axis, double? coordinate, double? elapsedMs, int? index, long order)
        => axis.Kind switch
        {
            PlotAxisKind.Numeric => Finite(coordinate) ?? double.NaN,
            PlotAxisKind.Elapsed => (Finite(elapsedMs) ?? double.NaN) / 1000,
            PlotAxisKind.Index => index ?? double.NaN,
            _ => order,
        };
}

/// Tracks resets in source order when the producer has supplied no acquisition ID.
internal struct CaptureTraceProgress
{
    private double? _elapsed;
    private int? _index;
    private bool _ambiguousRow;
    public int Segment { get; private set; }

    public void MarkAmbiguousRow() => _ambiguousRow = true;

    public int Observe(double? elapsedMs, int? index)
    {
        elapsedMs = CaptureTrace.Finite(elapsedMs);
        if (_ambiguousRow || elapsedMs < _elapsed || index < _index)
        {
            Segment++;
            _elapsed = null;
            _index = null;
            _ambiguousRow = false;
        }
        _elapsed = elapsedMs ?? _elapsed;
        _index = index ?? _index;
        return Segment;
    }
}
