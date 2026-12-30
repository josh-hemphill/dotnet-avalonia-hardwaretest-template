using System.Globalization;
using System.Numerics;
using System.Text.Json;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;

namespace HardwareTest.Core.Spectra;

public static partial class SpectrumEnvelopeEvaluator
{
    internal static void RequireConsistentFrequencyEvidence(TestRunRecord run)
    {
        if (run.SchemaVersion > SchemaVersions.TestRunRecord) return; // Future evidence is read-only.
        var uses = run.SpectrumEnvelopes ?? [];
        var results = run.SpectrumEnvelopeResults ?? [];
        if (!uses.Any(use => use?.Envelope?.FrequencyBinding?.Mode is not null)
            && !results.Any(result => result?.ResolvedFrequency?.Mode is not null))
        {
            return;
        }

        if (run.SchemaVersion <= SchemaVersions.PreFrequencyModeTestRunRecord)
            throw new InvalidDataException("Explicit spectrum frequency modes require run schema 10 or later.");

        var declarations = new Dictionary<(string Id, int Revision), SpectrumEnvelope>();
        foreach (var use in uses)
        {
            if (use?.Envelope?.FrequencyBinding?.Mode is null) continue;
            var envelope = use.Envelope;
            if (DeclarationError([envelope]) is { } error) throw new InvalidDataException(error);
            if (!declarations.TryAdd((envelope.Id, envelope.Revision), envelope))
                throw new InvalidDataException("Duplicate spectrum frequency declaration.");
        }
        foreach (var result in results)
        {
            if (result is null) throw new InvalidDataException("Missing spectrum acceptance result.");
            var resolved = result.ResolvedFrequency;
            _ = declarations.TryGetValue((result.EnvelopeId, result.Revision), out var envelope);
            if (envelope is null && resolved?.Mode is null) continue;
            if (resolved is null && result.Verdict == "Error") continue; // Resolution itself can fail.
            if (envelope is null || resolved is null || resolved.Mode != envelope.FrequencyBinding!.Mode
                || result.MetricKey != envelope.MetricKey || result.Unit != envelope.Unit)
            {
                throw new InvalidDataException("The resolved spectrum mode does not match the frozen envelope revision.");
            }

            // Recomputing the geometry alone cannot show that the referenced capture still exists.
            if (string.IsNullOrWhiteSpace(result.CaptureId) || result.StepRunId is null || run.Samples is null
                || !run.Samples.Any(row => row is not null && row.CaptureId == result.CaptureId
                    && row.StepRunId == result.StepRunId && row.EffectiveMetricKey == envelope.MetricKey
                    && IsExpectedCapture(envelope, row)))
            {
                throw new InvalidDataException("The spectrum result has no matching capture in this run.");
            }

            var (expected, _) = ResolveFrequency(envelope, run.SessionFields, run.Samples, result.CaptureId, result.StepRunId);
            if (expected is null || resolved.InputValue != expected.InputValue
                || resolved.SourceStepRunId != expected.SourceStepRunId || resolved.SourceLoopRunId != expected.SourceLoopRunId
                || resolved.SourceIterationIndex != expected.SourceIterationIndex || resolved.SourceTimestamp != expected.SourceTimestamp
                || !SameGeometry(expected, resolved))
            {
                throw new InvalidDataException("The resolved spectrum geometry does not match the frozen input and envelope.");
            }
        }

        // Interrupted, failed and unevaluated runs can lack an outcome. A pass depends on every one.
        if (run.Result != RunResult.Passed) return;
        foreach (var (id, revision) in declarations.Keys)
        {
            var outcomes = results.Where(result => result.EnvelopeId == id && result.Revision == revision).Take(2).ToArray();
            if (outcomes is not [{ Verdict: "Pass", ResolvedFrequency: not null }])
                throw new InvalidDataException($"A passing run requires one passing result for spectrum envelope '{id}' revision {revision}.");
        }
    }

