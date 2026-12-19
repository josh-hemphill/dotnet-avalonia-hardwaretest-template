using HardwareTest.Authoring;
using Xunit;

namespace HardwareTest.Authoring.Tests;

public sealed class AuthoringWorkspaceLoaderTests
{
    [Fact]
    public void Load_template_workspace_lists_top_level_tap_plans_without_fixtures()
    {
        var root = Path.Combine(FindRepoRoot(), "plans", "opentap");
        var workspace = AuthoringWorkspaceLoader.Load(root);

        Assert.False(workspace.IsReadOnly);
        Assert.Equal(AuthoringSchemaVersions.Manifest, workspace.Manifest.SchemaVersion);
        Assert.Equal("HardwareTest Template Program", workspace.Manifest.Package.Name);
        Assert.Equal(".", workspace.Manifest.PlansDirectory);
        Assert.Equal(
            ["OpenTAP", "HardwareTest Basic", "HardwareTest Mixins"],
            [.. workspace.Manifest.Dependencies.Select(d => d.Package)]);
        Assert.DoesNotContain(
            workspace.Manifest.Dependencies,
            d => d.Package.Contains("InstrumentComponents", StringComparison.OrdinalIgnoreCase));

        var names = workspace.TapPlanPaths
            .Select(path => Path.GetFileName(path) ?? string.Empty)
            .ToArray();
        Assert.Contains("sample.TapPlan", names);
        Assert.Contains("board-demo.TapPlan", names);
        Assert.DoesNotContain(names, n => n.Contains("hang-forever", StringComparison.OrdinalIgnoreCase));
        var expectedDir = Path.GetFullPath(root);
        Assert.All(workspace.TapPlanPaths, path => Assert.Equal(expectedDir, Path.GetDirectoryName(path)));
        Assert.Equal("recordings", workspace.Manifest.RecordingsDirectory);
    }

    [Fact]
    public void Blank_plans_directory_defaults_to_plans()
    {
        Assert.Equal(AuthoringManifest.DefaultPlansDirectory, AuthoringManifest.RelativePlansDirectory(null));
        Assert.Equal(AuthoringManifest.DefaultPlansDirectory, AuthoringManifest.RelativePlansDirectory("  "));
        Assert.Equal("custom", AuthoringManifest.RelativePlansDirectory(" custom "));
    }

    [Fact]
    public void Load_rejects_absolute_plans_directory_outside_workspace()
    {
        var root = NewTempDir();
        var outside = NewTempDir();
        AuthoringWorkspaceLoader.SaveManifest(root, new AuthoringManifest
        {
            SchemaVersion = AuthoringSchemaVersions.Manifest,
            PlansDirectory = outside,
        });

        var error = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringWorkspaceLoader.Load(root));

