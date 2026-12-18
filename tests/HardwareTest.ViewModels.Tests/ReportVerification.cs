using HardwareTest.Features.Results;

namespace HardwareTest.ViewModels.Tests;

internal static class ReportVerification
{
    public static async Task WaitForReportVerificationAsync(this ResultsViewModel vm)
    {
        // Verification can still hold PDF and sidecar handles after the UI command completes.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (vm.ReportItems.Any(item => item.VerificationText.StartsWith("Verifying ·", StringComparison.Ordinal)))
        {
            await Task.Delay(10, timeout.Token);
        }
    }
}
