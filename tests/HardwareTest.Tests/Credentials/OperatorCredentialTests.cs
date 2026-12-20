using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Time;
using HardwareTest.MachinePolicy;
using HardwareTest.Reporting.Pdf;
using HardwareTest.Tests.Fixtures;
using HardwareTest.Tests.Reporting;
using HardwareTest.Tests.Time;
using PCSC;
using PCSC.Exceptions;
using Xunit;

namespace HardwareTest.Tests.Credentials;

public sealed class MockOperatorCredentialBrokerTests
{
    [Fact]
    public async Task WaitForPresence_returns_mock_identity()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 8, 28, 12, 0, 0, TimeSpan.Zero));
        var broker = new MockOperatorCredentialBroker(clock, canSign: true, transport: CredentialTransport.Contact);
        var result = await broker.WaitForPresenceAsync(TimeSpan.FromSeconds(1));
        Assert.True(result.Succeeded);
        Assert.Equal(MockOperatorCredentialBroker.MockSerial, result.Credential!.Serial);
        Assert.Equal(MockOperatorCredentialBroker.MockDisplayName, result.Credential.DisplayName);
        Assert.Equal(CredentialTransport.Contact, result.Credential.Transport);
        Assert.Equal(clock.UtcNow, result.Credential.CapturedAt);
        Assert.True(broker.CanSign);
        Assert.Equal(MockOperatorCredentialBroker.MockAlgorithm, broker.SigningAlgorithm);
    }

    [Fact]
    public async Task TrySign_hmac_verifies_when_can_sign()
    {
        var broker = new MockOperatorCredentialBroker(canSign: true);
        var capture = await broker.WaitForPresenceAsync(TimeSpan.FromSeconds(1));
        var payload = "pdf:run"u8.ToArray();
        var signature = await broker.TrySignPayloadAsync(payload, capture.Credential!);
        Assert.True(signature.Succeeded);
        Assert.True(MockOperatorCredentialBroker.VerifyMockSignature(payload, signature.Signature!));
    }

    [Fact]
    public async Task TrySign_returns_null_when_presence_only()
    {
        var broker = new MockOperatorCredentialBroker(canSign: false);
        var capture = await broker.WaitForPresenceAsync(TimeSpan.FromSeconds(1));
        var signature = await broker.TrySignPayloadAsync("x"u8.ToArray(), capture.Credential!);
        Assert.False(signature.Succeeded);
        Assert.Null(broker.SigningAlgorithm);
    }
}

