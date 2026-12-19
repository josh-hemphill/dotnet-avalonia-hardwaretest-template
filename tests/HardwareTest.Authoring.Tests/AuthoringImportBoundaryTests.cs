using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using HardwareTest.MachinePolicy;
using HardwareTest.OpenTap.Host;
using Xunit;

namespace HardwareTest.Authoring.Tests;

[Collection("AuthoringOpenTap")]
public sealed class AuthoringImportBoundaryTests : IDisposable
{
    public void Dispose() => AuthoringBuildSnapshotTests.CleanupOwnedFixtures();
    private static AuthoringOperationCoordinator Coordinator() => new(AuthoringChildProcessRunner.ForExecutable(Path.Combine(AppContext.BaseDirectory, "HardwareTest.Authoring.ProcessFixture.dll")));

    [Fact]
    public void Direct_import_requires_an_independently_pinned_archive_digest()
    {
        var root = AuthoringBuildSnapshotTests.Workspace();
        var workspace = AuthoringWorkspaceLoader.Load(root);
        var home = AuthoringBuildSnapshotTests.Home(workspace);
        var archivePath = Path.Combine(root, "approved.TapPackage");
        WriteArchive(archivePath, "Approved", "1.0.0", "Plugins/Approved/plugin.dll", true);
        var approvedBytes = File.ReadAllBytes(archivePath);
        var approvedDigest = Convert.ToHexStringLower(SHA256.HashData(approvedBytes));
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Update))
        {
            archive.GetEntry("Plugins/Approved/plugin.dll")!.Delete();
            using var writer = new StreamWriter(archive.CreateEntry("Plugins/Approved/plugin.dll").Open());
            writer.Write("supplier-modified managed payload");
        }

        var policy = PackagePolicy(root, approvedDigest, "Approved", "1.0.0");
        var changed = ExecutablePackageTrust.Capture(archivePath);
        var before = Snapshot(home.Root);
        var rejected = Assert.Throws<AuthoringWorkspaceException>(() =>
            AuthoringPackageImport.Install(changed, policy, home.Root, workspace.Manifest, CopyTree));
        Assert.Contains("not approved", rejected.Message);
        AssertSnapshot(before, home.Root);

        File.WriteAllBytes(archivePath, approvedBytes);
        var captured = ExecutablePackageTrust.Capture(archivePath);
        File.WriteAllText(archivePath, "changed after capture");
        AuthoringPackageImport.Install(captured, policy, home.Root, workspace.Manifest, CopyTree);
        Assert.Equal("owned archive payload", File.ReadAllText(Path.Combine(home.Root, "Packages", "Approved", "Plugins", "Approved", "plugin.dll")));
    }

    [Fact]
    public void Local_package_list_enforces_the_same_archive_approval()
    {
        var root = AuthoringBuildSnapshotTests.Workspace();
        var workspace = AuthoringWorkspaceLoader.Load(root);
        var home = AuthoringBuildSnapshotTests.Home(workspace);
        var archivePath = Path.Combine(root, "local.TapPackage");
        WriteArchive(archivePath, "Local", "1.0.0", "Packages/Local/local.dll", true);
        var digest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(archivePath)));
        var snapshot = ExecutablePackageTrust.Capture(archivePath);
        var wrongPolicy = PackagePolicy(root, new string('0', 64), "Local", "1.0.0");
        Assert.Throws<InvalidDataException>(() => ExecutablePackageTrust.RequirePackageArchive(snapshot, wrongPolicy));
        var parsed = false;
        Assert.Throws<AuthoringWorkspaceException>(() => AuthoringLocalPackages.Install([archivePath], home,
            approvalPolicy: wrongPolicy, beforeParse: _ => parsed = true));
        Assert.False(parsed);
        var approval = ExecutablePackageTrust.RequirePackageArchive(snapshot, PackagePolicy(root, digest, "Local", "1.0.0"));
        Assert.Equal("Local", approval.Name);
        Assert.False(File.Exists(Path.Combine(home.Root, "Packages", "Local", "local.dll")));
    }

    [Fact]
    public void Unpacked_import_requires_explicit_development_mode()
    {
        var root = AuthoringBuildSnapshotTests.Workspace();
        var workspace = AuthoringWorkspaceLoader.Load(root);
        var home = AuthoringBuildSnapshotTests.Home(workspace);
        var folder = Path.Combine(root, "unpacked-authentication");
        _ = Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "package.xml"),
            "<Package Name=\"Unpacked authentication\" Version=\"1.0.0\"><Files><File Path=\"plugin.dll\"/></Files></Package>");
        File.WriteAllText(Path.Combine(folder, "plugin.dll"), "unsigned managed payload");
        var rejected = Assert.Throws<AuthoringWorkspaceException>(() => new OpenTapHomeBootstrapper().Bootstrap(workspace,
            new() { HomeDirectory = home.Root, OfflinePackagePath = folder, Offline = true }));
        Assert.Contains("protected", rejected.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(home.Root, "Packages", "Unpacked authentication", "plugin.dll")));
    }

    [Fact]
    public async Task Required_packages_can_be_imported_incrementally_even_when_instrument_components_is_still_missing()
    {
        var root = AuthoringBuildSnapshotTests.Workspace(); var workspace = AuthoringWorkspaceLoader.Load(root);
        var home = AuthoringBuildSnapshotTests.Home(workspace);
        workspace.Manifest.Dependencies.Add(new() { Package = "First", Version = "^1.0.0" });
        workspace.Manifest.Dependencies.Add(new() { Package = OpenTapHomeBootstrapper.InstrumentComponentsPackageName, Version = PublishedInstrumentComponents.BundledVersion });
        AuthoringWorkspaceLoader.SaveManifest(root, workspace.Manifest);
        var first = Path.Combine(root, "First.TapPackage");
        WriteArchive(first, "First", "1.2.0", "payload.txt", true);
        _ = AuthoringMachinePolicyFixture.ApprovePackages(root,
            (first, "First", "1.2.0"),
            (PublishedLibraryFixture.Archive, OpenTapHomeBootstrapper.InstrumentComponentsPackageName,
                PublishedInstrumentComponents.BundledVersion));
        using var coordinator = Coordinator();
        foreach (var name in new[] { "First", OpenTapHomeBootstrapper.InstrumentComponentsPackageName })
        {
            var archive = name == OpenTapHomeBootstrapper.InstrumentComponentsPackageName
                ? PublishedLibraryFixture.Archive : Path.Combine(root, name + ".TapPackage");
            _ = await coordinator.RunAsync(AuthoringOperationKind.Bootstrap, root, home: home.Root, offlinePackagePath: archive);
            Assert.True(AuthoringEnvironmentAssessment.Packages(workspace.Manifest, home).Single(p => p.Package == name).Satisfied);
            if (name == "First")
            {
                Assert.False(StandaloneVisaReadiness.RequiresStandaloneReadiness(home));
                Assert.False(File.Exists(Path.Combine(home.Root, HardwareTest.OpenTap.Host.StandaloneVisaPackage.WrapperFileName)));
                Assert.False(AuthoringEnvironmentAssessment.Packages(workspace.Manifest, home).Single(p => p.Package == OpenTapHomeBootstrapper.InstrumentComponentsPackageName).Satisfied);
                var before = Snapshot(home.Root);
                workspace.Manifest.InstrumentComponentsPackage = "missing.TapPackage";
                AuthoringWorkspaceLoader.SaveManifest(root, workspace.Manifest);
                _ = await Assert.ThrowsAsync<AuthoringWorkspaceException>(() => coordinator.RunAsync(AuthoringOperationKind.Bootstrap, root, home: home.Root));
                AssertSnapshot(before, home.Root);
                workspace.Manifest.InstrumentComponentsPackage = null;
                AuthoringWorkspaceLoader.SaveManifest(root, workspace.Manifest);
            }
        }
        Assert.All(AuthoringEnvironmentAssessment.Packages(workspace.Manifest, home).Where(p => !p.Optional), p => Assert.True(p.Satisfied));
        var readiness = StandaloneVisaReadiness.Assess(home);
        Assert.True(readiness.Available, readiness.ToString());
    }

    [Theory]
    [InlineData("optional", "missing")]
    [InlineData("undeclared", "missing")]
    [InlineData("optional", "unsafe")]
    [InlineData("undeclared", "unsafe")]
    [InlineData("optional", "version")]
    [InlineData("undeclared", "invalid-version")]
    [InlineData("required", "borrow")]
    public async Task Imported_payload_and_version_are_validated_independently_of_selected_home(string declaration, string invalid)
    {
        var root = AuthoringBuildSnapshotTests.Workspace(); var workspace = AuthoringWorkspaceLoader.Load(root); var home = AuthoringBuildSnapshotTests.Home(workspace);
        var dependency = new AuthoringPackageDependency { Package = "Independent", Version = "^1.0.0" };
        if (declaration == "required") workspace.Manifest.Dependencies.Add(dependency);
        if (declaration == "optional") workspace.Manifest.OptionalDependencies.Add(new() { Package = dependency.Package, Version = dependency.Version });
        AuthoringWorkspaceLoader.SaveManifest(root, workspace.Manifest);
        var installed = Path.Combine(home.Root, "Packages", "Independent"); _ = Directory.CreateDirectory(installed);
        File.WriteAllText(Path.Combine(installed, "payload.txt"), "existing payload must never repair an incomplete import");
        var before = Snapshot(home.Root); var archive = Path.Combine(root, "independent.TapPackage");
        WriteArchive(archive, "Independent", invalid == "version" ? "2.0.0" : invalid == "invalid-version" ? "invalid" : "1.1.0", invalid == "unsafe" ? "../payload.txt" : "payload.txt", invalid is "version" or "invalid-version");
        _ = AuthoringMachinePolicyFixture.ApprovePackages(root, (archive, "Independent",
            invalid == "version" ? "2.0.0" : invalid == "invalid-version" ? "invalid" : "1.1.0"));
        using var coordinator = Coordinator();
        _ = await Assert.ThrowsAsync<AuthoringWorkspaceException>(() => coordinator.RunAsync(AuthoringOperationKind.Bootstrap, root, home: home.Root, offlinePackagePath: archive));
        AssertSnapshot(before, home.Root);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Complete_undeclared_package_supports_flat_and_real_root_relative_archive_layouts(bool rooted)
    {
        var root = AuthoringBuildSnapshotTests.Workspace(); var workspace = AuthoringWorkspaceLoader.Load(root); var home = AuthoringBuildSnapshotTests.Home(workspace);
        var archive = Path.Combine(root, "layout.TapPackage");
        WriteArchive(archive, "Layout", "1.0.0", "Plugins/Layout/payload.txt", true, rooted);
        _ = AuthoringMachinePolicyFixture.ApprovePackages(root, (archive, "Layout", "1.0.0"));
        using var coordinator = Coordinator();
        _ = await coordinator.RunAsync(AuthoringOperationKind.Bootstrap, root, home: home.Root, offlinePackagePath: archive);
        var metadata = OpenTapHomeBootstrapper.ListInstalledPackages(home).Single(p => p.Name == "Layout");
        var payload = rooted ? Path.Combine(home.Root, "Plugins", "Layout", "payload.txt") : Path.Combine(metadata.Path, "Plugins", "Layout", "payload.txt");
        Assert.Equal("owned archive payload", File.ReadAllText(payload));
    }

    [Theory]
    [InlineData("public", "version")]
    [InlineData("vm", "version")]
    [InlineData("cli", "version")]
    [InlineData("public", "missing")]
    [InlineData("vm", "missing")]
    [InlineData("cli", "missing")]
    public void All_ordinary_prepare_entrypoints_reject_unready_environment_without_mutating_selected_bytes(string entrypoint, string invalid)
    {
        var root = AuthoringBuildSnapshotTests.Workspace(); var workspace = AuthoringWorkspaceLoader.Load(root); var home = AuthoringBuildSnapshotTests.Home(workspace);
        if (invalid == "version")
        {
            workspace.Manifest.Dependencies.Single(p => p.Package == "OpenTAP").Version = "99.0.0";
        }
        else { workspace.Manifest.Dependencies.Add(new() { Package = "Still missing", Version = "1.0.0" }); File.Delete(Path.Combine(home.Root, "tap.dll")); }
        AuthoringWorkspaceLoader.SaveManifest(root, workspace.Manifest); var before = Snapshot(home.Root);
        if (entrypoint == "public")
        {
            _ = Assert.Throws<AuthoringWorkspaceException>(() => new OpenTapHomeBootstrapper().Bootstrap(workspace, new() { HomeDirectory = home.Root, Offline = true }));
        }
        else if (entrypoint == "vm")
        {
            var vm = new AuthoringWorkspaceViewModel(); vm.Open(root); vm.OpenTapHomeOverride = home.Root;
            _ = Assert.Throws<AuthoringWorkspaceException>(() => vm.Bootstrap(new() { Offline = true }));
            Assert.DoesNotContain("OpenTAP home " + home.Root, vm.Status ?? "");
        }
        else
        {
            var output = new StringWriter(); var error = new StringWriter();
            Assert.NotEqual(0, AuthoringCli.Run(["--bootstrap", root, "--opentap-home", home.Root, "--offline"], output, error));
            Assert.NotEqual("", error.ToString());
        }
        AssertSnapshot(before, home.Root);
    }

    [Fact]
    public void Corrected_home_clears_saved_preview_path_warning_with_excluded_uncompiled_source()
    {
        var root = AuthoringBuildSnapshotTests.Workspace(); var workspace = AuthoringWorkspaceLoader.Load(root); var home = AuthoringBuildSnapshotTests.Home(workspace);
        workspace.Manifest.Package.Name = "Supported"; workspace.Manifest.ExcludedProgramIds.Add("broken"); AuthoringWorkspaceLoader.SaveManifest(root, workspace.Manifest);
        var path = new AuthoringDocumentStore(root).GetDocumentPath("broken"); _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "{");
        var vm = new AuthoringWorkspaceViewModel(); vm.Open(root); vm.OpenTapHomeOverride = "invalid\0home";
        Assert.True(vm.SaveAll().Succeeded); Assert.Contains("home", vm.SavePreviewWarning!);
        vm.OpenTapHomeOverride = home.Root; Assert.True(vm.HasUncompiledSources);
        Assert.Null(vm.SavePreviewWarning); Assert.Null(vm.Error);
        Assert.True(vm.SaveAll().Succeeded);
        Assert.Null(vm.EnvironmentPathError); Assert.Null(vm.SavePreviewWarning); Assert.Null(vm.Error); Assert.Equal("{", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Complete_engine_import_publishes_its_own_real_runtime_to_root_and_ignores_unlisted_overwrites(bool rooted)
    {
        var root = AuthoringBuildSnapshotTests.Workspace(); var workspace = AuthoringWorkspaceLoader.Load(root); var home = AuthoringBuildSnapshotTests.Home(workspace);
        var engine = OpenTapHomeBootstrapper.ListInstalledPackages(home).Single(package => package.Name == "OpenTAP");
        var names = new[] { "OpenTap.dll", "OpenTap.Package.dll", "tap.dll", "tap.runtimeconfig.json" };
        var payload = names.ToDictionary(name => name, name => File.ReadAllBytes(Path.Combine(home.Root, name)));
        var sentinel = Path.Combine(home.Root, "selected.marker"); File.WriteAllText(sentinel, "preserve unrelated home file");
        var archivePath = Path.Combine(root, "engine.TapPackage");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(archive.CreateEntry(rooted ? "Packages/OpenTAP/package.xml" : "package.xml").Open()))
                writer.Write($"<Package Name=\"OpenTAP\" Version=\"{engine.Version}\"><Files>{string.Join("", names.Select(name => $"<File Path=\"{name}\"/>"))}</Files></Package>");
            foreach (var file in payload) { using var stream = archive.CreateEntry(file.Key).Open(); stream.Write(file.Value); }
            using var extra = new StreamWriter(archive.CreateEntry("selected.marker").Open()); extra.Write("unlisted replacement");
        }
        File.WriteAllText(Path.Combine(home.Root, "OpenTap.dll"), "old root engine sentinel");
        _ = AuthoringMachinePolicyFixture.ApprovePackages(root, (archivePath, "OpenTAP", engine.Version));
        using var coordinator = Coordinator();
        _ = await coordinator.RunAsync(AuthoringOperationKind.Bootstrap, root, home: home.Root, offlinePackagePath: archivePath);
        foreach (var file in payload) Assert.Equal(file.Value, File.ReadAllBytes(Path.Combine(home.Root, file.Key)));
        Assert.Equal(engine.Version, OpenTapHomeBootstrapper.ListInstalledPackages(home).Single(package => package.Name == "OpenTAP").Version);
        Assert.True(AuthoringEnvironmentAssessment.Packages(workspace.Manifest, home).Single(package => package.Package == "OpenTAP").Satisfied);
        Assert.Equal("preserve unrelated home file", File.ReadAllText(sentinel));
    }

    [Fact]
    public void Flat_engine_folder_cannot_overwrite_its_validated_metadata()
    {
        var root = AuthoringBuildSnapshotTests.Workspace();
        var workspace = AuthoringWorkspaceLoader.Load(root);
        var sourceHome = AuthoringBuildSnapshotTests.Home(workspace);
        var developmentRoot = Path.Combine(root, "development-homes");
        var home = new OpenTapHome(Path.Combine(developmentRoot, "metadata-error"));
        CopyTree(sourceHome.Root, home.Root);
        var policy = AuthoringMachinePolicyFixture.Development(root, developmentRoot);
        var engine = OpenTapHomeBootstrapper.ListInstalledPackages(home).Single(package => package.Name == "OpenTAP");
        var before = Snapshot(home.Root);
        var folder = Path.Combine(root, "engine-import");
        _ = Directory.CreateDirectory(Path.Combine(folder, "Packages", "OpenTAP"));
        var runtime = new[] { "OpenTap.dll", "OpenTap.Package.dll", "tap.dll", "tap.runtimeconfig.json" };
        foreach (var file in runtime) File.Copy(Path.Combine(home.Root, file), Path.Combine(folder, file));
        const string nested = "Packages/OpenTAP/package.xml";
        File.WriteAllText(Path.Combine(folder, nested), """<Package Name="Foreign" Version="99.0.0" />""");
        File.WriteAllText(Path.Combine(folder, "package.xml"),
            $"""<Package Name="OpenTAP" Version="{engine.Version}"><Files><File Path="{nested}" /></Files></Package>""");

        var error = Assert.Throws<AuthoringWorkspaceException>(() => new OpenTapHomeBootstrapper { ApprovalPolicy = policy }.WithDevelopmentHome(workspace,
            new() { HomeDirectory = home.Root, OfflinePackagePath = folder, Offline = true, AllowUnsignedDevelopmentPackages = true }, _ => Assert.Fail("Refused package entered development scope.")));

        Assert.Contains("validated package metadata", error.Message);
        AssertSnapshot(before, home.Root);
    }

    [Theory]
    [InlineData("OpenTap.dll")]
    [InlineData("OpenTap.Package.dll")]
    [InlineData("tap.dll")]
    [InlineData("tap.runtimeconfig.json")]
    [InlineData("tap")]
    [InlineData("tap.exe")]
    public void Non_engine_root_layout_cannot_replace_reserved_runtime_files(string runtime)
    {
        var root = AuthoringBuildSnapshotTests.Workspace(); var workspace = AuthoringWorkspaceLoader.Load(root); var home = AuthoringBuildSnapshotTests.Home(workspace);
        var before = Snapshot(home.Root); var archive = Path.Combine(root, "foreign.TapPackage");
        WriteArchive(archive, "Foreign", "1.0.0", runtime, true, rooted: true);
        var policy = PackagePolicy(root, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archive))), "Foreign", "1.0.0");
        _ = Assert.Throws<AuthoringWorkspaceException>(() => new OpenTapHomeBootstrapper { ApprovalPolicy = policy }.Bootstrap(workspace,
            new() { HomeDirectory = home.Root, OfflinePackagePath = archive, Offline = true }));
        AssertSnapshot(before, home.Root);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unpacked_import_rejects_duplicate_and_case_colliding_declarations_without_changing_home(bool differingCase)
    {
        var root = AuthoringBuildSnapshotTests.Workspace(); var workspace = AuthoringWorkspaceLoader.Load(root);
        var developmentRoot = Path.Combine(root, "development-homes");
        var home = new OpenTapHome(Path.Combine(developmentRoot, "duplicate-import"));
        CopyTree(AuthoringBuildSnapshotTests.Home(workspace).Root, home.Root);
        var policy = AuthoringMachinePolicyFixture.Development(root, developmentRoot);
        var folder = Path.Combine(root, "unpacked"); _ = Directory.CreateDirectory(folder);
        var second = differingCase ? "Payload.txt" : "payload.txt";
        File.WriteAllText(Path.Combine(folder, "package.xml"), $"<Package Name=\"Unpacked\" Version=\"1.0.0\"><Files><File Path=\"payload.txt\"/><File Path=\"{second}\"/></Files></Package>");
        File.WriteAllText(Path.Combine(folder, "payload.txt"), "first bytes"); File.WriteAllText(Path.Combine(folder, second), "second bytes");
        var before = Snapshot(home.Root);
        _ = Assert.Throws<AuthoringWorkspaceException>(() => new OpenTapHomeBootstrapper { ApprovalPolicy = policy }.WithDevelopmentHome(workspace,
            new() { HomeDirectory = home.Root, OfflinePackagePath = folder, Offline = true, AllowUnsignedDevelopmentPackages = true }, _ => Assert.Fail("Refused package entered development scope.")));
        AssertSnapshot(before, home.Root);
    }

    [Fact]
    public void Unpacked_development_import_is_disposable_and_never_published()
    {
        var root = AuthoringBuildSnapshotTests.Workspace(); var workspace = AuthoringWorkspaceLoader.Load(root);
        var developmentRoot = Path.Combine(root, "development-homes");
        var home = new OpenTapHome(Path.Combine(developmentRoot, "authorized-unpacked"));
        CopyTree(AuthoringBuildSnapshotTests.Home(workspace).Root, home.Root);
        var policy = AuthoringMachinePolicyFixture.Development(root, developmentRoot);
        workspace.Manifest.Dependencies.Add(new() { Package = "Unpacked", Version = "^1.0.0" });
        workspace.Manifest.Dependencies.Add(new() { Package = OpenTapHomeBootstrapper.InstrumentComponentsPackageName, Version = PublishedInstrumentComponents.BundledVersion });
        var folder = Path.Combine(root, "unpacked"); _ = Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "package.xml"), "<Package Name=\"Unpacked\" Version=\"1.2.0\"><Files><File Path=\"payload.txt\"/></Files></Package>");
        File.WriteAllText(Path.Combine(folder, "payload.txt"), "complete owned package");
        var bootstrapper = new OpenTapHomeBootstrapper { ApprovalPolicy = policy };
        var options = new BootstrapOptions
        {
            HomeDirectory = home.Root, OfflinePackagePath = folder, Offline = true, AllowUnsignedDevelopmentPackages = true
        };
        var before = Snapshot(home.Root);
        string? transient = null;
        bootstrapper.WithDevelopmentHome(workspace, options, copy =>
        {
            transient = copy.Root;
            Assert.NotEqual(home.Root, copy.Root);
            Assert.True(AuthoringEnvironmentAssessment.Packages(workspace.Manifest, copy).Single(package => package.Package == "Unpacked").Satisfied);
            Assert.Equal("complete owned package", File.ReadAllText(Path.Combine(copy.Root, "Packages", "Unpacked", "payload.txt")));
        });
        Assert.NotNull(transient);
        Assert.False(Directory.Exists(transient));
        AssertSnapshot(before, home.Root);
        _ = Assert.Throws<InvalidOperationException>(() => bootstrapper.WithDevelopmentHome(workspace, options, copy =>
        {
            transient = copy.Root;
            throw new InvalidOperationException("Fixture cancelled");
        }));
        Assert.False(Directory.Exists(transient));
        AssertSnapshot(before, home.Root);
    }

    private static MachinePolicySnapshot PackagePolicy(string root, string digest, string name, string version)
    {
        var installation = Path.Combine(root, "deployed");
        var policy = new MachinePolicyV1
        {
            SchemaVersion = 1,
            StationId = "authoring-test",
            StationMode = MachinePolicyStore.ProductionMode,
            InstallationDirectory = installation,
            Backend = "fixture",
            ModulePath = Path.Combine(installation, "module.dll"),
            ModuleSha256 = new string('1', 64),
            ApprovedSigners = ["fixture-release"],
            PackagePins = [new() { Sha256 = digest, Signer = "fixture-release", Name = name, Version = version }]
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(policy, MachinePolicyJsonContext.Default.MachinePolicyV1);
        return MachinePolicyStore.ParseForTests(bytes);
    }

    private static void CopyTree(string source, string destination)
    {
        _ = Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);
        foreach (var directory in Directory.EnumerateDirectories(source)) CopyTree(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }

    private static void WriteArchive(string path, string name, string version, string declared, bool include, bool rooted = false)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(archive.CreateEntry(rooted ? $"Packages/{name}/package.xml" : "package.xml").Open()))
            writer.Write($"<Package Name=\"{name}\" Version=\"{version}\"><Files><File Path=\"{declared}\"/></Files></Package>");
        if (include) { using var writer = new StreamWriter(archive.CreateEntry(declared).Open()); writer.Write("owned archive payload"); }
    }
    private static Dictionary<string, byte[]> Snapshot(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(p => Path.GetRelativePath(root, p), File.ReadAllBytes);
    private static void AssertSnapshot(Dictionary<string, byte[]> expected, string root)
    {
        var actual = Snapshot(root); Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        foreach (var file in expected) Assert.Equal(file.Value, actual[file.Key]);
    }
}
