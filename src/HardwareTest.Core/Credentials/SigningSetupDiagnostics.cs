using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using HardwareTest.Core.Settings;
using HardwareTest.MachinePolicy;

namespace HardwareTest.Core.Credentials;

public sealed record SigningSetupDiagnostics(PhysicalSigningBackend Backend, string? ResolvedModule,
    string Architecture, bool Available, string Stage, ulong? NativeCode, string Message)
{
    /// Checks approved module identity or Windows Personal-store access. Never loads PKCS#11 code, enumerates cards, or authenticates.
    public static SigningSetupDiagnostics Check(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Check(Pkcs11ModuleResolver.ReadCurrentPolicy, PlatformMachineTrustProvider.Instance,
            OperatingSystem.IsWindows, () =>
        {
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        });
    }

    internal static SigningSetupDiagnostics Check(
        Func<EffectiveMachinePolicy> readPolicy,
        IMachineTrustProvider trust,
        Func<bool> isWindows,
        Action checkWindowsStore)
    {
        var architecture = RuntimeInformation.ProcessArchitecture.ToString();
        string? module = null;
        var backend = PhysicalSigningBackend.Disabled;
        var stage = "machine-policy";
        try
        {
            var policy = readPolicy();
            backend = policy.SigningBackend switch
            {
                MachineSigningBackend.Pkcs11 => PhysicalSigningBackend.Pkcs11,
                MachineSigningBackend.Windows => PhysicalSigningBackend.Windows,
                _ => PhysicalSigningBackend.Disabled,
            };
            if (backend == PhysicalSigningBackend.Disabled)
                return new(backend, null, architecture, false, stage, null, "Physical signing is disabled by machine policy.");
            if (backend == PhysicalSigningBackend.Windows)
            {
                stage = "windows-store";
                if (!isWindows()) return new(backend, null, architecture, false, stage, null, "Windows smart-card signing requires Windows.");
                checkWindowsStore();
                return new(backend, null, architecture, true, stage, null,
                    "Windows personal certificate store is accessible. Card key acquisition, native PIN dialogs, and signing have not been tested.");
            }
            stage = "module-approval";
            var approved = Pkcs11ModuleResolver.ResolveApproved(policy, trust);
            module = approved.Path;
            return new(backend, module, architecture, true, stage, null,
                $"Middleware policy, protected path, architecture, and sealed SHA-256 {approved.Sha256} are approved. Native code, card authentication, and signing have not been tested.");
        }
        catch (Exception ex) when (ex is MachinePolicyException or Pkcs11ModuleApprovalException
                                   or FileNotFoundException or PlatformNotSupportedException)
        {
            return new(backend, module, architecture, false, stage, null, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        if (stage == "windows-store")
        {
            return new(backend, null, architecture, false, stage, null,
            "Windows personal certificate store could not be opened. Card key acquisition and authentication have not been attempted.");
        }

        return new(backend, module, architecture, false, stage, null, "Signing setup could not be validated.");
    }

}