public sealed class ReportAttestationServiceTests
{
    [Fact]
    public async Task Attest_signed_when_mock_can_sign()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var settings = new AppSettings
        {
            RequireAttestationBeforeExport = true,
            AllowPresenceInLieuOfSigning = true,
        };
        var service = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(canSign: true),
            store,
            settings);
        Assert.True(service.NeedsAttestation(run, ReportAttestationService.PackageKind));
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));

        var result = await service.AttestAsync(run, ReportAttestationService.PackageKind);
        Assert.True(result.Succeeded);
        Assert.Equal(AttestationKind.Signed, result.Attestation!.Kind);
        Assert.Equal(AttestationAlgorithm.MockHmac, result.Attestation.Algorithm);
        Assert.False(result.Attestation.EmbeddedInPdf);
        Assert.Equal(AttestationSignatureFormat.DetachedSidecar, result.Attestation.SignatureFormat);
        Assert.Equal(AttestationSource.IsolatedMock, result.Attestation.Source);
        Assert.True(result.Attestation.NonProduction);
        Assert.Equal("repository-test-station", result.Attestation.StationId);
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));
        Assert.True(File.Exists(result.Attestation.SidecarPath));
        Assert.Equal(MockOperatorCredentialBroker.MockDisplayName, run.OperatorName);
    }

    [Fact]
    public async Task Physical_serial_mapping_blocks_mock_issuance_and_existing_authorization_even_with_mock_visa()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var settings = new AppSettings
        {
            UseMockVisa = true,
            UseMockOperatorCredential = true,
            RequireAttestationBeforeExport = true,
            AllowPresenceInLieuOfSigning = false
        };
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: true),
            store, settings, new TestMachinePolicyProvider(() => true));
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));

        settings.SerialEndpoints = [new("physical", "COM9")];
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
        Assert.False((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        settings.SerialEndpoints = [];
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
    }

    [Fact]
    public async Task HasValidAttestation_mock_signature_requires_mock_policy_and_broker()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var settings = new AppSettings
        {
            UseMockOperatorCredential = true,
            RequireAttestationBeforeExport = true,
            AllowPresenceInLieuOfSigning = false,
        };
        var mockService = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(canSign: true),
            store,
            settings,
            new TestMachinePolicyProvider(() => true));
        var issued = await mockService.AttestAsync(run, ReportKinds.Certification);
        Assert.True(issued.Succeeded);
        Assert.True(issued.Attestation!.NonProduction);
        Assert.Equal(AttestationSource.IsolatedMock, issued.Attestation.Source);
        Assert.True(mockService.HasValidAttestation(run, ReportKinds.Certification));

        using var physicalBroker = new SoftwarePdfBroker();
        var physicalService = new FixtureReportAttestationService(
            physicalBroker, store, settings, new TestMachinePolicyProvider(() => false));
        Assert.False(physicalService.HasValidAttestation(run, ReportKinds.Certification));

        settings.UseMockOperatorCredential = false;
        Assert.False(mockService.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task HasValidAttestation_mock_signature_follows_active_broker_switch()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var settings = new AppSettings
        {
            UseMockOperatorCredential = true,
            RequireAttestationBeforeExport = true,
            AllowPresenceInLieuOfSigning = false,
        };
        using var physicalBroker = new SoftwarePdfBroker();
        var broker = new SettingsBackedCredentialBroker(
            settings,
            new MockOperatorCredentialBroker(canSign: true),
            physicalBroker);
        var service = new FixtureReportAttestationService(
            broker, store, settings, new TestMachinePolicyProvider(() => settings.UseMockOperatorCredential));
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));

        settings.UseMockOperatorCredential = false;
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));

        settings.UseMockOperatorCredential = true;
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task Mock_issuances_follow_protected_policy_rotation()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var settings = new AppSettings
        {
            UseMockOperatorCredential = true,
            UseMockVisa = true,
            RequireAttestationBeforeExport = true,
        };
        var policyVersion = "isolated-v1";
        var policyDigest = "ISOLATED-DIGEST-V1";
        var policy = new TestMachinePolicyProvider(
            () => true,
            () => policyVersion,
            () => policyDigest);
        var service = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(canSign: true), store, settings, policy);

        var first = await service.AttestAsync(run, ReportKinds.Certification);
        Assert.True(first.Succeeded);
        var firstArtifact = Assert.Single(run.Reports, item => item.RevisionId == first.Attestation!.RevisionId);
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification, firstArtifact.RevisionId));

        policyVersion = "isolated-v2";
        policyDigest = "ISOLATED-DIGEST-V2";
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification, firstArtifact.RevisionId));
        Assert.Null(service.AuthorizeAction(
            run, ReportKinds.Certification, firstArtifact.PdfPath, ReportActionKind.Print));

        var second = await service.AttestAsync(run, ReportKinds.Certification);
        Assert.True(second.Succeeded);
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification, firstArtifact.RevisionId));
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification, second.Attestation!.RevisionId));
    }

    [Fact]
    public async Task Mock_signature_requires_persisted_nonproduction_classification()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var settings = new AppSettings
        {
            UseMockOperatorCredential = true,
            UseMockVisa = true,
            RequireAttestationBeforeExport = true,
        };
        var service = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(canSign: true),
            store,
            settings,
            new TestMachinePolicyProvider(() => true));
        var result = await service.AttestAsync(run, ReportKinds.Certification);
        Assert.True(result.Succeeded);
        var attestation = result.Attestation!;
        var artifact = Assert.Single(run.Reports, item => item.RevisionId == attestation.RevisionId);
        var sidecar = JsonSerializer.Deserialize(
            await File.ReadAllBytesAsync(attestation.SidecarPath!),
            AppJsonContext.Default.ReportAttestationSidecar)!;

        // A run-directory writer can keep the valid mock HMAC because this classification is outside its payload.
        attestation.NonProduction = false;
        sidecar.Attestation.NonProduction = false;
        var forgedSidecar = JsonSerializer.SerializeToUtf8Bytes(
            sidecar, AppJsonContext.Default.ReportAttestationSidecar);
        await File.WriteAllBytesAsync(attestation.SidecarPath!, forgedSidecar);
        artifact.SidecarSha256 = Convert.ToHexString(SHA256.HashData(forgedSidecar));

        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification, artifact.RevisionId));
        Assert.Null(service.AuthorizeAction(
            run, ReportKinds.Certification, artifact.PdfPath, ReportActionKind.Print));
    }

    [Fact]
    public async Task Physical_issuances_follow_approved_signer_rotation()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        using var firstBroker = new SoftwarePdfBroker();
        using var secondBroker = new SoftwarePdfBroker();
        var approvedSigner = firstBroker.Credential.Thumbprint!;
        var policyVersion = "physical-v1";
        var policyDigest = "PHYSICAL-DIGEST-V1";
        var policy = new TestMachinePolicyProvider(
            () => false,
            () => policyVersion,
            () => policyDigest,
            () => approvedSigner);
        var settings = new AppSettings
        {
            RequireAttestationBeforeExport = true,
            ReadSigningPolicy = () => MachinePolicyFixture.Signers(approvedSigner)()
        };
        var firstService = new FixtureReportAttestationService(firstBroker, store, settings, policy);

        var first = await firstService.AttestAsync(
            run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin);
        Assert.True(first.Succeeded);
        Assert.True(firstService.HasValidAttestation(
            run, ReportKinds.Certification, first.Attestation!.RevisionId));

        approvedSigner = secondBroker.Credential.Thumbprint!;
        policyVersion = "physical-v2";
        policyDigest = "PHYSICAL-DIGEST-V2";
        var secondService = new FixtureReportAttestationService(secondBroker, store, settings, policy);
        Assert.False(secondService.HasValidAttestation(
            run, ReportKinds.Certification, first.Attestation.RevisionId));

        var second = await secondService.AttestAsync(
            run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin);
        Assert.True(second.Succeeded);
        Assert.False(secondService.HasValidAttestation(
            run, ReportKinds.Certification, first.Attestation.RevisionId));
        Assert.True(secondService.HasValidAttestation(
            run, ReportKinds.Certification, second.Attestation!.RevisionId));
    }

    [Fact]
    public async Task Attest_presence_when_signing_unavailable_and_flag_on()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var settings = new AppSettings
        {
            RequireAttestationBeforeExport = true,
            AllowPresenceInLieuOfSigning = true,
        };
        var service = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(canSign: false),
            store,
            settings);
        var result = await service.AttestForActionAsync(
            run, ReportKinds.Certification, ReportActionKind.Print);
        Assert.True(result.Succeeded);
        Assert.Equal(AttestationKind.Presence, result.Attestation!.Kind);
        Assert.Equal(AttestationAlgorithm.Presence, result.Attestation.Algorithm);
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
        var authorization = Assert.IsType<ReportActionAuthorization>(result.Authorization);
        var artifact = Assert.Single(run.Reports, item => item.RevisionId == result.Attestation.RevisionId);
        Assert.True(authorization.TryAdopt(
            authorization.TransitionId, run.RunId, artifact.RevisionId!, artifact.Kind, artifact.PdfPath));
        authorization.Consume(new ReportActionSubmission(artifact.PdfPath));
        _ = Assert.Throws<InvalidOperationException>(() =>
            authorization.Consume(new ReportActionSubmission(artifact.PdfPath)));
        var restarted = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(canSign: false),
            store,
            settings);
        Assert.False(restarted.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Presence_authorization_rejects_changed_bytes_or_expiry(bool changeBytes, bool expire)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var clock = new FakeClock(DateTimeOffset.UnixEpoch.AddDays(20));
        var service = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(clock: clock, canSign: false),
            store,
            new AppSettings { RequireAttestationBeforeExport = true, AllowPresenceInLieuOfSigning = true },
            clock);
        var result = await service.AttestForActionAsync(
            run, ReportKinds.Certification, ReportActionKind.Print);
        var authorization = Assert.IsType<ReportActionAuthorization>(result.Authorization);
        var artifact = Assert.Single(run.Reports, item => item.RevisionId == result.Attestation!.RevisionId);
        Assert.True(authorization.TryAdopt(
            authorization.TransitionId, run.RunId, artifact.RevisionId!, artifact.Kind, artifact.PdfPath));
        if (changeBytes) await File.AppendAllTextAsync(artifact.PdfPath, "changed after capture");
        if (expire) clock.Advance(TimeSpan.FromSeconds(61));

        _ = Assert.Throws<InvalidOperationException>(() =>
            authorization.Consume(new ReportActionSubmission(artifact.PdfPath)));
        Assert.False(authorization.IsActive);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Simulation_profile_alone_blocks_ordinary_mock_evidence_and_revokes_pending_actions(bool canSign)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        Assert.Null(run.Simulation);
        var settings = new AppSettings
        {
            UseMockVisa = true,
            UseMockOperatorCredential = true,
            RequireAttestationBeforeExport = true,
            AllowPresenceInLieuOfSigning = true,
        };
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(canSign: canSign),
            store, settings);
        var issued = await service.AttestForActionAsync(run, ReportKinds.Certification, ReportActionKind.Print);
        Assert.True(issued.Succeeded, issued.Message);
        var grant = Assert.IsType<ReportActionAuthorization>(issued.Authorization);
        var artifact = Assert.Single(run.Reports, item => item.RevisionId == issued.Attestation!.RevisionId);
        Assert.True(grant.TryAdopt(grant.TransitionId, run.RunId, artifact.RevisionId!, artifact.Kind, artifact.PdfPath));
        Assert.Equal(canSign, service.HasValidAttestation(run, ReportKinds.Certification));

        settings.NativeGpibSimulation = new("transcript.json", new string('A', 64));
        Assert.Empty(settings.NativeGpibEndpoints);
        Assert.Empty(settings.SerialEndpoints);
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
        _ = Assert.Throws<InvalidOperationException>(() => grant.Consume(new ReportActionSubmission(artifact.PdfPath)));
        var denied = await service.AttestForActionAsync(run, ReportKinds.Certification, ReportActionKind.Print);
        Assert.False(denied.Succeeded);
        Assert.Null(denied.Authorization);
        _ = Assert.Single(run.Attestations);
        settings.NativeGpibSimulation = null;
        Assert.Equal(canSign, service.HasValidAttestation(run, ReportKinds.Certification));
        Assert.True((await service.AttestForActionAsync(run, ReportKinds.Certification, ReportActionKind.Print)).Succeeded);
    }

    [Fact]
    public async Task Simulation_provenance_is_diagnostic_only_and_cannot_issue()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var simulation = new RunSimulationEvidence("scripted", new string('A', 64));
        var run = await SeedCertificationRunAsync(store, simulation: simulation);
        Assert.Equal(simulation, (await store.LoadAsync(run.RunId))!.Simulation);
        var service = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(), store, new AppSettings { RequireAttestationBeforeExport = true });

        var result = await service.AttestForActionAsync(
            run, ReportKinds.Certification, ReportActionKind.ExportPackage);

        Assert.False(result.Succeeded);
        Assert.Contains("diagnostic-only", result.Message, StringComparison.Ordinal);
        Assert.Empty(run.Attestations);
        Assert.Null(result.Authorization);
    }

    [Fact]
    public async Task Attest_fails_when_presence_flag_off_and_cannot_sign()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var settings = new AppSettings
        {
            RequireAttestationBeforeExport = true,
            AllowPresenceInLieuOfSigning = false,
        };
        var service = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(canSign: false),
            store,
            settings);
        var result = await service.AttestAsync(run, ReportKinds.Certification);
        Assert.False(result.Succeeded);
        Assert.Contains("presence-only", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task HasValidAttestation_false_after_pdf_bytes_change()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var settings = new AppSettings
        {
            RequireAttestationBeforeExport = true,
            AllowPresenceInLieuOfSigning = true,
        };
        var service = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(canSign: true),
            store,
            settings);
        var result = await service.AttestAsync(run, ReportKinds.Certification);
        Assert.True(result.Succeeded);
        var issuedPath = ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification);
        Assert.False(string.IsNullOrWhiteSpace(issuedPath));
        await File.WriteAllBytesAsync(issuedPath, "%PDF-changed"u8.ToArray());
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public void NeedsAttestation_false_for_status_only_runs()
    {
        var settings = new AppSettings { RequireAttestationBeforeExport = true };
        var service = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(),
            new FileRunStore(Path.Combine(Path.GetTempPath(), "unused-attest")),
            settings);
        var run = new TestRunRecord
        {
            SchemaVersion = SchemaVersions.TestRunRecord,
            RunId = "s",
            Reports = [new RunReportArtifact { Role = ReportArtifactRoles.Working, Kind = ReportKinds.Status, PdfPath = "s.pdf" }],
        };
        Assert.False(service.NeedsAttestation(run, ReportKinds.Status));
        Assert.False(service.NeedsAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public void SettingsBackedBroker_switches_with_UseMockOperatorCredential()
    {
        var settings = new AppSettings { UseMockOperatorCredential = true };
        var mock = new MockOperatorCredentialBroker();
        var physical = new Pkcs11OperatorCredentialBroker(settings, presence: new PcscOperatorCredentialBroker(), signPdf: PadesSignature.TrySign);
        var broker = new SettingsBackedCredentialBroker(settings, mock, physical);
        Assert.True(broker.IsMock);
        Assert.False(broker.CanSignPdf);
        settings.UseMockOperatorCredential = false;
        Assert.False(broker.IsMock);
        Assert.True(broker.CanSign);
        Assert.True(broker.CanSignPdf);
    }

    [Fact]
    public void Contactless_reader_names_are_detected()
    {
        Assert.True(PivCardIdentity.IsContactlessReader("ACS ACR122U PICC Interface"));
        Assert.True(PivCardIdentity.IsContactlessReader("Broadcom NFC Contactless"));
        Assert.False(PivCardIdentity.IsContactlessReader("SCM Microsystems Contact Reader"));
    }

    [Fact]
    public void Pcsc_cleanup_ignores_hot_removal_errors()
    {
        var resource = new ThrowingPcscDisposable();

        PcscOperatorCredentialBroker.DisposeBestEffort(resource);

        Assert.True(resource.DisposeAttempted);
    }

    [Fact]
    public async Task Attest_pin_required_then_signed_with_piv_rsa()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var originalCertBytes = await File.ReadAllBytesAsync(WorkingCertificationPath(run));
        using var broker = new SoftwarePdfBroker();
        var reports = new RecordingReportService();
        var service = new FixtureReportAttestationService(
            broker,
            store,
            ApprovedFor(broker.Credential, new AppSettings
            {
                RequireAttestationBeforeExport = true,
                AllowPresenceInLieuOfSigning = false,
            }),
            reports: new Lazy<IReportService>(() => reports));

        var first = await service.AttestAsync(run, ReportKinds.Certification);
        Assert.True(first.PinRequired);
        Assert.False(first.Succeeded);
        Assert.Empty(run.Attestations);
        Assert.Equal(originalCertBytes, await File.ReadAllBytesAsync(WorkingCertificationPath(run)));
        Assert.Null(ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification));
        Assert.Equal(0, reports.GenerateCount);

        var signed = await service.AttestAsync(
            run,
            ReportKinds.Certification,
            first.Credential,
            SoftwarePdfBroker.Pin);
        Assert.True(signed.Succeeded);
        Assert.Equal(AttestationKind.Signed, signed.Attestation!.Kind);
        Assert.Equal(AttestationAlgorithm.PivRsaPkcs1Sha256, signed.Attestation.Algorithm);
        Assert.True(signed.Attestation.EmbeddedInPdf);
        Assert.Equal(AttestationSignatureFormat.PadesBasic, signed.Attestation.SignatureFormat);
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));
        Assert.Equal(1, reports.GenerateCount);
        Assert.Equal(originalCertBytes, await File.ReadAllBytesAsync(WorkingCertificationPath(run)));
        var issuedPath = ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification);
        Assert.False(string.IsNullOrWhiteSpace(issuedPath));
        var stamped = await File.ReadAllBytesAsync(issuedPath!);
        Assert.NotEqual(originalCertBytes, stamped);
        Assert.Contains(SoftwarePdfBroker.DisplayName, Encoding.UTF8.GetString(stamped), StringComparison.Ordinal);
        Assert.True(PadesSignature.TryVerify(stamped, broker.Credential.Thumbprint, out var verifyError), verifyError);
        var sidecar = await File.ReadAllTextAsync(signed.Attestation.SidecarPath!);
        Assert.Contains("certificateBase64", sidecar, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid-thumbprint")]
    public async Task Attest_rejects_physical_signer_without_valid_station_approval(string? entry)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        using var broker = new SoftwarePdfBroker();
        var settings = new AppSettings { ReadSigningPolicy = MachinePolicyFixture.Signers(entry is null ? [] : [entry]) };
        var service = new FixtureReportAttestationService(broker, store, settings);

        var result = await service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin);

        Assert.False(result.Succeeded);
        Assert.Contains("not approved", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(run.Attestations);
        Assert.Null(ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Installed_signer_rotation_applies_to_flat_offline_and_nested_station_releases(bool offline)
    {
        if (OperatingSystem.IsMacOS()) return; // PKCS11 production is explicitly disabled there.
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        using var first = new SoftwarePdfBroker();
        using var second = new SoftwarePdfBroker();
        var settings = ApprovedFor(first.Credential);
        string[] approved = [first.Credential.Thumbprint!];
        var loadPolicy = HardwareTest.Tests.Deployment.MachinePolicyTests.InstalledSigningPolicy(
            offline ? temp.Path : null, () => approved);
        var executable = loadPolicy().OperatorPath;
        settings.ReadSigningPolicy = loadPolicy;
        var policy = new InstalledMachinePolicyProvider(loadPolicy, () => executable);
        var current = new FixtureReportAttestationService(first, store, settings, policy);
        var issued = await current.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin);
        Assert.True(issued.Succeeded, issued.Message);
        var saved = (await store.LoadAsync(run.RunId))!;
        var artifact = ReportRevisions.Latest(saved, ReportKinds.Certification)!;
        Assert.True(current.HasValidAttestation(saved, ReportKinds.Certification));
        approved = [second.Credential.Thumbprint!];
        Assert.False(current.HasValidAttestation(saved, ReportKinds.Certification));
        Assert.True(ReportAttestationService.HasIntactIssuedFiles(saved, artifact));
        var rotated = new FixtureReportAttestationService(second, store, settings, policy);
        var next = await rotated.AttestAsync(saved, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin);
        Assert.True(next.Succeeded, next.Message);
        var updated = (await store.LoadAsync(run.RunId))!;
        var newArtifact = ReportRevisions.Latest(updated, ReportKinds.Certification)!;
        Assert.NotEqual(artifact.RevisionId, newArtifact.RevisionId);
        Assert.True(rotated.HasValidAttestation(updated, ReportKinds.Certification, newArtifact.RevisionId));
        approved = [first.Credential.Thumbprint!, second.Credential.Thumbprint!];
        Assert.True(current.HasValidAttestation(saved, ReportKinds.Certification));
    }

    [Fact]
    public async Task Protected_signer_rotation_preserves_history_and_ignores_stale_approval()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        using var first = new SoftwarePdfBroker();
        using var next = new SoftwarePdfBroker();
        var settings = ApprovedFor(first.Credential);
        var service = new FixtureReportAttestationService(first, store, settings);
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin)).Succeeded);
        var saved = (await store.LoadAsync(run.RunId))!;
        var artifact = ReportRevisions.Latest(saved, ReportKinds.Certification)!;
        settings.ApprovedReportSignerThumbprints = [first.Credential.Thumbprint!];
        settings.ReadSigningPolicy = () => null;
        Assert.False(service.HasValidAttestation(saved, ReportKinds.Certification));
        Assert.Contains("No approved", MachineSigningPolicyProjection.ReportSignerStatus(settings));
        settings.ReadSigningPolicy = () => throw new InvalidDataException();
        Assert.False(service.HasValidAttestation(saved, ReportKinds.Certification));
        Assert.Contains("invalid", MachineSigningPolicyProjection.ReportSignerStatus(settings));
        // Reload policy and release evidence through the real parser with a fixture trust provider.
        // Native module loading is disabled on macOS, so retain the software policy there.
        string[] approved = [next.Credential.Thumbprint!];
        settings.ReadSigningPolicy = () => OperatingSystem.IsMacOS()
            ? MachinePolicyFixture.Signers(approved)()
            : HardwareTest.Tests.Deployment.MachinePolicyTests.ReadSigningPolicy(approved);
        Assert.False(service.HasValidAttestation(saved, ReportKinds.Certification));
        Assert.True(ReportAttestationService.HasIntactIssuedFiles(saved, artifact));
        var replacement = new FixtureReportAttestationService(next, store, settings);
        var issuance = await replacement.AttestAsync(saved, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin);
        Assert.True(issuance.Succeeded, issuance.Message);
        var updated = (await store.LoadAsync(run.RunId))!;
        var second = ReportRevisions.Latest(updated, ReportKinds.Certification)!;
        Assert.NotEqual(artifact.RevisionId, second.RevisionId);
        Assert.True(replacement.HasValidAttestation(updated, ReportKinds.Certification, second.RevisionId));
        Assert.False(replacement.HasValidAttestation(updated, ReportKinds.Certification, artifact.RevisionId));
        Assert.True(ReportAttestationService.HasIntactIssuedFiles(updated, artifact));
        approved = [first.Credential.Thumbprint!, next.Credential.Thumbprint!];
        Assert.True(service.HasValidAttestation(saved, ReportKinds.Certification));
        Assert.Contains("configured", MachineSigningPolicyProjection.ReportSignerStatus(settings));
    }

    [Fact]
    public async Task Mutable_run_evidence_cannot_replace_station_approved_pades_signer()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        using var approvedBroker = new SoftwarePdfBroker();
        using var attackerBroker = new SoftwarePdfBroker();
        var settings = ApprovedFor(approvedBroker.Credential);
        var service = new FixtureReportAttestationService(approvedBroker, store, settings);
        var issued = await service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin);
        Assert.True(issued.Succeeded);
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));

        var forged = await attackerBroker.TrySignPdfAsync(
            PdfTestFixture.CreateMinimalPdf("forged evidence"), attackerBroker.Credential, SoftwarePdfBroker.Pin);
        Assert.True(forged.Succeeded);
        var artifact = ReportRevisions.Latest(run, ReportKinds.Certification)!;
        await File.WriteAllBytesAsync(artifact.PdfPath, forged.SignedPdf!);
        var attestation = issued.Attestation!;
        attestation.Thumbprint = attackerBroker.Credential.Thumbprint;
        attestation.PdfSha256 = Convert.ToHexString(SHA256.HashData(forged.SignedPdf!));
        async Task RewriteForgedSidecarAsync()
        {
            var forgedSidecar = JsonSerializer.SerializeToUtf8Bytes(new ReportAttestationSidecar
            {
                Attestation = attestation,
                SignatureBase64 = Convert.ToBase64String(forged.Signature!),
                CertificateBase64 = Convert.ToBase64String(forged.CertificateDer!),
            }, AppJsonContext.Default.ReportAttestationSidecar);
            await File.WriteAllBytesAsync(attestation.SidecarPath!, forgedSidecar);
            artifact.SidecarSha256 = Convert.ToHexString(SHA256.HashData(forgedSidecar));
        }
        await RewriteForgedSidecarAsync();

        Assert.True(PadesSignature.TryVerify(forged.SignedPdf!, attackerBroker.Credential.Thumbprint, out var error), error);
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));

        attestation.Thumbprint = approvedBroker.Credential.Thumbprint;
        await RewriteForgedSidecarAsync();
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));

        attestation.Thumbprint = attackerBroker.Credential.Thumbprint;
        await RewriteForgedSidecarAsync();
        settings.ApprovedReportSignerThumbprints = [attackerBroker.Credential.Thumbprint!];
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
        settings.ReadSigningPolicy = MachinePolicyFixture.Signers(attackerBroker.Credential.Thumbprint!);
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task Physical_station_rejects_run_evidence_downgraded_to_mock_signature()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        using var physicalBroker = new SoftwarePdfBroker();
        var settings = ApprovedFor(physicalBroker.Credential, new AppSettings { UseMockOperatorCredential = false });
        var service = new FixtureReportAttestationService(physicalBroker, store, settings);
        var issued = await service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin);
        Assert.True(issued.Succeeded);

        var attestation = issued.Attestation!;
        attestation.EmbeddedInPdf = false;
        attestation.SignatureFormat = AttestationSignatureFormat.DetachedSidecar;
        attestation.Algorithm = AttestationAlgorithm.MockHmac;
        var mockBroker = new MockOperatorCredentialBroker();
        var mockCredential = (await mockBroker.WaitForPresenceAsync(TimeSpan.Zero)).Credential!;
        var payload = Encoding.UTF8.GetBytes($"{attestation.PdfSha256}:{attestation.RunJsonSha256}");
        var mockSignature = await mockBroker.TrySignPayloadAsync(payload, mockCredential);
        Assert.True(mockSignature.Succeeded);
        var sidecar = JsonSerializer.SerializeToUtf8Bytes(new ReportAttestationSidecar
        {
            Attestation = attestation,
            SignatureBase64 = Convert.ToBase64String(mockSignature.Signature!),
        }, AppJsonContext.Default.ReportAttestationSidecar);
        await File.WriteAllBytesAsync(attestation.SidecarPath!, sidecar);
        ReportRevisions.Latest(run, ReportKinds.Certification)!.SidecarSha256 =
            Convert.ToHexString(SHA256.HashData(sidecar));

        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));

        settings.UseMockOperatorCredential = true;
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task HasValidAttestation_false_when_new_pades_revision_sidecar_missing()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        using var broker = new SoftwarePdfBroker();
        var service = new FixtureReportAttestationService(
            broker,
            store,
            ApprovedFor(broker.Credential, new AppSettings
            {
                RequireAttestationBeforeExport = true,
                AllowPresenceInLieuOfSigning = false,
            }));
        var signed = await service.AttestAsync(
            run,
            ReportKinds.Certification,
            pin: SoftwarePdfBroker.Pin);
        Assert.True(signed.Succeeded);
        var path = signed.Attestation!.SidecarPath!;
        File.Delete(path);
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task HasValidAttestation_false_when_new_pades_revision_sidecar_tampered()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        using var broker = new SoftwarePdfBroker();
        var service = new FixtureReportAttestationService(
            broker,
            store,
            ApprovedFor(broker.Credential, new AppSettings
            {
                RequireAttestationBeforeExport = true,
                AllowPresenceInLieuOfSigning = false,
            }));
        var signed = await service.AttestAsync(
            run,
            ReportKinds.Certification,
            pin: SoftwarePdfBroker.Pin);
        Assert.True(signed.Succeeded);
        var path = signed.Attestation!.SidecarPath!;
        var json = await File.ReadAllTextAsync(path);
        var bad = json.Replace(
            "\"signatureBase64\":",
            "\"signatureBase64\":\"AAAA\", \"_was\":",
            StringComparison.Ordinal);
        Assert.NotEqual(json, bad);
        await File.WriteAllTextAsync(path, bad);
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task Attest_skip_signing_records_presence_when_flag_on()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var service = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(canSign: true),
            store,
            new AppSettings
            {
                RequireAttestationBeforeExport = true,
                AllowPresenceInLieuOfSigning = true,
            });
        var result = await service.AttestAsync(run, ReportKinds.Certification, skipSigning: true);
        Assert.True(result.Succeeded);
        Assert.Equal(AttestationKind.Presence, result.Attestation!.Kind);
    }

    [Fact]
    public async Task Attest_failed_sign_after_pin_does_not_record_presence()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var original = await File.ReadAllBytesAsync(run.Reports[0].PdfPath);
        using var broker = new SoftwarePdfBroker { Mode = "failure" };
        var reports = new RecordingReportService();
        var service = new FixtureReportAttestationService(
            broker,
            store,
            ApprovedFor(broker.Credential, new AppSettings
            {
                RequireAttestationBeforeExport = true,
                AllowPresenceInLieuOfSigning = true,
            }),
            reports: new Lazy<IReportService>(() => reports));
        var result = await service.AttestAsync(
            run,
            ReportKinds.Certification,
            pin: SoftwarePdfBroker.Pin);
        Assert.False(result.Succeeded);
        Assert.Contains("Signing failed", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(run.Attestations);
        Assert.Equal(original, await File.ReadAllBytesAsync(run.Reports[0].PdfPath));
        Assert.Null(ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification));
        Assert.False(Directory.Exists(Path.Combine(store.GetRunDirectory(run.RunId), ReportArtifactRoles.DirectoryName)));
    }

    [Fact]
    public async Task Attest_unavailable_embedded_signing_after_pin_does_not_downgrade_to_presence()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var reports = new RecordingReportService();
        var service = new FixtureReportAttestationService(
            new UnavailableEmbeddedBroker(),
            store,
            new AppSettings
            {
                RequireAttestationBeforeExport = true,
                AllowPresenceInLieuOfSigning = true,
            },
            reports: new Lazy<IReportService>(() => reports));

        var result = await service.AttestAsync(
            run,
            ReportKinds.Certification,
            pin: "123456");

        Assert.False(result.Succeeded);
        Assert.Null(result.Attestation);
        Assert.Null(reports.LastIdentity);
        Assert.Empty(run.Attestations);
    }

    [Theory]
    [InlineData("malformed-pdf")]
    [InlineData("cms-only")]
    [InlineData("missing-pdf")]
    [InlineData("missing-credential")]
    [InlineData("wrong-serial")]
    [InlineData("wrong-credential-thumbprint")]
    [InlineData("wrong-thumbprint")]
    [InlineData("missing-thumbprint")]
    [InlineData("wrong-certificate")]
    [InlineData("missing-certificate")]
    [InlineData("missing-signature")]
    [InlineData("malformed-certificate")]
    [InlineData("different-signer")]
    [InlineData("appended-bytes")]
    public async Task Attest_malformed_embedded_success_cannot_downgrade_or_replace_prior_issue(string mode)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        using var broker = new SoftwarePdfBroker();
        var service = new FixtureReportAttestationService(broker, store,
            ApprovedFor(broker.Credential, new AppSettings { AllowPresenceInLieuOfSigning = true }));
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin)).Succeeded);
        var snapshot = await PublicationSnapshot.CaptureAsync(run, store);

        broker.Mode = mode;
        var rejected = await service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin);

        Assert.False(rejected.Succeeded);
        Assert.False(rejected.PinRequired);
        await snapshot.AssertUnchangedAsync(run, store);
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("retry")]
    [InlineData("cancel")]
    [InlineData("pin-required")]
    public async Task Attest_failure_retry_or_cancel_preserves_existing_publication(string mode)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        using var broker = new SoftwarePdfBroker();
        var service = new FixtureReportAttestationService(broker, store,
            ApprovedFor(broker.Credential, new AppSettings { AllowPresenceInLieuOfSigning = true }));
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin)).Succeeded);
        var snapshot = await PublicationSnapshot.CaptureAsync(run, store);
        broker.Mode = mode;

        if (mode == "cancel")
        {
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin));
        }
        else
        {
            var result = await service.AttestAsync(run, ReportKinds.Certification,
                pin: mode == "pin-required" ? null : SoftwarePdfBroker.Pin);
            Assert.False(result.Succeeded);
            Assert.Equal(mode is "retry" or "pin-required", result.PinRequired);
        }

        await snapshot.AssertUnchangedAsync(run, store);
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task Attest_save_failure_restores_existing_publication()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        using var broker = new SoftwarePdfBroker();
        var faultingStore = new FaultingRunStore(store);
        var service = new FixtureReportAttestationService(broker, faultingStore, ApprovedFor(broker.Credential));
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin)).Succeeded);
        var snapshot = await PublicationSnapshot.CaptureAsync(run, store);
        faultingStore.FailSave = true;

        var rejected = await service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin);
        Assert.False(rejected.Succeeded);
        Assert.Contains("Could not publish", rejected.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Fixture save failure", rejected.Message, StringComparison.Ordinal);

        await snapshot.AssertUnchangedAsync(run, store);
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task Attest_cancellation_at_publication_restores_existing_publication()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        using var broker = new SoftwarePdfBroker();
        var faultingStore = new FaultingRunStore(store);
        var service = new FixtureReportAttestationService(broker, faultingStore, ApprovedFor(broker.Credential));
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin)).Succeeded);
        var snapshot = await PublicationSnapshot.CaptureAsync(run, store);
        faultingStore.CancelSave = true;

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin));

        await snapshot.AssertUnchangedAsync(run, store);
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task HasValidAttestation_rejects_physical_detached_signature()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        using var broker = new SoftwarePdfBroker();
        var service = new FixtureReportAttestationService(broker, store, ApprovedFor(broker.Credential));
        var signed = await service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin);
        Assert.True(signed.Succeeded);
        // The valid certificate/CMS sidecar cannot authorize the physical detached route.
        signed.Attestation!.EmbeddedInPdf = false;
        signed.Attestation.SignatureFormat = AttestationSignatureFormat.DetachedSidecar;

        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("001122")]
    public async Task HasValidAttestation_rejects_missing_or_different_recorded_signer(string? thumbprint)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        using var broker = new SoftwarePdfBroker();
        var service = new FixtureReportAttestationService(broker, store, ApprovedFor(broker.Credential));
        var signed = await service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin);
        Assert.True(signed.Succeeded);
        signed.Attestation!.Thumbprint = thumbprint;

        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task HasValidAttestation_rejects_appended_bytes_even_when_recorded_hash_matches()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        using var broker = new SoftwarePdfBroker();
        var service = new FixtureReportAttestationService(broker, store, ApprovedFor(broker.Credential));
        var signed = await service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin);
        Assert.True(signed.Succeeded);
        var issued = ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification)!;
        var changed = (await File.ReadAllBytesAsync(issued)).Concat("trailing bytes"u8.ToArray()).ToArray();
        await File.WriteAllBytesAsync(issued, changed);
        signed.Attestation!.PdfSha256 = Convert.ToHexString(SHA256.HashData(changed));

        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Attest_empty_candidate_preserves_existing_issue_and_all_metadata(bool presence, bool emptyWorking)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var broker = new MockOperatorCredentialBroker(canSign: true);
        var settings = new AppSettings { AllowPresenceInLieuOfSigning = true };
        var initialService = new FixtureReportAttestationService(broker, store, settings);
        Assert.True((await initialService.AttestAsync(run, ReportKinds.Certification)).Succeeded);
        var reports = new RecordingReportService { ReturnEmptyPdf = true };
        if (emptyWorking)
        {
            await File.WriteAllBytesAsync(WorkingCertificationPath(run), []);
        }
        var snapshot = await PublicationSnapshot.CaptureAsync(run, store);
        var service = new FixtureReportAttestationService(broker, store, settings,
            reports: emptyWorking ? null : new Lazy<IReportService>(() => reports));

        var result = await service.AttestAsync(run, ReportKinds.Certification, skipSigning: presence);

        Assert.False(result.Succeeded);
        Assert.Contains(emptyWorking ? "missing" : "no bytes", result.Message, StringComparison.OrdinalIgnoreCase);
        await snapshot.AssertUnchangedAsync(run, store);
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task Attestation_evidence_tracks_highest_revision_after_backwards_or_equal_clock(int secondOffsetDays)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        using var broker = new SoftwarePdfBroker();
        var clock = new FakeClock(DateTimeOffset.UtcNow.AddHours(1));
        var reports = new RecordingReportService { CompiledTitleSuffix = "first issue" };
        var service = new FixtureReportAttestationService(broker, store, ApprovedFor(broker.Credential), clock,
            new Lazy<IReportService>(() => reports));
        var first = await service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin);
        Assert.True(first.Succeeded);
        var firstPath = ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification)!;
        var firstBytes = await File.ReadAllBytesAsync(firstPath);
        var firstMetadata = JsonSerializer.Serialize(first.Attestation, AppJsonContext.Default.ReportAttestation);
        clock.Advance(TimeSpan.FromDays(secondOffsetDays));
        reports.CompiledTitleSuffix = "second issue";

        var second = await service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin);

        Assert.True(second.Succeeded);
        Assert.NotEqual(first.Attestation!.PdfSha256, second.Attestation!.PdfSha256);
        var selected = second.Attestation;
        var evidence = ReportAttestationService.Find(run, ReportKinds.Certification);
        Assert.Equal(selected!.PdfSha256, evidence?.PdfSha256);
        Assert.Equal(selected.SidecarPath, evidence?.SidecarPath);
        var selectedPath = run.Reports.Last().PdfPath;
        Assert.Equal(selectedPath, ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification));
        Assert.Equal(selectedPath, ReportAttestationService.ResolvePrintOrExportPdfPath(run, WorkingCertificationPath(run)));
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));
        Assert.Equal(2, run.Attestations.Count);
        Assert.Equal(2, run.Reports.Count(a => ReportArtifactRoles.IsIssued(a.Role)));
        Assert.Equal(firstBytes, await File.ReadAllBytesAsync(firstPath));
        Assert.Equal(firstMetadata, JsonSerializer.Serialize(run.Attestations[0], AppJsonContext.Default.ReportAttestation));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    public async Task Identical_pdf_revisions_select_matching_identity_and_sidecar_despite_clock_changes(int secondOffsetDays, bool presence)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var clock = new FakeClock(DateTimeOffset.UnixEpoch.AddDays(10));
        var broker = new MockOperatorCredentialBroker(clock);
        // Model a custom template whose bytes are identical across different certifiers.
        var renderer = new RecordingReportService { FixedPdf = PdfTestFixture.CreateMinimalPdf("Static proof") };
        var service = new FixtureReportAttestationService(broker, store,
            new AppSettings { AllowPresenceInLieuOfSigning = true }, clock, new Lazy<IReportService>(() => renderer));
        var firstIdentity = new OperatorCredential
        {
            DisplayName = "First Certifier",
            Serial = MockOperatorCredentialBroker.MockSerial,
            Thumbprint = "mock-thumbprint",
            CapturedAt = clock.UtcNow,
        };
        var first = await service.AttestAsync(run, ReportKinds.Certification, firstIdentity, skipSigning: presence);
        Assert.True(first.Succeeded);
        var firstPath = ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification)!;
        var firstBytes = await File.ReadAllBytesAsync(firstPath);
        var firstSidecarBytes = await File.ReadAllBytesAsync(first.Attestation!.SidecarPath!);
        clock.Advance(TimeSpan.FromDays(secondOffsetDays));
        var secondIdentity = new OperatorCredential
        {
            DisplayName = "Second Certifier",
            Serial = MockOperatorCredentialBroker.MockSerial,
            Thumbprint = "mock-thumbprint",
            CapturedAt = clock.UtcNow,
        };

        var second = await service.AttestAsync(run, ReportKinds.Certification, secondIdentity, skipSigning: presence);

        Assert.True(second.Succeeded);
        Assert.Equal(first.Attestation.PdfSha256, second.Attestation!.PdfSha256);
        Assert.NotEqual(first.Attestation.SidecarPath, second.Attestation.SidecarPath);
        var secondPath = run.Reports.Last().PdfPath;
        Assert.Equal(firstBytes, await File.ReadAllBytesAsync(secondPath));
        var expected = second.Attestation;
        var expectedPath = secondPath;
        var evidence = ReportAttestationService.Find(run, ReportKinds.Certification);
        Assert.NotNull(evidence);
        Assert.Equal(expected.DisplayName, evidence.DisplayName);
        Assert.Equal(expected.SidecarPath, evidence.SidecarPath);
        Assert.Equal(Path.ChangeExtension(expectedPath, ".attestation.json"), evidence.SidecarPath);
        var selectedSidecar = JsonSerializer.Deserialize(
            await File.ReadAllBytesAsync(evidence.SidecarPath!), AppJsonContext.Default.ReportAttestationSidecar)!;
        Assert.Equal(expected.DisplayName, selectedSidecar.Attestation.DisplayName);
        Assert.Equal(expectedPath, ReportAttestationService.ResolvePrintOrExportPdfPath(run, WorkingCertificationPath(run)));
        Assert.Equal(!presence, service.HasValidAttestation(run, ReportKinds.Certification));
        Assert.Equal(firstBytes, await File.ReadAllBytesAsync(firstPath));
        Assert.Equal(firstSidecarBytes, await File.ReadAllBytesAsync(first.Attestation.SidecarPath!));
        Assert.Equal(2, run.Attestations.Count);
        if (presence)
        {
            Assert.Null(selectedSidecar.SignatureBase64);
        }
        else
        {
            var payload = Encoding.UTF8.GetBytes($"{expected.PdfSha256}:{expected.RunJsonSha256}");
            Assert.True(MockOperatorCredentialBroker.VerifyMockSignature(payload,
                Convert.FromBase64String(selectedSidecar.SignatureBase64!)));
            var other = first.Attestation;
            var otherSidecar = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(other.SidecarPath!),
                AppJsonContext.Default.ReportAttestationSidecar)!;
            Assert.NotEqual(otherSidecar.SignatureBase64, selectedSidecar.SignatureBase64);
        }
        // A matching hash from another issuance cannot replace this issue's evidence.
        evidence.SidecarPath = first.Attestation.SidecarPath;
        Assert.Null(ReportAttestationService.Find(run, ReportKinds.Certification));
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task Attest_reissue_keeps_prior_physical_issue_and_working_bytes_immutable()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        using var broker = new SoftwarePdfBroker();
        var service = new FixtureReportAttestationService(broker, store, ApprovedFor(broker.Credential));
        Assert.True((await service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin)).Succeeded);
        var prior = await PublicationSnapshot.CaptureAsync(run, store);
        var priorAttestationMetadata = JsonSerializer.Serialize(Assert.Single(run.Attestations),
            AppJsonContext.Default.ReportAttestation);
        var priorReport = Assert.Single(run.Reports, r => ReportArtifactRoles.IsIssued(r.Role));
        var priorReportMetadata = JsonSerializer.Serialize(priorReport);

        Assert.True((await service.AttestAsync(run, ReportKinds.Certification, pin: SoftwarePdfBroker.Pin)).Succeeded);

        Assert.NotEqual(prior.IssuedPath, ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification));
        Assert.Equal(prior.WorkingBytes, await File.ReadAllBytesAsync(prior.WorkingPath));
        Assert.Equal(prior.IssuedBytes, await File.ReadAllBytesAsync(prior.IssuedPath));
        Assert.Equal(prior.SidecarBytes, await File.ReadAllBytesAsync(prior.SidecarPath));
        Assert.Equal(2, run.Attestations.Count);
        Assert.Equal(2, run.Reports.Count(r => ReportArtifactRoles.IsIssued(r.Role)));
        var historicAttestation = Assert.Single(run.Attestations, a => a.SidecarPath == prior.SidecarPath);
        Assert.Equal(priorAttestationMetadata, JsonSerializer.Serialize(historicAttestation,
            AppJsonContext.Default.ReportAttestation));
        var historicReport = Assert.Single(run.Reports, r => r.PdfPath == prior.IssuedPath);
        Assert.Equal(priorReportMetadata, JsonSerializer.Serialize(historicReport));
        var newestPath = ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification);
        Assert.Equal(newestPath, ReportAttestationService.ResolvePrintOrExportPdfPath(run, prior.WorkingPath));
        Assert.Equal(prior.IssuedPath, ReportAttestationService.ResolvePrintOrExportPdfPath(run, prior.IssuedPath));
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification, priorReport.RevisionId));
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task Attest_same_badge_mismatch_does_not_record_presence()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var service = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(canSign: true),
            store,
            new AppSettings
            {
                RequireAttestationBeforeExport = true,
                AllowPresenceInLieuOfSigning = true,
            });
        var foreign = new OperatorCredential
        {
            DisplayName = "Other Badge",
            Serial = "OTHER-SERIAL",
            Transport = CredentialTransport.Contact,
        };
        var result = await service.AttestAsync(run, ReportKinds.Certification, foreign);
        Assert.False(result.Succeeded);
        Assert.Equal(CredentialSignBinding.SameBadgeRequired, result.Message);
        Assert.Empty(run.Attestations);
    }

    [Fact]
    public async Task Attest_keeps_session_operator_distinct_from_certifier()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        run.OperatorName = "Session Technician";
        await store.SaveAsync(run);
        var service = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(canSign: true),
            store,
            new AppSettings { RequireAttestationBeforeExport = true });
        var result = await service.AttestAsync(run, ReportKinds.Certification);
        Assert.True(result.Succeeded);
        Assert.Equal("Session Technician", run.OperatorName);
        Assert.Equal(MockOperatorCredentialBroker.MockDisplayName, result.Attestation!.DisplayName);
    }

    [Fact]
    public async Task HasValidAttestation_true_when_working_pdf_changes_after_issue()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var workingPath = WorkingCertificationPath(run);
        var original = await File.ReadAllBytesAsync(workingPath);
        var service = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(canSign: true),
            store,
            new AppSettings
            {
                RequireAttestationBeforeExport = true,
                AllowPresenceInLieuOfSigning = true,
            });
        var result = await service.AttestAsync(run, ReportKinds.Certification);
        Assert.True(result.Succeeded);
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));

        await File.WriteAllBytesAsync(workingPath, "%PDF-working-changed"u8.ToArray());
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));
        Assert.NotEqual(original, await File.ReadAllBytesAsync(workingPath));
        var issuedPath = ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification);
        Assert.False(string.IsNullOrWhiteSpace(issuedPath));
        Assert.True(File.Exists(issuedPath));
    }

    [Fact]
    public async Task Attest_restamps_pdf_with_badge_before_hashing()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store, includeStatus: true);
        var originalCertBytes = await File.ReadAllBytesAsync(WorkingCertificationPath(run));
        var reports = new RecordingReportService();
        var service = new FixtureReportAttestationService(
            new MockOperatorCredentialBroker(canSign: true),
            store,
            new AppSettings { RequireAttestationBeforeExport = true },
            reports: new Lazy<IReportService>(() => reports));

        var result = await service.AttestAsync(run, ReportKinds.Certification);

        Assert.True(result.Succeeded);
        Assert.Equal(1, reports.GenerateCount);
        Assert.Equal(MockOperatorCredentialBroker.MockDisplayName, reports.LastIdentity?.DisplayName);
        Assert.Equal(ReportKinds.Certification, reports.LastIdentity?.ReportKind);
        Assert.Equal(AttestationKind.Signed, reports.LastIdentity?.Kind);
        Assert.Contains(run.Reports, r => r.Kind == ReportKinds.Status && ReportArtifactRoles.IsWorking(r.Role));
        Assert.True(service.HasValidAttestation(run, ReportKinds.Certification));
        Assert.Equal(originalCertBytes, await File.ReadAllBytesAsync(WorkingCertificationPath(run)));
        var issuedPath = ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification);
        Assert.False(string.IsNullOrWhiteSpace(issuedPath));
        var stamped = await File.ReadAllBytesAsync(issuedPath);
        Assert.NotEqual(originalCertBytes, stamped);
        Assert.Contains(MockOperatorCredentialBroker.MockDisplayName, Encoding.UTF8.GetString(stamped), StringComparison.Ordinal);
        Assert.True(File.Exists(issuedPath));
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(SchemaVersions.TestRunRecord + 1, false)]
    [InlineData(4, true)]
    public async Task AttestAsync_rejected_run_preserves_working_pdf_and_stamps(int version, bool readOnly)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var pdfPath = WorkingCertificationPath(run);
        var priorPdf = await File.ReadAllBytesAsync(pdfPath);
        var dir = store.GetRunDirectory(run.RunId);
        var sidecar = Path.Combine(dir, "certification.attestation.json");
        await File.WriteAllTextAsync(sidecar, "frozen stamp");
        run.Attestations.Add(new ReportAttestation { ReportKind = ReportKinds.Certification, SidecarPath = sidecar });
        run.SchemaVersion = version;
        run.IsSchemaReadOnly = readOnly;
        var service = new FixtureReportAttestationService(new MockOperatorCredentialBroker(), store, new AppSettings());

        _ = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => service.AttestAsync(run, ReportKinds.Certification));

        Assert.Equal(priorPdf, await File.ReadAllBytesAsync(pdfPath));
        Assert.Equal("frozen stamp", await File.ReadAllTextAsync(sidecar));
        Assert.Null(ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification));
        _ = Assert.Single(run.Attestations);
    }

    [Fact]
    public async Task Broker_switch_during_compile_prevents_publication()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory); var run = await SeedCertificationRunAsync(store);
        using var token = new PreparedPkcs11Tests.TestToken();
        var backend = new PreparedPkcs11Tests.TestBackend(token);
        var settings = new AppSettings
        {
            UseMockOperatorCredential = false,
            Pkcs11LibraryPath = "injected",
            ReadSigningPolicy = MachinePolicyFixture.Signers(token.Credential.Thumbprint!),
        };
        var pkcs11 = new Pkcs11OperatorCredentialBroker(() => MachinePolicyFixture.Policy(), _ => backend,
            new MachinePolicyFixture.NativeTrust(), signPdf: PadesSignature.TrySign);
        var router = new SettingsBackedCredentialBroker(settings, new MockOperatorCredentialBroker(), pkcs11);
        var reports = new RecordingReportService
        {
            BeforeCompile = () => { Assert.False(token.Closed); Assert.Equal(0, token.SignCount); settings.UseMockOperatorCredential = true; },
        };
        var service = new FixtureReportAttestationService(router, store, settings, reports: new Lazy<IReportService>(() => reports));
        var result = await service.AttestAsync(run, ReportKinds.Certification, token.Credential, "1234");
        Assert.False(result.Succeeded); Assert.Equal(1, token.SignCount); Assert.True(token.Closed); Assert.True(backend.Closed);
        Assert.Contains("credential mode changed", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(run.Attestations);
        Assert.False(service.HasValidAttestation(run, ReportKinds.Certification));
    }

    [Fact]
    public async Task Empty_compile_disposes_prepared_session_without_signing_or_issuing()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        using var token = new PreparedPkcs11Tests.TestToken();
        var backend = new PreparedPkcs11Tests.TestBackend(token);
        var settings = ApprovedFor(token.Credential, new AppSettings { Pkcs11LibraryPath = "injected" });
        var reports = new RecordingReportService
        {
            ReturnEmptyPdf = true,
            BeforeCompile = () => { Assert.True(token.Bound); Assert.False(token.Closed); }
        };
        var service = new FixtureReportAttestationService(new Pkcs11OperatorCredentialBroker(
                () => MachinePolicyFixture.Policy(), _ => backend, new MachinePolicyFixture.NativeTrust(),
                signPdf: PadesSignature.TrySign),
            store, settings, reports: new Lazy<IReportService>(() => reports));
        var result = await service.AttestAsync(run, ReportKinds.Certification, token.Credential, "1234");
        Assert.False(result.Succeeded);
        Assert.Empty(run.Attestations);
        Assert.Equal(0, token.SignCount);
        Assert.True(token.Closed);
        Assert.True(backend.Closed);
    }

    [Fact]
    public async Task Cancellation_during_compile_disposes_prepared_session_and_issues_nothing()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory); var run = await SeedCertificationRunAsync(store);
        using var token = new PreparedPkcs11Tests.TestToken(); using var cancellation = new CancellationTokenSource();
        var backend = new PreparedPkcs11Tests.TestBackend(token);
        var settings = ApprovedFor(token.Credential, new AppSettings { Pkcs11LibraryPath = "injected" });
        var broker = new Pkcs11OperatorCredentialBroker(
            () => MachinePolicyFixture.Policy(), _ => backend, new MachinePolicyFixture.NativeTrust(),
            signPdf: PadesSignature.TrySign);
        var reports = new RecordingReportService { BeforeCompile = () => cancellation.Cancel() };
        var service = new FixtureReportAttestationService(broker, store, settings, reports: new Lazy<IReportService>(() => reports));
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.AttestAsync(run, ReportKinds.Certification, token.Credential, "1234", cancellationToken: cancellation.Token));
        Assert.Empty(run.Attestations); Assert.Null(ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification));
        Assert.Equal(0, token.SignCount); Assert.True(token.Closed); Assert.True(backend.Closed);
    }

    [Fact]
    public async Task Cancellation_after_native_signature_issues_nothing_and_disposes_session()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory); var run = await SeedCertificationRunAsync(store);
        using var token = new PreparedPkcs11Tests.TestToken(); using var cancellation = new CancellationTokenSource();
        token.BeforeSign = () => cancellation.Cancel();
        var backend = new PreparedPkcs11Tests.TestBackend(token);
        var settings = ApprovedFor(token.Credential, new AppSettings { Pkcs11LibraryPath = "injected" });
        var service = new FixtureReportAttestationService(new Pkcs11OperatorCredentialBroker(
            () => MachinePolicyFixture.Policy(), _ => backend, new MachinePolicyFixture.NativeTrust(),
            signPdf: PadesSignature.TrySign), store, settings);
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.AttestAsync(run, ReportKinds.Certification, token.Credential, "1234", cancellationToken: cancellation.Token));
        Assert.Empty(run.Attestations); Assert.Null(ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification));
        Assert.Equal(1, token.SignCount); Assert.True(token.Closed); Assert.True(backend.Closed);
    }

    [Theory]
    [InlineData(Net.Pkcs11Interop.Common.CKR.CKR_PIN_INCORRECT)]
    [InlineData(Net.Pkcs11Interop.Common.CKR.CKR_PIN_LOCKED)]
    [InlineData(Net.Pkcs11Interop.Common.CKR.CKR_DEVICE_REMOVED)]
    public async Task Native_signing_failure_cannot_issue_presence_revision(Net.Pkcs11Interop.Common.CKR failure)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory); var run = await SeedCertificationRunAsync(store);
        using var token = new PreparedPkcs11Tests.TestToken { SignFailure = failure };
        var backend = new PreparedPkcs11Tests.TestBackend(token);
        var settings = ApprovedFor(token.Credential, new AppSettings { Pkcs11LibraryPath = "injected", AllowPresenceInLieuOfSigning = true });
        var service = new FixtureReportAttestationService(new Pkcs11OperatorCredentialBroker(
            () => MachinePolicyFixture.Policy(), _ => backend, new MachinePolicyFixture.NativeTrust(),
            signPdf: PadesSignature.TrySign), store, settings);
        var result = await service.AttestAsync(run, ReportKinds.Certification, token.Credential, "1234");
        Assert.False(result.Succeeded); Assert.False(result.PinRequired); Assert.Empty(run.Attestations);
        Assert.Null(ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification));
        Assert.Equal(1, token.SignCount); Assert.True(token.Closed); Assert.True(backend.Closed);
    }

    [Fact]
    public async Task Generic_signing_failure_cannot_downgrade_by_error_message()
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory); var run = await SeedCertificationRunAsync(store);
        var service = new FixtureReportAttestationService(new TerminalFailureBroker(), store, new AppSettings { AllowPresenceInLieuOfSigning = true });
        var result = await service.AttestAsync(run, ReportKinds.Certification);
        Assert.False(result.Succeeded); Assert.Empty(run.Attestations);
        Assert.Null(ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification));
    }

    private static string WorkingCertificationPath(TestRunRecord run)
    {
        var path = ReportAttestationService.ResolveWorkingPdfPath(run, ReportKinds.Certification);
        Assert.False(string.IsNullOrWhiteSpace(path));
        return path;
    }

    [Theory]
    [InlineData(ReportActionKind.Print)]
    [InlineData(ReportActionKind.SaveCopy)]
    public async Task Physical_presence_requires_the_current_broker_and_a_directed_single_use_transition(ReportActionKind action)
    {
        using var temp = new TempDataDirectory();
        var store = new FileRunStore(temp.RunsDirectory);
        var run = await SeedCertificationRunAsync(store);
        var broker = new RecordingPresenceBroker();
        var settings = new AppSettings { AllowPresenceInLieuOfSigning = true, RequireAttestationBeforeExport = true };
        var service = new FixtureReportAttestationService(broker, store, settings);
        var wrong = new OperatorCredential { DisplayName = "Other", Serial = "different", CapturedAt = DateTimeOffset.UtcNow };
        var declined = await service.AttestForActionAsync(run, ReportKinds.Certification, action, wrong);
        Assert.False(declined.Succeeded);
        Assert.Null(declined.Authorization);
        Assert.Equal(1, broker.Captures);

        var approved = await service.AttestForActionAsync(run, ReportKinds.Certification, action, broker.Badge);
        Assert.True(approved.Succeeded, approved.Message);
        Assert.Equal(2, broker.Captures);
        using var grant = Assert.IsType<ReportActionAuthorization>(approved.Authorization);
        var transition = Guid.NewGuid();
        Assert.True(grant.TryBindTransition(transition));
        Assert.False(grant.TryBindTransition(Guid.NewGuid()));
        Assert.True(grant.TryAdopt(transition, run.RunId, grant.RevisionId, grant.ReportKind, grant.PdfPath));
        grant.Consume(new ReportActionSubmission(grant.PdfPath));
        _ = Assert.Throws<InvalidOperationException>(() => grant.Consume(new ReportActionSubmission(grant.PdfPath)));
        var again = await service.AttestForActionAsync(run, ReportKinds.Certification, action, broker.Badge);
        using var pending = Assert.IsType<ReportActionAuthorization>(again.Authorization);
        Assert.Equal(3, broker.Captures);
        Assert.True(pending.TryBindTransition(Guid.NewGuid()));
        Assert.False(pending.TryAdopt(pending.TransitionId, run.RunId, pending.RevisionId, pending.ReportKind, pending.PdfPath));
        Assert.False(pending.IsActive);
        _ = Assert.Throws<InvalidOperationException>(() => pending.Consume(new ReportActionSubmission(pending.PdfPath)));
    }

    private sealed class RecordingPresenceBroker : IOperatorCredentialBroker
    {
        internal int Captures { get; private set; }
        internal OperatorCredential Badge => new() { DisplayName = "Current badge", Serial = "current", CapturedAt = DateTimeOffset.UtcNow };
        public bool IsMock => false;
        public bool CanSign => false;
        public string? SigningAlgorithm => null;
        public string StatusText => "Recording presence";
        public Task<CredentialCaptureResult> WaitForPresenceAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Captures++;
            return Task.FromResult(new CredentialCaptureResult { Credential = Badge });
        }
        public Task<CredentialSignResult> TrySignPayloadAsync(byte[] payload, OperatorCredential credential,
            string? pin = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static AppSettings ApprovedFor(OperatorCredential signer, AppSettings? settings = null)
    {
        settings ??= new AppSettings();
        settings.ReadSigningPolicy = MachinePolicyFixture.Signers(signer.Thumbprint!);
        return settings;
    }

    private static async Task<TestRunRecord> SeedCertificationRunAsync(
        FileRunStore store,
        bool includeStatus = false,
        RunSimulationEvidence? simulation = null)
    {
        var run = new TestRunRecord
        {
            SchemaVersion = SchemaVersions.TestRunRecord,
            RunId = "attest-" + Guid.NewGuid().ToString("N")[..8],
            PlanName = "Cert",
            StartedAt = DateTimeOffset.UtcNow,
            Result = RunResult.Passed,
            Simulation = simulation,
        };
        await store.SaveAsync(run);
        var dir = store.GetRunDirectory(run.RunId);
        if (includeStatus)
        {
            var statusPdf = Path.Combine(dir, "status.pdf");
            await File.WriteAllBytesAsync(statusPdf, "%PDF-1.4 status"u8.ToArray());
            run.Reports.Add(new RunReportArtifact
            {
                Role = ReportArtifactRoles.Working,
                Kind = ReportKinds.Status,
                Title = "Status Report",
                PdfPath = statusPdf,
                GeneratedAt = DateTimeOffset.UtcNow,
            });
        }
        var pdf = Path.Combine(dir, "certification.pdf");
        await File.WriteAllBytesAsync(pdf, PdfTestFixture.CreateMinimalPdf());
        run.Reports.Add(new RunReportArtifact
        {
            Role = ReportArtifactRoles.Working,
            Kind = ReportKinds.Certification,
            Title = "Certification Report",
            PdfPath = pdf,
            GeneratedAt = DateTimeOffset.UtcNow,
        });
        await store.SaveAsync(run);
        return run;
    }
}

