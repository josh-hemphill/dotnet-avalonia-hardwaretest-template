using System.Security.Cryptography;
using System.Text.Json;
using HardwareTest.MachinePolicy;
using HardwareTest.Authoring;

namespace HardwareTest.Authoring.Tests;

internal static class AuthoringMachinePolicyFixture
{
    internal const string FileName = "fixture-machine-policy.json";

    internal static OpenTapHomeBootstrapper ForPackages(string root,
        params (string Path, string Name, string Version)[] packages)
        => new() { ApprovalPolicy = Create(root, packages, home: null, developmentRoot: null, writeFixtureFile: false) };

    internal static OpenTapHomeBootstrapper ForLibrary(string root, string archive, string? version = null)
        => ForPackages(root, (archive, HardwareTest.OpenTap.Host.PublishedInstrumentComponents.PackageName,
            version ?? HardwareTest.OpenTap.Host.PublishedInstrumentComponents.BundledVersion));

    internal static MachinePolicySnapshot ApprovePackages(string root,
        params (string Path, string Name, string Version)[] packages)
        => Create(root, packages, home: null, developmentRoot: null, writeFixtureFile: true);

    internal static MachinePolicySnapshot ApproveHome(string root, string home,
        params (string Path, string Name, string Version)[] packages)
        => Create(root, packages, home, developmentRoot: null, writeFixtureFile: false);

    internal static MachinePolicySnapshot Development(string root, string developmentRoot)
        => Create(root, [], home: null, developmentRoot, writeFixtureFile: false);

    private static MachinePolicySnapshot Create(string root,
        IEnumerable<(string Path, string Name, string Version)> packages,
        string? home, string? developmentRoot, bool writeFixtureFile)
    {
        var installation = Path.Combine(root, "fixture-policy-installation");
        var production = developmentRoot is null;
        var policy = new MachinePolicyV1
        {
            SchemaVersion = 1,
            StationId = "authoring-fixture",
            StationMode = production ? MachinePolicyStore.ProductionMode : MachinePolicyStore.AuthoringDevelopmentMode,
            InstallationDirectory = installation,
            Backend = "fixture",
            ModulePath = Path.Combine(installation, "module.dll"),
            ModuleSha256 = new string('1', 64),
            ApprovedSigners = ["fixture-release"],
            PackagePins =
            [
                .. packages.Select(package => new MachinePackagePin
                {
                    Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(package.Path))),
                    Signer = "fixture-release",
                    Name = package.Name,
                    Version = package.Version,
                }),
            ],
            AuthoringPins = home is null ? [] :
            [
                new()
                {
                    ReleaseSha256 = new string('2', 64),
                    RuntimeIdentifier = "fixture-rid",
                    BuildHostSha256 = new string('3', 64),
                    ToolSha256 = new string('4', 64),
                    StageSha256 = new string('6', 64),
                    RuntimeSha256 = new string('5', 64),
                    HomeSha256 = MachinePolicyInventory.HashHome(home),
                    Signer = "fixture-release",
                },
            ],
            AuthoringDevelopment = developmentRoot is null ? null : new()
            {
                AllowUnsignedPackages = true,
                HomeRoot = Path.GetFullPath(developmentRoot),
            },
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(policy, MachinePolicyJsonContext.Default.MachinePolicyV1);
        if (writeFixtureFile) File.WriteAllBytes(Path.Combine(root, FileName), bytes);
        return MachinePolicyStore.ParseForTests(bytes, Path.Combine(root, FileName));
    }
}
