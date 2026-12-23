using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using HardwareTest.Authoring;
using HardwareTest.Deployment;
using HardwareTest.MachinePolicy;
using HardwareTest.OpenTap.Host;
using Xunit;

namespace HardwareTest.Authoring.Tests;

[Collection("AuthoringOpenTap")]
public sealed class OfflineBenchBundleExporterTests : IDisposable
{
    private readonly string _archives = AuthoringBuildSnapshotTests.Temp();
    private readonly string _owned = AuthoringBuildSnapshotTests.Temp();
    private readonly string _output = AuthoringBuildSnapshotTests.Temp();
    private static readonly OfflineBenchExportOptions Linux = new("Linux", "x64");

    [Fact]
    public void Package_lock_resolves_transitive_dependencies_and_bootstraps_offline_from_pinned_bytes()
    {
        var root = AuthoringBuildSnapshotTests.Workspace();
        var manifest = Manifest(("Device", "^1.0.0"));
        manifest.SchemaVersion = AuthoringSchemaVersions.Manifest;
        manifest.PlansDirectory = ".";
        AuthoringWorkspaceLoader.SaveManifest(root, manifest);
        var os = OfflineBenchBundle.CurrentOS;
        var device = Archive("Device", "1.0.0", os: os, dependencies: [("OpenTAP", "^9.0.0"), ("Support", "^1.0.0")]);
        var support = Archive("Support", "1.0.0", os: os);
        var equivalent = Archive("Support", "1.0.0", os: os, suffix: "repacked");
        using (var zip = ZipFile.Open(equivalent, ZipArchiveMode.Update))
            zip.GetEntry("package.xml")!.LastWriteTime = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        _ = Archive("Support", "2.0.0", os: os);
        var output = Path.Combine(_output, "locked");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var deterministicSupport = new[] { support, equivalent }
            .OrderBy(path => BenchProgramHandoff.Hash(File.ReadAllBytes(path)), StringComparer.Ordinal).First();
        var lockApproval = AuthoringMachinePolicyFixture.ApprovePackages(root,
            (device, "Device", "1.0.0"), (deterministicSupport, "Support", "1.0.0"));
        Assert.True(AuthoringCli.Run(["--lock-packages", root, "--out", output, "--package-folder", _archives],
            stdout, stderr, lockApproval) == 0, stderr.ToString());
        var lockPath = Path.Combine(output, StationWorkspacePackages.LockFileName);
        var pin = JsonSerializer.Deserialize(File.ReadAllText(lockPath), StationDeploymentJson.Default.StationWorkspacePackageLock)!;
        Assert.Equal(StationDeployment.CurrentRid, pin.Rid);
        Assert.Equal([("Device", "1.0.0"), ("Support", "1.0.0")], pin.Packages.Select(package => (package.Name, package.Version)));
        var preferredHash = new[] { support, equivalent }.Select(path => BenchProgramHandoff.Hash(File.ReadAllBytes(path))).Order(StringComparer.Ordinal).First();
        Assert.Equal(preferredHash, pin.Packages[1].Sha256);

        // The approved output is self-contained after the intake source is gone.
        Directory.Delete(_archives, recursive: true);
        var home = Path.Combine(_output, "opentap");
        var approval = AuthoringMachinePolicyFixture.ApprovePackages(root,
            [.. pin.Packages.Select(package => (Path.Combine(output, package.Source), package.Name, package.Version))]);
        Assert.True(AuthoringCli.Run(["--bootstrap", root, "--package-lock", lockPath,
            "--opentap-home", home + Path.DirectorySeparatorChar], stdout, stderr, approval) == 0, stderr.ToString());
        Assert.Equal("payload", File.ReadAllText(Path.Combine(home, "Packages", "Support", "payload.txt")));

        File.WriteAllText(lockPath, JsonSerializer.Serialize(pin with { Packages = [] }, StationDeploymentJson.Default.StationWorkspacePackageLock));
        Assert.Equal(1, AuthoringCli.Run(["--bootstrap", root, "--package-lock", lockPath,
            "--opentap-home", home], stdout, stderr, approval));
        Assert.Contains("requires a new OpenTAP home", stderr.ToString());
        Assert.Equal("payload", File.ReadAllText(Path.Combine(home, "Packages", "Support", "payload.txt")));
        File.WriteAllText(lockPath, JsonSerializer.Serialize(pin, StationDeploymentJson.Default.StationWorkspacePackageLock));

        File.AppendAllText(Path.Combine(output, pin.Packages[0].Source), "tampered");
        var rejected = Path.Combine(_output, "rejected");
        Assert.Equal(1, AuthoringCli.Run(["--bootstrap", root, "--package-lock", lockPath,
            "--opentap-home", rejected], stdout, stderr, approval));
        Assert.Contains("SHA-256 differs", stderr.ToString());
        Assert.False(Directory.Exists(rejected));
    }