file sealed class ThrowingPcscDisposable : IDisposable
{
    public bool DisposeAttempted { get; private set; }

    public void Dispose()
    {
        DisposeAttempted = true;
        throw new PCSCException(SCardError.RemovedCard);
    }
}

/// Rewrites the certification PDF with the overlay identity so Attest can hash stamped bytes.
internal sealed class RecordingReportService : IReportService
{
    public Action? BeforeCompile { get; init; }
    public int GenerateCount { get; private set; }
    public ReportAttestation? LastIdentity { get; private set; }
    public bool ReturnEmptyPdf { get; set; }
    public byte[]? FixedPdf { get; init; }
    public string CompiledTitleSuffix { get; set; } = string.Empty;

    public Task<string> GeneratePdfAsync(TestRunRecord run, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<RunReportArtifact>> GenerateReportsAsync(
        TestRunRecord run,
        IReadOnlyList<string> kinds,
        DutHistoryReport? history = null,
        CancellationToken cancellationToken = default,
        ReportAttestation? compileIdentity = null)
    {
        GenerateCount++;
        LastIdentity = compileIdentity;
        var artifacts = new List<RunReportArtifact>();
        foreach (var kind in kinds)
        {
            var existing = run.Reports.FirstOrDefault(r =>
                string.Equals(r.Kind, kind, StringComparison.OrdinalIgnoreCase));
            if (existing is null || string.IsNullOrWhiteSpace(existing.PdfPath))
            {
                throw new InvalidOperationException($"Missing PDF for {kind}.");
            }

            var stamp = compileIdentity?.DisplayName ?? "unsigned";
            File.WriteAllBytes(existing.PdfPath, PdfTestFixture.CreateMinimalPdf(stamp));
            artifacts.Add(existing);
        }

        return Task.FromResult((IReadOnlyList<RunReportArtifact>)artifacts);
    }

    public Task<string> GenerateSuitePdfAsync(SuiteRunRecord suiteRun, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<byte[]> CompileTemplateAsync(TestRunRecord run, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<byte[]> CompileReportAsync(
        TestRunRecord run,
        string kind,
        CancellationToken cancellationToken = default,
        ReportAttestation? compileIdentity = null)
    {
        BeforeCompile?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        GenerateCount++;
        LastIdentity = compileIdentity;
        _ = run;
        _ = kind;
        var stamp = compileIdentity?.DisplayName ?? "unsigned";
        return Task.FromResult(ReturnEmptyPdf ? [] : FixedPdf ?? PdfTestFixture.CreateMinimalPdf(stamp + CompiledTitleSuffix));
    }
}

internal sealed class UnavailableEmbeddedBroker : IOperatorCredentialBroker, IEmbeddedPdfSigningBroker
{
    private static readonly OperatorCredential Credential = new()
    {
        DisplayName = "Presence Only",
        Serial = "PRESENCE-1",
        Transport = CredentialTransport.Contact,
        Thumbprint = null,
        CapturedAt = DateTimeOffset.UtcNow,
    };

    public Task<CredentialPreparationResult> PrepareSigningAsync(OperatorCredential credential, string? pin = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(CredentialPreparationResult.Failed(CredentialSignResult.Unavailable("No PIV signing certificate is available.")));
    }

    public bool IsMock => false;
    public bool CanSign => true;
    public bool CanSignPdf => true;
    public string? SigningAlgorithm => null;
    public string StatusText => "Signing unavailable";

    public Task<CredentialCaptureResult> WaitForPresenceAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        _ = timeout;
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new CredentialCaptureResult { Credential = Credential });
    }

    public Task<CredentialSignResult> TrySignPayloadAsync(
        byte[] payload,
        OperatorCredential credential,
        string? pin = null,
        CancellationToken cancellationToken = default)
    {
        _ = payload;
        _ = credential;
        _ = pin;
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(CredentialSignResult.Unavailable("No PIV signing certificate is available."));
    }

    public Task<CredentialSignResult> TrySignPdfAsync(
        byte[] pdf,
        OperatorCredential credential,
        string? pin = null,
        DateTimeOffset? signingTime = null,
        CancellationToken cancellationToken = default)
    {
        _ = pdf;
        _ = credential;
        _ = pin;
        _ = signingTime;
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(CredentialSignResult.Unavailable("No PIV signing certificate is available."));
    }
}


/// Uses a software key with the production PDF signer to exercise physical attestation.
file sealed class SoftwarePdfBroker : IOperatorCredentialBroker, IEmbeddedPdfSigningBroker, IDisposable
{
    public const string Pin = "123456";
    public const string DisplayName = "Software Certifier";
    private readonly RSA _key = RSA.Create(2048);
    private readonly RSA _otherKey = RSA.Create(2048);
    private readonly X509Certificate2 _certificate;
    private readonly X509Certificate2 _otherCertificate;
    public string Mode { get; set; } = "success";
    public OperatorCredential Credential { get; }

    public SoftwarePdfBroker()
    {
        _certificate = CreateCertificate(_key);
        _otherCertificate = CreateCertificate(_otherKey);
        Credential = Identity(_certificate.Thumbprint);
    }

    private static X509Certificate2 CreateCertificate(RSA key)
    {
        var request = new CertificateRequest("CN=" + DisplayName, key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
    }

    private static OperatorCredential Identity(string? thumbprint, string serial = "SOFTWARE-1") => new()
    {
        DisplayName = DisplayName,
        Serial = serial,
        Transport = CredentialTransport.Contact,
        Thumbprint = thumbprint,
        CapturedAt = new DateTimeOffset(2026, 8, 28, 12, 0, 0, TimeSpan.Zero),
    };

    public Task<CredentialPreparationResult> PrepareSigningAsync(OperatorCredential credential, string? pin = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(string.IsNullOrEmpty(pin)
            ? CredentialPreparationResult.Failed(CredentialSignResult.NeedPin("Enter badge PIN to sign."))
            : CredentialPreparationResult.Ready(new PreparedSoftwareSession(this)));
    }

    private sealed class PreparedSoftwareSession(SoftwarePdfBroker broker) : IPreparedCredentialSession, IEmbeddedPdfSigningBroker
    {
        public bool IsMock => false;
        public bool CanSign => true;
        public bool CanSignPdf => true;
        public string? SigningAlgorithm => broker.SigningAlgorithm;
        public string StatusText => broker.StatusText;
        public Task<CredentialCaptureResult> WaitForPresenceAsync(TimeSpan timeout, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CredentialSignResult> TrySignPayloadAsync(byte[] payload, OperatorCredential credential, string? pin = null, CancellationToken cancellationToken = default)
            => broker.TrySignPayloadAsync(payload, credential, pin, cancellationToken);
        public Task<CredentialSignResult> TrySignPdfAsync(byte[] pdf, OperatorCredential credential, string? pin = null, DateTimeOffset? signingTime = null, CancellationToken cancellationToken = default)
            => broker.TrySignPdfAsync(pdf, credential, pin, signingTime, cancellationToken);
        public void Dispose() { }
    }

    public bool IsMock => false;
    public bool CanSign => true;
    public bool CanSignPdf => true;
    public string? SigningAlgorithm => AttestationAlgorithm.PivRsaPkcs1Sha256;
    public string StatusText => "Software physical signing fixture";

    public Task<CredentialCaptureResult> WaitForPresenceAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new CredentialCaptureResult { Credential = Credential });
    }

    public Task<CredentialSignResult> TrySignPayloadAsync(byte[] payload, OperatorCredential credential,
        string? pin = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(pin))
            return Task.FromResult(CredentialSignResult.NeedPin("Enter badge PIN to sign."));
        return Task.FromResult(CredentialSignResult.Signed(
            _key.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
            SigningAlgorithm!, _certificate.RawData, _certificate.Thumbprint, Credential));
    }

