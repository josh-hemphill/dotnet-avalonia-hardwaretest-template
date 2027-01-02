using System.Text.Json.Serialization;

namespace HardwareTest.Core.Spectra;

/// One authored, revisioned spectrum acceptance profile in the capture's published units.
public sealed record SpectrumEnvelope(string Id, int Revision, string MetricKey, string Unit,
    string EditedBy, DateTimeOffset EditedAt, string ChangeReason, SpectrumKnot[] Knots, SpectrumBand[] Bands)
{
    public const string PublishedPeakBins = "publishedPeakBins";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ScoringBasis { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? CaptureProducerStepId { get; init; }

    public SpectrumFrequencyBinding? FrequencyBinding { get; init; }
}

public sealed record SpectrumKnot(double Hz, double Golden, double Lower, double Upper);

[method: JsonConstructor]
public sealed record SpectrumBand(string Name, double StartHz, double EndHz, double? MaximumDeviationDb,
    double MaximumGapHz, int MinimumPoints = 2)
{
    public SpectrumBand(string Name, double StartHz, double EndHz, double MaximumDeviationDb,
        double MaximumGapHz, int MinimumPoints = 2)
        : this(Name, StartHz, EndHz, (double?)MaximumDeviationDb, MaximumGapHz, MinimumPoints) { }

    public double? MaximumMeanExcursionDb { get; init; }
    public double? MaximumPeakExcursionDb { get; init; }
}

/// The run owns the exact revision that set its limits.
public sealed record SpectrumEnvelopeUse(string PlanId, SpectrumEnvelope Envelope, string ContentSha256,
    DateTimeOffset FirstAcceptedAt);

public sealed record SpectrumBandScore(string Name, int Points, double? WorstDeviationDb,
    double? WorstLimitExcursionDb, double? WorstDeviationHz, string Verdict, string Detail)
{
    public double? MeanLimitExcursionDb { get; init; }
}

public sealed record SpectrumEnvelopeResult(string EnvelopeId, int Revision, string MetricKey, string Unit,
    string? CaptureId, Guid? StepRunId, IReadOnlyList<SpectrumBandScore> Bands, string Verdict, string Detail)
{
    public SpectrumResolvedFrequency? ResolvedFrequency { get; init; }
}

/// A null producer binds a confirmed program session field. Otherwise the key names that step's scalar metric.
public sealed record SpectrumFrequencyBinding(string Key, string Unit, double Minimum, double Maximum,
    double AnchorHz, double Scale = 1, Guid? ProducerStepId = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ReferenceMultiplier { get; init; }

    public const string Offset = "offset";
    public const string Proportional = "proportional";

    // Absence means offset. Keep it absent so existing accepted revision hashes remain stable.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Mode { get; init; }
}

public sealed record SpectrumResolvedFrequency(double InputValue, double ReferenceHz,
    Guid? SourceStepRunId, Guid? SourceLoopRunId, DateTimeOffset? SourceTimestamp, SpectrumKnot[] Knots, SpectrumBand[] Bands,
    int? SourceIterationIndex = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Mode { get; init; }
}
