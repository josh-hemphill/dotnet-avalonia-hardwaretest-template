using System.Diagnostics;
using Xunit;

namespace HardwareTest.Authoring.Tests;

public sealed class PortableBasicAuthoringTests
{
    [Fact]
    public async Task Fresh_process_can_save_and_load_basic_draft_without_loading_device_execution_library()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ht-basic-cold-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(directory);
        try
        {
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "HardwareTest.Authoring.ProcessFixture.dll"));
            start.ArgumentList.Add("--cold-basic-authoring");
            start.ArgumentList.Add(Path.Combine(directory, "cold-basic.TapPlan"));
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(process.ExitCode == 0, await error);
                Assert.Contains("cold-basic-authoring-roundtrip", await output);
            }
            finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
