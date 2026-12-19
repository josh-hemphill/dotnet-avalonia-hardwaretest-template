using HardwareTest.MachinePolicy;

namespace HardwareTest.Core.Settings;

/// Maps machine-owned policy into read-only effective settings. Callers that perform
/// privileged work reread the policy instead of trusting this UI projection.
public static class MachineSigningPolicyProjection
{
    public static string OperatorExecutablePath(string? baseDirectory = null)
    {
        var directory = Path.GetFullPath(baseDirectory ?? AppContext.BaseDirectory);
        var expected = Path.Combine(directory, OperatingSystem.IsWindows() ? "HardwareTest.exe" : "HardwareTest");
        var process = Environment.ProcessPath;
        if (baseDirectory is null && !string.IsNullOrWhiteSpace(process)
            && string.Equals(Path.GetDirectoryName(Path.GetFullPath(process)), directory,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return Path.GetFullPath(process);
        }
        return expected;
    }

    public static EffectiveMachinePolicy LoadCurrent()
        => MachinePolicyLoader.LoadForExecutable(OperatorExecutablePath());

    public static EffectiveMachinePolicy? TryLoadCurrent()
        => MachinePolicyLoader.TryLoadForExecutable(OperatorExecutablePath());

    public static string ReportSignerStatus(AppSettings settings)
    {
        try
        {
            var policy = settings.ReadSigningPolicy();
            if (policy is null || policy.ApprovedSignerThumbprints.Count == 0)
                return "No approved report signers configured.";
            if (policy.Mode != "production" || policy.SigningBackend == MachineSigningBackend.Disabled)
                return "Report signing is disabled.";
            return "Approved report signers configured.";
        }
        catch (Exception ex) when (ex is MachinePolicyException or IOException or UnauthorizedAccessException
            or InvalidDataException or ArgumentException or NotSupportedException)
        {
            return "Report signer policy is invalid or inaccessible.";
        }
    }

    public static void Apply(AppSettings settings, EffectiveMachinePolicy? policy)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.PhysicalSigningBackend = policy?.SigningBackend switch
        {
            MachineSigningBackend.Pkcs11 => PhysicalSigningBackend.Pkcs11,
            MachineSigningBackend.Windows => PhysicalSigningBackend.Windows,
            _ => PhysicalSigningBackend.Disabled,
        };
        settings.Pkcs11LibraryPath = policy?.ModulePath ?? string.Empty;
        settings.Pkcs11LibrarySha256 = policy?.ModuleSha256 ?? string.Empty;
        settings.ApprovedReportSignerThumbprints = [.. policy?.ApprovedSignerThumbprints ?? []];
        settings.MachinePolicyIdentity = policy?.Identity ?? string.Empty;
        settings.MachinePolicyGeneration = policy?.Generation ?? 0;
        settings.MachinePolicyInstallationPath = policy?.InstallationPath ?? string.Empty;
    }
}
