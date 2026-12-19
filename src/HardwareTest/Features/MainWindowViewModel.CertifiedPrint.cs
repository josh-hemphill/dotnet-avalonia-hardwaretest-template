using HardwareTest.Core.Credentials;
using HardwareTest.Features.Shell;

namespace HardwareTest.Features;

public partial class MainWindowViewModel
{
    internal Task PendingCertifiedPrint { get; private set; } = Task.CompletedTask;

    private void OnCertifiedPrintReady(object? sender, ReportActionAuthorization authorization)
    {
        var transition = Guid.NewGuid();
        if (!ReferenceEquals(sender, Results)
            || !(ReferenceEquals(CurrentPage, Results) || ReferenceEquals(CurrentPage, ReportPreview))
            || Results.OpenedRun?.RunId != authorization.RunId || authorization.Action != ReportActionKind.Print
            || !authorization.TryBindTransition(transition))
        {
            authorization.Dispose();
            return;
        }
        Interlocked.Exchange(ref _printTransit, authorization)?.Dispose();
        PendingCertifiedPrint = PrintCertifiedAsync(authorization, transition);
    }

    private async Task PrintCertifiedAsync(ReportActionAuthorization authorization, Guid transition)
    {
        try
        {
            NavigateCore(_allPages.SingleOrDefault(i => i.Id == ShellNavigationPolicy.ReportPreview), authorization);
            if (!ReferenceEquals(CurrentPage, ReportPreview) ||
                !ReferenceEquals(Volatile.Read(ref _printTransit), authorization) || !authorization.IsActive) return;
            await ReportPreview.PrintFromPathAsync(authorization, transition).ConfigureAwait(true);
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref _printTransit, null, authorization);
            authorization.Dispose();
        }
    }
}
