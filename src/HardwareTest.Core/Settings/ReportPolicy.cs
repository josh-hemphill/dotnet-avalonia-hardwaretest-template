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

public sealed record ReportPolicySnapshot(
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
    ReportPolicySnapshot Capture();
}

public sealed class InstalledMachinePolicyProvider : IMachinePolicyProvider
{
    private readonly Func<EffectiveMachinePolicy> _load;
    private readonly Func<string?> _operator;

    public InstalledMachinePolicyProvider() : this(MachineSigningPolicyProjection.LoadCurrent, () => Environment.ProcessPath) { }

    internal InstalledMachinePolicyProvider(Func<EffectiveMachinePolicy> load, Func<string?> currentOperator)
        => (_load, _operator) = (load, currentOperator);

    public ReportPolicySnapshot Capture()
    {
        var policy = Project(_load());
        var current = _operator() ?? throw new MachinePolicyException("Operator process path is unavailable.");
        if (!string.Equals(Path.GetFullPath(current), Path.GetFullPath(policy.OperatorPath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new MachinePolicyException("Running Operator path disagrees with protected machine policy.");
        return policy;
    }

    internal static ReportPolicySnapshot Project(EffectiveMachinePolicy policy)
    {
        var isolated = policy.Mode == MachinePolicyModes.IsolatedNonProduction;
        if (!isolated && policy.Mode != "production")
            throw new MachinePolicyException("This station does not authorize report actions.");

        if (string.IsNullOrWhiteSpace(policy.OperatorPath) || string.IsNullOrWhiteSpace(policy.WorkerPath))
            throw new MachinePolicyException("Missing validated release executable paths.");
        return new ReportPolicySnapshot(
            policy.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
            policy.Identity, policy.StationId,
            isolated ? MachinePolicyModes.IsolatedNonProduction : MachinePolicyModes.Physical,
            MachinePolicyPurposes.Operator, policy.InstallationPath,
            policy.OperatorPath, policy.WorkerPath,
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
