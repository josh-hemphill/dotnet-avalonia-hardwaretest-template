using System.Diagnostics;

namespace HardwareTest.Deployment;

internal static class DeploymentProcess
{
    public static async Task<string> RunAsync(string executable, IEnumerable<string> args, string directory,
        CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? environment = null,
        bool inheritEnvironment = true)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (!inheritEnvironment) start.Environment.Clear();
        foreach (var argument in args) start.ArgumentList.Add(argument);
        SanitizeEnvironment(start.Environment, environment);

        using var process = Process.Start(start) ?? throw new IOException($"Could not start {executable}.");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var stdout = await output.ConfigureAwait(false);
            var stderr = await error.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException($"{Path.GetFileName(executable)} exited with {process.ExitCode}.\n{stdout}\n{stderr}");
            return stdout;
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
    }

    internal static void SanitizeEnvironment(
        IDictionary<string, string?> target,
        IReadOnlyDictionary<string, string>? allowlisted)
    {
        foreach (var key in target.Keys
                     .Where(key => key.StartsWith("HARDWARETEST_", StringComparison.OrdinalIgnoreCase))
                     .ToArray())
        {
            _ = target.Remove(key);
        }
        if (allowlisted is null) return;
        foreach (var (key, value) in allowlisted) target[key] = value;
    }
}
