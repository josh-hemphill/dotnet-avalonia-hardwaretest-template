namespace HardwareTest.Core.Spectra;

/// One authored, revisioned spectrum acceptance profile in the capture's published units.
public sealed record SpectrumEnvelope(string Id, int Revision, string MetricKey, string Unit,
    string EditedBy, DateTimeOffset EditedAt, string ChangeReason, SpectrumKnot[] Knots, SpectrumBand[] Bands);

public sealed record SpectrumKnot(double Hz, double Golden, double Lower, double Upper);

public sealed record SpectrumBand(string Name, double StartHz, double EndHz, double MaximumDeviationDb,
    double MaximumGapHz, int MinimumPoints = 2);

/// The run owns the exact revision that set its limits.
public sealed record SpectrumEnvelopeUse(string PlanId, SpectrumEnvelope Envelope, string ContentSha256,
    DateTimeOffset FirstAcceptedAt);

public sealed record SpectrumBandScore(string Name, int Points, double? WorstDeviationDb,
    double? WorstLimitExcursionDb, double? WorstDeviationHz, string Verdict, string Detail);

public sealed record SpectrumEnvelopeResult(string EnvelopeId, int Revision, string MetricKey, string Unit,
    string? CaptureId, Guid? StepRunId, IReadOnlyList<SpectrumBandScore> Bands, string Verdict, string Detail);