    [Theory]
    [InlineData("compressed")]
    [InlineData("entries")]
    [InlineData("depth")]
    [InlineData("entry")]
    [InlineData("expanded")]
    [InlineData("ratio")]
    public async Task Approved_local_bootstrap_and_lock_share_exact_and_one_over_preflight(string axis)
    {
        var root = AuthoringBuildSnapshotTests.Workspace();
        var manifest = Manifest(("Device", "^1.0.0"));
        manifest.SchemaVersion = AuthoringSchemaVersions.Manifest;
        manifest.PlansDirectory = ".";
        AuthoringWorkspaceLoader.SaveManifest(root, manifest);
        var workspace = AuthoringWorkspaceLoader.Load(root);
        var payload = new string('A', 4096);
        var device = Archive("Device", "1.0.0", os: OfflineBenchBundle.CurrentOS,
            architecture: OfflineBenchBundle.CurrentArchitecture, payload: payload);
        var policy = AuthoringMachinePolicyFixture.ApprovePackages(root, (device, "Device", "1.0.0"));
        AuthoringArchiveLimits exact;
        using (var zip = ZipFile.OpenRead(device))
        {
            exact = new(new FileInfo(device).Length, zip.Entries.Count,
                zip.Entries.Max(x => x.FullName.Split('/').Length), zip.Entries.Max(x => x.Length),
                zip.Entries.Sum(x => x.Length),
                zip.Entries.Max(x => (x.Length + x.CompressedLength - 1) / x.CompressedLength));
        }
        var over = axis switch
        {
            "compressed" => exact with { MaximumArchiveBytes = exact.MaximumArchiveBytes - 1 },
            "entries" => exact with { MaximumEntries = exact.MaximumEntries - 1 },
            "depth" => exact with { MaximumPathDepth = exact.MaximumPathDepth - 1 },
            "entry" => exact with { MaximumEntryBytes = exact.MaximumEntryBytes - 1 },
            "expanded" => exact with { MaximumExpandedBytes = exact.MaximumExpandedBytes - 1 },
            _ => exact with { MaximumCompressionRatio = exact.MaximumCompressionRatio - 1 },
        };
        var home = Directory.CreateDirectory(Path.Combine(_output, "prior")).FullName;
        var sentinel = Path.Combine(home, "prior.txt");
        File.WriteAllText(sentinel, "retained");
        var parses = 0;
        OpenTapHome Bootstrap(AuthoringArchiveLimits limits)
        {
            return new OpenTapHomeBootstrapper
            {
                ArchiveLimits = limits,
                ApprovalPolicy = policy,
                BeforeParseImportedPackage = _ => parses++,
            }.Bootstrap(workspace, new BootstrapOptions { Offline = true, HomeDirectory = home, LocalPackages = [device] });
        }

        var destination = Path.Combine(_output, "locked");
        string CreateLock(AuthoringArchiveLimits limits)
        {
            return AuthoringPackageLock.Create(
            root, destination, _archives, null, null, policy, limits, _ => parses++);
        }

        _ = Assert.Throws<AuthoringWorkspaceException>(() => Bootstrap(over));
        _ = Assert.Throws<AuthoringWorkspaceException>(() => CreateLock(over));
        Assert.Equal(0, parses);
        Assert.Equal("retained", File.ReadAllText(sentinel));
        Assert.Equal([sentinel], Directory.GetFileSystemEntries(home));
        Assert.False(Directory.Exists(destination));
        Assert.Empty(Directory.GetDirectories(_output, ".opentap-lock-*"));

        _ = Bootstrap(exact);
        Assert.Equal(1, parses);
        Assert.Equal(payload, File.ReadAllText(Path.Combine(home, "Packages", "Device", "payload.txt")));
        var locked = CreateLock(exact);
        Assert.True(parses > 1);
        Assert.True(File.Exists(locked));
        var pin = JsonSerializer.Deserialize(File.ReadAllText(locked), StationDeploymentJson.Default.StationWorkspacePackageLock)!;
        var archive = Path.Combine(destination, Assert.Single(pin.Packages).Source);
        Assert.Equal(File.ReadAllBytes(device), File.ReadAllBytes(archive));
        var lockedHome = Path.Combine(_output, "from-lock");
        var staging = Path.Combine(_output, "copies");
        var unapproved = AuthoringMachinePolicyFixture.ApprovePackages(root);
        _ = await Assert.ThrowsAsync<InvalidDataException>(() => StationWorkspacePackages.StageLockedAsync(
            locked, staging, StationDeployment.CurrentRid, default, unapproved));
        Assert.False(Directory.Exists(staging));
        var staged = await StationWorkspacePackages.StageLockedAsync(locked, staging, StationDeployment.CurrentRid, default, policy);
        parses = 0;
        var bootstrapper = new OpenTapHomeBootstrapper
        {
            ArchiveLimits = over,
            ApprovalPolicy = policy,
            BeforeParseImportedPackage = _ => parses++,
        };
        _ = Assert.Throws<AuthoringWorkspaceException>(() => bootstrapper.Bootstrap(workspace, new BootstrapOptions
        {
            Offline = true,
            HomeDirectory = lockedHome,
            LocalPackages = staged,
            RequireFreshHome = true,
        }));
        Assert.Equal(0, parses);
        Assert.False(Directory.Exists(lockedHome));
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Assert.True(AuthoringCli.Run(["--bootstrap", root, "--package-lock", locked,
            "--opentap-home", lockedHome], stdout, stderr, policy) == 0, stderr.ToString());
        Assert.Equal(payload, File.ReadAllText(Path.Combine(lockedHome, "Packages", "Device", "payload.txt")));
    }

    [Fact]
    public void Package_lock_failure_preserves_existing_output_and_reports_the_missing_dependency()
    {
        var root = AuthoringBuildSnapshotTests.Workspace();
        var manifest = Manifest(("Device", "^1.0.0"));
        manifest.SchemaVersion = AuthoringSchemaVersions.Manifest;
        manifest.PlansDirectory = ".";
        AuthoringWorkspaceLoader.SaveManifest(root, manifest);
        var device = Archive("Device", "1.0.0", os: OfflineBenchBundle.CurrentOS, dependencies: [("Support", "^1.0.0")]);
        var approval = AuthoringMachinePolicyFixture.ApprovePackages(root, (device, "Device", "1.0.0"));
        var output = Path.Combine(_output, "locked");
        _ = Directory.CreateDirectory(output);
        var prior = Path.Combine(output, "keep.txt");
        File.WriteAllText(prior, "keep");
        _ = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringPackageLock.Create(root, output, _archives, null, null));
        Assert.Equal("keep", File.ReadAllText(prior));

