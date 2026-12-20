using System.Collections.Concurrent;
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
using HardwareTest.MachinePolicy;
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

    /// Independently verifies signed issued evidence and mints one in-memory action authorization.
    ReportActionAuthorization? AuthorizeAction(
        TestRunRecord run,
        string reportKind,
        string? pdfPath,
        ReportActionKind action)
        => null;

    /// Preview callers must carry the displayed revision through every prompt and retry.
    Task<ReportAttestationResult> AttestReviewedAsync(
        TestRunRecord run, string reportKind, ReviewedWorkingReport review, ReportActionKind? action,
        OperatorCredential? credential, string? pin, bool skipSigning, CancellationToken cancellationToken);

    Task<ReportAttestationResult> AttestAsync(
        TestRunRecord run,
        string reportKind,
        OperatorCredential? credential = null,
        string? pin = null,
        bool skipSigning = false,
        CancellationToken cancellationToken = default);

    /// Issues evidence for a requested action. Presence authority is returned only by this fresh capture path.
    Task<ReportAttestationResult> AttestForActionAsync(
        TestRunRecord run,
        string reportKind,
        ReportActionKind action,
        OperatorCredential? credential = null,
        string? pin = null,
        bool skipSigning = false,
        CancellationToken cancellationToken = default)
        => AttestAsync(run, reportKind, credential, pin, skipSigning, cancellationToken);
}

/// Captures a badge, writes a sidecar, and stamps the run record.
public class ReportAttestationService : IReportAttestationService
{
    public const string PackageKind = "package";
    public static readonly TimeSpan DefaultPresenceTimeout = TimeSpan.FromSeconds(20);

    private readonly IOperatorCredentialBroker _broker;
    private readonly IRunStore _runStore;
    private readonly AppSettings _settings;
    private readonly IMachinePolicyProvider _machinePolicy;
    private readonly IClock _clock;
    private readonly Lazy<IReportService>? _reports;
    private readonly IReportRevisionStore _revisions;
    private readonly ConcurrentDictionary<Guid, InMemoryActionGrant> _actionGrants = new();

    private sealed record InMemoryActionGrant(
        Guid TransitionId,
        DateTimeOffset ExpiresAt,
        string PolicyDigest,
        string PolicyVersion,
        string StationId,
        IOperatorCredentialBroker Broker,
        long BrokerGeneration,
        string RunId,
        string RevisionId,
        string ReportKind,
        ReportActionKind Action,
        string AttestationKind,
        string Source,
        bool NonProduction,
        string PdfPath,
        string PdfSha256,
        string RunSnapshotPath,
        string RunJsonSha256,
        string SidecarPath,
        string SidecarSha256);

    public ReportAttestationService(
        IOperatorCredentialBroker broker,
        IRunStore runStore,
        AppSettings settings,
        IMachinePolicyProvider machinePolicy,
        IClock? clock = null,
        Lazy<IReportService>? reports = null,
        IReportRevisionStore? revisions = null)
    {
        _broker = broker;
        _runStore = runStore;
        _settings = settings;
        _machinePolicy = machinePolicy;
        _clock = clock ?? SystemClock.Instance;
        _reports = reports;
        _revisions = revisions ?? new FileReportRevisionStore(runStore, _clock);
        PresenceTimeout = DefaultPresenceTimeout;
    }

    public TimeSpan PresenceTimeout { get; init; }

