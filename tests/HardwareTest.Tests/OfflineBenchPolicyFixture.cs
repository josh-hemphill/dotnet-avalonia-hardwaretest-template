using System.Security.Cryptography;
using System.Text.Json;
using HardwareTest.MachinePolicy;
using HardwareTest.OpenTap.Host;

namespace HardwareTest.Tests;

internal static class OfflineBenchPolicyFixture
{
    internal static MachinePolicySnapshot Approve(byte[] manifestBytes, string root,
        OfflineBenchBundleManifest manifest)
    {
        var installation = Path.Combine(Path.GetFullPath(root), "policy-installation");
        var policy = new MachinePolicyV1
        {
            SchemaVersion = 1,
            StationId = "offline-test",
            StationMode = MachinePolicyStore.ProductionMode,
            InstallationDirectory = installation,
            Backend = "fixture",
            ModulePath = Path.Combine(installation, "module.dll"),
            ModuleSha256 = new string('1', 64),
            ApprovedSigners = ["fixture-release"],
            OfflineBundlePins =
            [
                new()
                {
                    ManifestSha256 = Convert.ToHexString(SHA256.HashData(manifestBytes)),
                    Signer = "fixture-release",
                    TargetOS = manifest.TargetOS,
                    TargetArchitecture = manifest.TargetArchitecture,
                    RequiredOperatorBuild = manifest.RequiredOperatorBuild,
                },
            ],
        };
        return MachinePolicyStore.ParseForTests(
            JsonSerializer.SerializeToUtf8Bytes(policy, MachinePolicyJsonContext.Default.MachinePolicyV1));
    }
}
