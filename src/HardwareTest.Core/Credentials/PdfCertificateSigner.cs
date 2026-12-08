using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace HardwareTest.Core.Credentials;

/// Connects an embedded PDF certification implementation to a provider's retained digest signer.
public delegate bool PdfCertificateSigner(
    byte[] pdf,
    X509Certificate2 certificate,
    HashAlgorithmName digestAlgorithm,
    Func<byte[], byte[]> signHash,
    string displayName,
    DateTimeOffset signingTime,
    out byte[] signedPdf,
    out byte[] cms,
    out string? error);
