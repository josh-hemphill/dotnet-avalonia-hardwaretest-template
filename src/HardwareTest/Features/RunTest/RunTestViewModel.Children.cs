using System.ComponentModel;
using System.Reactive.Linq;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Diagnostics;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.Core.Storage;
using HardwareTest.Core.Time;
using HardwareTest.Features.Shell;
using HardwareTest.OpenTap.Host;
using ReactiveUI;

namespace HardwareTest.Features.RunTest;

public partial class RunTestViewModel
{
    /// Builds child panels. Lambdas capture fields assigned later in this method — call only from the ctor.
    private void CreateChildPanels(
        IOpenTapPlanSession plan,
        IOpenTapRunSession runSession,
        IOpenTapStationSession station,
        OperatorSession session,
        IRunControl runControl,
        IReportService reportService,
        IRunStore runStore,
        AppSettings settings,
        ISettingsStore? settingsStore,
        IDutHistoryService? dutHistory,
        BuildInfo buildInfo,
        IStorageHealthService? storageHealth,
        IVisaModeController? visaModeController,
        ISafetyController? safety,
        IClock clock,
        IOperatorCredentialBroker? credentialBroker,
        IStationHealthStore? stationHealthStore,
        IStationHealthGate? stationHealthGate)
    {
        StepDetail = new StepDetailViewModel(
            () => OpenSelectedDetail(revealDetail: true),
            () => Workspace?.OpenSteps());
        Interaction = new InteractionHostViewModel(() => ProgramSelection?.SelectedProgram?.Path, () => _runControl.IsPaused, PostToUi);
        Live = new LivePresentationViewModel();
        ProgramSelection = new ProgramSelectionViewModel(
            status => Status = status,
            () => IsEngineerDebugMode,
            token => LoadSelectedProgramAsync(cancellationToken: token),
            () => SessionPanel.RefreshSessionSummary(),
            () => IsSelectedProgramReady,
            () => IsRunning || _runControl.IsRunning,
            id => settings.NativeGpibSimulation is not { IsMapped: true } profile
                || profile.Scenarios?.Any(item => item.ProgramId == id) == true);
        SessionPanel = new OperatorSessionPanelViewModel(
            session,
            settings,
            status => Status = status,
            () => ProgramSelection.SelectedProgram,
            ClearSessionAttempts,
            clock,
            credentialBroker,
            () => IsRunning);
        StationOverrides = new StationOverridesViewModel(
            plan,
            station,
            settings,
            settingsStore,
            status => Status = status,
            () => IsEngineerDebugMode,
            () => IsRunning,
            () => StepTree.SelectedStep,
            () => ProgramSelection.SelectedProgram,
            summary => StepDetail.ConditionSummary = summary,
            message => InvalidateSelectedProgram(message),
            () => !ProgramSelection.IsBusy && IsSelectedProgramReady);
        StepTree = new StepTreeViewModel(
            () => _plan.StepTree,
            path => Run.FindAttempt(path),
            () => OpenSelectedDetail(revealDetail: true),
            RefreshHero,
            () => CurrentStepPath);
        Run = new RunExecutionViewModel(
            this,
            _plan,
            runSession,
            station,
            session,
            runControl,
            reportService,
            runStore,
            settings,
            dutHistory,
            buildInfo,
            _progress,
            ProgramSelection,
            SessionPanel,
            StationOverrides,
            StepTree,
            StepDetail,
            Interaction,
            Live,
            storageHealth,
            visaModeController,
            safety,
            clock,
            OnStationNotReady,
            stationHealthStore,
            stationHealthGate);
        Workspace = new RunWorkspaceViewModel(
            () => SessionPanel.SessionBlocked,
            () => Interaction.IsAwaitingOperator,
            () => Live.HasChartData,
            () => StepTree.SelectedStep is not null,
            visible => StepDetail.ShowDetailRegion = visible,
            () => StepTree.HasHierarchyOverview,
            () => IsCompactLayout,
            () => IsRunning);
        runControl.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(IRunControl.IsSafetyStopping))
            {
                PostToUi(RaiseHeaderStopCopy);
            }
            else if (args.PropertyName is nameof(IRunControl.IsPaused))
            {
                _ = Interlocked.Increment(ref _pauseChanges);
                PostToUi(RefreshPauseState);
            }
        };
        runSession.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(IOpenTapRunSession.IsAwaitingOperator))
            {
                // A settings read can also publish a Worker snapshot on the RPC thread.
                PostToUi(RaiseHeaderStopCopy);
            }
        };
    }

    /// Change DUT is idle-only — clearing identity mid-run would hide the live board.
    public bool ShowHeaderChangeSession => !SessionPanel.SessionBlocked && !IsRunning;

    /// True when Stop occupies the header action slot (run in progress or operator prompt).
    public bool ShowHeaderStop => CanSafetyStop;

    /// True when Run occupies the header action slot (idle, including gated-disabled).
    public bool ShowHeaderRun => !CanSafetyStop;

    public string HeaderStopLabel
    {
        get
        {
            if (_runControl.IsSafetyStopping)
            {
                return "Cancel shutdown";
            }

            return StopRunCopy.Label;
        }
    }

    public string HeaderStopTip
    {
        get
        {
            if (_runControl.IsSafetyStopping)
            {
                return StopRunCopy.CancelShutdownTip;
            }

            if ((Interaction.IsAwaitingOperator || _runSession.IsAwaitingOperator) && !Interaction.ContinueOnly)
            {
                return StopRunCopy.CancelPromptTip;
            }

            return StopRunCopy.CooperativeTip;
        }
    }

    private void RaiseHeaderStopCopy()
    {
        this.RaisePropertyChanged(nameof(HeaderStopLabel));
        this.RaisePropertyChanged(nameof(HeaderStopTip));
        this.RaisePropertyChanged(nameof(CanSafetyStop));
        this.RaisePropertyChanged(nameof(ShowHeaderRun));
        this.RaisePropertyChanged(nameof(ShowHeaderStop));
    }

    /// Binds catalog identity and session requirements for the selected program.
    private void ApplySelectedProgram(ProgramItemViewModel program)
    {
        Session.SelectProgram(program.Id, program.Path, program.DisplayName, program.DutFamily);
        Session.ApplyProgramRequirements(program.Requirements);
        RefreshStationHealthGate();
    }

    /// CanExecute for Continue without ReactiveUI WhenAnyValue (ViewModel tests do not boot RxAppBuilder).
    private static IObservable<bool> ObserveAwaitingOperator(InteractionHostViewModel interaction)
    {
        return Observable.Create<bool>(observer =>
        {
            observer.OnNext(interaction.IsAwaitingOperator && interaction.ReadoutReady);
            void Handler(object? sender, PropertyChangedEventArgs args)
            {
                if (string.IsNullOrEmpty(args.PropertyName)
                    || args.PropertyName is nameof(InteractionHostViewModel.IsAwaitingOperator) or nameof(InteractionHostViewModel.ReadoutReady))
                {
                    observer.OnNext(interaction.IsAwaitingOperator && interaction.ReadoutReady);
                }
            }

            interaction.PropertyChanged += Handler;
            return () => interaction.PropertyChanged -= Handler;
        });
    }
}
