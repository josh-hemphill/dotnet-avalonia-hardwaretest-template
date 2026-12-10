using System.Globalization;
using HardwareTest.Core.Runs;

namespace HardwareTest.Core.Spectra;

public static partial class SpectrumEnvelopeEvaluator
{
    public static string? DeclarationError(IReadOnlyList<SpectrumEnvelope>? envelopes)
    {
        if (envelopes is null) return null;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var metrics = new HashSet<(string, string)>();
        foreach (var envelope in envelopes)
        {
            if (envelope is null || !ValidId(envelope.Id) || !ids.Add(envelope.Id)
                || envelope.Revision < 1 || string.IsNullOrWhiteSpace(envelope.MetricKey)
                || envelope.Unit is not ("dBm" or "dBV") || !metrics.Add((envelope.MetricKey, envelope.Unit))
                || string.IsNullOrWhiteSpace(envelope.EditedBy) || envelope.EditedAt == default
                || string.IsNullOrWhiteSpace(envelope.ChangeReason))
            {
                return "Spectrum envelopes need unique IDs and metric/unit pairs, dBm or dBV, a positive revision, and editor, timestamp and reason.";
            }
            if (envelope.FrequencyBinding is { } binding && !ValidFrequencyBinding(binding))
            {
                return $"Spectrum envelope '{envelope.Id}' needs a named frequency input, Hz/kHz/MHz/GHz units, finite ordered bounds and reference multiplier, a nonnegative anchor and positive scale.";
            }
            if (envelope.Knots is not { Length: >= 2 and <= 4096 } knots || !ValidKnots(knots))
            {
                return $"Spectrum envelope '{envelope.Id}' needs strictly increasing nonnegative frequencies and finite lower ≤ golden ≤ upper values.";
            }
            if (envelope.Bands is not { Length: >= 1 and <= 64 } bands || !ValidBands(bands, knots))
            {
                return $"Spectrum envelope '{envelope.Id}' needs ordered, nonoverlapping bands within its knots, a finite gap bound and at least two points per band. Set a deviation or mean excursion limit. A peak excursion cap requires a mean excursion policy.";
            }
        }
        return null;
    }

    private static bool ValidId(string? id)
        => id is { Length: > 0 and <= 64 } && char.IsAsciiLetterOrDigit(id[0])
            && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    private static bool ValidKnots(SpectrumKnot[] knots)
    {
        var previous = -1.0;
        foreach (var knot in knots)
        {
            if (knot is null || !double.IsFinite(knot.Hz) || knot.Hz < 0 || knot.Hz <= previous
                || !ValidAmplitude(knot.Lower) || !ValidAmplitude(knot.Golden) || !ValidAmplitude(knot.Upper)
                || knot.Lower > knot.Golden || knot.Golden > knot.Upper)
            {
                return false;
            }
            previous = knot.Hz;
        }
        return true;
    }

