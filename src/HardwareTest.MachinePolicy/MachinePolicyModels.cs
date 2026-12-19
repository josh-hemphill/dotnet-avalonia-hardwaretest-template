using System.Text.Json.Serialization;

namespace HardwareTest.MachinePolicy;

public sealed record MachinePolicyV1
{
    public int SchemaVersion { get; init; }
    public string StationId { get; init; } = string.Empty;
    public string StationMode { get; init; } = string.Empty;
    public string InstallationDirectory { get; init; } = string.Empty;
    public string Backend { get; init; } = string.Empty;
    public string ModulePath { get; init; } = string.Empty;
    public string ModuleSha256 { get; init; } = string.Empty;
    public string[] ApprovedSigners { get; init; } = [];
    public MachinePackagePin[] PackagePins { get; init; } = [];
    public MachineOfflineBundlePin[] OfflineBundlePins { get; init; } = [];
    public MachineReleasePin[] ReleasePins { get; init; } = [];
    public MachineAuthoringPin[] AuthoringPins { get; init; } = [];
    public MachineAuthoringDevelopment? AuthoringDevelopment { get; init; }
}

public sealed record MachinePackagePin
{
    public string Sha256 { get; init; } = string.Empty;
    public string Signer { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
}

public sealed record MachineOfflineBundlePin
{
    public string ManifestSha256 { get; init; } = string.Empty;
    public string Signer { get; init; } = string.Empty;
    public string TargetOS { get; init; } = string.Empty;
    public string TargetArchitecture { get; init; } = string.Empty;
    public string RequiredOperatorBuild { get; init; } = string.Empty;
}

public sealed record MachineReleasePin
{
    public string ReceiptSha256 { get; init; } = string.Empty;
    public string ReleaseSha256 { get; init; } = string.Empty;
    public string RuntimeIdentifier { get; init; } = string.Empty;
    public string Signer { get; init; } = string.Empty;
}

public sealed record MachineAuthoringPin
{
    public string ReleaseSha256 { get; init; } = string.Empty;
    public string RuntimeIdentifier { get; init; } = string.Empty;
    public string BuildHostSha256 { get; init; } = string.Empty;
    public string ToolSha256 { get; init; } = string.Empty;
    public string StageSha256 { get; init; } = string.Empty;
    public string RuntimeSha256 { get; init; } = string.Empty;
    public string HomeSha256 { get; init; } = string.Empty;
    public string Signer { get; init; } = string.Empty;
}

public sealed record MachineAuthoringDevelopment
{
    public bool AllowUnsignedPackages { get; init; }
    public string HomeRoot { get; init; } = string.Empty;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(MachinePolicyV1))]
internal partial class MachinePolicyJsonContext : JsonSerializerContext;
