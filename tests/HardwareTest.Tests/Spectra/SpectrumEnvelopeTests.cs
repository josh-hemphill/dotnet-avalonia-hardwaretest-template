using HardwareTest.Core.Runs;
using HardwareTest.Core.Spectra;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Spectra;

public sealed class SpectrumEnvelopeTests
{
    private static SpectrumEnvelope Profile => new("golden", 1, "trace", "dBV", "Bench engineering",
        DateTimeOffset.UnixEpoch, "Initial fixture limits",
        [new(100, -10, -13, -7), new(120, -6, -10, -2)],
        [new("Carrier", 100, 120, 1.5, 10)]);

    private static StoredSample[] Capture()
    {
        var execution = Guid.NewGuid();
        return [Point(100, -10), Point(110, -7), Point(120, -6)];

        StoredSample Point(double hz, double value)
        {
            return new()
            {
                IsCapture = true,
                CaptureId = "sweep",
                StepRunId = execution,
                CaptureCoordinate = hz,
                CaptureCoordinateUnit = "Hz",
                MetricKey = "trace",
                Unit = "dBV",
                Value = value,
            };
        }
    }

    [Theory]
    [InlineData(-7, "Pass", 1, 0)]
    [InlineData(-6, "Fail", 2, 0)]
    [InlineData(-2, "Fail", 6, 2.5)]
    public void Scores_interpolated_limits_and_deviation_independently(double value, string verdict,
        double deviation, double excursion)
    {
        var samples = Capture();
        samples[1].Value = value;
        var outcome = SpectrumEnvelopeEvaluator.Evaluate(Profile, samples);
        Assert.Equal(verdict, outcome.Verdict);
        var band = Assert.Single(outcome.Bands);
        Assert.Equal(deviation, band.WorstDeviationDb);
        Assert.Equal(excursion, band.WorstLimitExcursionDb);
        Assert.Equal(110, band.WorstDeviationHz);
        Assert.Equal(-11.5, samples[1].LimitLow);
        Assert.Equal(-4.5, samples[1].LimitHigh);
    }

    [Fact]
    public void Evaluates_an_authored_upper_limit_exactly_at_a_knot()
    {
        var envelope = Profile with
        {
            Knots = [new(100, -101.1, -102.1, -100.1), new(120, -10.9, -11.9, -9.9)],
        };
        var samples = Capture();
        samples[0].Value = -101.1;
        samples[1].Value = -56;
        samples[2].Value = -9.9;

        var atLimit = SpectrumEnvelopeEvaluator.Evaluate(envelope, samples);
        Assert.Equal("Pass", atLimit.Verdict);
        Assert.Equal(-9.9, samples[2].LimitHigh);
        Assert.Equal(0, Assert.Single(atLimit.Bands).WorstLimitExcursionDb);

        samples[2].Value = Math.BitIncrement(-9.9);
        Assert.Equal("Fail", SpectrumEnvelopeEvaluator.Evaluate(envelope, samples).Verdict);
    }

    [Fact]
    public void Insufficient_coverage_wrong_unit_and_ambiguous_capture_return_errors()
    {
        var samples = Capture();
        var incomplete = SpectrumEnvelopeEvaluator.Evaluate(Profile, [samples[0], samples[2]]);
        Assert.Equal("Error", incomplete.Verdict);
        Assert.Null(Assert.Single(incomplete.Bands).WorstDeviationDb);
        Assert.Equal("Error", SpectrumEnvelopeEvaluator.Evaluate(Profile with { Unit = "dBm" }, samples).Verdict);
        Assert.Equal("Error", SpectrumEnvelopeEvaluator.Evaluate(Profile, [.. samples, .. Capture()]).Verdict);
    }

