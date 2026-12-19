using System.Security.Cryptography;
using HardwareTest.MachinePolicy;

namespace HardwareTest.Tests.Fixtures;

internal static class MachinePolicyFixture
{
    internal static Func<EffectiveMachinePolicy?> Signers(params string[] signers)
        => () => Policy() with { ApprovedSignerThumbprints = signers };

    internal static EffectiveMachinePolicy Policy(
        MachineSigningBackend backend = MachineSigningBackend.Pkcs11,
        string installation = "/installed/hardwaretest",
        string moduleRoot = "/approved",
        string modulePath = "/approved/module.so",
        string? moduleSha256 = null)
    {
        var bytes = NativeImage();
        return new EffectiveMachinePolicy(
            "/machine/policy.json", "POLICY-IDENTITY", 7, "station-a", "production",
            installation, "release-a", backend,
            moduleRoot, modulePath,
            moduleSha256 ?? Convert.ToHexString(SHA256.HashData(bytes)),
            [new string('A', 40)]);
    }

    internal sealed class NativeTrust : IMachineTrustProvider
    {
        private byte[] _currentBytes;
        private byte[]? _retainedBytes;
        internal NativeTrust(byte[]? bytes = null)
        {
            _currentBytes = bytes ?? NativeImage();
        }

        internal int OpenCount { get; private set; }
        internal Action? BeforeRevalidate { get; set; }
        internal bool Reject { get; set; }
        internal string RejectReason { get; set; } = "untrusted";
        internal string LoadPath { get; set; } = "/proc/self/fd/fixture";
        internal string CurrentSha256 => Convert.ToHexString(SHA256.HashData(_currentBytes));
        internal bool RetainsOpenedObject => _retainedBytes is not null
            && !ReferenceEquals(_retainedBytes, _currentBytes);

        internal void ReplaceWithHarmlessModule()
        {
            var replacement = _currentBytes.ToArray();
            replacement[^1] ^= 1;
            _currentBytes = replacement;
        }

        public ITrustedFileLease OpenRead(string path) => throw new NotSupportedException(path);

        public ITrustedNativeModuleLease OpenNativeModule(string root, string path, string expectedSha256)
        {
            OpenCount++;
            if (Reject) throw new MachinePolicyException($"Rejected {RejectReason} fixture module.");
            var retained = _currentBytes;
            _retainedBytes = retained;
            var actual = Convert.ToHexString(SHA256.HashData(retained));
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new MachinePolicyException("Fixture module digest mismatch.");
            return new NativeLease(path, LoadPath, actual, retained, () => BeforeRevalidate?.Invoke());
        }
    }

    private static byte[] NativeImage()
    {
        if (!OperatingSystem.IsMacOS())
            return File.ReadAllBytes(Environment.ProcessPath ?? typeof(MachinePolicyFixture).Assembly.Location);
        // The recording backend models a supported Linux device, not a Mach-O loader.
        // Supply only inert architecture metadata. No native library is loaded by this fake.
        var architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture;
        var header = new byte[20];
        "\u007fELF"u8.CopyTo(header);
        header[4] = 2;
        header[5] = 1;
        header[18] = architecture switch
        {
            System.Runtime.InteropServices.Architecture.Arm64 => 183,
            System.Runtime.InteropServices.Architecture.X64 => 62,
            _ => throw new PlatformNotSupportedException(),
        };
        return header;
    }

    private sealed class NativeLease(
        string canonicalPath,
        string loadPath,
        string sha256,
        byte[] bytes,
        Action revalidate) : ITrustedNativeModuleLease
    {
        private readonly MemoryStream _content = new(bytes, writable: false);
        public string CanonicalPath { get; } = canonicalPath;
        public string LoadPath { get; } = loadPath;
        public string Sha256 { get; } = sha256;
        public Stream Content => _content;
        public void Revalidate()
        {
            revalidate();
            _content.Position = 0;
            var actual = SHA256.HashData(_content);
            _content.Position = 0;
            if (!CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(Sha256)))
                throw new MachinePolicyException("Retained fixture module changed before loading.");
        }
        public void Dispose() => _content.Dispose();
    }
}
