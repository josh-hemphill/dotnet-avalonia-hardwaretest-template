using System.Security.Cryptography;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Settings;
using HardwareTest.MachinePolicy;
using HardwareTest.Reporting.Pdf;
using HardwareTest.Tests.Fixtures;
using HardwareTest.Tests.Reporting;
using Microsoft.Win32.SafeHandles;
using Net.Pkcs11Interop.Common;
using Xunit;

namespace HardwareTest.Tests.Credentials;

public sealed class Pkcs11OperatorCredentialBrokerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_module_reports_configuration_before_requesting_token_pin(bool pdf)
    {
        var result = await SignAsync(CreateBroker(), pdf, CapturedBadge());

        Assert.False(result.PinRequired);
        Assert.False(result.Succeeded);
        Assert.False(result.PresenceFallbackAllowed);
        Assert.Equal(CredentialFailureKind.ConfigurationError, result.FailureKind);
        Assert.Equal("module-approval", result.Stage);
    }

    [Fact]
    public void Operator_configured_module_is_not_a_policy_source()
    {
        var settings = new AppSettings
        {
            Pkcs11LibraryPath = Path.Combine(Path.GetTempPath(), "operator-module.dll"),
        };
        MachineSigningPolicyProjection.Apply(settings, null);
        Assert.Equal(PhysicalSigningBackend.Disabled, settings.PhysicalSigningBackend);
        Assert.Equal(string.Empty, settings.Pkcs11LibraryPath);
    }

    [Fact]
    public void Tampered_module_at_approved_path_fails_digest_validation()
    {
        var trust = new MachinePolicyFixture.NativeTrust();
        var policy = MachinePolicyFixture.Policy(moduleSha256: new string('0', 64));

        var rejection = Assert.Throws<Pkcs11ModuleApprovalException>(
            () => Pkcs11ModuleResolver.ResolveApproved(policy, trust));

        Assert.Equal(1, trust.OpenCount);
        Assert.NotNull(rejection.InnerException);
    }

    [Fact]
    public void Deployment_pinned_module_reaches_loader_with_recorded_identity()
    {
        var trust = new MachinePolicyFixture.NativeTrust { LoadPath = "/proc/self/fd/approved-fixture" };
        var policy = MachinePolicyFixture.Policy();
        string? loadedPath = null;

        var result = Pkcs11ModuleResolver.OpenApproved(
            policy,
            trust,
            path => loadedPath = path);

        Assert.Equal(trust.LoadPath, result);
        Assert.Equal(trust.LoadPath, loadedPath);
        Assert.Equal(1, trust.OpenCount);
    }

    [Theory]
    [InlineData("unowned")]
    [InlineData("linked")]
    [InlineData("remote")]
    [InlineData("changed")]
    [InlineData("mismatched")]
    public async Task Rejected_trust_boundary_invokes_no_native_loader(string rejection)
    {
        var trust = new MachinePolicyFixture.NativeTrust { Reject = true, RejectReason = rejection };
        var loads = 0;
        var broker = new Pkcs11OperatorCredentialBroker(
            () => MachinePolicyFixture.Policy(),
            _ => { loads++; return new PreparedPkcs11Tests.TestBackend(); },
            trust,
            presence: new MockOperatorCredentialBroker(),
            signPdf: PadesSignature.TrySign);

        var result = await broker.PrepareSigningAsync(CapturedBadge(), "1234");

        Assert.Null(result.Session);
        Assert.Equal(CredentialFailureKind.ConfigurationError, result.Failure!.FailureKind);
        Assert.Equal(0, loads);
    }

    [Fact]
    public void Replacement_at_validation_boundary_loads_only_the_approved_snapshot()
    {
        var loads = 0;
        var trust = new MachinePolicyFixture.NativeTrust { LoadPath = "/proc/self/fd/sealed-approved" };
        trust.BeforeRevalidate = trust.ReplaceWithHarmlessModule;

        var loaded = Pkcs11ModuleResolver.OpenApproved(MachinePolicyFixture.Policy(), trust, path =>
        {
            loads++;
            Assert.True(trust.RetainsOpenedObject);
            Assert.Equal(trust.LoadPath, path);
            return path;
        });

        Assert.Equal(trust.LoadPath, loaded);
        Assert.Equal(1, loads);
    }

    [Fact]
    public void Linux_sealed_image_survives_real_file_replacement_before_fake_load()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "approved.so");
        var approved = File.ReadAllBytes(Environment.ProcessPath!);
        File.WriteAllBytes(path, approved);
        var policy = MachinePolicyFixture.Policy(
            moduleRoot: temp.Path, modulePath: path,
            moduleSha256: Convert.ToHexString(SHA256.HashData(approved)));
        var trust = new FixtureFileTrust();
        var loads = 0;
        var loaded = Pkcs11ModuleResolver.OpenApproved(policy, trust, image =>
        {
            var replacement = path + ".replacement";
            File.WriteAllText(replacement, "unapproved");
            File.Move(replacement, path, overwrite: true);
            Assert.Equal("unapproved", File.ReadAllText(path));
            Assert.Equal($"/proc/self/fd/{trust.SealedImage!.DangerousGetHandle()}", image);
            Assert.False(trust.SealedImage.IsClosed);
            Assert.True(approved.AsSpan().SequenceEqual(File.ReadAllBytes(image)));
            return ++loads;
        });

        Assert.Equal(1, loaded);
        // Not the path: another test may already have opened a file under the same descriptor number.
        Assert.True(trust.SealedImage!.IsClosed);
        _ = Assert.Throws<Pkcs11ModuleApprovalException>(() =>
            Pkcs11ModuleResolver.OpenApproved(policy, trust, _ => ++loads));
        Assert.Equal(1, loads);
    }

    [Theory]
    [InlineData("fixed", 1)]
    [InlineData("whole", 1)]
    [InlineData("removable", 0)]
    [InlineData("missing", 0)]
    [InlineData("unknown", 0)]
    [InlineData("usb", 0)]
    [InlineData("virtual", 0)]
    [InlineData("mismatch", 0)]
    [InlineData("unresolved", 0)]
    public void Linux_module_media_uses_open_device_and_refuses_unverified_ext4(string scenario, int expected)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var temp = new TempDataDirectory();
        var path = Path.Combine(temp.Path, "approved.so");
        var approved = File.ReadAllBytes(Environment.ProcessPath!);
        File.WriteAllBytes(path, approved);
        var policy = MachinePolicyFixture.Policy(moduleRoot: temp.Path, modulePath: path,
            moduleSha256: Convert.ToHexString(SHA256.HashData(approved)));
        var sys = Path.Combine(temp.Path, "sys");
        var index = Directory.CreateDirectory(Path.Combine(sys, "dev", "block"));
        using var handle = File.OpenHandle(path);
        var key = LinuxBlockMedia.DeviceKey(PlatformMachineTrustProvider.LinuxTrust.DeviceNumber(handle));
        Assert.Equal("259:513", LinuxBlockMedia.DeviceKey((259UL << 8) | (2UL << 20) | 1));
        var location = scenario switch
        {
            "usb" => "pci0000:00/usb1/1-2/block/sda",
            "virtual" => "virtual/block/dm-0",
            "whole" => "pci0000:00/ata1/host0/target0/block/sda",
            _ => "pci0000:00/0000:01:00.0/nvme/nvme0/nvme0n1",
        };
        var disk = Directory.CreateDirectory(Path.Combine(sys, "devices", location));
        var node = scenario == "whole" ? disk : disk.CreateSubdirectory(disk.Name + "p1");
        if (scenario != "whole") File.WriteAllText(Path.Combine(node.FullName, "partition"), "1");
        if (scenario != "unresolved") Directory.CreateSymbolicLink(Path.Combine(index.FullName, key), node.FullName);
        File.WriteAllText(Path.Combine(node.FullName, "dev"), scenario == "mismatch" ? "wrong" : key);
        if (scenario != "missing") File.WriteAllText(Path.Combine(disk.FullName, "removable"),
            scenario switch { "removable" => "1", "unknown" => "?", _ => "0" });
        var loads = 0;
        var trust = new FixtureFileTrust(sys);
        int Load() => Pkcs11ModuleResolver.OpenApproved(policy, trust, _ => ++loads);
        if (expected == 1) Assert.Equal(1, Load());
        else _ = Assert.Throws<Pkcs11ModuleApprovalException>(() => Load());
        Assert.Equal(expected, loads);
    }

    // Real retained descriptor and sealing. The media fixtures substitute the mount metadata and sysfs.
    private sealed class FixtureFileTrust(string? sys = null) : IMachineTrustProvider
    {
        public SafeFileHandle? SealedImage { get; private set; }
        public ITrustedFileLease OpenRead(string path) => new FileLease(path);
        public ITrustedNativeModuleLease OpenNativeModule(string root, string path, string expectedSha256)
        {
            var lease = OpenRead(path);
            try
            {
                if (sys is not null)
                    LinuxBlockMedia.RequireFixed(PlatformMachineTrustProvider.LinuxTrust.DeviceNumber(
                        ((FileStream)lease.Content).SafeFileHandle), 0xEF53, sys);
            }
            catch { lease.Dispose(); throw; }
            var image = PlatformMachineTrustProvider.LinuxTrust.SealValidatedSource(lease, expectedSha256);
            SealedImage = ((FileStream)image.Content).SafeFileHandle;
            return image;
        }

        private sealed class FileLease(string path) : ITrustedFileLease
        {
            public string CanonicalPath => path;
            public Stream Content { get; } = File.OpenRead(path);
            public void Dispose() => Content.Dispose();
        }
    }

    [Fact]
    public void Stale_module_approval_fails_and_rotated_policy_opens_the_replacement()
    {
        var trust = new MachinePolicyFixture.NativeTrust();
        var stale = MachinePolicyFixture.Policy();
        trust.ReplaceWithHarmlessModule();
        var loads = 0;

        _ = Assert.Throws<Pkcs11ModuleApprovalException>(() =>
            Pkcs11ModuleResolver.OpenApproved(stale, trust, _ => ++loads));
        var rotated = MachinePolicyFixture.Policy(moduleSha256: trust.CurrentSha256);
        var result = Pkcs11ModuleResolver.OpenApproved(rotated, trust, _ => ++loads);

        Assert.Equal(1, result);
        Assert.Equal(1, loads);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "123456")]
    [InlineData(true, null)]
    [InlineData(true, "123456")]
    public async Task Missing_9c_thumbprint_fails_before_pin_and_allows_policy_fallback(bool pdf, string? pin)
    {
        var result = await SignAsync(CreateBroker(), pdf,
            new OperatorCredential { DisplayName = "Jane Certifier", Serial = "badge-1" }, pin);

        Assert.False(result.Succeeded);
        Assert.False(result.PinRequired);
        Assert.True(result.PresenceFallbackAllowed);
        Assert.Contains("cannot be bound safely", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void No_present_signing_candidates_allow_explicit_unavailable_policy_fallback()
    {
        var selection = Pkcs11OperatorCredentialBroker.SelectCapturedCertificate([], "001122");

        Assert.Null(selection.Index);
        Assert.NotNull(selection.Failure);
        Assert.False(selection.Failure.Succeeded);
        Assert.True(selection.Failure.PresenceFallbackAllowed);
    }

    [Fact]
    public void Different_signing_certificate_is_a_failure_without_policy_fallback()
    {
        var selection = Pkcs11OperatorCredentialBroker.SelectCapturedCertificate(["AABBCC"], "001122");

        Assert.Null(selection.Index);
        Assert.NotNull(selection.Failure);
        Assert.False(selection.Failure.Succeeded);
        Assert.False(selection.Failure.PresenceFallbackAllowed);
        Assert.Contains("does not match", selection.Failure.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Duplicate_captured_certificates_are_ambiguous_without_policy_fallback()
    {
        var selection = Pkcs11OperatorCredentialBroker.SelectCapturedCertificate(["AABBCC", "aabbcc"], "AABBCC");

        Assert.Null(selection.Index);
        Assert.NotNull(selection.Failure);
        Assert.False(selection.Failure.PresenceFallbackAllowed);
        Assert.Contains("More than one", selection.Failure.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Unique_captured_certificate_is_selected_among_other_badges_case_insensitively()
    {
        var selection = Pkcs11OperatorCredentialBroker.SelectCapturedCertificate(["001122", "aabbcc", "DDEEFF"], "AABBCC");

        Assert.Equal(1, selection.Index);
        Assert.Null(selection.Failure);
    }

    [Fact]
    public void Signing_candidates_never_substitute_for_missing_captured_identity()
    {
        var selection = Pkcs11OperatorCredentialBroker.SelectCapturedCertificate(["AABBCC"], null);

        Assert.Null(selection.Index);
        Assert.NotNull(selection.Failure);
        Assert.True(selection.Failure.PresenceFallbackAllowed);
        Assert.Contains("cannot be bound safely", selection.Failure.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CKR.CKR_PIN_INCORRECT, CredentialFailureKind.WrongPin)]
    [InlineData(CKR.CKR_PIN_LOCKED, CredentialFailureKind.PinLocked)]
    [InlineData(CKR.CKR_USER_NOT_LOGGED_IN, CredentialFailureKind.SigningFailed)]
    public void Native_pin_errors_are_terminal_and_never_allow_presence_fallback(CKR code, CredentialFailureKind expected)
    {
        var result = Pkcs11OperatorCredentialBroker.MapFailure(
            new InvalidOperationException("Provider failed.", new Pkcs11Exception("C_Login", code)), "authentication");
        Assert.Equal(expected, result.FailureKind);
        Assert.False(result.PinRequired);
        Assert.False(result.PresenceFallbackAllowed);
        Assert.Equal((ulong)code, result.NativeCode);
    }

    [Fact]
    public void Generic_provider_message_cannot_be_classified_as_a_native_pin_request()
    {
        var result = Pkcs11OperatorCredentialBroker.MapFailure(new Exception("CKR_PIN_INCORRECT"), "signing");
        Assert.Equal(CredentialFailureKind.SigningFailed, result.FailureKind);
        Assert.False(result.PinRequired);
        Assert.False(result.PresenceFallbackAllowed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Signing_waits_for_presence_io_and_honors_cancellation(bool pdf)
    {
        var presence = new BlockingPresenceBroker();
        var broker = CreateBroker(presence);
        var capture = broker.WaitForPresenceAsync(TimeSpan.FromSeconds(30));
        await presence.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cts = new CancellationTokenSource();

        try
        {
            var signing = SignAsync(broker, pdf, CapturedBadge(), "123456", cts.Token);
            Assert.False(signing.IsCompleted);
            cts.Cancel();
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => signing);
        }
        finally
        {
            _ = presence.Release.TrySetResult();
            Assert.True((await capture).Succeeded);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Already_cancelled_signing_does_not_request_pin_or_access_module(bool pdf)
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => SignAsync(CreateBroker(), pdf, CapturedBadge(), cancellationToken: cts.Token));
    }

    [Fact]
    public void Setup_diagnostics_ignores_operator_path_without_identity_or_pin()
    {
        var result = SigningSetupDiagnostics.Check(new AppSettings { Pkcs11LibraryPath = "invalid\0module" });
        Assert.False(result.Available); Assert.Equal("machine-policy", result.Stage);
        Assert.DoesNotContain("invalid", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(System.Runtime.InteropServices.Architecture.X86, (ushort)0x14c)]
    [InlineData(System.Runtime.InteropServices.Architecture.X64, (ushort)0x8664)]
    [InlineData(System.Runtime.InteropServices.Architecture.Arm64, (ushort)0xaa64)]
    public void Module_pe_machine_must_match_process_architecture(System.Runtime.InteropServices.Architecture architecture, ushort machine)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll");
        try
        {
            var image = File.ReadAllBytes(typeof(Pkcs11OperatorCredentialBroker).Assembly.Location);
            var peOffset = BitConverter.ToInt32(image, 0x3c);
            BitConverter.GetBytes(machine).CopyTo(image, peOffset + 4);
            File.WriteAllBytes(path, image);
            Assert.True(Pkcs11ModuleResolver.IsCompatibleArchitecture(path, architecture));
            var wrong = architecture == System.Runtime.InteropServices.Architecture.X86 ? System.Runtime.InteropServices.Architecture.X64 : System.Runtime.InteropServices.Architecture.X86;
            Assert.False(Pkcs11ModuleResolver.IsCompatibleArchitecture(path, wrong));
        }
        finally { File.Delete(path); }
    }

    private static Pkcs11OperatorCredentialBroker CreateBroker(IOperatorCredentialPresenceBroker? presence = null)
        => new(() => MachinePolicyFixture.Policy(), _ => throw new DllNotFoundException(),
            new MachinePolicyFixture.NativeTrust { Reject = true }, presence: presence, signPdf: PadesSignature.TrySign);

    private static OperatorCredential CapturedBadge()
        => new() { DisplayName = "Jane Certifier", Serial = "badge-1", Thumbprint = "001122" };

    private static Task<CredentialSignResult> SignAsync(
        Pkcs11OperatorCredentialBroker broker,
        bool pdf,
        OperatorCredential credential,
        string? pin = null,
        CancellationToken cancellationToken = default)
        => pdf
            ? broker.TrySignPdfAsync(PdfTestFixture.CreateMinimalPdf(), credential, pin,
                cancellationToken: cancellationToken)
            : broker.TrySignPayloadAsync("probe"u8.ToArray(), credential, pin, cancellationToken);

    private sealed class BlockingPresenceBroker : IOperatorCredentialPresenceBroker
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string StatusText => "Test presence.";

        public async Task<CredentialCaptureResult> WaitForPresenceAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            _ = timeout;
            _ = Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new CredentialCaptureResult { Credential = CapturedBadge() };
        }
    }
}
