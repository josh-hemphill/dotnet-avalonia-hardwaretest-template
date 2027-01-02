using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareTest.Core.BenchReferences;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Spectra;
using HardwareTest.Core.StationHealth;

namespace HardwareTest.Core.Runs;

public enum RunResult
{
    Unknown = 0,
    Passed = 1,
    Failed = 2,
    Cancelled = 3,
    Error = 4,
    Skipped = 5,
}

/// The selected root, effective mask and explicit changes from the authored plan.
/// Each change is a '+' or '-' followed by the stable step ID in plan order.
public sealed record RunSelectionEvidence(string PlanSha256, string SidecarSha256, string EffectiveMaskSha256,
    string ChangedStepIds, string ExecutionScope, string? StepPath, string? StepId, bool IncludeCleanup)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DiagnosticRoots? Roots { get; init; }
}

/// Execution provenance remains separate from the verdict and rolled-up attempt history.
public static class RunExecutionScopes
{
    public const string FullSuite = "full-suite";
    public const string DiagnosticSelection = "diagnostic-selection";
    public const string SelectedStep = "selected-step";
    public const string ReferenceAcquisition = "reference-acquisition";

    public static void RequireConsistentEvidence(TestRunRecord run)
    {
        static bool IsDigest(string? value)
        {
            return value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
        }

        if (run.InitialPlotPolicy is { } policy && (run.SchemaVersion < SchemaVersions.PlotDefaultsTestRunRecord
            || policy.TypedCap is < 0 or > ReportPlotPolicy.MaximumTypedCap))
        {
            throw new InvalidDataException("An initial plot policy requires run schema 8 or later and a plot limit from 0 to 64.");
        }

        SpectrumEnvelopeEvaluator.RequireConsistentFrequencyEvidence(run);
        if (run.Selection is { } mask && (run.SchemaVersion <= SchemaVersions.PreDiagnosticTestRunRecord
            || mask.ExecutionScope is not (FullSuite or SelectedStep or DiagnosticSelection or ReferenceAcquisition)
            || mask.ExecutionScope != run.ExecutionScope || mask.StepPath != run.SelectedStepPath
            || (mask.StepPath is null) != (mask.StepId is null)
            || (mask.StepPath is not null && (string.IsNullOrWhiteSpace(mask.StepPath) || string.IsNullOrWhiteSpace(mask.StepId)))
            || (mask.ExecutionScope == FullSuite && mask.StepId is not null)
            || (mask.ExecutionScope == SelectedStep && mask.StepId is null)
            || mask.PlanSha256 != (run.PlanSha256 ?? "") || mask.SidecarSha256 != (run.ProgramSidecarSha256 ?? "")
            || (mask.PlanSha256 != "" && !IsDigest(mask.PlanSha256))
            || (mask.SidecarSha256 != "" && (mask.PlanSha256 == "" || !IsDigest(mask.SidecarSha256)))
            || !IsDigest(mask.EffectiveMaskSha256) || mask.ChangedStepIds is null
            || (mask.StepPath is null && !mask.IncludeCleanup)
            || (mask.Roots is not null && mask.StepPath is not null)
            || (mask.ChangedStepIds.Length != 0 || mask.Roots is not null) != run.IsDiagnosticSelection))
        {
            throw new InvalidDataException("The run selection evidence does not match the execution scope.");
        }

        ObservationVerdict.RequireConsistentEvidence(run);
        run.WorkerLoss?.Validate(run);
        // Validate the reference entries before deriving a failed-delivery verdict.
        // The store can then isolate an unreadable record from its healthy siblings.
        if (run.WorkerDeliveryResult.HasValue) RunEvidenceFiles.RequireCompleteEvidence(run);
        if (run.WorkerDeliveryResult is { } original && (run.SchemaVersion < SchemaVersions.WorkerLossTestRunRecord
            || run.WorkerLoss is not null || run.Selection is null || run.CompletedAt is null || run.IsInProgress
            || !Enum.IsDefined(original) || string.IsNullOrWhiteSpace(run.ErrorMessage)
            || run.Attestations is not { Count: 0 } || run.Reports is not { Count: 0 } || run.StepAttempts is not { Count: 0 }
            || run.SuiteCommissioningScopes is not null || run.SuiteHealthVariances is not null
            || (run.ReferenceBackendResult.HasValue && run.ReferenceBackendResult != original)
            || !BenchReferenceEvaluator.MatchesDeliveredEvidence(run, original)
            || run.Result != (original != RunResult.Passed ? original
                : run.ReferenceEvaluations.Any(item => !item.Passed) ? RunResult.Failed : RunResult.Error)))
        {
            throw new InvalidDataException("Inconsistent terminal evidence after worker delivery failed.");
        }
        if (!run.IsDiagnosticSelection) return;
        if (run.SchemaVersion <= SchemaVersions.PreDiagnosticTestRunRecord)
            throw new InvalidDataException("Diagnostic selections require run schema 6 or later.");
        if (run.Attestations is not { Count: 0 } || run.Reports is null || run.Reports.Any(report =>
                report is null || report.Kind != ReportKinds.Status || !ReportArtifactRoles.IsWorking(report.Role)))
        {
            throw new InvalidDataException("Diagnostic selections support unsigned working status reports only.");
        }
    }

