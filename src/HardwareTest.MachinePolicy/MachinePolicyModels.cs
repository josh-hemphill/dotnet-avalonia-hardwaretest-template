using System.Text.Json.Serialization;

namespace HardwareTest.MachinePolicy;

public enum MachineSigningBackend
{
    Disabled,
    Pkcs11,
    Windows,
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class StationMachinePolicyV1
{
    public int SchemaVersion { get; set; }
    public long Generation { get; set; }
    public string StationId { get; set; } = string.Empty;
    public string Mode { get; set; } = string.Empty;
    public string InstallationPath { get; set; } = string.Empty;
    public string ReleaseEvidencePath { get; set; } = string.Empty;
    public string ReleaseEvidenceSha256 { get; set; } = string.Empty;
    public bool AllowPresenceWhenSigningUnavailable { get; set; }
    public System.Text.Json.JsonElement? PhysicalAdmission { get; set; }
    public MachinePolicyV1? Packages { get; set; }
    public MachineSigningPolicyV1 Signing { get; set; } = new();
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class MachineSigningPolicyV1
{
    public string Backend { get; set; } = string.Empty;
    public string ModuleRoot { get; set; } = string.Empty;
    public string ModulePath { get; set; } = string.Empty;
    public string ModuleSha256 { get; set; } = string.Empty;
    public string[] ApprovedSignerThumbprints { get; set; } = [];
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class MachineReleaseEvidenceV1
{
    public int SchemaVersion { get; set; }
    public long Generation { get; set; }
    public string StationId { get; set; } = string.Empty;
    public string ReleaseId { get; set; } = string.Empty;
    public string InstallationPath { get; set; } = string.Empty;
    public string OperatorSha256 { get; set; } = string.Empty;
    public string WorkerSha256 { get; set; } = string.Empty;
    public bool Revoked { get; set; }
    public string ValidAfterUtc { get; set; } = string.Empty;
    public string ValidUntilUtc { get; set; } = string.Empty;
}

public sealed record EffectiveMachinePolicy(
    string PolicyPath,
    string Identity,
    long Generation,
    string StationId,
    string Mode,
    string InstallationPath,
    string ReleaseId,
    MachineSigningBackend SigningBackend,
    string ModuleRoot,
    string ModulePath,
    string ModuleSha256,
    IReadOnlyList<string> ApprovedSignerThumbprints,
    bool AllowPresenceWhenSigningUnavailable = false)
{
    internal string OperatorPath { get; init; } = string.Empty;
    internal string WorkerPath { get; init; } = string.Empty;
    internal string PolicySha256 { get; init; } = string.Empty;
}

public sealed class MachinePolicyException(string message, Exception? innerException = null) : Exception(message, innerException)
{
}

public interface ITrustedFileLease : IDisposable
{
    string CanonicalPath { get; }
    Stream Content { get; }
}

public interface ITrustedNativeModuleLease : IDisposable
{
    string CanonicalPath { get; }
    string LoadPath { get; }
    string Sha256 { get; }
    Stream Content { get; }
    void Revalidate();
}

public interface IMachineTrustProvider
{
    ITrustedFileLease OpenRead(string path);
    ITrustedNativeModuleLease OpenNativeModule(string root, string path, string expectedSha256);
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(StationMachinePolicyV1))]
[JsonSerializable(typeof(MachineReleaseEvidenceV1))]
internal sealed partial class MachinePolicyJsonContext : JsonSerializerContext;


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
internal partial class PackagePolicyJsonContext : JsonSerializerContext;