    public Task<CredentialSignResult> TrySignPdfAsync(byte[] pdf, OperatorCredential credential,
        string? pin = null, DateTimeOffset? signingTime = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Mode == "cancel")
            throw new OperationCanceledException("Fixture canceled during PDF signing.");
        if (Mode == "failure")
            return Task.FromResult(CredentialSignResult.Failed("Signing failed after PIN."));
        if (Mode == "retry" || pin != Pin)
            return Task.FromResult(CredentialSignResult.Failed("Incorrect PIN; 2 retries remain.", 2));
        var actualCertificate = Mode == "different-signer" ? _otherCertificate : _certificate;
        var actualKey = Mode == "different-signer" ? _otherKey : _key;
        Assert.True(SoftwareSigningCertificate.TrySign(pdf, actualCertificate, actualKey, DisplayName,
            signingTime ?? Credential.CapturedAt, out var signedPdf, out var cms, out var error), error);
        var returnedCredential = Mode switch
        {
            "missing-credential" => null,
            "wrong-serial" => Identity(_certificate.Thumbprint, "OTHER-SERIAL"),
            "wrong-credential-thumbprint" => Identity(_otherCertificate.Thumbprint),
            _ => Credential,
        };
        return Task.FromResult(new CredentialSignResult
        {
            SignedPdf = Mode switch
            {
                "cms-only" => null,
                "missing-pdf" => [],
                "malformed-pdf" => "not a signed PDF"u8.ToArray(),
                "appended-bytes" => [.. signedPdf, .. "unsigned trailing bytes"u8.ToArray()],
                _ => signedPdf,
            },
            Signature = Mode == "missing-signature" ? null : cms,
            Algorithm = SigningAlgorithm,
            CertificateDer = Mode switch
            {
                "missing-certificate" => null,
                "malformed-certificate" => [0x01],
                "wrong-certificate" => _otherCertificate.RawData,
                _ => _certificate.RawData,
            },
            Thumbprint = Mode switch
            {
                "missing-thumbprint" => null,
                "wrong-thumbprint" => _otherCertificate.Thumbprint,
                _ => _certificate.Thumbprint,
            },
            Credential = returnedCredential,
            // Even a broker that incorrectly marks malformed success as unavailable cannot downgrade.
            PresenceFallbackAllowed = Mode != "success",
        });
    }

    public void Dispose()
    {
        _certificate.Dispose();
        _otherCertificate.Dispose();
        _key.Dispose();
        _otherKey.Dispose();
    }
}

