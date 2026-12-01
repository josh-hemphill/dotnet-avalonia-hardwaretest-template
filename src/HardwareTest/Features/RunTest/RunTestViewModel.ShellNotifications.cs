using HardwareTest.Features.Shell;
using ReactiveUI;

namespace HardwareTest.Features.RunTest;

/// Mirrors Run/storage/history severity into the shell strip (Phase 17). Host props remain the
/// pipeline contract; the strip is the only presentation chrome.
public partial class RunTestViewModel
{
    private string? _runCompletionMessage;
    private string? _runCompletionRunId;
    private string? _sessionGateMessage;

    internal void SetSessionGateBanner(RunBannerSeverity severity, string message)
    {
        _sessionGateMessage = message;
        SetBanner(severity, message);
    }

    private void ClearResolvedSessionGateNotice()
    {
        if (SessionPanel.SessionBlocked || !Session.CanRun) return;
        var message = _sessionGateMessage;
        _sessionGateMessage = null;
        if (message is null) return;
        _shellNotification?.Clear(ShellNotificationViewModel.SourceRun, message);
        if (string.Equals(BannerMessage, message, StringComparison.Ordinal)) ClearLocalRunBanner();
    }

    internal void SetRunCompletionBanner(RunBannerSeverity severity, string message)
    {
        _runCompletionMessage = message;
        _runCompletionRunId = null;
        SetBanner(severity, message);
    }

    internal void OfferSavedRunResult(string runId)
    {
        if (_runCompletionMessage is not { } message || !HasBanner || BannerMessage != message) return;
        _runCompletionRunId = runId;
        PublishRunBannerToShell(BannerSeverity, message);
    }

    internal void ClearRunCompletionNotice()
    {
        var completion = _runCompletionMessage;
        _runCompletionMessage = null;
        _runCompletionRunId = null;
        if (completion is null) return;
        _shellNotification?.Clear(ShellNotificationViewModel.SourceRun, completion);
        if (string.Equals(BannerMessage, completion, StringComparison.Ordinal)) ClearLocalRunBanner();
    }

    private void PublishRunBannerToShell(RunBannerSeverity severity, string message)
    {
        if (!string.Equals(message, _runCompletionMessage, StringComparison.Ordinal))
        {
            _runCompletionMessage = null;
            _runCompletionRunId = null;
        }
        if (!string.Equals(message, _sessionGateMessage, StringComparison.Ordinal)) _sessionGateMessage = null;
        _shellNotification?.Publish(
            ShellNotificationBrushConverter.FromRun(severity),
            message,
            dismissible: true,
            sourceKey: ShellNotificationViewModel.SourceRun,
            primary: _runCompletionRunId is { } runId ? new ShellNotificationAction
            {
                Label = "Open saved result",
                Command = ReactiveCommand.Create(() => NavigateToSavedResultRequested?.Invoke(this, runId)),
            } : null,
            onDismissed: ClearLocalRunBanner);
    }

    private void ClearRunBannerFromShell()
        => _shellNotification?.Clear(ShellNotificationViewModel.SourceRun);

    private void ClearLocalRunBanner()
    {
        HasBanner = false;
        BannerMessage = string.Empty;
    }

    private void PublishStorageToShell()
    {
        if (_shellNotification is null)
        {
            return;
        }

        if (!HasStorageBanner || string.IsNullOrWhiteSpace(StorageBannerMessage))
        {
            _shellNotification.Clear(ShellNotificationViewModel.SourceStorage);
            return;
        }

        _shellNotification.Publish(
            StorageBannerIsCritical
                ? ShellNotificationSeverity.Critical
                : ShellNotificationSeverity.Warning,
            StorageBannerMessage,
            dismissible: !StorageBannerIsCritical,
            sourceKey: ShellNotificationViewModel.SourceStorage,
            onDismissed: StorageBannerIsCritical
                ? null
                : () =>
                {
                    StorageBannerDismissed = true;
                    HasStorageBanner = false;
                });
    }

    private void ClearStorageFromShell()
        => _shellNotification?.Clear(ShellNotificationViewModel.SourceStorage);

    private void SyncHistoryBannerToShell(string? message)
    {
        if (_shellNotification is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            _shellNotification.Clear(ShellNotificationViewModel.SourceHistory);
            return;
        }

        _shellNotification.Publish(
            ShellNotificationSeverity.Info,
            message,
            dismissible: true,
            sourceKey: ShellNotificationViewModel.SourceHistory);
    }

    private void PublishChartAttentionToShell()
    {
        if (_shellNotification is null)
        {
            return;
        }

        if (!Live.HasChartAttention)
        {
            _shellNotification.Clear(ShellNotificationViewModel.SourceChart);
            return;
        }

        _shellNotification.Publish(
            ShellNotificationSeverity.Warning,
            Live.FocusTrendTip,
            dismissible: true,
            sourceKey: ShellNotificationViewModel.SourceChart,
            primary: new ShellNotificationAction
            {
                Label = "View chart",
                Command = Workspace.OpenChartCommand,
            });
    }
}
