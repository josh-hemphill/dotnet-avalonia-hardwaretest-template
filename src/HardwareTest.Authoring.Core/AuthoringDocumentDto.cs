using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Authoring;

public enum FormulaDeploymentIntent { Deploy, Explore }

/// Authoring values that cannot be represented by the valid, typed runtime draft.
public sealed class AuthoringDocumentState
{
    public Dictionary<string, string> IncompleteNumericText { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<Guid, FormulaDeploymentIntent> FormulaIntent { get; set; } = [];
    public static string FieldKey(Guid nodeId, string field) => $"{nodeId:D}/{field}";
    public AuthoringDocumentState Clone() => new()
    {
        IncompleteNumericText = new(IncompleteNumericText, StringComparer.Ordinal),
        FormulaIntent = new(FormulaIntent)
    };
}

/// Durable source document; deliberately contains no OpenTAP runtime instances.
public sealed record AuthoringDocumentDto
{
    public const int CurrentSchemaVersion = 5;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public required string PlanId { get; set; }
    /// Missing in legacy source. Once true, intentionally empty or ungrouped layouts stay ungrouped.
    public bool HasConfigurableMeasureSections { get; set; }
    public bool RequiresCompilation { get; set; }
    public long Revision { get; set; }
    public DateTimeOffset SavedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string? CompiledPlanHash { get; set; }
    public string? CompiledSidecarHash { get; set; }
    public required ProgramSidecar Sidecar { get; set; }
    public required InstrumentRef[] Instruments { get; set; }
    public required AuthoringSetupDto[] Setup { get; set; }
    public required AuthoringMeasureDto[] Measure { get; set; }
    public required AuthoringCleanupDto Cleanup { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImportedPlanXml { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? ImportedData { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string?>? CompiledAssetHashes { get; set; }
    public AuthoringDocumentState State { get; set; } = new();

    public static AuthoringDocumentDto FromDraft(ProgramDraft draft, long revision = 0,
        AuthoringDocumentState? state = null, string? compiledPlanHash = null, string? compiledSidecarHash = null)
    {
        var isolated = AuthoringDocumentSnapshot.Capture(draft).Restore();
        return new()
        {
            PlanId = isolated.PlanId,
            HasConfigurableMeasureSections = true,
            Revision = revision,
            Sidecar = isolated.Sidecar,
            Instruments = [.. isolated.Instruments],
            Setup = [.. isolated.Setup.Select(AuthoringSetupDto.From)],
            Measure = [.. isolated.Measure.Select(AuthoringMeasureDto.From)],
            Cleanup = AuthoringCleanupDto.From(isolated.Cleanup),
            ImportedPlanXml = isolated.ImportedPlanXml,
            ImportedData = isolated.ImportedData.Count == 0 ? null : new(isolated.ImportedData),
            State = (state ?? draft.AuthoringState).Clone(),
            CompiledPlanHash = compiledPlanHash,
            CompiledSidecarHash = compiledSidecarHash
        };
    }

    public ProgramDraft ToDraft()
    {
        if (SchemaVersion is < 1 or > CurrentSchemaVersion) throw new InvalidDataException($"Unsupported draft schema {SchemaVersion}.");
        if (Revision < 0 || Sidecar is null || Instruments is null || Setup is null || Measure is null || Cleanup is null || State is null ||
            State.IncompleteNumericText is null || State.FormulaIntent is null)
        {
            throw new InvalidDataException("The authoring source document is incomplete.");
        }

        if (Instruments.Any(instrument => instrument is null || instrument.Settings is null))
            throw new InvalidDataException("Instrument source configuration is incomplete.");
        if (SchemaVersion < 5 && Sidecar.ReportPlotPolicy is not null)
            throw new InvalidDataException("Program report plot defaults require draft schema 5 or later.");
        if (ProgramSessionField.DeclarationError(Sidecar.SessionFields) is { } error) throw new InvalidDataException(error);
        if (Sidecar.ReferenceRules?.Any(rule => rule is null) == true)
            throw new InvalidDataException("The reference criteria contain an empty declaration.");
        var draft = new ProgramDraft(PlanId, Sidecar, Instruments, Setup.Select(s => s.ToAction()).ToArray(),
            Measure.Select(m => m.ToNode()).ToArray(), Cleanup.ToPolicy())
        { AuthoringState = State.Clone(), ImportedPlanXml = ImportedPlanXml, ImportedData = ImportedData ?? [] };
        var ids = AuthoringDependencyIndex.Build(draft).Nodes.Select(n => n.NodeId).ToArray();
        if (ids.Any(id => id == Guid.Empty) || ids.Distinct().Count() != ids.Length)
            throw new InvalidDataException("Draft node identities must be unique and nonempty.");
        return AuthoringDocumentSnapshot.Capture(draft).Restore();
    }
}

public sealed class AuthoringSetupDto
{
    public required string Kind { get; set; }
    public required Guid NodeId { get; set; }
    public string? InstrumentSlot { get; set; }
    public string? Name { get; set; }
    public string? Message { get; set; }
    public string? RestorationActionId { get; set; }
    public string? RestorationInstructions { get; set; }
    public string? Title { get; set; }
    public string? StringFieldId { get; set; }
    public string? NumberFieldId { get; set; }
    public AuthoringWaitDto? Wait { get; set; }
    internal static AuthoringSetupDto From(SetupAction action) => action switch
    {
        IdentitySetup a => new() { Kind = "identity", NodeId = a.NodeId, InstrumentSlot = a.InstrumentSlot },
        OperatorPromptSetup { RequiresRestoration: true } a => new()
        {
            Kind = "restoration",
            NodeId = a.NodeId,
            Name = a.Name,
            Message = a.Message,
            RestorationActionId = a.RestorationActionId ?? "",
            RestorationInstructions = a.RestorationInstructions ?? "",
        },
        OperatorPromptSetup a => new() { Kind = "prompt", NodeId = a.NodeId, Name = a.Name, Message = a.Message },
        OperatorInputSetup a => new() { Kind = "input", NodeId = a.NodeId, Name = a.Name, Title = a.Title, Message = a.Message, StringFieldId = a.StringFieldId, NumberFieldId = a.NumberFieldId },
        TimedWaitSetup a => new() { Kind = "wait", NodeId = a.NodeId, Name = a.Wait.Name, Wait = AuthoringWaitDto.From(a.Wait) },
        _ => throw new InvalidDataException("Unknown setup variant.")
    };
    internal SetupAction ToAction() => (Kind switch
    {
        "identity" => (SetupAction)new IdentitySetup(Need(InstrumentSlot)),
        "restoration" => new OperatorPromptSetup(Need(Name), Need(Message))
        {
            RestorationActionId = Need(RestorationActionId),
            RestorationInstructions = Need(RestorationInstructions),
        },
        "prompt" when RestorationActionId is null && RestorationInstructions is null => new OperatorPromptSetup(Need(Name), Need(Message)),
        "input" => new OperatorInputSetup(Need(Name), Need(Title), Need(Message), StringFieldId, NumberFieldId),
        "wait" => new TimedWaitSetup(Need(Wait).ToDraft(Need(Name))),
        _ => throw new InvalidDataException($"Unknown setup discriminator '{Kind}'.")
    }) with
    { NodeId = NodeId };
    internal static T Need<T>(T? value) where T : class => value ?? throw new InvalidDataException("A required draft value is missing.");
}

public sealed class AuthoringWaitDto
{
    public required string Message { get; set; }
    public required double DurationSeconds { get; set; }
    public WaitSkipPolicy Skip { get; set; }
    public WaitPausePolicy Pause { get; set; }
    internal static AuthoringWaitDto From(TimedWaitDraft wait)
        => new() { Message = wait.Message, DurationSeconds = wait.DurationSeconds, Skip = wait.Skip, Pause = wait.Pause };
    internal TimedWaitDraft ToDraft(string name)
        => Enum.IsDefined(Skip) && Enum.IsDefined(Pause)
            ? new(name, AuthoringSetupDto.Need(Message), DurationSeconds, Skip, Pause)
            : throw new InvalidDataException($"Unknown skip or pause setting on the wait '{name}'.");
}

public sealed class AuthoringMeasureDto
{
    public required string Kind { get; set; }
    public required Guid NodeId { get; set; }
    public int? Count { get; set; }
    public AuthoringMeasureDto[]? Children { get; set; }
    public string? TypeName { get; set; }
    public string? XmlFragment { get; set; }
    public string? Name { get; set; }
    public string? ChannelKey { get; set; }
    public string? DisplayRole { get; set; }
    public string? YUnit { get; set; }
    public LimitSpec? Limits { get; set; }
    public HistorySpec? History { get; set; }
    public AuthoringSourceDto? Source { get; set; }
    public AuthoringWaitDto? Wait { get; set; }
    internal static AuthoringMeasureDto From(MeasureNode node) => node switch
    {
        SectionNode n => new() { Kind = "section", NodeId = n.NodeId, Name = n.Name, Children = [.. n.Children.Select(From)] },
        RepeatNode n => new() { Kind = "repeat", NodeId = n.NodeId, Count = n.Count, Children = [.. n.Children.Select(From)] },
        RawStepNode n => new() { Kind = "raw", NodeId = n.NodeId, TypeName = n.TypeName, XmlFragment = n.XmlFragment },
        MetricNode n => new() { Kind = "metric", NodeId = n.NodeId, Name = n.Metric.Name, ChannelKey = n.Metric.ChannelKey, DisplayRole = n.Metric.DisplayRole, YUnit = n.Metric.YUnit, Limits = n.Metric.Limits, History = n.Metric.History, Source = AuthoringSourceDto.From(n.Metric.Source) },
        WaitNode n => new() { Kind = "wait", NodeId = n.NodeId, Name = n.Wait.Name, Wait = AuthoringWaitDto.From(n.Wait) },
        _ => throw new InvalidDataException("Unknown measure variant.")
    };
    internal MeasureNode ToNode() => (Kind switch
    {
        "section" => new SectionNode(AuthoringSetupDto.Need(Name), AuthoringSetupDto.Need(Children).Select(n => n.ToNode()).ToArray()),
        "repeat" => (MeasureNode)new RepeatNode(Count ?? throw new InvalidDataException("Missing repeat count."), AuthoringSetupDto.Need(Children).Select(n => n.ToNode()).ToArray()),
        "raw" => new RawStepNode(AuthoringSetupDto.Need(TypeName), AuthoringSetupDto.Need(XmlFragment)),
        "metric" => new MetricNode(new(AuthoringSetupDto.Need(Name), AuthoringSetupDto.Need(ChannelKey), AuthoringSetupDto.Need(DisplayRole), AuthoringSetupDto.Need(YUnit), Limits, History, AuthoringSetupDto.Need(Source).ToSource())),
        "wait" => new WaitNode(AuthoringSetupDto.Need(Wait).ToDraft(AuthoringSetupDto.Need(Name))),
        _ => throw new InvalidDataException($"Unknown measure discriminator '{Kind}'.")
    }) with
    { NodeId = NodeId };
}

public sealed class AuthoringSourceDto
{
    public required string Kind { get; set; }
    public string? InstrumentSlot { get; set; }
    public string? FunctionId { get; set; }
    public Dictionary<string, string>? Settings { get; set; }
    public bool SettingsIgnoreCase { get; set; }
    public string? AlgorithmId { get; set; }
    public string[]? InputChannelKeys { get; set; }
    public string? Expression { get; set; }
    public string? InputChannelKey { get; set; }
    public double[]? Numerator { get; set; }
    public double[]? Denominator { get; set; }
    public double? TsSeconds { get; set; }
    public string? Method { get; set; }
    internal static AuthoringSourceDto From(MetricSource source) => source switch
    {
        MeasureSource s => new() { Kind = "measure", InstrumentSlot = s.InstrumentSlot, FunctionId = s.FunctionId, Settings = new(s.Settings, StringComparer.Ordinal), SettingsIgnoreCase = IgnoreCase(s.Settings) },
        AlgorithmSource s => new() { Kind = "algorithm", InstrumentSlot = s.InstrumentSlot, AlgorithmId = s.AlgorithmId, InputChannelKeys = [.. s.InputChannelKeys], Settings = new(s.Settings, StringComparer.Ordinal), SettingsIgnoreCase = IgnoreCase(s.Settings) },
        ExpressionAlgorithm s => new() { Kind = "expression", InputChannelKeys = [.. s.InputChannelKeys], Expression = s.Source },
        TransferFunctionAlgorithm s => new() { Kind = "transferFunction", InputChannelKey = s.InputChannelKey, Numerator = [.. s.Numerator], Denominator = [.. s.Denominator], TsSeconds = s.TsSeconds, Method = s.Method },
        _ => throw new InvalidDataException("Unknown source variant.")
    };
    private static bool IgnoreCase(IReadOnlyDictionary<string, string> settings) => settings switch
    {
        Dictionary<string, string> d => d.Comparer.Equals("a", "A"),
        SortedDictionary<string, string> d => d.Comparer.Compare("a", "A") == 0,
        SortedList<string, string> d => d.Comparer.Compare("a", "A") == 0,
        _ => false
    };
    internal MetricSource ToSource() => Kind switch
    {
        // A Formula Check is a formula, also where the file names its step, so that the preview and the recorded check calculate it too.
        "algorithm" or "measure" when AuthoringFunctionIds.BasicFormulaCheck == (Kind == "measure" ? FunctionId : AlgorithmId)
            => AuthoringSetupDto.Need(Settings) is { Count: 1 } settings && settings.GetValueOrDefault(nameof(FormulaCheckStep.Formula)) is { } formula
                ? new ExpressionAlgorithm(PlanCompiler.FormulaChannels(formula), formula)
                : throw new InvalidDataException("A Formula Check is stored with its formula only. Use the source kind 'expression' for it."),
        "measure" => new MeasureSource(AuthoringSetupDto.Need(InstrumentSlot), AuthoringSetupDto.Need(FunctionId), new Dictionary<string, string>(AuthoringSetupDto.Need(Settings), SettingsIgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)),
        "algorithm" => new AlgorithmSource(AuthoringSetupDto.Need(AlgorithmId), AuthoringSetupDto.Need(InputChannelKeys), new Dictionary<string, string>(AuthoringSetupDto.Need(Settings), SettingsIgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)) { InstrumentSlot = InstrumentSlot },
        "expression" => new ExpressionAlgorithm(AuthoringSetupDto.Need(InputChannelKeys), AuthoringSetupDto.Need(Expression)),
        "transferFunction" => new TransferFunctionAlgorithm(AuthoringSetupDto.Need(InputChannelKey), AuthoringSetupDto.Need(Numerator), AuthoringSetupDto.Need(Denominator), TsSeconds ?? throw new InvalidDataException("Missing sample time."), AuthoringSetupDto.Need(Method)),
        _ => throw new InvalidDataException($"Unknown source discriminator '{Kind}'.")
    };
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AuthoringDocumentDto))]
[JsonSerializable(typeof(AuthoringWorkspaceDto))]
public partial class AuthoringDocumentJsonContext : JsonSerializerContext;

public sealed record AuthoringWorkspaceDto
{
    public const int CurrentSchemaVersion = 1;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public long Revision { get; set; }
    public DateTimeOffset SavedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public required AuthoringManifest Manifest { get; set; }
}

public sealed class AuthoringCleanupDto
{
    public required Guid NodeId { get; set; }
    public bool IncludeSafeShutdown { get; set; }
    public required string[] InstrumentSlots { get; set; }
    public bool IncludeMeasureSlots { get; set; }
    internal static AuthoringCleanupDto From(CleanupPolicy policy) => new()
    {
        NodeId = policy.NodeId,
        IncludeSafeShutdown = policy.IncludeSafeShutdown,
        InstrumentSlots = [.. policy.InstrumentSlots],
        IncludeMeasureSlots = policy.IncludeMeasureSlots
    };
    internal CleanupPolicy ToPolicy() => new(IncludeSafeShutdown, AuthoringSetupDto.Need(InstrumentSlots), IncludeMeasureSlots) { NodeId = NodeId };
}
