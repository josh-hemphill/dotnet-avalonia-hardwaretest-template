using System;
using System.Text.Json;
using Avalonia;
using HardwareTest.Core.Diagnostics;
using HardwareTest.Core.Logging;
using HardwareTest.Core.Settings;
using HardwareTest.Crash;
using HardwareTest.MachinePolicy;
using HardwareTest.OpenTap.Host;
using ReactiveUI.Avalonia;
using Serilog;

namespace HardwareTest;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Bundle check/install authenticates its manifest independently and must remain usable
        // from the matching released baseline before the destination is installed.
        if (OfflineBenchCli.TryRun(args, AppContext.BaseDirectory, Console.Out, out var offlineExitCode)) return offlineExitCode;
        // A pristine, independently pinned build image may inspect a staged program.
        // Never forward this mode to interactive startup, smoke execution or a worker.
        if (args is ["--inspect-workspace-build", var releaseDigest, .. var inspection])
        {
            try
            {
                var image = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
                HardwareTest.MachinePolicy.MachinePolicyStore.LoadRequired().RequireBuildStage(releaseDigest, image);
                if (inspection is ["--version"])
                {
                    Console.Out.WriteLine(BuildInfo.FromEntryAssembly().InformationalVersion);
                    return 0;
                }
                if (inspection is ["--deployment-validate" or "--deployment-validate-native", _, ..]
                    && Path.GetFileName(image) == ".validator")
                {
                    if (inspection.Contains(VisaPreflightCommand.Option, StringComparer.Ordinal))
                    {
                        Console.Error.WriteLine("VISA verification unavailable during build inspection. Check the installed station.");
                        return 2;
                    }
                    var staged = Path.Combine(Path.GetDirectoryName(image)!, "app");
                    if (DeploymentSmokeCommand.TryRun(inspection, staged, out var validation)) return validation;
                }
                return 1;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("Build inspection refused. " + error.Message);
                return 1;
            }
        }
        try { _ = HardwareTest.MachinePolicy.MachinePolicyRuntime.RequireInstalledApplication(AppContext.BaseDirectory); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            Console.Error.WriteLine("Protected station policy rejected this Operator: " + error.Message);
            return 1;
        }
        if (args is [VisaPreflightCommand.Worker, var controllers])
            return VisaPreflightCommand.RunWorker(AppContext.BaseDirectory, controllers, Console.Out);
        if (DeploymentSmokeCommand.TryRun(args, AppContext.BaseDirectory, out var smokeExitCode)) return smokeExitCode;
        try { args = OfflineBenchStartup.PrepareArguments(args, AppContext.BaseDirectory); }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }

        // Stage 1: resolve DataDirectory + LogMinimumLevel from env + command line only
        // (before logging / settings.json). Stage 2 re-applies overlays after the file load.
        var parsed = ConfigurationArgs.Parse(args);
        if (parsed.PrintVersion)
        {
            var versionInfo = OpenTapBuildInfo.Attach(BuildInfo.FromEntryAssembly());
            Console.Out.WriteLine(versionInfo.InformationalVersion);
            return 0;
        }

        var stage1 = ConfigurationBootstrap.ResolveStage1(parsed);
        Directory.CreateDirectory(stage1.RootDirectory);

        var store = new SettingsStore(
            stage1.RootDirectory,
            settingsFilePath: parsed.SettingsPath);

        var bootstrapSettings = new AppSettings
        {
            DataDirectory = stage1.RootDirectory,
            LogMinimumLevel = stage1.LogMinimumLevel,
        };
        var logDir = Path.Combine(stage1.RootDirectory, "logs");
        using var logging = LoggingBootstrap.Initialize(bootstrapSettings, logDir);

        CrashHandler.InstallProcessHooks();

        var buildInfo = OpenTapBuildInfo.Attach(BuildInfo.FromEntryAssembly());
        Log.Information(
            "HardwareTest {InformationalVersion} commit={Commit} runtime={Runtime} rid={Rid} opentap={OpenTap}",
            buildInfo.InformationalVersion,
            buildInfo.CommitSha,
            buildInfo.RuntimeVersion,
            buildInfo.RuntimeIdentifier,
            buildInfo.OpenTapEngineVersion ?? "n/a");

        try
        {
            store.LoadAsync(
                AppSettingsEnvironmentBinder.ReadEnvironment(),
                parsed.Overlays,
                warn: message => Log.Warning("{ConfigWarning}", message)).GetAwaiter().GetResult();
        }
        catch (InvalidDataException error)
        {
            // Never fall back to other instruments when a scripted station's settings conflict.
            Log.Error(error, "The station settings conflict.");
            Console.Error.WriteLine("Operator did not start. " + error.Message
                + " Check settings.json, HARDWARETEST_ environment variables and command-line options.");
            return 1;
        }

        try
        {
            store.ApplyMachinePolicy(MachineSigningPolicyProjection.TryLoadCurrent());
        }
        catch (Exception error) when (error is MachinePolicyException or IOException
                                      or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Log.Error(error, "Machine policy validation failed before application composition.");
            Console.Error.WriteLine(error.Message);
            return 1;
        }

        CrashHandler.Configure(store, buildInfo);
        LogStageDelta(stage1, store);

        if (parsed.PrintConfig)
        {
            Console.Out.Write(ConfigurationBootstrap.FormatPrintConfig(store));
            return 0;
        }

        if (parsed.ValidatePlan)
        {
            if (string.IsNullOrWhiteSpace(parsed.ValidatePlanPath))
            {
                return PlanContractCli.Run([], store.AppSettings, Console.Out);
            }

            return PlanContractCli.Run([parsed.ValidatePlanPath], store.AppSettings, Console.Out);
        }

        // The commands above print to the console, so only the app itself uses the saved log settings.
        _ = logging.ApplySettings(store.AppSettings);

