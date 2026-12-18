using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Time;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Hardware;

public sealed class PhysicalRestorationTests
{
    private static RestorationNotice Notice(RestorationAttempt owner, string prompt = "change")
        => owner.Register("run", new Guid("6904ffc7-76a8-4c35-96e9-e68be03b59e7"), "j9", prompt,
            "Remove J9 loopback and reconnect harness.", DateTimeOffset.UtcNow);

    [Fact]
    public void Receipt_is_bounded_idempotent_and_checked_before_and_after_the_handoff()
    {
        using var temp = new TempDataDirectory();
        using var owner = RestorationAttempt.Admit(temp.Path)!;
        var first = Notice(owner);
        Assert.Equal(first, Notice(owner));
        _ = Assert.Throws<InvalidDataException>(() => owner.Register("run", first.StepId, "different", "change", "Other", DateTimeOffset.UtcNow));
        _ = Assert.Throws<InvalidDataException>(() => owner.Register("run", first.StepId, "j9", "large", new string('a', 513), DateTimeOffset.UtcNow));
        _ = Assert.Throws<IOException>(() => RestorationAttempt.Admit(temp.Path));
        _ = Assert.Throws<IOException>(() => RestorationRecovery.ReadyForClearance(temp.Path));
        for (var i = 1; i < 32; i++) _ = Notice(owner, $"prompt-{i}");
        _ = Assert.Throws<InvalidOperationException>(() => Notice(owner, "overflow"));
        Assert.Equal(32, RestorationRecovery.Inspect(temp.Path).Count);
        var path = Directory.GetFiles(Path.Combine(temp.Path, "physical-restoration"), "*.json").First();
        File.WriteAllText(path, "{}");
        _ = Assert.Throws<InvalidDataException>(() => owner.Confirm(first));
        owner.Dispose();
        _ = Assert.Throws<InvalidDataException>(() => RestorationAttempt.Admit(temp.Path));
    }

    [Fact]
    public void A_damaged_record_cannot_hide_behind_a_temporary_suffix()
    {
        using var temp = new TempDataDirectory();
        using (var owner = RestorationAttempt.Admit(temp.Path)!) _ = Notice(owner);
        var path = Assert.Single(Directory.GetFiles(Path.Combine(temp.Path, "physical-restoration"), "*.json"));
        File.Move(path, path + ".pending-damaged");
        _ = Assert.Throws<InvalidDataException>(() => RestorationAttempt.Admit(temp.Path));
    }

    [Fact]
    public async Task A_second_operator_cannot_begin_signing_before_the_handoff_finishes()
    {
        using var temp = new TempDataDirectory();
        using var active = RestorationAttempt.Admit(temp.Path)!;
        var duty = Notice(active);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Other operator", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));
        var captures = 0;
        var badge = new SerialOwnershipTests.SupervisorBadge(certificate, key, () =>
        {
            captures++;
            active.Dispose();
        });
        var other = new RestorationRecovery(badge, new BenchOperationCoordinator(), SystemClock.Instance, [fingerprint], [], [], []);
        _ = await Assert.ThrowsAsync<IOException>(() => other.ClearAsync(temp.Path, duty, true, "Checked", null));
        Assert.Equal(0, captures);
        Assert.Equal(duty, Assert.Single(RestorationRecovery.Inspect(temp.Path)));
        active.Dispose();
        Assert.Equal(duty, Assert.Single(RestorationRecovery.ReadyForClearance(temp.Path)));
        var fresh = new SerialOwnershipTests.SupervisorBadge(certificate, key, () =>
        {
            _ = Assert.Throws<IOException>(() => RestorationRecovery.ReadyForClearance(temp.Path));
            captures++;
        });
        var approved = new RestorationRecovery(fresh, new BenchOperationCoordinator(), SystemClock.Instance, [fingerprint], [], [], []);
        await approved.ClearAsync(temp.Path, duty, true, "Checked afterwards", null);
        Assert.Equal(1, captures);
        Assert.Empty(RestorationRecovery.Inspect(temp.Path));
    }

