using System.Globalization;

namespace HardwareTest.Core.Credentials;

/// Formats badge identity for Typst inputs and Results chrome without embedding signature bytes.
public static class ReportAttestationStamp
{
    /// Maps an attestation (or a pre-sign overlay) to Typst `attestationKind` / `attestationDetail` / `attestationAt`.
    public static void FormatInputs(
        ReportAttestation? attestation,
        out string kind,
        out string detail,
        out string capturedAt)
    {
        if (attestation is null || string.IsNullOrWhiteSpace(attestation.DisplayName))
        {
            kind = string.Empty;
            detail = string.Empty;
            capturedAt = string.Empty;
            return;
        }

        kind = string.IsNullOrWhiteSpace(attestation.Kind) ? attestation.Transport : attestation.Kind;
        detail = $"{attestation.DisplayName} ({attestation.Transport}, {attestation.Serial})";
        if (attestation.NonProduction
            || string.Equals(attestation.Source, AttestationSource.IsolatedMock, StringComparison.Ordinal)
            || string.Equals(attestation.Algorithm, AttestationAlgorithm.MockHmac, StringComparison.Ordinal))
        {
            kind += " [NON-PRODUCTION]";
            detail = "NON-PRODUCTION · " + detail;
        }
        capturedAt = attestation.CapturedAt == default
            ? string.Empty
            : attestation.CapturedAt.ToString("u", CultureInfo.InvariantCulture);
    }

    /// The overlay describes the proof selected before signing, independently of badge transport.
    public static string ProofInstructions(ReportAttestation? stamp) => stamp switch
    {
        null => "Unsigned working report. No signature or badge attestation has been applied.",
        { Kind: AttestationKind.Presence } => "Badge presence only. No digital signature. Check the identity and PDF hash in the attestation sidecar.",
        { Kind: AttestationKind.Signed, SignatureFormat: AttestationSignatureFormat.PadesBasic, EmbeddedInPdf: true } =>
            "Embedded PAdES signature. Verify the original PDF in a signature-aware reader and check certificate trust under site policy.",
        {
            Kind: AttestationKind.Signed, SignatureFormat: AttestationSignatureFormat.DetachedSidecar,
            Algorithm: AttestationAlgorithm.MockHmac, EmbeddedInPdf: false
        } =>
            "Mock detached HMAC for training only. Verify the PDF and attestation sidecar together in HardwareTest. No physical signature.",
        _ => "Proof format unavailable. Review the original evidence before accepting this report.",
    };

    /// One-line Results summary of who certified a report.
    public static string FormatSummary(ReportAttestation attestation)
    {
        ArgumentNullException.ThrowIfNull(attestation);
        var at = attestation.CapturedAt == default
            ? string.Empty
            : $" at {attestation.CapturedAt.ToString("u", CultureInfo.InvariantCulture)}";
        var kind = string.IsNullOrWhiteSpace(attestation.Kind) ? attestation.Transport : attestation.Kind;
        var classification = attestation.NonProduction
            || string.Equals(attestation.Algorithm, AttestationAlgorithm.MockHmac, StringComparison.Ordinal)
            ? " [NON-PRODUCTION]" : string.Empty;
        return $"{kind}{classification}: {attestation.DisplayName} ({attestation.Transport}, {attestation.Serial}){at}";
    }
}
