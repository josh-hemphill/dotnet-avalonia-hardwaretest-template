using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using HardwareTest.Authoring;
using HardwareTest.MachinePolicy;
using HardwareTest.OpenTap.Host;
using Xunit;

namespace HardwareTest.Authoring.Tests;

[Collection("AuthoringOpenTap")]
public sealed class AuthoringPackageDownloadTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "ht-download-tests-" + Guid.NewGuid().ToString("N"));
    public AuthoringPackageDownloadTests() => Directory.CreateDirectory(root);
    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public async Task Cold_process_can_create_the_real_repository_client_without_a_prior_plan_import()
    {
        var start = new ProcessStartInfo("dotnet")
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "HardwareTest.Authoring.ProcessFixture.dll"));
        start.ArgumentList.Add("--cold-package-repository");
        using var child = Process.Start(start)!;
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); } }
        var output = await stdout + await stderr;
        Assert.True(child.ExitCode == 0, output);
        Assert.Contains("cold-repository-client-ready", output);
    }

    [Fact]
    public void Preparation_downloads_required_and_transitive_packages_reuses_installed_and_skips_optional()
    {
        var manifest = new AuthoringManifest
        {
            Dependencies = [new() { Package = "Required fixture", Version = "^1.0.0" }],
            OptionalDependencies = [new() { Package = "Optional fixture", Version = "^1.0.0" }]
        };
        var workspace = new AuthoringWorkspace(root, manifest, []);
        var requested = new List<string>();
        var stages = new List<string>();
        var archives = new Dictionary<string, byte[]>
        {
            ["Required fixture"] = ArchiveBytes("Required fixture", "1.2.0", "Transitive fixture"),
            ["Transitive fixture"] = ArchiveBytes("Transitive fixture", "1.2.0"),
        };
        var bootstrap = new OpenTapHomeBootstrapper
        {
            ApprovalPolicy = PackagePolicy(archives.Select(item => (item.Value, item.Key, "1.2.0"))),
            DownloadPackage = (requirement, repository, output, token) =>
            {
                Assert.Equal("https://packages.example.test/feed", repository);
                token.ThrowIfCancellationRequested();
                requested.Add(requirement.Package);
                output.Write(archives[requirement.Package]);
            }
        };
        var options = new BootstrapOptions
        {
            HomeDirectory = Path.Combine(root, "selected"),
            Offline = false,
            PackageRepositoryUrl = "https://packages.example.test/feed",
            Progress = stages.Add
        };
        var home = bootstrap.Bootstrap(workspace, options);
        Assert.Equal(["Required fixture", "Transitive fixture"], requested);
        Assert.True(AuthoringEnvironmentAssessment.Packages(manifest, home).Single(p => !p.Optional).Satisfied);
        Assert.False(AuthoringEnvironmentAssessment.Packages(manifest, home).Single(p => p.Optional).Satisfied);
        Assert.Contains(stages, stage => stage.Contains("Downloading Required fixture"));
        Assert.Empty(Directory.GetDirectories(home.Root, ".package-download-*"));
        _ = bootstrap.Bootstrap(workspace, options);
        Assert.Equal(2, requested.Count);
    }

    [Theory]
    [InlineData("network")]
    [InlineData("identity")]
    [InlineData("version")]
    [InlineData("invalid-archive")]
    [InlineData("transitive")]
    public void Failed_download_preserves_selected_home_and_explains_manual_fallback(string failure)
    {
        var home = Path.Combine(root, "selected");
        _ = Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "marker.txt"), "preserved");
        var workspace = new AuthoringWorkspace(root, new() { Dependencies = [new() { Package = "Required fixture", Version = "^1.0.0" }] }, []);
        var downloadedName = failure == "identity" ? "Wrong fixture" : "Required fixture";
        var downloadedVersion = failure == "version" ? "2.0.0" : "1.2.0";
        var downloaded = failure is "network" or "invalid-archive" ? null
            : ArchiveBytes(downloadedName, downloadedVersion, failure == "transitive" ? "Missing transitive" : null);
        var approvals = downloaded is null
            ? Array.Empty<(byte[] Bytes, string Name, string Version)>()
            : [(downloaded, downloadedName, downloadedVersion)];
        var bootstrap = new OpenTapHomeBootstrapper
        {
            ApprovalPolicy = PackagePolicy(approvals),
            DownloadPackage = (requirement, _, output, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (failure == "network" || requirement.Package == "Missing transitive") throw new IOException("Repository unavailable");
                if (failure == "invalid-archive") { using var writer = new StreamWriter(output, new UTF8Encoding(false), 1024, leaveOpen: true); writer.Write("partial archive"); writer.Flush(); return; }
                output.Write(downloaded!);
            }
        };
        var error = Assert.Throws<AuthoringWorkspaceException>(() => bootstrap.Bootstrap(workspace, new() { HomeDirectory = home, Offline = false }));
        Assert.Contains("Import offline package", error.Message);
        if (failure is "identity" or "version") Assert.Contains("does not match", error.Message);
        if (failure is "network" or "transitive") Assert.Contains("Repository unavailable", error.Message);
        Assert.Equal(["marker.txt"], Directory.GetFiles(home, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
        Assert.Equal("preserved", File.ReadAllText(Path.Combine(home, "marker.txt")));
    }

    [Fact]
    public void Offline_preparation_never_contacts_the_repository()
    {
        var workspace = new AuthoringWorkspace(root, new() { Dependencies = [new() { Package = "Required fixture", Version = "^1.0.0" }] }, []);
        var contacted = false;
        var bootstrap = new OpenTapHomeBootstrapper { DownloadPackage = (_, _, _, _) => contacted = true };
        _ = Assert.Throws<AuthoringWorkspaceException>(() => bootstrap.Bootstrap(workspace, new() { HomeDirectory = Path.Combine(root, "selected"), Offline = true }));
        Assert.False(contacted);
    }

    [Fact]
    public void Streaming_and_aggregate_limits_reject_chunked_overflow()
    {
        using var stream = new AuthoringPackageDownloads.BoundedPackageStream(8, CancellationToken.None);
        stream.Write(new byte[4]);
        stream.Write(new byte[4]);
        _ = Assert.Throws<InvalidDataException>(() => stream.WriteByte(0));
        _ = Assert.Throws<InvalidDataException>(() => stream.SetLength(9));

        var budget = new ExecutablePackageReadBudget(7);
        _ = ExecutablePackageTrust.Capture(new MemoryStream(new byte[] { 1, 1, 1, 1 }), default, budget);
        _ = Assert.Throws<InvalidDataException>(() =>
            ExecutablePackageTrust.Capture(new MemoryStream(new byte[] { 2, 2, 2, 2 }), default, budget));

        var expanded = new ExecutablePackageReadBudget(7, maximumEntries: 2);
        expanded.ReserveExpanded(new string('A', 64), "first", 4);
        _ = Assert.Throws<InvalidDataException>(() => expanded.ReserveExpanded(new string('B', 64), "second", 4));

        var repeated = new ExecutablePackageReadBudget(8, maximumEntries: 1);
        var repeatedSnapshot = ExecutablePackageTrust.Capture(new MemoryStream(new byte[] { 3, 3, 3, 3 }), default, repeated);
        _ = ExecutablePackageTrust.Capture(new MemoryStream(repeatedSnapshot.Bytes), default, repeated);
        repeated.ReserveExpanded(repeatedSnapshot.Sha256, "payload", 4);
        repeated.ReserveExpanded(repeatedSnapshot.Sha256, "payload", 4);

        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        _ = Assert.Throws<OperationCanceledException>(() =>
            ExecutablePackageTrust.Capture(new MemoryStream(new byte[1]), canceled.Token));
    }

    [Theory]
    [InlineData("http://packages.example.test")]
    [InlineData("https://user:password@packages.example.test")]
    [InlineData("https://packages.example.test/?token=secret")]
    [InlineData("file:///tmp/packages")]
    [InlineData("")]
    public void Invalid_repository_keeps_manual_fallback_available(string repository)
        => Assert.Contains("Manual download", Assert.Throws<AuthoringWorkspaceException>(() => AuthoringPackageDownloads.RepositoryUri(repository)).Message);

    internal static void WriteArchive(string path, string name, string version, string? dependency = null)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        WriteArchive(output, name, version, dependency);
    }

    internal static void WriteArchive(Stream output, string name, string version, string? dependency = null)
    {
        XNamespace ns = "http://opentap.io/schemas/package";
        var payload = $"Packages/{name}/payload.txt";
        var metadata = new XElement(ns + "Package", new XAttribute("Name", name), new XAttribute("Version", version),
            new XAttribute("Architecture", "AnyCPU"), new XAttribute("OS", "Windows,Linux,MacOS"),
            new XElement(ns + "Files", new XElement(ns + "File", new XAttribute("Path", payload))),
            new XElement(ns + "Dependencies", dependency is null ? null : new XElement(ns + "Package", new XAttribute("Name", dependency), new XAttribute("Version", "^1.0.0"))));
        using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        using (var writer = new StreamWriter(archive.CreateEntry($"Packages/{name}/package.xml").Open())) writer.Write(metadata.ToString());
        using (var writer = new StreamWriter(archive.CreateEntry(payload).Open())) writer.Write(name + " payload");
    }

    private static byte[] ArchiveBytes(string name, string version, string? dependency = null)
    {
        using var output = new MemoryStream();
        WriteArchive(output, name, version, dependency);
        return output.ToArray();
    }

    private MachinePolicySnapshot PackagePolicy(IEnumerable<(byte[] Bytes, string Name, string Version)> packages)
    {
        var installation = Path.Combine(root, "policy-installation");
        var policy = new MachinePolicyV1
        {
            SchemaVersion = 1,
            StationId = "download-test",
            StationMode = MachinePolicyStore.ProductionMode,
            InstallationDirectory = installation,
            Backend = "fixture",
            ModulePath = Path.Combine(installation, "module.dll"),
            ModuleSha256 = new string('1', 64),
            ApprovedSigners = ["fixture-release"],
            PackagePins =
            [
                .. packages.Select(package => new MachinePackagePin
                {
                    Sha256 = Convert.ToHexString(SHA256.HashData(package.Bytes)),
                    Signer = "fixture-release",
                    Name = package.Name,
                    Version = package.Version,
                }),
            ],
        };
        return MachinePolicyStore.ParseForTests(
            JsonSerializer.SerializeToUtf8Bytes(policy, MachinePolicyJsonContext.Default.MachinePolicyV1));
    }
}