    // Runs saved by an earlier build resolved the same positions with other rounding. That build
    // also refused limits that were out of order or outside the knots, however small the difference.
    private static bool SameGeometry(SpectrumResolvedFrequency expected, SpectrumResolvedFrequency saved)
    {
        static bool Near(double left, double right)
        {
            return left == right || (double.IsFinite(right) && Math.Abs(left - right) <= Math.Max(Math.Abs(left), Math.Abs(right)) * 1e-15);
        }
        return saved.Knots is not null && saved.Bands is not null && Near(expected.ReferenceHz, saved.ReferenceHz)
            && expected.Knots.Length == saved.Knots.Length && expected.Bands.Length == saved.Bands.Length
            && expected.Knots.Zip(saved.Knots).All(pair => pair.Second is { } knot && Near(pair.First.Hz, knot.Hz)
                && pair.First == knot with { Hz = pair.First.Hz })
            && ValidKnots(saved.Knots) && ValidBands(saved.Bands, saved.Knots)
            && expected.Bands.Zip(saved.Bands).All(pair => pair.Second is { } band && Near(pair.First.StartHz, band.StartHz)
                && Near(pair.First.EndHz, band.EndHz) && Near(pair.First.MaximumGapHz, band.MaximumGapHz)
                && pair.First == band with { StartHz = pair.First.StartHz, EndHz = pair.First.EndHz, MaximumGapHz = pair.First.MaximumGapHz })
            && (expected.Mode != SpectrumFrequencyBinding.Proportional || SamePositionOrder(expected, saved));
    }

    // Rounding can move a position, but cannot split a shared position or collapse two
    // distinct ones. Both lists are ordered, so visit each knot only once across all edges.
    private static bool SamePositionOrder(SpectrumResolvedFrequency expected, SpectrumResolvedFrequency saved)
    {
        var knot = 0;
        bool SameEdge(double edge, double recorded)
        {
            while (expected.Knots[knot].Hz < edge) knot++;
            return expected.Knots[knot].Hz == edge
                ? saved.Knots[knot].Hz == recorded
                : saved.Knots[knot - 1].Hz < recorded && recorded < saved.Knots[knot].Hz;
        }

        for (var i = 0; i < expected.Bands.Length; i++)
        {
            var band = expected.Bands[i];
            var prior = saved.Bands[i];
            if (!SameEdge(band.StartHz, prior.StartHz) || !SameEdge(band.EndHz, prior.EndHz)) return false;
            if (i > 0 && (expected.Bands[i - 1].EndHz == band.StartHz) != (saved.Bands[i - 1].EndHz == prior.StartHz))
                return false;
        }
        return true;
    }

    private static double UnitScale(string? unit) => unit switch
    {
        "Hz" => 1,
        "kHz" => 1e3,
        "MHz" => 1e6,
        "GHz" => 1e9,
        _ => 0
    };

    private static bool ValidFrequencyBinding(SpectrumFrequencyBinding binding)
        => !string.IsNullOrWhiteSpace(binding.Key) && UnitScale(binding.Unit) > 0
            && double.IsFinite(binding.Minimum) && binding.Minimum >= 0
            && double.IsFinite(binding.Maximum * UnitScale(binding.Unit)) && binding.Maximum >= binding.Minimum
            && (binding.ReferenceMultiplier is null
                || (double.IsFinite(binding.ReferenceMultiplier.Value) && binding.ReferenceMultiplier.Value > 0))
            && double.IsFinite(binding.Maximum * UnitScale(binding.Unit) * (binding.ReferenceMultiplier ?? 1))
            && double.IsFinite(binding.AnchorHz) && binding.AnchorHz >= 0
            && double.IsFinite(binding.Scale) && binding.Scale > 0 && binding.ProducerStepId != Guid.Empty;

    public static string? SessionFrequencyError(SpectrumEnvelope envelope, IReadOnlyDictionary<string, JsonElement>? fields)
    {
        if (envelope.FrequencyBinding is not { ProducerStepId: null }) return null;
        if (DeclarationError([envelope]) is { } error) return error;

        return ResolveFrequency(envelope, fields, [], null, null).Error;
    }