        Assert.Contains("relative path", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_rejects_parent_relative_plans_directory_outside_workspace()
    {
        var parent = NewTempDir();
        var root = Path.Combine(parent, "workspace");
        var outside = Path.Combine(parent, "outside");
        _ = Directory.CreateDirectory(root);
        _ = Directory.CreateDirectory(outside);
        AuthoringWorkspaceLoader.SaveManifest(root, new AuthoringManifest
        {
            SchemaVersion = AuthoringSchemaVersions.Manifest,
            PlansDirectory = Path.Combine("..", "outside"),
        });

        var error = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringWorkspaceLoader.Load(root));

        Assert.Contains("parent traversal", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_rejects_plans_directory_link_outside_workspace()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = NewTempDir();
        var outside = NewTempDir();
        _ = Directory.CreateSymbolicLink(Path.Combine(root, "linked-plans"), outside);
        AuthoringWorkspaceLoader.SaveManifest(root, new AuthoringManifest
        {
            SchemaVersion = AuthoringSchemaVersions.Manifest,
            PlansDirectory = "linked-plans",
        });

        var error = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringWorkspaceLoader.Load(root));

        Assert.Contains("BUILD_CONTAINMENT", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_rejects_plans_directory_replaced_after_manifest_is_opened()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = NewTempDir();
        var plans = Path.Combine(root, "plans");
        var retained = Path.Combine(root, "retained-plans");
        var outside = NewTempDir();
        _ = Directory.CreateDirectory(plans);
        File.WriteAllText(Path.Combine(plans, "original.TapPlan"), "contained");
        File.WriteAllText(Path.Combine(outside, "outside.TapPlan"), "outside");
        AuthoringWorkspaceLoader.SaveManifest(root, new AuthoringManifest
        {
            SchemaVersion = AuthoringSchemaVersions.Manifest,
            PlansDirectory = "plans",
        });
        var replaced = false;

        var error = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringWorkspaceLoader.Load(root, boundary =>
        {
            if (replaced || boundary.Stage != AuthoringCaptureStages.FileOpened
                || boundary.RelativePath != AuthoringWorkspaceLoader.ManifestFileName) return;
            replaced = true;
            Directory.Move(plans, retained);
            _ = Directory.CreateSymbolicLink(plans, outside);
        }));

        Assert.True(replaced);
        Assert.Contains("BUILD_CONTAINMENT", error.ToString(), StringComparison.Ordinal);
        Assert.Equal("contained", File.ReadAllText(Path.Combine(retained, "original.TapPlan")));
    }