    private static bool ValidBands(SpectrumBand[] bands, SpectrumKnot[] knots)
    {
        var previous = knots[0].Hz;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var band in bands)
        {
            if (band is null || string.IsNullOrWhiteSpace(band.Name) || !names.Add(band.Name)
                || !double.IsFinite(band.StartHz) || !double.IsFinite(band.EndHz)
                || band.StartHz < previous || band.EndHz <= band.StartHz || band.EndHz > knots[^1].Hz
                || !ValidExcursion(band.MaximumDeviationDb) || (band.MaximumDeviationDb is null && band.MaximumMeanExcursionDb is null)
                || !ValidExcursion(band.MaximumMeanExcursionDb) || !ValidExcursion(band.MaximumPeakExcursionDb)
                || (band.MaximumPeakExcursionDb is not null && band.MaximumMeanExcursionDb is null)
                || !double.IsFinite(band.MaximumGapHz) || band.MaximumGapHz <= 0 || band.MinimumPoints < 2)
            {
                return false;
            }
            previous = band.EndHz;
        }
        return true;
    }

    private static bool ValidExcursion(double? value) => value is null || (double.IsFinite(value.Value) && value >= 0);

    private static bool ValidAmplitude(double value) => double.IsFinite(value) && Math.Abs(value) <= 10_000;

    public static SpectrumEnvelopeResult Evaluate(SpectrumEnvelope envelope, IReadOnlyList<StoredSample> samples)
        => Evaluate(envelope, samples, null);

    public static SpectrumEnvelopeResult Evaluate(SpectrumEnvelope envelope, IReadOnlyList<StoredSample> samples,
        IReadOnlyDictionary<string, System.Text.Json.JsonElement>? sessionFields)
    {
        if (DeclarationError([envelope]) is { } error) throw new InvalidDataException(error);
        (SpectrumResolvedFrequency? Resolved, string? Error) resolution = default;
        var publications = samples.Where(row => row.IsCapture && row.CaptureCoordinateUnit == "Hz"
                && row.EffectiveMetricKey == envelope.MetricKey && row.Unit == envelope.Unit
                && row.CaptureId is not null && row.StepRunId is not null)
            .GroupBy(row => (row.CaptureId, row.StepRunId)).ToArray();
        if (publications.Length == 0)
            return Result(null, null, [], "Error", $"Expected a {envelope.Unit} spectrum for '{envelope.MetricKey}'.");
        if (publications.Length != 1)
            return Result(null, null, [], "Error", $"'{envelope.MetricKey}' matched multiple {envelope.Unit} spectra. Give the acceptance capture a unique channel key.");
        var capture = publications[0];
        var points = capture.OrderBy(row => row.CaptureCoordinate).ToArray();
        resolution = ResolveFrequency(envelope, sessionFields, samples, capture.Key.CaptureId, capture.Key.StepRunId);
        if (resolution.Error is { } resolutionError)
            return Result(capture.Key.CaptureId, capture.Key.StepRunId, [], "Error", resolutionError);
        if (resolution.Resolved is { } geometry)
            envelope = envelope with { Knots = geometry.Knots, Bands = geometry.Bands };

        var previous = -1.0;
        foreach (var point in points)
        {
            if (point.CaptureCoordinate is not { } hz || !double.IsFinite(hz) || hz < 0 || hz <= previous || !ValidAmplitude(point.Value))
            {
                return Result(capture.Key.CaptureId, capture.Key.StepRunId, [], "Error",
                    $"'{envelope.MetricKey}' contains duplicate or invalid spectrum points.");
            }
            previous = hz;
        }

        var evaluated = new List<(double Hz, double AbsoluteDeviation, double Excursion)>();
        var knot = 0;
        foreach (var point in points)
        {
            var hz = point.CaptureCoordinate!.Value;
            if (hz < envelope.Knots[0].Hz || hz > envelope.Knots[^1].Hz) continue;
            while (knot + 1 < envelope.Knots.Length - 1 && hz > envelope.Knots[knot + 1].Hz) knot++;
            var (lower, golden, upper) = InterpolateEnvelope(envelope.Knots, knot, hz);
            point.LimitLow = lower;
            point.LimitHigh = upper;
            var excursion = Math.Max(0, Math.Max(point.LimitLow.Value - point.Value, point.Value - point.LimitHigh.Value));
            evaluated.Add((hz, Math.Abs(point.Value - golden), excursion));
        }

        var bands = envelope.Bands.Select(band =>
            band.MaximumMeanExcursionDb is not null
                ? ScoreInterpolated(band, envelope.Knots, points)
                : Score(band, evaluated, points[0].CaptureCoordinate!.Value, previous)).ToArray();
        var verdict = bands.Any(band => band.Verdict == "Error") ? "Error" : bands.Any(band => band.Verdict == "Fail") ? "Fail" : "Pass";
        return Result(capture.Key.CaptureId, capture.Key.StepRunId, bands, verdict,
            string.Join(" ", bands.Select(band => band.Detail)));

        SpectrumEnvelopeResult Result(string? captureId, Guid? execution, IReadOnlyList<SpectrumBandScore> scores,
            string verdict, string detail)
        {
            return new(envelope.Id, envelope.Revision, envelope.MetricKey, envelope.Unit,
            captureId, execution, scores, verdict, detail)
            { ResolvedFrequency = resolution.Resolved };
        }
    }

    private static SpectrumBandScore Score(SpectrumBand band,
        List<(double Hz, double AbsoluteDeviation, double Excursion)> points,
        double firstCaptureHz, double lastCaptureHz)
    {
        var inside = points.Where(point => point.Hz >= band.StartHz && point.Hz <= band.EndHz).ToArray();
        var last = band.StartHz;
        var gap = 0.0;
        foreach (var (Hz, AbsoluteDeviation, Excursion) in inside)
        {
            gap = Math.Max(gap, Hz - last);
            last = Hz;
        }
        gap = Math.Max(gap, band.EndHz - last);
        if (firstCaptureHz > band.StartHz || lastCaptureHz < band.EndHz || inside.Length < band.MinimumPoints || gap > band.MaximumGapHz)
        {
            return new(band.Name, inside.Length, null, null, null, "Error",
                $"{band.Name}: the capture does not meet band coverage and spacing requirements.");
        }
        var worst = inside.MaxBy(point => point.AbsoluteDeviation);
        var excursion = inside.Max(point => point.Excursion);
        var passed = excursion == 0 && band.MaximumDeviationDb is { } limit && worst.AbsoluteDeviation <= limit;
        var verdict = passed ? "Pass" : "Fail";
        return new(band.Name, inside.Length, worst.AbsoluteDeviation, excursion, worst.Hz, verdict,
            string.Create(CultureInfo.InvariantCulture,
                $"{band.Name}: {verdict}, {worst.AbsoluteDeviation:G6} dB deviation at {worst.Hz:G9} Hz, {excursion:G6} dB outside envelope."));
    }
}
