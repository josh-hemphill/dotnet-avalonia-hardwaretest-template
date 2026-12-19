using System.Security.Cryptography;
using System.Text.Json;
using HardwareTest.MachinePolicy;
using HardwareTest.OpenTap.Host;
using Xunit;

namespace HardwareTest.Tests;

public sealed class MachinePolicyTests
{
    [Fact]
    public void Editable_temporary_policy_path_is_rejected()
    {
        var root = Path.Combine(Path.GetTempPath(), "hardwaretest-policy-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "policy.json");
            File.WriteAllBytes(path, PolicyBytes([]));
            _ = Assert.Throws<InvalidDataException>(() => MachinePolicyStore.LoadRequired([path]));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Removing_a_package_pin_revokes_its_snapshot()
    {
        var package = "approved package"u8.ToArray();
        var digest = Convert.ToHexString(SHA256.HashData(package));
        var approved = MachinePolicyStore.ParseForTests(PolicyBytes(
            [new() { Sha256 = digest, Signer = "fixture-release", Name = "Approved", Version = "1.0.0" }]));
        var revoked = MachinePolicyStore.ParseForTests(PolicyBytes([]));

        Assert.Equal("Approved", approved.RequirePackage(digest).Name);
        _ = Assert.Throws<InvalidDataException>(() => revoked.RequirePackage(digest));
    }

    [Fact]
    public void Production_home_requires_the_exact_approved_inventory_after_a_development_label_is_removed()
    {
        var root = Path.Combine(Path.GetTempPath(), "hardwaretest-home-policy-" + Guid.NewGuid().ToString("N"));
        var home = Path.Combine(root, "home");
        _ = Directory.CreateDirectory(home);
        try
        {
            File.WriteAllText(Path.Combine(home, "approved.dll"), "approved executable bytes");
            var approval = AuthoringPin(home);
            var policy = MachinePolicyStore.ParseForTests(PolicyBytes([], [approval]));
            ExecutablePackageTrust.RequireProductionHome(home, policy);

            var label = Path.Combine(home, ExecutablePackageTrust.UnsignedDevelopmentMarker);
            File.WriteAllText(label, policy.Sha256);
            _ = Assert.Throws<InvalidDataException>(() => ExecutablePackageTrust.RequireProductionHome(home, policy));
            File.Delete(label);
            File.WriteAllText(Path.Combine(home, "injected.dll"), "unapproved executable bytes");
            _ = Assert.Throws<InvalidDataException>(() => ExecutablePackageTrust.RequireProductionHome(home, policy));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Production_authoring_binds_release_tools_runtime_and_home_to_one_policy_snapshot()
    {
        var root = Path.Combine(Path.GetTempPath(), "hardwaretest-authoring-policy-" + Guid.NewGuid().ToString("N"));
        var home = Path.Combine(root, "home");
        _ = Directory.CreateDirectory(home);
        try
        {
            var buildHost = Write("dotnet", "approved build host");
            var tool = Write("authoring", "approved authoring tool");
            var runtime = Write("tap.dll", "approved runtime");
            File.WriteAllText(Path.Combine(home, "OpenTap.dll"), "approved home");
            var approval = AuthoringPin(home) with
            {
                BuildHostSha256 = MachinePolicyInventory.HashFile(buildHost),
                ToolSha256 = MachinePolicyInventory.HashFile(tool),
                RuntimeSha256 = MachinePolicyInventory.HashFile(runtime),
                StageSha256 = MachinePolicyInventory.HashStage(Path.GetDirectoryName(runtime)!),
            };
            var policy = MachinePolicyStore.ParseForTests(PolicyBytes([], [approval]));

            _ = MachinePolicyAuthoring.Require(approval.ReleaseSha256, approval.RuntimeIdentifier,
                buildHost, tool, runtime, home, approvalPolicy: policy);
            File.WriteAllText(Path.Combine(home, "OpenTap.dll"), "changed home");
            _ = Assert.Throws<InvalidDataException>(() => MachinePolicyAuthoring.Require(
                approval.ReleaseSha256, approval.RuntimeIdentifier, buildHost, tool, runtime, home,
                approvalPolicy: policy));
        }
        finally { Directory.Delete(root, recursive: true); }

        string Write(string name, string contents)
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "stage")).FullName, name);
            File.WriteAllText(path, contents);
            return path;
        }
    }