#if DEBUG
        if (!string.IsNullOrWhiteSpace(parsed.SimulateCrash))
        {
            var mode = parsed.SimulateCrash;
            var isFatal = string.Equals(mode, "fatal", StringComparison.OrdinalIgnoreCase);
            var dir = CrashHandler.Capture(
                new InvalidOperationException($"Simulated crash (--simulate-crash {mode})"),
                isFatal: isFatal,
                source: "simulate-crash");
            var message = dir is null
                ? "simulate-crash: dossier write failed (see logs)."
                : $"simulate-crash: wrote dossier to{Environment.NewLine}  {dir}";
            Console.Out.WriteLine(message);
            Log.Information("{SimulateCrashMessage}", message);
            if (isFatal)
            {
                return 1;
            }

            Console.Out.WriteLine("simulate-crash: launching UI — open Home for the recovery banner.");
        }
#else
        if (!string.IsNullOrWhiteSpace(parsed.SimulateCrash))
        {
            Log.Warning("--simulate-crash is ignored outside DEBUG builds");
        }
#endif

        try
        {
            BuildAvaloniaApp(store)
                .StartWithClassicDesktopLifetime([.. parsed.PassthroughArgs]);
            return 0;
        }
        catch (Exception ex)
        {
            CrashHandler.Capture(ex, isFatal: true, source: "Program.Main");
            // The process hook logs the fatal entry, as for a crash on any other thread.
            throw;
        }
    }

    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(new SettingsStore());

    public static AppBuilder BuildAvaloniaApp(ISettingsStore settingsStore)
        => AppBuilder.Configure(() => new App(settingsStore))
            .UsePlatformDetect()
            .With(new SkiaOptions
            {
                MaxGpuResourceSizeBytes = 256 * 1024 * 1024,
            })
            .WithInterFont()
            .UseReactiveUI(CrashHandler.ConfigureReactiveUi)
#if DEBUG
            .WithDeveloperTools()
#endif
            ;

    private static void LogStageDelta(ConfigurationBootstrap.Stage1Result stage1, SettingsStore store)
    {
        foreach (var row in store.Provenance)
        {
            if (row.Source == SettingSource.Default)
            {
                continue;
            }

            Log.Debug(
                "Config {Key}={Value} source={Source} detail={Detail}",
                row.Key,
                row.EffectiveValue,
                row.Source,
                row.SourceDetail);
        }

        var stage2Level = store.AppSettings.LogMinimumLevel;
        if (!string.Equals(stage1.LogMinimumLevel, stage2Level, StringComparison.OrdinalIgnoreCase))
        {
            Log.Debug(
                "Stage1→Stage2 log level delta: {Stage1} → {Stage2} (file/env/cli after settings.json)",
                stage1.LogMinimumLevel,
                stage2Level);
        }
    }
}
