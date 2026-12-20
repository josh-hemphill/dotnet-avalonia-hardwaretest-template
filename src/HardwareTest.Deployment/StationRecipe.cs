using System.Text.Json.Serialization;

namespace HardwareTest.Deployment;

public sealed record StationRecipe
{
    public required int SchemaVersion { get; set; }
    public required string ReleaseLock { get; set; }
    public string ArchiveDirectory { get; set; } = ".";
    public required string ProgramId { get; set; }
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
    public StationNativeGpibSimulation? NativeGpibSimulation { get; set; }
    public StationSerialEndpointMapping[]? SerialEndpoints { get; set; }
    public StationReportPlotPolicy? ReportPlotPolicy { get; set; }
    public string[] ReportAssets { get; set; } = [];
    public StationArtifact[] Artifacts { get; set; } = [];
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
    int? SweepTimeoutMilliseconds = null, bool? UngatedZeroSpanNormalModeConfirmed = null, string? Preset = null)
{
    public bool EnableInterfaceClearOnSafetyStop { get; init; }
}

public sealed record StationSerialEndpointMapping(string Slot, string Address, int BaudRate = 115200, int TimeoutMilliseconds = 1000);

public sealed record StationReportPlotPolicy(bool EmbedPlots = true, int TypedCap = 4,
    bool LogFrequency = false, bool PrioritizeAcceptance = false);

public sealed record StationNativeGpibSimulation(string Source, string Sha256);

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

public sealed record StationProgramReceipt(string Id, string Plan, StationSmoke? Smoke, StationProgramApproval Program);
internal sealed record StationReceiptV1(int SchemaVersion, string Rid, string Release, string ReleaseSha256, string Plan,
    string[] PluginDirectories, StationSmoke? Smoke, StationProgramApproval Program, StationFile[] Files);
internal sealed record StationReceiptV2(int SchemaVersion, string Rid, string Release, string ReleaseSha256,
    StationProgramReceipt[] Programs, string[] PluginDirectories, StationFile[] Files);
public sealed record StationArtifactReceipt(string Name, StationArtifactKind Kind, string File, string Sha256, string StationReceiptSha256,
    DateTimeOffset VerifiedAt);
public sealed record StationSmokeRequest(string Plan, string EvidenceDirectory, string[] PluginDirectories, StationSmoke Smoke);
public sealed record StationSmokeReceipt(string RunId, string Result, int Samples, int EvaluatedRows, string[] Reports)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StationSmokeOutcome[]? Programs { get; init; }
}

public sealed record StationSmokeOutcome(string Id, string Result, string? RunId, string? Error);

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
public partial class StationDeploymentJson : JsonSerializerContext;

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(StationReceiptV1))]
[JsonSerializable(typeof(StationReceiptV2))]
internal partial class StationReceiptJson : JsonSerializerContext;

// These documents belong to the release and Authoring contracts and may add fields independently.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ReleasePin))]
[JsonSerializable(typeof(ReleaseIdentity))]
[JsonSerializable(typeof(PackedWorkspace))]
[JsonSerializable(typeof(ProgramHandoff))]
internal partial class DeploymentInputJson : JsonSerializerContext;
