using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Time;

namespace HardwareTest.Core.Hardware;

/// A supervisor attests to a fresh, independent inspection. Routine physical
/// intervention and serial-fence grants do not participate in this policy.
public sealed class ElectricalRecovery(IOperatorCredentialBroker credentials, IBenchOperationCoordinator bench,
    IClock clock, IEnumerable<string> supervisorPins)
{
    private readonly HashSet<string> _pins = new(supervisorPins, StringComparer.OrdinalIgnoreCase);

    public bool CanSign => !credentials.IsMock && credentials.CanSign && _pins.Count is > 0 and <= 64
        && _pins.All(pin => pin is { Length: 64 } && pin.All(char.IsAsciiHexDigit));

    public static bool IsPending(string directory) => RestorationAttempt.InspectElectrical(directory) is not null;

    public static ElectricalInspection? ReadyForClearance(string directory)
    {
        if (RestorationAttempt.InspectElectrical(directory) is null) return null;
        using var exclusive = new RestorationAttempt.RecoveryLease(directory);
        return RestorationAttempt.Inspection(directory);
    }

    public async Task ClearAsync(string directory, ElectricalInspection expected, bool inspected,
        string reason, string? pin, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var signer = credentials is SettingsBackedCredentialBroker configured ? configured.Snapshot() : credentials;
        if (!CanSign || signer.IsMock || !signer.CanSign)
            throw new InvalidOperationException("Configure an approved electrical shutdown supervisor badge.");
        if (!inspected) throw new InvalidOperationException("Independently verify every listed output before confirming.");
        var explanation = reason?.Trim();
        if (string.IsNullOrEmpty(explanation) || explanation.Length > 500 || explanation.Any(char.IsControl))
            throw new InvalidOperationException("Enter the inspection result and reason in 1–500 characters on one line.");
        token.ThrowIfCancellationRequested();
        if (!bench.TryEnter(BenchOperation.Restoration, out var lease, out var busy))
            throw new InvalidOperationException(busy);
        using (lease)
        using (var exclusive = new RestorationAttempt.RecoveryLease(directory))
        {
            var evidence = JsonSerializer.Serialize(expected, AppJsonContext.Default.ElectricalInspection);
            _ = exclusive.ConfirmElectrical(evidence);
            var captured = await signer.WaitForPresenceAsync(TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
            if (!captured.Succeeded || captured.Credential is not { } identity)
                throw new InvalidOperationException(captured.Error ?? "An electrical supervisor badge is required.");
            var id = Guid.NewGuid();
            var payload = $"HardwareTest independent electrical inspection v1\n{id:D}\n{clock.UtcNow:O}\n{evidence}\n"
                + $"inspected=true\nreason={explanation}\n";
            var bytes = Encoding.UTF8.GetBytes(payload);
            // The broker owns its buffers. Verify a snapshot of the response
            // against the challenge we will actually store in the receipt.
            var signed = await signer.TrySignPayloadAsync([.. bytes], identity, pin, token).ConfigureAwait(false);
            if (!signed.Succeeded || signed.Signature is not { Length: > 0 } || signed.CertificateDer is not { Length: > 0 })
                throw new InvalidOperationException(signed.Error ?? "Electrical inspection signature failed.");
            var signature = signed.Signature.ToArray();
            var der = signed.CertificateDer.ToArray();
            var fingerprint = Convert.ToHexStringLower(SHA256.HashData(der));
            using var certificate = X509CertificateLoader.LoadCertificate(der);
            try { ReportSigningPolicy.Require(certificate, identity.Thumbprint, clock); }
            catch (SigningPolicyException error) { throw new InvalidOperationException(error.Message, error); }
            if (!CanSign || !_pins.Contains(fingerprint) || !SerialFenceRecovery.Verify(certificate, signed.Algorithm, bytes, signature))
                throw new InvalidOperationException("Invalid signature or unauthorized electrical supervisor.");
            var receipt = payload + $"certificate-sha256={fingerprint}\nalgorithm={signed.Algorithm}\n"
                + $"certificate={Convert.ToBase64String(der)}\nsignature={Convert.ToBase64String(signature)}\n";
            token.ThrowIfCancellationRequested();
            exclusive.ClearElectrical(evidence, Encoding.UTF8.GetBytes(receipt), id);
        }
    }
}

internal sealed partial class RestorationAttempt
{
    internal sealed partial class RecoveryLease
    {
        internal ElectricalInspection ConfirmElectrical(string evidence)
        {
            ObjectDisposedException.ThrowIf(_exclusive._disposed, this);
            var current = Inspection(_exclusive._directory);
            if (current is null || JsonSerializer.Serialize(current, AppJsonContext.Default.ElectricalInspection) != evidence)
                throw new InvalidOperationException("The electrical inspection changed. Refresh the checklist and verify every output again.");
            return current;
        }

        internal void ClearElectrical(string evidence, byte[] receipt, Guid id)
        {
            var current = ConfirmElectrical(evidence);
            var directory = _exclusive._directory;
            SerialRecoveryReceipt.PublishNew(directory, "electrical-shutdown-audit", id.ToString("N") + ".receipt", receipt);
            InvalidateQualifications(directory, id);
            _ = ConfirmElectrical(evidence);
            RemoveDuty(directory, DutyName(EncodeDuty(current.Duty)));
        }

        private static void InvalidateQualifications(string directory, Guid inspectionId)
        {
            var root = Path.Combine(directory, StationHealth.FileStationHealthStore.DirectoryName);
            Invalidate(root);
            Invalidate(Path.Combine(root, "encoded"));

            void Invalidate(string path)
            {
                if (!HasStationDirectory(path)) return;
                var pattern = "*.json" + StationHealth.FileStationHealthStore.CommitSuffix;
                foreach (var marker in Directory.GetFileSystemEntries(path, pattern))
                {
                    RequireRegular(marker);
                    // Never truncate another link to a marker. Move the commit
                    // digest aside while holding the profile against writers.
                    using var lease = File.Open(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete);
                    if (lease.Length is not (0 or SHA256.HashSizeInBytes))
                        throw new InvalidDataException("Unexpected station qualification marker. Preserve it and contact station support.");
                    var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(marker))));
                    var target = Path.Combine(path, $"{inspectionId:N}-{key}.retired");
                    SerialRecoveryReceipt.MoveNew(marker, target);
                }
            }
        }
    }
}
