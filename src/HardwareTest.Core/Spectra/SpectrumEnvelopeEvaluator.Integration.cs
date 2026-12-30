using System.Globalization;
using System.Numerics;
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

    private static SpectrumBandScore ScoreInterpolated(SpectrumBand band, SpectrumKnot[] knots, StoredSample[] points, bool proportional)
    {
        var count = points.Count(row => row.CaptureCoordinate >= band.StartHz && row.CaptureCoordinate <= band.EndHz);
        if (points.Any(row => !CaptureCoordinateContract.IsPointSamples(row.CaptureCoordinateBasis)))
        {
            return Error("interpolated excursion needs PointSamples. Use published peak bin scoring for a PeakBins statistic.");
        }
        if (!HasBandSpacing(band, points, count, proportional))
        {
            return Error("the capture does not meet band coverage and spacing requirements.");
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

        var passesExcursion = (band.MaximumMeanExcursionDb == 0 ? maximumExcursion == 0 : WithinLimit(mean, band.MaximumMeanExcursionDb!.Value))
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

    private static bool HasBandSpacing(SpectrumBand band, StoredSample[] rows, int count, bool proportional)
    {
        if (count < band.MinimumPoints || rows[0].CaptureCoordinate > band.StartHz || rows[^1].CaptureCoordinate < band.EndHz)
            return false;
        (BigInteger, int)? limit = null;
        for (var i = 1; i < rows.Length; i++)
        {
            var start = rows[i - 1].CaptureCoordinate!.Value;
            var end = rows[i].CaptureCoordinate!.Value;
            if (end > band.StartHz && start < band.EndHz
                && (proportional ? GapExceeds(start, end, band.MaximumGapHz, ref limit) : end - start > band.MaximumGapHz))
            {
                return false;
            }
        }
        return true;
    }

    private static SpectrumBandScore ScorePublishedPeakBins(SpectrumBand band,
        List<(double Hz, double AbsoluteDeviation, double Excursion)> points, StoredSample[] capture, bool proportional)
    {
        var inside = points.Where(point => point.Hz >= band.StartHz && point.Hz <= band.EndHz).ToArray();
        if (!HasBandSpacing(band, capture, inside.Length, proportional))
        {
            return new(band.Name, inside.Length, null, null, null, "Error",
                $"{band.Name}: published peaks do not bracket the band at the required nominal spacing and count.");
        }
        var (worstHz, worstDeviation, _) = inside.MaxBy(row => row.AbsoluteDeviation);
        var maximum = inside.Max(row => row.Excursion);
        var passesDeviation = band.MaximumDeviationDb is not { } deviation || worstDeviation <= deviation;
        double? mean = null;
        var passesExcursion = maximum == 0;
        if (band.MaximumMeanExcursionDb is { } meanLimit)
        {
            const int meanShift = 512;
            var width = band.EndHz - band.StartHz;
            var widthExponent = Math.ILogB(width);
            var widthMantissa = Math.ScaleB(width, -widthExponent);
            var weighted = 0d;
            for (var i = 0; i < inside.Length; i++)
            {
                var hz = inside[i].Hz;
                var excursion = Math.ScaleB(inside[i].Excursion, meanShift);
                weighted += i == 0 ? Contribution(hz - band.StartHz, excursion, half: 0)
                    : Contribution(hz - inside[i - 1].Hz, excursion, half: 1);
                weighted += i + 1 == inside.Length ? Contribution(band.EndHz - hz, excursion, half: 0)
                    : Contribution(inside[i + 1].Hz - hz, excursion, half: 1);
            }
            mean = Math.ScaleB(weighted, -meanShift);
            passesExcursion = (meanLimit == 0 ? maximum == 0 : WithinLimit(weighted, Math.ScaleB(meanLimit, meanShift)))
                && (band.MaximumPeakExcursionDb is not { } peakLimit || maximum <= peakLimit);

            double Contribution(double span, double excursion, int half)
            {
                if (span == 0 || excursion == 0) return 0;
                // Use relative distances and delay underflow until the weighted sum is complete.
                var exponent = Math.ILogB(span);
                var mantissa = Math.ScaleB(span, -exponent);
                return Math.ScaleB(mantissa / widthMantissa * excursion, exponent - widthExponent - half);
            }
        }
        var verdict = passesDeviation && passesExcursion ? "Pass" : "Fail";
        var meanDetail = mean is { } score
            ? string.Create(CultureInfo.InvariantCulture, $", {score:G6} dB weighted mean excursion") : string.Empty;
        return new(band.Name, inside.Length, worstDeviation, maximum, worstHz, verdict,
            string.Create(CultureInfo.InvariantCulture,
                $"{band.Name}: {verdict}, {worstDeviation:G6} dB deviation at nominal {worstHz:G9} Hz, {maximum:G6} dB peak excursion{meanDetail}. Published peak statistic at nominal frequencies."))
        {
            MeanLimitExcursionDb = mean
        };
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
