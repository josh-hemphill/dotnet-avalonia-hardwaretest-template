using System.Text.Json;
using System.Text.Json.Serialization;

namespace HardwareTest.Deployment;

public sealed record StationRecipe
{
    public required int SchemaVersion { get; set; }
    public required string ReleaseLock { get; set; }
    public string ArchiveDirectory { get; set; } = ".";
    public required string ProgramId { get; set; }
    [JsonIgnore]
    internal StationScenarioSource[]? ScenarioSources { get; init; }
    internal StationScenario? SimulationApproval => ScenarioSources?.Single(item => item.ProgramId == ProgramId).Approval;
    public string? Workspace { get; set; }
    public string? AuthoringHome { get; set; }
    public StationWorkspacePackage[] WorkspacePackages { get; set; } = [];
    public Dictionary<string, string> WorkspacePackageLocks { get; set; } = new(StringComparer.Ordinal);
    public string? ProgramDirectory { get; set; }
    public string[] ProgramAssets { get; set; } = [];
    public StationPluginFile[] PluginFiles { get; set; } = [];
    public StationProductPlugin? ProductPlugin { get; set; }
    public string? StationSettings { get; set; }
    public StationNativeGpibEndpoint[]? NativeGpibEndpoints { get; set; }
    public StationNativeGpibSimulation? NativeGpibSimulation { get; set; }
    public StationSerialEndpointMapping[]? SerialEndpoints { get; set; }
    public StationReportPlotPolicy? ReportPlotPolicy { get; set; }
    public string[] ReportAssets { get; set; } = [];
    public StationSmoke? Smoke { get; set; }
    public StationArtifact[] Artifacts { get; set; } = [];
}

