using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.StationHealth;
using HardwareTest.Core.Time;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Hardware;

public sealed class ElectricalDutyTests
{
    private const string Plan = "0000000000000000000000000000000000000000000000000000000000000000";
    private static readonly ElectricalAction Power = new("GPIB0::2::INSTR", "test.supply", "psu-off", "Verify the output with independent test equipment.");
    private static readonly ElectricalAction Route = new("GPIB0::3::INSTR", "test.matrix", "matrix-open", "Verify that the circuit is disconnected.");
    private static ElectricalDuty Commit(RestorationAttempt owner)
        => owner.RequireShutdown("run-345", Plan, [Power, Route], DateTimeOffset.UnixEpoch);

    private static string Marker(string station)
        => Assert.Single(Directory.GetFiles(Path.Combine(station, "physical-restoration"), "*.duty"));

    [Fact]
    public void Lost_attempt_blocks_another_admission_even_after_physical_clearance()
    {
        using var temp = new TempDataDirectory();
        using var active = RestorationAttempt.Admit(temp.Path)!;
        var duty = Commit(active);
        var first = File.ReadAllBytes(Marker(temp.Path));
        Assert.Equal(duty.AttemptId, Commit(active).AttemptId);
        Assert.Equal([Power, Route], duty.Actions);
        _ = Assert.Throws<InvalidDataException>(() => active.RequireShutdown("different-run", Plan, [Power], DateTimeOffset.UnixEpoch));
        var physical = active.Register("run-345", Guid.NewGuid(), "unplug", "prompt", "Reconnect cable.", DateTimeOffset.UtcNow);
        Assert.Equal(duty.AttemptId, physical.AttemptId);
        Assert.Equal(physical, active.Confirm(physical));
        _ = Assert.Throws<IOException>(() => new RestorationAttempt.RecoveryLease(temp.Path));
        active.Dispose();
        _ = Assert.Throws<ObjectDisposedException>(() => Commit(active));
        Assert.Equal(physical, Assert.Single(RestorationRecovery.ReadyForClearance(temp.Path)));
        using (var clearing = new RestorationAttempt.RecoveryLease(temp.Path))
            clearing.Clear(physical, [42], Guid.NewGuid());
        Assert.Empty(RestorationRecovery.Inspect(temp.Path));
        Assert.Equal(first, File.ReadAllBytes(Marker(temp.Path)));
        var blocked = Assert.Throws<InvalidOperationException>(() => RestorationAttempt.Admit(temp.Path));
        Assert.Contains("Electrical shutdown", blocked.Message);
        Assert.Equal(duty.AttemptId, RestorationAttempt.InspectElectrical(temp.Path)!.AttemptId);
    }

    [Theory]
    [InlineData("damage")]
    [InlineData("move")]
    [InlineData("copy")]
    [InlineData("partial")]
    [InlineData("oversize")]
    public void Ambiguous_or_torn_duty_remains_blocking(string fault)
    {
        using var station = new TempDataDirectory();
        using var other = new TempDataDirectory();
        using (var active = RestorationAttempt.Admit(station.Path)!) _ = Commit(active);
        var path = Marker(station.Path);
        var target = station.Path;
        switch (fault)
        {
            case "damage": File.AppendAllText(path, " "); break;
            case "move":
                target = other.Path;
                var directory = Directory.CreateDirectory(Path.Combine(target, "physical-restoration"));
                File.Copy(path, Path.Combine(directory.FullName, Path.GetFileName(path)));
                break;
            case "copy": File.Copy(path, path + ".bak"); break;
            case "partial": File.Move(path, path + ".pending-" + Guid.NewGuid().ToString("N")); break;
            case "oversize": File.WriteAllBytes(path, new byte[(128 * 1024) + 1]); break;
        }
        _ = Assert.Throws<InvalidDataException>(() => RestorationAttempt.Admit(target));
        _ = Assert.Throws<InvalidDataException>(() => RestorationAttempt.InspectElectrical(target));
    }

    [Fact]
    public void Invalid_or_repeated_actions_cannot_create_a_duty()
    {
        using var station = new TempDataDirectory();
        void Check(params ElectricalAction[] actions)
        {
            using var active = RestorationAttempt.Admit(station.Path)!;
            _ = Assert.Throws<InvalidDataException>(() => active.RequireShutdown("run", Plan, actions, DateTimeOffset.UtcNow));
            _ = Assert.Throws<InvalidOperationException>(() => Commit(active));
        }
        Check();
        Check(Power, Power);
        Check(Power, Route with { ActionId = Power.ActionId.ToUpperInvariant() });
        Check(Power with { Endpoint = "invalid\nseparator" });
        Check(Power with { Verification = "" });
        Check([.. Enumerable.Repeat(Power, 65)]);
        Assert.Null(RestorationAttempt.InspectElectrical(station.Path));
    }

