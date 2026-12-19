using System.Diagnostics;
using System.IO.Compression;
using System.Xml.Linq;
using HardwareTest.Authoring;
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
        var bootstrap = new OpenTapHomeBootstrapper
        {
            ApproveDownloadedPackage = _ => true,
            DownloadPackage = (requirement, repository, _) =>
            {
                Assert.Equal("https://packages.example.test/feed", repository);
                requested.Add(requirement.Package);
                return Archive(requirement.Package, "1.2.0",
                    requirement.Package == "Required fixture" ? "Transitive fixture" : null);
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
        var bootstrap = new OpenTapHomeBootstrapper
        {
            ApproveDownloadedPackage = _ => true,
            DownloadPackage = (requirement, _, _) =>
            {
                if (failure == "network" || requirement.Package == "Missing transitive") throw new IOException("Repository unavailable");
                if (failure == "invalid-archive") return new MemoryStream("partial archive"u8.ToArray());
                return Archive(failure == "identity" ? "Wrong fixture" : requirement.Package,
                    failure == "version" ? "2.0.0" : "1.2.0", failure == "transitive" ? "Missing transitive" : null);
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
        var bootstrap = new OpenTapHomeBootstrapper
        {
            DownloadPackage = (_, _, _) => { contacted = true; return Stream.Null; },
            ApproveDownloadedPackage = _ => true
        };
        _ = Assert.Throws<AuthoringWorkspaceException>(() => bootstrap.Bootstrap(workspace, new() { HomeDirectory = Path.Combine(root, "selected"), Offline = true }));
        Assert.False(contacted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Machine_pin_is_required_before_the_first_zip_read_for_downloads(bool dependency)
    {
        using var direct = Archive("Required fixture", "1.2.0", "Transitive fixture");
        var path = Path.Combine(root, "approved.TapPackage");
        File.WriteAllBytes(path, direct.ToArray());
        var policy = AuthoringMachinePolicyFixture.ForPackages(root, (path, "Required fixture", "1.2.0")).ApprovalPolicy;
        var inspections = 0;
        var home = Path.Combine(root, "pin-check");
        var bootstrap = new OpenTapHomeBootstrapper
        {
            ApprovalPolicy = policy,
            DownloadPackage = (requirement, _, _) => dependency && requirement.Package == "Required fixture"
                ? new MemoryStream(direct.ToArray()) : new MemoryStream("unapproved"u8.ToArray()),
            BeforeArchiveInspection = () => inspections++
        };
        var error = Assert.Throws<AuthoringWorkspaceException>(() => bootstrap.Bootstrap(RequiredWorkspace(),
            new() { HomeDirectory = home, Offline = false }));
        Assert.Contains("not approved by the protected machine policy", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(dependency ? 1 : 0, inspections);
        Assert.False(Directory.Exists(home));
    }

    [Fact]
    public void Unapproved_download_never_reaches_package_parser_or_selected_home()
    {
        var home = Path.Combine(root, "selected");
        _ = Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "marker.txt"), "prior home");
        var inspections = 0;
        var parsed = 0;
        var workspace = RequiredWorkspace();
        var bootstrap = new OpenTapHomeBootstrapper
        {
            DownloadPackage = (_, _, _) => Archive("Required fixture", "1.2.0"),
            ApproveDownloadedPackage = _ => false,
            BeforeArchiveInspection = () => inspections++,
            BeforeParseDownloadedPackage = _ => parsed++
        };

        _ = Assert.Throws<AuthoringWorkspaceException>(() => bootstrap.Bootstrap(workspace,
            new() { HomeDirectory = home, Offline = false }));

        Assert.Equal(0, inspections);
        Assert.Equal(0, parsed);
        Assert.Equal("prior home", File.ReadAllText(Path.Combine(home, "marker.txt")));
        Assert.Single(Directory.GetFiles(home, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Chunked_download_enforces_exact_and_one_over_compressed_limits_before_approval()
    {
        using var archive = Archive("Required fixture", "1.2.0");
        var bytes = archive.ToArray();
        var exactHome = Path.Combine(root, "exact");
        var exact = new OpenTapHomeBootstrapper
        {
            ArchiveLimits = AuthoringArchiveLimits.Default with { MaximumArchiveBytes = bytes.Length },
            DownloadPackage = (_, _, _) => new ChunkedStream(bytes, 7),
            ApproveDownloadedPackage = _ => true
        };
        var installed = exact.Bootstrap(RequiredWorkspace(), new() { HomeDirectory = exactHome, Offline = false });
        Assert.True(AuthoringEnvironmentAssessment.Packages(RequiredWorkspace().Manifest, installed).Single().Satisfied);

        var refusedHome = Path.Combine(root, "one-over");
        _ = Directory.CreateDirectory(refusedHome);
        File.WriteAllText(Path.Combine(refusedHome, "marker.txt"), "prior home");
        var approvals = 0;
        var parsed = 0;
        var oneOver = new OpenTapHomeBootstrapper
        {
            ArchiveLimits = AuthoringArchiveLimits.Default with { MaximumArchiveBytes = bytes.Length - 1 },
            DownloadPackage = (_, _, _) => new ChunkedStream(bytes, 7),
            ApproveDownloadedPackage = _ => { approvals++; return true; },
            BeforeParseDownloadedPackage = _ => parsed++
        };

        _ = Assert.Throws<AuthoringWorkspaceException>(() => oneOver.Bootstrap(RequiredWorkspace(),
            new() { HomeDirectory = refusedHome, Offline = false }));
        Assert.Equal(0, approvals);
        Assert.Equal(0, parsed);
        Assert.Equal(["marker.txt"], Directory.GetFiles(refusedHome, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
    }

    [Fact]
    public void Unapproved_transitive_dependency_never_reaches_its_parser_or_selected_home()
    {
        using var direct = Archive("Required fixture", "1.2.0", "Transitive fixture");
        using var transitive = Archive("Transitive fixture", "1.2.0");
        var directBytes = direct.ToArray();
        var transitiveBytes = transitive.ToArray();
        var home = Path.Combine(root, "unapproved-transitive");
        _ = Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "marker.txt"), "prior home");
        var inspections = 0;
        var parsed = new List<string>();
        var bootstrap = new OpenTapHomeBootstrapper
        {
            ArchiveLimits = AuthoringArchiveLimits.Default with
            { MaximumArchiveBytes = directBytes.Length + transitiveBytes.Length },
            DownloadPackage = (requirement, _, _) => new ChunkedStream(
                requirement.Package == "Required fixture" ? directBytes : transitiveBytes, 17),
            ApproveDownloadedPackage = approval => approval.Package != "Transitive fixture",
            BeforeArchiveInspection = () => inspections++,
            BeforeParseDownloadedPackage = approval => parsed.Add(approval.Package)
        };

        _ = Assert.Throws<AuthoringWorkspaceException>(() => bootstrap.Bootstrap(RequiredWorkspace(),
            new() { HomeDirectory = home, Offline = false }));

        Assert.Equal(1, inspections);
        Assert.Equal(["Required fixture"], parsed);
        Assert.Equal("prior home", File.ReadAllText(Path.Combine(home, "marker.txt")));
        Assert.Equal(["marker.txt"], Directory.GetFiles(home, "*", SearchOption.AllDirectories)
            .Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("compressed")]
    [InlineData("expanded")]
    [InlineData("entries")]
    public void Dependency_downloads_share_one_aggregate_archive_budget(string budget)
    {
        using var direct = Archive("Required fixture", "1.2.0", "Transitive fixture");
        using var transitive = Archive("Transitive fixture", "1.2.0");
        var directBytes = direct.ToArray();
        var transitiveBytes = transitive.ToArray();
        var directUsage = Usage(directBytes);
        var transitiveUsage = Usage(transitiveBytes);
        var home = Path.Combine(root, "aggregate");
        _ = Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "marker.txt"), "prior home");
        var parsed = new List<string>();
        var limits = budget switch
        {
            "compressed" => AuthoringArchiveLimits.Default with
            { MaximumArchiveBytes = directBytes.Length + transitiveBytes.Length - 1 },
            "expanded" => AuthoringArchiveLimits.Default with
            { MaximumExpandedBytes = directUsage.ExpandedBytes + transitiveUsage.ExpandedBytes - 1 },
            "entries" => AuthoringArchiveLimits.Default with
            { MaximumEntries = directUsage.Entries + transitiveUsage.Entries - 1 },
            _ => throw new ArgumentOutOfRangeException(nameof(budget))
        };
        var bootstrap = new OpenTapHomeBootstrapper
        {
            ArchiveLimits = limits,
            DownloadPackage = (requirement, _, _) => new ChunkedStream(
                requirement.Package == "Required fixture" ? directBytes : transitiveBytes, 11),
            ApproveDownloadedPackage = _ => true,
            BeforeParseDownloadedPackage = approval => parsed.Add(approval.Package)
        };

        _ = Assert.Throws<AuthoringWorkspaceException>(() => bootstrap.Bootstrap(RequiredWorkspace(),
            new() { HomeDirectory = home, Offline = false }));

        Assert.Equal(["Required fixture"], parsed);
        Assert.Equal(["marker.txt"], Directory.GetFiles(home, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
    }

    [Fact]
    public void Caller_cancellation_during_receipt_is_distinct_and_retry_can_succeed()
    {
        using var archive = Archive("Required fixture", "1.2.0");
        var bytes = archive.ToArray();
        var home = Path.Combine(root, "cancel-receipt");
        _ = Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "marker.txt"), "prior home");
        using var cancellation = new CancellationTokenSource();
        var cancelled = new OpenTapHomeBootstrapper
        {
            DownloadPackage = (_, _, _) => new CancelingStream(bytes, cancellation),
            ApproveDownloadedPackage = _ => true
        };

        _ = Assert.Throws<OperationCanceledException>(() => cancelled.Bootstrap(RequiredWorkspace(),
            new() { HomeDirectory = home, Offline = false, CancellationToken = cancellation.Token }));
        Assert.Equal(["marker.txt"], Directory.GetFiles(home, "*", SearchOption.AllDirectories).Select(Path.GetFileName));

        var retry = new OpenTapHomeBootstrapper
        {
            DownloadPackage = (_, _, _) => new ChunkedStream(bytes, 13),
            ApproveDownloadedPackage = _ => true
        };
        var installed = retry.Bootstrap(RequiredWorkspace(), new() { HomeDirectory = home, Offline = false });
        Assert.True(AuthoringEnvironmentAssessment.Packages(RequiredWorkspace().Manifest, installed).Single().Satisfied);
    }

    [Fact]
    public void Dependency_and_approval_share_the_deadline_and_never_publish_a_partial_home()
    {
        var home = Path.Combine(root, "closure");
        _ = Directory.CreateDirectory(home);
        var marker = Path.Combine(home, "original");
        File.WriteAllText(marker, "preserved");
        var tokens = new List<CancellationToken>();
        var bootstrap = new OpenTapHomeBootstrapper
        {
            DownloadDeadline = TimeSpan.FromSeconds(3),
            DownloadPackage = (requirement, _, token) =>
            {
                tokens.Add(token);
                return Archive(requirement.Package, "1.2.0", tokens.Count == 1 ? "Transitive fixture" : null);
            },
            ApproveDownloadedPackage = _ =>
            {
                if (tokens.Count == 2)
                    Assert.True(tokens[0].WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
                return true;
            },
        };
        var error = Assert.Throws<AuthoringWorkspaceException>(() => bootstrap.Bootstrap(RequiredWorkspace(),
            new() { HomeDirectory = home, Offline = false }));
        Assert.Equal(2, tokens.Count);
        Assert.Equal(tokens[0], tokens[1]);
        Assert.True(tokens[0].IsCancellationRequested);
        Assert.Contains("deadline", error.Message);
        Assert.Equal("preserved", File.ReadAllText(marker));
        Assert.Equal([marker], Directory.GetFiles(home, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Download_deadline_reports_timeout_without_publishing_partial_files()
    {
        var home = Path.Combine(root, "deadline");
        _ = Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "marker.txt"), "prior home");
        var bootstrap = new OpenTapHomeBootstrapper
        {
            DownloadDeadline = TimeSpan.FromMilliseconds(1),
            DownloadPackage = (_, _, token) =>
            {
                _ = token.WaitHandle.WaitOne();
                token.ThrowIfCancellationRequested();
                return Stream.Null;
            },
            ApproveDownloadedPackage = _ => true
        };

        var error = Assert.Throws<AuthoringWorkspaceException>(() => bootstrap.Bootstrap(RequiredWorkspace(),
            new() { HomeDirectory = home, Offline = false }));

        Assert.Contains("within two minutes", error.Message);
        Assert.Equal(["marker.txt"], Directory.GetFiles(home, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("http://packages.example.test")]
    [InlineData("https://user:password@packages.example.test")]
    [InlineData("https://packages.example.test/?token=secret")]
    [InlineData("file:///tmp/packages")]
    [InlineData("")]
    public void Invalid_repository_keeps_manual_fallback_available(string repository)
        => Assert.Contains("Manual download", Assert.Throws<AuthoringWorkspaceException>(() => AuthoringPackageDownloads.RepositoryUri(repository)).Message);

    private AuthoringWorkspace RequiredWorkspace() => new(root,
        new() { Dependencies = [new() { Package = "Required fixture", Version = "^1.0.0" }] }, []);

    internal static void WriteArchive(string path, string name, string version, string? dependency = null)
    {
        using var source = Archive(name, version, dependency);
        using var destination = File.Create(path);
        source.CopyTo(destination);
    }

    private static MemoryStream Archive(string name, string version, string? dependency = null)
    {
        XNamespace ns = "http://opentap.io/schemas/package";
        var payload = $"Packages/{name}/payload.txt";
        var metadata = new XElement(ns + "Package", new XAttribute("Name", name), new XAttribute("Version", version),
            new XAttribute("Architecture", "AnyCPU"), new XAttribute("OS", "Windows,Linux,MacOS"),
            new XElement(ns + "Files", new XElement(ns + "File", new XAttribute("Path", payload))),
            new XElement(ns + "Dependencies", dependency is null ? null : new XElement(ns + "Package", new XAttribute("Name", dependency), new XAttribute("Version", "^1.0.0"))));
        var stream = new MemoryStream();
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        using (var writer = new StreamWriter(archive.CreateEntry($"Packages/{name}/package.xml").Open())) writer.Write(metadata.ToString());
        using (var writer = new StreamWriter(archive.CreateEntry(payload).Open())) writer.Write(name + " payload");
        archive.Dispose();
        stream.Position = 0;
        return stream;
    }

    private static (long ExpandedBytes, int Entries) Usage(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        return (archive.Entries.Sum(entry => entry.Length), archive.Entries.Count);
    }

    private class ChunkedStream(byte[] bytes, int chunkSize) : Stream
    {
        private int offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => offset; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int destinationOffset, int count)
        {
            var length = Math.Min(Math.Min(count, chunkSize), bytes.Length - offset);
            if (length == 0) return 0;
            Array.Copy(bytes, offset, buffer, destinationOffset, length);
            offset += length;
            return length;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CancelingStream(byte[] bytes, CancellationTokenSource cancellation)
        : ChunkedStream(bytes, 7)
    {
        private bool cancelled;
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, count);
            if (read > 0 && !cancelled) { cancelled = true; cancellation.Cancel(); }
            return read;
        }
    }
}
