using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HardwareTest.Core.IO;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Time;
using HardwareTest.Reporting.Pdf;

namespace HardwareTest.Core.Credentials;

/// Gates certification export/print on chip/tap presence, with optional signing.
public interface IReportAttestationService
{
    TimeSpan PresenceTimeout { get; }

    /// True when site policy requires a credential before exporting or printing this kind.
    bool NeedsAttestation(TestRunRecord run, string reportKind);

    bool HasValidAttestation(TestRunRecord run, string reportKind);
    bool HasValidAttestation(TestRunRecord run, string reportKind, string? revisionId)
        => revisionId is null && HasValidAttestation(run, reportKind);
    bool HasValidAttestationForPdf(TestRunRecord run, string reportKind, string pdfPath)
        => ReportAttestationService.PathEquals(ReportAttestationService.ResolveIssuedPdfPath(run, reportKind), pdfPath)
           && HasValidAttestation(run, reportKind);

    Task<ReportAttestationResult> AttestAsync(
        TestRunRecord run,
        string reportKind,
        OperatorCredential? credential = null,
        string? pin = null,
        bool skipSigning = false,
        CancellationToken cancellationToken = default);
}

/// Captures a badge, writes a sidecar, and stamps the run record.
public sealed class ReportAttestationService : IReportAttestationService
{
    public const string PackageKind = "package";
    public static readonly TimeSpan DefaultPresenceTimeout = TimeSpan.FromSeconds(20);

    private readonly IOperatorCredentialBroker _broker;
    private readonly IRunStore _runStore;
    private readonly AppSettings _settings;
    private readonly IClock _clock;
    private readonly Lazy<IReportService>? _reports;
    private readonly IReportRevisionStore _revisions;

    public ReportAttestationService(
        IOperatorCredentialBroker broker,
        IRunStore runStore,
        AppSettings settings,
        IClock? clock = null,
        Lazy<IReportService>? reports = null,
        IReportRevisionStore? revisions = null)
    {
        _broker = broker;
        _runStore = runStore;
        _settings = settings;
        _clock = clock ?? SystemClock.Instance;
        _reports = reports;
        _revisions = revisions ?? new FileReportRevisionStore(runStore, _clock);
        PresenceTimeout = DefaultPresenceTimeout;
    }

    public TimeSpan PresenceTimeout { get; init; }

