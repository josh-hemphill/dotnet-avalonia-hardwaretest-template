using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Spectra;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.OpenTap.Host;

/// Immutable identities of the exact external program buffers admitted by the host.
/// Built-in plans have no external buffers and therefore expose no identity snapshot.
public sealed record OpenTapProgramArtifactIdentity(string PlanSha256, string? ProgramSidecarSha256);

public sealed record DutIdentity(string Serial, string? PartNumber = null, string? Revision = null, string Family = "generic")
{
    public string? OperatorName { get; init; }
    public IReadOnlyDictionary<string, JsonElement> SessionFields { get; init; } = FrozenDictionary<string, JsonElement>.Empty;
}

public sealed record StationProfile
{
    public StationProfile(IReadOnlyDictionary<string, string> slotToResource)
        => SlotToResource = new Dictionary<string, string>(slotToResource, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, string> SlotToResource { get; }
    // The Worker has already resolved the saved spelling through its own
    // alias snapshot. A new overlay or a custom session may still supply raw slots.
    public string EffectiveResource(OpenTapInstrumentSlot slot)
    {
        if (!string.IsNullOrWhiteSpace(slot.StationSerialSlot)
            || !SlotToResource.TryGetValue(slot.Name, out var assigned) || string.IsNullOrWhiteSpace(assigned)
            || string.Equals(assigned, slot.ProjectedOverride, StringComparison.Ordinal))
        {
            return slot.ResourceName?.Trim() ?? string.Empty;
        }

        return HostBusOwnership.CanonicalEndpoint(assigned.Trim());
    }

    /// Per-application/run preparation, never an authored plan parameter.
    public bool ReferenceAcceptancePrepared { get; init; }
    public bool ReferenceAcquisition { get; init; }
}

public sealed class OpenTapInstrumentSlot
{
    public required string Name { get; init; }
    public required string TypeName { get; init; }
    public required string RoleHint { get; init; }
    public string ResourceName { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProjectedOverride { get; init; }
    public string ConfigurationIssue { get; init; } = string.Empty;
    // Only station-derived issues can be scoped to the steps consuming a slot.
    // Missing metadata keeps admission conservative for authored errors and custom sessions.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? StationIssueStepIds { get; init; }
    // Passive comparison inputs are local. The Worker sends the resulting warning.
    internal DeviceSharingKey? SharingKey { get; init; }
    internal string SharedDeviceWarning { get; set; } = string.Empty;
    public string ConfigurationWarning
    {
        get => SharedDeviceWarning.Length == 0 ? field
            : string.IsNullOrEmpty(field) ? SharedDeviceWarning : $"{field} {SharedDeviceWarning}";
        init;
    } = string.Empty;
    public bool? SupportsIdentityQuery { get; init; }
    public string? StationSerialSlot { get; init; }
}

public sealed class OpenTapProgress
{
    public required string Message { get; init; }
    public string? StepName { get; init; }
    public string? StepPath { get; init; }
    public string? StepId { get; init; }
    public string? Verdict { get; init; }
    public string? StatusText { get; init; }
    public string? KeyValue { get; init; }
    public double OverallPercent { get; init; }
    public bool IsCompleted { get; init; }
    public bool AwaitingOperator { get; init; }
    public string? OperatorPromptMessage { get; init; }
    public OperatorInteractionRequest? InteractionRequest { get; init; }
    public bool IsInteractionUpdate { get; init; }
    /// This prompt is over and its card must close: its timed wait elapsed, or it was answered and no request with another ID is open.
    public string? ClosedInteractionId { get; init; }
    /// The host accepted an answer to this prompt and another request takes its place. Sent before that request,
    /// because the reply to the client can arrive later or get lost.
    public string? AnsweredInteractionId { get; init; }
    public RunResult? Result { get; init; }
    public MeasurementSampleEvent? Sample { get; init; }
    public MeasurementSampleEvent[]? CaptureSamples { get; init; }
    public MeasurementEventMark? Event { get; init; }
    /// 1-based iteration index for innermost active Repeat/Sweep loop.
    public int? IterationIndex { get; init; }
    public int? IterationTotal { get; init; }
    /// Convenience text such as "3/5" or "#3".
    public string? IterationText { get; init; }
}

public sealed record MeasurementSampleEvent(
    string Channel,
    int Index,
    [property: JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)] double Value,
    DateTimeOffset Timestamp,
    string? MetricKey = null,
    string? DisplayRole = null,
    string? Unit = null,
    double? LimitLow = null,
    double? LimitHigh = null,
    double? ElapsedMs = null,
    Guid? ProducerStepId = null,
    Guid? StepRunId = null,
    string? StepPath = null,
    string? LoopPath = null,
    int? IterationIndex = null,
    Guid? LoopRunId = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsCapture { get; init; }
    public int? SampleIndex { get; init; }
    public string? CaptureId { get; init; }
    public string? CaptureCoordinateBasis { get; init; }
    public double? CaptureCoordinate { get; init; }
    public string? CaptureCoordinateUnit { get; init; }
    public double? CaptureIntervalStart { get; init; }
    public double? CaptureCoordinateEnd { get; init; }
    public double? CaptureMaximum { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TimestampIsHostReceipt { get; init; }
    public string? InstrumentValueText { get; init; }
    public string? RowVerdict { get; init; }
    public string? MetricDisplayName { get; init; }
    public string? SkipReason { get; init; }
    [JsonIgnore] public bool IsSkipped => ObservationVerdict.IsSkipped(RowVerdict);
    public WorkflowObservationProvenance? WorkflowObservation { get; init; }
    public string? AuthoredLogicalSlot { get; init; }
    public string? ActualOwnerSlot { get; init; }

    /// Builds a live event from a normalized stored sample.
    public static MeasurementSampleEvent FromStored(StoredSample sample, int index = 0) => new(
        sample.Channel,
        index,
        sample.Value,
        sample.Timestamp,
        string.IsNullOrWhiteSpace(sample.MetricKey) ? null : sample.MetricKey,
        sample.DisplayRole,
        sample.Unit,
        sample.LimitLow,
        sample.LimitHigh,
        sample.ElapsedMs,
        sample.ProducerStepId,
        sample.StepRunId,
        sample.StepPath,
        sample.LoopPath,
        sample.IterationIndex,
        sample.LoopRunId)
    {
        IsCapture = sample.IsCapture,
        SampleIndex = sample.SampleIndex,
        CaptureId = sample.CaptureId,
        CaptureCoordinateBasis = sample.CaptureCoordinateBasis,
        CaptureCoordinate = sample.CaptureCoordinate,
        CaptureCoordinateUnit = sample.CaptureCoordinateUnit,
        CaptureIntervalStart = sample.CaptureIntervalStart,
        CaptureCoordinateEnd = sample.CaptureCoordinateEnd,
        CaptureMaximum = sample.CaptureMaximum,
        TimestampIsHostReceipt = sample.TimestampIsHostReceipt,
        InstrumentValueText = sample.FormatInstrumentValue(),
        RowVerdict = sample.RowVerdict,
        MetricDisplayName = sample.MetricDisplayName,
        SkipReason = sample.SkipReason,
        WorkflowObservation = sample.WorkflowObservation,
        AuthoredLogicalSlot = sample.AuthoredLogicalSlot,
        ActualOwnerSlot = sample.ActualOwnerSlot,
    };

    /// Metric grouping key for tiles/charts.
    public string EffectiveMetricKey
        => string.IsNullOrWhiteSpace(MetricKey) ? Channel : MetricKey;
}

/// Live mark for a published Event row (bit / config change).
public sealed record MeasurementEventMark(
    string Name,
    double ElapsedMs,
    string? Label,
    double? Value,
    string? StepPath,
    Guid? ProducerStepId = null,
    Guid? StepRunId = null,
    Guid? LoopRunId = null,
    string? LoopPath = null,
    int? IterationIndex = null);

public sealed record OpenTapRunSummary
{
    // Host-only. A Worker cannot supply a locally recovered projection.
    [JsonIgnore] public WorkerLossDiagnostics? WorkerLoss { get; init; }
    [JsonIgnore] public bool DeliveryFailed { get; init; }
    public StationIdentityReply? StationIdentity { get; init; }
    public RunSelectionEvidence? Selection { get; init; }
    [JsonIgnore] public string? ExecutionScope => Selection?.ExecutionScope;
    public required string RunId { get; init; }
    public required string PlanName { get; init; }
    public required RunResult Result { get; init; }
    public string? ErrorMessage { get; init; }
    public string? DutSerial { get; init; }
    public string? DutPartNumber { get; init; }
    public string? DutRevision { get; init; }
    public string? SessionId { get; init; }
    public string? OperatorName { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset CompletedAt { get; init; }
    public List<CommissioningEvidence> Commissioning { get; init; } = [];
    public List<CommissioningUse> CommissioningUses { get; init; } = [];
    public List<StoredSample> Samples { get; init; } = [];
    public RunSimulationEvidence? Simulation { get; init; }
    public IReadOnlyList<SpectrumEnvelopeUse> SpectrumEnvelopes { get; init; } = [];
    public IReadOnlyList<SpectrumEnvelopeResult> SpectrumEnvelopeResults { get; init; } = [];
    public List<StoredEvent> Events { get; init; } = [];
    public List<StepResultRecord> Steps { get; init; } = [];
    public string Verdict { get; init; } = "NotSet";
}

/// Sample-only measurement controls. Missing metadata from an older Worker
/// must be distinguishable from a step that has no measurement controls.
public enum DebugMeasurementSettings { Unknown, None, Acquisition, MeanThreshold }

public enum DiagnosticGuard { None, IfEnabled, Required }

public sealed class OpenTapStepNode
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DebugMeasurementSettings MeasurementSettings { get; init; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresFullPath { get; internal set; }
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Path { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DiagnosticGuard Guard { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsSafeShutdown { get; init; }
    public bool AuthoredEnabled { get; init; } = true;
    public bool Enabled { get; set; } = true;
    public string Verdict { get; set; } = "NotSet";
    public string StatusText { get; set; } = "Pending";
    public string? KeyValue { get; set; }
    public bool IsStage { get; set; }
    public List<OpenTapStepNode> Children { get; init; } = [];

    /// Resolve exactly one full path. A path that disappeared after a rename
    /// must never fall back to a literal name containing the path separator.
    public static OpenTapStepNode? Resolve(IEnumerable<OpenTapStepNode> roots, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        OpenTapStepNode? exact = null;
        OpenTapStepNode? byName = null;
        var ambiguousName = false;
        var pending = new Stack<OpenTapStepNode>(roots);
        while (pending.TryPop(out var node))
        {
            if (string.Equals(node.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                if (exact is not null) return null;
                exact = node;
            }
            if (string.Equals(node.Name, path, StringComparison.OrdinalIgnoreCase))
            {
                ambiguousName |= byName is not null;
                byName = node;
            }
            foreach (var child in node.Children) pending.Push(child);
        }
        return exact ?? (ambiguousName || path.Contains('/') || byName?.RequiresFullPath == true ? null : byName);
    }
}
