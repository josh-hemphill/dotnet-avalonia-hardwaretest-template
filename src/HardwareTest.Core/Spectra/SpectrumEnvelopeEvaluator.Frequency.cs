using System.Text.Json;
using HardwareTest.Core.Runs;

namespace HardwareTest.Core.Spectra;

public static partial class SpectrumEnvelopeEvaluator
{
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

        var referenceHz = value * UnitScale(binding.Unit);
        var anchor = referenceHz * (binding.ReferenceMultiplier ?? 1);
        double Resolve(double hz)
        {
            return anchor + ((hz - binding.AnchorHz) * binding.Scale);
        }
        var knots = envelope.Knots.Select(knot => knot with { Hz = Resolve(knot.Hz) }).ToArray();
        var bands = envelope.Bands.Select(band => band with { StartHz = Resolve(band.StartHz), EndHz = Resolve(band.EndHz) }).ToArray();
        if (!ValidKnots(knots) || !ValidBands(bands, knots))
            return (null, $"Envelope '{envelope.Id}' resolved to invalid or unordered frequencies.");

        return (new(value, referenceHz, source?.StepRunId, source?.LoopRunId, source?.Timestamp, knots, bands, source?.IterationIndex), null);
    }
}
