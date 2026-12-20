using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;

namespace HardwareTest;

internal static class VisaPreflightCommand
{
    internal const string Option = "--visa-preflight";
    internal const string Worker = "--visa-inventory-worker";

    internal static VisaRuntimeResult FromInstalledSettings(string app, Func<string[], VisaRuntimeResult> check)
    {
        var path = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(app))!, "data", "settings.json");
        return ReadStation(path, settings => check(VisaRuntimeInventory.Controllers(settings)));
    }

    private static VisaRuntimeResult ReadStation(string path, Func<AppSettings, VisaRuntimeResult> check)
    {
        AppSettings settings;
        try
        {
            var bytes = File.ReadAllBytes(path);
            DocumentSchemaGate.RequireCurrentHeader(bytes, SchemaDocumentTypes.AppSettings, SchemaVersions.AppSettings);
            settings = JsonSerializer.Deserialize(bytes, AppJsonContext.Default.AppSettings)
                ?? throw new InvalidDataException();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or InvalidOperationException)
        {
            return VisaRuntimeResult.Unverified("Check the installed station's settings.json and schema version. Use Instruments after installation.");
        }

        // A mock overlay can veto a check. A real overlay cannot promote a mock station.
        if (VisaRuntimeInventory.CheckMode(settings, settings.UseMockVisa) is { } blocked) return blocked;
        var environment = AppSettingsEnvironmentBinder.ReadEnvironment();
        if (environment.TryGetValue(nameof(AppSettings.UseMockVisa), out var raw)
            && !AppSettingsEnvironmentBinder.Bindings.Single(binding => binding.Key == nameof(AppSettings.UseMockVisa))
                .TryApply(settings, raw, out _, out _))
        {
            return VisaRuntimeResult.Unverified("Correct HARDWARETEST_USE_MOCK_VISA before checking the installed station.");
        }

        return VisaRuntimeInventory.CheckMode(settings, settings.UseMockVisa) ?? check(settings);
    }

    internal static int RunWorker(string app, string expected, TextWriter output)
    {
        // Startup already authenticated the installed application. Honor offline data ownership
        // independently here, and never take a mode or settings path from the caller.
        try
        {
            var bound = OfflineBenchStartup.PrepareArguments([], app);
            var root = bound.Length == 0
                ? Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(app))!, "data")
                : ConfigurationBootstrap.ResolveStage1(ConfigurationArgs.Parse(bound)).RootDirectory;
            var result = ReadStation(Path.Combine(root, "settings.json"), settings =>
                string.Join(',', VisaRuntimeInventory.Controllers(settings)) == expected
                    ? VisaRuntimeInventory.ProbeInstalled(settings)
                    : VisaRuntimeResult.Unverified("The installed controller list changed. Reload station settings and retry."));
            output.WriteLine(JsonSerializer.Serialize(result, VisaInventoryJson.Default.VisaRuntimeResult));
            return 0;
        }
        catch (Exception) { return 1; }
    }

    internal static VisaRuntimeResult RunIsolated(string[] controllers)
    {
        if (VisaRuntimeInventory.CheckPlatform() is { } unavailable) return unavailable;
        try
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "HardwareTest.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
                RedirectStandardOutput = true,
                ArgumentList = { Worker, string.Join(',', controllers) },
            };
            using var child = Process.Start(start) ?? throw new IOException();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                var output = child.StandardOutput.ReadToEndAsync(deadline.Token);
                child.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult();
                var text = output.GetAwaiter().GetResult();
                if (child.ExitCode == 0 && JsonSerializer.Deserialize(text, VisaInventoryJson.Default.VisaRuntimeResult)
                    is { Message.Length: > 0 } result && Enum.IsDefined(result.Status))
                {
                    return result;
                }
            }
            catch (OperationCanceledException)
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    if (!child.WaitForExit(2000))
                        return VisaRuntimeResult.Unverified("Inventory helper is still active. Close Operator and check the vendor runtime before retrying.");
                }
                return VisaRuntimeResult.Unverified("The check timed out after 15 seconds. Check the provider and controller driver in the vendor utility.");
            }
        }
        catch (Exception) { /* A failed helper cannot establish provider or controller absence. */ }
        return VisaRuntimeResult.Unverified("The isolated inventory check failed. Verify station policy and repair the x64 IVI VISA installation.");
    }

    internal static int ExitCode(VisaRuntimeResult result) => result.Status switch
    {
        VisaRuntimeStatus.Available => 0,
        VisaRuntimeStatus.Unverified => 2,
        _ => 1,
    };
}

[JsonSerializable(typeof(VisaRuntimeResult))]
internal partial class VisaInventoryJson : JsonSerializerContext;
