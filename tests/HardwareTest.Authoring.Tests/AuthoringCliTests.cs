using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using HardwareTest.MachinePolicy;
using System.IO.Compression;
using HardwareTest.Authoring;
using HardwareTest.OpenTap.Host;
using Xunit;

namespace HardwareTest.Authoring.Tests;

public sealed class AuthoringCliTests
{
    [Fact]
    public void Headless_flags_do_not_include_bare_workspace_path()
    {
        Assert.False(AuthoringCli.IsHeadless(["plans/opentap"]));
        Assert.True(AuthoringCli.IsHeadless(["--help"]));
        Assert.True(AuthoringCli.IsHeadless(["--pack", "plans/opentap", "--out", "dist"]));
        Assert.True(AuthoringCli.IsHeadless(["--validate", "plans/opentap"]));
    }

    [Fact]
    public void Help_prints_usage_and_exits_2()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = AuthoringCli.Run(["--help"], output, error);
        Assert.Equal(AuthoringCli.UsageExitCode, code);
        Assert.Contains("HardwareTest.Authoring --pack", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("--bootstrap", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("--compat", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("--eval-formulas", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Options_remain_case_insensitive()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var code = AuthoringCli.Run(["--HELP"], output, error);

        Assert.Equal(AuthoringCli.UsageExitCode, code);
        Assert.Contains("--bootstrap", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Pack_without_out_is_usage()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = AuthoringCli.Run(["--pack", "plans/opentap"], output, error);
        Assert.Equal(AuthoringCli.UsageExitCode, code);
        Assert.Contains("--out", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Compat_without_workspace_is_usage()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = AuthoringCli.Run(["--compat"], output, error);
        Assert.Equal(AuthoringCli.UsageExitCode, code);
    }

    [Fact]
    public void Eval_formulas_without_workspace_is_usage()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = AuthoringCli.Run(["--eval-formulas"], output, error);
        Assert.Equal(AuthoringCli.UsageExitCode, code);
    }

    [Fact]
    public void Unknown_flag_is_usage()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = AuthoringCli.Run(["--nope"], output, error);
        Assert.Equal(AuthoringCli.UsageExitCode, code);
    }

    [Fact]
    public void ResolveOpenTapHome_prefers_cli_flag_then_prefs_and_fail_closes()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "ht-cli-prefs-" + Guid.NewGuid().ToString("N"),
            AuthoringPreferencesStore.FileName);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var store = new AuthoringPreferencesStore(path);
        store.Load();
        store.Current.OpenTapHomeOverride = "/opt/prefs-home";
        store.Save();

        Assert.Equal("/cli-home", AuthoringCli.ResolveOpenTapHome("/cli-home", store));
        Assert.Equal("/opt/prefs-home", AuthoringCli.ResolveOpenTapHome(null, store));
        Assert.Equal("/opt/prefs-home", AuthoringCli.ResolveOpenTapHome("  ", store));

        File.WriteAllText(path, "{");
        var broken = new AuthoringPreferencesStore(path);
        Assert.Null(AuthoringCli.ResolveOpenTapHome(null, new ThrowingPreferencesStore()));
        _ = Assert.Throws<AuthoringPreferencesException>(broken.Load);
        Assert.Null(AuthoringCli.ResolveOpenTapHome(null, broken));
    }

    private sealed class ThrowingPreferencesStore : IAuthoringPreferencesStore
    {
        public AuthoringPreferences Current => throw new AuthoringPreferencesException("boom");

        public bool IsReadOnly => false;

        public string? Warning => null;

        public string FilePath => "throwing";

        public void Load() => throw new AuthoringPreferencesException("boom");

        public void Save() => throw new AuthoringPreferencesException("boom");
    }
}

[Collection("AuthoringOpenTap")]
public sealed class AuthoringCliOpenTapTests
{
    [Fact]
    public void Validate_template_workspace_succeeds()
    {
        var root = Path.Combine(FindRepoRoot(), "plans", "opentap");
        var output = new StringWriter();
        var error = new StringWriter();
        var code = AuthoringCli.Run(["--validate", root, "--strict"], output, error);
        Assert.Equal(0, code);
        Assert.True(string.IsNullOrWhiteSpace(error.ToString()), error.ToString());
    }