    [Fact]
    public void Capture_and_pack_revalidate_mutated_plans_directory()
    {
        var root = NewTempDir();
        _ = Directory.CreateDirectory(Path.Combine(root, "plans"));
        AuthoringWorkspaceLoader.SaveManifest(root, new AuthoringManifest
        {
            SchemaVersion = AuthoringSchemaVersions.Manifest,
            PlansDirectory = "plans",
        });
        var workspace = AuthoringWorkspaceLoader.Load(root);
        workspace.Manifest.PlansDirectory = NewTempDir();

        Assert.Contains("relative path", Assert.Throws<AuthoringWorkspaceException>(() =>
            AuthoringBuildService.PlansRoot(workspace)).Message, StringComparison.Ordinal);
        Assert.Contains("relative path", Assert.Throws<AuthoringWorkspaceException>(() =>
            WorkspacePacker.IsWritableWorkspace(workspace)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_accepts_contained_plans_directory_and_declared_asset()
    {
        var root = NewTempDir();
        var plans = Path.Combine(root, "plans", "nested");
        var asset = Path.Combine(plans, "assets", "report.txt");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(asset)!);
        File.WriteAllText(Path.Combine(plans, "sample.TapPlan"), "<TestPlan />");
        File.WriteAllText(asset, "report");
        AuthoringWorkspaceLoader.SaveManifest(root, new AuthoringManifest
        {
            SchemaVersion = AuthoringSchemaVersions.Manifest,
            PlansDirectory = Path.Combine("plans", "nested"),
            ProgramAssets = new(StringComparer.OrdinalIgnoreCase)
            {
                ["sample"] = ["assets/report.txt"],
            },
        });

        var workspace = AuthoringWorkspaceLoader.Load(root);

        Assert.Equal(Path.Combine(plans, "sample.TapPlan"), Assert.Single(workspace.TapPlanPaths));
        Assert.Equal(asset, AuthoringProgramAssets.ResolvePath(AuthoringBuildService.PlansRoot(workspace),
            Assert.Single(AuthoringProgramAssets.Included(workspace))));
    }

    [Fact]
    public void Load_rejects_missing_manifest()
    {
        var dir = NewTempDir();
        var ex = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringWorkspaceLoader.Load(dir));
        Assert.Contains("Missing authoring.json", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_rejects_unknown_property()
    {
        var dir = NewTempDir();
        WriteManifest(
            dir,
            """
            {
              "schemaVersion": 2,
              "displayName": "x",
              "plansDirectory": ".",
              "extraField": true
            }
            """);
        var ex = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringWorkspaceLoader.Load(dir));
        Assert.Contains("Unknown property 'extraField'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_rejects_missing_schema_version()
    {
        var dir = NewTempDir();
        WriteManifest(
            dir,
            """
            {
              "displayName": "x",
              "plansDirectory": "."
            }
            """);
        var ex = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringWorkspaceLoader.Load(dir));
        Assert.Contains("schemaVersion", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_future_schema_is_read_only_and_save_fails()
    {
        var dir = NewTempDir();
        WriteManifest(
            dir,
            """
            {
              "schemaVersion": 999,
              "displayName": "future",
              "plansDirectory": ".",
              "futureOnly": "ok"
            }
            """);

        var workspace = AuthoringWorkspaceLoader.Load(dir);
        Assert.True(workspace.IsReadOnly);
        Assert.Equal(999, workspace.Manifest.SchemaVersion);

        var ex = Assert.Throws<AuthoringWorkspaceException>(
            () => AuthoringWorkspaceLoader.SaveManifest(dir, workspace.Manifest));
        Assert.Contains("future-schema", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Save_current_schema_round_trips()
    {
        var dir = NewTempDir();
        var manifest = new AuthoringManifest
        {
            SchemaVersion = AuthoringSchemaVersions.Manifest,
            DisplayName = "Round trip",
            PlansDirectory = ".",
            Package = new AuthoringPackageSpec
            {
                Name = "RoundTrip Programs",
                Version = "1.2.3",
            },
            Dependencies =
            [
                new AuthoringPackageDependency { Package = "OpenTAP", Version = "^9.32.2" },
            ],
            IncludeTui = true,
        };

        AuthoringWorkspaceLoader.SaveManifest(dir, manifest);
        var loaded = AuthoringWorkspaceLoader.Load(dir);
        Assert.Equal(AuthoringSchemaVersions.Manifest, loaded.Manifest.SchemaVersion);
        Assert.Equal("Round trip", loaded.Manifest.DisplayName);
        Assert.Equal("RoundTrip Programs", loaded.Manifest.Package.Name);
        Assert.Empty(loaded.TapPlanPaths);

        File.WriteAllText(Path.Combine(dir, "only.TapPlan"), "<TestPlan />");
        loaded = AuthoringWorkspaceLoader.Load(dir);
        Assert.Equal("only.TapPlan", Path.GetFileName(loaded.TapPlanPaths.Single()));
    }

    [Fact]
    public void Save_round_trips_workspace_catalogs()
    {
        var dir = NewTempDir();
        AuthoringWorkspaceLoader.SaveManifest(
            dir,
            new AuthoringManifest
            {
                SchemaVersion = AuthoringSchemaVersions.Manifest,
                DisplayName = "Catalogs",
                PlansDirectory = ".",
                Catalogs = new AuthoringWorkspaceCatalogs
                {
                    ReportKinds = ["traceability"],
                    ProgramKinds = ["incomingInspect"],
                    InstrumentSlotNames = ["SCOPE"],
                    RequiredFields = ["fixtureId"],
                },
            });
        var loaded = AuthoringWorkspaceLoader.Load(dir);
        Assert.Equal(["traceability"], loaded.Manifest.Catalogs!.ReportKinds);
        Assert.Equal(["incomingInspect"], loaded.Manifest.Catalogs.ProgramKinds);
        Assert.Equal(["SCOPE"], loaded.Manifest.Catalogs.InstrumentSlotNames);
        Assert.Equal(["fixtureId"], loaded.Manifest.Catalogs.RequiredFields);
    }

    [Fact]
    public void Save_does_not_write_future_schema_version()
    {
        var dir = NewTempDir();
        var ex = Assert.Throws<AuthoringWorkspaceException>(
            () => AuthoringWorkspaceLoader.SaveManifest(
                dir,
                new AuthoringManifest { SchemaVersion = AuthoringSchemaVersions.Manifest + 1, PlansDirectory = "." }));
        Assert.Contains("Cannot write", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Older_manifest_load_and_save_are_rejected_without_changing_bytes()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, AuthoringWorkspaceLoader.ManifestFileName);
        WriteManifest(dir, """{ "schemaVersion": 1, "displayName": "older", "plansDirectory": "." }""" + "\r\n");
        var original = File.ReadAllBytes(path);

        var error = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringWorkspaceLoader.Load(dir));
        Assert.Contains("requires schema 2", error.Message, StringComparison.Ordinal);
        _ = Assert.Throws<AuthoringWorkspaceException>(() =>
            AuthoringWorkspaceLoader.SaveManifest(dir, new AuthoringManifest { SchemaVersion = AuthoringSchemaVersions.Manifest, DisplayName = "replacement" }));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal([path], Directory.GetFiles(dir));
    }

    [Fact]
    public void Older_manifest_save_never_creates_a_destination()
    {
        var parent = NewTempDir();
        var destination = Path.Combine(parent, "new-workspace");
        _ = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringWorkspaceLoader.SaveManifest(
            destination, new AuthoringManifest { SchemaVersion = 1 }));
        Assert.False(Directory.Exists(destination));
        Assert.Empty(Directory.GetFileSystemEntries(parent));
    }

    [Fact]
    public void Older_manifest_request_cannot_replace_current_manifest_or_create_backups()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, AuthoringWorkspaceLoader.ManifestFileName);
        WriteManifest(dir, """{ "schemaVersion": 2, "displayName": "current", "plansDirectory": "." }""" + "\r\n");
        var original = File.ReadAllBytes(path);

        _ = Assert.Throws<AuthoringWorkspaceException>(() => AuthoringWorkspaceLoader.SaveManifest(
            dir, new AuthoringManifest { SchemaVersion = 1, DisplayName = "older request" }));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal([path], Directory.GetFiles(dir));
    }

    [Fact]
    public void Current_manifest_failed_replacement_preserves_original_and_cleans_temporary_file()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, AuthoringWorkspaceLoader.ManifestFileName);
        WriteManifest(dir, """{ "schemaVersion": 2, "plansDirectory": "." }""");
        var original = File.ReadAllBytes(path);
        var failure = new IOException("Injected manifest replacement failure.");

        Assert.Same(failure, Assert.Throws<IOException>(() => AuthoringWorkspaceLoader.SaveManifest(
            dir, new AuthoringManifest { SchemaVersion = AuthoringSchemaVersions.Manifest, DisplayName = "replacement" }, (_, _) => throw failure)));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal([path], Directory.GetFiles(dir));
    }

    [Fact]
    public void Load_and_save_leave_future_schema_bytes_unchanged()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, AuthoringWorkspaceLoader.ManifestFileName);
        WriteManifest(dir, """{ "schemaVersion": 999, "plansDirectory": ".", "unknownFuture": [3, 2, 1] }""" + "\r\n");
        var original = File.ReadAllBytes(path);

        Assert.True(AuthoringWorkspaceLoader.Load(dir).IsReadOnly);
        _ = Assert.Throws<AuthoringWorkspaceException>(() =>
            AuthoringWorkspaceLoader.SaveManifest(dir, new AuthoringManifest { SchemaVersion = AuthoringSchemaVersions.Manifest }));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal([path], Directory.GetFiles(dir));
    }

    private static void WriteManifest(string dir, string json)
        => File.WriteAllText(Path.Combine(dir, AuthoringWorkspaceLoader.ManifestFileName), json);

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ht-authoring-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        return dir;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (dir.EnumerateFiles("dirs.proj").Any())
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException(
            $"Could not locate dirs.proj above '{AppContext.BaseDirectory}'.");
    }
}
