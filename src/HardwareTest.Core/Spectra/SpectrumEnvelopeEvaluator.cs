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
            if (envelope.ScoringBasis is not (null or SpectrumEnvelope.PublishedPeakBins) || envelope.CaptureProducerStepId == Guid.Empty)
            {
                return $"Spectrum envelope '{envelope.Id}' needs a supported scoring basis and a nonempty capture producer step ID when specified.";
            }
            if (envelope.FrequencyBinding is { } binding)
            {
                if (binding.Mode is not (null or SpectrumFrequencyBinding.Offset or SpectrumFrequencyBinding.Proportional))
                    return $"Spectrum envelope '{envelope.Id}' needs frequency mode offset or proportional.";
                if (binding.Mode == SpectrumFrequencyBinding.Proportional
                    && (!(binding.AnchorHz > 0) || !(binding.Maximum > 0) || binding.Scale != 1 || (binding.ReferenceMultiplier ?? 1) != 1))
                {
                    return $"Spectrum envelope '{envelope.Id}' in proportional mode needs a positive anchor and input, with scale and reference multiplier both 1.";
                }

                if (!ValidFrequencyBinding(binding))
                    return $"Spectrum envelope '{envelope.Id}' needs a named frequency input, Hz/kHz/MHz/GHz units, finite ordered bounds, a positive finite reference multiplier, a nonnegative anchor and positive scale.";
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

    private static bool IsExpectedCapture(SpectrumEnvelope envelope, StoredSample row)
        => row.IsCapture && row.Unit == envelope.Unit
            && (envelope.CaptureProducerStepId is null || row.ProducerStepId == envelope.CaptureProducerStepId);

    internal static IEnumerable<IGrouping<(string MetricKey, string? CaptureId, Guid? StepRunId), StoredSample>> FrequencyPublications(
        IEnumerable<StoredSample> samples)
        => samples.GroupBy(row => (row.EffectiveMetricKey, row.CaptureId, row.StepRunId))
            .Where(group => group.Any(CaptureCoordinateContract.IsFrequencyEvidence));

    public static SpectrumEnvelopeResult Evaluate(SpectrumEnvelope envelope, IReadOnlyList<StoredSample> samples,
        IReadOnlyDictionary<string, System.Text.Json.JsonElement>? sessionFields)
    {
        if (DeclarationError([envelope]) is { } error) throw new InvalidDataException(error);
        (SpectrumResolvedFrequency? Resolved, string? Error) resolution = default;
        var candidates = samples.Where(row => row.EffectiveMetricKey == envelope.MetricKey).ToArray();
        bool Expected(StoredSample row)
        {
            return IsExpectedCapture(envelope, row);
        }
        if (candidates.Any(row => Expected(row) && CaptureCoordinateContract.IsFrequencyEvidence(row)
            && (string.IsNullOrWhiteSpace(row.CaptureId) || row.StepRunId is null)))
        {
            return Result(null, null, [], "Error", $"'{envelope.MetricKey}' contains spectrum rows without acquisition and execution identity.");
        }
        var publications = FrequencyPublications(candidates)
            .Where(group => !string.IsNullOrWhiteSpace(group.Key.CaptureId) && group.Key.StepRunId is not null && group.Any(Expected))
            .ToArray();
        if (publications.Length == 0)
            return Result(null, null, [], "Error", $"Expected a {envelope.Unit} spectrum for '{envelope.MetricKey}'.");
        if (publications.Length != 1)
            return Result(null, null, [], "Error", $"'{envelope.MetricKey}' matched multiple {envelope.Unit} spectra. Give the acceptance capture a unique channel key.");
        var capture = publications[0];
        var points = capture.ToArray();
        if (!CaptureCoordinateContract.MatchesFrequencyExtent(points))
        {
            return Result(capture.Key.CaptureId, capture.Key.StepRunId, [], "Error",
                $"'{envelope.MetricKey}' does not match the published sweep start and stop.");
        }
        resolution = ResolveFrequency(envelope, sessionFields, samples, capture.Key.CaptureId, capture.Key.StepRunId);
        if (resolution.Error is { } resolutionError)
            return Result(capture.Key.CaptureId, capture.Key.StepRunId, [], "Error", resolutionError);
        if (resolution.Resolved is { } geometry)
            envelope = envelope with { Knots = geometry.Knots, Bands = geometry.Bands };

        var previous = -1.0;
        var previousIntervalEnd = double.NegativeInfinity;
        var peak = CaptureCoordinateContract.IsPeakBins(points[0].CaptureCoordinateBasis);
        var nominal = CaptureCoordinateContract.IsNominalFrequencyPeak(points[0].CaptureCoordinateBasis);
        foreach (var point in points)
        {
            if (!point.IsCapture || point.Unit != envelope.Unit || point.CaptureCoordinateUnit != "Hz"
                || point.ProducerStepId != points[0].ProducerStepId
                || point.DisplayRole is not (null or "" or "timeseries")
                || point.InstrumentStatus is not (null or "Valid")
                || !CaptureCoordinateContract.MatchesPublication(point)
                || point.CaptureCoordinate is not { } hz || !double.IsFinite(hz) || hz < 0 || hz <= previous || !ValidAmplitude(point.Value)
                || !ValidRowSupport(point, hz, peak, nominal, ref previousIntervalEnd))
            {
                return Result(capture.Key.CaptureId, capture.Key.StepRunId, [], "Error",
                    $"'{envelope.MetricKey}' contains duplicate or incompatible spectrum rows. Check producer, units, status and coordinate support.");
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

        if (!peak && envelope.ScoringBasis == SpectrumEnvelope.PublishedPeakBins)
            return Result(capture.Key.CaptureId, capture.Key.StepRunId, [], "Error", "Published peak bin scoring needs a PeakBins capture.");
        var proportional = resolution.Resolved?.Mode == SpectrumFrequencyBinding.Proportional;
        var bands = envelope.Bands.Select(band =>
        {
            if (peak && envelope.ScoringBasis == SpectrumEnvelope.PublishedPeakBins)
                return ScorePublishedPeakBins(band, evaluated, points, proportional);
            if (band.MaximumMeanExcursionDb is not null) return ScoreInterpolated(band, envelope.Knots, points, proportional);
            return Score(band, evaluated, points, peak, proportional);
        }).ToArray();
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

    private static bool ValidRowSupport(StoredSample row, double hz, bool peak, bool nominal, ref double previousIntervalEnd)
    {
        var basis = row.CaptureCoordinateBasis;
        if (CaptureCoordinateContract.IsPeakBins(basis) != peak
            || CaptureCoordinateContract.IsNominalFrequencyPeak(basis) != nominal || row.CaptureMaximum is not null)
        {
            return false;
        }
        if (!peak)
        {
            return (string.IsNullOrEmpty(basis) || CaptureCoordinateContract.IsPointSamples(basis))
                && row.CaptureIntervalStart is null && row.CaptureCoordinateEnd is null;
        }
        if (row.CaptureCoordinateEnd is not { } end) return row.CaptureIntervalStart is null;
        var start = row.CaptureIntervalStart ?? hz;
        if (!double.IsFinite(start) || !double.IsFinite(end) || start < 0 || start >= end || hz < start || hz > end)
            return false;
        if (nominal) return start == hz;
        if (start < previousIntervalEnd) return false;
        previousIntervalEnd = end;
        return true;
    }

    private static SpectrumBandScore Score(SpectrumBand band,
        List<(double Hz, double AbsoluteDeviation, double Excursion)> points,
        StoredSample[] capture, bool peak, bool proportional)
    {
        var inside = points.Where(point => point.Hz >= band.StartHz && point.Hz <= band.EndHz).ToArray();
        if (!HasBandSpacing(band, capture, inside.Length, proportional))
        {
            return new(band.Name, inside.Length, null, null, null, "Error",
                $"{band.Name}: the capture does not meet band coverage and spacing requirements.");
        }
        var (worstHz, worstDeviation, _) = inside.MaxBy(point => point.AbsoluteDeviation);
        var excursion = inside.Max(point => point.Excursion);
        var passed = excursion == 0 && band.MaximumDeviationDb is { } limit && worstDeviation <= limit;
        var verdict = passed ? "Pass" : "Fail";
        return new(band.Name, inside.Length, worstDeviation, excursion, worstHz, verdict,
            string.Create(CultureInfo.InvariantCulture,
                $"{band.Name}: {verdict}, {worstDeviation:G6} dB deviation at {worstHz:G9} Hz, {excursion:G6} dB outside envelope.{(peak ? " Published peaks at nominal frequencies." : "")}"));
    }
}
