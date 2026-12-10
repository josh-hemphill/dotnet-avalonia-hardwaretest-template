using System.Globalization;
using HardwareTest.Core.Runs;

namespace HardwareTest.Core.Spectra;

public static partial class SpectrumEnvelopeEvaluator
{
    private static (double Lower, double Golden, double Upper) InterpolateEnvelope(SpectrumKnot[] knots, int index, double hz)
    {
        var left = knots[index];
        var right = knots[index + 1];
        return (Interpolate(left.Hz, right.Hz, left.Lower, right.Lower, hz),
            Interpolate(left.Hz, right.Hz, left.Golden, right.Golden, hz),
            Interpolate(left.Hz, right.Hz, left.Upper, right.Upper, hz));
    }

    private static double Interpolate(double start, double end, double left, double right, double coordinate)
    {
        if (coordinate == start) return left;
        if (coordinate == end) return right;
        return left + ((coordinate - start) / (end - start) * (right - left));
    }

    private static SpectrumBandScore ScoreInterpolated(SpectrumBand band, SpectrumKnot[] knots, StoredSample[] points)
    {
        var count = points.Count(row => row.CaptureCoordinate >= band.StartHz && row.CaptureCoordinate <= band.EndHz);
        if (points.Any(row => row.CaptureIntervalStart is not null || row.CaptureCoordinateEnd is not null
            || row.CaptureCoordinateBasis is not ("PointSamples" or "InstrumentComponents PointSamples")
            || row.InstrumentStatus is not (null or "Valid")))
        {
            return Error("normalized excursion needs valid point samples.");
        }
        if (count < band.MinimumPoints || points[0].CaptureCoordinate > band.StartHz || points[^1].CaptureCoordinate < band.EndHz)
        {
            return Error("the capture does not meet band coverage requirements.");
        }
        for (var i = 1; i < points.Length; i++)
        {
            var start = points[i - 1].CaptureCoordinate!.Value;
            var end = points[i].CaptureCoordinate!.Value;
            if (end > band.StartHz && start < band.EndHz && end - start > band.MaximumGapHz)
                return Error("the capture does not meet band spacing requirements.");
        }

        var coordinates = points.Select(row => row.CaptureCoordinate!.Value).Concat(knots.Select(knot => knot.Hz))
            .Where(hz => hz > band.StartHz && hz < band.EndHz).Append(band.StartHz).Append(band.EndHz)
            .Distinct().Order().ToArray();
        var sample = 0;
        var knotIndex = 0;
        var prior = EvaluateAt(coordinates[0]);
        var maximumDeviation = prior.Deviation;
        var worstHz = coordinates[0];
        var maximumExcursion = Math.Max(0, Math.Max(prior.Below, prior.Above));
        var mean = 0.0;
        for (var i = 1; i < coordinates.Length; i++)
        {
            var hz = coordinates[i];
            var current = EvaluateAt(hz);
            var relativeWidth = (hz - coordinates[i - 1]) / (band.EndHz - band.StartHz);
            mean += relativeWidth * (PositiveMean(prior.Below, current.Below) + PositiveMean(prior.Above, current.Above));
            maximumExcursion = Math.Max(maximumExcursion, Math.Max(current.Below, current.Above));
            if (current.Deviation > maximumDeviation)
            {
                maximumDeviation = current.Deviation;
                worstHz = hz;
            }
            prior = current;
        }

        var passesExcursion = WithinLimit(mean, band.MaximumMeanExcursionDb!.Value)
            && (band.MaximumPeakExcursionDb is not { } peak || WithinLimit(maximumExcursion, peak));
        var threshold = string.Create(CultureInfo.InvariantCulture,
            $"Mean limit {band.MaximumMeanExcursionDb:G6} dB");
        if (band.MaximumPeakExcursionDb is { } cap)
            threshold += string.Create(CultureInfo.InvariantCulture, $", peak limit {cap:G6} dB");
        if (band.MaximumDeviationDb is { } deviation)
            threshold += string.Create(CultureInfo.InvariantCulture, $", deviation limit {deviation:G6} dB");
        var passesDeviation = band.MaximumDeviationDb is not { } limit || WithinLimit(maximumDeviation, limit);
        var verdict = passesExcursion && passesDeviation ? "Pass" : "Fail";
        return new(band.Name, count, maximumDeviation, maximumExcursion, worstHz, verdict,
            string.Create(CultureInfo.InvariantCulture,
                $"{band.Name}: {verdict}, {maximumDeviation:G6} dB deviation at {worstHz:G9} Hz, {mean:G6} dB mean and {maximumExcursion:G6} dB peak excursion. {threshold}."))
        {
            MeanLimitExcursionDb = mean
        };

        SpectrumBandScore Error(string detail)
        {
            return new(band.Name, count, null, null, null, "Error", $"{band.Name}: {detail}");
        }

        (double Deviation, double Below, double Above) EvaluateAt(double hz)
        {
            while (sample + 1 < points.Length - 1 && hz > points[sample + 1].CaptureCoordinate) sample++;
            while (knotIndex + 1 < knots.Length - 1 && hz > knots[knotIndex + 1].Hz) knotIndex++;
            var measured = Interpolate(points[sample].CaptureCoordinate!.Value, points[sample + 1].CaptureCoordinate!.Value,
                points[sample].Value, points[sample + 1].Value, hz);
            var (lower, golden, upper) = InterpolateEnvelope(knots, knotIndex, hz);
            return (Math.Abs(measured - golden), lower - measured, measured - upper);
        }
    }

    // Mean height above zero for one line segment, including the exact zero crossing.
    private static double PositiveMean(double left, double right)
    {
        if (left >= 0 && right >= 0) return (left + right) / 2;
        var positive = Math.Max(left, right);
        return positive <= 0 ? 0 : positive / (positive - Math.Min(left, right)) * positive / 2;
    }

    // Absorb floating-point accumulation error at an inclusive positive threshold.
    private static bool WithinLimit(double actual, double limit) => actual <= limit
        || (limit > 0 && (actual - limit) / limit <= 1e-12);
}