    public static SpectrumResolvedFrequency PreviewFrequency(SpectrumEnvelope envelope, double value)
    {
        if (DeclarationError([envelope]) is { } error) throw new InvalidDataException(error);
        if (envelope.FrequencyBinding is not { } binding)
            throw new InvalidDataException("Add a frequency input before previewing resolved frequencies.");
        var (resolved, failure) = Transform(envelope, binding, value, null);
        return resolved ?? throw new InvalidDataException(failure);
    }

    private static (SpectrumResolvedFrequency? Resolved, string? Error) ResolveFrequency(SpectrumEnvelope envelope,
        IReadOnlyDictionary<string, JsonElement>? fields, IReadOnlyList<StoredSample> samples, string? captureId, Guid? captureExecution)
    {
        if (envelope.FrequencyBinding is not { } binding) return default;

        double value;
        StoredSample? source = null;
        if (binding.ProducerStepId is { } producer)
        {
            // Listener order comes from this attempt. Candidate identity and count are checked
            // across the whole attempt so an unqualified repeat cannot choose a source implicitly.
            var candidates = samples.Where(row => !row.IsCapture && row.ProducerStepId == producer
                && row.EffectiveMetricKey == binding.Key).Take(2).ToArray();
            if (candidates is not [var candidate] || candidate.StepRunId is null
                || candidate.DisplayRole is not ("scalar" or "passband")
                || candidate.Unit != binding.Unit || candidate.ResultSource is not (null or "measured")
                || candidate.InstrumentStatus is not (null or "Valid") || candidate.RowVerdict is not (null or "Pass"))
            {
                return Missing();
            }

            var earlier = false;
            foreach (var row in samples)
            {
                if (row.IsCapture && row.CaptureId == captureId && row.StepRunId == captureExecution)
                {
                    if (!SameLoopOccurrence(candidate, row)
                        || (row.Timestamp != default && candidate.Timestamp != default && candidate.Timestamp > row.Timestamp))
                    {
                        return Missing();
                    }
                    break;
                }
                if (ReferenceEquals(row, candidate)) earlier = true;
            }
            if (!earlier || candidate.StepRunId == captureExecution) return Missing();
            source = candidate;
            value = candidate.Value;
        }
        else if (fields is not null && TryGetSessionNumber(fields, binding.Key, out var number))
        {
            value = number;
        }
        else
        {
            return Missing();
        }

        return Transform(envelope, binding, value, source);

        (SpectrumResolvedFrequency?, string) Missing()
        {
            return (null, $"Envelope '{envelope.Id}' requires one valid earlier '{binding.Key}' input in {binding.Unit} within its declared range.");
        }
    }

    private static bool SameLoopOccurrence(StoredSample source, StoredSample capture)
        => source.LoopRunId is null ? source.IterationIndex is null
            : source.LoopRunId == capture.LoopRunId && source.IterationIndex is > 0
                && source.IterationIndex == capture.IterationIndex;

