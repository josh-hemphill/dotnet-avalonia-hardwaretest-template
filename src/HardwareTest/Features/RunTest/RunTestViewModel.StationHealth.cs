using HardwareTest.Core.StationHealth;
using HardwareTest.Features.Shell;
using ReactiveUI;

namespace HardwareTest.Features.RunTest;

public partial class RunTestViewModel
{
    /// True when neither a run, session block, nor a station-health Block is holding start.
    private bool CanStartRunBase
        => !IsRunning
           && IsSelectedProgramReady
           && !ProgramSelection.IsBusy
           && !SessionPanel.SessionBlocked
           && _stationHealthDecision is not { Level: StationHealthGateLevels.Block, CanRequestVariance: false };
    public bool CanStartRun => CanStartRunBase && References.IsReady;

    /// Tooltip for Run / Run Selected reflecting why start is blocked when disabled.
    public string CanStartRunTip
    {
        get
        {
            if (IsRunning)
            {
                return StopRunCopy.InProgressTip;
            }

            if (!IsSelectedProgramReady || ProgramSelection.IsBusy)
                return ProgramAvailabilityMessage;

            if (SessionPanel.SessionBlocked)
            {
                if (SessionPanel.IsStalePrompt || SessionPanel.IsIdleWarningPrompt)
                {
                    return "Confirm Same DUT or Change Session before Run.";
                }

                return "Confirm DUT first.";
            }

            if (!References.IsReady) return References.ReadinessText;

            if (_stationHealthDecision is { } blocked
                && string.Equals(blocked.Level, StationHealthGateLevels.Block, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(blocked.Message))
            {
                return blocked.Message;
            }

            if (_stationHealthDecision is { } warned
                && string.Equals(warned.Level, StationHealthGateLevels.Warn, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(warned.Message))
            {
                return warned.Message;
            }

            return "Run the full suite.";
        }
    }

    /// Tooltip for Run Selected (same gates, plus hidden / whole-plan copy).
    public string CanStartRunSelectedTip
    {
        get
        {
            if (!CanStartRunBase)
            {
                return CanStartRunTip;
            }
            if (!References.IsReadyForRules(SelectedReferenceRules())) return "Choose compatible references for the selected tests before Run Selected.";

            if (StepTree.IsReadOnlyEvidenceSelection) return "Reference acceptance is saved evidence. Select the measured test or use Run to evaluate it again.";

            if (StepTree.SelectedStep is { } step && StepTree.IsWholePlanSelection(step.Path))
            {
                return "Run Selected needs a specific stage or step — not the entire program. Use Run for the full suite.";
            }

            if (!StepTree.IsSelectedStepVisible())
            {
                return "Select a visible stage or step to run.";
            }

            return "Run the selected leaf or section (subtree + Safe Shutdown). Use Run for the full suite.";
        }
    }

    /// True when Run Selected can start the current on-screen selection.
    public bool CanStartRunSelected
        => CanStartRunBase && References.IsReadyForRules(SelectedReferenceRules())
           && StepTree.IsSelectedStepVisible()
           && StepTree.SelectedStep is { } selected
           && !selected.IsReadOnlyEvidence && !StepTree.IsWholePlanSelection(selected.Path);

    /// Re-evaluates sidecar freshness for the selected program.
    public void RefreshStationHealthGate()
    {
        var program = ProgramSelection.SelectedProgram;
        _stationHealthDecision = program is null || _stationHealthGate is null
            ? null
            : _stationHealthGate.Evaluate(program.ToGateRequest() with
            {
                Training = _visaModeController?.EffectiveUseMockVisa ?? _settings.UseMockVisa,
            }, _clock);
        RaiseStartGates();
    }

    private void RaiseStartGates()
    {
        this.RaisePropertyChanged(nameof(CanEditDiagnostics));
        this.RaisePropertyChanged(nameof(CanStartDiagnostics));
        this.RaisePropertyChanged(nameof(DiagnosticRunTip));
        this.RaisePropertyChanged(nameof(CanStartRun));
        this.RaisePropertyChanged(nameof(CanStartRunTip));
        this.RaisePropertyChanged(nameof(CanStartRunSelected));
        this.RaisePropertyChanged(nameof(CanStartRunSelectedTip));
        this.RaisePropertyChanged(nameof(ShowStartBlockedTip));
    }
}