    internal static string WorkerLabel(bool loss, RunResult? original)
        => original.HasValue ? $"Worker delivery failed (original {original}) · " : loss ? "Partial diagnostics · " : "";

    public static string Describe(string? scope, string? selectedStepPath)
        => scope switch
        {
            FullSuite => "Full suite",
            DiagnosticSelection => "Diagnostic selection (cannot certify)",
            SelectedStep when !string.IsNullOrWhiteSpace(selectedStepPath)
                => $"Selected step only: {selectedStepPath}",
            SelectedStep => "Selected step only",
            ReferenceAcquisition when !string.IsNullOrWhiteSpace(selectedStepPath)
                => $"Reference acquisition only: {selectedStepPath} (not production acceptance)",
            ReferenceAcquisition => "Reference acquisition only (not production acceptance)",
            _ => "Scope not recorded",
        };
}

public sealed class TestRunRecord
{
    public WorkerLossDiagnostics? WorkerLoss { get; set; }
    /// Original terminal result when delivery or retirement failed. Keep the measurements
    /// separate from missing-summary progress, but neither case can qualify an attempt.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RunResult? WorkerDeliveryResult { get; set; }
    [JsonIgnore] public bool HasWorkerLoss => WorkerLoss is not null || WorkerDeliveryResult.HasValue;
    [JsonIgnore] public bool HasPartialProgress => WorkerLoss is not null;
    public bool IsInProgress { get; set; }