    [Fact]
    public void Bootstrap_and_pack_transitions_require_each_exact_approved_stage()
    {
        var root = Path.Combine(Path.GetTempPath(), "hardwaretest-authoring-transition-" + Guid.NewGuid().ToString("N"));
        var baseline = Path.Combine(root, "uninstalled-home");
        var prepared = Path.Combine(root, "prepared-home");
        _ = Directory.CreateDirectory(root); _ = Directory.CreateDirectory(prepared);
        try
        {
            File.WriteAllText(Path.Combine(prepared, "OpenTap.dll"), "approved prepared home");
            var buildHost = Write("dotnet", "approved build host");
            var tool = Write("authoring", "approved authoring tool");
            var runtime = Write("tap.dll", "approved runtime");
            var release = new string('2', 64);
            var rid = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier;
            MachineAuthoringPin Pin(string home) => new()
            {
                ReleaseSha256 = release,
                RuntimeIdentifier = rid,
                BuildHostSha256 = MachinePolicyInventory.HashFile(buildHost),
                ToolSha256 = MachinePolicyInventory.HashFile(tool),
                RuntimeSha256 = MachinePolicyInventory.HashFile(runtime),
                StageSha256 = MachinePolicyInventory.HashStage(Path.GetDirectoryName(runtime)!),
                HomeSha256 = MachinePolicyInventory.HashHome(home),
                Signer = "fixture-release",
            };
            var policy = MachinePolicyStore.ParseForTests(PolicyBytes([], [Pin(baseline), Pin(prepared)]));

            // Bootstrap authorizes both the uninstalled baseline and its exact prepared destination.
            _ = MachinePolicyAuthoring.Require(release, rid, buildHost, tool, runtime, baseline, approvalPolicy: policy);
            _ = MachinePolicyAuthoring.Require(release, rid, buildHost, tool, runtime, prepared, approvalPolicy: policy);
            // Pack independently rechecks the same prepared home before and after package publication.
            _ = MachinePolicyAuthoring.Require(release, rid, buildHost, tool, runtime, prepared, approvalPolicy: policy);
            _ = MachinePolicyAuthoring.Require(release, rid, buildHost, tool, runtime, prepared, approvalPolicy: policy);

            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            _ = Assert.Throws<OperationCanceledException>(() => MachinePolicyAuthoring.Require(
                release, rid, buildHost, tool, runtime, prepared, canceled.Token, policy));
            _ = Assert.Throws<InvalidDataException>(() => MachinePolicyAuthoring.Require(
                new string('9', 64), rid, buildHost, tool, runtime, prepared, approvalPolicy: policy));
            _ = Assert.Throws<InvalidDataException>(() => MachinePolicyAuthoring.Require(
                release, "wrong-rid", buildHost, tool, runtime, prepared, approvalPolicy: policy));
            var dependency = Write("plugin.dll", "changed staged dependency");
            _ = Assert.Throws<InvalidDataException>(() => MachinePolicyAuthoring.Require(
                release, rid, buildHost, tool, runtime, prepared, approvalPolicy: policy));
            File.Delete(dependency);
            File.WriteAllText(runtime, "changed runtime");
            _ = Assert.Throws<InvalidDataException>(() => MachinePolicyAuthoring.Require(
                release, rid, buildHost, tool, runtime, prepared, approvalPolicy: policy));
            File.WriteAllText(runtime, "approved runtime");
            File.WriteAllText(Path.Combine(prepared, "injected.dll"), "changed home");
            _ = Assert.Throws<InvalidDataException>(() => MachinePolicyAuthoring.Require(
                release, rid, buildHost, tool, runtime, prepared, approvalPolicy: policy));
        }
        finally { Directory.Delete(root, recursive: true); }

        string Write(string name, string contents)
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "stage")).FullName, name);
            File.WriteAllText(path, contents);
            return path;
        }
    }

    private static MachineAuthoringPin AuthoringPin(string home) => new()
    {
        ReleaseSha256 = new string('2', 64),
        RuntimeIdentifier = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier,
        BuildHostSha256 = new string('3', 64),
        ToolSha256 = new string('4', 64),
        StageSha256 = new string('6', 64),
        RuntimeSha256 = new string('5', 64),
        HomeSha256 = MachinePolicyInventory.HashHome(home),
        Signer = "fixture-release",
    };

    private static byte[] PolicyBytes(MachinePackagePin[] pins, MachineAuthoringPin[]? authoringPins = null)
    {
        var installation = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "policy-installation"));
        var policy = new MachinePolicyV1
        {
            SchemaVersion = 1,
            StationId = "policy-test",
            StationMode = MachinePolicyStore.ProductionMode,
            InstallationDirectory = installation,
            Backend = "fixture",
            ModulePath = Path.Combine(installation, "module.dll"),
            ModuleSha256 = new string('1', 64),
            ApprovedSigners = ["fixture-release"],
            PackagePins = pins,
            AuthoringPins = authoringPins ?? [],
        };
        return JsonSerializer.SerializeToUtf8Bytes(policy, MachinePolicyJsonContext.Default.MachinePolicyV1);
    }
}
