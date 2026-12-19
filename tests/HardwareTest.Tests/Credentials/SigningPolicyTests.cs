using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Reporting.Pdf;
using HardwareTest.Tests.Fixtures;
using HardwareTest.Tests.Reporting;
using HardwareTest.Tests.Time;
using Xunit;

namespace HardwareTest.Tests.Credentials;

public sealed class SigningPolicyTests
{
    private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(36000000000L, true)]
    [InlineData(36000000001L, false)]
    public async Task Clock_bounds_apply_at_both_providers_before_authentication(long ticks, bool accepted)
        => await CheckProfileAsync(null, Epoch.AddTicks(ticks), accepted);

    [Theory]
    [InlineData("03020780", true)]
    [InlineData("03020640", true)]
    [InlineData("030205A0", true)]
    [InlineData("03020520", false)]
    [InlineData("03020000", false)]
    [InlineData("0302078000", false)]
    [InlineData("03020880", false)]
    [InlineData("0303008000", false)]
    [InlineData("0500", false)]
    public async Task Key_usage_is_checked_even_when_noncritical(string encoded, bool accepted)
        => await CheckProfileAsync(new X509Extension("2.5.29.15", Convert.FromHexString(encoded), false), Epoch, accepted);

    [Theory]
    [InlineData("1.3.6.1.5.5.7.3.36", true)]
    [InlineData("1.3.6.1.4.1.311.10.3.12", true)]
    [InlineData("2.5.29.37.0", true)]
    [InlineData("1.3.6.1.5.5.7.3.4", false)]
    [InlineData("1.3.6.1.5.5.7.3.1", false)]
    [InlineData("1.3.6.1.5.5.7.3.2", false)]
    public async Task Explicit_extended_usage_must_permit_document_signing(string oid, bool accepted)
        => await CheckProfileAsync(new X509EnhancedKeyUsageExtension([new Oid(oid)], true), Epoch, accepted);

    [Theory]
    [InlineData("1.3.6.1.5.5.7.3.2", false)]
    [InlineData("1.3.6.1.5.5.7.3.36", true)]
    [InlineData("1.3.6.1.4.1.311.10.3.12", true)]
    [InlineData("2.5.29.37.0", true)]
    public async Task Email_protection_needs_a_permitted_usage_in_the_same_list(string additional, bool accepted)
        => await CheckProfileAsync(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.4"), new Oid(additional)], false), Epoch, accepted);

    [Fact]
    public async Task Report_pin_cannot_override_email_only_usage_or_downgrade_to_presence()
    {
        using var temp = new TempDataDirectory();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Email signing fixture", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.NonRepudiation, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.4")], false));
        using var cert = request.CreateSelfSigned(Epoch, Epoch.AddHours(1));
        var credential = new OperatorCredential { Thumbprint = cert.Thumbprint, Serial = "fixture" };
        var clock = new FakeClock(Epoch);
        var native = new WindowsSigningTests.Native(null, key);
        var windows = new WindowsOperatorCredentialBroker(native, new WindowsSigningTests.Source(cert.RawData),
            new WindowsSigningTests.Owner(), clock, isWindows: () => true, signPdf: PadesSignature.TrySign);
        using var token = new PreparedPkcs11Tests.TestToken(true, 256) { PublicDer = cert.RawData };
        var settings = new AppSettings { AllowPresenceInLieuOfSigning = true, ReadSigningPolicy = MachinePolicyFixture.Signers(cert.Thumbprint) };
        var store = new FileRunStore(temp.RunsDirectory);
        foreach (var broker in new IOperatorCredentialBroker[] { windows, Pkcs(token, clock) })
        {
            var run = new TestRunRecord { RunId = "email-only", PlanName = "test", StartedAt = Epoch, Result = RunResult.Passed };
            var service = new FixtureReportAttestationService(broker, store, settings, clock);
            var result = await service.AttestAsync(run, ReportKinds.Certification, credential, "1234");
            Assert.False(result.Succeeded);
            Assert.Contains("extended key usage", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(run.Attestations);
            Assert.Empty(run.Reports);
        }
        Assert.Equal(0, native.AcquireCount);
        Assert.Equal(0, token.LoginCount);
        Assert.Equal(0, native.SignCount);
        Assert.Equal(0, token.SignCount);
    }

    [Fact]
    public async Task A_certificate_authority_cannot_sign_as_a_badge()
        => await CheckProfileAsync(new X509BasicConstraintsExtension(true, false, 0, true), Epoch, false);

    [Fact]
    public async Task Broken_extended_usage_is_terminal()
        => await CheckProfileAsync(new X509Extension("2.5.29.37", [0x30, 0], false), Epoch, false);

    internal static X509Certificate2 CreateSigningLeaf(CertificateRequest request)
    {
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    [Fact]
    public async Task Missing_key_usage_is_terminal_even_with_document_signing_eku()
    {
        await CheckProfileAsync(null, Epoch, false, omitUsage: true);
        await CheckProfileAsync(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.36")], false), Epoch, false, omitUsage: true);
    }

    private static async Task CheckProfileAsync(X509Extension? extension, DateTimeOffset at, bool accepted, bool omitUsage = false)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=Signing fixture", key, HashAlgorithmName.SHA256);
        if (!omitUsage && extension?.Oid?.Value != "2.5.29.15")
            csr.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        if (extension is not null) csr.CertificateExtensions.Add(extension);
        using var cert = csr.Create(csr.SubjectName, X509SignatureGenerator.CreateForECDsa(key), Epoch, Epoch.AddHours(1), [1]);
        var credential = new OperatorCredential { Thumbprint = cert.Thumbprint, Serial = "fixture" };
        var clock = new FakeClock(at);
        var native = new WindowsSigningTests.Native(null, key);
        var windows = new WindowsOperatorCredentialBroker(native, new WindowsSigningTests.Source(cert.RawData),
            new WindowsSigningTests.Owner(), clock, isWindows: () => true, signPdf: PadesSignature.TrySign);
        var payload = await windows.TrySignPayloadAsync("message"u8.ToArray(), credential);
        Assert.Equal(accepted ? 1 : 0, native.AcquireCount);
        Assert.Equal(accepted, payload.Succeeded);
        Assert.False(payload.PresenceFallbackAllowed);
        using var token = new PreparedPkcs11Tests.TestToken(true, 256) { PublicDer = cert.RawData };
        var prepared = await Pkcs(token, clock).PrepareSigningAsync(credential, "1234");
        using var session = prepared.Session;
        Assert.Equal(accepted ? 1 : 0, token.LoginCount);
        Assert.Equal(accepted, session is not null);
        Assert.Equal(accepted, token.Bound);
        if (!accepted)
        {
            Assert.Equal("certificate-policy", payload.Stage);
            Assert.Equal("certificate-policy", prepared.Failure!.Stage);
            Assert.False(prepared.Failure.PresenceFallbackAllowed);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Neither_prepared_provider_can_backdate_a_signature_after_expiry(bool embedded)
    {
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        using var win = new WindowsSigningTests.Fixture();
        var windows = new WindowsOperatorCredentialBroker(win.Native, win.Source, new WindowsSigningTests.Owner(),
            clock, isWindows: () => true, signPdf: PadesSignature.TrySign);
        using var token = new PreparedPkcs11Tests.TestToken(true);
        using var selected = (await windows.PrepareSigningAsync(win.Credential)).Session!;
        using var other = (await Pkcs(token, clock).PrepareSigningAsync(token.Credential, "1234")).Session!;
        var earlier = clock.UtcNow;
        clock.Advance(TimeSpan.FromDays(3));
        foreach (var (provider, credential) in new[] { (selected, win.Credential), (other, token.Credential) })
        {
            var result = embedded
                ? await ((IEmbeddedPdfSigningBroker)provider).TrySignPdfAsync(PdfTestFixture.CreateMinimalPdf(), credential, signingTime: earlier)
                : await provider.TrySignPayloadAsync("payload"u8.ToArray(), credential);
            Assert.False(result.Succeeded);
            Assert.False(result.PresenceFallbackAllowed);
            Assert.Equal("certificate-policy", result.Stage);
        }
        Assert.Equal(0, win.Native.SignCount);
        Assert.Equal(0, token.SignCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Expiry_inside_native_dialog_cannot_publish_or_downgrade(bool duringAcquisition)
    {
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        using var temp = new TempDataDirectory();
        using var win = new WindowsSigningTests.Fixture();
        var windows = new WindowsOperatorCredentialBroker(win.Native, win.Source, new WindowsSigningTests.Owner(),
            clock, isWindows: () => true, signPdf: PadesSignature.TrySign);
        using var token = new PreparedPkcs11Tests.TestToken();
        void Delay()
        {
            clock.Advance(TimeSpan.FromDays(3));
        }

        if (duringAcquisition) win.Native.BeforeAcquire = token.BeforeLogin = Delay;
        else win.Native.BeforeSign = token.BeforeSign = Delay;
        var store = new FileRunStore(temp.RunsDirectory);
        foreach (var (broker, identity) in new (IOperatorCredentialBroker, OperatorCredential)[] { (windows, win.Credential), (Pkcs(token, clock), token.Credential) })
        {
            clock.UtcNow = DateTimeOffset.UtcNow;
            var run = new TestRunRecord { RunId = identity.Serial, PlanName = "training", StartedAt = clock.UtcNow, Result = RunResult.Passed };
            var settings = new AppSettings { AllowPresenceInLieuOfSigning = true, ReadSigningPolicy = MachinePolicyFixture.Signers(identity.Thumbprint!) };
            using var reports = new TypstReportService(store, settings);
            var service = new FixtureReportAttestationService(broker, store, settings, clock, new Lazy<IReportService>(() => reports));
            var result = await service.AttestAsync(run, ReportKinds.Certification, identity, "1234");
            Assert.False(result.Succeeded);
            Assert.Contains("certificate", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(run.Attestations);
            Assert.Empty(run.Reports);
        }
        Assert.Equal(duringAcquisition ? 0 : 1, win.Native.SignCount);
        Assert.Equal(duringAcquisition ? 0 : 1, token.SignCount);
        Assert.Equal(1, win.Native.ReleaseCount);
        Assert.True(token.Closed);
    }

    private static Pkcs11OperatorCredentialBroker Pkcs(PreparedPkcs11Tests.TestToken token, FakeClock clock)
        => new(() => MachinePolicyFixture.Policy(), _ => new PreparedPkcs11Tests.TestBackend(token),
            new MachinePolicyFixture.NativeTrust(), clock, signPdf: PadesSignature.TrySign);
}
