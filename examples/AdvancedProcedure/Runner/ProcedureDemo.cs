using System.Diagnostics;
using System.Runtime.InteropServices;
using HardwareTest.Authoring;
using HardwareTest.Core.Settings;

namespace HardwareTest.Examples.AdvancedProcedure;

internal static class ProcedureDemo
{
    internal static int Launch(string mode)
    {
        var root = Directory.GetCurrentDirectory();
        var source = Path.Combine(root, "examples", "AdvancedProcedure", "Program");
        if (!File.Exists(Path.Combine(source, ProcedurePlan.PlanName)))
        {
            Console.Error.WriteLine("Run the advanced procedure demo from the HardwareTest repository root.");
            return 2;
        }

        try
        {
            var rid = RuntimeInformation.RuntimeIdentifier;
            var demo = Directory.CreateDirectory(Path.Combine(root, "artifacts", "advanced-procedure-demo", rid)).FullName;
            using var active = OpenLock(demo, mode + ".lock");
            var workspace = Path.Combine(demo, "workspace");
            var app = Path.Combine(demo, mode);
            var authoring = mode == "authoring";
            var project = authoring ? "HardwareTest.Authoring" : "HardwareTest";
            var suffix = OperatingSystem.IsWindows() ? ".exe" : "";
            var launch = new ProcessStartInfo(Path.Combine(app, project + suffix)) { WorkingDirectory = app };
            foreach (var key in launch.Environment.Keys.Where(key =>
                key.StartsWith(AppSettingsEnvironmentBinder.EnvPrefix, StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                _ = launch.Environment.Remove(key);
            }

            using (OpenLock(demo, "setup.lock"))
            {
                var build = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
                {
                    WorkingDirectory = root,
                    ArgumentList = { "build", Path.Combine("src", project), "-c", "Release", "-r", rid, "--output", app, "-p:RestoreLockedMode=true" }
                };
                var buildExitCode = Run(build);
                if (buildExitCode != 0)
                    return buildExitCode;

                var package = PrepareWorkspace(source, workspace, refreshPackage: authoring);
                Console.WriteLine($"Demo workspace at {workspace}");
                if (authoring)
                {
                    var manifest = AuthoringWorkspaceLoader.Load(workspace);
                    _ = new OpenTapHomeBootstrapper().Bootstrap(manifest, new BootstrapOptions
                    {
                        Offline = true,
                        OfflinePackagePath = package
                    });
                    launch.Environment[AuthoringPreferencesStore.FilePathEnvironmentVariable] =
                        Path.Combine(demo, AuthoringPreferencesStore.FileName);
                    launch.ArgumentList.Add(workspace);
                    Console.WriteLine("Open Sequence and switch between Procedure and Data tables to explore the demo.");
                }
                else
                {
                    var data = Path.Combine(demo, "station");
                    var plugins = ProcedureWorkspace.Stage(Path.Combine(workspace, "plans"), app, data);
                    launch.Environment["HARDWARETEST_DATA_DIRECTORY"] = data;
                    launch.Environment[AppSettingsEnvironmentBinder.OpenTapPluginDirectoriesEnv] = plugins;
                    launch.Environment["HARDWARETEST_USE_MOCK_VISA"] = "true";
                    launch.Environment["HARDWARETEST_USE_MOCK_OPERATOR_CREDENTIAL"] = "true";
                    launch.Environment["HARDWARETEST_EXPORT_OPENTAP_RESULTS"] = "true";
                    Console.WriteLine("In Run, select Advanced Fixture Procedure (Simulation) and run the full procedure.");
                }
            }

            return Run(launch);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Could not launch the {mode} demo. {error.Message}");
            return 1;
        }
    }

    private static string? PrepareWorkspace(string source, string workspace, bool refreshPackage)
    {
        var exists = Directory.Exists(workspace);
        if (exists && !refreshPackage)
            return null;

        // Generate beside the destination so a failed setup cannot leave a partial workspace.
        var seed = Path.Combine(Path.GetDirectoryName(workspace)!, "workspace-" + Guid.NewGuid().ToString("N"));
        try
        {
            ProcedureWorkspace.Create(source, seed);
            var builtPackage = Directory.EnumerateFiles(seed, "*.TapPackage").Single();
            var package = Path.Combine(workspace, Path.GetFileName(builtPackage));
            if (exists)
                File.Move(builtPackage, package, overwrite: true);
            else
                Directory.Move(seed, workspace);
            return package;
        }
        finally
        {
            if (Directory.Exists(seed))
                Directory.Delete(seed, recursive: true);
        }
    }

    private static FileStream OpenLock(string demo, string name)
        => File.Open(Path.Combine(demo, name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static int Run(ProcessStartInfo start)
    {
        using var process = Process.Start(start) ?? throw new IOException($"Could not start '{start.FileName}'.");
        process.WaitForExit();
        return process.ExitCode;
    }
}
