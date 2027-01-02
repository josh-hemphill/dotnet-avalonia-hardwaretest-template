using System.Text;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.MachinePolicy;
using Serilog;
using Serilog.Events;

namespace HardwareTest.OpenTap.Worker;

public static class Program
{
    public static async Task<int> Main()
    {
        var stderr = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        };
        Console.SetError(stderr);
        Console.SetOut(stderr);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.Console(
                // Operator reads the level from this layout. See WorkerLogRelay.
                outputTemplate: "{Timestamp:HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}",
                standardErrorFromLevel: LogEventLevel.Verbose)
            .CreateLogger();

        try
        {
            _ = HardwareTest.MachinePolicy.MachinePolicyRuntime.RequireInstalledApplication(AppContext.BaseDirectory);
            _ = HardwareTest.OpenTap.Host.OfflineBenchStartup.RequireCurrentMachinePolicy(AppContext.BaseDirectory);
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            await OpenTapWorkerServer.RunIsolatedAsync(input, output, static () =>
            {
                // A wedged driver can also block process-exit handlers.
                using var worker = System.Diagnostics.Process.GetCurrentProcess();
                worker.Kill();
            }, machineScopeValidator: RequireMachineScopeAgreement).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "OpenTAP worker failed.");
            return 1;
        }
        finally
        {
            await Log.CloseAndFlushAsync().ConfigureAwait(false);
        }
    }

    private static void RequireMachineScopeAgreement(string? claimedIdentity)
    {
        var executable = Path.Combine(AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "HardwareTest.OpenTap.Worker.exe" : "HardwareTest.OpenTap.Worker");
        var policy = MachinePolicyLoader.TryLoadForExecutable(executable);
        if (policy is null && string.IsNullOrWhiteSpace(claimedIdentity)) return;
        if (policy is null || !string.Equals(policy.Identity, claimedIdentity, StringComparison.Ordinal))
            throw new MachinePolicyException("Operator and Worker machine-policy scopes do not agree.");
    }
}