file sealed record PublicationSnapshot(string Metadata, string WorkingPath, byte[] WorkingBytes,
    string IssuedPath, byte[] IssuedBytes, string SidecarPath, byte[] SidecarBytes, byte[] RunJson,
    string[] PublishedFiles)
{
    public static async Task<PublicationSnapshot> CaptureAsync(TestRunRecord run, FileRunStore store)
    {
        var working = ReportAttestationService.ResolveWorkingPdfPath(run, ReportKinds.Certification)!;
        var issued = ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification)!;
        var sidecar = Assert.Single(run.Attestations).SidecarPath!;
        var dir = store.GetRunDirectory(run.RunId);
        return new(JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord),
            working, await File.ReadAllBytesAsync(working), issued, await File.ReadAllBytesAsync(issued),
            sidecar, await File.ReadAllBytesAsync(sidecar), await File.ReadAllBytesAsync(Path.Combine(dir, "run.json")),
            [.. Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)]);
    }

    public async Task AssertUnchangedAsync(TestRunRecord run, FileRunStore store)
    {
        Assert.Equal(Metadata, JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord));
        Assert.Equal(WorkingPath, ReportAttestationService.ResolveWorkingPdfPath(run, ReportKinds.Certification));
        Assert.Equal(IssuedPath, ReportAttestationService.ResolveIssuedPdfPath(run, ReportKinds.Certification));
        Assert.Equal(WorkingBytes, await File.ReadAllBytesAsync(WorkingPath));
        Assert.Equal(IssuedBytes, await File.ReadAllBytesAsync(IssuedPath));
        Assert.Equal(SidecarBytes, await File.ReadAllBytesAsync(SidecarPath));
        var dir = store.GetRunDirectory(run.RunId);
        Assert.Equal(RunJson, await File.ReadAllBytesAsync(Path.Combine(dir, "run.json")));
        Assert.Equal(PublishedFiles,
            Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray());
    }
}

