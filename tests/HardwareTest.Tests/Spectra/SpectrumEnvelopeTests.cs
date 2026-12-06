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
