using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Time;
using HardwareTest.MachinePolicy;
using Net.Pkcs11Interop.Common;
using Net.Pkcs11Interop.HighLevelAPI;

namespace HardwareTest.Core.Credentials;

/// PC/SC captures identity; PKCS#11 prepares only the matching signing token.
public sealed class Pkcs11OperatorCredentialBroker : IOperatorCredentialBroker, IEmbeddedPdfSigningBroker
{
    private readonly IOperatorCredentialPresenceBroker _presence;
    private readonly IClock _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<string, IPkcs11Backend> _open;
    private readonly Func<EffectiveMachinePolicy> _policy;
    private readonly IMachineTrustProvider _trust;
    private readonly PdfCertificateSigner? _signPdf;

    public Pkcs11OperatorCredentialBroker(AppSettings settings, IClock? clock = null, IOperatorCredentialPresenceBroker? presence = null, PdfCertificateSigner? signPdf = null)
        : this(Pkcs11ModuleResolver.ReadCurrentPolicy, module => new Pkcs11Backend(module),
            PlatformMachineTrustProvider.Instance, clock, presence, signPdf)
    {
        ArgumentNullException.ThrowIfNull(settings);
    }

    internal Pkcs11OperatorCredentialBroker(Func<EffectiveMachinePolicy> policy, Func<string, IPkcs11Backend> open,
        IMachineTrustProvider trust,
        IClock? clock = null, IOperatorCredentialPresenceBroker? presence = null, PdfCertificateSigner? signPdf = null)
    {
        _policy = policy; _open = open; _trust = trust; _clock = clock ?? SystemClock.Instance;
        _presence = presence ?? new PcscOperatorCredentialBroker(_clock);
        _signPdf = signPdf;
    }
    public bool IsMock => false;
    public bool CanSign => true;
    public bool CanSignPdf => _signPdf is not null;
    public string? SigningAlgorithm => null;
    public string StatusText { get; private set; } = "Signing provider not queried yet.";