    public bool NeedsAttestation(TestRunRecord run, string reportKind)
    {
        if (!_settings.RequireAttestationBeforeExport)
        {
            return false;
        }

        if (string.Equals(reportKind, ReportKinds.Certification, StringComparison.OrdinalIgnoreCase)
            || string.Equals(reportKind, PackageKind, StringComparison.OrdinalIgnoreCase))
        {
            return run.Reports.Any(r =>
                string.Equals(r.Kind, ReportKinds.Certification, StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

    public bool HasValidAttestation(TestRunRecord run, string reportKind)
        => HasValidAttestation(run, reportKind, null);

    public bool HasValidAttestation(TestRunRecord run, string reportKind, string? revisionId)
    {
        if (run.Simulation is not null) return false;

        var lookupKind = string.Equals(reportKind, PackageKind, StringComparison.OrdinalIgnoreCase)
            ? ReportKinds.Certification
            : reportKind;
        var artifact = revisionId is null ? ReportRevisions.Latest(run, lookupKind) : run.Reports.FirstOrDefault(r =>
            ReportArtifactRoles.IsIssued(r.Role) && string.Equals(r.Kind, lookupKind, StringComparison.OrdinalIgnoreCase)
            && r.RevisionId == revisionId);
        return HasValidArtifact(run, artifact)
            && (!string.Equals(reportKind, PackageKind, StringComparison.OrdinalIgnoreCase) || MatchesCurrentRun(run, artifact!));
    }

    public bool HasValidAttestationForPdf(TestRunRecord run, string reportKind, string pdfPath)
    {
        if (run.Simulation is not null) return false;

        var kind = string.Equals(reportKind, PackageKind, StringComparison.OrdinalIgnoreCase)
            ? ReportKinds.Certification : reportKind;
        var artifact = run.Reports.FirstOrDefault(r => ReportArtifactRoles.IsIssued(r.Role)
            && string.Equals(r.Kind, kind, StringComparison.OrdinalIgnoreCase)
            && PathEquals(r.PdfPath, pdfPath));
        return HasValidArtifact(run, artifact);
    }

    public static bool MatchesCurrentRun(TestRunRecord run, RunReportArtifact artifact, Func<string, string>? resolvePath = null)
    {
        if (artifact.RevisionId is null) return true;
        if (string.IsNullOrWhiteSpace(artifact.RunSnapshotPath)) return false;
        try
        {
            var snapshotPath = resolvePath?.Invoke(artifact.RunSnapshotPath) ?? artifact.RunSnapshotPath;
            var saved = JsonSerializer.Deserialize(File.ReadAllBytes(snapshotPath), AppJsonContext.Default.TestRunRecord);
            if (saved is null) return false;
            var stamp = resolvePath is null ? FindForArtifact(run, artifact) : FindRecordedAttestation(run, artifact);
            if (string.IsNullOrWhiteSpace(saved.OperatorName) && stamp?.DisplayName == run.OperatorName)
                saved.OperatorName = run.OperatorName;
            return ReportRevisions.SameRenderedEvidence(run, saved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    /// Checks stored-file consistency for package capture; it does not establish signer approval.
    /// Certification gates must also call an instance HasValidAttestation method, which applies station policy.
    public static bool HasIntactIssuedFiles(TestRunRecord run, RunReportArtifact artifact, Func<string, string>? resolvePath = null)
    {
        var stamp = FindRecordedAttestation(run, artifact);
        var pdfPath = resolvePath?.Invoke(artifact.PdfPath) ?? artifact.PdfPath;
        if (artifact.RevisionId is null && stamp is null) return true;
        if (stamp?.SidecarPath is not { } recordedSidecarPath) return false;
        var sidecarPath = resolvePath?.Invoke(recordedSidecarPath) ?? recordedSidecarPath;
        if (artifact.RevisionId is null)
        {
            if (!SidecarMatches(stamp, artifact.SidecarSha256, requireHash: false, sidecarPath)) return false;
            var signed = string.Equals(stamp.Kind, AttestationKind.Signed, StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(stamp.PdfSha256)) return !signed;
            if (!File.Exists(pdfPath) || !string.Equals(HashFile(pdfPath), stamp.PdfSha256, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!signed) return true;
            // This helper checks package/history integrity; HasValidArtifact applies current authorization policy.
            return stamp.EmbeddedInPdf
                ? EmbeddedSignatureMatches(stamp, pdfPath, stamp.PdfSha256)
                : SignatureMatches(stamp, stamp.PdfSha256, sidecarPath, allowMockSignature: true);
        }

        if (string.IsNullOrWhiteSpace(artifact.RunSnapshotPath)) return false;
        var snapshotPath = resolvePath?.Invoke(artifact.RunSnapshotPath) ?? artifact.RunSnapshotPath;
        return File.Exists(pdfPath)
            && string.Equals(HashFile(pdfPath), stamp.PdfSha256, StringComparison.OrdinalIgnoreCase)
            && File.Exists(snapshotPath)
            && string.Equals(HashFile(snapshotPath), stamp.RunJsonSha256, StringComparison.OrdinalIgnoreCase)
            && SidecarMatches(stamp, artifact.SidecarSha256, sidecarPath: sidecarPath);
    }

    private bool HasValidArtifact(TestRunRecord run, RunReportArtifact? artifact)
    {
        var attestation = artifact is null ? null : FindForArtifact(run, artifact);
        if (attestation is null)
        {
            return false;
        }

        var pdfPath = artifact?.PdfPath;
        if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath))
        {
            return false;
        }

        if (artifact!.RevisionId is not null && (string.IsNullOrWhiteSpace(artifact.RunSnapshotPath)
            || !File.Exists(artifact.RunSnapshotPath)
            || !string.Equals(HashFile(artifact.RunSnapshotPath), attestation.RunJsonSha256, StringComparison.OrdinalIgnoreCase)
            || !SidecarMatches(attestation, artifact.SidecarSha256)))
        {
            return false;
        }

        var pdfHash = HashFile(pdfPath);
        if (!string.Equals(pdfHash, attestation.PdfSha256, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(attestation.Kind, AttestationKind.Signed, StringComparison.OrdinalIgnoreCase)
            && attestation.EmbeddedInPdf)
        {
            return ApprovedEmbeddedSignatureMatches(attestation, pdfPath, pdfHash);
        }

        if (string.Equals(attestation.Kind, AttestationKind.Signed, StringComparison.OrdinalIgnoreCase))
        {
            return SignatureMatches(attestation, pdfHash, attestation.SidecarPath, AllowsMockAttestation());
        }

        return string.Equals(attestation.Kind, AttestationKind.Presence, StringComparison.OrdinalIgnoreCase)
            && _settings.AllowPresenceInLieuOfSigning;
    }

    public async Task<ReportAttestationResult> AttestAsync(
        TestRunRecord run,
        string reportKind,
        OperatorCredential? credential = null,
        string? pin = null,
        bool skipSigning = false,
        CancellationToken cancellationToken = default)
    {
        ReportEvidenceWriteGuard.RequireReportWritable(run, _runStore.GetRunDirectory(run.RunId));
        using var operation = await ReportRevisions.LockAsync(_runStore.GetRunDirectory(run.RunId), cancellationToken).ConfigureAwait(false);
        var (candidate, baseline) = await ReportRevisions.CaptureInputsAsync(run, _runStore, cancellationToken).ConfigureAwait(false);
        if (candidate.IsInProgress) return Failure(credential, "Wait for the run to finish before certifying a report.");
        var result = await AttestCoreAsync(candidate, reportKind, credential, pin, skipSigning, baseline, cancellationToken).ConfigureAwait(false);
        if (result.Succeeded) ReportRevisions.PublishHistory(run, candidate);
        return result;
    }

    private async Task<ReportAttestationResult> AttestCoreAsync(
        TestRunRecord run, string reportKind, OperatorCredential? credential, string? pin,
        bool skipSigning, RunEvidenceSnapshot? baseline, CancellationToken cancellationToken)
    {
        ReportEvidenceWriteGuard.RequireReportWritable(run, _runStore.GetRunDirectory(run.RunId));
        if (run.Simulation is not null)
            return Failure(null, "Simulation reports support diagnostic use only.");

        var broker = SnapshotBroker();
        var allowPresence = _settings.AllowPresenceInLieuOfSigning;
        var targetKind = string.Equals(reportKind, PackageKind, StringComparison.OrdinalIgnoreCase)
            ? ReportKinds.Certification
            : reportKind;
        var captured = credential;
        if (captured is null)
        {
            var capture = await broker.WaitForPresenceAsync(PresenceTimeout, cancellationToken).ConfigureAwait(false);
            if (!capture.Succeeded || capture.Credential is null)
            {
                return Failure(null, capture.Error ?? "Present a badge to certify this report.");
            }
            captured = capture.Credential;
        }

        if (skipSigning || !broker.CanSign)
        {
            return await AttestPresenceAsync(run, targetKind, captured, allowPresence, baseline, cancellationToken)
                .ConfigureAwait(false);
        }
        if (!broker.IsMock && (!broker.CanSignPdf || broker is not IEmbeddedPdfSigningBroker))
        {
            return Failure(captured, "The physical credential does not support embedded PDF signing.");
        }

        if (!broker.IsMock && !string.IsNullOrWhiteSpace(captured.Thumbprint) && ApprovedSignerThumbprint(captured.Thumbprint) is null)
            return Failure(captured, "The signing badge certificate is not approved by station report signer policy.");

        var preparation = await broker.PrepareSigningAsync(captured, pin, cancellationToken).ConfigureAwait(false);
        using var signer = preparation.Session;
        if (signer is null)
        {
            var failure = preparation.Failure;
            if (failure is null) return Failure(captured, "Signing preparation failed.");
            if (failure.PinRequired || failure.PinRetriesRemaining is not null)
                return Failure(captured, failure.Error ?? "Enter badge PIN to sign.", pinRequired: failure.PinRetriesRemaining != 0);
            return failure.PresenceFallbackAllowed
                ? await AttestPresenceAsync(run, targetKind, captured, allowPresence, baseline, cancellationToken).ConfigureAwait(false)
                : Failure(captured, failure.Error ?? "Signing preparation failed.");
        }
        if (signer.IsMock != broker.IsMock || !signer.CanSign
            || (!signer.IsMock && (!signer.CanSignPdf || signer is not IEmbeddedPdfSigningBroker)))
        {
            return Failure(captured, "The prepared signer does not support the selected signing contract.");
        }

        var runHash = HashBytes(JsonSerializer.SerializeToUtf8Bytes(run, AppJsonContext.Default.TestRunRecord));

        var (Pdf, Error) = await CompileCandidateAsync(run, targetKind, captured,
            signer.IsMock ? AttestationSignatureFormat.DetachedSidecar : AttestationSignatureFormat.PadesBasic, cancellationToken)
            .ConfigureAwait(false);
        if (Error is not null || Pdf is not { Length: > 0 })
        {
            return Failure(captured, Error ?? "Certification PDF is missing. Generate reports first.");
        }

        if (!signer.IsMock)
        {
            var embedded = (IEmbeddedPdfSigningBroker)signer;
            if (ApprovedSignerThumbprint(captured.Thumbprint) is null)
                return Failure(captured, "The signing badge certificate is no longer approved by station report signer policy.");
            var signingTime = _clock.UtcNow;
            var sign = await embedded.TrySignPdfAsync(Pdf, captured, pin, signingTime, cancellationToken)
                .ConfigureAwait(false);
            if (sign.PinRequired || sign.PinRetriesRemaining is not null)
            {
                return Failure(captured, sign.Error ?? "Enter badge PIN to sign.", pinRequired: sign.PinRetriesRemaining != 0);
            }
            if (!sign.Succeeded)
            {
                return sign.PresenceFallbackAllowed
                    ? await AttestPresenceAsync(run, targetKind, captured, allowPresence, baseline, cancellationToken).ConfigureAwait(false)
                    : Failure(captured, sign.Error ?? "Signing failed.");
            }
            if (!PhysicalResultMatches(sign, captured, out var error))
            {
                return Failure(captured, error ?? "Embedded PDF signature did not verify.");
            }
            if (ApprovedSignerThumbprint(sign.Thumbprint) is null)
            {
                return Failure(captured, "The signing badge certificate is not approved by station report signer policy.");
            }
            return await PublishAsync(run, targetKind, sign.Credential!, sign.SignedPdf!, runHash,
                AttestationKind.Signed, sign, embedded: true, baseline, cancellationToken).ConfigureAwait(false);
        }

        var payload = Encoding.UTF8.GetBytes($"{HashBytes(Pdf)}:{runHash}");
        var mockSign = await signer.TrySignPayloadAsync(payload, captured, pin, cancellationToken).ConfigureAwait(false);
        if (mockSign.PinRequired || mockSign.PinRetriesRemaining is not null)
        {
            return Failure(captured, mockSign.Error ?? "Enter badge PIN to sign.", pinRequired: mockSign.PinRetriesRemaining != 0);
        }
        if (!mockSign.Succeeded)
        {
            return mockSign.PresenceFallbackAllowed
                ? await AttestPresenceAsync(run, targetKind, captured, allowPresence, baseline, cancellationToken).ConfigureAwait(false)
                : Failure(captured, mockSign.Error ?? "Signing failed.");
        }
        if (!string.Equals(mockSign.Algorithm, AttestationAlgorithm.MockHmac, StringComparison.Ordinal)
            || mockSign.Signature is not { Length: > 0 }
            || !MockOperatorCredentialBroker.VerifyMockSignature(payload, mockSign.Signature))
        {
            return Failure(captured, "The mock report signature did not verify.");
        }
        return await PublishAsync(run, targetKind, mockSign.Credential ?? captured, Pdf, runHash,
            AttestationKind.Signed, mockSign, embedded: false, baseline, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(byte[]? Pdf, string? Error)> CompileCandidateAsync(
        TestRunRecord run, string kind, OperatorCredential captured, string? proofFormat,
        CancellationToken cancellationToken)
    {
        var candidate = await TryCompileOverlayAsync(run, kind, captured, proofFormat, cancellationToken)
            .ConfigureAwait(false);
        if (candidate.Error is not null || candidate.Pdf is not null)
        {
            return candidate;
        }
        var path = ResolveWorkingPdfPath(run, kind);
        return string.IsNullOrWhiteSpace(path) || !File.Exists(path)
            ? (null, "Certification PDF is missing. Generate reports first.")
            : (await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false), null);
    }

    private async Task<ReportAttestationResult> AttestPresenceAsync(
        TestRunRecord run, string kind, OperatorCredential captured, bool allowPresence, RunEvidenceSnapshot? baseline,
        CancellationToken cancellationToken)
    {
        if (!allowPresence)
        {
            return Failure(captured, "This badge cannot sign, and presence-only attestation is disabled.");
        }
        var (Pdf, Error) = await CompileCandidateAsync(run, kind, captured, null, cancellationToken)
            .ConfigureAwait(false);
        if (Error is not null || Pdf is not { Length: > 0 })
        {
            return Failure(captured, Error ?? "Certification PDF is missing. Generate reports first.");
        }
        var runHash = HashBytes(JsonSerializer.SerializeToUtf8Bytes(run, AppJsonContext.Default.TestRunRecord));
        return await PublishAsync(run, kind, captured, Pdf, runHash,
            AttestationKind.Presence, null, embedded: false, baseline, cancellationToken).ConfigureAwait(false);
    }

    private bool PhysicalResultMatches(CredentialSignResult sign, OperatorCredential captured, out string? error)
    {
        error = "The signing badge does not match the badge that was captured.";
        if (sign.SignedPdf is not { Length: > 0 } || sign.Signature is not { Length: > 0 }
            || sign.CertificateDer is not { Length: > 0 } || sign.Credential is null)
        {
            error = "The physical credential did not return a complete signed PDF and certificate identity.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(captured.Serial) || string.IsNullOrWhiteSpace(captured.Thumbprint)
            || !string.Equals(captured.Serial, sign.Credential.Serial, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(captured.Thumbprint, sign.Thumbprint, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(captured.Thumbprint, sign.Credential.Thumbprint, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(captured.Thumbprint, Convert.ToHexString(SHA1.HashData(sign.CertificateDer)),
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        try
        {
            using var certificate = X509CertificateLoader.LoadCertificate(sign.CertificateDer);
            ReportSigningPolicy.Require(certificate, captured.Thumbprint, _clock);
        }
        catch (SigningPolicyException rejection)
        {
            error = rejection.Message;
            return false;
        }
        catch (CryptographicException)
        {
            error = "The signing certificate is invalid.";
            return false;
        }
        return PadesSignature.TryVerify(sign.SignedPdf, captured.Thumbprint, out error);
    }

    private async Task<ReportAttestationResult> PublishAsync(
        TestRunRecord run, string kind, OperatorCredential party, byte[] pdf, string runHash,
        string attestationKind, CredentialSignResult? sign, bool embedded, RunEvidenceSnapshot? baseline, CancellationToken cancellationToken)
    {
        var dir = _runStore.GetRunDirectory(run.RunId);
        ReportEvidenceWriteGuard.RequireReportWritable(run, dir);
        cancellationToken.ThrowIfCancellationRequested();
        var document = new ReportAttestation
        {
            Kind = attestationKind,
            ReportKind = kind,
            DisplayName = party.DisplayName,
            Serial = party.Serial,
            Transport = party.Transport,
            Thumbprint = sign?.Thumbprint ?? party.Thumbprint,
            PdfSha256 = HashBytes(pdf),
            RunJsonSha256 = runHash,
            Algorithm = sign?.Algorithm ?? AttestationAlgorithm.Presence,
            SignatureFormat = sign is null ? null
                : embedded ? AttestationSignatureFormat.PadesBasic : AttestationSignatureFormat.DetachedSidecar,
            EmbeddedInPdf = embedded,
            CapturedAt = party.CapturedAt == default ? _clock.UtcNow : party.CapturedAt,
        };
        var sidecar = new ReportAttestationSidecar
        {
            Attestation = document,
            SignatureBase64 = sign?.Signature is { Length: > 0 } signature ? Convert.ToBase64String(signature) : null,
            CertificateBase64 = sign?.CertificateDer is { Length: > 0 } certificate ? Convert.ToBase64String(certificate) : null,
        };
        try
        {
            await _revisions.CommitFromEvidenceAsync(run, kind, pdf, sidecar, baseline, cancellationToken, operationLockHeld: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Failure(party, "Could not publish the issued report. " + ex.Message); }
        return new ReportAttestationResult
        {
            Succeeded = true,
            Credential = party,
            Message = $"{(embedded || sign is not null ? "Signed" : "Recorded presence")} for {party.DisplayName} ({party.Transport}).",
            Attestation = run.Attestations.Last(a => string.Equals(a.ReportKind, kind, StringComparison.OrdinalIgnoreCase)),
        };
    }

    private static ReportAttestationResult Failure(OperatorCredential? credential, string message, bool pinRequired = false)
        => new() { Succeeded = false, Credential = credential, Message = message, PinRequired = pinRequired };

    private async Task<(byte[]? Pdf, string? Error)> TryCompileOverlayAsync(
        TestRunRecord run,
        string targetKind,
        OperatorCredential captured,
        string? proofFormat,
        CancellationToken cancellationToken)
    {
        if (_reports is null)
        {
            return (null, null);
        }

        var overlay = new ReportAttestation
        {
            Kind = proofFormat is null ? AttestationKind.Presence : AttestationKind.Signed,
            SignatureFormat = proofFormat,
            EmbeddedInPdf = proofFormat == AttestationSignatureFormat.PadesBasic,
            Algorithm = proofFormat == AttestationSignatureFormat.DetachedSidecar ? AttestationAlgorithm.MockHmac : null,
            ReportKind = targetKind,
            DisplayName = captured.DisplayName,
            Serial = captured.Serial,
            Transport = captured.Transport,
            CapturedAt = captured.CapturedAt == default ? _clock.UtcNow : captured.CapturedAt,
        };

        try
        {
            var bytes = await _reports.Value
                .CompileReportAsync(run, targetKind, cancellationToken, overlay)
                .ConfigureAwait(false);
            if (bytes.Length == 0)
            {
                return (bytes, "Certification PDF compile produced no bytes.");
            }

            return (bytes, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, "Could not stamp the certification PDF. " + ex.Message);
        }
    }

    public static ReportAttestation? Find(TestRunRecord run, string reportKind)
    {
        var artifact = ReportRevisions.Latest(run, reportKind);
        return artifact is null ? null : FindForArtifact(run, artifact);
    }

    public static ReportAttestation? FindForArtifact(TestRunRecord run, RunReportArtifact artifact)
    {
        if (string.IsNullOrWhiteSpace(artifact.PdfPath) || !File.Exists(artifact.PdfPath)) return null;
        try
        {
            var hash = HashFile(artifact.PdfPath);
            var stamp = FindRecordedAttestation(run, artifact);
            return string.Equals(stamp?.PdfSha256, hash, StringComparison.OrdinalIgnoreCase) ? stamp : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static ReportAttestation? FindRecordedAttestation(TestRunRecord run, RunReportArtifact artifact)
    {
        if (string.IsNullOrWhiteSpace(artifact.PdfPath)) return null;
        var sidecarPath = Path.ChangeExtension(artifact.PdfPath, ".attestation.json");
        return run.Attestations.LastOrDefault(a => a.RevisionId == artifact.RevisionId
            && string.Equals(a.ReportKind, artifact.Kind, StringComparison.OrdinalIgnoreCase)
            && PathEquals(a.SidecarPath, sidecarPath));
    }

    public static string? ResolveDefaultWorkingPdfPath(TestRunRecord run, string defaultKind)
        => ResolveWorkingPdfPath(run, defaultKind)
           ?? ResolveWorkingPdfPath(run, ReportKinds.Status)
           ?? run.Reports.FirstOrDefault(r => ReportArtifactRoles.IsWorking(r.Role)
               && !string.IsNullOrWhiteSpace(r.PdfPath))?.PdfPath;

    public static string? ResolvePdfPath(TestRunRecord run, string reportKind)
    {
        var issued = ReportRevisions.Latest(run, reportKind);
        return issued is null ? ResolveWorkingPdfPath(run, reportKind) : issued.PdfPath;
    }

    public static string? ResolveIssuedPdfPath(TestRunRecord run, string reportKind)
        => ReportRevisions.Latest(run, reportKind)?.PdfPath;

    public static string? ResolveWorkingPdfPath(TestRunRecord run, string reportKind)
    {
        var match = run.Reports.FirstOrDefault(r =>
            string.Equals(r.Kind, reportKind, StringComparison.OrdinalIgnoreCase)
            && ReportArtifactRoles.IsWorking(r.Role)
            && !string.IsNullOrWhiteSpace(r.PdfPath));
        if (match is not null && !string.IsNullOrWhiteSpace(match.PdfPath))
        {
            return match.PdfPath;
        }

        return null;
    }

    /// Run folder name for `runs/{id}/{kind}.pdf` or `runs/{id}/issued/{kind}.pdf`.
    public static string? GuessRunIdFromPdfPath(string pdfPath)
    {
        if (string.IsNullOrWhiteSpace(pdfPath))
        {
            return null;
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(pdfPath));
        if (string.IsNullOrWhiteSpace(dir))
        {
            return null;
        }

        var current = new DirectoryInfo(dir);
        for (var depth = 0; current is not null && depth < 4; depth++, current = current.Parent)
        {
            if (string.Equals(current.Name, ReportArtifactRoles.DirectoryName, StringComparison.OrdinalIgnoreCase))
                return current.Parent?.Name;
        }

        return Path.GetFileName(dir);
    }

    /// Report paths follow Windows casing rules only on Windows; distinct Unix files stay distinct.
    public static bool PathEquals(string? left, string? right)
        => string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public static bool RunOwnsPdf(TestRunRecord run, string pdfPath) => run.Reports.Any(r => PathEquals(r.PdfPath, pdfPath));

    public static string KindForPdf(TestRunRecord run, string pdfPath)
    {
        var match = run.Reports.FirstOrDefault(r =>
            PathEquals(r.PdfPath, pdfPath));
        if (match is not null && !string.IsNullOrWhiteSpace(match.Kind))
        {
            return match.Kind;
        }

        throw new InvalidOperationException("The PDF is not a report artifact owned by this run.");
    }

    /// Issued PDF when present for this path's kind; otherwise the given path.
    public static string ResolvePrintOrExportPdfPath(TestRunRecord run, string pdfPath)
    {
        if (run.Reports.Any(r => ReportArtifactRoles.IsIssued(r.Role)
            && PathEquals(r.PdfPath, pdfPath)))
        {
            return pdfPath;
        }

        var kind = KindForPdf(run, pdfPath);
        var issued = ReportRevisions.Latest(run, kind);
        return issued is null ? pdfPath : issued.PdfPath ?? throw new IOException("The issued revision has no PDF path.");
    }

    private static string HashBytes(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static bool EmbeddedSignatureMatches(ReportAttestation attestation, string pdfPath, string pdfHash)
        => EmbeddedSignatureMatches(attestation, pdfPath, pdfHash, attestation.Thumbprint);

    private bool ApprovedEmbeddedSignatureMatches(ReportAttestation attestation, string pdfPath, string pdfHash)
    {
        var approvedThumbprint = ApprovedSignerThumbprint(attestation.Thumbprint);
        return approvedThumbprint is not null
            && EmbeddedSignatureMatches(attestation, pdfPath, pdfHash, approvedThumbprint);
    }

    private static bool EmbeddedSignatureMatches(
        ReportAttestation attestation, string pdfPath, string pdfHash, string? expectedSignerThumbprint)
    {
        if (!string.Equals(pdfHash, attestation.PdfSha256, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var pdf = File.ReadAllBytes(pdfPath);
            return string.Equals(attestation.SignatureFormat, AttestationSignatureFormat.PadesBasic, StringComparison.Ordinal)
                && PadesSignature.TryVerify(pdf, expectedSignerThumbprint, out _);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private string? ApprovedSignerThumbprint(string? recordedThumbprint)
    {
        var normalizedRecorded = NormalizeCertificateThumbprint(recordedThumbprint);
        if (normalizedRecorded is null)
        {
            return null;
        }

        foreach (var configured in _settings.ApprovedReportSignerThumbprints ?? [])
        {
            var approved = NormalizeCertificateThumbprint(configured);
            if (approved is not null && string.Equals(approved, normalizedRecorded, StringComparison.Ordinal))
            {
                return approved;
            }
        }

        return null;
    }

    private static string? NormalizeCertificateThumbprint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = new StringBuilder(40);
        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character) || character is ':' or '-')
            {
                continue;
            }
            if (!char.IsAsciiHexDigit(character))
            {
                return null;
            }
            _ = normalized.Append(char.ToUpperInvariant(character));
        }

        return normalized.Length == 40 ? normalized.ToString() : null;
    }

    private IOperatorCredentialBroker SnapshotBroker()
        => _broker is SettingsBackedCredentialBroker configured ? configured.Snapshot() : _broker;

    private bool AllowsMockAttestation()
    {
        var broker = SnapshotBroker();
        return _settings.UseMockOperatorCredential && broker.IsMock;
    }

    private static bool SignatureMatches(
        ReportAttestation attestation,
        string pdfHash,
        string? sidecarPath,
        bool allowMockSignature)
    {
        if (string.IsNullOrWhiteSpace(sidecarPath) || !File.Exists(sidecarPath))
        {
            return false;
        }

        using var stream = File.OpenRead(sidecarPath);
        var sidecar = JsonSerializer.Deserialize(stream, AppJsonContext.Default.ReportAttestationSidecar);
        if (sidecar?.SignatureBase64 is null
            || !string.Equals(attestation.SignatureFormat, AttestationSignatureFormat.DetachedSidecar, StringComparison.Ordinal)
            || !string.Equals(pdfHash, attestation.PdfSha256, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(sidecar.SignatureBase64);
        }
        catch (FormatException)
        {
            return false;
        }

        var payload = Encoding.UTF8.GetBytes($"{attestation.PdfSha256}:{attestation.RunJsonSha256}");
        var algorithm = attestation.Algorithm;
        if (string.Equals(algorithm, AttestationAlgorithm.MockHmac, StringComparison.Ordinal))
        {
            return allowMockSignature
                && MockOperatorCredentialBroker.VerifyMockSignature(payload, signature);
        }

        return false;
    }

    private static bool SidecarMatches(ReportAttestation attestation, string? expectedHash, bool requireHash = true, string? sidecarPath = null)
    {
        sidecarPath ??= attestation.SidecarPath;
        if (string.IsNullOrWhiteSpace(sidecarPath) || (requireHash && string.IsNullOrWhiteSpace(expectedHash)))
            return false;
        try
        {
            if (!string.IsNullOrWhiteSpace(expectedHash)
                && !string.Equals(HashFile(sidecarPath), expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            using var stream = File.OpenRead(sidecarPath);
            var sidecar = JsonSerializer.Deserialize(stream, AppJsonContext.Default.ReportAttestationSidecar);
            return sidecar is not null && JsonSerializer.Serialize(sidecar.Attestation, AppJsonContext.Default.ReportAttestation)
                == JsonSerializer.Serialize(attestation, AppJsonContext.Default.ReportAttestation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

}

/// Disk sidecar next to the PDF (signature bytes stay off the run JSON).
