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
            ReadSigningPolicy = MachinePolicyFixture.Signers(badge.Credential.Thumbprint!),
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
        var service = new FixtureReportAttestationService(proof == "embedded" ? badge.Broker : mock, store,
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

    [Theory]
    [InlineData(ReportKinds.Certification, "embedded")]
    [InlineData(ReportKinds.Certification, "mock")]
    [InlineData(ReportKinds.Certification, "presence")]
    [InlineData(ReportKinds.Status, "embedded")]
    [InlineData(ReportKinds.Status, "mock")]
    [InlineData(ReportKinds.Status, "presence")]
    public async Task Legacy_template_and_default_constructor_always_recompile_the_correct_proof(string kind, string proof)
    {
        using var temp = new TempDataDirectory();
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(temp.Path, "reports")).FullName,
            kind == ReportKinds.Status ? "test-report.typ" : "certification-report.typ");
        const string legacy = """
            #if sys.inputs.result == "Passed" [
              #if sys.inputs.executionScopeKind == "full-suite" [
                #text(fill: green)[*CERTIFIED PASS — full suite*]
              ]
            ]
            #if sys.inputs.attestationDetail != "" [
              == Certified by
              The person who certifies this report may differ from the session operator.
              - *Party:* #sys.inputs.attestationDetail
              Cryptographic proof, when used, is the detached attestation sidecar hashed to this PDF.
            ]
            """;
        await File.WriteAllTextAsync(path, legacy);
        using var badge = new WindowsSigningTests.Fixture();
        var store = new FileRunStore(temp.RunsDirectory);
        var settings = new AppSettings
        {
            DataDirectory = temp.Path,
            UseMockOperatorCredential = proof != "embedded",
            ReadSigningPolicy = MachinePolicyFixture.Signers(badge.Credential.Thumbprint!),
        };
        using var reports = new TypstReportService(store, settings);
        var run = new TestRunRecord
        {
            RunId = "legacy",
            ExecutionScope = RunExecutionScopes.FullSuite,
            StartedAt = DateTimeOffset.UtcNow,
            Result = RunResult.Passed,
        };
        var fromStation = Read(await reports.CompileReportAsync(run, kind));
        settings.ReportTemplates[kind] = Path.GetFileName(path);
        run.ReportTemplates = ReportTemplateSnapshot.Capture(store.GetRunDirectory(run.RunId), [kind],
            new Dictionary<string, string>(), null, settings);
        _ = Assert.Single(run.ReportTemplates);
        var working = Assert.Single(await reports.GenerateReportsAsync(run, [kind]));
        var unsigned = Read(await File.ReadAllBytesAsync(working.PdfPath));
        Assert.Equal(fromStation, unsigned);
        Assert.Contains("Unsigned working report", unsigned, StringComparison.Ordinal);
        Assert.DoesNotContain("CERTIFIED PASS", unsigned, StringComparison.Ordinal);
        var service = new FixtureReportAttestationService(proof == "embedded" ? badge.Broker : new MockOperatorCredentialBroker(), store, settings);
        var result = await service.AttestAsync(run, kind, proof == "embedded" ? badge.Credential : null, skipSigning: proof == "presence");
        Assert.True(result.Succeeded, result.Message);
        var issued = Assert.Single(run.Reports, r => ReportArtifactRoles.IsIssued(r.Role));
        var text = Read(await File.ReadAllBytesAsync(issued.PdfPath));
        Assert.Contains(proof switch
        {
            "embedded" => "Embedded PAdES signature",
            "mock" => "Mock detached HMAC",
            _ => "Badge presence only",
        }, text, StringComparison.Ordinal);
        Assert.Equal(proof == "embedded", text.Contains("CERTIFIED PASS", StringComparison.Ordinal));
        Assert.DoesNotContain("Unsigned working report", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Certified by", text, StringComparison.Ordinal);
        Assert.Equal(legacy, await File.ReadAllTextAsync(path));
        Assert.Equal(unsigned, Read(await File.ReadAllBytesAsync(working.PdfPath)));
    }

    [Fact]
    public async Task Unapproved_badge_never_reaches_acquisition_or_presence_fallback()
    {
        using var temp = new TempDataDirectory();
        using var badge = new WindowsSigningTests.Fixture();
        var service = new FixtureReportAttestationService(badge.Broker, new FileRunStore(temp.RunsDirectory),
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
