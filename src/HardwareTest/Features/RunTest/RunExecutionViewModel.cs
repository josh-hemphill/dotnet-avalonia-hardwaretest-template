using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HardwareTest.Core.BenchReferences;
using HardwareTest.Core.Diagnostics;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Reporting;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.Core.Storage;
using HardwareTest.Core.Text;
using HardwareTest.Core.Time;
using HardwareTest.OpenTap.Host;
using ReactiveUI;
using Serilog.Context;

namespace HardwareTest.Features.RunTest;

/// Run / Run Selected / Cancel pipeline: station binding, execution, attempt ledger, persistence and reports.
public sealed partial class RunExecutionViewModel : ReactiveObject
{
    private readonly IRunBoardHost _host;
    private readonly IOpenTapPlanSession _plan;
    private readonly IOpenTapRunSession _runSession;
    private readonly IOpenTapStationSession _station;
    private readonly OperatorSession _session;
    private readonly IRunControl _runControl;
    private readonly IReportService _reportService;
    private readonly IRunStore _runStore;
    private readonly AppSettings _settings;
    private readonly IDutHistoryService? _dutHistory;
    private readonly BuildInfo _buildInfo;
    private readonly IProgress<OpenTapProgress> _progress;
    private readonly ProgramSelectionViewModel _programs;
    private readonly OperatorSessionPanelViewModel _sessionPanel;
    private readonly StationOverridesViewModel _stationOverrides;
    private readonly StepTreeViewModel _stepTree;
    private readonly StepDetailViewModel _stepDetail;
    private readonly InteractionHostViewModel _interaction;
    private readonly LivePresentationViewModel _live;
    private readonly IStorageHealthService? _storageHealth;
    private readonly IVisaModeController? _visaModeController;
    private readonly ISafetyController? _safety;
    private readonly IClock _clock;
    private readonly Action<string, IReadOnlyList<string>>? _onStationNotReady;
    private readonly IStationHealthStore? _stationHealthStore;
    private readonly IStationHealthGate? _stationHealthGate;


    public RunExecutionViewModel(
        IRunBoardHost host,
        IOpenTapPlanSession plan,
        IOpenTapRunSession runSession,
        IOpenTapStationSession station,
        OperatorSession session,
        IRunControl runControl,
        IReportService reportService,
        IRunStore runStore,
        AppSettings settings,
        IDutHistoryService? dutHistory,
        BuildInfo buildInfo,
        IProgress<OpenTapProgress> progress,
        ProgramSelectionViewModel programs,
        OperatorSessionPanelViewModel sessionPanel,
        StationOverridesViewModel stationOverrides,
        StepTreeViewModel stepTree,
        StepDetailViewModel stepDetail,
        InteractionHostViewModel interaction,
        LivePresentationViewModel live,
        IStorageHealthService? storageHealth = null,
        IVisaModeController? visaModeController = null,
        ISafetyController? safety = null,
        IClock? clock = null,
        Action<string, IReadOnlyList<string>>? onStationNotReady = null,
        IStationHealthStore? stationHealthStore = null,
        IStationHealthGate? stationHealthGate = null)
    {
        _host = host;
        _plan = plan;
        _runSession = runSession;
        _station = station;
        _session = session;
        _runControl = runControl;
        _reportService = reportService;
        _runStore = runStore;
        _settings = settings;
        _dutHistory = dutHistory;
        _buildInfo = buildInfo;
        _progress = progress;
        _programs = programs;
        _sessionPanel = sessionPanel;
        _stationOverrides = stationOverrides;
        _stepTree = stepTree;
        _stepDetail = stepDetail;
        _interaction = interaction;
        _live = live;
        _storageHealth = storageHealth;
        _visaModeController = visaModeController;
        _safety = safety;
        _clock = clock ?? SystemClock.Instance;
        _onStationNotReady = onStationNotReady;
        _stationHealthStore = stationHealthStore;
        _stationHealthGate = stationHealthGate;

        RunCommand = ReactiveCommand.CreateFromTask(() => ExecuteRunAsync(RunChoice.Program));
        RunSelectedCommand = ReactiveCommand.CreateFromTask(() => ExecuteRunAsync(RunChoice.SelectedStep));
        RunDiagnosticsCommand = ReactiveCommand.CreateFromTask(() => ExecuteRunAsync(RunChoice.DiagnosticList));
        CancelCommand = ReactiveCommand.Create(Cancel);
    }

    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> RunCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> RunSelectedCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> RunDiagnosticsCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> CancelCommand { get; }

