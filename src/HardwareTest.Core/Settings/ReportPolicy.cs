using HardwareTest.Core.Settings;

namespace HardwareTest.MachinePolicy;

public static class MachinePolicyModes
{
    public const string Physical = "physical";
    public const string IsolatedNonProduction = "isolated-nonproduction";
}

public static class MachinePolicyPurposes
{
    public const string Operator = "operator";
    public const string ScriptedDiagnostic = "scripted-diagnostic";
}

public sealed record MachinePolicySnapshot(
    string PolicyVersion,
    string Digest,
    string StationId,
    string Mode,
    string Purpose,
    string InstallationRoot,
    string OperatorPath,
    string WorkerPath,
    bool UseMockCredential,
    bool UseMockVisa,
    bool AllowSimulation,
    IReadOnlyList<string> PhysicalSerialEndpoints,
    IReadOnlyList<string> PhysicalGpibEndpoints,
    bool RequireAttestation,
    bool AllowPresenceWhenSigningUnavailable,
    PhysicalSigningBackend SigningBackend,
    string? ModulePath,
    IReadOnlySet<string> ApprovedSignerThumbprints)
{
    public bool IsPhysical => string.Equals(Mode, MachinePolicyModes.Physical, StringComparison.Ordinal);

    public bool IsIsolatedNonProduction => string.Equals(Mode, MachinePolicyModes.IsolatedNonProduction, StringComparison.Ordinal)
        && UseMockCredential && UseMockVisa && !AllowSimulation
        && PhysicalSerialEndpoints.Count == 0 && PhysicalGpibEndpoints.Count == 0;

    /// <summary>Compatibility name; isolation is a protected profile property, not a scripted-run condition.</summary>
    public bool IsIsolatedDiagnostic => IsIsolatedNonProduction;

    public bool IsApprovedSigner(string? thumbprint)
        => IsPhysical && !string.IsNullOrWhiteSpace(thumbprint)
            && (ApprovedSignerThumbprints.Contains(NormalizeThumbprint(thumbprint)));

    public static string NormalizeThumbprint(string value)
        => MachinePolicyLoader.NormalizeCertificateThumbprint(value) ?? string.Empty;
}

public interface IMachinePolicyProvider
{
    /// <summary>Reopens and revalidates protected policy and pinned files for each security decision.</summary>
    MachinePolicySnapshot Capture();
}

public sealed class InstalledMachinePolicyProvider : IMachinePolicyProvider
{
    public MachinePolicySnapshot Capture()
    {
        var policy = MachineSigningPolicyProjection.LoadCurrent();
        var isolated = policy.Mode == MachinePolicyModes.IsolatedNonProduction;
        if (!isolated && policy.Mode != "production")
            throw new MachinePolicyException("This station does not authorize report actions.");

        var app = Path.Combine(policy.InstallationPath, "app");
        var suffix = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        return new MachinePolicySnapshot(
            policy.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
            policy.Identity, policy.StationId,
            isolated ? MachinePolicyModes.IsolatedNonProduction : MachinePolicyModes.Physical,
            MachinePolicyPurposes.Operator, policy.InstallationPath,
            Path.Combine(app, "HardwareTest" + suffix), Path.Combine(app, "HardwareTest.OpenTap.Worker" + suffix),
            isolated, isolated, false, [], [], true, policy.AllowPresenceWhenSigningUnavailable,
            policy.SigningBackend switch
            {
                MachineSigningBackend.Windows => PhysicalSigningBackend.Windows,
                MachineSigningBackend.Pkcs11 => PhysicalSigningBackend.Pkcs11,
                _ => PhysicalSigningBackend.Disabled,
            },
            policy.ModulePath, new HashSet<string>(policy.ApprovedSignerThumbprints, StringComparer.Ordinal));
    }
}
