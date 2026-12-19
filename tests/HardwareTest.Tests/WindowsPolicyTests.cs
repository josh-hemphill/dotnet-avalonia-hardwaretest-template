using HardwareTest.MachinePolicy;
using Xunit;
using static HardwareTest.MachinePolicy.WindowsAuthority;

namespace HardwareTest.Tests;

public sealed class WindowsPolicyTests
{
    private const string Ordinary = "S-1-5-32-545";
    private const string Admin = "S-1-5-32-544";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Existing_intermediate_must_be_protected_before_consuming_policy(bool signing)
    {
        var reader = signing ? Reader.SigningPolicy : Reader.PackagePolicy;
        var root = Path.GetPathRoot(Path.GetFullPath("."))!;
        var common = Path.Combine(root, "ProgramData");
        var intermediate = Path.Combine(common, "Fixture");
        var path = Path.Combine(intermediate, "HardwareTest", "policy.json");
        var reads = 0;
        var loads = 0;
        string Read(byte? writeFlags) => Inspect(path, reader, root, common, step =>
        {
            step.RequireOwner(step.Path == root ? Installer : Admin, protectedAcl: true);
            if (step.Path == root)
            {
                step.CheckGrant(Ordinary, 4, 0);
                step.CheckGrant(Ordinary, 0xe0010000, 8);
            }
            if (step.Path == common)
            {
                step.CheckGrant(Ordinary, 0x116, 0);
                step.CheckGrant(Ordinary, 0x10000000, 8);
            }
            if (step.Path == intermediate && writeFlags.HasValue)
                step.CheckGrant(Ordinary, 0x116, writeFlags.Value);
        }, () =>
        {
            reads++;
            return "approved";
        });

        Assert.Equal("approved", Read(null));
        Assert.Equal(1, reads);
        foreach (byte flags in new byte[] { 0, 0x10 }) // direct and inherited effective writes
        {
            reads = 0;
            var failure = Assert.Throws<InvalidDataException>(() =>
            {
                _ = Read(flags);
                loads++;
            });
            Assert.Contains(intermediate, failure.Message, StringComparison.Ordinal);
            Assert.Equal(0, reads);
            Assert.Equal(0, loads);
        }
    }

    [Fact]
    public void Exceptions_stop_before_the_parent_and_never_follow_a_substitute_folder()
    {
        var root = Path.GetPathRoot(Path.GetFullPath("."))!;
        var common = Path.Combine(root, "ProgramData");
        foreach (var reader in new[] { Reader.SigningPolicy, Reader.PackagePolicy, Reader.Binary })
        {
            foreach (var candidate in new[] { common, common + "2", Path.Combine(root, "Other", "ProgramData") })
            {
                var steps = new List<Step>();
                var path = Path.Combine(candidate, "Application", "file");
                Assert.True(Inspect(path, reader, root, common, steps.Add, () => true));
                Assert.Equal(Container.SystemRoot, steps[0].Kind);
                Assert.Equal(candidate == common ? Container.CommonData : Container.Strict, steps[^3].Kind);
                foreach (var step in steps.TakeLast(2))
                {
                    Assert.Equal(Container.Strict, step.Kind);
                    Assert.Throws<InvalidDataException>(() => step.CheckGrant(Ordinary, 4, 0));
                    Assert.Throws<InvalidDataException>(() => step.CheckGrant(Ordinary, 2, 8));
                    if (reader != Reader.Binary)
                        Assert.Throws<InvalidDataException>(() => step.RequireOwner(Admin, false));
                }
                Assert.Throws<InvalidDataException>(() => Inspect(Path.Combine(candidate, "file"), reader,
                    root, common, step =>
                    {
                        if (step.Path == candidate) step.CheckGrant(Ordinary, 4, 0);
                    }, () => true));
            }
        }
        Assert.Throws<InvalidDataException>(() => RequireKnownPath(""));
        Assert.Throws<InvalidDataException>(() => RequireKnownPath("ProgramData"));
    }

    [Fact]
    public void Neither_system_container_permits_takeover_or_deletion()
    {
        foreach (var kind in new[] { Container.SystemRoot, Container.CommonData, Container.Strict })
        {
            var step = new Step("directory", true, kind, false);
            Assert.Throws<InvalidDataException>(() => step.RequireOwner(Ordinary, true));
            if (kind != Container.SystemRoot)
                Assert.Throws<InvalidDataException>(() => step.RequireOwner(Installer, true));
            foreach (uint bit in new uint[] { 0x40, 0x10000, 0x40000, 0x80000, 0x10000000, 0x40000000 })
                Assert.Throws<InvalidDataException>(() => step.CheckGrant(Ordinary, bit, 0));
            if (kind != Container.CommonData)
                Assert.Throws<InvalidDataException>(() => step.CheckGrant(Ordinary, 2, 0));
        }
    }

    [Fact]
    public void Hosted_release_reads_exact_protected_handle_and_refuses_unprotected_and_linked_files()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("WINDOWS_POLICY_FIXTURE") is not { } folder)
            return;
        foreach (var reader in new[] { Reader.SigningPolicy, Reader.PackagePolicy })
        {
            using var lease = OpenPath(Path.Combine(folder, "protected.txt"), reader);
            using var input = new StreamReader(lease.Content, leaveOpen: true);
            Assert.Equal("verified", input.ReadToEnd());
            lease.Revalidate();
            Assert.Throws<InvalidDataException>(() => OpenPath(Path.Combine(folder, "unprotected.txt"), reader));
            Assert.Throws<InvalidDataException>(() => OpenPath(Path.Combine(folder, "linked.txt"), reader));
        }
    }
}
