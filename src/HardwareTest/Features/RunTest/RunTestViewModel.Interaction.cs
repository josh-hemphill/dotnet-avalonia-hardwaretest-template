using System.Threading.Tasks;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Features.RunTest;

public partial class RunTestViewModel
{
    private bool _submittingOperatorResponse;

    /// Starts Continue from desktop automation that lets the UI process the acknowledgement.
    public void ContinueOperatorAttention() => _ = ContinueOperatorAttentionAsync();

    /// Continues from the window-level transport bar and waits for the Worker response.
    public Task ContinueOperatorAttentionAsync()
    {
        if (_runSession.PendingInteraction?.RequiresDeliberateConfirmation != true
            && !Interaction.RequiresDeliberateConfirmation)
        {
            return ContinueOperatorAsync();
        }

        RevealWaitingOperatorRequest();
        return Task.CompletedTask;
    }

    internal void RevealWaitingOperatorRequest()
    {
        if (_runSession.PendingInteraction is { } request)
        {
            Interaction.Apply(request, fallbackMessage: null);
            Interaction.IsAwaitingOperator = true;
            _ = PinWaitingStep();
            RefreshHero();
            Interaction.RequestAttention();
        }
    }

    private bool PinWaitingStep()
    {
        if (!Interaction.IsAwaitingOperator || Interaction.ProducerStepId is not { } id)
        {
            return false;
        }

        var step = StepTree.FindStepById(id.ToString());
        CurrentStepName = step?.Name ?? Interaction.ProducerStepName ?? string.Empty;
        CurrentStepPath = step?.Path ?? string.Empty;
        return true;
    }

    /// Reveals the waiting step under the docked operator prompt.
    private void ShowCurrentStep()
    {
        _ = PinWaitingStep();
        Workspace.OpenSteps();
        StepTree.JumpToCurrent(changeScope: true);
    }

    /// The host clock finished a timed wait. Dismiss its card without touching a manual pause.
    private void CloseElapsedWait(string requestId)
    {
        CompleteOperatorResponse(requestId);
        ReportPauseAfterWait();
        RefreshHero();
    }

    private void ReportPauseAfterWait()
    {
        if (_runControl.IsPaused) Status = "Paused. Select Resume to continue.";
    }

    /// Pause and Resume can come from the wait card, the transport bar or the host.
    private void RefreshPauseState()
    {
        Interaction.RefreshWaitPause();
        // A stopped run also releases its pause, after its result is already in the status line.
        if (Interaction is { IsAwaitingOperator: true, IsWaitRunning: true }) Status = WaitStatus(Interaction.ProducerStepName);
        RefreshHero();
    }

    private string WaitStatus(string? step)
        => $"{(Interaction.IsWaitFrozen ? "Paused" : "Waiting")} — {step ?? "Timed wait"}";

    private void TogglePauseWait()
    {
        if (!Interaction.ActionsReady) return;
        if (_runSession.PendingInteraction?.Wait is not { Running: true, Pause: not WaitPausePolicy.Never }) return;
        Session.TouchActivity();
        if (_runControl.IsPaused)
        {
            _runControl.Resume();
            _runSession.ResumeTransport();
        }
        else
        {
            _runControl.Pause();
            _runSession.Pause();
        }
    }

    private string FrameStatus(PendingFrame frame)
    {
        // The step's own "Running …" line can arrive with or after its open wait.
        if (_runSession.PendingInteraction is { Wait: { } wait } open)
            return wait.Running ? WaitStatus(open.ProducerStepName) : $"Awaiting — {open.ProducerStepName ?? "Timed wait"}";
        return _runControl.IsPaused ? $"Paused — {frame.Status}"
            : frame.Awaiting ? $"Awaiting — {frame.Status}" : frame.Status!;
    }

    /// The engine can report a step as started after that step has already asked the operator.
    private string? StepStatus(StepUpdate update)
        => update.Status == "Running" && _runSession.PendingInteraction is { Wait: not { Running: true } } open
            && open.ProducerStepId?.ToString() == update.Id ? "Awaiting operator" : update.Status;

    private async Task ContinueOperatorAsync(bool skipWait = false)
    {
        if (Interaction.IsWaitRunning && !skipWait) return;
        if (_submittingOperatorResponse || Interaction.IsDiagramExpanded || !Interaction.ActionsReady
            || (!Interaction.IsAwaitingOperator && !_runSession.IsAwaitingOperator))
        {
            return;
        }

        var request = _runSession.PendingInteraction;
        if (!Interaction.TryCollectResponse(request, out var values))
        {
            Status = Interaction.InteractionValidationError!;
            _ = PinWaitingStep();
            RefreshHero();
            return;
        }

        if (skipWait && request?.Wait is not { CanSkip: true }) return;

        Status = skipWait ? "Skipping wait…" : "Continuing…";
        Session.TouchActivity();
        if (request is null)
        {
            _runControl.Resume();
            _runSession.ResumeTransport();
            CompleteOperatorResponse(requestId: null);
            return;
        }

        var acknowledged = false;
        _submittingOperatorResponse = true;
        try
        {
            acknowledged = await _runSession.SubmitOperatorResponseAsync(
                skipWait ? OperatorInteractionResponse.Skip(request.Id)
                    : OperatorInteractionResponse.Continue(request.Id, values,
                        request.Readout is { RequireInRange: true } ? request.ReadoutSequence : null)).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                _submittingOperatorResponse = false;
                if (!Interaction.IsAwaitingOperator || Interaction.RequestId != request.Id) return;
                var pending = _runSession.PendingInteraction;
                if (pending is not null && pending.Id != request.Id)
                {
                    RevealWaitingOperatorRequest();
                    return;
                }
                if (!acknowledged && pending?.Id == request.Id)
                {
                    Interaction.Apply(pending, fallbackMessage: null);
                    Interaction.RejectReading(request);
                    var message = request.Wait is not null
                        ? $"{(skipWait ? "Skip wait" : "Start wait")} was not confirmed. Select it again to retry."
                        : request.Readout is { RequireInRange: true }
                            ? "Continue was not confirmed. Review the latest reading and try again."
                            : "Continue was not confirmed. Your entries are retained. Select Continue to retry.";
                    Interaction.InteractionValidationError = message;
                    Status = message;
                    return;
                }

                // The host keeps a pause requested during the wait, so the shell must too.
                if (request.Wait is not { Running: true }) _runControl.Resume();
                CompleteOperatorResponse(request.Id);
                ReportPauseAfterWait();
            }).ConfigureAwait(false);
        }
    }

    private void CompleteOperatorResponse(string? requestId)
    {
        ClearPendingOperatorState(requestId);
        if (Interaction.RequestId != requestId) return;
        Interaction.Clear();
        Interaction.IsAwaitingOperator = false;
        Interaction.OperatorPromptMessage = null;
        ScheduleScrollToCurrentStep(changeScope: false);
    }

    private void ScheduleScrollToCurrentStep(bool changeScope = true)
    {
        void Scroll()
        {
            StepTree.JumpToCurrent(changeScope);
            if (StepTree.SelectedStep is null && !string.IsNullOrWhiteSpace(CurrentStepPath))
            {
                return;
            }

            StepTree.RaiseRequestScroll();
        }

        if (UiScheduler is not null)
        {
            UiScheduler(Scroll);
            return;
        }

        Scroll();
    }
}
