using HardwareTest.Core.Hardware;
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
        var evidence = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(root.Path, "serial-claims"))));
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
