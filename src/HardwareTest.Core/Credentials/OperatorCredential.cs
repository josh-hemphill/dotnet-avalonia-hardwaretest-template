namespace HardwareTest.Core.Credentials;

/// Transport used to present a credential (chip vs tap).
public static class CredentialTransport
{
    public const string Contact = "contact";
    public const string Contactless = "contactless";
}

/// How the responsible party was bound to a report.
public static class AttestationKind
{
    public const string Signed = "signed";
    public const string Presence = "presence";
}

/// Sidecar algorithm ids (presence is not a cryptographic signature).
public static class AttestationAlgorithm
{
    public const string Presence = "presence";
    public const string MockHmac = "HMAC-SHA256-mock";
    public const string PivRsaPkcs1Sha256 = "RSA-PKCS1-SHA256";
    public const string PivEcdsaSha256 = "ECDSA-SHA256";
    public const string PivEcdsaSha384 = "ECDSA-SHA384";
}

/// How the signature is bound to the report PDF.
public static class AttestationSignatureFormat
{
    /// ISO 32000 incremental PAdES-B-B (`ETSI.CAdES.detached` CMS in the PDF).
    public const string PadesBasic = "PAdES-B-B";

    /// Detached sidecar over SHA-256(PDF) (current mock HMAC).
    public const string DetachedSidecar = "detached-sidecar";
}

/// <summary>Protected runtime source used to issue an attestation.</summary>
public static class AttestationSource
{
    public const string PhysicalCredential = "physical-credential";
    public const string IsolatedMock = "isolated-nonproduction-mock";
}

/// <summary>The irreversible operation authorized by one report evidence decision.</summary>
public enum ReportActionKind
{
    Print,
    SaveCopy,
    ExportPackage,
}

/// <summary>The bytes or staged package presented at the final submission boundary.</summary>
public sealed record ReportActionSubmission(string Path, bool IsPackage = false);

/// <summary>
/// One-shot, in-memory authority for an exact report action. Construction is restricted to the
/// reporting verifier; callers must adopt the expected transition before a backend can consume it.
/// </summary>
public sealed class ReportActionAuthorization : IDisposable
{
    private readonly Action<ReportActionSubmission> _consume;
    private readonly Action<Guid> _revoke;
    private int _state;
    private readonly object _transitionLock = new();
    private Guid? _directedTransition;

    /// Reserve a newly minted grant for exactly one caller-owned navigation or selection change.
    public bool TryBindTransition(Guid id)
    {
        lock (_transitionLock)
        {
            if (id == Guid.Empty || id == TransitionId || _directedTransition.HasValue || Volatile.Read(ref _state) != 0)
                return false;
            _directedTransition = id;
            return true;
        }
    }

    internal ReportActionAuthorization(
        Guid transitionId,
        ReportActionKind action,
        string runId,
        string revisionId,
        string reportKind,
        string pdfPath,
        Action<ReportActionSubmission> consume,
        Action<Guid> revoke)
    {
        TransitionId = transitionId;
        Action = action;
        RunId = runId;
        RevisionId = revisionId;
        ReportKind = reportKind;
        PdfPath = pdfPath;
        _consume = consume;
        _revoke = revoke;
    }

    public Guid TransitionId { get; }
    public ReportActionKind Action { get; }
    public string RunId { get; }
    public string RevisionId { get; }
    public string ReportKind { get; }
    public string PdfPath { get; }
    public bool IsActive => Volatile.Read(ref _state) is 0 or 1;
    public bool IsAdopted => Volatile.Read(ref _state) == 1;

    /// <summary>Transfers an exact, verified loaded revision from navigation into its action backend.</summary>
    public bool TryAdopt(
        Guid expectedTransitionId,
        string runId,
        string revisionId,
        string reportKind,
        string pdfPath)
    {
        lock (_transitionLock)
        {
            if (expectedTransitionId != (_directedTransition ?? TransitionId)
                || !string.Equals(runId, RunId, StringComparison.Ordinal)
                || !string.Equals(revisionId, RevisionId, StringComparison.Ordinal)
                || !string.Equals(reportKind, ReportKind, StringComparison.OrdinalIgnoreCase)
                || !ReportActionPath.Equals(pdfPath, PdfPath))
            {
                Dispose();
                return false;
            }

            return Interlocked.CompareExchange(ref _state, 1, 0) == 0;
        }
    }

    /// <summary>Consumes the authority exactly once at the irreversible backend boundary.</summary>
    public void Consume(ReportActionSubmission submission)
    {
        ArgumentNullException.ThrowIfNull(submission);
        if (Interlocked.CompareExchange(ref _state, 2, 1) != 1)
        {
            throw new InvalidOperationException("Report action authorization was not adopted or was already consumed.");
        }

        try
        {
            _consume(submission);
        }
        catch
        {
            _revoke(TransitionId);
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _state, 2) != 2)
        {
            _revoke(TransitionId);
        }
    }
}

