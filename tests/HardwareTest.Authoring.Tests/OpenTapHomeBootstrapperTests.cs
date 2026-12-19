using System.IO.Compression;
using System.Text;
using HardwareTest.Authoring;
using Xunit;

namespace HardwareTest.Authoring.Tests;

[Collection("AuthoringOpenTap")]
public sealed class OpenTapHomeBootstrapperTests
{
    [Fact]
    public void Bootstrap_unknown_package_preserves_selected_home()
    {
        var workspaceRoot = NewTempDir();
        var homeRoot = NewTempDir();
        File.WriteAllText(Path.Combine(homeRoot, "preserved.txt"), "selected home");
        var workspace = new AuthoringWorkspace(workspaceRoot, new AuthoringManifest
        {
            Dependencies = [new() { Package = "Unavailable test package", Version = "^0.1.0" }]
        }, []);

        var error = Assert.Throws<AuthoringWorkspaceException>(() => new OpenTapHomeBootstrapper().Bootstrap(
            workspace, new BootstrapOptions { HomeDirectory = homeRoot, Offline = true }));

        Assert.Contains("Unavailable test package", error.Message);
        Assert.Equal(["preserved.txt"], [.. Directory.GetFiles(homeRoot, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(homeRoot, path))]);
        Assert.Equal("selected home", File.ReadAllText(Path.Combine(homeRoot, "preserved.txt")));
    }

    [Fact]
    public void Bootstrap_template_installs_current_basic_and_mixins()
    {
        var workspace = AuthoringWorkspaceLoader.Load(Path.Combine(FindRepoRoot(), "plans", "opentap"));
        var homeDir = NewTempDir();
        var home = new OpenTapHomeBootstrapper().Bootstrap(
            workspace,
            new BootstrapOptions { HomeDirectory = homeDir, Offline = true });

        Assert.Equal(Path.GetFullPath(homeDir), home.Root);
        var names = OpenTapHomeBootstrapper.ListInstalledPackages(home)
            .Select(p => p.Name)
            .ToArray();
        Assert.Contains("OpenTAP", names);
        Assert.Contains("HardwareTest Basic", names);
        Assert.Contains("HardwareTest Mixins", names);
        Assert.DoesNotContain("InstrumentComponents.OpenTap", names);
        Assert.True(File.Exists(Path.Combine(home.Root, "Packages", "HardwareTest Basic", "HardwareTest.OpenTap.Plugins.Basic.dll")));
        Assert.True(File.Exists(Path.Combine(home.Root, "Packages", "HardwareTest Mixins", "HardwareTest.OpenTap.Plugins.Mixins.dll")));
        Assert.True(File.Exists(Path.Combine(home.Root, "OpenTap.dll")));
    }

    [Fact]
    public void Bootstrap_installs_bundled_instrument_components_offline_without_a_path()
    {
        var previous = Environment.GetEnvironmentVariable("HARDWARETEST_INSTRUMENT_COMPONENTS_PACKAGE");
        Environment.SetEnvironmentVariable("HARDWARETEST_INSTRUMENT_COMPONENTS_PACKAGE", null);
        try
        {
            var dir = NewTempDir();
            _ = Directory.CreateDirectory(Path.Combine(dir, "plans"));
            File.WriteAllText(
                Path.Combine(dir, "authoring.json"),
                """
                {
                  "schemaVersion": 2,
                  "displayName": "Needs IC",
                  "plansDirectory": "plans",
                  "package": { "name": "Needs IC", "version": "0.1.0" },
                  "dependencies": [
                    { "package": "OpenTAP", "version": "^9.32.2" },
                    { "package": "HardwareTest Basic", "version": "^0.1.0" },
                    { "package": "HardwareTest Mixins", "version": "^0.1.0" },
                    { "package": "InstrumentComponents.OpenTap", "version": "0.4.0-alpha.2" }
                  ],
                  "includeTui": false
                }
                """.Replace("0.4.0-alpha.2", HardwareTest.OpenTap.Host.PublishedInstrumentComponents.BundledVersion));

            var workspace = AuthoringWorkspaceLoader.Load(dir);
            var home = new OpenTapHomeBootstrapper().Bootstrap(workspace,
                new BootstrapOptions { HomeDirectory = NewTempDir(), Offline = true });
            Assert.Contains(OpenTapHomeBootstrapper.ListInstalledPackages(home),
                package => package.Name == HardwareTest.OpenTap.Host.PublishedInstrumentComponents.PackageName && package.Version == HardwareTest.OpenTap.Host.PublishedInstrumentComponents.BundledVersion);
            Assert.True(File.Exists(Path.Combine(home.Root, "InstrumentComponents.OpenTap.dll")));
            var provenance = File.ReadAllText(Path.Combine(home.Root, "Packages", "InstrumentComponents.OpenTap", "hardwaretest-provenance.json"));
            Assert.Contains(HardwareTest.OpenTap.Host.PublishedInstrumentComponents.BundledOrigin, provenance);
            Assert.Contains(HardwareTest.OpenTap.Host.PublishedInstrumentComponents.BundledSha256, provenance);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HARDWARETEST_INSTRUMENT_COMPONENTS_PACKAGE", previous);
        }
    }