file sealed class FaultingRunStore(FileRunStore inner) : IRunStore
{
    public bool FailSave { get; set; }
    public bool CancelSave { get; set; }
    public Task SaveAsync(TestRunRecord run, CancellationToken cancellationToken = default)
        => CancelSave ? throw new OperationCanceledException("Fixture canceled at publication.")
            : FailSave ? throw new IOException("Fixture save failure.") : inner.SaveAsync(run, cancellationToken);
    public Task<TestRunRecord?> LoadAsync(string runId, CancellationToken cancellationToken = default)
        => inner.LoadAsync(runId, cancellationToken);
    public Task<IReadOnlyList<TestRunSummary>> ListAsync(CancellationToken cancellationToken = default)
        => inner.ListAsync(cancellationToken);
    public string GetRunDirectory(string runId) => inner.GetRunDirectory(runId);
}

internal sealed class TerminalFailureBroker : IOperatorCredentialBroker
{
    private readonly MockOperatorCredentialBroker _inner = new();
    public bool IsMock => true;
    public bool CanSign => true;
    public string? SigningAlgorithm => null;
    public string StatusText => "Test";
    public Task<CredentialCaptureResult> WaitForPresenceAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        => _inner.WaitForPresenceAsync(timeout, cancellationToken);
    public Task<CredentialSignResult> TrySignPayloadAsync(byte[] payload, OperatorCredential credential, string? pin = null, CancellationToken cancellationToken = default)
        => Task.FromResult(CredentialSignResult.Failed("Badge cannot sign. No PIV signing certificate."));
}