internal static class ReportActionPath
{
    public static bool Equals(string? left, string? right)
        => string.Equals(left, right,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

/// Identity read from a smart card chip or contactless tap.
public sealed class OperatorCredential
{
    public string DisplayName { get; init; } = string.Empty;
    public string Serial { get; init; } = string.Empty;
    public string Transport { get; init; } = CredentialTransport.Contactless;
    public string? ReaderName { get; init; }
    public string? Thumbprint { get; init; }
    public DateTimeOffset CapturedAt { get; init; }
}

/// Persisted attestation for one report kind on a run.
public sealed class ReportAttestation
{
    public string Kind { get; set; } = AttestationKind.Presence;
    public string ReportKind { get; set; } = string.Empty;
    public string? RevisionId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string Serial { get; set; } = string.Empty;
    public string Transport { get; set; } = CredentialTransport.Contactless;
    public string? Thumbprint { get; set; }
    public string PdfSha256 { get; set; } = string.Empty;
    public string RunJsonSha256 { get; set; } = string.Empty;
    public string? SidecarPath { get; set; }
    public string? Algorithm { get; set; }
    public string? SignatureFormat { get; set; }
    public bool EmbeddedInPdf { get; set; }
    public DateTimeOffset CapturedAt { get; set; }
    /// <summary>Actual snapped broker source, never a label supplied by persisted evidence.</summary>
    public string? Source { get; set; }
    public bool NonProduction { get; set; }
    public string? StationId { get; set; }
    public string? PolicyVersion { get; set; }
    public string? PolicyDigest { get; set; }
}

/// Outcome of WaitForPresence / TrySign.
public sealed class CredentialCaptureResult
{
    public OperatorCredential? Credential { get; init; }
    public string? Error { get; init; }
    public bool Succeeded => Credential is not null && string.IsNullOrWhiteSpace(Error);
}

/// Outcome of on-card or mock signing. PIN is never included.
public sealed class CredentialSignResult
{
    public byte[]? Signature { get; init; }
    /// Complete PDF with the embedded PAdES signature.
    public byte[]? SignedPdf { get; init; }
    public string? Algorithm { get; init; }
    public byte[]? CertificateDer { get; init; }
    public string? Thumbprint { get; init; }
    public bool PinRequired { get; init; }
    public int? PinRetriesRemaining { get; init; }
    public CredentialFailureKind? FailureKind { get; init; }
    public ulong? NativeCode { get; init; }
    public string? Stage { get; init; }
    /// True only for capability failures that site policy may downgrade to presence attestation.
    public bool PresenceFallbackAllowed { get; init; }
    public string? Error { get; init; }
    public OperatorCredential? Credential { get; init; }
    public bool Succeeded => Signature is { Length: > 0 } || SignedPdf is { Length: > 0 };

    public static CredentialSignResult Signed(
        byte[] signature,
        string algorithm,
        byte[]? certificateDer = null,
        string? thumbprint = null,
        OperatorCredential? credential = null)
        => new()
        {
            Signature = signature,
            Algorithm = algorithm,
            CertificateDer = certificateDer,
            Thumbprint = thumbprint,
            Credential = credential,
        };

    public static CredentialSignResult NeedPin(string message)
        => Failure(CredentialFailureKind.PinRequired, message);

    public static CredentialSignResult Unavailable(string error)
        => Failure(CredentialFailureKind.Unavailable, error);

    public static CredentialSignResult Failure(CredentialFailureKind kind, string error, string? stage = null, ulong? nativeCode = null)
        => new()
        {
            FailureKind = kind,
            Error = error,
            Stage = stage,
            NativeCode = nativeCode,
            PinRequired = kind == CredentialFailureKind.PinRequired,
            PresenceFallbackAllowed = kind == CredentialFailureKind.Unavailable
        };

    public static CredentialSignResult SignedPdfDocument(
        byte[] signedPdf,
        byte[] cms,
        string algorithm,
        byte[] certificateDer,
        string thumbprint,
        OperatorCredential credential)
        => new()
        {
            SignedPdf = signedPdf,
            Signature = cms,
            Algorithm = algorithm,
            CertificateDer = certificateDer,
            Thumbprint = thumbprint,
            Credential = credential,
        };

    public static CredentialSignResult Failed(string error, int? pinRetriesRemaining = null)
        => new()
        {
            Error = error,
            PinRetriesRemaining = pinRetriesRemaining,
            FailureKind = pinRetriesRemaining is null ? CredentialFailureKind.SigningFailed : CredentialFailureKind.WrongPin
        };
}

/// Outcome of attesting a report before export or print.
public sealed class ReportAttestationResult
{
    public bool ReviewRequired { get; init; }
    public bool Succeeded { get; init; }
    public bool PinRequired { get; init; }
    public OperatorCredential? Credential { get; init; }
    public string Message { get; init; } = string.Empty;
    public ReportAttestation? Attestation { get; init; }
    /// <summary>Unpersisted one-shot authority; sign-only operations intentionally leave this null.</summary>
    public ReportActionAuthorization? Authorization { get; init; }
}