    public StepAttemptSummary? FindAttempt(string stepPath)
        => _attemptLedger.TryGetValue(stepPath, out var ledger) ? ledger : null;

    public bool AllowsTransportPause
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public void Cancel()
    {
        if (_runControl.IsSafetyStopping)
        {
            _runControl.CancelSafetyShutdown();
            return;
        }

        if (!_runControl.IsRunning && !_runSession.IsAwaitingOperator)
        {
            return;
        }

        var wasRunning = _runControl.IsRunning;
        try
        {
            if (wasRunning) _runControl.RequestSafetyStop(_runSession.StopRun);
            else _runSession.StopRun(() => { });
        }
        finally
        {
            if (wasRunning && !_runSession.OwnsSafetyStopCallback)
            {
                try { _safety?.SafeIdle(); }
                catch { /* The Worker stop was already requested. */ }
            }
        }
    }

    private enum RunChoice { Program, SelectedStep, DiagnosticList }

    private async Task ExecuteRunAsync(RunChoice choice)
    {
        if (_approvalPending) return;
        if (_host.IsRunning)
        {
            BlockStart(RunBannerSeverity.Warning, "Already running.");
            return;
        }
        if (_host is RunTestViewModel managingBoard && managingBoard.References.IsManagementPending)
        {
            BlockStart(RunBannerSeverity.Warning, "Reference management is still in progress. Wait for its saved result and confirm the reference context before Run.");
            return;
        }

        if (_host is RunTestViewModel runBoard)
        {
            runBoard.RefreshStorageHealth();
        }

        var health = _storageHealth?.GetDataVolumeHealth();
        if (health?.Level == StorageHealthLevel.Critical)
        {
            BlockStart(
                RunBannerSeverity.Error,
                health.Message + " Clear space or adjust retention under Settings → Storage.");
            return;
        }

        if (RestorationBlock() is { } pending)
        {
            BlockStart(RunBannerSeverity.Error, pending);
            return;
        }
        _sessionPanel.ApplyIdleStaleCheck();
        _sessionPanel.RefreshRequirementFlags();
        _sessionPanel.RefreshSessionSummary();
        if (_sessionPanel.SessionBlocked || !_session.CanRun)
        {
            _sessionPanel.ShowSessionForm = true;
            var msg = _sessionPanel.IsStalePrompt || _sessionPanel.IsIdleWarningPrompt
                ? $"Still testing {_session.DutSerial}? Confirm Same DUT or Change Session."
                : "Confirm DUT and required session information before Run.";
            _host.Status = msg;
            if (_host is RunTestViewModel sessionBoard) sessionBoard.SetSessionGateBanner(RunBannerSeverity.Warning, msg);
            else _host.SetBanner(RunBannerSeverity.Warning, msg);
            _sessionPanel.RefreshSessionSummary();
            return;
        }

        var program = _programs.SelectedProgram;
        if (program is null)
        {
            BlockStart(RunBannerSeverity.Warning, "Select a program.");
            return;
        }

        if (_host is RunTestViewModel selectedBoard && !selectedBoard.IsProgramReadyFor(program))
        {
            _host.Status = selectedBoard.ProgramAvailabilityMessage;
            return;
        }

        var gate = EvaluateHealth(program);
        if (!CanBeginWithHealth(gate)) return;

        RunSelectionEvidence? listRequest = null;
        if (choice == RunChoice.DiagnosticList)
        {
            try { listRequest = CaptureDiagnosticList(); }
            catch (InvalidOperationException error)
            {
                BlockStart(RunBannerSeverity.Warning, error.Message);
                return;
            }
        }

        var singleStep = choice == RunChoice.SelectedStep;
        var target = singleStep && _stepTree.SelectedStep is { } step ? new SelectionTarget(step.Id, step.Path, step.Name) : null;
        var stagePath = _stepTree.SelectedStage?.Path;
        if (singleStep && !CanRunSelection(target?.Path)) return;

        var overlay = singleStep ? CaptureOverlay(program) : null;
        var requestedChanges = _stationOverrides.RequestedChanges(target?.Id, overlay?.Enabled);
        // Even a ready plan replays saved parameters during preparation. Refuse
        // incomplete inputs before replay can replace a live temporary value.
        // PrepareStation rechecks the selection and inputs after loading.
        if (overlay is not null && !_stationOverrides.CanPrepareDebugPatch())
        {
            BlockStart(RunBannerSeverity.Error, $"The debug overlay could not be applied. {_host.Status}");
            return;
        }
        var healthEvidence = gate?.Evidence;
        if (gate is { CanRequestVariance: true, Evidence: { } expired })
        {
            healthEvidence = await ConfirmExpiredAsync(program, gate, expired, target);
            if (healthEvidence is null) return;
            if ((listRequest is not null && !MatchesDiagnosticList(listRequest))
                || (singleStep && CaptureOverlay(program) != overlay)
                || _stationOverrides.RequestedChanges(target?.Id, overlay?.Enabled) != requestedChanges)
            {
                BlockStart(RunBannerSeverity.Warning, "The run settings changed during approval. Check the selection and request approval again.");
                return;
            }
        }

        _host.IsRunning = true;
        if (_host is RunTestViewModel resettingBoard) resettingBoard.SetReferenceOutcome(null, [], RunResult.Unknown);
        if (_host is RunTestViewModel startingBoard) startingBoard.ClearRunCompletionNotice();
        _live.ResetForRun();
        _host.HistoryBanner = string.Empty;
        _host.ResetPumpForRun();
        _stepDetail.DetailLines.Clear();
        _interaction.Clear();
        _host.OverallPercent = 0;
        _host.HasBanner = false;
        _host.BannerMessage = string.Empty;
        _host.IterationText = string.Empty;
        var cts = new CancellationTokenSource();
        AllowsTransportPause = true;
        _runControl.AttachRun(cts);

        try
        {
            await RunPipelineAsync(target, listRequest, stagePath, program, overlay, requestedChanges, gate, healthEvidence, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            await _host.RunOnUiAsync(() =>
            {
                _host.Status = "Run cancelled.";
                _host.SetBanner(RunBannerSeverity.Warning, _host.Status);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _host.RunOnUiAsync(() =>
            {
                _host.Status = $"Error: {ex.Message}";
                _host.SetBanner(RunBannerSeverity.Error, $"Run error: {ex.Message}");
            }).ConfigureAwait(false);
        }
        finally
        {
            await _host.RunOnUiAsync(() =>
            {
                EndTransportPause();
                _runControl.DetachRun();
                _host.IsRunning = false;
                _stepTree.EndFullRun();
                _interaction.IsAwaitingOperator = false;
                _interaction.OperatorPromptMessage = null;
                _interaction.Clear();
                _host.OverallPercent = 0;
                _sessionPanel.RefreshSessionSummary();
                _host.RefreshHero();
                if (RestorationBlock() is { } message)
                    _host.SetBanner(RunBannerSeverity.Error, message);
            }).ConfigureAwait(false);
            cts.Dispose();
        }
    }

    private void EndTransportPause()
    {
        AllowsTransportPause = false;
        if (!_runSession.IsExecuting) _runSession.ResumeTransport();
    }

}