file sealed class TestMachinePolicyProvider(
    Func<bool> isolated,
    Func<string>? policyVersion = null,
    Func<string>? policyDigest = null,
    Func<string?>? approvedSigner = null) : IMachinePolicyProvider
{
    public ReportPolicySnapshot Capture()
    {
        var nonProduction = isolated();
        var version = policyVersion?.Invoke() ?? (nonProduction ? "test-isolated-v1" : "test-physical-v1");
        var digest = policyDigest?.Invoke() ?? (nonProduction ? "ISOLATED-DIGEST" : "PHYSICAL-DIGEST");
        var signers = new HashSet<string>(StringComparer.Ordinal);
        if (!nonProduction)
        {
            var signer = approvedSigner?.Invoke();
            _ = signers.Add(string.IsNullOrWhiteSpace(signer)
                ? "*"
                : ReportPolicySnapshot.NormalizeThumbprint(signer));
        }
        return new ReportPolicySnapshot(
            version,
            digest,
            "test-policy-station",
            nonProduction ? MachinePolicyModes.IsolatedNonProduction : MachinePolicyModes.Physical,
            MachinePolicyPurposes.Operator,
            AppContext.BaseDirectory,
            Environment.ProcessPath ?? "HardwareTest",
            Path.Combine(AppContext.BaseDirectory, "HardwareTest.OpenTap.Worker"),
            nonProduction,
            nonProduction,
            false,
            [],
            [],
            true,
            !nonProduction,
            PhysicalSigningBackend.Windows,
            null,
            signers);
    }
}
