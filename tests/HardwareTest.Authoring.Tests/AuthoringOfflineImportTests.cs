using System.IO.Compression;
using Xunit;

namespace HardwareTest.Authoring.Tests;

[Collection("AuthoringOpenTap")]
public sealed class AuthoringOfflineImportTests : IDisposable
{
    public void Dispose() => AuthoringBuildSnapshotTests.CleanupOwnedFixtures();
    private static AuthoringOperationCoordinator Coordinator() => new(AuthoringChildProcessRunner.ForExecutable(Path.Combine(AppContext.BaseDirectory, "HardwareTest.Authoring.ProcessFixture.dll")));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Gui_capture_is_opaque_and_child_checks_the_machine_pin_before_zip_inspection(bool approved)
    {
        var root = AuthoringBuildSnapshotTests.Workspace();
        var workspace = AuthoringWorkspaceLoader.Load(root);
        var archive = Path.Combine(root, "input.TapPackage");
        File.WriteAllBytes(archive, "opaque bytes"u8.ToArray());
        var policy = approved
            ? AuthoringMachinePolicyFixture.ForPackages(root, (archive, "Direct", "1.0.0")).ApprovalPolicy
            : AuthoringMachinePolicyFixture.ForPackages(root).ApprovalPolicy;
        var receipt = AuthoringPackageImport.CaptureOpaque(archive, Path.Combine(root, "capture.TapPackage"), default);
        var inspections = 0;
        var bootstrap = new OpenTapHomeBootstrapper
        {
            ApprovalPolicy = policy,
            BeforeArchiveInspection = () => inspections++
        };
        var home = Path.Combine(root, "isolated");
        void Import() => bootstrap.BootstrapOwned(workspace, new()
        {
            HomeDirectory = home, Offline = true, OfflinePackageSnapshot = receipt, OfflinePackagePath = receipt.Path
        });
        if (approved)
        {
            var invalid = Assert.Throws<AuthoringWorkspaceException>(Import);
            Assert.Contains("no ZIP directory", invalid.Message, StringComparison.Ordinal);
        }
        else
        {
            var denied = Assert.Throws<InvalidDataException>(Import);
            Assert.Contains("not approved by the protected machine policy", denied.Message, StringComparison.Ordinal);
        }
        Assert.Equal(approved ? 1 : 0, inspections);
        Assert.Empty(Directory.EnumerateFiles(home, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Import_uses_snapshot_owned_archive_and_preserves_installed_in_tree_version()
    {
        var root = AuthoringBuildSnapshotTests.Workspace(); var workspace = AuthoringWorkspaceLoader.Load(root);
        var home = AuthoringBuildSnapshotTests.Home(workspace);
        var archive = Path.Combine(root, "offline.TapPackage"); WriteArchive(archive, "HardwareTest Basic", "0.9.0");
        _ = AuthoringMachinePolicyFixture.ApprovePackages(root, (archive, "HardwareTest Basic", "0.9.0"));
        File.WriteAllText(Path.Combine(root, "fixture-wait"), "");
        using var coordinator = Coordinator();
        var operation = coordinator.RunAsync(AuthoringOperationKind.Bootstrap, root, home: home.Root, offlinePackagePath: archive);
        await Until(() => File.Exists(Path.Combine(root, "fixture-child.json")));
        File.Delete(archive); File.WriteAllText(archive, "source changed after immutable capture");
        File.WriteAllText(Path.Combine(root, "fixture-release"), "");
        var result = await operation;
        Assert.Equal(home.Root, result.Home);
        Assert.Equal("0.9.0", OpenTapHomeBootstrapper.ListInstalledPackages(home).Single(p => p.Name == "HardwareTest Basic").Version);
        Assert.Equal("snapshot payload", File.ReadAllText(Path.Combine(home.Root, "Packages", "HardwareTest Basic", "payload.txt")));
        Assert.False(Directory.Exists(Path.Combine(root, OpenTapHomeBootstrapper.DefaultHomeRelativePath)));
    }

    [Theory]
    [InlineData("compressed")]
    [InlineData("entries")]
    [InlineData("entry")]
    [InlineData("expanded")]
    [InlineData("ratio")]
    public void Import_rejects_each_archive_resource_budget_before_publication(string budget)
    {
        var root = AuthoringBuildSnapshotTests.Workspace(); var workspace = AuthoringWorkspaceLoader.Load(root);
        var home = AuthoringBuildSnapshotTests.Home(workspace); var before = Snapshot(home.Root);
        var archive = Path.Combine(root, "budget.TapPackage"); WriteArchive(archive, "Budget", "1.0.0");
        if (budget == "ratio")
        {
            using var zip = ZipFile.Open(archive, ZipArchiveMode.Update);
            using var output = zip.CreateEntry("compressible.bin", CompressionLevel.SmallestSize).Open();
            output.Write(new byte[4096]);
        }
        var limits = budget switch
        {
            "compressed" => AuthoringArchiveLimits.Default with { MaximumArchiveBytes = 1 },
            "entries" => AuthoringArchiveLimits.Default with { MaximumEntries = 1 },
            "entry" => AuthoringArchiveLimits.Default with { MaximumEntryBytes = 1 },
            "expanded" => AuthoringArchiveLimits.Default with { MaximumExpandedBytes = 1 },
            "ratio" => AuthoringArchiveLimits.Default with { MaximumCompressionRatio = 1 },
            _ => throw new ArgumentOutOfRangeException(nameof(budget))
        };
        var published = false;

        _ = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringPackageImport.Install(archive, home.Root,
            workspace.Manifest, (_, _, _) => published = true, limits));

        Assert.False(published);
        AssertSnapshot(before, home.Root);
    }

    [Fact]
    public void Import_rejects_excessive_archive_path_depth_before_publication()
    {
        var root = AuthoringBuildSnapshotTests.Workspace(); var workspace = AuthoringWorkspaceLoader.Load(root);
        var home = AuthoringBuildSnapshotTests.Home(workspace); var before = Snapshot(home.Root);
        var archivePath = Path.Combine(root, "deep.TapPackage");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("package.xml").Open()))
                writer.Write("<Package Name=\"Deep\" Version=\"1.0.0\"><Files><File Path=\"one/two/payload.txt\"/></Files></Package>");
            using var payload = new StreamWriter(archive.CreateEntry("one/two/payload.txt").Open());
            payload.Write("payload");
        }
        var published = false;
        var limits = AuthoringArchiveLimits.Default with { MaximumPathDepth = 2 };

