using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Time;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Hardware;

public sealed class SerialOwnershipTests
{
    private static int _endpoint;
    private static string Endpoint() => "COM" + (200000 + Interlocked.Increment(ref _endpoint));
    private sealed class Audit(Action<SerialPeerBoundaryConfirmation> record) : ISerialBoundaryAudit
    { public void Record(SerialPeerBoundaryConfirmation confirmation) => record(confirmation); }

    [Theory]
    [InlineData("com12", "COM12")]
    [InlineData("/dev/ttyUSB9", "/dev/ttyUSB9")]
    public void Canonical_endpoints_preserve_physical_identity(string input, string expected)
        => Assert.Equal(expected, SerialEndpointOwnership.CanonicalEndpoint(input));

    [Theory]
    [InlineData("COM0")]
    [InlineData("COM01")]
    [InlineData("COM+1")]
    [InlineData("COM1 ")]
    [InlineData("/dev/ttyUSB/1")]
    [InlineData("/dev/tty")]
    [InlineData("alias")]
    public void Ambiguous_or_noncanonical_endpoints_cannot_create_claims(string input)
        => Assert.Throws<ArgumentException>(() => SerialEndpointOwnership.Acquire(input));

    [Fact]
    public void Station_claim_survives_loss_of_the_owner_until_an_actual_clean_close()
    {
        using var root = new TempDataDirectory();
        var address = Endpoint();
        var generation = Guid.NewGuid();
        var owner = StationSerialClaim.Begin(root.Path, address, generation);
        _ = Assert.Throws<InvalidOperationException>(() => StationSerialClaim.Begin(root.Path, address.ToLowerInvariant(), Guid.NewGuid()));
        var evidence = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(root.Path, "serial-claims"), "*.claim")));
        Assert.Contains(generation.ToString("D"), evidence, StringComparison.Ordinal);

        var other = StationSerialClaim.Begin(root.Path, Endpoint(), Guid.NewGuid());
        other.CloseCleanly();
        owner.CloseCleanly();
        var next = StationSerialClaim.Begin(root.Path, address, Guid.NewGuid());
        owner.CloseCleanly();
        _ = Assert.Throws<InvalidOperationException>(() => StationSerialClaim.Begin(root.Path, address, Guid.NewGuid()));
        next.CloseCleanly();
    }

    [Fact]
    public void Windows_lease_allows_compatible_readers_but_excludes_another_owner_or_recovery_probe()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows file-sharing semantics.");
        using var root = new TempDataDirectory();
        var address = Endpoint();
        var owner = StationSerialClaim.Begin(root.Path, address, Guid.NewGuid());
        var lease = Assert.Single(Directory.GetFiles(Path.Combine(root.Path, "serial-claims"), "*.lease"));
        using var reader = File.Open(lease, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        try
        {
            var active = Assert.Single(StationSerialClaim.Inspect(root.Path));
            Assert.Equal(StationSerialFenceState.ActiveOrUnavailable, active.State);
            _ = Assert.Throws<InvalidOperationException>(() => StationSerialClaim.Begin(root.Path, address, Guid.NewGuid()));
            _ = Assert.Throws<IOException>(() => StationSerialClaim.ClearReleased(root.Path,
                active with { State = StationSerialFenceState.Released }, () => throw new InvalidOperationException("Active custody.")));
        }
        finally { owner.RetainFenceAfterRelease(); }

        var released = Assert.Single(StationSerialClaim.Inspect(root.Path));
        Assert.Equal(StationSerialFenceState.Released, released.State);
        StationSerialClaim.ClearReleased(root.Path, released, () => { });
        StationSerialClaim.Begin(root.Path, address, Guid.NewGuid()).CloseCleanly();
        Assert.Empty(StationSerialClaim.Inspect(root.Path));
    }

    [Fact]
    public void Windows_markerless_handoff_waits_for_a_competing_handle_and_can_reopen_after_release()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows file-sharing semantics.");
        using var root = new TempDataDirectory();
        var address = Endpoint();
        StationSerialClaim.Begin(root.Path, address, Guid.NewGuid()).CloseCleanly();
        var lease = Assert.Single(Directory.GetFiles(Path.Combine(root.Path, "serial-claims"), "*.lease"));
        using (File.Open(lease, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var elapsed = Stopwatch.StartNew();
            var blocked = Assert.Throws<InvalidOperationException>(() => StationSerialClaim.Begin(root.Path, address, Guid.NewGuid()));
            Assert.Contains("busy station owner lease", blocked.Message, StringComparison.Ordinal);
            Assert.True(elapsed.Elapsed >= TimeSpan.FromMilliseconds(200));
            Assert.Empty(StationSerialClaim.Inspect(root.Path));
        }
        StationSerialClaim.Begin(root.Path, address, Guid.NewGuid()).CloseCleanly();
        Assert.Empty(StationSerialClaim.Inspect(root.Path));
    }

    [Fact]
    public void Failed_marker_cleanup_after_resource_close_keeps_the_fence_recoverable()
    {
        using var root = new TempDataDirectory();
        var address = Endpoint();
        var owner = StationSerialClaim.Begin(root.Path, address, Guid.NewGuid());
        var marker = Assert.Single(Directory.GetFiles(Path.Combine(root.Path, "serial-claims"), "*.claim"));
        var held = marker + ".held";
        File.Move(marker, held);
        _ = Assert.Throws<FileNotFoundException>(owner.CloseCleanly);
        File.Move(held, marker);

        var fence = Assert.Single(StationSerialClaim.Inspect(root.Path));
        Assert.Equal(StationSerialFenceState.Released, fence.State);
        var receipts = 0;
        StationSerialClaim.ClearReleased(root.Path, fence, () => receipts++);
        Assert.Equal(1, receipts);
        StationSerialClaim.Begin(root.Path, address, Guid.NewGuid()).CloseCleanly();
    }

    [Fact]
    public void Authorization_publication_is_atomic_and_cannot_overwrite_a_receipt()
    {
        using var root = new TempDataDirectory();
        var id = Guid.NewGuid();
        SerialRecoveryReceipt.Publish(root.Path, id, [1, 2, 3]);
        _ = Assert.Throws<IOException>(() => SerialRecoveryReceipt.Publish(root.Path, id, [4, 5, 6]));
        var path = Assert.Single(Directory.GetFiles(Path.Combine(root.Path, "serial-recovery-audit")));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
    }

    [Fact]
    public void Legacy_fence_remains_visible_and_cannot_supply_owner_release_evidence()
    {
        using var root = new TempDataDirectory();
        var address = Endpoint();
        var owner = StationSerialClaim.Begin(root.Path, address, Guid.NewGuid());
        owner.RetainFenceAfterRelease();
        var marker = Assert.Single(Directory.GetFiles(Path.Combine(root.Path, "serial-claims"), "*.claim"));
        File.WriteAllLines(marker, File.ReadAllLines(marker).Take(3));

        var fence = Assert.Single(StationSerialClaim.Inspect(root.Path));
        Assert.Equal(StationSerialFenceState.Legacy, fence.State);
        _ = Assert.Throws<InvalidOperationException>(() => StationSerialClaim.ClearReleased(root.Path,
            fence with { State = StationSerialFenceState.Released }, () => throw new Exception("Cannot authorize a legacy marker.")));
        _ = Assert.Throws<InvalidOperationException>(() => StationSerialClaim.Begin(root.Path, address, Guid.NewGuid()));
    }

    [Fact]
    public async Task Serial_recovery_requires_owner_release_and_an_approved_signature_for_the_exact_fence()
    {
        using var root = new TempDataDirectory();
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Test supervisor", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var unrelated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var broker = new SupervisorBadge(certificate, key);
        var bench = new BenchOperationCoordinator();
        var recovery = new SerialFenceRecovery(broker, [Fingerprint(certificate)], bench, SystemClock.Instance);
        var address = Endpoint();
        var owner = StationSerialClaim.Begin(root.Path, address, Guid.NewGuid());
        try
        {
            var active = Assert.Single(StationSerialClaim.Inspect(root.Path));
            Assert.Equal(StationSerialFenceState.ActiveOrUnavailable, active.State);
            _ = Assert.Throws<IOException>(() => StationSerialClaim.ClearReleased(root.Path,
                active with { State = StationSerialFenceState.Released }, () => throw new Exception("Active lease should reject before audit.")));
        }
        finally { owner.RetainFenceAfterRelease(); }

        var fence = Assert.Single(StationSerialClaim.Inspect(root.Path));
        Assert.Equal(StationSerialFenceState.Released, fence.State);
        var denied = new SerialFenceRecovery(broker, [Fingerprint(unrelated)], bench, SystemClock.Instance);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => denied.ClearAsync(root.Path, fence, "Station reset", null));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.ClearAsync(root.Path,
            fence with { Generation = Guid.NewGuid() }, "Station reset", null));
        _ = Assert.Throws<IOException>(() => StationSerialClaim.ClearReleased(root.Path, fence, () => throw new IOException("audit failed")));
        Assert.Equal(fence, Assert.Single(StationSerialClaim.Inspect(root.Path)));

        await recovery.ClearAsync(root.Path, fence, "Station reset", null);

        Assert.Empty(StationSerialClaim.Inspect(root.Path));
        var receipt = Assert.Single(Directory.GetFiles(Path.Combine(root.Path, "serial-recovery-audit")));
        var evidence = File.ReadAllText(receipt);
        Assert.Contains(fence.Generation!.Value.ToString("D"), evidence, StringComparison.Ordinal);
        Assert.Contains(Fingerprint(certificate), evidence, StringComparison.Ordinal);
        StationSerialClaim.Begin(root.Path, address, Guid.NewGuid()).CloseCleanly();
    }

    private static string Fingerprint(X509Certificate2 certificate) => Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));

    internal sealed class SupervisorBadge(X509Certificate2 certificate, RSA key, Action? onPresence = null) : IOperatorCredentialBroker
    {
        public bool IsMock => false;
        public bool CanSign => true;
        public string SigningAlgorithm => AttestationAlgorithm.PivRsaPkcs1Sha256;
        public string StatusText => "Fixture supervisor badge";

        public Task<CredentialCaptureResult> WaitForPresenceAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            onPresence?.Invoke();
            return Task.FromResult(new CredentialCaptureResult { Credential = new OperatorCredential { Thumbprint = certificate.Thumbprint } });
        }

        public Task<CredentialSignResult> TrySignPayloadAsync(byte[] payload, OperatorCredential credential,
            string? pin = null, CancellationToken cancellationToken = default)
            => Task.FromResult(CredentialSignResult.Signed(key.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
                SigningAlgorithm, certificate.RawData, certificate.Thumbprint, credential));
    }

    [Fact]
    public void Actual_clean_close_releases_only_the_matching_generation()
    {
        var endpoint = Endpoint(); var first = SerialEndpointOwnership.Acquire(endpoint);
        _ = Assert.Throws<InvalidOperationException>(() => SerialEndpointOwnership.Acquire(endpoint.ToLowerInvariant()));
        first.RecordCloseTerminal(true); var next = SerialEndpointOwnership.Acquire(endpoint);
        Assert.NotEqual(first.Generation, next.Generation);
        first.RecordCloseTerminal(true); first.MarkUncertain();
        _ = Assert.Throws<InvalidOperationException>(() => SerialEndpointOwnership.Acquire(endpoint)); next.RecordCloseTerminal(true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Uncertain_or_failed_close_needs_both_actual_release_and_a_durable_supervisor_assertion(bool released)
    {
        var endpoint = Endpoint(); var claim = SerialEndpointOwnership.Acquire(endpoint); claim.MarkUncertain();
        claim.RecordCloseTerminal(released); var auditCalls = 0;
        var audit = new Audit(unusedReceipt => auditCalls++);
        _ = Assert.Throws<InvalidOperationException>(() => SerialEndpointOwnership.Acquire(endpoint));
        _ = Assert.Throws<InvalidOperationException>(() => SerialEndpointOwnership.ConfirmPeerBoundary(endpoint, Guid.NewGuid(), true, audit));
        _ = Assert.Throws<InvalidOperationException>(() => SerialEndpointOwnership.ConfirmPeerBoundary(endpoint, claim.Generation, false, audit));
        if (!released)
        {
            _ = Assert.Throws<InvalidOperationException>(() => SerialEndpointOwnership.ConfirmPeerBoundary(endpoint, claim.Generation, true, audit));
            Assert.Equal(0, auditCalls); claim.RecordCloseTerminal(true);
        }
        var confirmation = SerialEndpointOwnership.ConfirmPeerBoundary(endpoint, claim.Generation, true, audit);
        Assert.Equal(claim.Generation, confirmation.FailedGeneration); Assert.Equal(1, auditCalls);
        Assert.Contains(confirmation, SerialEndpointOwnership.PeerBoundaryConfirmations);
        SerialEndpointOwnership.Acquire(endpoint).RecordCloseTerminal(true);
    }

    [Fact]
    public async Task Audit_failure_retains_the_tombstone_and_held_audit_does_not_block_independent_endpoints()
    {
        var endpoint = Endpoint(); var claim = SerialEndpointOwnership.Acquire(endpoint); claim.MarkUncertain(); claim.RecordCloseTerminal(true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var finish = new ManualResetEventSlim(); var failure = new IOException("audit unavailable");
        var audit = new Audit(unusedReceipt =>
        {
            entered.SetResult(); Assert.True(finish.Wait(TimeSpan.FromSeconds(5)));
            _ = Assert.Throws<InvalidOperationException>(() => SerialEndpointOwnership.ConfirmPeerBoundary(endpoint, claim.Generation, true, new Audit(unusedReceipt => { })));
            throw failure;
        });
        var confirming = Task.Run(() => SerialEndpointOwnership.ConfirmPeerBoundary(endpoint, claim.Generation, true, audit));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            SerialEndpointOwnership.Acquire(Endpoint()).RecordCloseTerminal(true);
            _ = Assert.Throws<InvalidOperationException>(() => SerialEndpointOwnership.Acquire(endpoint));
        }
        finally { finish.Set(); }
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(async () => { _ = await confirming; }));
        _ = Assert.Throws<InvalidOperationException>(() => SerialEndpointOwnership.Acquire(endpoint));
        _ = SerialEndpointOwnership.ConfirmPeerBoundary(endpoint, claim.Generation, true, new Audit(unusedReceipt => { }));
        SerialEndpointOwnership.Acquire(endpoint).RecordCloseTerminal(true);
    }

    [Fact]
    public void File_audit_appends_canonical_utc_assertions_and_rejects_incomplete_receipts()
    {
        using var data = new TempDataDirectory(); var path = Path.Combine(data.Path, "station-audit.tsv");
        _ = Assert.Throws<ArgumentException>(() => new SerialBoundaryFileAudit("relative.tsv"));
        var audit = new SerialBoundaryFileAudit(path);
        var receipt = new SerialPeerBoundaryConfirmation(Guid.NewGuid(), Endpoint(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        audit.Record(receipt); audit.Record(receipt with { ConfirmationId = Guid.NewGuid() });
        var lines = File.ReadAllLines(path); Assert.Equal(2, lines.Length);
        var fields = lines[0].Split('\t'); Assert.Equal(5, fields.Length);
        Assert.Equal("SerialPeerBoundaryHostAssertion", fields[0]); Assert.Equal(receipt.ConfirmationId.ToString("D"), fields[1]);
        Assert.Equal(receipt.Endpoint, fields[2]); Assert.Equal(receipt.FailedGeneration.ToString("D"), fields[3]);
        Assert.Equal(receipt.HostConfirmedAtUtc, DateTimeOffset.Parse(fields[4], System.Globalization.CultureInfo.InvariantCulture));
        _ = Assert.Throws<ArgumentException>(() => audit.Record(receipt with { ConfirmationId = Guid.Empty }));
        _ = Assert.Throws<ArgumentException>(() => audit.Record(receipt with { FailedGeneration = Guid.Empty }));
        _ = Assert.Throws<ArgumentException>(() => audit.Record(receipt with { Endpoint = receipt.Endpoint.ToLowerInvariant() }));
        _ = Assert.Throws<ArgumentException>(() => audit.Record(receipt with { HostConfirmedAtUtc = receipt.HostConfirmedAtUtc.ToOffset(TimeSpan.FromHours(1)) }));
        Assert.Equal(lines, File.ReadAllLines(path));
    }
}
