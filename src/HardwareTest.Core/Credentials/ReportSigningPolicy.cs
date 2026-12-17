using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HardwareTest.Core.Time;

namespace HardwareTest.Core.Credentials;

/// Local leaf policy for a new signature. This does not establish chain trust or revocation status.
internal static class ReportSigningPolicy
{
    public static void Require(X509Certificate2 certificate, string? capturedThumbprint, IClock clock)
    {
        if (string.IsNullOrWhiteSpace(capturedThumbprint) ||
            !string.Equals(certificate.Thumbprint, capturedThumbprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new SigningPolicyException("The signing certificate does not match the captured badge.");
        }

        var now = clock.UtcNow;
        if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
            throw new SigningPolicyException("The signing certificate is outside its validity period. Check the station clock and badge.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var extension in certificate.Extensions)
            {
                if (extension.Oid?.Value is not { } oid || !seen.Add(oid))
                    throw new SigningPolicyException("The signing certificate contains an invalid or duplicate extension.");
                switch (oid)
                {
                    case "2.5.29.15":
                        RequireSigningBits(extension.RawData);
                        break;
                    case "2.5.29.37":
                        RequireDocumentUsage(extension.RawData);
                        break;
                    case "2.5.29.19":
                        if (new X509BasicConstraintsExtension(extension, extension.Critical).CertificateAuthority)
                            throw new SigningPolicyException("A CA certificate cannot be used as a badge signing certificate.");
                        break;
                }
            }
            if (!seen.Contains("2.5.29.15"))
                throw new SigningPolicyException("The signing certificate must explicitly allow Digital Signature or Content Commitment in Key Usage.");
        }
        catch (Exception error) when (error is AsnContentException or CryptographicException or ArgumentException)
        {
            throw new SigningPolicyException("The signing certificate has a malformed usage extension.");
        }
    }

    private static void RequireSigningBits(byte[] encoded)
    {
        var reader = new AsnReader(encoded, AsnEncodingRules.DER);
        var bits = reader.ReadBitString(out var unused);
        reader.ThrowIfNotEmpty();
        // RFC 5280 defines nine bits. DER named bit lists omit all trailing zeros.
        if (bits.Length == 0 || (bits.Length * 8) - unused > 9 || (bits[^1] & (1 << unused)) == 0
            || (bits[0] & 0xc0) == 0)
        {
            throw new SigningPolicyException("The signing certificate must permit Digital Signature or Content Commitment.");
        }
    }

    private static void RequireDocumentUsage(byte[] encoded)
    {
        var reader = new AsnReader(encoded, AsnEncodingRules.DER);
        var usages = reader.ReadSequence();
        reader.ThrowIfNotEmpty();
        var allowed = false;
        while (usages.HasData)
        {
            var oid = usages.ReadObjectIdentifier();
            allowed |= oid is "1.3.6.1.5.5.7.3.36" or "1.3.6.1.4.1.311.10.3.12" or "2.5.29.37.0";
        }
        if (!allowed)
            throw new SigningPolicyException("The signing certificate's extended key usage does not permit document signing.");
    }
}

internal sealed class SigningPolicyException(string message) : Exception(message)
{
    public CredentialSignResult Failure => CredentialSignResult.Failure(CredentialFailureKind.CertificatePolicy, Message, "certificate-policy");
}