        _ = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringPackageImport.Install(archivePath, home.Root,
            workspace.Manifest, (_, _, _) => published = true, limits));

        Assert.False(published);
        AssertSnapshot(before, home.Root);
    }

    [Fact]
    public void Import_honors_cancellation_before_archive_publication()
    {
        var root = AuthoringBuildSnapshotTests.Workspace(); var workspace = AuthoringWorkspaceLoader.Load(root);
        var home = AuthoringBuildSnapshotTests.Home(workspace); var before = Snapshot(home.Root);
        var archive = Path.Combine(root, "cancel.TapPackage"); WriteArchive(archive, "Cancel", "1.0.0");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        var published = false;

        _ = Assert.Throws<OperationCanceledException>(() => AuthoringPackageImport.Install(archive, home.Root,
            workspace.Manifest, (_, _, _) => published = true, AuthoringArchiveLimits.Default, cancelled.Token));

        Assert.False(published);
        AssertSnapshot(before, home.Root);
    }

    [Fact]
    public async Task Cancellation_during_child_extraction_cleans_staging_and_allows_retry()
    {
        var root = AuthoringBuildSnapshotTests.Workspace();
        var workspace = AuthoringWorkspaceLoader.Load(root);
        var home = AuthoringBuildSnapshotTests.Home(workspace);
        var before = Snapshot(home.Root);
        var archive = Path.Combine(root, "cancel-during-extraction.TapPackage");
        WriteArchive(archive, "Cancelled Fixture", "1.0.0");
        _ = AuthoringMachinePolicyFixture.ApprovePackages(root, (archive, "Cancelled Fixture", "1.0.0"));
        File.WriteAllText(Path.Combine(root, "fixture-extraction-wait"), "");
        using var coordinator = Coordinator();

        var operation = coordinator.RunAsync(AuthoringOperationKind.Bootstrap, root,
            home: home.Root, offlinePackagePath: archive);
        var reached = Path.Combine(root, "fixture-extracting");
        await Until(() => File.Exists(reached));
        var extractionRoot = File.ReadAllText(reached);
        var operationRoot = File.ReadAllLines(Path.Combine(root, "fixture-child.json"))[1];
        coordinator.Cancel();

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        AssertSnapshot(before, home.Root);
        Assert.False(Directory.Exists(extractionRoot));
        Assert.False(Directory.Exists(operationRoot));

        File.Delete(Path.Combine(root, "fixture-extraction-wait"));
        File.Delete(reached);
        var retry = await coordinator.RunAsync(AuthoringOperationKind.Bootstrap, root,
            home: home.Root, offlinePackagePath: archive);
        Assert.Equal(home.Root, retry.Home);
        Assert.Equal("snapshot payload", File.ReadAllText(Path.Combine(home.Root,
            "Packages", "Cancelled Fixture", "payload.txt")));
    }

    [Theory]
    [InlineData("compressed")]
    [InlineData("entries")]
    [InlineData("depth")]
    [InlineData("entry")]
    [InlineData("expanded")]
    [InlineData("ratio")]
    public void Import_accepts_each_exact_archive_limit_and_rejects_one_over(string budget)
    {
        var root = AuthoringBuildSnapshotTests.Workspace();
        var workspace = AuthoringWorkspaceLoader.Load(root);
        var archivePath = Path.Combine(root, "exact-limit.TapPackage");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("package.xml").Open()))
                writer.Write("<Package Name=\"Exact\" Version=\"1.0.0\"><Files><File Path=\"one/two/payload.bin\"/></Files></Package>");
            using var payload = archive.CreateEntry("one/two/payload.bin", CompressionLevel.SmallestSize).Open();
            payload.Write(new byte[4096]);
        }
        long expanded;
        long maximumEntry;
        long ratio;
        int entries;
        int depth;
        using (var archive = ZipFile.OpenRead(archivePath))
        {
            entries = archive.Entries.Count;
            expanded = archive.Entries.Sum(entry => entry.Length);
            maximumEntry = archive.Entries.Max(entry => entry.Length);
            depth = archive.Entries.Max(entry => entry.FullName.TrimEnd('/').Split('/').Length);
            ratio = archive.Entries.Where(entry => entry.Length > 0)
                .Max(entry => (entry.Length + Math.Max(1, entry.CompressedLength) - 1) / Math.Max(1, entry.CompressedLength));
        }
        var length = new FileInfo(archivePath).Length;
        var exact = AuthoringArchiveLimits.Default with
        {
            MaximumArchiveBytes = budget == "compressed" ? length : AuthoringArchiveLimits.Default.MaximumArchiveBytes,
            MaximumEntries = budget == "entries" ? entries : AuthoringArchiveLimits.Default.MaximumEntries,
            MaximumPathDepth = budget == "depth" ? depth : AuthoringArchiveLimits.Default.MaximumPathDepth,
            MaximumEntryBytes = budget == "entry" ? maximumEntry : AuthoringArchiveLimits.Default.MaximumEntryBytes,
            MaximumExpandedBytes = budget == "expanded" ? expanded : AuthoringArchiveLimits.Default.MaximumExpandedBytes,
            MaximumCompressionRatio = budget == "ratio" ? ratio : AuthoringArchiveLimits.Default.MaximumCompressionRatio
        };
        var published = false;
        AuthoringPackageImport.Install(archivePath, Path.Combine(root, "accepted"), workspace.Manifest,
            (_, _, _) => published = true, exact);
        Assert.True(published);

        var oneOver = budget switch
        {
            "compressed" => exact with { MaximumArchiveBytes = exact.MaximumArchiveBytes - 1 },
            "entries" => exact with { MaximumEntries = exact.MaximumEntries - 1 },
            "depth" => exact with { MaximumPathDepth = exact.MaximumPathDepth - 1 },
            "entry" => exact with { MaximumEntryBytes = exact.MaximumEntryBytes - 1 },
            "expanded" => exact with { MaximumExpandedBytes = exact.MaximumExpandedBytes - 1 },
            "ratio" => exact with { MaximumCompressionRatio = exact.MaximumCompressionRatio - 1 },
            _ => throw new ArgumentOutOfRangeException(nameof(budget))
        };
        published = false;
        _ = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringPackageImport.Install(archivePath,
            Path.Combine(root, "refused"), workspace.Manifest, (_, _, _) => published = true, oneOver));
        Assert.False(published);
    }

    [Fact]
    public void Truncated_archive_is_removed_before_package_parsing_or_publication()
    {
        var root = AuthoringBuildSnapshotTests.Workspace();
        var workspace = AuthoringWorkspaceLoader.Load(root);
        var archive = Path.Combine(root, "truncated.TapPackage");
        WriteArchive(archive, "Truncated", "1.0.0");
        var bytes = File.ReadAllBytes(archive);
        File.WriteAllBytes(archive, bytes[..^8]);
        var published = false;

        _ = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringPackageImport.Install(archive,
            Path.Combine(root, "selected"), workspace.Manifest, (_, _, _) => published = true));

        Assert.False(published);
        Assert.False(Directory.Exists(Path.Combine(root, "selected")));
    }

    [Fact]
    public void Archive_capture_preserves_an_existing_first_writer()
    {
        var root = AuthoringBuildSnapshotTests.Workspace();
        var archive = Path.Combine(root, "incoming.TapPackage");
        var destination = Path.Combine(root, "captured.TapPackage");
        WriteArchive(archive, "Incoming", "1.0.0");
        File.WriteAllText(destination, "first writer owns this path");

        _ = Assert.Throws<IOException>(() => AuthoringPackageImport.CaptureArchive(
            archive, destination, default));

        Assert.Equal("first writer owns this path", File.ReadAllText(destination));
    }

    [Fact]
    public void Changed_captured_snapshot_is_refused_before_direct_package_parsing()
    {
        var root = AuthoringBuildSnapshotTests.Workspace();
        var workspace = AuthoringWorkspaceLoader.Load(root);
        var archive = Path.Combine(root, "direct.TapPackage");
        var snapshotPath = Path.Combine(root, "captured.TapPackage");
        WriteArchive(archive, "Direct", "1.0.0");
        var snapshot = AuthoringPackageImport.CaptureArchive(archive, snapshotPath, default);
        File.AppendAllText(snapshotPath, "changed after approval");
        var parsed = 0;

        _ = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringPackageImport.Install(snapshot,
            Path.Combine(root, "selected"), workspace.Manifest, (_, _, _) => { },
            beforeParse: _ => parsed++));

        Assert.Equal(0, parsed);
        Assert.False(Directory.Exists(Path.Combine(root, "selected")));
    }

    [Theory]
    [InlineData("wrong-version")]
    [InlineData("package-name-escape")]
    [InlineData("entry-escape")]
    [InlineData("missing-payload")]
    public async Task Failed_import_preserves_every_selected_home_byte_and_cannot_escape(string invalid)
    {
        var root = AuthoringBuildSnapshotTests.Workspace(); var workspace = AuthoringWorkspaceLoader.Load(root);
        var home = AuthoringBuildSnapshotTests.Home(workspace);
        workspace.Manifest.Dependencies.Add(new() { Package = "Offline Fixture", Version = "^1.2.0" });
        AuthoringWorkspaceLoader.SaveManifest(root, workspace.Manifest);
        var before = Snapshot(home.Root);
        var archive = Path.Combine(root, "offline.TapPackage");
        WriteArchive(archive, invalid == "package-name-escape" ? "../escaped" : "Offline Fixture",
            invalid == "wrong-version" ? "2.0.0" : "1.3.0", invalid == "entry-escape" ? "../escaped.txt" : invalid == "missing-payload" ? "other.txt" : "payload.txt");
        _ = AuthoringMachinePolicyFixture.ApprovePackages(root, (archive,
            invalid == "package-name-escape" ? "../escaped" : "Offline Fixture",
            invalid == "wrong-version" ? "2.0.0" : "1.3.0"));
        using var coordinator = Coordinator();
        _ = await Assert.ThrowsAsync<AuthoringWorkspaceException>(() => coordinator.RunAsync(AuthoringOperationKind.Bootstrap, root, home: home.Root, offlinePackagePath: archive));
        AssertSnapshot(before, home.Root);
        Assert.False(Directory.Exists(Path.Combine(home.Root, "escaped")));
        Assert.False(File.Exists(Path.Combine(root, "escaped.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_or_replace_generation_after_real_import_preparation_preserves_selected_home(bool replace)
    {
        var root = AuthoringBuildSnapshotTests.Workspace(); var workspace = AuthoringWorkspaceLoader.Load(root); var home = AuthoringBuildSnapshotTests.Home(workspace);
        var before = Snapshot(home.Root); var archive = Path.Combine(root, "offline.TapPackage"); WriteArchive(archive, "Offline Fixture", "1.3.0");
        _ = AuthoringMachinePolicyFixture.ApprovePackages(root, (archive, "Offline Fixture", "1.3.0"));
        File.WriteAllText(Path.Combine(root, "fixture-result-wait"), "");
        using var coordinator = Coordinator();
        var operation = coordinator.RunAsync(AuthoringOperationKind.Bootstrap, root, home: home.Root, offlinePackagePath: archive);
        await Until(() => File.Exists(Path.Combine(root, "fixture-prepared")));
        if (replace) coordinator.ReplaceWorkspace(); else coordinator.Cancel();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        AssertSnapshot(before, home.Root); Assert.False(coordinator.IsBusy);
        Assert.DoesNotContain(OpenTapHomeBootstrapper.ListInstalledPackages(home), p => p.Name == "Offline Fixture");
    }

    [Theory]
    [InlineData("different-engine")]
    [InlineData("required-version")]
    [InlineData("declared-payload")]
    [InlineData("unsafe-payload")]
    public async Task Prepare_rejects_incomplete_or_incompatible_engine_without_changing_selected_bytes_and_cleans_owned_staging(string invalid)
    {
        var root = AuthoringBuildSnapshotTests.Workspace(); var workspace = AuthoringWorkspaceLoader.Load(root); var home = AuthoringBuildSnapshotTests.Home(workspace);
        var metadata = Path.Combine(home.Root, "Packages", "OpenTAP", "package.xml");
        var xml = System.Xml.Linq.XDocument.Load(metadata);
        if (invalid == "different-engine")
        {
            xml.Root!.SetAttributeValue("Version", "8.0.0");
            File.Delete(Path.Combine(home.Root, "tap.dll"));
            File.WriteAllText(Path.Combine(home.Root, "OpenTap.dll"), "custom existing engine bytes");
        }
        else if (invalid == "required-version")
        {
            workspace.Manifest.Dependencies.Single(d => d.Package == "OpenTAP").Version = "99.0.0";
            AuthoringWorkspaceLoader.SaveManifest(root, workspace.Manifest);
        }
        else
        {
            xml.Root!.Add(new System.Xml.Linq.XElement("Files", new System.Xml.Linq.XElement("File",
            new System.Xml.Linq.XAttribute("Path", invalid == "unsafe-payload" ? "../escaped.txt" : "missing-required-runtime.bin"))));
        }

        xml.Save(metadata);
        File.WriteAllText(Path.Combine(home.Root, "custom.marker"), "selected home sentinel");
        var before = Snapshot(home.Root);
        using var coordinator = Coordinator();
        _ = await Assert.ThrowsAsync<AuthoringWorkspaceException>(() => coordinator.RunAsync(AuthoringOperationKind.Bootstrap, root, home: home.Root));
        AssertSnapshot(before, home.Root);
        var owned = File.ReadAllLines(Path.Combine(root, "fixture-child.json"))[1];
        Assert.False(Directory.Exists(owned)); Assert.False(coordinator.IsBusy);
    }

    [Fact]
    public async Task OpenTAP_import_with_missing_declared_payload_cannot_publish_despite_existing_root_runtime()
    {
        var root = AuthoringBuildSnapshotTests.Workspace(); var workspace = AuthoringWorkspaceLoader.Load(root); var home = AuthoringBuildSnapshotTests.Home(workspace);
        var version = OpenTapHomeBootstrapper.ListInstalledPackages(home).Single(p => p.Name == "OpenTAP").Version;
        var before = Snapshot(home.Root); var archive = Path.Combine(root, "engine.TapPackage");
        WriteArchive(archive, "OpenTAP", version, "unrelated.txt");
        _ = AuthoringMachinePolicyFixture.ApprovePackages(root, (archive, "OpenTAP", version));
        using var coordinator = Coordinator();
        _ = await Assert.ThrowsAsync<AuthoringWorkspaceException>(() => coordinator.RunAsync(AuthoringOperationKind.Bootstrap, root, home: home.Root, offlinePackagePath: archive));
        AssertSnapshot(before, home.Root);
        Assert.False(Directory.Exists(File.ReadAllLines(Path.Combine(root, "fixture-child.json"))[1]));
    }

    private static Dictionary<string, byte[]> Snapshot(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(path => Path.GetRelativePath(root, path), File.ReadAllBytes);
    private static void AssertSnapshot(Dictionary<string, byte[]> expected, string root)
    {
        var actual = Snapshot(root); Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        foreach (var file in expected) Assert.Equal(file.Value, actual[file.Key]);
    }
    private static void WriteArchive(string path, string name, string version, string entry = "payload.txt")
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(archive.CreateEntry("package.xml").Open())) writer.Write($"<Package Name=\"{name}\" Version=\"{version}\"><Files><File Path=\"payload.txt\"/></Files></Package>");
        using var payload = new StreamWriter(archive.CreateEntry(entry).Open()); payload.Write("snapshot payload");
    }
    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }
}