    [Fact]
    public void Only_current_owner_with_every_verification_can_release_and_leave_audit_evidence()
    {
        using var station = new TempDataDirectory();
        using var active = RestorationAttempt.Admit(station.Path)!;
        var duty = Commit(active);
        active.RecordShutdown(Route.ActionId, true, "Open contacts.", DateTimeOffset.UtcNow);
        Assert.Equal(Route.ActionId, Assert.Single(RestorationAttempt.Inspection(station.Path)!.Observations).ActionId);
        active.RecordShutdown(Power.ActionId, true, "Output off.", DateTimeOffset.UtcNow);
        active.ReleaseVerifiedShutdown();
        active.ReleaseVerifiedShutdown();
        Assert.Null(RestorationAttempt.InspectElectrical(station.Path));
        _ = Assert.Throws<InvalidOperationException>(() => Commit(active));
        var bytes = File.ReadAllText(Path.Combine(station.Path, "electrical-shutdown-audit", duty.AttemptId.ToString("N") + ".verified"));
        Assert.Contains("Output off.", bytes);
        Assert.Contains("Open contacts.", bytes);
        Assert.Contains(duty.Station, bytes);
        _ = Assert.Throws<IOException>(() => RestorationAttempt.Admit(station.Path));
        active.Dispose();
        using var next = RestorationAttempt.Admit(station.Path);
        Assert.NotNull(next);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("negative")]
    [InlineData("repeat")]
    [InlineData("damage")]
    [InlineData("unwritable")]
    [InlineData("old-observation")]
    [InlineData("conflicting-manifest")]
    [InlineData("invalid-manifest")]
    public void Uncertain_shutdown_remains_fenced_and_keeps_the_other_independent_observation(string reason)
    {
        using var station = new TempDataDirectory();
        using var active = RestorationAttempt.Admit(station.Path)!;
        var duty = Commit(active);
        var root = Path.Combine(station.Path, "electrical-shutdown-audit");
        var folder = Path.Combine(root, duty.AttemptId.ToString("N"));
        if (reason != "missing") active.RecordShutdown(Power.ActionId, reason != "negative", "First result.", DateTimeOffset.UtcNow);
        if (reason == "repeat")
            _ = Assert.Throws<InvalidDataException>(() => active.RecordShutdown(Power.ActionId, true, "Revised result.", DateTimeOffset.UtcNow));
        active.RecordShutdown(Route.ActionId, true, "Route confirmed.", DateTimeOffset.UtcNow);
        Assert.Contains(RestorationAttempt.Inspection(station.Path)!.Observations, item => item.ActionId == Route.ActionId && item.Verified);
        if (reason == "conflicting-manifest")
            _ = Assert.Throws<InvalidDataException>(() => active.RequireShutdown("different-run", Plan, [Power], DateTimeOffset.UnixEpoch));
        if (reason == "invalid-manifest")
            _ = Assert.Throws<InvalidDataException>(() => active.RequireShutdown("run-345", Plan, [], DateTimeOffset.UnixEpoch));
        if (reason == "damage") File.AppendAllText(Directory.GetFiles(folder).First(), " ");
        if (reason == "unwritable") _ = Directory.CreateDirectory(Path.Combine(root, duty.AttemptId.ToString("N") + ".verified"));
        if (reason == "old-observation")
        {
            using var sibling = new TempDataDirectory();
            using var other = RestorationAttempt.Admit(sibling.Path)!;
            var stale = Commit(other);
            other.RecordShutdown(Power.ActionId, true, "Stale output.", DateTimeOffset.UtcNow);
            var old = Assert.Single(Directory.GetFiles(Path.Combine(sibling.Path, "electrical-shutdown-audit", stale.AttemptId.ToString("N"))));
            File.Copy(old, Path.Combine(folder, Path.GetFileName(old)));
        }
        var error = Record.Exception(active.ReleaseVerifiedShutdown);
        Assert.True(error is InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException, error?.Message);
        active.Dispose();
        _ = Assert.Throws<InvalidOperationException>(() => RestorationAttempt.Admit(station.Path));
        Assert.Equal(duty.AttemptId, RestorationAttempt.InspectElectrical(station.Path)!.AttemptId);
    }