    [Fact]
    public void Frequency_binding_resolves_confirmed_fields_and_uniquely_published_earlier_scalars()
    {
        var binding = new SpectrumFrequencyBinding("carrier", "kHz", 0.10, 0.12, 100);
        var envelope = Profile with { FrequencyBinding = binding };
        var samples = Capture();
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i].CaptureCoordinate += 10;
            samples[i].Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(2 + i);
        }
        using var json = System.Text.Json.JsonDocument.Parse("0.11");
        var confirmed = new Dictionary<string, System.Text.Json.JsonElement> { ["carrier"] = json.RootElement };
        var result = SpectrumEnvelopeEvaluator.Evaluate(envelope, samples, confirmed);
        Assert.Equal("Pass", result.Verdict);
        Assert.Equal(110, result.ResolvedFrequency!.Bands[0].StartHz);
        Assert.Equal(130, result.ResolvedFrequency.Knots[^1].Hz);
        Assert.NotNull(SpectrumEnvelopeEvaluator.SessionFrequencyError(envelope, null));

        var producer = new StoredSample
        {
            ProducerStepId = Guid.NewGuid(),
            StepRunId = Guid.NewGuid(),
            MetricKey = binding.Key,
            DisplayRole = "scalar",
            Unit = binding.Unit,
            Value = 0.11,
            Timestamp = DateTimeOffset.UnixEpoch
        };
        var relative = envelope with { FrequencyBinding = binding with { ProducerStepId = producer.ProducerStepId } };
        Assert.Equal(producer.StepRunId, SpectrumEnvelopeEvaluator.Evaluate(relative, [producer, .. samples]).ResolvedFrequency!.SourceStepRunId);
        Assert.Equal("Error", SpectrumEnvelopeEvaluator.Evaluate(relative, [.. samples, producer]).Verdict);
        Assert.Equal("Error", SpectrumEnvelopeEvaluator.Evaluate(relative, [producer, producer, .. samples]).Verdict);
        producer.DisplayRole = "timeseries";
        Assert.Equal("Error", SpectrumEnvelopeEvaluator.Evaluate(relative, [producer, .. samples]).Verdict);
        producer.DisplayRole = "scalar";
        producer.LoopRunId = Guid.NewGuid();
        Assert.Equal("Error", SpectrumEnvelopeEvaluator.Evaluate(relative, [producer, .. samples]).Verdict);
        producer.IterationIndex = 1;
        foreach (var sample in samples)
        {
            sample.LoopRunId = producer.LoopRunId;
            sample.IterationIndex = 2;
        }
        Assert.Equal("Error", SpectrumEnvelopeEvaluator.Evaluate(relative, [producer, .. samples]).Verdict);
        producer.IterationIndex = 2;
        var inIteration = SpectrumEnvelopeEvaluator.Evaluate(relative, [producer, .. samples]);
        Assert.Equal("Pass", inIteration.Verdict);
        Assert.Equal(2, inIteration.ResolvedFrequency?.SourceIterationIndex);
        producer.IterationIndex = null;
        producer.LoopRunId = null;
        producer.ResultSource = "cached";
        Assert.Equal("Error", SpectrumEnvelopeEvaluator.Evaluate(relative, [producer, .. samples]).Verdict);
    }

    [Fact]
    public void A_mean_excursion_integrates_crossings_and_ignores_point_density()
    {
        var profile = Profile with
        {
            Knots = [new(0, 0, -1, 1), new(100, 0, -1, 1)],
            Bands = [new SpectrumBand("full", 0, 100, 10, 100) { MaximumMeanExcursionDb = 0.25, MaximumPeakExcursionDb = 1 }]
        };
        var execution = Guid.NewGuid();
        StoredSample[] Make(params double[] locations)
        {
            return [.. locations.Select(x => new StoredSample
            {
                IsCapture = true, CaptureId = "crossings", StepRunId = execution, CaptureCoordinate = x,
                CaptureCoordinateUnit = "Hz", CaptureCoordinateBasis = "PointSamples", MetricKey = "trace", Unit = "dBV",
                Value = (0.04 * x) - 2,
            })];
        }
        var measured = Make(0, 100);
        var sparse = SpectrumEnvelopeEvaluator.Evaluate(profile, measured);
        var dense = SpectrumEnvelopeEvaluator.Evaluate(profile, Make(0, 1, 2, 3, 4, 9, 52, 99, 100));
        Assert.Equal(0.25, sparse.Bands[0].MeanLimitExcursionDb!.Value, 12);
        Assert.Equal(sparse.Bands[0].MeanLimitExcursionDb!.Value, dense.Bands[0].MeanLimitExcursionDb!.Value, 12);
        Assert.Equal(1, sparse.Bands[0].WorstLimitExcursionDb);
        Assert.Equal("Pass", sparse.Verdict);
        var meanExceeded = profile with { Bands = [profile.Bands[0] with { MaximumMeanExcursionDb = 0.249 }] };
        Assert.Equal("Fail", SpectrumEnvelopeEvaluator.Evaluate(meanExceeded, measured).Verdict);

        var capped = profile with { Bands = [profile.Bands[0] with { MaximumPeakExcursionDb = 0.8 }] };
        Assert.Equal("Fail", SpectrumEnvelopeEvaluator.Evaluate(capped, measured).Verdict);
        var meanOnly = profile with { Bands = [profile.Bands[0] with { MaximumDeviationDb = null }] };
        Assert.Equal("Pass", SpectrumEnvelopeEvaluator.Evaluate(meanOnly, measured).Verdict);
        var combined = meanOnly with { Bands = [meanOnly.Bands[0] with { MaximumDeviationDb = 1 }] };
        Assert.Equal("Fail", SpectrumEnvelopeEvaluator.Evaluate(combined, measured).Verdict);
        var noLimit = meanOnly with { Bands = [meanOnly.Bands[0] with { MaximumMeanExcursionDb = null }] };
        Assert.NotNull(SpectrumEnvelopeEvaluator.DeclarationError([noLimit]));
        var unknown = Make(0, 100);
        unknown[1].CaptureCoordinateBasis = null;
        Assert.Equal("Error", SpectrumEnvelopeEvaluator.Evaluate(profile, unknown).Verdict);
        unknown[1].CaptureCoordinateBasis = "InstrumentComponents PeakBins";
        Assert.Equal("Error", SpectrumEnvelopeEvaluator.Evaluate(profile, unknown).Verdict);
    }

    [Fact]
    public void Reference_multiplier_resolves_a_band_below_the_input_without_scaling_its_gap_limit()
    {
        var original = Profile with { FrequencyBinding = new("carrier", "kHz", 0.1, 0.2, 100) };
        Assert.Equal(200, SpectrumEnvelopeEvaluator.PreviewFrequency(original, 0.2).Bands[0].StartHz);
        var derived = original with { FrequencyBinding = original.FrequencyBinding! with { ReferenceMultiplier = 0.8 } };
        var resolved = SpectrumEnvelopeEvaluator.PreviewFrequency(derived, 0.2);
        Assert.Equal(200, resolved.ReferenceHz);
        Assert.Equal(160, resolved.Knots[0].Hz);
        Assert.Equal(180, resolved.Bands[0].EndHz);
        Assert.Equal(original.Bands[0].MaximumGapHz, resolved.Bands[0].MaximumGapHz);
    }

    [Fact]
    public async Task Accepted_revisions_are_idempotent_and_editing_requires_a_new_revision()
    {
        using var station = new TempDataDirectory();
        var original = Assert.Single(await SpectrumEnvelopeAudit.FreezeAsync(station.Path, "plan",
            [Profile], DateTimeOffset.UnixEpoch, CancellationToken.None));
        var changed = Profile with { ChangeReason = "Updated fixture" };
        _ = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SpectrumEnvelopeAudit.FreezeAsync(station.Path, "plan", [changed], DateTimeOffset.UtcNow, CancellationToken.None));
        var replacement = Assert.Single(await SpectrumEnvelopeAudit.FreezeAsync(station.Path, "plan",
            [changed with { Revision = 2 }], DateTimeOffset.UtcNow, CancellationToken.None));
        var reopened = Assert.Single(await SpectrumEnvelopeAudit.FreezeAsync(station.Path, "plan",
            [Profile], DateTimeOffset.UtcNow, CancellationToken.None));

        Assert.Equal(original.ContentSha256, reopened.ContentSha256);
        Assert.Equal(original.FirstAcceptedAt, reopened.FirstAcceptedAt);
        Assert.NotEqual(original.ContentSha256, replacement.ContentSha256);
        Assert.Equal(2, Directory.GetFiles(station.Path, "*.json", SearchOption.AllDirectories).Length);
    }
}