    private static bool TryGetSessionNumber(IReadOnlyDictionary<string, JsonElement> fields, string key, out double value)
    {
        var matches = fields.Where(field => string.Equals(field.Key, key, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        value = default;
        return matches is [var entry] && entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetDouble(out value);
    }

    private static (SpectrumResolvedFrequency? Resolved, string? Error) Transform(SpectrumEnvelope envelope,
        SpectrumFrequencyBinding binding, double value, StoredSample? source)
    {
        if (!double.IsFinite(value) || value < binding.Minimum || value > binding.Maximum)
            return (null, $"The '{binding.Key}' input is outside its declared range in {binding.Unit}.");

        var proportional = binding.Mode == SpectrumFrequencyBinding.Proportional;
        var referenceHz = proportional ? Scale(value, Written(UnitScale(binding.Unit)), Written(1)) : value * UnitScale(binding.Unit);
        var ratio = proportional ? referenceHz / binding.AnchorHz : 1;
        if (proportional && (referenceHz <= 0 || !double.IsFinite(referenceHz) || !double.IsNormal(ratio)))
            return (null, $"The '{binding.Key}' input must give a positive finite reference in Hz and a representable ratio.");

        // Two distinct physical positions must never become the same double, even across
        // different bands or between a band edge and a knot. A real DC position is valid.
        Dictionary<double, double>? positions = proportional ? new() : null;
        var (reference, anchor) = proportional ? (Written(referenceHz), Written(binding.AnchorHz)) : default;
        double Resolve(double hz)
        {
            if (positions is null)
                return (referenceHz * (binding.ReferenceMultiplier ?? 1)) + ((hz - binding.AnchorHz) * binding.Scale);
            var result = Scale(hz, reference, anchor);
            if ((hz != 0 && !double.IsNormal(result)) || (positions.TryGetValue(result, out var prior) && prior != hz))
                return double.NaN;
            positions[result] = hz;
            return result;
        }
        var knots = envelope.Knots.Select(knot => knot with { Hz = Resolve(knot.Hz) }).ToArray();
        var bands = envelope.Bands.Select(band => band with
        {
            StartHz = Resolve(band.StartHz),
            EndHz = Resolve(band.EndHz),
            MaximumGapHz = proportional ? ScaleGap(band.MaximumGapHz, reference, anchor) : band.MaximumGapHz,
        }).ToArray();
        if (!ValidKnots(knots) || !ValidBands(bands, knots))
            return (null, $"Envelope '{envelope.Id}' resolved to invalid or unordered frequencies.");

        return (new(value, referenceHz, source?.StepRunId, source?.LoopRunId, source?.Timestamp, knots, bands, source?.IterationIndex)
        { Mode = binding.Mode }, null);
    }

    private static double ScaleGap(double gap, (BigInteger, int) reference, (BigInteger, int) anchor)
    {
        var scaled = Scale(gap, reference, anchor);
        return double.IsNormal(scaled) ? scaled : double.NaN;
    }

    private const int ScaleDecimals = 60;
    private static readonly BigInteger ScalePrecision = BigInteger.Pow(10, ScaleDecimals);

    // Binary steps such as 110 / 100 * 100 or 1.001 * 1000 end just beside the exact result,
    // and a limit placed there skips a reading on it. Calculate with the numbers as written
    // and round once. Results outside the range of a double become zero or infinity.
    private static double Scale(double value, (BigInteger Digits, int Exponent) multiplier, (BigInteger Digits, int Exponent) divisor)
    {
        var (left, leftExponent) = Written(value);
        var digits = BigInteger.DivRem(left * multiplier.Digits * ScalePrecision, divisor.Digits, out var rest);
        // A last digit of 1 keeps a longer fraction from looking like an exact half.
        var exponent = leftExponent + multiplier.Exponent - divisor.Exponent - ScaleDecimals - 1;
        return double.Parse(string.Create(CultureInfo.InvariantCulture, $"{digits}{(rest.IsZero ? 0 : 1)}E{exponent}"), CultureInfo.InvariantCulture);
    }

    // The scaled gap is often a fraction, and subtracting two positions in binary lands just
    // beside it. Close to the limit, compare the numbers as written.
    private static bool GapExceeds(double start, double end, double maximum, ref (BigInteger Digits, int Exponent)? limit)
    {
        if (Math.Abs(end - start - maximum) > (Math.Abs(start) + Math.Abs(end)) * 1e-15) return end - start > maximum;
        var (to, from, most) = (Written(end), Written(start), limit ??= Written(maximum));
        var smallest = Math.Min(to.Exponent, Math.Min(from.Exponent, most.Exponent));
        return Whole(to) - Whole(from) > Whole(most);

        BigInteger Whole((BigInteger Digits, int Exponent) number)
        {
            return number.Digits * BigInteger.Pow(10, number.Exponent - smallest);
        }
    }

    private static (BigInteger Digits, int Exponent) Written(double number)
    {
        var parts = number.ToString("R", CultureInfo.InvariantCulture).Split('E');
        var point = parts[0].IndexOf('.', StringComparison.Ordinal);
        var decimals = point < 0 ? 0 : parts[0].Length - point - 1;
        return (BigInteger.Parse(parts[0].Replace(".", string.Empty, StringComparison.Ordinal), CultureInfo.InvariantCulture),
            (parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0) - decimals);
    }
}
