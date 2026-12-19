using System.Security.Cryptography;
using System.Text.Json;
using HardwareTest.MachinePolicy;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Deployment;

public sealed class MachinePolicyTests
{
    [Theory]
    [InlineData("isolated-nonproduction", "production", true)]
    [InlineData("isolated-nonproduction", "authoring-development", false)]
    [InlineData("production", "authoring-development", false)]
    [InlineData("maintenance", "production", false)]
    [InlineData("maintenance", "authoring-development", true)]
    [InlineData("unknown", "production", false)]
    public void Station_mode_keeps_release_approval_separate_from_physical_permission(
        string station, string packages, bool accepted)
        => Assert.Equal(accepted, MachinePolicyStore.MatchesStationMode(station, packages));

    [Fact]
    public void Commissioning_and_signer_checks_accept_only_supported_certificate_identifiers()
    {
        var formatted = string.Join(":", Enumerable.Repeat("ab", 20));
        Assert.Equal(new string('A', 40), MachinePolicyLoader.NormalizeCertificateThumbprint(new string('a', 40)));
        var valid = PolicyFiles(signers: [formatted]);
        var normalized = string.Concat(Enumerable.Repeat("AB", 20));
        Assert.Equal(normalized, MachinePolicyLoader.NormalizeCertificateThumbprint(formatted));
        if (OperatingSystem.IsMacOS())
        {
            var denial = Assert.Throws<MachinePolicyException>(() => MachinePolicyLoader.LoadForExecutable(
                valid.OperatorPath, valid.Trust, valid.PolicyPath, valid.Now));
            Assert.Contains("PKCS#11 is disabled on macOS", denial.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(normalized, Assert.Single(MachinePolicyLoader.LoadForExecutable(
                valid.OperatorPath, valid.Trust, valid.PolicyPath, valid.Now).ApprovedSignerThumbprints));
        }
        foreach (var raw in new[] { new string('A', 64), formatted + "!", new string('A', 39) })
        {
            Assert.Null(MachinePolicyLoader.NormalizeCertificateThumbprint(raw));
            var invalid = PolicyFiles(signers: [raw]);
            _ = Assert.Throws<MachinePolicyException>(() => MachinePolicyLoader.LoadForExecutable(
                invalid.OperatorPath, invalid.Trust, invalid.PolicyPath, invalid.Now));
        }
    }

    [Fact]
    public void Authenticated_policy_pins_release_station_mode_and_executable_scope()
    {
        var fixture = PolicyFiles();
        var policy = MachinePolicyLoader.LoadForExecutable(
            fixture.OperatorPath, fixture.Trust, fixture.PolicyPath, fixture.Now);

        Assert.Equal("station-a", policy.StationId);
        Assert.Equal("release-a", policy.ReleaseId);
        Assert.Equal("production", policy.Mode);
        Assert.Equal(fixture.Installation, policy.InstallationPath);
        Assert.Equal(MachineSigningBackend.Disabled, policy.SigningBackend);
        Assert.False(string.IsNullOrWhiteSpace(policy.Identity));
    }

    [Fact]
    public void Optional_default_policy_probe_treats_only_missing_paths_as_unprovisioned()
    {
        var fixture = PolicyFiles();

        Assert.Null(MachinePolicyLoader.TryLoadForExecutable(
            fixture.OperatorPath, fixture.Trust, fixture.PolicyPath, fixture.Now,
            _ => throw new FileNotFoundException()));
        Assert.Null(MachinePolicyLoader.TryLoadForExecutable(
            fixture.OperatorPath, fixture.Trust, fixture.PolicyPath, fixture.Now,
            _ => throw new DirectoryNotFoundException()));
        Assert.Equal(0, fixture.Trust.OpenCount);
        _ = Assert.Throws<UnauthorizedAccessException>(() => MachinePolicyLoader.TryLoadForExecutable(
            fixture.OperatorPath, fixture.Trust, fixture.PolicyPath, fixture.Now,
            _ => throw new UnauthorizedAccessException()));
        Assert.Equal(0, fixture.Trust.OpenCount);

        var policy = MachinePolicyLoader.TryLoadForExecutable(
            fixture.OperatorPath, fixture.Trust, fixture.PolicyPath, fixture.Now,
            _ => FileAttributes.Normal);
        Assert.NotNull(policy);
        Assert.Equal(4, fixture.Trust.OpenCount);
    }

    [Fact]
    public void Mandatory_policy_absence_fails_through_the_trusted_open()
    {
        var fixture = PolicyFiles();
        fixture.Trust.Remove(fixture.PolicyPath);

        _ = Assert.Throws<FileNotFoundException>(() => MachinePolicyLoader.LoadForExecutable(
            fixture.OperatorPath, fixture.Trust, fixture.PolicyPath, fixture.Now));
    }

    [Theory]
    [InlineData(true, 7)]
    [InlineData(false, 6)]
    public void Revoked_or_stale_release_evidence_fails_closed(bool revoked, long evidenceGeneration)
    {
        var fixture = PolicyFiles(revoked, evidenceGeneration);

        var rejection = Assert.Throws<MachinePolicyException>(() => MachinePolicyLoader.LoadForExecutable(
            fixture.OperatorPath, fixture.Trust, fixture.PolicyPath, fixture.Now));

        Assert.Contains(revoked ? "revoked" : "stale", rejection.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Real_untrusted_temporary_directory_is_rejected()
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "policy.json");
        File.WriteAllText(path, "{}");

        _ = Assert.Throws<MachinePolicyException>(() => PlatformMachineTrustProvider.Instance.OpenRead(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Installed_report_policy_uses_the_validated_release_layout(bool offline)
    {
        using var folder = new TempDataDirectory();
        var fixture = PolicyFiles(offlineInstallation: offline ? folder.Path : null);
        var policy = MachinePolicyLoader.LoadForExecutable(
            fixture.OperatorPath, fixture.Trust, fixture.PolicyPath, fixture.Now);
        var report = InstalledMachinePolicyProvider.Project(policy);
        Assert.Equal(fixture.OperatorPath, report.OperatorPath);
        var wrong = new InstalledMachinePolicyProvider(() => policy, () => fixture.OperatorPath + ".other");
        _ = Assert.Throws<MachinePolicyException>(wrong.Capture);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(fixture.OperatorPath)!,
            OperatingSystem.IsWindows() ? "HardwareTest.OpenTap.Worker.exe" : "HardwareTest.OpenTap.Worker"), report.WorkerPath);
        _ = Assert.Throws<MachinePolicyException>(() => InstalledMachinePolicyProvider.Project(policy with { WorkerPath = "" }));
    }

    internal static Func<EffectiveMachinePolicy> InstalledSigningPolicy(string? offlineInstallation, Func<string[]> signers)
    {
        PolicyFixture Current() => PolicyFiles(signers: signers(), offlineInstallation: offlineInstallation);
        var path = Current().OperatorPath;
        return () =>
        {
            var fixture = Current();
            return MachinePolicyLoader.LoadForExecutable(path, fixture.Trust, fixture.PolicyPath, fixture.Now);
        };
    }

    internal static EffectiveMachinePolicy ReadSigningPolicy(params string[] signers)
    {
        var fixture = PolicyFiles(signers: signers);
        return MachinePolicyLoader.LoadForExecutable(fixture.OperatorPath, fixture.Trust, fixture.PolicyPath, fixture.Now);
    }

    private static PolicyFixture PolicyFiles(bool revoked = false, long evidenceGeneration = 7, string[]? signers = null, string? offlineInstallation = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "hardwaretest-machine-authority");
        var policyPath = Path.Combine(root, "policy.json");
        var evidencePath = Path.Combine(root, "release-evidence.json");
        var installation = offlineInstallation ?? Path.Combine(Path.GetTempPath(), "hardwaretest-approved-installation");
        if (offlineInstallation is not null)
            File.WriteAllText(Path.Combine(installation, "offline-bench-installation.json"), "{}");
        var binaries = offlineInstallation ?? Path.Combine(installation, "app");
        var operatorPath = Path.Combine(binaries, OperatingSystem.IsWindows() ? "HardwareTest.exe" : "HardwareTest");
        var workerPath = Path.Combine(binaries, OperatingSystem.IsWindows() ? "HardwareTest.OpenTap.Worker.exe" : "HardwareTest.OpenTap.Worker");
        var operatorBytes = "operator-v1"u8.ToArray();
        var workerBytes = "worker-v1"u8.ToArray();
        var evidence = new MachineReleaseEvidenceV1
        {
            SchemaVersion = 1,
            Generation = evidenceGeneration,
            StationId = "station-a",
            ReleaseId = "release-a",
            InstallationPath = installation,
            OperatorSha256 = Convert.ToHexString(SHA256.HashData(operatorBytes)),
            WorkerSha256 = Convert.ToHexString(SHA256.HashData(workerBytes)),
            Revoked = revoked,
            ValidAfterUtc = "2025-01-01T00:00:00Z",
            ValidUntilUtc = "2030-01-01T00:00:00Z",
        };
        var evidenceBytes = JsonSerializer.SerializeToUtf8Bytes(evidence, MachinePolicyJsonContext.Default.MachineReleaseEvidenceV1);
        var policy = new StationMachinePolicyV1
        {
            SchemaVersion = 1,
            Generation = 7,
            StationId = "station-a",
            Mode = "production",
            InstallationPath = installation,
            ReleaseEvidencePath = evidencePath,
            Packages = offlineInstallation is null ? null : new MachinePolicyV1
            {
                OfflineBundlePins = [new MachineOfflineBundlePin { ManifestSha256 = new string('1', 64) }],
            },
            ReleaseEvidenceSha256 = Convert.ToHexString(SHA256.HashData(evidenceBytes)),
            Signing = new MachineSigningPolicyV1
            {
                Backend = signers is null ? "Disabled" : OperatingSystem.IsWindows() ? "Windows" : "Pkcs11",
                ModuleRoot = root,
                ModulePath = Path.Combine(root, "fixture-module.so"),
                ModuleSha256 = new string('1', 64),
                ApprovedSignerThumbprints = signers ?? [],
            },
        };
        var policyBytes = JsonSerializer.SerializeToUtf8Bytes(policy, MachinePolicyJsonContext.Default.StationMachinePolicyV1);
        var trust = new MemoryTrust(new Dictionary<string, byte[]>(PathComparer)
        {
            [policyPath] = policyBytes,
            [evidencePath] = evidenceBytes,
            [operatorPath] = operatorBytes,
            [workerPath] = workerBytes,
        });
        return new(policyPath, installation, operatorPath, trust, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private sealed record PolicyFixture(
        string PolicyPath,
        string Installation,
        string OperatorPath,
        MemoryTrust Trust,
        DateTimeOffset Now);

    private sealed class MemoryTrust(Dictionary<string, byte[]> files) : IMachineTrustProvider
    {
        internal int OpenCount { get; private set; }
        internal void Remove(string path) => files.Remove(Path.GetFullPath(path));

        public ITrustedFileLease OpenRead(string path)
        {
            OpenCount++;
            path = Path.GetFullPath(path);
            if (!files.TryGetValue(path, out var bytes)) throw new FileNotFoundException("fixture", path);
            return new MemoryFile(path, bytes);
        }

        public ITrustedNativeModuleLease OpenNativeModule(string root, string path, string expectedSha256)
            => throw new NotSupportedException();
    }

    private sealed class MemoryFile(string path, byte[] bytes) : ITrustedFileLease
    {
        private readonly MemoryStream _content = new(bytes, writable: false);
        public string CanonicalPath { get; } = Path.GetFullPath(path);
        public Stream Content => _content;
        public void Dispose() => _content.Dispose();
    }
}
