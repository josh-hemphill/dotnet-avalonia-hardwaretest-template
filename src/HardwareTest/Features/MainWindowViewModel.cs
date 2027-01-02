using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Avalonia.Automation;
using FluentAvalonia.UI.Controls;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Settings;
using HardwareTest.Features.Home;
using HardwareTest.Features.Inspect;
using HardwareTest.Features.Instruments;
using HardwareTest.Features.ReportPreview;
using HardwareTest.Features.Results;
using HardwareTest.Features.RunTest;
using HardwareTest.Features.Settings;
using HardwareTest.Features.Shell;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.Shell;
using HardwareTest.UiThreading;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features;

public sealed class NavItem
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required object ViewModel { get; init; }
    public required FASymbol Symbol { get; init; }
}

public partial class MainWindowViewModel : ReactiveObject
{
    private readonly ISettingsStore _settingsStore;
    private readonly IOpenTapRunSession _openTap;
    private readonly ISafetyController? _safety;

    public MainWindowViewModel(
        ISettingsStore settingsStore,
        HomeViewModel home,
        RunTestViewModel runTest,
        InspectViewModel inspect,
        ResultsViewModel results,
        ReportPreviewViewModel reportPreview,
        InstrumentsViewModel instruments,
        SettingsViewModel settings,
        IRunControl runControl,
        IOpenTapRunSession openTap,
        ShellNotificationViewModel? shellNotification = null,
        ISafetyController? safety = null,
        IReadOnlyList<ShellPage>? extraPages = null)
    {
        _settingsStore = settingsStore;
        RunControl = runControl;
        _openTap = openTap;
        _safety = safety;
        ShellNotification = shellNotification ?? new ShellNotificationViewModel();
        RunTest = runTest;
        Inspect = inspect;
        Results = results;
        ReportPreview = reportPreview;
        Instruments = instruments;
        Home = home;
        var builtin = BuiltinShellPages.Bind(
            home,
            runTest,
            inspect,
            results,
            reportPreview,
            instruments,
            settings);
        _catalog = extraPages is { Count: > 0 }
            ? new ShellPageCatalog(builtin.Pages.Concat(extraPages))
            : builtin;
        _allPages = [.. _catalog.Pages.Select(ToNavItem)];
        NavigationItems = [];
        ApplyNavigationPolicy();
        NavigateTo(ResolveStartupPage());

        settingsStore.AppSettingsSaved += (_, _) => UiDispatch.Post(ApplyNavigationPolicy);

        RunTest.Run.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(RunExecutionViewModel.AllowsTransportPause)) RaiseTransportProps();
        };
        Instruments.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(InstrumentsViewModel.IsQueryingIdentity)) RaiseTransportProps();
        };
        PauseResumeCommand = ReactiveCommand.CreateFromTask(PauseResumeAsync);
        PauseCommand = ReactiveCommand.Create(Pause);
        ResumeCommand = ReactiveCommand.Create(Resume);
        SafetyStopCommand = ReactiveCommand.Create(SafetyStop);

        runTest.NavigateToResultsRequested += (_, _) =>
        {
            NavigateToPageId(ShellNavigationPolicy.Results);
            _ = Results.OpenRunByIdAsync(runTest.LastRunId);
        };
        runTest.NavigateToSavedResultRequested += (_, runId) =>
        {
            NavigateToPageId(ShellNavigationPolicy.Results);
            _ = Results.OpenRunByIdAsync(runId);
        };
        runTest.NavigateToInspectRequested += (_, _) => NavigateToPageId(ShellNavigationPolicy.Inspect);
        runTest.NavigateToInstrumentsRequested += OnStationBindRequested;
        inspect.OpenOnRunRequested += (_, stepPath) =>
        {
            runTest.ApplySelectionFromInspect(stepPath);
            NavigateToPageId(ShellNavigationPolicy.RunTest);
        };
        inspect.NavigateToRunRequested += (_, _) => NavigateToPageId(ShellNavigationPolicy.RunTest);
        home.NavigateToPageRequested += (_, pageId) => NavigateToPageId(pageId);
        results.NavigateToRunRequested += (_, _) => NavigateToPageId(ShellNavigationPolicy.RunTest);
        instruments.NavigateToRunRequested += (_, _) => NavigateToPageId(ShellNavigationPolicy.RunTest);
        reportPreview.NavigateToResultsRequested += (_, _) => NavigateToPageId(ShellNavigationPolicy.Results);
        results.ReportOpened += OnReportOpened;
        results.CertifiedPrintReady += OnCertifiedPrintReady;

        runControl.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(IRunControl.IsPaused)
                or nameof(IRunControl.IsRunning)
                or nameof(IRunControl.IsSafetyStopping))
            {
                RaiseTransportProps();
            }
        };

        openTap.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(IOpenTapRunSession.IsAwaitingOperator)
                or nameof(IOpenTapRunSession.IsExecuting)
                or nameof(IOpenTapRunSession.OperatorPromptMessage)
                or nameof(IOpenTapRunSession.PendingInteraction))
            {
                RaiseTransportProps();
            }
        };
    }

    public HomeViewModel Home { get; }
    public RunTestViewModel RunTest { get; }
    public InspectViewModel Inspect { get; }
    public ResultsViewModel Results { get; }
    public ReportPreviewViewModel ReportPreview { get; }
    public InstrumentsViewModel Instruments { get; }
    public ShellNotificationViewModel ShellNotification { get; }
    public IRunControl RunControl { get; }

    public ObservableCollection<NavItem> NavigationItems { get; }

    private readonly ShellPageCatalog _catalog;
    private readonly NavItem[] _allPages;

    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> PauseResumeCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> PauseCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> ResumeCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> SafetyStopCommand { get; }

    public bool IsPaused => RunControl.IsPaused;
    public bool IsRunning => RunControl.IsRunning;
    public bool IsSafetyStopping => RunControl.IsSafetyStopping;
    public bool IsAwaitingOperator => _openTap.IsAwaitingOperator;
    /// A pause that was already on its way holds the program after any wait, also one that offers none.
    private WaitPausePolicy? RunningWait => IsAwaitingOperator && _openTap.PendingInteraction?.Wait is { Running: true } wait
        ? wait.Pause == WaitPausePolicy.Never && IsPaused ? WaitPausePolicy.AfterWait : wait.Pause : null;
    /// The countdown runs by itself and the author allows no pause, so the button can only show it.
    private bool IsUnpausableWait => RunningWait == WaitPausePolicy.Never;
    /// Pause can cross a prompt that shows a live reading. Its readings stop until Resume.
    private bool IsReadingPaused => IsPaused && IsAwaitingOperator && _openTap.PendingInteraction is { Wait: null, Readout: not null };
    /// A prompt takes over the transport button unless it is a wait that the author made pausable or it needs the run to resume.
    private bool PromptOwnsTransport => IsAwaitingOperator && !IsReadingPaused && RunningWait is null or WaitPausePolicy.Never;

    /// Footer Pause/Continue stays available during a prompt; both stay off while Stop is in progress.
    public bool CanPauseResume => !IsSafetyStopping && (IsAwaitingOperator
        || (IsRunning && (RunTest.Run.AllowsTransportPause || _openTap.IsExecuting)));

    /// Footer Stop matches the Run header: abort a run or cancel an in-panel prompt.
    public bool CanSafetyStop => IsRunning || IsAwaitingOperator || Instruments.IsQueryingIdentity;

    /// Pause glyph when not soft-paused and not awaiting (including idle affordance).
    public bool ShowPauseIcon => !IsPaused && !PromptOwnsTransport;
    /// Resume (play) when soft-paused and not awaiting operator input.
    public bool ShowResumeIcon => IsPaused && !PromptOwnsTransport;
    /// Continue when the host is waiting on an operator interaction.
    public bool ShowContinueIcon => PromptOwnsTransport && !IsUnpausableWait;

    /// Single glyph for the Pause/Resume/Continue footer button (always visible).
    public FASymbol PauseResumeSymbol
    {
        get
        {
            if (PromptOwnsTransport)
            {
                return IsUnpausableWait ? FASymbol.Clock : FASymbol.Accept;
            }

            // This withdraws a pause that has not begun. Nothing is held that could play.
            if (IsPaused && RunningWait == WaitPausePolicy.AfterWait) return FASymbol.Undo;
            return IsPaused ? FASymbol.PlayFilled : FASymbol.PauseFilled;
        }
    }

    public string PauseResumeLabel
    {
        get
        {
            if (IsUnpausableWait) return "View wait";
            if (PromptOwnsTransport)
            {
                return IsOnRunPage && _openTap.PendingInteraction?.RequiresDeliberateConfirmation != true ? "Continue"
                    : _openTap.PendingInteraction?.Wait is null ? "Review prompt" : "Review wait";
            }

            // Nothing is held yet, so there is nothing to resume.
            if (RunningWait == WaitPausePolicy.AfterWait) return IsPaused ? "Don't pause" : "Pause after wait";
            return IsPaused ? "Resume" : "Pause";
        }
    }

    public string PauseResumeTip
    {
        get
        {
            if (IsUnpausableWait) return "Show the timed wait on Run";
            if (RunningWait == WaitPausePolicy.AfterWait) return IsPaused ? "Don't pause after this wait" : "Pause after wait. The countdown keeps running.";
            if (RunningWait == WaitPausePolicy.FreezeCountdown) return IsPaused ? "Resume the countdown" : "Pause the countdown";
            if (PromptOwnsTransport)
            {
                return IsOnRunPage && _openTap.PendingInteraction?.RequiresDeliberateConfirmation != true
                    ? "Continue the operator prompt" : $"Review the {(_openTap.PendingInteraction?.Wait is null ? "waiting prompt" : "timed wait")} on Run";
            }

            return IsPaused ? "Resume the run" : "Pause the run";
        }
    }

    public string SafetyStopLabel => IsSafetyStopping ? "Cancel shutdown" : StopRunCopy.Label;

    public string SafetyStopTip
    {
        get
        {
            if (IsSafetyStopping)
                return StopRunCopy.CancelShutdownTip;
            if (IsAwaitingOperator && _openTap.PendingInteraction?.ContinueOnly != true)
                return StopRunCopy.CancelPromptTip;
            return StopRunCopy.CooperativeTip;
        }
    }

    public string ControlStatus => FormatControlStatus(includePrompt: true);

    /// Compact pane is 48px — never the full operator prompt (that lives on the Run board).
    public string CompactControlStatus => FormatControlStatus(includePrompt: false);

    private string FormatControlStatus(bool includePrompt)
    {
        if (RunControl.IsSafetyStopping)
        {
            return "Stopping…";
        }

        if (IsAwaitingOperator)
        {
            if (IsReadingPaused) return "Paused";
            if (IsPaused && !PromptOwnsTransport) return RunningWait == WaitPausePolicy.AfterWait ? "Pausing after wait" : "Countdown paused";
            if (includePrompt && !string.IsNullOrWhiteSpace(_openTap.OperatorPromptMessage))
            {
                return _openTap.OperatorPromptMessage;
            }

            return RunningWait is not null ? "Timed wait" : "Awaiting operator";
        }

        if (RunControl.IsPaused)
        {
            return "Paused";
        }

        return RunControl.IsRunning ? "Running" : Instruments.IsQueryingIdentity ? "Querying identity" : "Idle";
    }

    /// Assertive while Stop is in progress. Off while awaiting so the prompt card
    /// is the only live region (footer still shows the prompt text visually).
    public AutomationLiveSetting ControlStatusLiveSetting
    {
        get
        {
            if (IsSafetyStopping)
            {
                return AutomationLiveSetting.Assertive;
            }

            if (IsAwaitingOperator)
            {
                return AutomationLiveSetting.Off;
            }

            return AutomationLiveSetting.Polite;
        }
    }

    [Reactive]
    private NavItem? _selectedItem;

    [Reactive]
    private object? _currentPage;

    /// Whether the left nav pane is expanded (false = compact / icon-only footer).
    [Reactive]
    private bool _isNavPaneOpen = true;

    /// True while deferred startup (OpenTAP warm / retention) is still running after first paint.
    [Reactive]
    private bool _isStartingUp;

    [Reactive]
    private string _startupStatus = string.Empty;

    /// Marks the shell as starting so the overlay shows before heavy work.
    public void BeginStartup(string status)
    {
        IsStartingUp = true;
        StartupStatus = status;
    }

    /// Clears the startup overlay after deferred work finishes.
    public void CompleteStartup()
    {
        IsStartingUp = false;
        StartupStatus = string.Empty;
        if (SelectedItem?.Id == "Settings" && CurrentPage is SettingsViewModel settings)
        {
            OnSettingsShown(settings);
        }
    }

    private bool _syncingNavSelection;

    private ReportActionAuthorization? _printTransit;

    public void NavigateTo(NavItem? item) => NavigateCore(item, null);

    private void NavigateCore(NavItem? item, ReportActionAuthorization? directed)
    {
        if (item is null || _syncingNavSelection)
        {
            return;
        }

        // Only the one internal Results-to-Preview navigation preserves the handoff.
        if (directed is null || !ReferenceEquals(item.ViewModel, ReportPreview))
            Interlocked.Exchange(ref _printTransit, null)?.Dispose();
        if (!ReferenceEquals(CurrentPage, item.ViewModel))
        {
            ReportPreview.CancelPendingAction();
            Results.CancelPendingReportAction();
        }
        CurrentPage = item.ViewModel;
        _syncingNavSelection = true;
        try
        {
            SelectedItem = NavigationItems.Contains(item)
                ? item
                : NavigationItems.FirstOrDefault(i =>
                      i.Id == NavSelectionId(item.Id))
                  ?? SelectedItem;
        }
        finally
        {
            _syncingNavSelection = false;
        }
        _settingsStore.UiState.SelectedPageId = item.Id;
        this.RaisePropertyChanged(nameof(PauseResumeLabel));
        this.RaisePropertyChanged(nameof(PauseResumeTip));
        RunTest.SessionPanel.TouchActivity();
        if (item.Id == ShellNavigationPolicy.Results)
        {
            RunTest.ClearRunCompletionNotice();
            _ = Results.LoadRunsAsync();
        }
        else if (item.Id == ShellNavigationPolicy.Inspect)
        {
            Inspect.Refresh();
        }
        else if (item.Id == ShellNavigationPolicy.Settings && CurrentPage is SettingsViewModel settings)
        {
            OnSettingsShown(settings);
        }
    }

    public void NavigateToPageId(string pageId)
    {
        var item = _allPages.FirstOrDefault(i => i.Id == pageId);
        NavigateTo(item);
    }

    private static void OnSettingsShown(SettingsViewModel settings)
    {
        settings.EnsurePackagesLoaded();
        settings.RefreshStationHealthSummary();
        settings.ElectricalShutdown.Refresh();
        settings.RefreshRestorations();
    }

    /// Rebuilds left nav for the saved engineer-mode presentation (not authentication).
    public void ApplyNavigationPolicy()
    {
        var engineer = _settingsStore.AppSettings.IsEngineerDebugMode;
        Home.ApplyEngineerPresentation(engineer);
        var visible = _catalog.Pages
            .Where(p => ShellNavigationRules.IsPersistentNav(p.Descriptor, engineer))
            .OrderBy(p => p.Descriptor.Order)
            .Select(p => _allPages.First(item => item.Id == p.Descriptor.Id))
            .ToArray();
        ShellNavigationPolicy.SyncCollection(NavigationItems, visible);

        var currentId = CurrentPage is null
            ? null
            : _allPages.FirstOrDefault(p => ReferenceEquals(p.ViewModel, CurrentPage))?.Id;
        if (currentId is null)
        {
            return;
        }

        if (CanRemain(currentId, engineer))
        {
            NavigateToPageId(currentId);
            return;
        }

        NavigateTo(NavigationItems[0]);
    }

    private NavItem ResolveStartupPage()
    {
        var id = _settingsStore.UiState.SelectedPageId;
        var page = _allPages.FirstOrDefault(i => i.Id == id);
        var engineer = _settingsStore.AppSettings.IsEngineerDebugMode;
        if (page is not null && CanRemain(page.Id, engineer))
        {
            return page;
        }

        return NavigationItems[0];
    }

    private bool CanRemain(string pageId, bool engineerMode)
    {
        var shellPage = _catalog.Find(pageId);
        return shellPage is not null
               && ShellNavigationRules.CanRemainOnPage(shellPage.Descriptor, engineerMode);
    }

    private string NavSelectionId(string pageId)
    {
        var shellPage = _catalog.Find(pageId);
        return shellPage is null
            ? pageId
            : ShellNavigationRules.NavSelectionId(shellPage.Descriptor);
    }

    private static NavItem ToNavItem(ShellPage page)
    {
        if (!Enum.TryParse<FASymbol>(page.Descriptor.SymbolName, ignoreCase: false, out var symbol))
        {
            throw new InvalidOperationException(
                $"Unknown shell symbol '{page.Descriptor.SymbolName}' for page '{page.Descriptor.Id}'.");
        }

        return new NavItem
        {
            Id = page.Descriptor.Id,
            Title = page.Descriptor.Title,
            ViewModel = page.ViewModel,
            Symbol = symbol,
        };
    }

    private void OnStationBindRequested(object? sender, StationBindRequestedEventArgs request)
    {
        var slot = request.SlotNames.Count > 0 ? request.SlotNames[0] : null;
        Instruments.FocusProgram(request.PlanId, slot);
        NavigateToPageId(ShellNavigationPolicy.Instruments);
    }

    private void OnReportOpened(object? sender, string path)
    {
        NavigateToPageId(ShellNavigationPolicy.ReportPreview);
        _ = ReportPreview.LoadFromPathAsync(path);
    }

    private void RaiseTransportProps()
    {
        this.RaisePropertyChanged(nameof(IsPaused));
        this.RaisePropertyChanged(nameof(IsRunning));
        this.RaisePropertyChanged(nameof(IsSafetyStopping));
        this.RaisePropertyChanged(nameof(IsAwaitingOperator));
        this.RaisePropertyChanged(nameof(ControlStatusLiveSetting));
        this.RaisePropertyChanged(nameof(ControlStatus));
        this.RaisePropertyChanged(nameof(CompactControlStatus));
        this.RaisePropertyChanged(nameof(PauseResumeLabel));
        this.RaisePropertyChanged(nameof(PauseResumeTip));
        this.RaisePropertyChanged(nameof(SafetyStopLabel));
        this.RaisePropertyChanged(nameof(SafetyStopTip));
        this.RaisePropertyChanged(nameof(ShowPauseIcon));
        this.RaisePropertyChanged(nameof(ShowResumeIcon));
        this.RaisePropertyChanged(nameof(ShowContinueIcon));
        this.RaisePropertyChanged(nameof(PauseResumeSymbol));
        this.RaisePropertyChanged(nameof(CanPauseResume));
        this.RaisePropertyChanged(nameof(CanSafetyStop));
    }

    private async Task PauseResumeAsync()
    {
        if (!CanPauseResume)
        {
            return;
        }

        if (PromptOwnsTransport)
        {
            await ContinueOperatorAsync().ConfigureAwait(true);
            return;
        }

        if (RunControl.IsPaused)
        {
            Resume();
            return;
        }

        Pause();
    }

    private bool IsOnRunPage => SelectedItem?.Id == ShellNavigationPolicy.RunTest;

    private async Task ContinueOperatorAsync()
    {
        if (!IsOnRunPage)
        {
            NavigateToPageId(ShellNavigationPolicy.RunTest);
            RunTest.RevealWaitingOperatorRequest();
            return;
        }

        await RunTest.ContinueOperatorAttentionAsync().ConfigureAwait(true);
    }

    private void Pause()
    {
        if (!CanPauseResume || PromptOwnsTransport) return;
        RunControl.Pause();
        _openTap.Pause();
    }

    private void Resume()
    {
        if (!CanPauseResume || PromptOwnsTransport) return;
        RunControl.Resume();
        _openTap.ResumeTransport();
    }

    private void SafetyStop()
    {
        if (RunControl.IsSafetyStopping)
        {
            RunControl.CancelSafetyShutdown();
            return;
        }

        if (!RunControl.IsRunning && !IsAwaitingOperator)
        {
            Instruments.StopIdentityQuery();
            return;
        }

        var wasRunning = RunControl.IsRunning;
        try
        {
            if (wasRunning) RunControl.RequestSafetyStop(_openTap.StopRun);
            else _openTap.StopRun(() => { });
        }
        finally
        {
            if (wasRunning && !_openTap.OwnsSafetyStopCallback)
            {
                try { _safety?.SafeIdle(); }
                catch { /* The Worker stop was already requested. */ }
            }
        }
    }
}
