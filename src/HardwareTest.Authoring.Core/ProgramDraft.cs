using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Authoring;

/// Compiled/decompiled programs for an on-disk authoring workspace.
public sealed record DraftWorkspace(
    AuthoringWorkspace Files,
    IReadOnlyList<ProgramDraft> Programs)
{
    internal (string? Manifest, string? Source)? LoadedCatalogVersions { get; init; }

    internal IReadOnlyDictionary<string, CompiledAuthoringInputs> LoadedCompiledInputs { get; init; } =
        new Dictionary<string, CompiledAuthoringInputs>();

    internal IReadOnlyDictionary<string, string> LoadedSourceHashes { get; init; } = new Dictionary<string, string>();

    public IReadOnlySet<string> MeasureSectionMigrations { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}

/// One program: sidecar, instruments, setup, measure tree, cleanup.
public sealed record ProgramDraft(
    string PlanId,
    ProgramSidecar Sidecar,
    IReadOnlyList<InstrumentRef> Instruments,
    IReadOnlyList<SetupAction> Setup,
    IReadOnlyList<MeasureNode> Measure,
    CleanupPolicy Cleanup)
{
    public string? ImportedPlanXml { get; init; }
    public IReadOnlyDictionary<string, string> ImportedData { get; init; } = new Dictionary<string, string>();

    public AuthoringDocumentState AuthoringState { get; init; } = new();
}

public abstract record MeasureNode
{
    /// Stable identity retained by edits and mapped to supported OpenTAP step IDs.
    public Guid NodeId { get; init; } = Guid.NewGuid();
}

public sealed record MetricNode(MetricDraft Metric) : MeasureNode;

public sealed record SectionNode(string Name, IReadOnlyList<MeasureNode> Children) : MeasureNode;

public sealed record RepeatNode(int Count, IReadOnlyList<MeasureNode> Children) : MeasureNode;

/// A timed wait between test steps.
public sealed record WaitNode(TimedWaitDraft Wait) : MeasureNode;

/// Settings shared by a timed wait before measurements and one between them.
public sealed record TimedWaitDraft(
    string Name,
    string Message,
    double DurationSeconds,
    WaitSkipPolicy Skip = WaitSkipPolicy.Never,
    WaitPausePolicy Pause = WaitPausePolicy.Never);

public sealed record RawStepNode(string TypeName, string XmlFragment) : MeasureNode;

public sealed record InstrumentRef(
    string SlotName,
    string TypeId,
    string VisaAddress)
{
    /// Original resource payload retained for imports outside the supported adapter catalog.
    public string? OpaqueResourceXml { get; init; }

    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();
    public string DeviceLabel => Settings.TryGetValue("DriverId", out var driver) && driver.Length > 0 ? global::HardwareTest.OpenTap.Plugins.Instruments.DeviceDriverCatalog.All.FirstOrDefault(info => info.Id == driver)?.DisplayName ?? driver : TypeId.Split('.').Last();

}

public abstract record SetupAction
{
    /// Stable identity retained by edits and mapped to supported OpenTAP step IDs.
    public Guid NodeId { get; init; } = Guid.NewGuid();
}

public sealed record IdentitySetup(string InstrumentSlot) : SetupAction;

public sealed record OperatorPromptSetup(string Name, string Message) : SetupAction
{
    public string? RestorationActionId { get; init; }
    public string? RestorationInstructions { get; init; }
    public bool RequiresRestoration => RestorationActionId is not null || RestorationInstructions is not null;
}

public sealed record OperatorInputSetup(
    string Name,
    string Title,
    string Message,
    string? StringFieldId,
    string? NumberFieldId) : SetupAction;

public sealed record TimedWaitSetup(TimedWaitDraft Wait) : SetupAction;

public sealed record MetricDraft(
    string Name,
    string ChannelKey,
    string DisplayRole,
    string YUnit,
    LimitSpec? Limits,
    HistorySpec? History,
    MetricSource Source);

public abstract record MetricSource;

public sealed record MeasureSource(
    string InstrumentSlot,
    string FunctionId,
    IReadOnlyDictionary<string, string> Settings) : MetricSource;

public sealed record AlgorithmSource(
    string AlgorithmId,
    IReadOnlyList<string> InputChannelKeys,
    IReadOnlyDictionary<string, string> Settings) : MetricSource
{
    /// Explicit resource binding for algorithms that acquire through an instrument.
    public string? InstrumentSlot { get; init; }
}

/// MATLAB-flavored subset; not MATLAB. Lowers to an analyze step or fails FORMULA_NO_LOWER.
public sealed record ExpressionAlgorithm(
    IReadOnlyList<string> InputChannelKeys,
    string Source) : MetricSource;

/// Discrete SISO LTI. Coefficients from MATLAB export JSON or filter(b,a,x) sugar.
/// Does not compile to Expressions. Execute path is ApplyTransferFunctionStep.
public sealed record TransferFunctionAlgorithm(
    string InputChannelKey,
    IReadOnlyList<double> Numerator,
    IReadOnlyList<double> Denominator,
    double TsSeconds,
    string Method) : MetricSource;

public sealed record LimitSpec(double? Low, double? High, double? Threshold);

public sealed record HistorySpec(bool Enabled, double? WatchPercent, double? AlertPercent);

public sealed record CleanupPolicy(
    bool IncludeSafeShutdown,
    IReadOnlyList<string> InstrumentSlots,
    bool IncludeMeasureSlots = false)
{
    /// Stable policy-row identity within this document session.
    public Guid NodeId { get; init; } = Guid.NewGuid();

    public CleanupPolicy(bool includeSafeShutdown, string instrumentSlot)
        : this(
            includeSafeShutdown,
            string.IsNullOrWhiteSpace(instrumentSlot) ? [] : [instrumentSlot.Trim()],
            false)
    {
    }

    public string InstrumentSlot
        => InstrumentSlots.Count == 0 ? string.Empty : InstrumentSlots[0];
}

/// Resolves which instrument slots Safe Shutdown should run.
public static class AuthoringCleanup
{
    public static IReadOnlyList<string> ResolveSlots(ProgramDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var slots = new List<string>();
        foreach (var slot in draft.Cleanup.InstrumentSlots)
        {
            Add(slots, seen, slot);
        }

        if (draft.Cleanup.IncludeMeasureSlots)
        {
            foreach (var slot in MeasureSlots(draft))
            {
                Add(slots, seen, slot);
            }
        }

        return slots;
    }

    /// Copies explicit cleanup membership onto the sidecar without promoting union-only slots.
    public static void SyncSidecar(ProgramSidecar sidecar, CleanupPolicy cleanup)
    {
        ArgumentNullException.ThrowIfNull(sidecar);
        sidecar.IncludeSafeShutdown = cleanup.IncludeSafeShutdown ? true : null;
        sidecar.IncludeMeasureSlots = cleanup.IncludeMeasureSlots ? true : null;
        sidecar.CleanupInstrumentSlots = [.. cleanup.InstrumentSlots];
    }

    /// Rebuilds CleanupPolicy from compiled SafeShutdown steps plus sidecar explicit membership.
    public static CleanupPolicy FromPlan(CleanupPolicy compiled, ProgramSidecar sidecar)
    {
        ArgumentNullException.ThrowIfNull(sidecar);
        var include = sidecar.IncludeSafeShutdown ?? compiled.IncludeSafeShutdown;
        IReadOnlyList<string> slots = sidecar.CleanupInstrumentSlots is { } listed
            ? listed
                .Where(slot => !string.IsNullOrWhiteSpace(slot))
                .Select(slot => slot.Trim())
                .ToArray()
            : compiled.InstrumentSlots;
        return compiled with
        {
            IncludeSafeShutdown = include,
            InstrumentSlots = slots,
            IncludeMeasureSlots = sidecar.IncludeMeasureSlots == true,
        };
    }

    public static IReadOnlyList<string> MeasureSlots(ProgramDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var slots = new List<string>();
        foreach (var action in draft.Setup)
        {
            if (action is IdentitySetup identity)
            {
                Add(slots, seen, identity.InstrumentSlot);
            }
        }

        foreach (var metric in AuthoringRecipeCatalog.EnumerateMetrics(draft.Measure))
        {
            if (metric.Source is MeasureSource measure)
            {
                Add(slots, seen, measure.InstrumentSlot);
            }
            else if (metric.Source is AlgorithmSource algorithm
                && AuthoringFunctionCatalog.TryGet(algorithm.AlgorithmId, out var spec)
                && spec.NeedsInstrument)
            {
                Add(slots, seen, algorithm.InstrumentSlot);
            }
        }

        return slots;
    }

    private static void Add(List<string> slots, HashSet<string> seen, string? slot)
    {
        var token = slot?.Trim();
        if (string.IsNullOrWhiteSpace(token) || !seen.Add(token))
        {
            return;
        }

        slots.Add(token);
    }
}

public static class AuthoringCompileCodes
{
    public const string DuplicateChannelKey = "DUPLICATE_CHANNEL_KEY";
    public const string UnknownFunction = "UNKNOWN_FUNCTION";
    public const string DialogStep = "DIALOG_STEP";
    public const string PlanIdMismatch = "PLAN_ID_MISMATCH";
    public const string MissingLimits = "MISSING_LIMITS";
    public const string SpectrumCaptureLimits = "SPECTRUM_CAPTURE_LIMITS";
    public const string CollectionLimits = "COLLECTION_LIMITS";
    public const string TfStepUnavailable = "TF_STEP_UNAVAILABLE";
    public const string ExpressionsNotKept = "EXPRESSIONS_NOT_KEPT";
    public const string FormulaParse = "FORMULA_PARSE";
    public const string FormulaNoLower = "FORMULA_NO_LOWER";
    public const string FormulaEval = "FORMULA_EVAL";
    public const string TfDenLeadingZero = "TF_DEN_LEADING_ZERO";
    public const string TfMissingElapsed = "TF_MISSING_ELAPSED";
    public const string TfImport = "TF_IMPORT";
    public const string TfGrid = "TF_GRID";
    public const string TfMethod = "TF_METHOD";
    public const string WaitDuration = "WAIT_DURATION";
    public const string WaitTotal = "WAIT_TOTAL";
}