    public bool NeedsAttestation(TestRunRecord run, string reportKind)
    {
        if (string.Equals(reportKind, ReportKinds.Certification, StringComparison.OrdinalIgnoreCase)
            || string.Equals(reportKind, PackageKind, StringComparison.OrdinalIgnoreCase))
        {
            var required = !TryCapturePolicy(out var policy) || policy.RequireAttestation;
            return required && run.Reports.Any(r =>
                string.Equals(r.Kind, ReportKinds.Certification, StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

    public bool HasValidAttestation(TestRunRecord run, string reportKind)
        => HasValidAttestation(run, reportKind, null);

    public bool HasValidAttestation(TestRunRecord run, string reportKind, string? revisionId)
    {
        if (run.HasWorkerLoss || run.IsDiagnosticSelection || run.Simulation is not null) return false;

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
        if (run.HasWorkerLoss || run.IsDiagnosticSelection || run.Simulation is not null) return false;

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
            var stamp = resolvePath is null ? FindForArtifact(run, artifact) : FindRecordedAttestation(run, artifact);
            if (stamp is null) return false;
            var snapshot = ReadEvidence(run, artifact.RunSnapshotPath, RunEvidenceFiles.LocationFor(artifact), resolvePath);
            var saved = JsonSerializer.Deserialize(snapshot, AppJsonContext.Default.TestRunRecord);
            if (saved is null) return false;
            if (string.IsNullOrWhiteSpace(saved.OperatorName) && stamp?.DisplayName == run.OperatorName)
                saved.OperatorName = run.OperatorName;
            return ReportRevisions.SameRenderedEvidence(run, saved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return false;
        }
    }

    /// Checks stored-file consistency for package capture; it does not establish signer approval.
    /// Certification gates must also call an instance HasValidAttestation method, which applies station policy.
    public static bool HasIntactIssuedFiles(TestRunRecord run, RunReportArtifact artifact, Func<string, string>? resolvePath = null)
    {
        var stamp = FindRecordedAttestation(run, artifact);
        if (artifact.RevisionId is null && stamp is null) return true;
        if (stamp?.SidecarPath is not { } || string.IsNullOrWhiteSpace(artifact.PdfPath)) return false;
        try
        {
            var location = RunEvidenceFiles.LocationFor(artifact);
            var sidecarPath = ExpectedSidecarPath(run, artifact);
            var sidecar = ReadEvidence(run, sidecarPath, RunEvidenceLocation.Issued, resolvePath);
            var pdf = ReadEvidence(run, artifact.PdfPath, location, resolvePath);
            if (artifact.RevisionId is null)
            {
                if (!SidecarMatches(run, stamp, artifact.SidecarSha256, sidecar, sidecarPath, requireHash: false)) return false;
                var signed = string.Equals(stamp.Kind, AttestationKind.Signed, StringComparison.OrdinalIgnoreCase);
                if (string.IsNullOrWhiteSpace(stamp.PdfSha256)) return !signed;
                var pdfHash = HashBytes(pdf);
                if (!string.Equals(pdfHash, stamp.PdfSha256, StringComparison.OrdinalIgnoreCase)) return false;
                if (!signed) return true;
                return stamp.EmbeddedInPdf
                    ? EmbeddedSignatureMatches(stamp, pdf, pdfHash, stamp.Thumbprint)
                    : SignatureMatches(stamp, pdfHash, sidecar, allowMockSignature: true);
            }

            if (string.IsNullOrWhiteSpace(artifact.RunSnapshotPath)) return false;
            var snapshot = ReadEvidence(run, artifact.RunSnapshotPath, location, resolvePath);
            return string.Equals(HashBytes(pdf), stamp.PdfSha256, StringComparison.OrdinalIgnoreCase)
                && string.Equals(HashBytes(snapshot), stamp.RunJsonSha256, StringComparison.OrdinalIgnoreCase)
                && SidecarMatches(run, stamp, artifact.SidecarSha256, sidecar, sidecarPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return false;
        }
    }

    private bool HasValidArtifact(TestRunRecord run, RunReportArtifact? artifact)
    {
        if (run.Simulation is not null) return false;
        if (!TryCapturePolicy(out var policy)) return false;
        var attestation = artifact is null ? null : FindForArtifact(run, artifact);
        if (attestation is null)
        {
            return false;
        }

        var pdfPath = artifact?.PdfPath;
        if (string.IsNullOrWhiteSpace(pdfPath))
        {
            return false;
        }
        byte[] pdf;
        byte[] sidecar;
        string expectedSidecar;
        try
        {
            var location = RunEvidenceFiles.LocationFor(artifact!);
            pdf = ReadEvidence(run, pdfPath, location);
            expectedSidecar = ExpectedSidecarPath(run, artifact!);
            sidecar = ReadEvidence(run, expectedSidecar, RunEvidenceLocation.Issued);
            if (artifact!.RevisionId is not null)
            {
                if (string.IsNullOrWhiteSpace(artifact.RunSnapshotPath)) return false;
                var snapshot = ReadEvidence(run, artifact.RunSnapshotPath, location);
                if (!string.Equals(HashBytes(snapshot), attestation.RunJsonSha256, StringComparison.OrdinalIgnoreCase)
                    || !SidecarMatches(run, attestation, artifact.SidecarSha256, sidecar, expectedSidecar))
                {
                    return false;
                }
            }
            else if (!SidecarMatches(run, attestation, artifact.SidecarSha256, sidecar, expectedSidecar,
                         requireHash: false))
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return false;
        }

        var pdfHash = HashBytes(pdf);
        if (!string.Equals(pdfHash, attestation.PdfSha256, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(attestation.Kind, AttestationKind.Signed, StringComparison.OrdinalIgnoreCase)
            && attestation.EmbeddedInPdf)
        {
            return AllowsPhysicalSession(policy, CaptureBroker().Broker)
                && AllowsPhysicalAttestation(policy, attestation)
                && ApprovedEmbeddedSignatureMatches(attestation, pdf, pdfHash);
        }

        if (string.Equals(attestation.Kind, AttestationKind.Signed, StringComparison.OrdinalIgnoreCase))
        {
            return AllowsMockAttestation(policy, CaptureBroker().Broker, attestation)
                && SignatureMatches(attestation, pdfHash, sidecar, allowMockSignature: true);
        }

        // Presence is an auditable unsigned record, never persisted authorization.
        return false;
    }

    public async Task<ReportAttestationResult> AttestAsync(
        TestRunRecord run,
        string reportKind,
        OperatorCredential? credential = null,
        string? pin = null,
        bool skipSigning = false,
        CancellationToken cancellationToken = default)
        => await AttestAndAuthorizeAsync(run, reportKind, null, credential, pin, skipSigning, cancellationToken)
            .ConfigureAwait(false);

    public async Task<ReportAttestationResult> AttestForActionAsync(
        TestRunRecord run,
        string reportKind,
        ReportActionKind action,
        OperatorCredential? credential = null,
        string? pin = null,
        bool skipSigning = false,
        CancellationToken cancellationToken = default)
        => await AttestAndAuthorizeAsync(run, reportKind, action, credential, pin, skipSigning, cancellationToken)
            .ConfigureAwait(false);

    public Task<ReportAttestationResult> AttestReviewedAsync(
        TestRunRecord run, string reportKind, ReviewedWorkingReport review, ReportActionKind? action,
        OperatorCredential? credential, string? pin, bool skipSigning, CancellationToken cancellationToken)
        => AttestAndAuthorizeAsync(run, reportKind, action, credential, pin, skipSigning, cancellationToken,
            review ?? throw new ArgumentNullException(nameof(review)));

    private static ReportAttestationResult ReviewRequired()
        => new() { ReviewRequired = true, Message = "The working report changed. Review it again from page 1." };

    private async Task<ReportAttestationResult> AttestAndAuthorizeAsync(
        TestRunRecord run,
        string reportKind,
        ReportActionKind? action,
        OperatorCredential? credential,
        string? pin,
        bool skipSigning,
        CancellationToken cancellationToken, ReviewedWorkingReport? review = null)
    {
        var request = ReportRevisions.Clone(run);
        if (request.HasWorkerLoss) return Failure(null, "Partial worker diagnostics cannot be certified.");
        var directory = await FileRunStore.PrepareReportDirectoryAsync(_runStore, request, cancellationToken).ConfigureAwait(false);
        ReportEvidenceWriteGuard.RequireReportWritable(request, directory);
        if (request.IsDiagnosticSelection)
            return Failure(null, "Diagnostic selections cannot be signed or attested by badge presence.");
        using var operation = await ReportRevisions.LockAsync(directory, cancellationToken).ConfigureAwait(false);
        TestRunRecord candidate;
        RunEvidenceSnapshot? baseline;
        try
        {
            (candidate, baseline) = await ReportRevisions.CaptureInputsAsync(request, _runStore, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (review is not null && ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // A concurrent save can interrupt the initial read itself. Never carry
            // the pending badge or PIN over to an unverified baseline.
            return ReviewRequired();
        }
        if (review is not null && !review.Matches(baseline, reportKind, cancellationToken))
            return ReviewRequired();
        if (candidate.HasWorkerLoss) return Failure(null, "Partial worker diagnostics cannot be certified.");
        if (candidate.IsDiagnosticSelection)
            return Failure(null, "Diagnostic selections cannot be signed or attested by badge presence.");
        if (candidate.IsInProgress) return Failure(credential, "Wait for the run to finish before certifying a report.");
        var result = await AttestCoreAsync(candidate, reportKind, credential, pin, skipSigning, baseline, review, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            // Do not keep a PIN challenge or retry alive for a superseded revision.
            if (review is not null && !result.ReviewRequired
                && !await review.IsCurrentAsync(_runStore, candidate.RunId, reportKind, cancellationToken).ConfigureAwait(false))
            {
                return ReviewRequired();
            }
            return result;
        }
        if (run.RunId != candidate.RunId || run.IsDiagnosticSelection != candidate.IsDiagnosticSelection)
            return Failure(result.Credential, "The original report was published. Reload the selected run before continuing.");
        ReportRevisions.PublishHistory(run, candidate);
        if (action is null) return result; // Sign-only intentionally grants no downstream action.

        var authorization = CreateAuthorization(
            run,
            reportKind,
            result.Attestation?.RevisionId,
            action.Value,
            allowFreshPresence: true);
        if (authorization is null)
        {
            return new ReportAttestationResult
            {
                Succeeded = false,
                Credential = result.Credential,
                Attestation = result.Attestation,
                Message = "The report evidence was published, but current policy did not authorize the requested action.",
            };
        }

        result = new ReportAttestationResult
        {
            Succeeded = true,
            Credential = result.Credential,
            Attestation = result.Attestation,
            Message = result.Message,
            Authorization = authorization,
        };
        return result;
    }

    private async Task<ReportAttestationResult> AttestCoreAsync(
        TestRunRecord run, string reportKind, OperatorCredential? credential, string? pin,
        bool skipSigning, RunEvidenceSnapshot? baseline, ReviewedWorkingReport? review, CancellationToken cancellationToken)
    {
        ReportEvidenceWriteGuard.RequireReportWritable(run, _runStore.GetRunDirectory(run.RunId));
        if (run.Simulation is not null)
            return Failure(credential, "Simulation provenance is diagnostic-only and cannot issue report authorization.");
        if (!TryCapturePolicy(out var policy, out var policyError))
            return Failure(credential, policyError);
        var brokerSnapshot = CaptureBroker();
        var broker = brokerSnapshot.Broker;
        if (broker.IsMock && !AllowsMockSession(policy, broker))
            return Failure(credential, "Mock attestation requires protected isolated non-production policy with mock credential and VISA modes.");
        if (!broker.IsMock && !AllowsPhysicalSession(policy, broker))
            return Failure(credential, "Physical attestation requires protected physical station policy and physical VISA mode.");
        var allowPresence = broker.IsMock
            ? policy.IsIsolatedNonProduction && policy.AllowPresenceWhenSigningUnavailable
            : policy.AllowPresenceWhenSigningUnavailable;
        var targetKind = string.Equals(reportKind, PackageKind, StringComparison.OrdinalIgnoreCase)
            ? ReportKinds.Certification
            : reportKind;
        var captured = credential;
        // A caller-supplied badge identifies a prompt. Presence-only authority must
        // originate in a fresh observation from this exact broker generation.
        if (captured is null || (!broker.IsMock && !broker.CanSign))
        {
            var capture = await broker.WaitForPresenceAsync(PresenceTimeout, cancellationToken).ConfigureAwait(false);
            if (!capture.Succeeded || capture.Credential is null)
            {
                return Failure(null, capture.Error ?? "Present a badge to certify this report.");
            }
            if (!broker.IsMock && ((captured is not null && !string.Equals(captured.Serial,
                    capture.Credential.Serial, StringComparison.OrdinalIgnoreCase))
                || (!broker.CanSign && !IsFreshPhysicalCapture(capture.Credential))
                || CaptureBroker() != brokerSnapshot))
            {
                return Failure(captured, "The current station broker did not confirm the selected badge.");
            }

            captured = capture.Credential;
        }

        if (skipSigning || !broker.CanSign)
        {
            if (skipSigning && broker.CanSign && !broker.IsMock)
                return Failure(captured, "Presence cannot replace an available physical signing credential.");
            return await AttestPresenceAsync(run, targetKind, captured, broker, policy,
                brokerSnapshot, allowPresence, baseline, review, cancellationToken)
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
            return Failure(captured, failure.Error ?? "Signing preparation failed.");
        }
        if (signer.IsMock != broker.IsMock || !signer.CanSign
            || (!signer.IsMock && (!signer.CanSignPdf || signer is not IEmbeddedPdfSigningBroker)))
        {
            return Failure(captured, "The prepared signer does not support the selected signing contract.");
        }

        var runHash = HashBytes(RunEvidenceFiles.SerializeForPersistence(run, _runStore.GetRunDirectory(run.RunId)));

        var (Pdf, Error) = await CompileCandidateAsync(run, targetKind, captured,
            signer.IsMock ? AttestationSignatureFormat.DetachedSidecar : AttestationSignatureFormat.PadesBasic, signer.IsMock, cancellationToken)
            .ConfigureAwait(false);
        if (Error is not null || Pdf is not { Length: > 0 })
        {
            return Failure(captured, Error ?? "Certification PDF is missing. Generate reports first.");
        }

        // Do not ask the prepared credential to sign if review went stale during
        // badge capture, PIN entry or compilation.
        if (review is not null && !await review.IsCurrentAsync(_runStore, run.RunId, targetKind, cancellationToken).ConfigureAwait(false))
            return ReviewRequired();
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
                return Failure(captured, sign.Error ?? "Signing failed.");
            }
            if (!policy.IsApprovedSigner(sign.Thumbprint))
                return Failure(captured, "The signing certificate is not approved by protected machine policy.");
            if (!PhysicalResultMatches(sign, captured, out var error))
            {
                return Failure(captured, error ?? "Embedded PDF signature did not verify.");
            }
            if (ApprovedSignerThumbprint(sign.Thumbprint) is null)
            {
                return Failure(captured, "The signing badge certificate is not approved by station report signer policy.");
            }
            return await PublishAsync(run, targetKind, sign.Credential!, sign.SignedPdf!, runHash,
                AttestationKind.Signed, sign, embedded: true, policy, broker.IsMock,
                brokerSnapshot, baseline, review, cancellationToken).ConfigureAwait(false);
        }

        var payload = Encoding.UTF8.GetBytes($"{HashBytes(Pdf)}:{runHash}");
        var mockSign = await signer.TrySignPayloadAsync(payload, captured, pin, cancellationToken).ConfigureAwait(false);
        if (mockSign.PinRequired || mockSign.PinRetriesRemaining is not null)
        {
            return Failure(captured, mockSign.Error ?? "Enter badge PIN to sign.", pinRequired: mockSign.PinRetriesRemaining != 0);
        }
        if (!mockSign.Succeeded)
        {
            return Failure(captured, mockSign.Error ?? "Signing failed.");
        }
        if (!string.Equals(mockSign.Algorithm, AttestationAlgorithm.MockHmac, StringComparison.Ordinal)
            || mockSign.Signature is not { Length: > 0 }
            || !MockOperatorCredentialBroker.VerifyMockSignature(payload, mockSign.Signature))
        {
            return Failure(captured, "The mock report signature did not verify.");
        }
        return await PublishAsync(run, targetKind, mockSign.Credential ?? captured, Pdf, runHash,
            AttestationKind.Signed, mockSign, embedded: false, policy, broker.IsMock,
            brokerSnapshot, baseline, review, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ReportAttestationResult> AttestPresenceAsync(
        TestRunRecord run, string kind, OperatorCredential captured, IOperatorCredentialBroker broker,
        ReportPolicySnapshot policy, CredentialBrokerSnapshot brokerSnapshot,
        bool allowPresence, RunEvidenceSnapshot? baseline, ReviewedWorkingReport? review,
        CancellationToken cancellationToken)
    {
        if (!allowPresence)
        {
            return Failure(captured, "This badge cannot sign, and presence-only attestation is disabled.");
        }
        if (!broker.IsMock && !IsFreshPhysicalCapture(captured))
            return Failure(captured, "Physical presence requires a fresh capture from the active non-mock broker.");
        var (Pdf, Error) = await CompileCandidateAsync(run, kind, captured, null, broker.IsMock, cancellationToken)
            .ConfigureAwait(false);
        if (Error is not null || Pdf is not { Length: > 0 })
        {
            return Failure(captured, Error ?? "Certification PDF is missing. Generate reports first.");
        }
        var runHash = HashBytes(RunEvidenceFiles.SerializeForPersistence(run, _runStore.GetRunDirectory(run.RunId)));
        return await PublishAsync(run, kind, captured, Pdf, runHash,
            AttestationKind.Presence, null, embedded: false, policy, broker.IsMock,
            brokerSnapshot, baseline, review, cancellationToken).ConfigureAwait(false);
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
        string attestationKind, CredentialSignResult? sign, bool embedded, ReportPolicySnapshot policy,
        bool mockSource, CredentialBrokerSnapshot brokerSnapshot,
        RunEvidenceSnapshot? baseline, ReviewedWorkingReport? review, CancellationToken cancellationToken)
    {
        var dir = _runStore.GetRunDirectory(run.RunId);
        ReportEvidenceWriteGuard.RequireReportWritable(run, dir);
        cancellationToken.ThrowIfCancellationRequested();
        var sessionStillAllowed = brokerSnapshot.Broker.IsMock
            ? AllowsMockSession(policy, brokerSnapshot.Broker)
            : AllowsPhysicalSession(policy, brokerSnapshot.Broker);
        if (!RuntimeStillMatches(policy, brokerSnapshot) || !sessionStillAllowed)
            return Failure(party, "Protected policy or credential mode changed before report publication.");
        // Credential capture, compilation and the signer may all have awaited user input.
        // Check again before handing off to the store's conditional publication.
        if (review is not null && !await review.IsCurrentAsync(_runStore, run.RunId, kind, cancellationToken).ConfigureAwait(false))
            return ReviewRequired();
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
            Source = mockSource ? AttestationSource.IsolatedMock : AttestationSource.PhysicalCredential,
            NonProduction = mockSource,
            StationId = policy.StationId,
            PolicyVersion = policy.PolicyVersion,
            PolicyDigest = policy.Digest,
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
        var published = run.Attestations.Last(a => string.Equals(a.ReportKind, kind, StringComparison.OrdinalIgnoreCase));
        return new ReportAttestationResult
        {
            Succeeded = true,
            Credential = party,
            Message = $"{(embedded || sign is not null ? "Signed" : "Recorded presence")} for {party.DisplayName} ({party.Transport}).",
            Attestation = published,
        };
    }

    private static ReportAttestationResult Failure(OperatorCredential? credential, string message, bool pinRequired = false)
        => new() { Succeeded = false, Credential = credential, Message = message, PinRequired = pinRequired };

    private async Task<(byte[]? Pdf, string? Error)> CompileCandidateAsync(
        TestRunRecord run,
        string targetKind,
        OperatorCredential captured,
        string? proofFormat,
        bool nonProduction,
        CancellationToken cancellationToken)
    {
        if (_reports is null)
        {
            var path = ResolveWorkingPdfPath(run, targetKind);
            if (string.IsNullOrWhiteSpace(path))
                return (null, "Certification PDF is missing. Generate reports first.");
            try
            {
                if (ReadEvidence(run, path, RunEvidenceLocation.RunRoot).Length == 0)
                    return (null, "Certification PDF is missing. Generate reports first.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return (null, "Certification PDF is missing or is not owned by this run. Generate reports first.");
            }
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
            Source = nonProduction ? AttestationSource.IsolatedMock : AttestationSource.PhysicalCredential,
            NonProduction = nonProduction,
        };

        try
        {
            // Always create proof-specific bytes, even for callers outside the operator composition root.
            using var fallback = _reports is null ? new TypstReportService(_runStore, _settings) : null;
            var bytes = await (_reports?.Value ?? fallback!)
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
        if (string.IsNullOrWhiteSpace(artifact.PdfPath)) return null;
        try
        {
            var hash = HashBytes(ReadEvidence(run, artifact.PdfPath, RunEvidenceFiles.LocationFor(artifact)));
            var stamp = FindRecordedAttestation(run, artifact);
            return string.Equals(stamp?.PdfSha256, hash, StringComparison.OrdinalIgnoreCase) ? stamp : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    public static ReportAttestation? FindRecordedAttestation(TestRunRecord run, RunReportArtifact artifact)
    {
        if (run.IsDiagnosticSelection || string.IsNullOrWhiteSpace(artifact.PdfPath)) return null;
        string sidecarPath;
        try { sidecarPath = ExpectedSidecarPath(run, artifact); }
        catch (InvalidDataException) { return null; }
        var matches = run.Attestations.Where(a => a.RevisionId == artifact.RevisionId
            && string.Equals(a.ReportKind, artifact.Kind, StringComparison.OrdinalIgnoreCase)
            && PathEquals(NormalizeEvidencePath(run, a.SidecarPath), sidecarPath)).ToArray();
        return matches.Length == 1 ? matches[0] : null;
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

    private static byte[] ReadEvidence(TestRunRecord run, string path, RunEvidenceLocation location,
        Func<string, string>? resolvePath = null)
    {
        if (resolvePath is not null) return File.ReadAllBytes(resolvePath(path));
        return string.IsNullOrWhiteSpace(run.EvidenceDirectory)
            ? File.ReadAllBytes(path)
            : RunEvidenceFiles.ReadAllBytes(run, path, location);
    }

    private static string ExpectedSidecarPath(TestRunRecord run, RunReportArtifact artifact)
        => string.IsNullOrWhiteSpace(run.EvidenceDirectory)
            ? Path.ChangeExtension(artifact.PdfPath, ".attestation.json")
            : RunEvidenceFiles.ExpectedSidecarPath(run, artifact);

    private static string? NormalizeEvidencePath(TestRunRecord run, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        if (Path.IsPathFullyQualified(path)) return Path.GetFullPath(path);
        return string.IsNullOrWhiteSpace(run.EvidenceDirectory)
            ? path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)
            : Path.GetFullPath(path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar),
                run.EvidenceDirectory);
    }

    private bool ApprovedEmbeddedSignatureMatches(ReportAttestation attestation, byte[] pdf, string pdfHash)
    {
        var approvedThumbprint = ApprovedSignerThumbprint(attestation.Thumbprint);
        return approvedThumbprint is not null
            && EmbeddedSignatureMatches(attestation, pdf, pdfHash, approvedThumbprint);
    }

    private static bool EmbeddedSignatureMatches(
        ReportAttestation attestation, byte[] pdf, string pdfHash, string? expectedSignerThumbprint)
    {
        if (!string.Equals(pdfHash, attestation.PdfSha256, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.Equals(attestation.SignatureFormat, AttestationSignatureFormat.PadesBasic, StringComparison.Ordinal)
            && PadesSignature.TryVerify(pdf, expectedSignerThumbprint, out _);
    }

    private string? ApprovedSignerThumbprint(string? recordedThumbprint)
    {
        var normalizedRecorded = NormalizeCertificateThumbprint(recordedThumbprint);
        if (normalizedRecorded is null)
        {
            return null;
        }

        IReadOnlyList<string> signers;
        try
        {
            var policy = _settings.ReadSigningPolicy();
            if (policy is null || policy.Mode != "production"
                || policy.SigningBackend == MachinePolicy.MachineSigningBackend.Disabled)
            {
                return null;
            }

            signers = policy.ApprovedSignerThumbprints;
        }
        catch (Exception ex) when (ex is MachinePolicy.MachinePolicyException or IOException or UnauthorizedAccessException
            or InvalidDataException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        foreach (var configured in signers)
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
        => HardwareTest.MachinePolicy.MachinePolicyLoader.NormalizeCertificateThumbprint(value);

    private CredentialBrokerSnapshot CaptureBroker()
        => _broker is SettingsBackedCredentialBroker configured
            ? configured.CaptureSnapshot()
            : new CredentialBrokerSnapshot(_broker, 1);

    private bool TryCapturePolicy(out ReportPolicySnapshot policy)
        => TryCapturePolicy(out policy, out _);

    private bool TryCapturePolicy(out ReportPolicySnapshot policy, out string error)
    {
        try
        {
            policy = _machinePolicy.Capture();
            error = string.Empty;
            return true;
        }
        catch (Exception exception)
        {
            policy = null!;
            error = "Protected machine policy rejected report authorization: " + exception.Message;
            return false;
        }
    }

    private bool AllowsMockSession(ReportPolicySnapshot policy, IOperatorCredentialBroker broker)
        => broker.IsMock && policy.IsIsolatedNonProduction
            && _settings.UseMockOperatorCredential && _settings.UseMockVisa
            && _settings.NativeGpibSimulation is null
            && _settings.NativeGpibEndpoints.Count == 0 && _settings.SerialEndpoints.Count == 0;

    private bool AllowsPhysicalSession(ReportPolicySnapshot policy, IOperatorCredentialBroker broker)
        => !broker.IsMock && policy.IsPhysical && !policy.UseMockCredential
            && !policy.UseMockVisa && !policy.AllowSimulation;

    private bool AllowsMockAttestation(
        ReportPolicySnapshot policy,
        IOperatorCredentialBroker broker,
        ReportAttestation attestation)
    {
        var mockAlgorithm = string.Equals(attestation.Algorithm, AttestationAlgorithm.MockHmac, StringComparison.Ordinal);
        return mockAlgorithm
            && string.Equals(attestation.Source, AttestationSource.IsolatedMock, StringComparison.Ordinal)
            && attestation.NonProduction
            && !attestation.EmbeddedInPdf
            && AllowsMockSession(policy, broker)
            && string.Equals(attestation.StationId, policy.StationId, StringComparison.Ordinal)
            && string.Equals(attestation.PolicyVersion, policy.PolicyVersion, StringComparison.Ordinal)
            && string.Equals(attestation.PolicyDigest, policy.Digest, StringComparison.Ordinal);
    }

    private static bool AllowsPhysicalAttestation(ReportPolicySnapshot policy, ReportAttestation attestation)
    {
        var recordedPhysical = string.Equals(attestation.Source, AttestationSource.PhysicalCredential, StringComparison.Ordinal)
            || (attestation.Source is null
                && !string.Equals(attestation.Algorithm, AttestationAlgorithm.MockHmac, StringComparison.Ordinal));
        return policy.IsPhysical && recordedPhysical && !attestation.NonProduction
            && policy.IsApprovedSigner(attestation.Thumbprint)
            && (string.IsNullOrWhiteSpace(attestation.StationId)
                || string.Equals(attestation.StationId, policy.StationId, StringComparison.Ordinal));
    }

    public ReportActionAuthorization? AuthorizeAction(
        TestRunRecord run,
        string reportKind,
        string? pdfPath,
        ReportActionKind action)
    {
        var kind = string.Equals(reportKind, PackageKind, StringComparison.OrdinalIgnoreCase)
            ? ReportKinds.Certification
            : reportKind;
        var revisionId = pdfPath is null
            ? ReportRevisions.Latest(run, kind)?.RevisionId
            : run.Reports.FirstOrDefault(item => ReportArtifactRoles.IsIssued(item.Role)
                && string.Equals(item.Kind, kind, StringComparison.OrdinalIgnoreCase)
                && PathEquals(item.PdfPath, pdfPath))?.RevisionId;
        return CreateAuthorization(run, reportKind, revisionId, action, allowFreshPresence: false);
    }

    private ReportActionAuthorization? CreateAuthorization(
        TestRunRecord run,
        string reportKind,
        string? revisionId,
        ReportActionKind action,
        bool allowFreshPresence)
    {
        if (run.Simulation is not null || string.IsNullOrWhiteSpace(revisionId)) return null;
        var kind = string.Equals(reportKind, PackageKind, StringComparison.OrdinalIgnoreCase)
            ? ReportKinds.Certification
            : reportKind;
        var artifact = run.Reports.FirstOrDefault(item => ReportArtifactRoles.IsIssued(item.Role)
            && string.Equals(item.Kind, kind, StringComparison.OrdinalIgnoreCase)
            && string.Equals(item.RevisionId, revisionId, StringComparison.Ordinal));
        var attestation = artifact is null ? null : FindForArtifact(run, artifact);
        if (artifact is null || attestation is null || artifact.RevisionId is null
            || string.IsNullOrWhiteSpace(artifact.RunSnapshotPath)
            || string.IsNullOrWhiteSpace(artifact.SidecarSha256)
            || string.IsNullOrWhiteSpace(attestation.SidecarPath))
        {
            return null;
        }

        if (string.Equals(reportKind, PackageKind, StringComparison.OrdinalIgnoreCase)
            && !MatchesCurrentRun(run, artifact))
        {
            return null;
        }

        if (!TryCapturePolicy(out var policy)) return null;
        var broker = CaptureBroker();
        var signed = string.Equals(attestation.Kind, AttestationKind.Signed, StringComparison.OrdinalIgnoreCase);
        if (signed)
        {
            if (!HasValidArtifact(run, artifact)) return null;
        }
        else if (!allowFreshPresence
                 || !string.Equals(attestation.Kind, AttestationKind.Presence, StringComparison.OrdinalIgnoreCase)
                 || !AllowsFreshPresence(policy, broker.Broker, attestation))
        {
            return null; // Persisted presence is never hydrated into authority.
        }

        if (!HasIntactIssuedFiles(run, artifact)) return null;

        var transitionId = Guid.NewGuid();
        var grant = new InMemoryActionGrant(
            transitionId,
            _clock.UtcNow.AddSeconds(60),
            policy.Digest,
            policy.PolicyVersion,
            policy.StationId,
            broker.Broker,
            broker.Generation,
            run.RunId,
            artifact.RevisionId,
            kind,
            action,
            attestation.Kind,
            attestation.Source ?? string.Empty,
            attestation.NonProduction,
            artifact.PdfPath,
            attestation.PdfSha256,
            artifact.RunSnapshotPath,
            attestation.RunJsonSha256,
            attestation.SidecarPath,
            artifact.SidecarSha256);
        if (!_actionGrants.TryAdd(transitionId, grant)) return null;
        return new ReportActionAuthorization(
            transitionId,
            action,
            run.RunId,
            artifact.RevisionId,
            kind,
            artifact.PdfPath,
            submission => ConsumeAuthorization(transitionId, submission),
            RevokeAuthorization);
    }

    private bool AllowsFreshPresence(
        ReportPolicySnapshot policy,
        IOperatorCredentialBroker broker,
        ReportAttestation attestation)
    {
        if (!PresenceIsFresh(attestation.CapturedAt)
            || !string.Equals(attestation.PolicyDigest, policy.Digest, StringComparison.Ordinal)
            || !string.Equals(attestation.PolicyVersion, policy.PolicyVersion, StringComparison.Ordinal)
            || !string.Equals(attestation.StationId, policy.StationId, StringComparison.Ordinal))
        {
            return false;
        }

        if (string.Equals(attestation.Source, AttestationSource.IsolatedMock, StringComparison.Ordinal))
        {
            return attestation.NonProduction && AllowsMockSession(policy, broker);
        }

        return string.Equals(attestation.Source, AttestationSource.PhysicalCredential, StringComparison.Ordinal)
            && !attestation.NonProduction && policy.IsPhysical && policy.AllowPresenceWhenSigningUnavailable
            && !broker.IsMock && !broker.CanSign;
    }

    private void ConsumeAuthorization(Guid transitionId, ReportActionSubmission submission)
    {
        if (!_actionGrants.TryRemove(transitionId, out var grant))
            throw new InvalidOperationException("Report action authorization is missing or was already consumed.");
        if (grant.ExpiresAt <= _clock.UtcNow)
            throw new InvalidOperationException("Report action authorization expired.");
        if (submission.IsPackage != (grant.Action == ReportActionKind.ExportPackage))
            throw new InvalidOperationException("Report action authorization does not match this submission boundary.");
        if (!RuntimeStillMatches(grant))
            throw new InvalidOperationException("Protected policy or credential mode changed before report submission.");
        ValidateGrantEvidence(grant);
        ValidateSubmission(grant, submission);
    }

    private void RevokeAuthorization(Guid transitionId)
        => _actionGrants.TryRemove(transitionId, out _);

    private bool RuntimeStillMatches(ReportPolicySnapshot expectedPolicy, CredentialBrokerSnapshot expectedBroker)
    {
        if (!TryCapturePolicy(out var currentPolicy)) return false;
        var currentBroker = CaptureBroker();
        return string.Equals(currentPolicy.Digest, expectedPolicy.Digest, StringComparison.Ordinal)
            && string.Equals(currentPolicy.PolicyVersion, expectedPolicy.PolicyVersion, StringComparison.Ordinal)
            && string.Equals(currentPolicy.StationId, expectedPolicy.StationId, StringComparison.Ordinal)
            && ReferenceEquals(currentBroker.Broker, expectedBroker.Broker)
            && currentBroker.Generation == expectedBroker.Generation;
    }

    private bool RuntimeStillMatches(InMemoryActionGrant grant)
    {
        if (!TryCapturePolicy(out var policy)) return false;
        var broker = CaptureBroker();
        return string.Equals(policy.Digest, grant.PolicyDigest, StringComparison.Ordinal)
            && string.Equals(policy.PolicyVersion, grant.PolicyVersion, StringComparison.Ordinal)
            && string.Equals(policy.StationId, grant.StationId, StringComparison.Ordinal)
            && ReferenceEquals(broker.Broker, grant.Broker)
            && broker.Generation == grant.BrokerGeneration;
    }

    private void ValidateGrantEvidence(InMemoryActionGrant grant)
    {
        var owner = _runStore.GetRunDirectory(grant.RunId);
        var pdf = RunEvidenceFiles.ReadAllBytes(owner, grant.PdfPath, RunEvidenceLocation.Issued);
        var snapshot = RunEvidenceFiles.ReadAllBytes(owner, grant.RunSnapshotPath, RunEvidenceLocation.Issued);
        var bytes = RunEvidenceFiles.ReadAllBytes(owner, grant.SidecarPath, RunEvidenceLocation.Issued);
        if (!string.Equals(HashBytes(pdf), grant.PdfSha256, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(HashBytes(snapshot), grant.RunJsonSha256, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(HashBytes(bytes), grant.SidecarSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Issued report evidence changed before submission.");
        }

        ReportAttestationSidecar sidecar;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            sidecar = JsonSerializer.Deserialize(stream, AppJsonContext.Default.ReportAttestationSidecar)
                ?? throw new InvalidDataException("Attestation sidecar is empty.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidOperationException("Issued report sidecar could not be verified.", error);
        }

        var attestation = sidecar.Attestation;
        if (!string.Equals(attestation.RevisionId, grant.RevisionId, StringComparison.Ordinal)
            || !string.Equals(attestation.ReportKind, grant.ReportKind, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(attestation.Kind, grant.AttestationKind, StringComparison.Ordinal)
            || !string.Equals(attestation.Source ?? string.Empty, grant.Source, StringComparison.Ordinal)
            || attestation.NonProduction != grant.NonProduction
            || !string.Equals(attestation.PdfSha256, grant.PdfSha256, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(attestation.RunJsonSha256, grant.RunJsonSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Issued report classification or hashes changed before submission.");
        }

        if (!TryCapturePolicy(out var policy))
            throw new InvalidOperationException("Protected machine policy is unavailable at report submission.");
        var broker = CaptureBroker().Broker;
        if (string.Equals(grant.AttestationKind, AttestationKind.Signed, StringComparison.Ordinal))
        {
            var valid = attestation.EmbeddedInPdf
                ? AllowsPhysicalSession(policy, broker) && AllowsPhysicalAttestation(policy, attestation)
                    && ApprovedEmbeddedSignatureMatches(attestation, pdf, grant.PdfSha256)
                : AllowsMockAttestation(policy, broker, attestation)
                    && SignatureMatches(attestation, grant.PdfSha256, bytes, allowMockSignature: true);
            if (!valid) throw new InvalidOperationException("Issued report signature is no longer authorized.");
        }
        else if (!AllowsFreshPresence(policy, broker, attestation))
        {
            throw new InvalidOperationException("Fresh presence authorization is no longer valid.");
        }
    }

    private static string HashFile(string path) => HashBytes(File.ReadAllBytes(path));

    private static void ValidateSubmission(InMemoryActionGrant grant, ReportActionSubmission submission)
    {
        if (!submission.IsPackage)
        {
            if (!File.Exists(submission.Path)
                || !string.Equals(HashFile(submission.Path), grant.PdfSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Submitted PDF bytes do not match the authorized revision.");
            }

            return;
        }

        var kind = Uri.EscapeDataString(grant.ReportKind);
        var revision = Uri.EscapeDataString(grant.RevisionId);
        var history = Path.Combine(submission.Path, "history", kind, revision);
        RequireHash(Path.Combine(submission.Path, kind + ".pdf"), grant.PdfSha256, "package report");
        RequireHash(Path.Combine(history, kind + ".pdf"), grant.PdfSha256, "package history report");
        RequireHash(Path.Combine(history, "run.snapshot.json"), grant.RunJsonSha256, "package run snapshot");
        RequireHash(Path.Combine(history, kind + ".attestation.json"), grant.SidecarSha256, "package sidecar");

        static void RequireHash(string path, string expected, string label)
        {
            if (!File.Exists(path) || !string.Equals(HashFile(path), expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"The staged {label} does not match the authorized revision.");
        }
    }

    private bool IsFreshPhysicalCapture(OperatorCredential credential)
        => credential.CapturedAt != default && PresenceIsFresh(credential.CapturedAt)
            && !string.Equals(credential.Serial, MockOperatorCredentialBroker.MockSerial, StringComparison.OrdinalIgnoreCase);

    private bool PresenceIsFresh(DateTimeOffset capturedAt)
    {
        var now = _clock.UtcNow;
        return capturedAt != default && capturedAt <= now && now - capturedAt <= TimeSpan.FromSeconds(60);
    }

    private static bool SignatureMatches(
        ReportAttestation attestation,
        string pdfHash,
        byte[] sidecarBytes,
        bool allowMockSignature)
    {
        var sidecar = JsonSerializer.Deserialize(sidecarBytes, AppJsonContext.Default.ReportAttestationSidecar);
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

    private static bool SidecarMatches(TestRunRecord run, ReportAttestation attestation, string? expectedHash,
        byte[] sidecarBytes, string expectedSidecarPath, bool requireHash = true)
    {
        if (requireHash && string.IsNullOrWhiteSpace(expectedHash))
            return false;
        try
        {
            if (!string.IsNullOrWhiteSpace(expectedHash)
                && !string.Equals(HashBytes(sidecarBytes), expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Hash the exact stored bytes before interpreting them. The sidecar's own path is never opened.
            var sidecar = JsonSerializer.Deserialize(sidecarBytes, AppJsonContext.Default.ReportAttestationSidecar);
            if (sidecar is null) return false;
            var expected = NormalizeEvidencePath(run, expectedSidecarPath);
            if (!PathEquals(NormalizeEvidencePath(run, attestation.SidecarPath), expected)
                || !PathEquals(NormalizeEvidencePath(run, sidecar.Attestation.SidecarPath), expected))
            {
                return false;
            }

            var recorded = JsonSerializer.Deserialize(
                JsonSerializer.Serialize(attestation, AppJsonContext.Default.ReportAttestation),
                AppJsonContext.Default.ReportAttestation)!;
            var stored = JsonSerializer.Deserialize(
                JsonSerializer.Serialize(sidecar.Attestation, AppJsonContext.Default.ReportAttestation),
                AppJsonContext.Default.ReportAttestation)!;
            recorded.SidecarPath = stored.SidecarPath = "<owned-sidecar>";
            return JsonSerializer.Serialize(stored, AppJsonContext.Default.ReportAttestation)
                == JsonSerializer.Serialize(recorded, AppJsonContext.Default.ReportAttestation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return false;
        }
    }

}
