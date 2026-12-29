using System.Threading.Tasks;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Features.RunTest;

public partial class RunTestViewModel
{
    private bool _submittingOperatorResponse;
    private int _pauseChanges;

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
        Interaction.IsMessageExpanded = false; // The whole message can cover the list in a small window.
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
        // Another request can still be open. The step can also report its outcome first, and that line says more.
        if (_runControl.IsPaused && !Interaction.IsAwaitingOperator && !Status.StartsWith("Paused —", StringComparison.Ordinal)) Status = "Paused. Select Resume to continue.";
    }

    /// Pause and Resume can come from the wait card, the transport bar or the host.
    private void RefreshPauseState()
    {
        Interaction.RefreshPause();
        if (OpenWaitStatus() is { } waiting) Status = waiting;
        // No progress arrives while a countdown is frozen or covered, so its row follows the pause here.
        var open = _runSession.PendingInteraction;
        foreach (var step in open is null ? [] : Interaction.FreezingSteps)
        {
            if (step != open!.ProducerStepId && StepTree.FindStepById(step.ToString()) is { } covered && StatusChip.IsTerminal(covered.ChipText)) continue;
            _ = StepTree.ApplyLiveStep(step.ToString(), null, _runControl.IsPaused ? "Paused" : "Running", null, null);
            StepTree.RollupParentStatuses();
        }

        SyncShownDetail();
        RefreshHero();
    }

    /// Null when no wait is open. The session decides, because the card can outlive a stopped run.
    private string? OpenWaitStatus()
        => _runSession.PendingInteraction is { Wait: { } wait } open
            ? $"{(!wait.Running ? "Awaiting" : Interaction.IsWaitFrozen ? "Paused" : "Waiting")} — {open.ProducerStepName ?? "Timed wait"}" : null;

    private void TogglePauseWait()
    {
        if (!Interaction.ActionsReady) return;
        // The wait can end just before its card closes. The program still runs then, so the click counts.
        var open = _runSession.PendingInteraction is { } pending ? pending.Wait is not null || Interaction.ReadoutNote is not null
            : _runSession.IsExecuting && !_runControl.IsSafetyStopping;
        if (!Interaction.CanPauseWait || !open) return;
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
        if (OpenWaitStatus() is { } waiting) return waiting;
        return _runControl.IsPaused ? $"Paused — {frame.Status}"
            : frame.Awaiting ? $"Awaiting — {frame.Status}" : frame.Status!;
    }

    /// The engine can report a step as started after that step has already asked the operator.
    private string? StepStatus(StepUpdate update)
    {
        if (update.Status != "Running" || _runSession.PendingInteraction is not { } open) return update.Status;
        if (open.Wait is { Running: false } && open.ProducerStepId?.ToString() == update.Id) return "Awaiting operator";
        return _runControl.IsPaused && Interaction.FreezingSteps.Any(step => step.ToString() == update.Id) ? "Paused" : update.Status;
    }

    private void TrackCountdown(OperatorInteractionRequest started)
    {
        Interaction.Track(started);
        if (_runControl.IsPaused) RefreshPauseState(); // Its row can already say Running.
    }

    /// A request that another one covers from the start has a row, but no card yet.
    private void IngestCovered(OpenTapProgress opened)
    {
        lock (_progressSync)
        {
            RememberStepUpdate(opened);
            _pendingForceFlush = true;
        }

        ScheduleUiFlush();
    }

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
        var pauseChanges = Volatile.Read(ref _pauseChanges);
        _submittingOperatorResponse = true;
        Interaction.Submit(request.Id);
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
                if (!acknowledged) Interaction.AnswerRefused();
                // An answered prompt ends a pause, as it does in the host. The host keeps a pause requested during
                // a wait, or after the answer.
                void EndPause()
                {
                    if (request.Wait is null && pauseChanges == Volatile.Read(ref _pauseChanges)) _runControl.Resume();
                }

                if (!Interaction.IsAwaitingOperator || Interaction.RequestId != request.Id)
                {
                    // The program moved on before the reply arrived, for example back to a covered countdown.
                    if (!acknowledged) return;
                    EndPause();
                    Interaction.Forget(request.Id);
                    return;
                }

                var pending = _runSession.PendingInteraction;
                if (pending is not null && pending.Id != request.Id)
                {
                    // Another request came or came back.
                    if (acknowledged) EndPause();
                    RevealWaitingOperatorRequest();
                    if (acknowledged) Interaction.Forget(request.Id);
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

                EndPause();
                CompleteOperatorResponse(request.Id);
                ReportPauseAfterWait();
            }).ConfigureAwait(false);
        }
    }

    private void CompleteOperatorResponse(string? requestId)
    {
        ClearPendingOperatorState(requestId);
        if (requestId is not null) Interaction.Forget(requestId);
        if (Interaction.RequestId != requestId) return;
        Interaction.CloseCard();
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
