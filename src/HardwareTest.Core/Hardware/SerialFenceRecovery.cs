using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Time;

namespace HardwareTest.Core.Hardware;

/// Authorizes and records an exact supervisor assertion before clearing released station ownership.
public sealed class SerialFenceRecovery(IOperatorCredentialBroker credentials, IEnumerable<string> approvedCertificates,
    IBenchOperationCoordinator bench, IClock clock)
{
    private readonly HashSet<string> _approved = new(approvedCertificates.Select(value => value.Trim()), StringComparer.OrdinalIgnoreCase);

    public bool IsAuthorizedSetup => !credentials.IsMock && credentials.CanSign && _approved.Count > 0
        && _approved.All(value => value.Length == 64 && value.All(char.IsAsciiHexDigit));

    public async Task ClearAsync(string directory, StationSerialFence fence, string reason, string? pin,
        CancellationToken cancellationToken = default)
    {
        var signer = credentials is SettingsBackedCredentialBroker configured ? configured.Snapshot() : credentials;
        if (!IsAuthorizedSetup || signer.IsMock || !signer.CanSign)
            throw new InvalidOperationException("Configure approved physical supervisor certificates before clearing a serial fence.");
        if (fence.State != StationSerialFenceState.Released || fence.Generation is not { } generation || fence.Address is not { } address)
            throw new InvalidOperationException("Refresh the serial fences and select a released generation.");
        var explanation = reason.Trim();
        if (explanation.Length is < 1 or > 500 || explanation.Any(char.IsControl))
            throw new InvalidOperationException("Enter a single-line recovery reason of 1–500 characters.");
        if (!bench.TryEnter(BenchOperation.SerialRecovery, out var lease, out var busy))
            throw new InvalidOperationException(busy);

        using (lease)
        {
            var captured = await signer.WaitForPresenceAsync(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
            if (!captured.Succeeded || captured.Credential is not { } credential)
                throw new InvalidOperationException(captured.Error ?? "An approved supervisor badge is required.");
            var id = Guid.NewGuid();
            var payload = FormattableString.Invariant($"HardwareTest serial peer boundary recovery v1\n{id:D}\n{address}\n{generation:D}\n{fence.StartedAt:O}\n{clock.UtcNow:O}\n{explanation}\n");
            var message = Encoding.UTF8.GetBytes(payload);
            var signed = await signer.TrySignPayloadAsync(message, credential, pin, cancellationToken).ConfigureAwait(false);
            if (signed.Signature is not { Length: > 0 } signature || signed.CertificateDer is not { Length: > 0 } der)
                throw new InvalidOperationException(signed.Error ?? "Supervisor authentication failed.");

            var sha = Convert.ToHexStringLower(SHA256.HashData(der));
            using var certificate = X509CertificateLoader.LoadCertificate(der);
            if (!IsAuthorizedSetup || !_approved.Contains(sha) || !string.Equals(certificate.Thumbprint, credential.Thumbprint, StringComparison.OrdinalIgnoreCase)
                || certificate.NotBefore.ToUniversalTime() > clock.UtcNow || certificate.NotAfter.ToUniversalTime() < clock.UtcNow
                || !Verify(certificate, signed.Algorithm, message, signature))
            {
                throw new InvalidOperationException("The badge signature is invalid or its certificate is not approved for serial recovery.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            StationSerialClaim.ClearReleased(directory, fence, () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var audit = Directory.CreateDirectory(Path.Combine(directory, "serial-recovery-audit")).FullName;
                if ((File.GetAttributes(audit) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("The serial recovery audit requires an ordinary directory.");
                var receipt = payload + $"certificate-sha256={sha}\nalgorithm={signed.Algorithm}\ncertificate={Convert.ToBase64String(der)}\nsignature={Convert.ToBase64String(signature)}\n";
                using var stream = new FileStream(Path.Combine(audit, id.ToString("N") + ".receipt"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                stream.Write(Encoding.UTF8.GetBytes(receipt));
                stream.Flush(flushToDisk: true);
            });
        }
    }

    private static bool Verify(X509Certificate2 certificate, string? algorithm, byte[] message, byte[] signature)
    {
        if (algorithm == AttestationAlgorithm.PivRsaPkcs1Sha256)
        {
            using var key = certificate.GetRSAPublicKey();
            return key?.VerifyData(message, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1) == true;
        }
        if (algorithm is not (AttestationAlgorithm.PivEcdsaSha256 or AttestationAlgorithm.PivEcdsaSha384)) return false;

        using var ec = certificate.GetECDsaPublicKey();
        var hash = algorithm == AttestationAlgorithm.PivEcdsaSha256 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA384;
        return ec?.VerifyData(message, signature, hash, DSASignatureFormat.Rfc3279DerSequence) == true;
    }
}
