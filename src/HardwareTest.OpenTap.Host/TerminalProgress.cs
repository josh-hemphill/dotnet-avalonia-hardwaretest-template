using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.OpenTap.Host;

/// The actual completed outcome is retained separately from observer delivery.
public sealed class OpenTapProgressDeliveryException(OpenTapRunSummary summary, Exception deliveryFailure)
    : InvalidOperationException("Terminal progress delivery failed after run cleanup.", deliveryFailure)
{
    public OpenTapRunSummary Summary { get; } = summary;
}

internal static class TerminalProgress
{
    internal static void Publish(IProgress<OpenTapProgress>? progress, OpenTapRunSummary summary)
    {
        try
        {
            HardwareObserverContext.Wrap(progress)?.Report(new OpenTapProgress
            {
                Message = $"Completed: {summary.Result}",
                OverallPercent = 100,
                IsCompleted = true,
                Result = summary.Result,
            });
        }
        catch (Exception error) { throw new OpenTapProgressDeliveryException(summary, error); }
    }
}
