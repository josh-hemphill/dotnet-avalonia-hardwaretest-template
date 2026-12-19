using HardwareTest.Core.Settings;

namespace HardwareTest.Core.Credentials;

/// Routes chip/tap capture to the mock or PKCS11 broker from live settings.
public sealed class SettingsBackedCredentialBroker(
    AppSettings settings,
    IOperatorCredentialBroker mock,
    IOperatorCredentialBroker physical) : IOperatorCredentialBroker, IEmbeddedPdfSigningBroker
{
    private readonly AppSettings _settings = settings;
    private readonly IOperatorCredentialBroker _mock = mock;
    private readonly IOperatorCredentialBroker _physical = physical;
    private readonly object _snapshotSync = new();
    private IOperatorCredentialBroker? _lastSnapshot;
    private long _generation;

    public bool IsMock => Active.IsMock;
    public bool CanSign => Active.CanSign;
    public bool CanSignPdf => !Active.IsMock && Active.CanSignPdf;
    public string? SigningAlgorithm => Active.SigningAlgorithm;
    public string StatusText => Active.StatusText;

    public Task<CredentialPreparationResult> PrepareSigningAsync(
        OperatorCredential credential, string? pin = null, CancellationToken cancellationToken = default)
    {
        var selected = Active;
        return selected.PrepareSigningAsync(credential, pin, cancellationToken);
    }

    public Task<CredentialCaptureResult> WaitForPresenceAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
        => Active.WaitForPresenceAsync(timeout, cancellationToken);

    public Task<CredentialSignResult> TrySignPayloadAsync(
        byte[] payload,
        OperatorCredential credential,
        string? pin = null,
        CancellationToken cancellationToken = default)
        => Active.TrySignPayloadAsync(payload, credential, pin, cancellationToken);

    public Task<CredentialSignResult> TrySignPdfAsync(
        byte[] pdf,
        OperatorCredential credential,
        string? pin = null,
        DateTimeOffset? signingTime = null,
        CancellationToken cancellationToken = default)
        => CanSignPdf && Active is IEmbeddedPdfSigningBroker embedded
            ? embedded.TrySignPdfAsync(pdf, credential, pin, signingTime, cancellationToken)
            : Task.FromResult(CredentialSignResult.Failed("The active credential does not support embedded PDF signing."));

    internal IOperatorCredentialBroker Snapshot() => CaptureSnapshot().Broker;

    internal CredentialBrokerSnapshot CaptureSnapshot()
    {
        lock (_snapshotSync)
        {
            var active = Active;
            if (!ReferenceEquals(active, _lastSnapshot))
            {
                _lastSnapshot = active;
                _generation++;
            }

            return new CredentialBrokerSnapshot(active, _generation);
        }
    }

    private IOperatorCredentialBroker Active
        => _settings.UseMockOperatorCredential ? _mock : _physical;
}

internal readonly record struct CredentialBrokerSnapshot(IOperatorCredentialBroker Broker, long Generation);
