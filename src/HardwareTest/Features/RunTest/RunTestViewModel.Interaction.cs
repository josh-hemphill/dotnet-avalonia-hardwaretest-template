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

    private async Task ContinueOperatorAsync()
    {
        if (_submittingOperatorResponse || Interaction.IsDiagramExpanded
            || (!Interaction.IsAwaitingOperator && !_runSession.IsAwaitingOperator))
        {
            return;
        }

        var request = _runSession.PendingInteraction;
        if (_runControl.IsPaused && request?.Readout is { RequireInRange: true })
        {
            Status = Interaction.InteractionValidationError = "The run is paused. Select Resume, then review the new reading.";
            return;
        }
        if (!Interaction.TryCollectResponse(request, out var values))
        {
            Status = Interaction.InteractionValidationError!;
            _ = PinWaitingStep();
            RefreshHero();
            return;
        }

        Status = "Continuing…";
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
                OperatorInteractionResponse.Continue(request.Id, values,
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
                    var message = request.Readout is { RequireInRange: true }
                        ? "Continue was not confirmed. Review the latest reading and try again."
                        : "Continue was not confirmed. Your entries are retained. Select Continue to retry.";
                    Interaction.InteractionValidationError = message;
                    Status = message;
                    return;
                }

                _runControl.Resume();
                CompleteOperatorResponse(request.Id);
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
