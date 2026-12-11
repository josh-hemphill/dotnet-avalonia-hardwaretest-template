using System.Globalization;

namespace HardwareTest.Core.Runs;

/// Capture aliases emitted by HardwareTest and the supported instrument publication schemas.
public static class CaptureCoordinateContract
{
    public static bool IsFrequencyUnit(string? unit) => unit is "Hz" or "kHz" or "MHz" or "GHz";

    public static bool IsFrequencyAxis(string? unit, string? basis)
        => IsFrequencyUnit(unit) && basis is not ("Samples" or "InstrumentComponents Samples"
            or "MinMaxEnvelope" or "InstrumentComponents MinMaxEnvelope" or "InstrumentComponents NominalSweepPositions PeakBins");

    public static bool IsPointSamples(string? basis) => basis is "PointSamples" or "InstrumentComponents PointSamples";

    public static bool IsPeakBins(string? basis) => basis is "PeakBins" or "InstrumentComponents PeakBins";

    public static bool IsWaveformSamples(string? basis) => basis is "Samples" or "InstrumentComponents Samples";

    public static bool RequiresInterval(string? basis) => basis is "MinMaxEnvelope" or "InstrumentComponents MinMaxEnvelope";

    public static bool IsNominalSweepTime(string? basis) => basis == "InstrumentComponents NominalSweepPositions PeakBins";

    public static string? GroupingBasis(string? basis) => IsPointSamples(basis) ? "PointSamples" : basis;

    public static bool MatchesDomain(string? unit, string? basis)
    {
        if (IsPointSamples(basis) || IsNominalFrequencyPeak(basis)) return IsFrequencyUnit(unit);
        return basis is not ("InstrumentComponents Samples" or "InstrumentComponents MinMaxEnvelope"
            or "InstrumentComponents NominalSweepPositions PeakBins") || unit == "s";
    }

    public static bool RequiresIncreasingFrequency(string? unit, string? basis)
        => IsFrequencyUnit(unit) && (IsPointSamples(basis) || IsPeakBins(basis));

    // The SDK's frequency axis gives nominal positions. Older stored rows also have host-derived
    // endpoints. They do not establish physical interval support for these peaks.
    public static bool IsNominalFrequencyPeak(string? basis) => basis == "InstrumentComponents PeakBins";

    public static bool IsFrequencyPublication(InstrumentResultProvenance? publication)
        => publication?.Table is "InstrumentComponents.Spectrum.v1" or "InstrumentComponents.Spectrum.v2";

    public static bool IsFrequencyEvidence(StoredSample row)
        => IsFrequencyUnit(row.CaptureCoordinateUnit) || IsFrequencyPublication(row.InstrumentResult)
            || IsPointSamples(row.CaptureCoordinateBasis) || IsNominalFrequencyPeak(row.CaptureCoordinateBasis);

    public static bool MatchesPublication(StoredSample row)
    {
        if (row.InstrumentResult is not { } publication) return true;
        var basis = row.CaptureCoordinateBasis;
        if (IsFrequencyPublication(publication))
        {
            if (publication.Parameters is not { } parameters) return false;
            var unit = publication.Table == "InstrumentComponents.Spectrum.v1" ? "dBm" : parameters.GetValueOrDefault("AmplitudeUnit");
            var compatible = parameters.GetValueOrDefault("Representation") switch
            {
                "PointSamples" => IsPointSamples(basis),
                "PeakBins" => IsNominalFrequencyPeak(basis),
                _ => false
            };
            return compatible && unit is "dBm" or "dBV" && row.Unit == unit
                && row.CaptureCoordinateUnit == "Hz" && row.CaptureId == publication.PublicationId;
        }
        return publication.Table switch
        {
            "InstrumentComponents.Waveform.v1" => IsWaveformSamples(basis) && row.CaptureCoordinateUnit == "s",
            "InstrumentComponents.Envelope.v1" => RequiresInterval(basis) && row.CaptureCoordinateUnit == "s",
            "InstrumentComponents.SpectrumTime.v1" => IsNominalSweepTime(basis) && row.CaptureCoordinateUnit == "s"
                && publication.Parameters is { } time && time.GetValueOrDefault("AmplitudeUnit") == row.Unit
                && time.GetValueOrDefault("Representation") is null or "PeakBins",
            "InstrumentComponents.Quantity.v1" or "InstrumentComponents.Count.v1" or "InstrumentComponents.Boolean.v1"
                or "InstrumentComponents.Amplitude.v1" => !row.IsCapture,
            _ => true
        };
    }

    public static bool MatchesFrequencyExtent(IReadOnlyList<StoredSample> rows)
    {
        var metadata = rows.Where(row => IsFrequencyPublication(row.InstrumentResult)).Select(row => row.InstrumentResult!).ToArray();
        if (metadata.Length == 0) return true;
        var coordinates = rows.Select(row => row.CaptureCoordinate).OfType<double>().Where(double.IsFinite).ToArray();
        if (coordinates.Length == 0) return false;
        var first = coordinates.Min();
        var last = coordinates.Max();
        return metadata.All(item => item.Parameters is { } parameters
            && double.TryParse(parameters.GetValueOrDefault("StartFrequencyHz"), NumberStyles.Float, CultureInfo.InvariantCulture, out var start)
            && double.TryParse(parameters.GetValueOrDefault("StopFrequencyHz"), NumberStyles.Float, CultureInfo.InvariantCulture, out var stop)
            && start == first && stop == last);
    }

    public static bool TryGetDisplayInterval(string? basis, double? coordinate, double? start, double? end,
        double value, double? maximum, out (double Start, double End, double? Maximum) interval)
    {
        interval = default;
        if (IsNominalFrequencyPeak(basis) || IsPointSamples(basis) || IsWaveformSamples(basis)) return false;
        if (basis == "PeakBins") start ??= coordinate;
        if (start is not { } a || end is not { } b || !double.IsFinite(a) || !double.IsFinite(b) || a >= b) return false;
        var minMax = RequiresInterval(basis) || (maximum is not null && !IsPeakBins(basis) && !IsNominalSweepTime(basis));
        if (minMax && (maximum is not { } upper || !double.IsFinite(upper) || !double.IsFinite(value) || upper < value)) return false;
        interval = (a, b, minMax ? maximum : null);
        return true;
    }
}
