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
    bool AllowPresenceWhenSigningUnavailable = false);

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