    [Fact]
    public void Bootstrap_resolves_instrument_components_path_relative_to_workspace()
    {
        var workspaceRoot = NewTempDir();
        _ = Directory.CreateDirectory(Path.Combine(workspaceRoot, "plans"));
        _ = Directory.CreateDirectory(Path.Combine(workspaceRoot, "packs", "ic"));
        CopyLibraryInput(Path.Combine(workspaceRoot, "packs", "ic"));
        File.WriteAllText(
            Path.Combine(workspaceRoot, "authoring.json"),
            """
            {
              "schemaVersion": 2,
              "displayName": "With IC",
              "plansDirectory": "plans",
              "package": { "name": "With IC", "version": "0.1.0" },
              "instrumentComponentsPackage": "packs/ic",
              "dependencies": [
                { "package": "OpenTAP", "version": "^9.32.2" },
                { "package": "InstrumentComponents.OpenTap", "version": "0.4.0-alpha.2" }
              ]
            }
            """.Replace("0.4.0-alpha.2", HardwareTest.OpenTap.Host.PublishedInstrumentComponents.BundledVersion));

        var workspace = AuthoringWorkspaceLoader.Load(workspaceRoot);
        var developmentRoot = NewTempDir();
        var selected = Path.Combine(developmentRoot, "disposable");
        var policy = AuthoringMachinePolicyFixture.Development(workspaceRoot, developmentRoot);
        var bootstrapper = new OpenTapHomeBootstrapper { ApprovalPolicy = policy };
        var observed = false;
        bootstrapper.WithDevelopmentHome(workspace, new BootstrapOptions
        {
            HomeDirectory = selected, Offline = true, AllowUnsignedDevelopmentPackages = true,
        }, home =>
        {
            observed = true;
            Assert.Contains("InstrumentComponents.OpenTap", OpenTapHomeBootstrapper.ListInstalledPackages(home).Select(p => p.Name));
        });
        Assert.True(observed);
        Assert.False(Directory.Exists(selected));
    }

    [Fact]
    public void Bootstrap_installs_instrument_components_from_unpacked_folder()
    {
        var workspaceRoot = NewTempDir();
        _ = Directory.CreateDirectory(Path.Combine(workspaceRoot, "plans"));
        File.WriteAllText(
            Path.Combine(workspaceRoot, "authoring.json"),
            """
            {
              "schemaVersion": 2,
              "displayName": "With IC",
              "plansDirectory": "plans",
              "package": { "name": "With IC", "version": "0.1.0" },
              "dependencies": [
                { "package": "OpenTAP", "version": "^9.32.2" },
                { "package": "InstrumentComponents.OpenTap", "version": "0.4.0-alpha.2" }
              ]
            }
            """.Replace("0.4.0-alpha.2", HardwareTest.OpenTap.Host.PublishedInstrumentComponents.BundledVersion));
        var icDir = Path.Combine(NewTempDir(), "ic");
        _ = Directory.CreateDirectory(icDir);
        CopyLibraryInput(icDir);

        var workspace = AuthoringWorkspaceLoader.Load(workspaceRoot);
        var developmentRoot = NewTempDir();
        var selected = Path.Combine(developmentRoot, "disposable");
        var policy = AuthoringMachinePolicyFixture.Development(workspaceRoot, developmentRoot);
        var bootstrapper = new OpenTapHomeBootstrapper { ApprovalPolicy = policy };
        var observed = false;
        bootstrapper.WithDevelopmentHome(workspace, new BootstrapOptions
        {
            HomeDirectory = selected, Offline = true, AllowUnsignedDevelopmentPackages = true,
            InstrumentComponentsPackagePath = icDir,
        }, home =>
        {
            observed = true;
            Assert.Contains("InstrumentComponents.OpenTap", OpenTapHomeBootstrapper.ListInstalledPackages(home).Select(p => p.Name));
        });
        Assert.True(observed);
        Assert.False(Directory.Exists(selected));
    }

    private static void CopyLibraryInput(string destination)
    {
        foreach (var file in new[] { "package.xml" }.Concat(PublishedLibraryFixture.PayloadFiles))
            File.Copy(Path.Combine(PublishedLibraryFixture.PackageRoot, file), Path.Combine(destination, file));
    }

    [Fact]
    public void Bootstrap_installs_optional_tui_package_file()
    {
        var workspace = AuthoringWorkspaceLoader.Load(Path.Combine(FindRepoRoot(), "plans", "opentap"));
        var tapPackage = Path.Combine(NewTempDir(), "TUI.TapPackage");
        using (var zip = ZipFile.Open(tapPackage, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("package.xml");
            using var stream = entry.Open();
            var xml = """
                <?xml version="1.0" encoding="UTF-8"?>
                <Package Name="TUI" xmlns="http://opentap.io/schemas/package" Version="1.0.0" />
                """;
            stream.Write(Encoding.UTF8.GetBytes(xml));
        }

        var home = AuthoringMachinePolicyFixture.ForPackages(workspace.Root, (tapPackage, "TUI", "1.0.0")).Bootstrap(
            workspace,
            new BootstrapOptions
            {
                HomeDirectory = NewTempDir(),
                TuiPackagePath = tapPackage,
                Offline = true,
            });

        Assert.Contains("TUI", OpenTapHomeBootstrapper.ListInstalledPackages(home).Select(p => p.Name));
    }

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ht-otaphome-" + Guid.NewGuid().ToString("N"));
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