    [Fact]
    public void Offline_bootstrap_requires_and_imports_the_complete_local_package_graph()
    {
        var workspace = CopyTemplateWorkspace();
        var temporary = Directory.CreateTempSubdirectory("ht-cli-local-packs-");
        try
        {
            var root = temporary.FullName;
            var home = Path.Combine(root, "home");
            var package = Path.Combine(root, "device.TapPackage");
            var dependency = Path.Combine(root, "dependency.TapPackage");
            CreateLocalPackage(package, "Device", "<Dependencies><PackageDependency Package=\"Dependency\" Version=\"1.0.0\" /></Dependencies>");
            CreateLocalPackage(dependency, "Dependency", "");
            var approval = AuthoringMachinePolicyFixture.ApprovePackages(root,
                (package, "Device", "1.0.0"), (dependency, "Dependency", "1.0.0"));
            using var output = new StringWriter();
            using var error = new StringWriter();
            string[] args = ["--bootstrap", workspace, "--offline", "--opentap-home", home, "--local-package", package];

            Assert.NotEqual(0, AuthoringCli.Run(args, output, error, approval));
            Assert.Contains("Dependency: required 1.0.0", error.ToString(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(home));
            _ = error.GetStringBuilder().Clear();
            Assert.Equal(0, AuthoringCli.Run([.. args, "--local-package", dependency], output, error, approval));
            Assert.True(File.Exists(Path.Combine(home, "Packages", "Device", "package.xml")), error.ToString());
            Assert.True(File.Exists(Path.Combine(home, "Packages", "Dependency", "package.xml")), error.ToString());
        }
        finally
        {
            temporary.Delete(recursive: true);
            Directory.Delete(workspace, recursive: true);
        }
    }

    private static void CreateLocalPackage(string path, string name, string dependencies)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var payload = $"Packages/{name}/fixture.txt";
        using (var metadata = new StreamWriter(archive.CreateEntry($"Packages/{name}/package.xml").Open()))
        {
            metadata.Write($"""
                <Package Name="{name}" Version="1.0.0" Architecture="AnyCPU">{dependencies}<Files><File Path="{payload}" /></Files></Package>
                """);
        }
        using var file = new StreamWriter(archive.CreateEntry(payload).Open());
        file.Write(name);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("lock")]
    [InlineData("seed")]
    public async Task Protected_stage_runs_bootstrap_and_pack_in_separate_processes(string source)
    {
        var workspace = CopyTemplateWorkspace();
        var root = NewTempDir();
        var app = Path.Combine(root, "app");
        var home = Path.Combine(root, "home");
        var dist = Path.Combine(root, "dist");
        var policyPath = Path.Combine(root, "approved.json");
        var package = Path.Combine(root, "Device.TapPackage");
        var lockPath = Path.Combine(root, "packages.lock.json");
        var rid = RuntimeInformation.RuntimeIdentifier;
        var release = new string('B', 64);
        var exe = OperatingSystem.IsWindows() ? ".exe" : "";
        var tool = Path.Combine(app, "HardwareTest.Authoring.ProcessFixture" + exe);
        var runtime = Path.Combine(app, "tap.dll");
        var host = Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT")
            ?? Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "../../..")), "dotnet" + exe);
        try
        {
            foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(AppContext.BaseDirectory, file);
                if (relative.Split(Path.DirectorySeparatorChar)[0] is "SessionLogs" or "TestResults" or "Settings") continue;
                var copy = Path.Combine(app, relative);
                _ = Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy);
            }
            CreateLocalPackage(package, "Device", "");
            var hash = MachinePolicyInventory.HashFile(package);
            File.WriteAllText(lockPath, $$"""
                {"schemaVersion":1,"rid":"{{rid}}","packages":[{"name":"Device","version":"1.0.0","source":"Device.TapPackage","sha256":"{{hash}}"}]}
                """);
            var control = AuthoringMachinePolicyFixture.ApprovePackages(root, (package, "Device", "1.0.0"));
            var expected = new OpenTapHomeBootstrapper { ApprovalPolicy = control }.Bootstrap(
                AuthoringWorkspaceLoader.Load(workspace), new BootstrapOptions
                {
                    HomeDirectory = source == "seed" ? home : Path.Combine(root, "reference"),
                    Offline = true, LocalPackages = [package],
                });
            var stageDigest = MachinePolicyInventory.HashStage(app);
            MachineAuthoringPin Pin(string path) => new()
            {
                ReleaseSha256 = release, RuntimeIdentifier = rid, Signer = "fixture",
                ToolSha256 = MachinePolicyInventory.HashFile(tool),
                RuntimeSha256 = MachinePolicyInventory.HashFile(runtime),
                BuildHostSha256 = MachinePolicyInventory.HashFile(host),
                StageSha256 = stageDigest, HomeSha256 = MachinePolicyInventory.HashHome(path),
            };
            var installation = Path.Combine(root, "station");
            var policy = new MachinePolicyV1
            {
                SchemaVersion = 1, StationId = "fixture", StationMode = MachinePolicyStore.ProductionMode,
                InstallationDirectory = installation, Backend = "fixture",
                ModulePath = Path.Combine(installation, "module.dll"), ModuleSha256 = new string('1', 64),
                ApprovedSigners = ["fixture"],
                PackagePins = [new() { Name = "Device", Version = "1.0.0", Sha256 = hash, Signer = "fixture" }],
                AuthoringPins = source == "seed" ? [Pin(home)] : [Pin(home), Pin(expected.Root)],
            };
            File.WriteAllBytes(policyPath, JsonSerializer.SerializeToUtf8Bytes(policy, MachinePolicyJsonContext.Default.MachinePolicyV1));
            string[] inputs = source switch
            {
                "seed" => [], "local" => ["--local-package", package], _ => ["--package-lock", lockPath],
            };
            await Invoke("--bootstrap", rid, true, inputs);
            Assert.True(File.Exists(Path.Combine(home, "Packages", "Device", "package.xml")));
            await Invoke("--pack", "wrong-rid", false, ["--out", dist]);
            var changed = Path.Combine(home, "unexpected.dll");
            File.WriteAllText(changed, "changed home");
            await Invoke("--pack", rid, false, ["--out", dist]);
            File.Delete(changed);
            Assert.False(Directory.Exists(dist));
            await Invoke("--pack", rid, true, ["--out", dist]);
            Assert.True(File.Exists(Path.Combine(dist, WorkspacePacker.ShipManifestFileName)));
        }
        finally
        {
            Directory.Delete(root, true);
            Directory.Delete(workspace, true);
        }

        async Task Invoke(string operation, string target, bool success, string[] extra)
        {
            var start = new ProcessStartInfo(tool)
            {
                WorkingDirectory = root, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true
            };
            foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("HARDWARETEST_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            string[] args = ["--test-staged-authoring", policyPath, operation, workspace, "--offline",
                "--opentap-home", home, "--deployment-runtime-identifier", target, "--deployment-build-host", host,
                "--deployment-runtime", runtime, "--deployment-release-sha256", release, .. extra];
            foreach (var argument in args) start.ArgumentList.Add(argument);
            using var child = Process.Start(start)!;
            var output = child.StandardOutput.ReadToEndAsync();
            var errors = child.StandardError.ReadToEndAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            try { await child.WaitForExitAsync(deadline.Token); }
            catch { if (!child.HasExited) child.Kill(true); throw; }
            var diagnostic = operation + " " + await errors + " " + await output;
            Assert.True(success == (child.ExitCode == 0), diagnostic);
        }
    }

    [Fact]
    public void Pack_writes_ship_manifest_without_avalonia()
    {
        var workspaceRoot = CopyTemplateWorkspace();
        var workspace = AuthoringWorkspaceLoader.Load(workspaceRoot);
        var home = new OpenTapHomeBootstrapper().Bootstrap(
            workspace,
            new BootstrapOptions { HomeDirectory = NewTempDir(), Offline = true });
        var dist = NewTempDir();
        var output = new StringWriter();
        var error = new StringWriter();

        var code = AuthoringCli.Run(
            ["--pack", workspaceRoot, "--out", dist, "--opentap-home", home.Root, "--offline"],
            output,
            error);

        Assert.Equal(0, code);
        Assert.True(string.IsNullOrWhiteSpace(error.ToString()), error.ToString());
        Assert.Contains("HardwareTest Template Program", output.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(dist, WorkspacePacker.ShipManifestFileName)));
    }

    [Fact]
    public void Compat_template_workspace_succeeds()
    {
        var workspaceRoot = CopyTemplateWorkspace();
        var workspace = AuthoringWorkspaceLoader.Load(workspaceRoot);
        var home = new OpenTapHomeBootstrapper().Bootstrap(
            workspace,
            new BootstrapOptions { HomeDirectory = NewTempDir(), Offline = true });
        var output = new StringWriter();
        var error = new StringWriter();
        var code = AuthoringCli.Run(
            ["--compat", workspaceRoot, "--opentap-home", home.Root, "--offline"],
            output,
            error);
        Assert.Equal(0, code);
        Assert.True(string.IsNullOrWhiteSpace(error.ToString()), error.ToString());
        Assert.Contains("Plugin catalog and in-process load/save compatibility ok", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Eval_formulas_template_with_empty_recordings_succeeds()
    {
        var root = Path.Combine(FindRepoRoot(), "plans", "opentap");
        var output = new StringWriter();
        var error = new StringWriter();
        var code = AuthoringCli.Run(["--eval-formulas", root], output, error);
        Assert.Equal(0, code);
        Assert.True(string.IsNullOrWhiteSpace(error.ToString()), error.ToString());
    }

    private static string CopyTemplateWorkspace()
    {
        var src = Path.Combine(FindRepoRoot(), "plans", "opentap");
        var dest = NewTempDir();
        foreach (var file in Directory.EnumerateFiles(src, "*", SearchOption.TopDirectoryOnly))
        {
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)));
        }

        return dest;
    }

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ht-authoring-cli-" + Guid.NewGuid().ToString("N"));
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
