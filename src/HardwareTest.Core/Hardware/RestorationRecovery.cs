using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Time;

namespace HardwareTest.Core.Hardware;

/// Site-owned approval lists are independent of the plan and writable run evidence.
/// Routine privileges and reason waivers apply only to an exact producer, action and instruction.
public sealed class RestorationRecovery(IOperatorCredentialBroker credentials, IBenchOperationCoordinator bench, IClock clock,
    IEnumerable<string> supervisors, IEnumerable<string> routineOperators, IEnumerable<string> routineActions,
    IEnumerable<string> reasonWaivers)
{
    private readonly HashSet<string> _supervisors = Pins(supervisors);
    private readonly HashSet<string> _operators = Pins(routineOperators);
    private readonly HashSet<string> _routine = Pins(routineActions);
    private readonly HashSet<string> _waivers = Pins(reasonWaivers);

    public static IReadOnlyList<RestorationNotice> Inspect(string directory)
        => RestorationAttempt.Inspect(directory);

    /// The read-only monitor may see an in-progress handoff. Only present a selectable
    /// checklist once its owner has stopped and admission is blocked by the receipt.
    public static IReadOnlyList<RestorationNotice> ReadyForClearance(string directory)
    {
        if (Inspect(directory).Count == 0) return [];
        using var exclusive = new RestorationAttempt.RecoveryLease(directory);
        return Inspect(directory);
    }

    private static HashSet<string> Pins(IEnumerable<string> values)
        => new(values.Where(value => value.Length == 64 && value.All(char.IsAsciiHexDigit)), StringComparer.OrdinalIgnoreCase);

    public static string ActionKey(RestorationNotice notice)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"HardwareTest restoration v1\n{notice.StepId:D}\n{notice.ActionId}\n{notice.Instructions}")));

    public bool IsRoutine(RestorationNotice notice) => _routine.Contains(ActionKey(notice));

    public bool RequiresReason(RestorationNotice notice)
        => !IsRoutine(notice) || !_waivers.Contains(ActionKey(notice));

    public bool CanSign(RestorationNotice notice)
        => !credentials.IsMock && credentials.CanSign && (_supervisors.Count > 0 || (IsRoutine(notice) && _operators.Count > 0));

    public async Task ClearAsync(string directory, RestorationNotice expected, bool restored, string reason,
        string? pin, CancellationToken cancellationToken = default)
    {
        var signer = credentials is SettingsBackedCredentialBroker configured ? configured.Snapshot() : credentials;
        if (!restored) throw new InvalidOperationException("Confirm that you have physically restored this configuration.");
        if (!CanSign(expected) || signer.IsMock || !signer.CanSign)
            throw new InvalidOperationException("An approved physical restoration badge is required.");
        var explanation = reason.Trim();
        if ((RequiresReason(expected) && explanation.Length == 0) || explanation.Length > 500 || explanation.Any(char.IsControl))
            throw new InvalidOperationException("Enter a single-line restoration reason of up to 500 characters.");
        if (!bench.TryEnter(BenchOperation.Restoration, out var lease, out var busy))
            throw new InvalidOperationException(busy);

        using (lease)
        {
            // A different process may own the run. Never accept a pre-handoff observation
            // followed by a delayed PIN/signature after that run has ended.
            using var exclusive = new RestorationAttempt.RecoveryLease(directory);
            if (!Inspect(directory).Contains(expected))
                throw new InvalidOperationException("This action is no longer pending. Refresh the station checklist.");
            var captured = await signer.WaitForPresenceAsync(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
            if (!captured.Succeeded || captured.Credential is not { } identity)
                throw new InvalidOperationException(captured.Error ?? "A restoration badge is required.");
            var id = Guid.NewGuid();
            var action = ActionKey(expected);
            var evidence = JsonSerializer.Serialize(expected, AppJsonContext.Default.RestorationNotice);
            var payload = $"HardwareTest physical restoration confirmed v1\n{id:D}\n{clock.UtcNow:O}\n{action}\n{evidence}\n"
                + $"routine={IsRoutine(expected)}\nreason-required={RequiresReason(expected)}\nreason={explanation}\n";
            var bytes = Encoding.UTF8.GetBytes(payload);
            var signed = await signer.TrySignPayloadAsync(bytes, identity, pin, cancellationToken).ConfigureAwait(false);
            if (!signed.Succeeded || signed.Signature is not { Length: > 0 } signature || signed.CertificateDer is not { Length: > 0 } der)
                throw new InvalidOperationException(signed.Error ?? "Restoration signature failed.");
            var sha = Convert.ToHexStringLower(SHA256.HashData(der));
            using var certificate = X509CertificateLoader.LoadCertificate(der);
            try
            {
                ReportSigningPolicy.Require(certificate, identity.Thumbprint, clock);
            }
            catch (SigningPolicyException error)
            {
                throw new InvalidOperationException(error.Message, error);
            }

            if (!CanSign(expected) || (!_supervisors.Contains(sha) && !(IsRoutine(expected) && _operators.Contains(sha)))
                || !SerialFenceRecovery.Verify(certificate, signed.Algorithm, bytes, signature))
            {
                throw new InvalidOperationException("Invalid signature or badge not approved for this physical restoration.");
            }

            var receipt = payload + $"certificate-sha256={sha}\nalgorithm={signed.Algorithm}\ncertificate={Convert.ToBase64String(der)}\nsignature={Convert.ToBase64String(signature)}\n";
            cancellationToken.ThrowIfCancellationRequested();
            exclusive.Clear(expected, Encoding.UTF8.GetBytes(receipt), id);
        }
    }
}