    /// Persisted document schema version (see SchemaVersions.TestRunRecord).
    public int SchemaVersion { get; set; } = SchemaVersions.TestRunRecord;
    public string RunId { get; set; } = string.Empty;
    public string TraceId { get; set; } = string.Empty;
    public string PlanId { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    /// SHA-256 of the exact compiled plan bytes admitted for this run. Missing means unknown for legacy or built-in plans.
    public string? PlanSha256 { get; set; }
    /// SHA-256 of the exact admitted program sidecar bytes. Missing means absent or unknown on legacy records.
    public string? ProgramSidecarSha256 { get; set; }
    /// Explicit execution scope; missing on older records and never inferred from their verdict.
    public string? ExecutionScope { get; set; }
    public RunSelectionEvidence? Selection { get; set; }
    [JsonIgnore]
    public bool IsDiagnosticSelection => ExecutionScope == RunExecutionScopes.DiagnosticSelection;
    public string? SelectedStepPath { get; set; }
    [JsonIgnore]
    public string ExecutionScopeText => RunExecutionScopes.WorkerLabel(HasWorkerLoss, WorkerDeliveryResult)
        + (Simulation is null ? "" : "Simulation · ") + RunExecutionScopes.Describe(ExecutionScope, SelectedStepPath);
    public BenchReferenceContext? ReferenceContext { get; set; }
    public List<BenchReferenceRule> ReferenceRules { get; set; } = [];
    public List<BenchReferenceUse> ReferenceUses { get; set; } = [];
    public List<BenchReferenceEvaluation> ReferenceEvaluations { get; set; } = [];
    public IReadOnlyList<SpectrumEnvelopeUse> SpectrumEnvelopes { get; set; } = [];
    public IReadOnlyList<SpectrumEnvelopeResult> SpectrumEnvelopeResults { get; set; } = [];
    /// Raw backend result, kept distinct from additional reference-dependent operator acceptance.
    public RunResult? ReferenceBackendResult { get; set; }
    public string? DutSerial { get; set; }
    public string? DutPartNumber { get; set; }
    public string? DutRevision { get; set; }
    public string? SessionId { get; set; }
    public List<CommissioningEvidence> Commissioning { get; set; } = [];
    public List<CommissioningUse> CommissioningUses { get; set; } = [];
    public List<SuiteCommissioningScope>? SuiteCommissioningScopes { get; set; }
    public string? StationHealthSha256 { get; set; }
    public StationHealthUse? StationHealth { get; set; }
    public Dictionary<string, StationHealthUse>? SuiteHealthVariances { get; set; }
    /// Every wait of every program in a suite. Null in the record of a single run.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SuiteTimedWait>? SuiteTimedWaits { get; set; }
    public RunSimulationEvidence? Simulation { get; set; }
    public Dictionary<string, JsonElement> SessionFields { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? OperatorName { get; set; }
    public List<ReportAttestation> Attestations { get; set; } = [];
    public string? Resource { get; set; }
    /// Software version that produced this record (stamped at run start).
    public string? AppVersion { get; set; }
    /// Source revision / commit of the software that produced this record.
    public string? AppCommitSha { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public RunResult Result { get; set; } = RunResult.Unknown;
    public string? ErrorMessage { get; set; }
    public List<StepResultRecord> Steps { get; set; } = [];
    public List<StepAttemptSummary> StepAttempts { get; set; } = [];
    public List<StoredSample> Samples { get; set; } = [];
    public List<StoredEvent> Events { get; set; } = [];
    public Dictionary<string, string> Variables { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> RequestedReportKinds { get; set; } = [];
    public string? DefaultReportKind { get; set; }
    public Dictionary<string, ReportTemplateIdentity> ReportTemplates { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// Effective station and program settings captured before the first working report.
    public ReportPlotPolicy? InitialPlotPolicy { get; set; }
    public List<RunReportArtifact> Reports { get; set; } = [];
    public List<string> PlotImagePaths { get; set; } = [];

    // Serialize immediately while the caller owns the record. The shallow view
    // shares the samples and report history and must never escape to a worker.
    internal string SerializeForTemplate(string kind)
    {
        var view = (TestRunRecord)MemberwiseClone();
        view.Attestations = Attestations.FindAll(stamp =>
            !string.Equals(stamp.ReportKind, kind, StringComparison.OrdinalIgnoreCase));
        return JsonSerializer.Serialize(view, AppJsonContext.Default.TestRunRecord);
    }

    /// Runtime: a readable noncurrent schema — preserve its original bytes.
    [JsonIgnore]
    public bool IsSchemaReadOnly { get; set; }

    /// Runtime: version found on disk.
    [JsonIgnore]
    public int StoredSchemaVersion { get; set; }

    /// <summary>Runtime owner established by a trusted run store; never accepted from persisted metadata.</summary>
    [JsonIgnore]
    public string? EvidenceDirectory { get; internal set; }
}

/// One Typst PDF generated for a run (status, certification, …).
public sealed class RunReportArtifact
{
    public string Kind { get; set; } = ReportKinds.Status;
    public string Title { get; set; } = string.Empty;
    public string PdfPath { get; set; } = string.Empty;
    public DateTimeOffset GeneratedAt { get; set; }
    /// Working (regenerable) or issued (frozen attested copy).
    public string Role { get; set; } = ReportArtifactRoles.Working;
    public string? RevisionId { get; set; }
    public int RevisionNumber { get; set; }
    public string? RunSnapshotPath { get; set; }
    public string? SidecarSha256 { get; set; }
    public ReportPlotPolicy? PlotPolicy { get; set; }
}

/// Well-known report artifact roles (string constants, not a runtime enum).
public static class ReportArtifactRoles
{
    public const string Working = "working";
    public const string Issued = "issued";
    public const string DirectoryName = "issued";

    public static bool IsWorking(string? role)
        => string.Equals(role, Working, StringComparison.OrdinalIgnoreCase);

    public static bool IsIssued(string? role)
        => string.Equals(role, Issued, StringComparison.OrdinalIgnoreCase);
}

/// Well-known report kind ids for catalog + Typst generation.
public static class ReportKinds
{
    public const string Status = "status";
    public const string Certification = "certification";

    /// Operator-facing PDF title for a well-known kind.
    public static string Title(string kind)
    {
        if (string.Equals(kind, Certification, StringComparison.OrdinalIgnoreCase))
        {
            return "Certification Report";
        }

        if (string.IsNullOrWhiteSpace(kind)
            || string.Equals(kind, Status, StringComparison.OrdinalIgnoreCase))
        {
            return "Status Report";
        }

        var builder = new StringBuilder(kind.Length + " Report".Length);
        var capitalize = true;
        foreach (var ch in kind)
        {
            if (ch is '-' or '_' or ' ')
            {
                if (builder.Length > 0 && builder[^1] != ' ')
                {
                    _ = builder.Append(' ');
                }

                capitalize = true;
                continue;
            }

            _ = builder.Append(capitalize ? char.ToUpperInvariant(ch) : ch);
            capitalize = false;
        }

        return builder.ToString().TrimEnd() + " Report";
    }
}

public sealed class SuiteRunRecord
{
    /// Persisted document schema version (see SchemaVersions.SuiteRunRecord).
    public int SchemaVersion { get; set; } = SchemaVersions.SuiteRunRecord;
    public string SuiteRunId { get; set; } = string.Empty;
    public string SuiteId { get; set; } = string.Empty;
    public string SuiteName { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public RunResult Result { get; set; } = RunResult.Unknown;
    public string? ErrorMessage { get; set; }
    public List<TestRunRecord> PlanRuns { get; set; } = [];
    public string? ReportPdfPath { get; set; }

    [JsonIgnore]
    public bool IsSchemaReadOnly { get; set; }

    [JsonIgnore]
    public int StoredSchemaVersion { get; set; }
}

/// How long a timed wait was meant to hold the program and how long it did. Waited seconds
/// exclude a frozen countdown. A pause kept after the wait is visible in the step's own times.
public sealed record TimedWaitResult(double PlannedSeconds, double WaitedSeconds, string Outcome)
{
    public const string Completed = "Completed";
    public const string Skipped = "Skipped";
    public const string Stopped = "Stopped";

    public string Describe()
    {
        // Tenths for a usual wait. More digits where fewer would read as no wait at all, or as a full one.
        var digits = Math.Clamp(3 - (int)Math.Ceiling(Math.Log10(PlannedSeconds)), 1, 9);
        while (digits < 9 && Misleads()) digits++;
        string Seconds(double value)
        {
            return value.ToString("0." + new string('#', digits), System.Globalization.CultureInfo.InvariantCulture);
        }

        bool Misleads()
        {
            return (WaitedSeconds > 0 && Seconds(WaitedSeconds) == "0")
                || (WaitedSeconds < PlannedSeconds && Seconds(WaitedSeconds) == Seconds(PlannedSeconds));
        }

        var counted = $"{Seconds(WaitedSeconds)} of {Seconds(PlannedSeconds)} s";
        return Outcome == Completed ? "Waited " + counted : $"{Outcome} after {counted}";
    }

    internal bool IsValid() => double.IsFinite(PlannedSeconds) && PlannedSeconds > 0
        && double.IsFinite(WaitedSeconds) && WaitedSeconds >= 0 && Outcome is Completed or Skipped or Stopped;
}

/// One wait of a suite. Attempt is null when the step waited only once.
public sealed record SuiteTimedWait(string RunId, string Program, string StepPath, int? Attempt, TimedWaitResult Wait)
{
    internal bool IsValid() => !string.IsNullOrWhiteSpace(RunId) && Attempt is null or > 0 && Wait?.IsValid() == true;
}

public sealed class StepResultRecord
{
    public CommissioningUse? Commissioning { get; set; }
    /// A file can leave these names empty with null.
    public string StepId { get; set => field = value ?? string.Empty; } = string.Empty;
    public string StepType { get; set => field = value ?? string.Empty; } = string.Empty;
    public string StepPath { get; set => field = value ?? string.Empty; } = string.Empty;
    public int AttemptNumber { get; set; } = 1;
    public bool Passed { get; set; }
    public string? Message { get; set; }
    public string? OutcomeDetail { get; set; }
    /// Planned and counted seconds. Present only for a timed wait.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TimedWaitResult? TimedWait { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset CompletedAt { get; set; }
    [JsonIgnore]
    public string OutcomeLabel => StepOutcome.Label(Passed, Message);
}

/// Existing records store the terminal verdict in Message. Other freeform messages
/// retain the persisted pass/fail flag; cancellation and error are not measurements.
public static class StepOutcome
{
    public static string Label(bool passed, string? message) => message?.Trim() switch
    {
        "Cancelled" or "Canceled" or "Aborted" => "Cancelled",
        "Error" => "Error",
        ObservationVerdict.Skipped => ObservationVerdict.Skipped,
        _ => passed ? "Pass" : "Fail"
    };
}

/// Rollup of attempts for one step path within an Operator Session.
public sealed class StepAttemptSummary
{
    public string StepPath { get; set; } = string.Empty;
    public string StepName { get; set; } = string.Empty;
    public int AttemptCount { get; set; }
    public int PassedCount { get; set; }
    public int FailedCount { get; set; }
    public bool? LatestPassed { get; set; }
    public string? LatestMessage { get; set; }
    public List<StepResultRecord> Attempts { get; set; } = [];
    [JsonIgnore] public int MeasurementFailureCount => Attempts.Count > 0 ? Attempts.Count(attempt => attempt.OutcomeLabel == "Fail") : FailedCount;
    [JsonIgnore] public int SkippedCount => Attempts.Count(attempt => attempt.OutcomeLabel == ObservationVerdict.Skipped);
    [JsonIgnore] public int ErrorCount => Attempts.Count(attempt => attempt.OutcomeLabel == "Error");
    [JsonIgnore] public int CancelledCount => Attempts.Count(attempt => attempt.OutcomeLabel == "Cancelled");
    [JsonIgnore] public string LatestOutcome => StepOutcome.Label(LatestPassed == true, LatestMessage);

    public string Display => AttemptCount == 0
        ? string.Empty
        : $"{AttemptCount} ({MeasurementFailureCount}F/{PassedCount}P" + (ErrorCount > 0 ? $"/{ErrorCount}E" : "") + (CancelledCount > 0 ? $"/{CancelledCount}C" : "")
            + (SkippedCount > 0 ? $"/{SkippedCount}S" : "") + ")";
}

public sealed class StoredSample
{
    /// Authored logical slot and actual shared run owner are separate identities.
    public string? AuthoredLogicalSlot { get; set; }
    public string? ActualOwnerSlot { get; set; }
    /// Concrete publisher and execution identity; optional when execution identity was not supplied.
    public Guid? ProducerStepId { get; set; }
    public Guid? StepRunId { get; set; }
    /// Actual innermost loop invocation, unique across enclosing repeat executions; optional when execution identity was not supplied.
    public Guid? LoopRunId { get; set; }
    /// A file can leave these names empty with null.
    public string Channel { get; set => field = value ?? string.Empty; } = string.Empty;
    public string StepPath { get; set => field = value ?? string.Empty; } = string.Empty;
    public DateTimeOffset Timestamp { get; set; }
    [JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)]
    public double Value { get; set; }
    /// The publisher sent this row in a Capture table, even when coordinates are absent.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsCapture { get; set; }
    /// Original sample position within a Capture trace.
    public int? SampleIndex { get; set; }
    /// Publisher's acquisition identity within one execution. May be shared across streamed Capture tables.
    public string? CaptureId { get; set; }
    /// Publisher's coordinate basis, such as acquisition start or a particular stimulus ladder.
    public string? CaptureCoordinateBasis { get; set; }
    /// Optional physical X coordinate and its unit, such as frequency in Hz.
    public double? CaptureCoordinate { get; set; }
    public string? CaptureCoordinateUnit { get; set; }
    public double? CaptureIntervalStart { get; set; }
    public double? CaptureCoordinateEnd { get; set; }
    public double? CaptureMaximum { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TimestampIsHostReceipt { get; set; }
    /// The step published this sample without a channel name. `Channel` then only says how the results show it.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsUnnamed { get; set; }
    /// The step published this as a separate result, not in a Sample table. A check on the bench does not read it.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsScalar { get; set; }
    public string? InstrumentStatus { get; set; }
    public string? InstrumentUnit { get; set; }
    public double? InstrumentReportedValue { get; set; }
    public uint? InstrumentCount { get; set; }
    public bool? InstrumentBoolean { get; set; }
    /// Publication metadata appears on its first row. CaptureId joins the remaining rows.
    public InstrumentResultProvenance? InstrumentResult { get; set; }
    /// Acquired workflow correlation and host monotonic bracket; never an instrument timestamp.
    public WorkflowObservationProvenance? WorkflowObservation { get; set; }
    /// Producer verdict for an Evaluated row. Null for raw capture or legacy measurements.
    public string? RowVerdict { get; set; }
    public string? SkipReason { get; set; }
    [JsonIgnore] public bool IsSkipped => ObservationVerdict.IsSkipped(RowVerdict);
    [JsonIgnore] public string SkipDescription => $"{EffectiveMetricKey} — Skipped ({(string.IsNullOrWhiteSpace(SkipReason) ? "reason not supplied" : SkipReason)})";
    public string? MetricDisplayName { get; set; }
    /// Innermost loop iteration when the sample was published (1-based); null if outside a loop.
    public int? IterationIndex { get; set; }
    /// Path/name of the innermost active loop step when stamped.
    public string? LoopPath { get; set; }
    /// Stable metric id (Presentation ChannelKey or Channel/Name).
    public string MetricKey { get; set; } = string.Empty;
    /// Presentation DisplayRole (timeseries / scalar / passband).
    public string? DisplayRole { get; set; }
    /// Unit label from Presentation YUnit or Scalar Unit column.
    public string? Unit { get; set; }
    /// Optional lower passband / threshold bound from Scalar LimitLow.
    public double? LimitLow { get; set; }
    /// Optional upper passband bound from Scalar LimitHigh.
    public double? LimitHigh { get; set; }
    /// Plan-owned elapsed time from step start (ms). Null = host ingest time only.
    public double? ElapsedMs { get; set; }
    /// measured | cached. Null = unknown.
    public string? ResultSource { get; set; }
    /// An explicit original interval is required for recalled station-health measurements.
    public DateTimeOffset? CachedMeasuredAt { get; set; }
    public DateTimeOffset? CachedExpiresAt { get; set; }
    /// Verified original Scalar name, independent of channels and display aliases.
    public string? CalibrationScalar { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsTrainingMeasurement { get; set; }
    /// When false, DutHistoryService skips this metric. Null means the producer did not declare a history policy.
    public bool? HistoryEnabled { get; set; }
    /// Per-metric watch threshold (%); null uses DutHistoryService default.
    public double? HistoryWatchPercent { get; set; }
    /// Per-metric alert threshold (%); null uses DutHistoryService default.
    public double? HistoryAlertPercent { get; set; }

    /// History / grouping key: MetricKey when set, otherwise Channel.
    public string EffectiveMetricKey
        => string.IsNullOrWhiteSpace(MetricKey) ? Channel : MetricKey;

    public string? FormatInstrumentValue()
        => IsSkipped || InstrumentStatus == "Overload" ? "—"
            : InstrumentCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? InstrumentBoolean?.ToString();

    /// Operator-facing line for Results / detail (MetricKey, role, value, unit).
    public string ToDisplayLine()
    {
        if (IsSkipped) return $"{SkipDescription} @ {Timestamp:O}";
        var key = EffectiveMetricKey;
        var role = string.IsNullOrWhiteSpace(DisplayRole) ? null : DisplayRole;
        var unit = string.IsNullOrWhiteSpace(Unit) ? null : Unit;
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var value = FormatInstrumentValue() ?? Value.ToString("G6", culture);
        var core = role is null ? $"{key}: {value}" : $"{key} [{role}] {value}";
        if (unit is not null)
        {
            core += $" {unit}";
        }

        if (InstrumentStatus is { } status && status != "Valid") core += $" ({status})";
        return RowVerdict is null ? $"{core} @ {Timestamp:u}" : $"{core} {RowVerdict} @ {Timestamp:O}";
    }

    public static StoredSample From(MeasurementSample sample) => new()
    {
        Channel = sample.Channel,
        Timestamp = sample.Timestamp,
        Value = sample.Value,
    };
}

public sealed record InstrumentResultProvenance(string Table, string PublicationId, Dictionary<string, string> Parameters)
{
    public CommissioningKey? Commissioning { get; init; }
}

/// Well-known StoredSample.ResultSource values.
public static class SampleResultSources
{
    public const string Measured = "measured";
    public const string Cached = "cached";
    public const string Unverified = "unverified";
}

/// Config / timing mark published on the same elapsed clock as Sample.
public sealed class StoredEvent
{
    public Guid? ProducerStepId { get; set; }
    public Guid? StepRunId { get; set; }
    public Guid? LoopRunId { get; set; }
    public string? LoopPath { get; set; }
    public int? IterationIndex { get; set; }
    /// A file can leave these names empty with null.
    public string Name { get; set => field = value ?? string.Empty; } = string.Empty;
    public double ElapsedMs { get; set; }
    public string? Label { get; set; }
    public double? Value { get; set; }
    public string StepPath { get; set => field = value ?? string.Empty; } = string.Empty;
    public DateTimeOffset Timestamp { get; set; }
}

public sealed class TestRunProgress
{
    public required string RunId { get; init; }
    public required string Message { get; init; }
    public string? StepId { get; init; }
    public MeasurementSample? Sample { get; init; }
    public bool IsCompleted { get; init; }
    public RunResult? Result { get; init; }
}

public sealed class SuiteRunProgress
{
    public required string SuiteRunId { get; init; }
    public required string Message { get; init; }
    public string? PlanId { get; init; }
    public string? PlanName { get; init; }
    public int PlanIndex { get; init; }
    public int PlanCount { get; init; }
    public double OverallPercent { get; init; }
    public TestRunProgress? PlanProgress { get; init; }
    public bool IsCompleted { get; init; }
    public RunResult? Result { get; init; }
}

public sealed record WorkflowObservationProvenance(Guid RecipeId, Guid BindingId, double HostStartMilliseconds, double HostEndMilliseconds, string TimingBasis);