    [Fact]
    public void Interrupted_observation_preserves_completed_results_but_prevents_automatic_release()
    {
        using var station = new TempDataDirectory();
        using var active = RestorationAttempt.Admit(station.Path)!;
        var duty = Commit(active);
        active.RecordShutdown(Power.ActionId, true, "Power off.", DateTimeOffset.UtcNow);
        var folder = Path.Combine(station.Path, "electrical-shutdown-audit", duty.AttemptId.ToString("N"));
        var pending = Path.Combine(folder, $"{Plan}.observation.pending-{Guid.NewGuid():N}");
        File.WriteAllText(pending, "{");
        var incomplete = Assert.IsType<ElectricalInspection>(RestorationAttempt.Inspection(station.Path));
        Assert.True(incomplete.ObservationInterrupted);
        Assert.Equal(Power.ActionId, Assert.Single(incomplete.Observations).ActionId);
        active.RecordShutdown(Route.ActionId, true, "Route open.", DateTimeOffset.UtcNow);
        _ = Assert.Throws<InvalidOperationException>(active.ReleaseVerifiedShutdown);
        active.Dispose();
        _ = Assert.Throws<InvalidOperationException>(() => RestorationAttempt.Admit(station.Path));
        var next = Assert.IsType<ElectricalInspection>(ElectricalRecovery.ReadyForClearance(station.Path));
        Assert.Equal(duty.AttemptId, next.Duty.AttemptId);
        Assert.True(next.ObservationInterrupted);
        Assert.Equal(2, next.Observations.Count);
        Assert.Equal("{", File.ReadAllText(pending));
        File.Move(pending, pending + "-unexpected");
        _ = Assert.Throws<InvalidDataException>(() => ElectricalRecovery.ReadyForClearance(station.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Independent_inspection_requires_its_own_authority_and_invalidates_old_production_qualification(
        bool interruptedRemoval)
    {
        using var station = new TempDataDirectory();
        using var active = RestorationAttempt.Admit(station.Path)!;
        var duty = Commit(active);
        active.RecordShutdown(Route.ActionId, false, "Unconfirmed.", DateTimeOffset.UtcNow);
        var expected = RestorationAttempt.Inspection(station.Path)!;
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Electrical supervisor", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));
        var captures = 0;
        var badge = new SerialOwnershipTests.SupervisorBadge(certificate, key, () => captures++);
        var bench = new BenchOperationCoordinator();
        var recovery = new ElectricalRecovery(badge, bench, SystemClock.Instance, [fingerprint]);
        var refused = new ElectricalRecovery(badge, bench, SystemClock.Instance, [Plan]);
        const string reason = "Independently checked all outputs.";
        _ = await Assert.ThrowsAsync<IOException>(() => recovery.ClearAsync(station.Path, expected, true, reason, null));
        Assert.Equal(0, captures);
        active.Dispose();
        var health = new FileStationHealthStore(station.Path);
        var marker = health.PathFor("bench") + ".qualification";
        var training = (FileStationHealthStore)health.Training;
        var unrelated = Path.Combine(Path.GetDirectoryName(marker)!, "manual.qualification");
        File.WriteAllText(unrelated, "inspection notes");
        await health.WriteAsync(new StationHealthRecord { ProfileId = "bench", RunId = "prior" });
        await health.WriteAsync(new StationHealthRecord { ProfileId = "../different", RunId = "encoded" });
        await training.WriteAsync(new StationHealthRecord { ProfileId = "bench", RunId = "exercise" });
        Assert.Equal("prior", health.ReadForAdmission("bench")?.RunId);
        Assert.Equal("encoded", health.ReadForAdmission("../different")?.RunId);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.ClearAsync(station.Path, expected, false, reason, null));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.ClearAsync(station.Path, expected, true, "", null));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.ClearAsync(station.Path, expected with { Observations = [] }, true, reason, null));
        Assert.Equal(0, captures);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => refused.ClearAsync(station.Path, expected, true, reason, null));
        Assert.Equal(1, captures);
        Assert.Equal(32, new FileInfo(marker).Length);
        _ = Assert.Throws<InvalidOperationException>(() => RestorationAttempt.Admit(station.Path));
        if (interruptedRemoval)
        {
            // A power loss after the directory flush can leave this second name.
            var original = Marker(station.Path);
            var staged = Path.Combine(Path.GetDirectoryName(original)!,
                Path.GetFileName(original).Replace("electrical-v1-", "electrical-v1-retiring-", StringComparison.Ordinal));
            File.Move(original, staged);
            Assert.True(ElectricalRecovery.IsPending(station.Path));
            _ = Assert.Throws<InvalidOperationException>(() => RestorationAttempt.Admit(station.Path));
            Assert.Empty(RestorationAttempt.Inspect(station.Path));
            expected = Assert.IsType<ElectricalInspection>(ElectricalRecovery.ReadyForClearance(station.Path));
            Assert.Equal(duty.AttemptId, expected.Duty.AttemptId);
            Assert.Equal("Unconfirmed.", Assert.Single(expected.Observations).Detail);
        }
        await recovery.ClearAsync(station.Path, expected, true, reason, null);
        Assert.Null(ElectricalRecovery.ReadyForClearance(station.Path));
        Assert.Null(health.ReadForAdmission("bench"));
        Assert.Null(health.ReadForAdmission("../different"));
        Assert.Equal("prior", health.TryRead("bench")?.RunId);
        Assert.Equal("encoded", health.TryRead("../different")?.RunId);
        Assert.Equal("exercise", training.ReadForAdmission("bench")?.RunId);
        Assert.Equal("inspection notes", File.ReadAllText(unrelated));
        await health.WriteAsync(new StationHealthRecord { ProfileId = "bench", RunId = "requalified" });
        Assert.Equal("requalified", health.ReadForAdmission("bench")?.RunId);
        Assert.Null(health.ReadForAdmission("../different"));
        var receipt = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(station.Path, "electrical-shutdown-audit"), "*.receipt")));
        Assert.Contains(reason, receipt);
        Assert.Contains(duty.AttemptId.ToString("D"), receipt);
        Assert.Contains(fingerprint, receipt);
        Assert.Contains("Unconfirmed.", receipt);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.ClearAsync(station.Path, expected, true, reason, null));
        Assert.Equal(2, captures);
        using var next = RestorationAttempt.Admit(station.Path)!;
        Assert.NotEqual(duty.AttemptId, Commit(next).AttemptId);
        next.Dispose();
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.ClearAsync(station.Path, expected, true, reason, null));
    }

    [Theory]
    [InlineData("changed-payload")]
    [InlineData("replayed-signature")]
    [InlineData("changed-checklist")]
    [InlineData("qualification-busy")]
    [InlineData("cancelled")]
    public async Task Signing_must_cover_the_current_challenge_and_clearance_must_finish_before_admission(string fault)
    {
        using var station = new TempDataDirectory();
        using (var active = RestorationAttempt.Admit(station.Path)!)
        {
            _ = Commit(active);
            active.RecordShutdown(Route.ActionId, false, "No confirmation.", DateTimeOffset.UtcNow);
        }
        var expected = ElectricalRecovery.ReadyForClearance(station.Path)!;
        var path = Marker(station.Path);
        var original = File.ReadAllBytes(path);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Test supervisor", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var cancel = new CancellationTokenSource();
        var badge = new TestBadge(certificate, key, payload =>
        {
            if (fault == "changed-payload") payload[0] ^= 1;
            if (fault == "cancelled") cancel.Cancel();
            if (fault == "changed-checklist")
            {
                var folder = Path.Combine(station.Path, "electrical-shutdown-audit", expected.Duty.AttemptId.ToString("N"));
                File.Delete(Assert.Single(Directory.GetFiles(folder)));
            }
        });
        var recovery = new ElectricalRecovery(badge, new BenchOperationCoordinator(), SystemClock.Instance,
            [Convert.ToHexStringLower(SHA256.HashData(certificate.RawData))]);
        var health = new FileStationHealthStore(station.Path);
        var marker = health.PathFor("bench") + ".qualification";
        File.WriteAllBytes(marker, new byte[32]);
        Task Clear()
        {
            return recovery.ClearAsync(station.Path, expected, true, "Checked every output.", null, cancel.Token);
        }

        if (fault == "replayed-signature")
        {
            using (File.Open(marker, FileMode.Open, FileAccess.Write, FileShare.None))
                _ = await Assert.ThrowsAsync<IOException>(Clear);
            badge.Replay = true;
        }

        using (fault == "qualification-busy" ? File.Open(marker, FileMode.Open, FileAccess.Write, FileShare.None) : null)
        {
            var failure = await Record.ExceptionAsync(Clear);
            if (fault == "cancelled") _ = Assert.IsAssignableFrom<OperationCanceledException>(failure);
            else if (fault == "qualification-busy") _ = Assert.IsType<IOException>(failure);
            else _ = Assert.IsType<InvalidOperationException>(failure);
        }

        Assert.Equal(original, File.ReadAllBytes(path));
        _ = Assert.Throws<InvalidOperationException>(() => RestorationAttempt.Admit(station.Path));
        Assert.Equal(32, new FileInfo(marker).Length);
    }

    private sealed class TestBadge(X509Certificate2 certificate, RSA key, Action<byte[]> onSign) : IOperatorCredentialBroker
    {
        private readonly SerialOwnershipTests.SupervisorBadge _real = new(certificate, key);
        private CredentialSignResult? _previous;
        public bool Replay { get; set; }
        public bool IsMock => false;
        public bool CanSign => true;
        public string SigningAlgorithm => _real.SigningAlgorithm;
        public string StatusText => _real.StatusText;
        public Task<CredentialCaptureResult> WaitForPresenceAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
            => _real.WaitForPresenceAsync(timeout, cancellationToken);
        public async Task<CredentialSignResult> TrySignPayloadAsync(byte[] payload, OperatorCredential credential,
            string? pin = null, CancellationToken cancellationToken = default)
        {
            onSign(payload);
            return Replay ? _previous! : _previous = await _real.TrySignPayloadAsync(payload, credential, pin, cancellationToken);
        }
    }
}