        var next = Path.Combine(_output, "next");
        var error = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringPackageLock.Create(root, next, _archives, null, null, approval));
        Assert.Contains("Cannot resolve 'Support'", error.Message);
        Assert.False(Directory.Exists(next));
    }

    [Fact]
    public void Dependency_diamond_backtracks_and_pins_one_compatible_version_per_identity()
    {
        _ = Archive("A", "1.1.0", dependencies: [("C", "^2.0.0")]);
        _ = Archive("A", "1.0.0", dependencies: [("C", "^1.0.0")]);
        _ = Archive("B", "1.0.0", dependencies: [("C", "^1.0.0")]);
        _ = Archive("C", "2.0.0"); _ = Archive("C", "1.0.0");
        var result = Resolve(Manifest(("A", "^1.0.0"), ("B", "^1.0.0")));
        Assert.Equal(["A", "B", "C"], result.Select(package => package.Name));
        Assert.All(result, package => Assert.Equal("1.0.0", package.Version.ToString()));
        Assert.All(result, package => Assert.True(File.Exists(package.Archive)));
    }

    [Fact]
    public void Transitive_optional_package_is_included_but_unrelated_optional_is_not_shipped()
    {
        _ = Archive("A", "1.0.0", dependencies: [("Useful optional", "^1.0.0")]);
        _ = Archive("Useful optional", "1.0.0"); _ = Archive("Unrelated", "1.0.0");
        var manifest = Manifest(("A", "^1.0.0"));
        manifest.OptionalDependencies = [new() { Package = "Useful optional", Version = "^1.0.0" }, new() { Package = "Unrelated", Version = "^1.0.0" }];
        Assert.Equal(["A", "Useful optional"], Resolve(manifest).Select(package => package.Name));
    }

    [Fact]
    public void Conflicting_transitive_ranges_fail_with_manual_recovery_instructions()
    {
        _ = Archive("A", "1.0.0", dependencies: [("C", "^1.0.0")]);
        _ = Archive("B", "1.0.0", dependencies: [("C", "^2.0.0")]);
        _ = Archive("C", "1.0.0"); _ = Archive("C", "2.0.0");
        var error = Assert.Throws<AuthoringWorkspaceException>(() => Resolve(Manifest(("A", "^1.0.0"), ("B", "^1.0.0"))));
        Assert.Contains("conflict", error.Message);
        Assert.Contains("Cannot resolve 'C'", error.Message);
        Assert.Contains("^1.0.0 AND ^2.0.0", error.Message);
        Assert.Contains("package folder", error.Message);
        Assert.Contains("Automatic download is disabled", error.Message);
    }

    [Fact]
    public void Conflict_discovered_after_dependency_selection_reports_that_package_and_all_constraints()
    {
        _ = Archive("A", "1.0.0", dependencies: [("B", "^1.0.0")]);
        _ = Archive("B", "1.0.0"); _ = Archive("B", "2.0.0");
        _ = Archive("Z", "1.0.0", dependencies: [("B", "^2.0.0")]);
        var error = Assert.Throws<AuthoringWorkspaceException>(() => Resolve(Manifest(("A", "^1.0.0"), ("Z", "^1.0.0"))));
        Assert.Contains("Cannot resolve 'B'", error.Message);
        Assert.Contains("^1.0.0 AND ^2.0.0", error.Message);
        Assert.Contains("Selected candidates:", error.Message);
        Assert.Contains("B 1.0.0", error.Message);
    }

    [Fact]
    public void Transitive_diamond_conflict_names_the_leaf_and_preserves_the_previous_bundle()
    {
        var workspace = SavedProgram();
        _ = Archive("Device", "1.0.0", dependencies: [("A", "^1.0.0"), ("B", "^1.0.0")]);
        _ = Archive("A", "1.0.0", dependencies: [("C", "^1.0.0")]);
        var changed = Archive("B", "1.0.0", dependencies: [("C", "^1.0.0")]);
        _ = Archive("C", "1.0.0"); _ = Archive("C", "2.0.0");
        var options = Linux with { PackageDirectory = _archives };
        var result = ExportApproved(workspace, "offline-device", _output, options);
        var retained = File.ReadAllBytes(Path.Combine(result.Directory, OfflineBenchBundle.ManifestFileName));
        File.Delete(changed); _ = Archive("B", "1.0.0", dependencies: [("C", "^2.0.0")]);
        var error = Assert.Throws<AuthoringWorkspaceException>(() => ExportApproved(workspace, "offline-device", _output, options));
        Assert.Contains("Cannot resolve 'C'", error.Message);
        Assert.Contains("^1.0.0 AND ^2.0.0", error.Message);
        Assert.Equal(retained, File.ReadAllBytes(Path.Combine(result.Directory, OfflineBenchBundle.ManifestFileName)));
        _ = ValidateApproved(result.Directory, "Linux", "x64");
    }

    [Theory]
    [InlineData("Windows", "x64")]
    [InlineData("Linux", "arm64")]
    public void Only_archives_compatible_with_the_selected_bench_target_are_candidates(string os, string architecture)
    {
        _ = Archive("Device", "1.0.0", os: os, architecture: architecture);
        var error = Assert.Throws<AuthoringWorkspaceException>(() => Resolve(Manifest(("Device", "^1.0.0"))));
        Assert.Contains("Linux/x64", error.Message);
        Assert.Contains("missing", error.Message);
        var options = new OfflineBenchExportOptions(os, architecture);
        var inventory = new OfflineBenchPackageInventory(_owned, options, default);
        inventory.AddFolder(_archives, 0);
        _ = Assert.Single(new OfflineBenchPackageResolver(inventory, options, default).Resolve(Manifest(("Device", "^1.0.0"))));
    }

    [Fact]
    public void Same_identity_and_version_with_different_payloads_are_not_silently_selected()
    {
        _ = Archive("Device", "1.0.0", payload: "first", suffix: "a");
        _ = Archive("Device", "1.0.0", payload: "different", suffix: "b");
        var error = Assert.Throws<AuthoringWorkspaceException>(() => Resolve(Manifest(("Device", "^1.0.0"))));
        Assert.Contains("Ambiguous", error.Message);
    }

    [Fact]
    public void Snapshot_recheck_detects_changed_archive_and_added_candidates()
    {
        var archive = Archive("Device", "1.0.0");
        var inventory = new OfflineBenchPackageInventory(_owned, Linux, default);
        inventory.AddFolder(_archives, 0);
        inventory.EnsureCandidates("Device");
        File.AppendAllText(archive, "changed");
        _ = Assert.Throws<AuthoringWorkspaceException>(inventory.Recheck);
        inventory = new OfflineBenchPackageInventory(_owned, Linux, default);
        // Restoring a fresh valid archive allows an independent directory-listing check.
        File.Delete(archive); _ = Archive("Device", "1.0.0");
        inventory.AddFolder(_archives, 0);
        inventory.EnsureCandidates("Device");
        _ = Archive("Added", "1.0.0");
        _ = Assert.Throws<AuthoringWorkspaceException>(inventory.Recheck);
    }

    [Fact]
    public void Unsafe_archive_paths_and_install_actions_are_rejected_without_extracting()
    {
        var path = Archive("Device", "1.0.0");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            using var output = new StreamWriter(zip.CreateEntry("../outside.txt").Open()); output.Write("escape");
        }
        _ = Assert.Throws<AuthoringWorkspaceException>(() => Resolve(Manifest(("Device", "^1.0.0"))));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_owned)!, "outside.txt")));
        File.Delete(path);
        _ = Archive("Device", "1.0.0", installAction: true);
        var error = Assert.Throws<AuthoringWorkspaceException>(() => Resolve(Manifest(("Device", "^1.0.0"))));
        Assert.Contains("install actions", error.Message);
    }

    [Fact]
    public void Unrelated_broken_action_bearing_or_wrong_target_folder_archives_do_not_block_required_closure()
    {
        _ = Archive("Device", "1.0.0");
        _ = Archive("Editor only", "1.0.0", installAction: true);
        _ = Archive("Other target", "1.0.0", os: "Windows");
        File.WriteAllText(Path.Combine(_archives, "broken-optional.TapPackage"), "not a zip");
        Assert.Equal("Device", Assert.Single(Resolve(Manifest(("Device", "^1.0.0")))).Name);
        var action = Assert.Throws<AuthoringWorkspaceException>(() => Resolve(Manifest(("Editor only", "^1.0.0"))));
        Assert.Contains("install actions", action.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unrelated_installed_action_and_missing_payload_are_ignored_with_or_without_manual_archives(bool manual)
    {
        var workspace = SavedProgram();
        var home = AuthoringBuildSnapshotTests.Home(workspace with { Manifest = new AuthoringManifest() });
        Installed("Device", "Packages/Device/payload.txt", "payload", false);
        Installed("Editor only", "Packages/Editor only/missing.txt", null, true);
        Installed("Optional broken", "Packages/Optional broken/missing.txt", null, false);
        if (manual) _ = Archive("Device", "1.0.0");
        var options = new OfflineBenchExportOptions(OfflineBenchBundle.CurrentOS, OfflineBenchBundle.CurrentArchitecture);
        var inventory = new OfflineBenchPackageInventory(_owned, options, default);
        if (manual) inventory.AddFolder(_archives, 0);
        inventory.AddInstalledHome(home.Root);
        var resolved = new OfflineBenchPackageResolver(inventory, options, default).Resolve(Manifest(("Device", "^1.0.0")));
        Assert.Equal("Device", Assert.Single(resolved).Name);
        inventory.Recheck();

        void Installed(string name, string file, string? payload, bool action)
        {
            var metadata = Path.Combine(home.Root, "Packages", name, "package.xml");
            _ = Directory.CreateDirectory(Path.GetDirectoryName(metadata)!);
            new XElement("Package", new XAttribute("Name", name), new XAttribute("Version", "1.0.0"), new XAttribute("OS", OfflineBenchBundle.CurrentOS), new XAttribute("Architecture", OfflineBenchBundle.CurrentArchitecture),
                new XElement("Files", new XElement("File", new XAttribute("Path", file))), action ? new XElement("InstallAction", "editor-only") : null).Save(metadata);
            if (payload is not null) File.WriteAllText(Path.Combine(home.Root, file), payload, new UTF8Encoding(false));
        }
    }

    [Fact]
    public void Broken_installed_home_does_not_block_complete_matching_manual_archives()
    {
        _ = Archive("Device", "1.0.0");
        var home = AuthoringBuildSnapshotTests.Temp();
        var folder = Path.Combine(home, "Packages", "Device"); _ = Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "package.xml"), "<Package Name=\"Device\" Version=\"1.0.0\"><Files><File Path=\"missing.dll\"/></Files></Package>");
        var inventory = new OfflineBenchPackageInventory(_owned, Linux, default);
        inventory.AddFolder(_archives, 0); inventory.AddInstalledHome(home);
        Assert.Equal("Device", Assert.Single(new OfflineBenchPackageResolver(inventory, Linux, default).Resolve(Manifest(("Device", "^1.0.0")))).Name);
    }

    [Fact]
    public void Same_bytes_at_different_deployment_paths_are_ambiguous_releases()
    {
        _ = Archive("Device", "1.0.0", suffix: "scoped");
        _ = Archive("Device", "1.0.0", suffix: "root", payloadPath: "payload.txt");
        Assert.Contains("Ambiguous", Assert.Throws<AuthoringWorkspaceException>(() => Resolve(Manifest(("Device", "^1.0.0")))).Message);
    }

    [Fact]
    public void Captured_input_that_grows_past_limit_is_rejected_by_streaming_recheck()
    {
        var path = Path.Combine(_archives, "input.bin"); File.WriteAllBytes(path, [1, 2, 3]);
        var inventory = new OfflineBenchPackageInventory(_owned, Linux, default, maximumBytes: 1024);
        _ = inventory.Capture(path);
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Write)) file.SetLength(2048);
        Assert.Contains("size limit", Assert.Throws<AuthoringWorkspaceException>(inventory.Recheck).Message);
        Assert.Contains("size limit", Assert.Throws<AuthoringWorkspaceException>(() => inventory.Capture(path)).Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Successful_bundle_has_checked_program_exact_archives_and_independent_host_validation(bool proportional)
    {
        var workspace = SavedProgram(constrained: true, proportional: proportional);
        var archive = Archive("Device", "1.0.0", dependencies: [("Support", "^1.0.0")]);
        _ = Archive("Support", "1.0.0"); _ = Archive("Unrelated", "1.0.0");
        var result = ExportApproved(workspace, "offline-device", _output, Linux with { PackageDirectory = _archives });
        var verified = ValidateApproved(result.Directory, "Linux", "x64");
        Assert.Equal(result.Manifest.ExportId, verified.ExportId);
        Assert.Contains(verified.Packages, package => package.Name == "Device");
        Assert.Contains(verified.Packages, package => package.Name == "Support");
        Assert.Contains(verified.Packages, package => package.Name == "OpenTAP");
        Assert.Contains(verified.Requirements, requirement => requirement.Name == "OpenTAP");
        Assert.DoesNotContain(verified.Packages, package => package.Name == "Unrelated");
        Assert.Equal(File.ReadAllBytes(archive), File.ReadAllBytes(Path.Combine(result.Directory, verified.Packages.Single(package => package.Name == "Device").Path)));
        var plan = Path.Combine(result.Directory, OfflineBenchBundle.ProgramDirectory("offline-device"), "offline-device.TapPlan");
        var receipt = BenchProgramHandoff.ValidateProgram(plan)!;
        Assert.Equal("offline-device", receipt.PlanId);
        Assert.Equal(proportional ? "session-fields-v2+spectrum-frequency-v2" : "session-fields-v2", receipt.RequiredOperatorCapability);
        Assert.Contains("fresh", File.ReadAllText(Path.Combine(result.Directory, "README.txt")), StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(workspace.Root, ".authoring", "opentap")));
    }

    [Fact]
    public void Export_requires_the_exact_approved_home_inventory_before_collecting_plugins()
    {
        var workspace = SavedProgram(includeEmbeddedArchives: OperatingSystem.IsWindows() || OperatingSystem.IsMacOS());
        _ = Archive("Device", "1.0.0");
        var home = AuthoringBuildSnapshotTests.Home(workspace with { Manifest = new AuthoringManifest() });
        var approval = AuthoringMachinePolicyFixture.ApproveHome(workspace.Root, home.Root);
        var options = new OfflineBenchExportOptions("Linux", "x64", _archives, home.Root)
        {
            ApprovalPolicy = approval,
        };

        File.WriteAllText(Path.Combine(home.Root, "unapproved-plugin.dll"), "unapproved executable bytes");
        var rejected = Assert.Throws<AuthoringWorkspaceException>(() => OfflineBenchBundleExporter.Export(
            workspace, "offline-device", _output, options));
        Assert.Contains("exact OpenTAP home inventory", rejected.Message);
        Assert.DoesNotContain(Directory.EnumerateDirectories(_output),
            directory => !Path.GetFileName(directory).StartsWith('.'));

        File.Delete(Path.Combine(home.Root, "unapproved-plugin.dll"));
        var result = OfflineBenchBundleExporter.Export(workspace, "offline-device", _output, options);
        Assert.Equal("offline-device", result.Manifest.PlanId);
    }

    [Fact]
    public void Compiled_package_roots_are_required_even_when_not_declared_in_the_workspace_manifest()
    {
        var workspace = SavedProgram(); _ = Archive("Device", "1.0.0");
        Assert.DoesNotContain(workspace.Manifest.Dependencies, dependency => dependency.Package == "OpenTAP");
        var result = ExportApproved(workspace, "offline-device", _output, Linux with { PackageDirectory = _archives });
        Assert.Contains(result.Manifest.Packages, package => package.Name == "OpenTAP");
        foreach (var path in Directory.EnumerateFiles(_archives, "OpenTAP*.TapPackage")) File.Delete(path);
        var prior = File.ReadAllBytes(Path.Combine(result.Directory, OfflineBenchBundle.ManifestFileName));
        Assert.Contains("OpenTAP", Assert.Throws<AuthoringWorkspaceException>(() => ExportApproved(workspace,
            "offline-device", _output, Linux with { PackageDirectory = _archives })).Message);
        Assert.Equal(prior, File.ReadAllBytes(Path.Combine(result.Directory, OfflineBenchBundle.ManifestFileName)));
    }

    [Fact]
    public void Manifest_and_compiled_package_constraints_are_both_enforced()
    {
        var workspace = SavedProgram(); _ = Archive("Device", "1.0.0");
        workspace.Manifest.Dependencies.Add(new() { Package = "OpenTAP", Version = "^0.0.1" });
        AuthoringWorkspaceLoader.SaveManifest(workspace.Root, workspace.Manifest);
        _ = Assert.Throws<AuthoringWorkspaceException>(() => ExportApproved(workspace,
            "offline-device", _output, Linux with { PackageDirectory = _archives }));
        Assert.DoesNotContain(Directory.EnumerateDirectories(_output), directory => !Path.GetFileName(directory).StartsWith('.'));
    }

    [Fact]
    public void Installed_executable_modes_are_preserved_and_mode_only_releases_are_ambiguous()
    {
        if (OperatingSystem.IsWindows()) return;
        var workspace = SavedProgram();
        var home = AuthoringBuildSnapshotTests.Home(workspace with { Manifest = new AuthoringManifest() });
        var helper = Path.Combine(home.Root, "Packages", "Native helper", "helper");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(helper)!); File.WriteAllText(helper, "#!/bin/sh\nexit 0\n");
        var executableMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(helper, executableMode);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(helper)!, "package.xml"), $"<Package Name=\"Native helper\" Version=\"1.0.0\" OS=\"{OfflineBenchBundle.CurrentOS}\" Architecture=\"{OfflineBenchBundle.CurrentArchitecture}\"><Files><File Path=\"Packages/Native helper/helper\"/></Files></Package>");
        var options = new OfflineBenchExportOptions(OfflineBenchBundle.CurrentOS, OfflineBenchBundle.CurrentArchitecture);
        var inventory = new OfflineBenchPackageInventory(_owned, options, default); inventory.AddInstalledHome(home.Root);
        var package = Assert.Single(new OfflineBenchPackageResolver(inventory, options, default).Resolve(Manifest(("Native helper", "^1.0.0"))));
        using (var zip = ZipFile.OpenRead(package.Archive))
            Assert.Equal((int)executableMode, (zip.GetEntry("Packages/Native helper/helper")!.ExternalAttributes >> 16) & 0x1FF);
        var nonExecutable = Path.Combine(_archives, "non-executable.TapPackage"); File.Copy(package.Archive, nonExecutable);
        using (var zip = ZipFile.Open(nonExecutable, ZipArchiveMode.Update)) zip.GetEntry("Packages/Native helper/helper")!.ExternalAttributes = (0x8000 | 0x1A4) << 16;
        var other = Path.Combine(_archives, "executable.TapPackage"); File.Copy(package.Archive, other);
        inventory = new OfflineBenchPackageInventory(_owned, options, default); inventory.AddFolder(_archives, 0);
        Assert.Contains("Ambiguous", Assert.Throws<AuthoringWorkspaceException>(() => new OfflineBenchPackageResolver(inventory, options, default).Resolve(Manifest(("Native helper", "^1.0.0")))).Message);
    }

    [Fact]
    public void Genuine_installed_OpenTAP_release_exports_with_its_declared_tap_permission_without_running_actions()
    {
        if (!OperatingSystem.IsLinux()) return;
        var workspace = SavedProgram(includeEmbeddedArchives: false); _ = Archive("Device", "1.0.0");
        var home = AuthoringBuildSnapshotTests.Home(workspace with { Manifest = new AuthoringManifest() });
        var metadataPath = Path.Combine(home.Root, "Packages", "OpenTAP", "package.xml");
        var metadata = File.ReadAllBytes(metadataPath);
        Assert.Contains("PackageActionExtensions", Encoding.UTF8.GetString(metadata));
        var tap = Path.Combine(home.Root, "tap");
        var nonExecutable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        File.SetUnixFileMode(tap, nonExecutable);
        var tapBytes = File.ReadAllBytes(tap);
        var options = new OfflineBenchExportOptions(OfflineBenchBundle.CurrentOS, OfflineBenchBundle.CurrentArchitecture,
            PackageDirectory: _archives, OpenTapHomeDirectory: home.Root);
        var result = ExportApproved(workspace, "offline-device", _output, options);
        var engine = Assert.Single(result.Manifest.Packages, package => package.Name == "OpenTAP");
        using (var zip = ZipFile.OpenRead(Path.Combine(result.Directory, engine.Path)))
        {
            var entry = zip.GetEntry("tap"); Assert.NotNull(entry);
            Assert.Equal(0x49, (entry.ExternalAttributes >> 16) & 0x49);
            using var input = entry.Open(); using var bytes = new MemoryStream(); input.CopyTo(bytes);
            Assert.Equal(tapBytes, bytes.ToArray());
        }
        Assert.Equal(metadata, File.ReadAllBytes(metadataPath));
        Assert.Equal(tapBytes, File.ReadAllBytes(tap));
        Assert.Equal(nonExecutable, File.GetUnixFileMode(tap));
        _ = ValidateApproved(result.Directory, options.TargetOS, options.TargetArchitecture);
    }

    [Theory]
    [InlineData("Windows", 0x1ED, 0x1A4)]
    [InlineData("Linux", 0, 0x1A4)]
    public void Equivalent_target_permission_modes_do_not_create_false_release_ambiguity(string os, int firstMode, int secondMode)
    {
        var first = Archive("Helper", "1.0.0", os: os, suffix: "first", payloadPath: "Packages/Helper/helper");
        var second = Archive("Helper", "1.0.0", os: os, suffix: "second", payloadPath: "Packages/Helper/helper");
        SetMode(first, firstMode); SetMode(second, secondMode);
        var options = new OfflineBenchExportOptions(os, "x64");
        var inventory = new OfflineBenchPackageInventory(_owned, options, default); inventory.AddFolder(_archives, 0);
        var result = new OfflineBenchPackageResolver(inventory, options, default).Resolve(Manifest(("Helper", "^1.0.0")));
        Assert.Equal("Helper", Assert.Single(result).Name);

        static void SetMode(string path, int mode)
        {
            using var archive = ZipFile.Open(path, ZipArchiveMode.Update);
            archive.GetEntry("Packages/Helper/helper")!.ExternalAttributes = (0x8000 | mode) << 16;
        }
    }

    [Fact]
    public void Cancellation_changed_owner_and_tampered_prior_bundle_preserve_prior_output()
    {
        var workspace = SavedProgram(); _ = Archive("Device", "1.0.0");
        var options = Linux with { PackageDirectory = _archives };
        var first = ExportApproved(workspace, "offline-device", _output, options);
        var manifest = Path.Combine(first.Directory, OfflineBenchBundle.ManifestFileName);
        var before = File.ReadAllBytes(manifest);
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        _ = Assert.Throws<OperationCanceledException>(() => ExportApproved(workspace, "offline-device", _output, options, cancellationToken: canceled.Token));
        _ = Assert.Throws<AuthoringWorkspaceException>(() => ExportApproved(workspace, "offline-device", _output, options, () => false));
        Assert.Equal(before, File.ReadAllBytes(manifest));
        var unrelated = Path.Combine(first.Directory, "keep.txt"); File.WriteAllText(unrelated, "retain");
        _ = Assert.Throws<InvalidDataException>(() => ExportApproved(workspace, "offline-device", _output, options));
        Assert.Equal("retain", File.ReadAllText(unrelated)); Assert.Equal(before, File.ReadAllBytes(manifest));
    }

    [Fact]
    public void Only_intact_owned_bundles_are_replaced_and_input_changes_before_publication_preserve_them()
    {
        var workspace = SavedProgram(); var archive = Archive("Device", "1.0.0");
        var options = Linux with { PackageDirectory = _archives };
        var first = ExportApproved(workspace, "offline-device", _output, options);
        var second = ExportApproved(workspace, "offline-device", _output, options);
        Assert.Equal(first.Directory, second.Directory);
        Assert.NotEqual(first.Manifest.ExportId, second.Manifest.ExportId);
        var path = Path.Combine(second.Directory, OfflineBenchBundle.ManifestFileName);
        var retained = File.ReadAllBytes(path);
        var changed = false;
        _ = Assert.Throws<AuthoringWorkspaceException>(() => ExportApproved(workspace, "offline-device", _output, options, () =>
        {
            if (!changed && Directory.EnumerateDirectories(_output, ".offline-stage-*").Any(stage => Directory.Exists(Path.Combine(stage, "packages"))
                && Directory.EnumerateFiles(Path.Combine(stage, "packages")).Any()))
            {
                File.AppendAllText(archive, "changed after owned snapshot"); changed = true;
            }
            return true;
        }));
        Assert.True(changed);
        Assert.Equal(retained, File.ReadAllBytes(path));
        Assert.Equal(second.Manifest.ExportId, OfflineBenchBundle.ValidateForExport(second.Directory, "Linux", "x64").ExportId);
        Assert.DoesNotContain(Directory.EnumerateDirectories(_output), directory => Path.GetFileName(directory).StartsWith(".offline-", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("MacOS", "arm64")]
    [InlineData("Windows", "x86")]
    public void Unsupported_targets_are_refused_before_any_publication(string os, string architecture)
    {
        _ = Assert.Throws<AuthoringWorkspaceException>(() => ExportApproved(SavedProgram(), "offline-device", _output, new(os, architecture)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_output));
    }

    private IReadOnlyList<OfflineBenchCandidate> Resolve(AuthoringManifest manifest)
    {
        var inventory = new OfflineBenchPackageInventory(_owned, Linux, default); inventory.AddFolder(_archives, 0);
        return new OfflineBenchPackageResolver(inventory, Linux, default).Resolve(manifest);
    }

    private static OfflineBenchBundleManifest ValidateApproved(string directory, string targetOS, string targetArchitecture)
    {
        var manifestBytes = File.ReadAllBytes(Path.Combine(directory, OfflineBenchBundle.ManifestFileName));
        var manifest = JsonSerializer.Deserialize(manifestBytes, OfflineBenchJsonContext.Default.OfflineBenchBundleManifest)!;
        var installation = Path.Combine(Path.GetFullPath(directory), "policy-installation");
        var policy = new MachinePolicyV1
        {
            SchemaVersion = 1,
            StationId = "authoring-export-test",
            StationMode = MachinePolicyStore.ProductionMode,
            InstallationDirectory = installation,
            Backend = "fixture",
            ModulePath = Path.Combine(installation, "module.dll"),
            ModuleSha256 = new string('1', 64),
            ApprovedSigners = ["fixture-release"],
            OfflineBundlePins =
            [
                new()
                {
                    ManifestSha256 = Convert.ToHexString(SHA256.HashData(manifestBytes)),
                    Signer = "fixture-release",
                    TargetOS = manifest.TargetOS,
                    TargetArchitecture = manifest.TargetArchitecture,
                    RequiredOperatorBuild = manifest.RequiredOperatorBuild,
                },
            ],
        };
        var policyBytes = JsonSerializer.SerializeToUtf8Bytes(policy, MachinePolicyJsonContext.Default.MachinePolicyV1);
        return OfflineBenchBundle.Validate(directory, MachinePolicyStore.ParseForTests(policyBytes), targetOS, targetArchitecture);
    }

    private static OfflineBenchExportResult ExportApproved(AuthoringWorkspace workspace, string planId,
        string destination, OfflineBenchExportOptions options, Func<bool>? ownerIsCurrent = null,
        CancellationToken cancellationToken = default)
    {
        var home = options.OpenTapHomeDirectory ?? Path.Combine(workspace.Root, ".authoring", "opentap");
        var approval = AuthoringMachinePolicyFixture.ApproveHome(workspace.Root, home);
        return OfflineBenchBundleExporter.Export(workspace, planId, destination,
            options with { ApprovalPolicy = approval }, ownerIsCurrent, cancellationToken);
    }

    private string Archive(string name, string version, string os = "Linux", string architecture = "x64", string payload = "payload",
        (string Name, string Range)[]? dependencies = null, string suffix = "", bool installAction = false, string? payloadPath = null)
    {
        var path = Path.Combine(_archives, name + version + suffix + ".TapPackage");
        var file = payloadPath ?? ("Packages/" + name + "/payload.txt");
        var xml = new XElement("Package", new XAttribute("Name", name), new XAttribute("Version", version), new XAttribute("OS", os), new XAttribute("Architecture", architecture),
            new XElement("Dependencies", (dependencies ?? []).Select(dependency => new XElement("PackageDependency", new XAttribute("Package", dependency.Name), new XAttribute("Version", dependency.Range)))),
            new XElement("Files", new XElement("File", new XAttribute("Path", file))));
        if (installAction) xml.Add(new XElement("InstallAction", "run-something"));
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Write("package.xml", xml.ToString()); Write(file, payload);
        return path;
        void Write(string relative, string contents) { using var writer = new StreamWriter(zip.CreateEntry(relative).Open(), new UTF8Encoding(false)); writer.Write(contents); }
    }

    private static AuthoringManifest Manifest(params (string Name, string Range)[] requirements)
        => new() { Dependencies = [.. requirements.Select(requirement => new AuthoringPackageDependency { Package = requirement.Name, Version = requirement.Range })] };

    [Theory]
    [InlineData(false, "report-plots-v1")]
    [InlineData(true, "report-plots-v1+session-fields-v2")]
    public void Offline_export_preserves_the_plot_policy_requirement(bool constrained, string required)
    {
        var workspace = SavedProgram(plots: true, constrained: constrained);
        _ = Archive("Device", "1.0.0");
        var result = ExportApproved(workspace, "offline-device", _output, Linux with { PackageDirectory = _archives });
        var manifest = OfflineBenchBundle.ValidateForExport(result.Directory, "Linux", "x64");
        var path = Path.Combine(result.Directory, OfflineBenchBundle.ProgramDirectory(manifest.PlanId), manifest.PlanId + ".TapPlan");
        Assert.Equal(required, BenchProgramHandoff.ValidateProgram(path)!.RequiredOperatorCapability);
        Assert.Equal(8, ProgramCatalog.FromFile(path).ReportPlotPolicy?.TypedCap);
    }

    private AuthoringWorkspace SavedProgram(bool includeEmbeddedArchives = true, bool plots = false, bool constrained = false, bool proportional = false)
    {
        var root = AuthoringBuildSnapshotTests.Workspace();
        var path = Path.Combine(root, "offline-device.TapPlan");
        var draft = AuthoringRecipeCatalog.Apply(MockDmmDraftFixture.Create("offline-device"), AuthoringRecipeIds.Acquire);
        if (plots) draft.Sidecar.ReportPlotPolicy = new(TypedCap: 8);
        if (constrained) draft.Sidecar.SessionFields = [new("fixtureId", "Fixture", "string") { Pattern = "F-[0-9]+" }];
        if (proportional)
        {
            draft.Sidecar.SessionFields = [new("f_ref", "Reference", "integer", true) { Unit = "Hz" }];
            draft.Sidecar.SpectrumEnvelopes = [new("harmonic", 1, "trace", "dBV", "Test", DateTimeOffset.UnixEpoch,
                "Track reference", [new(100, 0, -1, 1), new(200, 0, -1, 1)], [new("Band", 100, 200, 1, 2)])
            {
                FrequencyBinding = new("f_ref", "Hz", 50, 500, 100) { Mode = "proportional" },
            }];
        }
        new PlanCompiler().Save(draft, path);
        // This fixture tests closure from a compiled requirement absent from the
        // workspace manifest. OpenTAP's ambient plugin search depends on test order.
        // Use the actual installed engine version before hashing the checked plan.
        var metadata = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Packages", "OpenTAP", "package.xml"));
        var engineVersion = (string?)metadata.Root?.Attribute("Version");
        Assert.False(string.IsNullOrWhiteSpace(engineVersion));
        var plan = XDocument.Load(path, LoadOptions.PreserveWhitespace);
        var rootElement = plan.Root!;
        var packages = rootElement.Elements().SingleOrDefault(element => element.Name.LocalName == "Package.Dependencies");
        if (packages is null)
        {
            packages = new XElement(rootElement.Name.Namespace + "Package.Dependencies");
            rootElement.Add(packages);
        }
        if (!packages.Elements().Any(element => element.Name.LocalName == "Package" && (string?)element.Attribute("Name") == "OpenTAP"))
        {
            packages.Add(new XElement(packages.Name.Namespace + "Package",
                new XAttribute("Name", "OpenTAP"), new XAttribute("Version", "^" + engineVersion)));
            plan.Save(path, SaveOptions.DisableFormatting);
        }
        // Synthetic data-only archives exercise closure and integrity only; the
        // joined runtime proof separately uses genuine published release payload.
        foreach (var dependency in XDocument.Load(path).Descendants().Where(element => includeEmbeddedArchives && element.Name.LocalName == "Package" && element.Parent?.Name.LocalName == "Package.Dependencies"))
        {
            var name = (string)dependency.Attribute("Name")!;
            var range = (string)dependency.Attribute("Version")!;
            var version = System.Text.RegularExpressions.Regex.Match(range, @"\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.+-]+)?").Value;
            if (string.IsNullOrEmpty(version)) version = "1.0.0";
            if (!File.Exists(Path.Combine(_archives, name + version + ".TapPackage"))) _ = Archive(name, version);
        }
        new AuthoringDocumentStore(root).Save(AuthoringDocumentDto.FromDraft(draft, revision: 1,
            compiledPlanHash: AuthoringDocumentStore.ComputeHash(path), compiledSidecarHash: AuthoringDocumentStore.ComputeHash(PlanCompiler.SidecarPath(path))));
        var workspace = AuthoringWorkspaceLoader.Load(root);
        workspace.Manifest.Dependencies = [new() { Package = "Device", Version = "^1.0.0" }];
        workspace.Manifest.OptionalDependencies = []; workspace.Manifest.PluginProjects = [];
        AuthoringWorkspaceLoader.SaveManifest(root, workspace.Manifest);
        return AuthoringWorkspaceLoader.Load(root);
    }

    public void Dispose() => AuthoringBuildSnapshotTests.CleanupOwnedFixtures();
}