public sealed record StationRecipeV2
{
    public required int SchemaVersion { get; set; }
    public required string ReleaseLock { get; set; }
    public string ArchiveDirectory { get; set; } = ".";
    public StationPluginFile[] PluginFiles { get; set; } = [];
    public StationProductPlugin? ProductPlugin { get; set; }
    public string? StationSettings { get; set; }
    public StationNativeGpibEndpoint[]? NativeGpibEndpoints { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StationNativeGpibSimulation? NativeGpibSimulation { get; set; }
    public StationSerialEndpointMapping[]? SerialEndpoints { get; set; }
    public StationReportPlotPolicy? ReportPlotPolicy { get; set; }
    public string[] ReportAssets { get; set; } = [];
    public StationArtifact[] Artifacts { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StationScenarioSource[]? NativeGpibSimulations { get; set; }
    public required StationProgram[] Programs { get; set; }
}

public sealed record StationProgram
{
    public required string Id { get; set; }
    public string? Workspace { get; set; }
    public string? AuthoringHome { get; set; }
    public StationWorkspacePackage[] WorkspacePackages { get; set; } = [];
    public Dictionary<string, string> WorkspacePackageLocks { get; set; } = new(StringComparer.Ordinal);
    public string? ProgramDirectory { get; set; }
    public string[] ProgramAssets { get; set; } = [];
    public required StationSmoke Smoke { get; set; }
}

public sealed record StationNativeGpibEndpoint(string Address, bool AppendLineFeed = false,
    bool RequireTrailingLineFeed = false, int MaxMessageBytes = 65_536,
    string DriverId = "", string Channels = "", string Outputs = "", string Commissioning = "",
    int? SweepTimeoutMilliseconds = null, bool? UngatedZeroSpanNormalModeConfirmed = null, string? Preset = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? IoTimeoutMilliseconds = null)
{
    public bool EnableInterfaceClearOnSafetyStop { get; init; }
}

public sealed record StationSerialEndpointMapping(string Slot, string Address, int BaudRate = 115200, int TimeoutMilliseconds = 1000);

public sealed record StationReportPlotPolicy(bool EmbedPlots = true, int TypedCap = 4,
    bool LogFrequency = false, bool PrioritizeAcceptance = false);

public sealed record StationNativeGpibSimulation(string Source, string Sha256);
public sealed record StationScenarioSource(string ProgramId, string Scenario, string Source, string Sha256)
{
    internal StationScenario Approval => new(ProgramId, Scenario, Sha256.ToLowerInvariant());
}
public sealed record StationScenario(string ProgramId, string Scenario, string Sha256)
{
    internal string FileName => Core.Settings.NativeGpibSimulationContract.ScenarioFileName(Sha256);
    internal bool Valid => StationDeployment.ValidProgramId(ProgramId)
        && Core.Settings.NativeGpibSimulationContract.IsScenario(Scenario)
        && Core.Settings.NativeGpibSimulationContract.IsDigest(Sha256);
}

public sealed record StationWorkspacePackage(string Source, string Sha256, string? Rid = null);

public sealed record StationWorkspacePackageLock(int SchemaVersion, string Rid, StationLockedWorkspacePackage[] Packages);

public sealed record StationLockedWorkspacePackage(string Name, string Version, string Source, string Sha256);

public sealed record StationPluginFile(string Source, string Destination, string? Rid = null);
public sealed record StationProductPlugin(string Directory, string Assembly);

public sealed record StationSmoke
{
    public bool ConfirmPrompts { get; set; }
    public bool UseApprovedNativeGpibSimulation { get; set; }
    public int TimeoutSeconds { get; set; } = 90;
    public string DutSerial { get; set; } = "SMOKE";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DutPartNumber { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DutRevision { get; set; }
    public Dictionary<string, string> SessionFields { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Slots { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public StationPromptResponse[] Responses { get; set; } = [];
    public string[] RequireTables { get; set; } = [];
    public string[] Reports { get; set; } = ["status"];
}

public sealed record StationPromptResponse(Dictionary<string, string> Values, Guid? StepId = null, string? AcknowledgeSeverity = null);

public sealed record StationArtifact(string Name, StationArtifactKind Kind, string File, StationCommand Build, StationCommand Verify);
public enum StationArtifactKind { Installer, Image }
public sealed record StationCommand(string Executable, string[] Arguments);

public sealed record StationFile(string Path, string Sha256, int? UnixMode);
public sealed record StationProgramApproval(string ProgramId, string PlanPath, string PlanSha256,
    string SidecarPath, string SidecarSha256, string HandoffPath, string HandoffSha256);

[JsonConverter(typeof(StationReceiptConverter))]
public sealed record StationReceipt(int SchemaVersion, string Rid, string Release, string ReleaseSha256, string Plan,
    string[] PluginDirectories, StationSmoke? Smoke, StationProgramApproval Program, StationFile[] Files)
{
    // The legacy properties describe the first program. Always enumerate Programs for v2.
    [JsonIgnore]
    public StationProgramReceipt[] Programs
    {
        get => field ?? [new(Path.GetFileNameWithoutExtension(Plan), Plan, Smoke, Program)];
        init;
    }
}

public sealed record StationProgramReceipt(string Id, string Plan, StationSmoke? Smoke, StationProgramApproval Program)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StationScenario? Simulation { get; init; }
}
internal sealed record StationReceiptV1(int SchemaVersion, string Rid, string Release, string ReleaseSha256, string Plan,
    string[] PluginDirectories, StationSmoke? Smoke, StationProgramApproval Program, StationFile[] Files);
internal sealed record StationReceiptV2(int SchemaVersion, string Rid, string Release, string ReleaseSha256,
    StationProgramReceipt[] Programs, string[] PluginDirectories, StationFile[] Files);
public sealed record StationArtifactReceipt(string Name, StationArtifactKind Kind, string File, string Sha256, string StationReceiptSha256,
    DateTimeOffset VerifiedAt);
public sealed record StationSmokeRequest(string Plan, string EvidenceDirectory, string[] PluginDirectories, StationSmoke Smoke)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StationScenario? Simulation { get; init; }
}

/// A single run has a RunId. A batch has a BatchId and carries run IDs only in Programs.
[JsonConverter(typeof(StationSmokeReceiptConverter))]
public sealed record StationSmokeReceipt(string RunId, string Result, int Samples, int EvaluatedRows, string[] Reports)
{
    public int SchemaVersion => Programs is null ? 1 : 2;
    public string? BatchId { get; init; }
    public bool Complete { get; init; } = true;
    public StationSmokeOutcome[]? Programs { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StationScenario? Simulation { get; init; }

    internal static StationSmokeReceipt Batch(string batchId, StationSmokeOutcome[] programs, int samples, int rows, string[] reports)
    {
        var complete = programs.All(item => item.Result != "Omitted");
        var result = programs.Any(item => item.Result == "Failed") ? "Failed" : complete ? "Passed" : "Partial";
        return new(string.Empty, result, samples, rows, reports) { BatchId = batchId, Complete = complete, Programs = programs };
    }
}

internal sealed record StationSmokeReceiptV1(string RunId, string Result, int Samples, int EvaluatedRows, string[] Reports,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StationScenario? Simulation);
internal sealed record StationSmokeReceiptV2(int SchemaVersion, string BatchId, [property: JsonRequired] bool Complete,
    string Result, int Samples, int EvaluatedRows, string[] Reports, StationSmokeOutcome[] Programs);

// Keep the original single-run wire shape disjoint from a versioned batch.
internal sealed class StationSmokeReceiptConverter : JsonConverter<StationSmokeReceipt>
{
    public override StationSmokeReceipt Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a smoke receipt.");
        if (!root.TryGetProperty("schemaVersion", out _))
        {
            var run = root.Deserialize(StationReceiptJson.Default.StationSmokeReceiptV1)!;
            if (string.IsNullOrWhiteSpace(run.RunId) || string.IsNullOrWhiteSpace(run.Result) || run.Reports is null)
                throw new JsonException("Missing smoke run ID, result or reports.");
            if (run.Simulation is { Valid: false }) throw new JsonException("Invalid smoke run simulation.");
            return new(run.RunId, run.Result, run.Samples, run.EvaluatedRows, run.Reports) { Simulation = run.Simulation };
        }

        var batch = root.Deserialize(StationReceiptJson.Default.StationSmokeReceiptV2)!;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (batch.SchemaVersion != 2 || !Guid.TryParseExact(batch.BatchId, "N", out _) || batch.Reports is null
            || batch.Reports.Any(string.IsNullOrWhiteSpace)
            || batch.Samples < 0 || batch.EvaluatedRows < 0
            || batch.Programs is not { Length: > 0 and <= StationDeployment.MaximumPrograms }
            || batch.Programs.Any(item => item is null || !item.HasConsistentEvidence()
                || !StationDeployment.ValidProgramId(item.Id) || !ids.Add(item.Id)))
        {
            throw new JsonException("Invalid smoke batch receipt.");
        }
        var receipt = StationSmokeReceipt.Batch(batch.BatchId, batch.Programs, batch.Samples, batch.EvaluatedRows, batch.Reports);
        if (receipt.Complete != batch.Complete || receipt.Result != batch.Result)
            throw new JsonException("The smoke batch summary does not match its program outcomes.");
        return receipt;
    }

    public override void Write(Utf8JsonWriter writer, StationSmokeReceipt value, JsonSerializerOptions options)
    {
        if (value.Programs is null)
        {
            JsonSerializer.Serialize(writer, new StationSmokeReceiptV1(value.RunId, value.Result, value.Samples, value.EvaluatedRows,
                value.Reports, value.Simulation), StationReceiptJson.Default.StationSmokeReceiptV1);
        }
        else
        {
            JsonSerializer.Serialize(writer, new StationSmokeReceiptV2(2, value.BatchId ?? throw new JsonException("Missing batch ID."),
                value.Complete, value.Result, value.Samples, value.EvaluatedRows, value.Reports, value.Programs),
                StationReceiptJson.Default.StationSmokeReceiptV2);
        }
    }
}

public sealed record StationSmokeOutcome(string Id, string Result, string? RunId, string? Error)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StationScenario? Simulation { get; init; }

    internal static bool ValidRunId(string? id) =>
        id is { Length: > 0 and <= 128 } && StationProductPluginFiles.PortableSegment(id);

    internal bool HasConsistentEvidence()
    {
        if (Simulation is not null && (RunId is null || !Simulation.Valid || Simulation.ProgramId != Id)) return false;
        return Result switch
        {
            "Passed" => ValidRunId(RunId) && Error is null,
            "Failed" => RunId is null || ValidRunId(RunId),
            "Omitted" => RunId is null && Error is null,
            _ => false,
        };
    }
}

internal sealed record ReleasePin(string Tag, string Commit, string AppVersion, string Repository, ReleaseAsset[] Assets);
internal sealed record ReleaseAsset(string Rid, string File, string Sha256);
internal sealed record ReleaseIdentity(string Tag, string Commit, string AppVersion, string Repository, string Rid);
internal sealed record PackedWorkspace(string PackageName, string Version, string[] Files);

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(StationRecipe))]
[JsonSerializable(typeof(StationRecipeV2))]
[JsonSerializable(typeof(StationWorkspacePackageLock))]
[JsonSerializable(typeof(StationNativeGpibEndpoint[]))]
[JsonSerializable(typeof(StationSerialEndpointMapping[]))]
[JsonSerializable(typeof(StationReceipt))]
[JsonSerializable(typeof(StationProgramApproval))]
[JsonSerializable(typeof(StationProgramReceipt[]))]
[JsonSerializable(typeof(StationFile[]))]
[JsonSerializable(typeof(StationArtifactReceipt))]
[JsonSerializable(typeof(StationSmokeRequest))]
[JsonSerializable(typeof(StationSmokeReceipt))]
[JsonSerializable(typeof(StationSmokeOutcome[]))]
public partial class StationDeploymentJson : JsonSerializerContext;

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(StationReceiptV1))]
[JsonSerializable(typeof(StationReceiptV2))]
[JsonSerializable(typeof(StationSmokeReceiptV1))]
[JsonSerializable(typeof(StationSmokeReceiptV2))]
internal partial class StationReceiptJson : JsonSerializerContext;

// These documents belong to the release and Authoring contracts and may add fields independently.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ReleasePin))]
[JsonSerializable(typeof(ReleaseIdentity))]
[JsonSerializable(typeof(PackedWorkspace))]
[JsonSerializable(typeof(ProgramHandoff))]
internal partial class DeploymentInputJson : JsonSerializerContext;
