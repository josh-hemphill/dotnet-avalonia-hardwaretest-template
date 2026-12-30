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
            NativeGpibSimulationProfile.RequireScript(bytes, settings);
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
        => StartInventory(controllers).Result;

    internal static VisaInventoryAttempt StartInventory(string[] controllers)
    {
        if (VisaRuntimeInventory.CheckPlatform() is { } unavailable) return new(unavailable);
        InventoryProcess helper;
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
            helper = new InventoryProcess(Process.Start(start) ?? throw new IOException());
        }
        catch (Exception) { return new(Failed()); }
        return CheckHelper(helper);
    }

    private static VisaRuntimeResult Failed() => VisaRuntimeResult.Unverified(
        "The isolated inventory check failed. Verify station policy and repair the x64 IVI VISA installation.");

    internal static VisaInventoryAttempt CheckHelper(IVisaInventoryHelper helper)
    {
        var timedOut = false;
        VisaRuntimeResult? result = null;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            result = helper.ReadAfterExit(deadline.Token);
        }
        catch (OperationCanceledException) { timedOut = true; }
        catch (Exception) { /* A read failure does not establish that the helper exited. */ }

        if (result is not null || StopAndConfirmExit(helper))
        {
            helper.Dispose();
            return new(result ?? (timedOut
                ? VisaRuntimeResult.Unverified("The check timed out after 15 seconds. Check the provider and controller driver in the vendor utility.")
                : Failed()));
        }

        return new(VisaRuntimeResult.Unverified(
            "Inventory helper exit is unconfirmed. Keep the station idle. Do not restart Operator or retry until the helper exits. Contact station support if it persists."),
            ObserveExitAsync(helper));
    }

    private static bool StopAndConfirmExit(IVisaInventoryHelper helper)
    {
        try
        {
            if (helper.WaitForExit(0)) return true;
            helper.Kill();
            return helper.WaitForExit(2000);
        }
        catch (Exception) { return false; }
    }

    private static async Task ObserveExitAsync(IVisaInventoryHelper helper)
    {
        while (true)
        {
            await Task.Delay(250).ConfigureAwait(false);
            try
            {
                if (helper.WaitForExit(0)) break;
            }
            catch (Exception) { /* Keep the original handle and continue waiting for confirmation. */ }
        }
        helper.Dispose();
    }

    private sealed class InventoryProcess(Process child) : IVisaInventoryHelper
    {
        public VisaRuntimeResult ReadAfterExit(CancellationToken token)
        {
            var output = child.StandardOutput.ReadToEndAsync(token);
            child.WaitForExitAsync(token).GetAwaiter().GetResult();
            var text = output.GetAwaiter().GetResult();
            return FromWorkerOutput(child.ExitCode, text);
        }

        public bool WaitForExit(int milliseconds) => child.WaitForExit(milliseconds);
        public void Kill() => child.Kill(entireProcessTree: true);
        public void Dispose() => child.Dispose();
    }

    internal static VisaRuntimeResult FromWorkerOutput(int exitCode, string output)
    {
        if (exitCode != 0) return Failed();
        try
        {
            var result = JsonSerializer.Deserialize(output, VisaInventoryJson.Default.VisaRuntimeResult);
            return result is not null && Enum.IsDefined(result.Status) && !string.IsNullOrWhiteSpace(result.Message)
                ? result : Failed();
        }
        catch (JsonException) { return Failed(); }
    }

    internal static int ExitCode(VisaRuntimeResult result) => result.Status switch
    {
        VisaRuntimeStatus.Available => 0,
        VisaRuntimeStatus.Unverified => 2,
        _ => 1,
    };
}

internal interface IVisaInventoryHelper : IDisposable
{
    VisaRuntimeResult ReadAfterExit(CancellationToken token);
    bool WaitForExit(int milliseconds);
    void Kill();
}

internal sealed record VisaInventoryAttempt(VisaRuntimeResult Result, Task? PendingExit = null);

[JsonSourceGenerationOptions(RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
    AllowDuplicateProperties = false)]
[JsonSerializable(typeof(VisaRuntimeResult))]
internal partial class VisaInventoryJson : JsonSerializerContext;