    public async Task<CredentialCaptureResult> WaitForPresenceAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await _presence.WaitForPresenceAsync(timeout, cancellationToken).ConfigureAwait(false); }
        finally { StatusText = _presence.StatusText; _ = _gate.Release(); }
    }

    public async Task<CredentialPreparationResult> PrepareSigningAsync(OperatorCredential credential,
        string? pin = null, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        IPkcs11Backend? backend = null;
        var tokens = new List<IPkcs11Token>();
        var transferred = false;
        var stage = "configuration";
        try
        {
            if (string.IsNullOrWhiteSpace(credential.Thumbprint))
                return Fail(CredentialFailureKind.Unavailable, "No PIV signing certificate (9C) was captured from this badge; signing cannot be bound safely.", stage);
            stage = "policy-snapshot";
            var policy = _policy();
            stage = "module-approval";
            backend = Pkcs11ModuleResolver.OpenApproved(policy, _trust, module =>
            {
                stage = "module-load";
                return _open(module);
            });
            stage = "public-certificate-discovery";
            tokens.AddRange(backend.OpenTokens());
            var certificates = new List<(IPkcs11Token Token, Pkcs11Certificate Certificate, string Thumbprint)>();
            foreach (var token in tokens)
            {
                foreach (var candidate in token.ReadPublicCertificates())
                {
                    using var certificate = X509CertificateLoader.LoadCertificate(candidate.Der);
                    certificates.Add((token, candidate, certificate.Thumbprint));
                }
                cancellationToken.ThrowIfCancellationRequested();
            }
            var selection = SelectCapturedCertificate(certificates.Select(c => c.Thumbprint).ToArray(), credential.Thumbprint);
            if (selection.Index is null) return CredentialPreparationResult.Failed(selection.Failure!);
            var (Token, Certificate, Thumbprint) = certificates[selection.Index.Value];
            if (Certificate.Id.Length == 0)
                return Fail(CredentialFailureKind.ConfigurationError, "Selected signing certificate has no key binding identifier.", "private-key-binding");
            foreach (var other in tokens.Where(t => t != Token)) DisposeResource(other);
            _ = tokens.RemoveAll(t => t != Token);
            var publicDer = Certificate.Der.ToArray();
            using var selected = X509CertificateLoader.LoadCertificate(publicDer);
            ReportSigningPolicy.Require(selected, credential.Thumbprint, _clock);

            using var rsa = selected.GetRSAPublicKey();
            using var ec = selected.GetECDsaPublicKey();
            if ((rsa is null && ec is null) || selected.GetKeyAlgorithm() is not ("1.2.840.113549.1.1.1" or "1.2.840.10045.2.1"))
                return Fail(CredentialFailureKind.ConfigurationError, "Signing certificate must use RSA or ECDSA.", "certificate-algorithm");
            stage = "authentication";
            if (!Token.ProtectedAuthenticationPath && string.IsNullOrEmpty(pin))
                return Fail(CredentialFailureKind.PinRequired, "Enter badge PIN to sign.", stage);
            byte[]? pinBytes = Token.ProtectedAuthenticationPath ? null : Encoding.UTF8.GetBytes(pin!);
            try { Token.Login(pinBytes); }
            finally { if (pinBytes is not null) CryptographicOperations.ZeroMemory(pinBytes); }
            cancellationToken.ThrowIfCancellationRequested();
            ReportSigningPolicy.Require(selected, credential.Thumbprint, _clock);
            stage = "private-key-binding";
            Token.BindPrivateKey(Certificate.Id);
            cancellationToken.ThrowIfCancellationRequested();
            var session = new PreparedSession(backend, Token, publicDer, credential, _gate, _clock, _signPdf);
            transferred = true;
            return CredentialPreparationResult.Ready(session);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return CredentialPreparationResult.Failed(MapFailure(ex, stage)); }
        finally
        {
            if (!transferred)
            {
                try
                {
                    foreach (var token in tokens) DisposeResource(token);
                    DisposeResource(backend);
                }
                finally { _ = _gate.Release(); }
            }
        }
    }

    internal static (int? Index, CredentialSignResult? Failure) SelectCapturedCertificate(
        IReadOnlyList<string> candidateThumbprints,
        string? capturedThumbprint)
    {
        if (string.IsNullOrWhiteSpace(capturedThumbprint))
        {
            return (null, CredentialSignResult.Unavailable(
                "No PIV signing certificate (9C) was captured from this badge; signing cannot be bound safely."));
        }

        if (candidateThumbprints.Count == 0)
        {
            return (null, CredentialSignResult.Unavailable(
                "No PIV signing certificate (9C) with a private key was found."));
        }

        var matching = Enumerable.Range(0, candidateThumbprints.Count)
            .Where(index => string.Equals(candidateThumbprints[index], capturedThumbprint,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return matching.Length switch
        {
            1 => (matching[0], null),
            0 => (null, CredentialSignResult.Failure(CredentialFailureKind.CertificateMismatch,
                "The available signing badge does not match the badge that was captured.")),
            _ => (null, CredentialSignResult.Failure(CredentialFailureKind.CertificateMismatch,
                "More than one signing badge is present. Leave only the certifier badge inserted.")),
        };
    }

    private static CredentialPreparationResult Fail(CredentialFailureKind kind, string message, string stage)
        => CredentialPreparationResult.Failed(CredentialSignResult.Failure(kind, message, stage));

    internal static void DisposeResource(IDisposable? resource)
    {
        try { resource?.Dispose(); }
        catch (Exception)
        {
            // Middleware teardown must not replace the signing result or prevent other cleanup.
            System.Diagnostics.Trace.TraceWarning("Smart-card middleware resource cleanup failed.");
        }
    }

    internal static CredentialSignResult MapFailure(Exception exception, string stage)
    {
        if (exception is SigningPolicyException rejection) return rejection.Failure;
        Pkcs11Exception? native = null;
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is Pkcs11Exception found) { native = found; break; }
        }
        var kind = native?.RV switch
        {
            CKR.CKR_PIN_INCORRECT or CKR.CKR_PIN_INVALID or CKR.CKR_PIN_LEN_RANGE => CredentialFailureKind.WrongPin,
            CKR.CKR_PIN_LOCKED => CredentialFailureKind.PinLocked,
            CKR.CKR_FUNCTION_CANCELED or CKR.CKR_CANCEL => CredentialFailureKind.Cancelled,
            CKR.CKR_DEVICE_REMOVED or CKR.CKR_TOKEN_NOT_PRESENT => CredentialFailureKind.CardRemoved,
            CKR.CKR_USER_NOT_LOGGED_IN => CredentialFailureKind.SigningFailed,
            _ => stage is "policy-snapshot" or "module-approval" or "module-load"
                || exception is MachinePolicyException or Pkcs11ModuleApprovalException or DllNotFoundException
                    or BadImageFormatException or FileNotFoundException or ArgumentException
                ? CredentialFailureKind.ConfigurationError : CredentialFailureKind.SigningFailed,
        };
        var message = kind switch
        {
            CredentialFailureKind.WrongPin => "Badge PIN was not accepted. No automatic retry was attempted.",
            CredentialFailureKind.PinLocked => "Badge PIN is locked. Contact your smart-card administrator.",
            CredentialFailureKind.Cancelled => "Smart-card authentication was cancelled.",
            CredentialFailureKind.CardRemoved => "The selected signing card was removed.",
            CredentialFailureKind.ConfigurationError => "PKCS#11 middleware was not deployment-approved or could not be loaded.",
            _ => "Smart-card operation failed.",
        };
        return CredentialSignResult.Failure(kind, message, stage, native is null ? null : (ulong)native.RV);
    }

    public async Task<CredentialSignResult> TrySignPayloadAsync(byte[] payload, OperatorCredential credential, string? pin = null, CancellationToken cancellationToken = default)
    {
        if (payload.Length == 0) return CredentialSignResult.Failed("Nothing to sign.");
        var preparation = await PrepareSigningAsync(credential, pin, cancellationToken).ConfigureAwait(false);
        using var session = preparation.Session;
        return session is null ? preparation.Failure! : await session.TrySignPayloadAsync(payload, credential, pin, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CredentialSignResult> TrySignPdfAsync(byte[] pdf, OperatorCredential credential, string? pin = null, DateTimeOffset? signingTime = null, CancellationToken cancellationToken = default)
    {
        if (pdf.Length == 0) return CredentialSignResult.Failed("Nothing to sign.");
        cancellationToken.ThrowIfCancellationRequested();
        if (!CanSignPdf) return CredentialSignResult.Failed("PDF certification is unavailable.");
        var preparation = await PrepareSigningAsync(credential, pin, cancellationToken).ConfigureAwait(false);
        using var session = preparation.Session;
        return session is null ? preparation.Failure! : await ((IEmbeddedPdfSigningBroker)session).TrySignPdfAsync(pdf, credential, pin, signingTime, cancellationToken).ConfigureAwait(false);
    }

    private sealed class PreparedSession(IPkcs11Backend backend, IPkcs11Token token, byte[] der, OperatorCredential credential, SemaphoreSlim gate, IClock clock, PdfCertificateSigner? signPdf) : IPreparedCredentialSession, IEmbeddedPdfSigningBroker
    {
        private readonly IPkcs11Backend _backend = backend;
        private readonly IPkcs11Token _token = token;
        private readonly X509Certificate2 _certificate = X509CertificateLoader.LoadCertificate(der);
        private readonly OperatorCredential _credential = credential;
        private readonly SemaphoreSlim _gate = gate;
        private readonly IClock _clock = clock;
        private readonly PdfCertificateSigner? _signPdf = signPdf;
        private readonly object _operation = new();
        private bool _disposed;

        public bool IsMock => false;
        public bool CanSign => true;
        public bool CanSignPdf => _signPdf is not null;
        private bool Rsa => _certificate.GetKeyAlgorithm() == "1.2.840.113549.1.1.1";
        private bool Sha384 { get { using var ec = _certificate.GetECDsaPublicKey(); return ec?.KeySize >= 384; } }
        private HashAlgorithmName Digest => Sha384 ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256;
        public string? SigningAlgorithm => Rsa ? AttestationAlgorithm.PivRsaPkcs1Sha256 : Sha384 ? AttestationAlgorithm.PivEcdsaSha384 : AttestationAlgorithm.PivEcdsaSha256;
        public string StatusText => "Selected signing session prepared.";
        public Task<CredentialCaptureResult> WaitForPresenceAsync(TimeSpan timeout, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        private byte[] SignMessage(byte[] message, string? pin, CancellationToken ct)
        {
            var hash = Sha384 ? SHA384.HashData(message) : SHA256.HashData(message);
            var raw = SignHash(hash, pin, ct);
            return Rsa ? raw : EcdsaSignatureEncoding.ToDer(raw);
        }

        private byte[] SignHash(byte[] hash, string? pin, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            byte[]? keyPin = _token.ProtectedAuthenticationPath || !_token.AlwaysAuthenticate || pin is null ? null : Encoding.UTF8.GetBytes(pin);
            try
            {
                byte[] data = Rsa ? [.. Convert.FromHexString("3031300D060960864801650304020105000420"), .. hash] : hash;
                ReportSigningPolicy.Require(_certificate, _credential.Thumbprint, _clock);
                var raw = _token.Sign(Rsa ? CKM.CKM_RSA_PKCS : CKM.CKM_ECDSA, data, keyPin);
                ReportSigningPolicy.Require(_certificate, _credential.Thumbprint, _clock);
                ct.ThrowIfCancellationRequested();
                ValidateSignatureLength(raw);
                return raw;
            }
            finally { if (keyPin is not null) CryptographicOperations.ZeroMemory(keyPin); }
        }
        private void ValidateSignatureLength(byte[] signature)
        {
            using AsymmetricAlgorithm key = Rsa ? _certificate.GetRSAPublicKey()! : _certificate.GetECDsaPublicKey()!;
            var expected = (key.KeySize + 7) / 8 * (Rsa ? 1 : 2);
            if (signature.Length != expected) throw new CryptographicException("Invalid native signature length.");
        }
        private CredentialSignResult Execute(OperatorCredential expected, CancellationToken ct, Func<CredentialSignResult> operation)
        {
            lock (_operation)
            {
                ObjectDisposedException.ThrowIf(_disposed, this); ct.ThrowIfCancellationRequested();
                if (!string.Equals(expected.Thumbprint, _certificate.Thumbprint, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(expected.Serial, _credential.Serial, StringComparison.OrdinalIgnoreCase))
                {
                    return CredentialSignResult.Failure(CredentialFailureKind.CertificateMismatch, "Prepared signer does not match the captured certificate.", "signing");
                }

                try
                {
                    ReportSigningPolicy.Require(_certificate, expected.Thumbprint, _clock);
                    var result = operation();
                    ct.ThrowIfCancellationRequested();
                    return result;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { return MapFailure(ex, "signing"); }
            }
        }
        public Task<CredentialSignResult> TrySignPayloadAsync(byte[] payload, OperatorCredential credential, string? pin = null, CancellationToken cancellationToken = default)
            => Task.FromResult(Execute(credential, cancellationToken, () => CredentialSignResult.Signed(SignMessage(payload, pin, cancellationToken), SigningAlgorithm!, _certificate.RawData, _certificate.Thumbprint, _credential)));
        public Task<CredentialSignResult> TrySignPdfAsync(byte[] pdf, OperatorCredential credential, string? pin = null, DateTimeOffset? signingTime = null, CancellationToken cancellationToken = default)
            => Task.FromResult(Execute(credential, cancellationToken, () =>
            {
                if (_signPdf is null) return CredentialSignResult.Failed("PDF certification is unavailable.");

                Exception? callbackFailure = null;
                byte[] SignDigest(byte[] hash)
                {
                    try { return SignHash(hash, pin, cancellationToken); }
                    catch (Exception ex) { callbackFailure = ex; throw; }
                }

                if (!_signPdf(pdf, _certificate, Digest, SignDigest, credential.DisplayName,
                    signingTime ?? _clock.UtcNow, out var signed, out var cms, out var error))
                {
                    if (callbackFailure is OperationCanceledException) cancellationToken.ThrowIfCancellationRequested();
                    return callbackFailure is null ? CredentialSignResult.Failed(error ?? "PDF signing failed.") : MapFailure(callbackFailure, "signing");
                }
                return CredentialSignResult.SignedPdfDocument(signed, cms, SigningAlgorithm!, _certificate.RawData, _certificate.Thumbprint, _credential);
            }));
        public void Dispose()
        {
            lock (_operation)
            {
                if (_disposed) return; _disposed = true;
                try
                {
                    DisposeResource(_token);
                    DisposeResource(_backend);
                    DisposeResource(_certificate);
                }
                finally { _ = _gate.Release(); }
            }
        }
    }
}

internal sealed record Pkcs11Certificate(byte[] Der, byte[] Id);
internal interface IPkcs11Backend : IDisposable { IReadOnlyList<IPkcs11Token> OpenTokens(); }
internal interface IPkcs11Token : IDisposable
{
    bool ProtectedAuthenticationPath { get; }
    bool AlwaysAuthenticate { get; }
    IReadOnlyList<Pkcs11Certificate> ReadPublicCertificates();
    void Login(byte[]? pin);
    void BindPrivateKey(byte[] certificateId);
    byte[] Sign(CKM mechanism, byte[] data, byte[]? contextPin);
}
internal sealed class Pkcs11Backend : IPkcs11Backend
{
    private readonly Pkcs11InteropFactories _factories = new();
    private readonly IPkcs11Library _library;
    public Pkcs11Backend(string module) => _library = _factories.Pkcs11LibraryFactory.LoadPkcs11Library(_factories, module, AppType.MultiThreaded);
    public IReadOnlyList<IPkcs11Token> OpenTokens()
    {
        var tokens = new List<IPkcs11Token>();
        try
        {
            foreach (var slot in _library.GetSlotList(SlotsType.WithTokenPresent))
            {
                var protectedPath = slot.GetTokenInfo().TokenFlags.ProtectedAuthenticationPath;
                tokens.Add(new Pkcs11Token(slot.OpenSession(SessionType.ReadOnly), protectedPath, _factories));
            }
            return tokens;
        }
        catch { foreach (var token in tokens) Pkcs11OperatorCredentialBroker.DisposeResource(token); throw; }
    }
    public void Dispose() => _library.Dispose();
}
internal sealed class Pkcs11Token(ISession session, bool protectedPath, Pkcs11InteropFactories factories) : IPkcs11Token
{
    private bool _ownsLogin;
    private IObjectHandle? _key;
    public bool ProtectedAuthenticationPath => protectedPath;
    public bool AlwaysAuthenticate { get; private set; }
    public IReadOnlyList<Pkcs11Certificate> ReadPublicCertificates()
    {
        var objects = session.FindAllObjects([factories.ObjectAttributeFactory.Create(CKA.CKA_CLASS, CKO.CKO_CERTIFICATE)]);
        return objects.Select(handle =>
        {
            var attributes = session.GetAttributeValue(handle, [CKA.CKA_VALUE, CKA.CKA_ID]);
            return new Pkcs11Certificate(attributes[0].GetValueAsByteArray(), attributes[1].GetValueAsByteArray());
        }).ToList();
    }
    public void Login(byte[]? pin)
    {
        try { session.Login(CKU.CKU_USER, pin!); _ownsLogin = true; }
        catch (Pkcs11Exception ex) when (ex.RV == CKR.CKR_USER_ALREADY_LOGGED_IN) { }
    }
    public void BindPrivateKey(byte[] certificateId)
    {
        var keys = session.FindAllObjects([factories.ObjectAttributeFactory.Create(CKA.CKA_CLASS, CKO.CKO_PRIVATE_KEY), factories.ObjectAttributeFactory.Create(CKA.CKA_ID, certificateId)]);
        if (keys.Count != 1) throw new CryptographicException("Selected certificate must bind exactly one private key.");
        _key = keys[0];
        AlwaysAuthenticate = session.GetAttributeValue(_key, [CKA.CKA_ALWAYS_AUTHENTICATE])[0].GetValueAsBool();
    }
    public byte[] Sign(CKM mechanism, byte[] data, byte[]? contextPin)
    {
        using var mech = factories.MechanismFactory.Create(mechanism);
        return AlwaysAuthenticate ? session.Sign(mech, _key!, contextPin!, data) : session.Sign(mech, _key!, data);
    }
    public void Dispose()
    {
        try { if (_ownsLogin) { _ownsLogin = false; try { session.Logout(); } catch (Pkcs11Exception) { } } }
        finally { session.Dispose(); }
    }
}