    [Fact]
    public async Task A_pinned_supervisor_with_email_only_usage_cannot_retire_a_pending_action()
    {
        using var temp = new TempDataDirectory();
        RestorationNotice duty;
        using (var owner = RestorationAttempt.Admit(temp.Path)!) duty = Notice(owner);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Email supervisor", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.NonRepudiation, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.4")], false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));
        var recovery = new RestorationRecovery(new SerialOwnershipTests.SupervisorBadge(certificate, key),
            new BenchOperationCoordinator(), SystemClock.Instance, [fingerprint], [], [], []);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            recovery.ClearAsync(temp.Path, duty, true, "Verified", null));

        Assert.Contains("extended key usage", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(duty, Assert.Single(RestorationRecovery.ReadyForClearance(temp.Path)));
        _ = Assert.Throws<InvalidOperationException>(() => RestorationAttempt.Admit(temp.Path));
    }

    [Fact]
    public async Task Only_signed_matching_restoration_can_retire_a_pending_action()
    {
        using var temp = new TempDataDirectory();
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Restoration", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));
        var bench = new BenchOperationCoordinator();
        RestorationNotice duty;
        using (var owner = RestorationAttempt.Admit(temp.Path)!) duty = Notice(owner);
        var action = RestorationRecovery.ActionKey(duty);
        RestorationRecovery Policy(string[] supervisors, string[] operators, string[] routine, string[] waivers)
        {
            return new(new SerialOwnershipTests.SupervisorBadge(certificate, key), bench, SystemClock.Instance,
                        supervisors, operators, routine, waivers);
        }

        var missing = new CertificateRequest("CN=Missing usage", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var unqualified = missing.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var bad = new RestorationRecovery(new SerialOwnershipTests.SupervisorBadge(unqualified, key), bench, SystemClock.Instance,
            [Convert.ToHexStringLower(SHA256.HashData(unqualified.RawData))], [], [], []);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => bad.ClearAsync(temp.Path, duty, true, "Restored", null));
        Assert.Contains("Key Usage", error.Message);

        var standard = Policy([fingerprint], [], [], [action]);
        var denied = Policy([new string('0', 64)], [fingerprint], [], []);
        var routine = Policy([], [fingerprint], [action], [action]);
        Assert.True(standard.RequiresReason(duty));
        Assert.True(routine.RequiresReason(duty with { Instructions = "Changed" }));
        Assert.False(routine.RequiresReason(duty));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => standard.ClearAsync(temp.Path, duty, false, "checked", null));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => standard.ClearAsync(temp.Path, duty, true, "", null));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => denied.ClearAsync(temp.Path, duty, true, "checked", null));
        var mock = new RestorationRecovery(new MockOperatorCredentialBroker(), bench, SystemClock.Instance, [fingerprint], [], [], []);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => mock.ClearAsync(temp.Path, duty, true, "checked", null));
        Assert.True(bench.TryEnter(BenchOperation.Run, out var lease, out _));
        using (lease)
            _ = await Assert.ThrowsAsync<InvalidOperationException>(() => routine.ClearAsync(temp.Path, duty, true, "", null));
        var audit = Path.Combine(temp.Path, "physical-restoration-audit");
        File.WriteAllText(audit, "inaccessible");
        _ = await Assert.ThrowsAsync<IOException>(() => routine.ClearAsync(temp.Path, duty, true, "", null));
        Assert.Equal(duty, Assert.Single(RestorationRecovery.Inspect(temp.Path)));
        File.Delete(audit);
        await routine.ClearAsync(temp.Path, duty, true, "", null);
        var receipt = File.ReadAllText(Assert.Single(Directory.GetFiles(audit)));
        Assert.Contains(fingerprint, receipt, StringComparison.Ordinal);
        Assert.Contains("reason-required=False", receipt, StringComparison.Ordinal);
        Assert.Contains(duty.AttemptId.ToString("D"), receipt, StringComparison.Ordinal);
        RestorationNotice next;
        using (var owner = RestorationAttempt.Admit(temp.Path)!) next = Notice(owner);
        Assert.NotEqual(duty.AttemptId, next.AttemptId);
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => routine.ClearAsync(temp.Path, duty, true, "", null));
        Assert.Equal(next, Assert.Single(RestorationRecovery.Inspect(temp.Path)));
        await standard.ClearAsync(temp.Path, next, true, "Restored per WI-44", null);
        Assert.Empty(RestorationRecovery.Inspect(temp.Path));
        Assert.Equal(2, Directory.GetFiles(audit).Length);
    }
}
