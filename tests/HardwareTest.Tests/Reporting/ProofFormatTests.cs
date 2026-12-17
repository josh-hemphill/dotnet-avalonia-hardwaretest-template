using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Reporting.Pdf;
using HardwareTest.Tests.Credentials;
using HardwareTest.Tests.Fixtures;
using MiPdf;
using MiPdf.Text;
using Xunit;

namespace HardwareTest.Tests.Reporting;

public sealed class ProofFormatTests
{
    [Theory]
    [InlineData(ReportKinds.Certification, "embedded", "Embedded PAdES signature")]
    [InlineData(ReportKinds.Certification, "presence", "Badge presence only")]
    [InlineData(ReportKinds.Certification, "mock", "Mock detached HMAC")]
    [InlineData(ReportKinds.Status, "embedded", "Embedded PAdES signature")]
    [InlineData(ReportKinds.Status, "presence", "Badge presence only")]
    [InlineData(ReportKinds.Status, "mock", "Mock detached HMAC")]
    public async Task Issued_bytes_identify_the_actual_proof(string kind, string proof, string expected)
    {
        using var temp = new TempDataDirectory();
        using var badge = new WindowsSigningTests.Fixture();
        var store = new FileRunStore(temp.RunsDirectory);
        var settings = new AppSettings
        {
            EmbedPlotsInReport = false,
            UseMockOperatorCredential = proof != "embedded",
            ApprovedReportSignerThumbprints = [badge.Credential.Thumbprint!],
            AllowPresenceInLieuOfSigning = true,
        };
        using var reports = new TypstReportService(store, settings);
        var run = new TestRunRecord
        {
            RunId = "synthetic",
            PlanName = "Synthetic signing check",
            ExecutionScope = RunExecutionScopes.FullSuite,
            StartedAt = DateTimeOffset.UtcNow,
            Result = RunResult.Passed,
        };
        var original = await reports.CompileReportAsync(run, kind);
        Assert.Contains("Unsigned working report", Read(original), StringComparison.Ordinal);
        Assert.DoesNotContain("CERTIFIED PASS", Read(original), StringComparison.Ordinal);
        var mock = new MockOperatorCredentialBroker();
        var service = new ReportAttestationService(proof == "embedded" ? badge.Broker : mock, store,
            settings, reports: new Lazy<IReportService>(() => reports));
        var result = await service.AttestAsync(run, kind, proof == "embedded" ? badge.Credential : null, skipSigning: proof == "presence");
        Assert.True(result.Succeeded, result.Message);
        var issued = Assert.Single(run.Reports, r => ReportArtifactRoles.IsIssued(r.Role));
        var pdf = await File.ReadAllBytesAsync(issued.PdfPath);
        var text = Read(pdf);
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Unsigned working report", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Cryptographic proof, when used", text, StringComparison.Ordinal);
        var sidecarBytes = await File.ReadAllBytesAsync(result.Attestation!.SidecarPath!);
        var sidecar = JsonSerializer.Deserialize(sidecarBytes, AppJsonContext.Default.ReportAttestationSidecar)!;
        var stamp = sidecar.Attestation;
        Assert.Equal(Convert.ToHexString(SHA256.HashData(pdf)), stamp.PdfSha256, ignoreCase: true);
        if (proof == "embedded")
        {
            Assert.Equal(AttestationSignatureFormat.PadesBasic, stamp.SignatureFormat);
            Assert.True(PadesSignature.TryVerify(pdf, badge.Credential.Thumbprint, out var error), error);
            Assert.DoesNotContain("sidecar", text, StringComparison.OrdinalIgnoreCase);
        }
        else if (proof == "mock")
        {
            Assert.Equal(AttestationSignatureFormat.DetachedSidecar, stamp.SignatureFormat);
            var signed = Encoding.UTF8.GetBytes($"{stamp.PdfSha256}:{stamp.RunJsonSha256}");
            Assert.True(MockOperatorCredentialBroker.VerifyMockSignature(signed, Convert.FromBase64String(sidecar.SignatureBase64!)));
        }
        else
        {
            Assert.Null(sidecar.SignatureBase64);
            Assert.Contains("No digital signature", text, StringComparison.Ordinal);
        }

        if (Environment.GetEnvironmentVariable("HARDWARETEST_SIGNING_EVIDENCE") is { Length: > 0 } folder)
        {
            var prefix = Path.Combine(Directory.CreateDirectory(folder).FullName, kind + "-" + proof);
            await File.WriteAllBytesAsync(prefix + ".pdf", pdf);
            await File.WriteAllBytesAsync(prefix + ".attestation.json", sidecarBytes);
            if (proof == "mock") await File.WriteAllBytesAsync(Path.Combine(folder, kind + "-unsigned.pdf"), original);
        }
    }

    [Fact]
    public async Task Unapproved_badge_never_reaches_acquisition_or_presence_fallback()
    {
        using var temp = new TempDataDirectory();
        using var badge = new WindowsSigningTests.Fixture();
        var service = new ReportAttestationService(badge.Broker, new FileRunStore(temp.RunsDirectory),
            new AppSettings { AllowPresenceInLieuOfSigning = true });
        var run = new TestRunRecord { RunId = "blocked" };
        var result = await service.AttestAsync(run, ReportKinds.Certification, badge.Credential);
        Assert.False(result.Succeeded);
        Assert.Contains("not approved", result.Message, StringComparison.Ordinal);
        Assert.Empty(run.Attestations);
        Assert.Equal(0, badge.Native.AcquireCount);
    }

    private static string Read(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        return PdfTextExtractor.ExtractText(document);
    }
}
