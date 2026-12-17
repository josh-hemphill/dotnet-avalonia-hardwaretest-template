using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

public sealed class OpenTapRunControlStateTests
{
    [Fact]
    public async Task Safety_stop_survives_an_overlapping_ordinary_cancel_before_the_run_token_is_signalled()
    {
        using var source = new CancellationTokenSource();
        using var control = new OpenTapRunControlState();
        using var release = new ManualResetEventSlim();
        control.BeginRun(source.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var blocker = source.Token.Register(() =>
        {
            _ = entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Cancellation relay did not resume.");
        });
        var cancelling = Task.Run(source.Cancel);
        var hardwareCalls = 0;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            control.LatchSafetyStop(() => _ = Interlocked.Increment(ref hardwareCalls));
            control.LatchSafetyStop(() => _ = Interlocked.Increment(ref hardwareCalls));
            source.Cancel();
            Assert.False(control.IsCancellationRequested);
            Assert.Equal(0, hardwareCalls);
        }
        finally { release.Set(); }

        await cancelling.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(control.IsCancellationRequested);
        Assert.Equal(1, hardwareCalls);
    }

    [Fact]
    public void Continue_only_refuses_a_prompt_cancel_and_accepts_a_run_abort()
    {
        using var control = new OpenTapRunControlState();
        control.BeginRun(CancellationToken.None);
        var request = OperatorInteractionRequest.ConfirmOnly("Safety instruction") with { ContinueOnly = true };
        control.BeginPendingInteraction(request);

        control.Resume(OperatorInteractionResponse.Cancel(request.Id));
        Assert.Same(request, control.PendingInteraction);

        control.Abort();
        Assert.True(control.WaitForInteractionResponse(request.Id).Cancelled);
        Assert.False(control.IsAwaitingOperator);
    }

    [Theory]
    [InlineData(OperatorPromptSeverity.Safety, true)]
    [InlineData(OperatorPromptSeverity.Caution, false)]
    [InlineData(OperatorPromptSeverity.Normal, false)]
    public void Resume_requires_an_explicit_response_for_safety(OperatorPromptSeverity severity, bool requiresConfirmation)
    {
        using var control = new OpenTapRunControlState();
        control.BeginRun(CancellationToken.None);
        var request = OperatorInteractionRequest.ConfirmOnly("Verify setup") with { Severity = severity };
        control.BeginPendingInteraction(request);
        Assert.True(control.UpdatePendingReadout(request with { Severity = OperatorPromptSeverity.Normal, ReadoutSequence = 1 }));
        Assert.Equal(severity, control.PendingInteraction?.Severity);
        control.Resume();
        Assert.Equal(requiresConfirmation, control.IsAwaitingOperator);
        if (requiresConfirmation)
        {
            Assert.False(control.WaitPauseGate(0));
            control.Resume(OperatorInteractionResponse.Continue("stale"));
            Assert.True(control.IsAwaitingOperator);
            control.Resume(OperatorInteractionResponse.Cancel(request.Id));
        }
        Assert.Equal(requiresConfirmation, control.WaitForInteractionResponse(request.Id).Cancelled);
    }

    [Fact]
    public void A_completed_prompt_id_cannot_be_reused_for_a_safety_decision()
    {
        using var control = new OpenTapRunControlState();
        control.BeginRun(CancellationToken.None);
        var request = OperatorInteractionRequest.ConfirmOnly("Setup");
        control.BeginPendingInteraction(request);
        control.Resume(OperatorInteractionResponse.Continue(request.Id));
        _ = control.WaitForInteractionResponse(request.Id);
        _ = Assert.Throws<InvalidOperationException>(() =>
            control.BeginPendingInteraction(request with { Severity = OperatorPromptSeverity.Safety }));
        Assert.Null(control.PendingInteraction);
    }

    [Fact]
    public void Delayed_transport_resume_does_not_acknowledge_a_new_safety_prompt()
    {
        using var control = new OpenTapRunControlState();
        control.BeginRun(CancellationToken.None);
        control.Pause();
        var request = OperatorInteractionRequest.ConfirmOnly("Confirm the guarded setup") with { ContinueOnly = true };
        control.BeginPendingInteraction(request);

        control.Resume(transportOnly: true);
        Assert.Same(request, control.PendingInteraction);
        Assert.True(control.IsAwaitingOperator);
        Assert.False(control.WaitPauseGate(0));

        control.Resume(OperatorInteractionResponse.Continue(request.Id));
        Assert.Equal(request.Id, control.WaitForInteractionResponse(request.Id).RequestId);
        Assert.True(control.WaitPauseGate(0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_teardown_cancels_an_outstanding_request_and_clears_operator_state(bool dispose)
    {
        using var control = new OpenTapRunControlState();
        control.BeginRun(CancellationToken.None);
        var request = OperatorInteractionRequest.ConfirmOnly("Outstanding request");
        control.BeginPendingInteraction(request);
        var waiting = Task.Run(() => control.WaitForInteractionResponse(request.Id));

        if (dispose) control.Dispose();
        else control.CompleteRun();

        var response = await waiting.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(request.Id, response.RequestId);
        Assert.True(response.Cancelled);
        Assert.False(control.IsAwaitingOperator);
        Assert.Null(control.PendingInteraction);
        Assert.Null(control.OperatorPromptMessage);
        Assert.False(control.IsPaused);
        Assert.True(control.WaitPauseGate(0));
    }

    [Fact]
    public async Task Reentrant_next_request_preserves_the_completed_request_response_and_its_own_gates()
    {
        using var control = new OpenTapRunControlState();
        var first = OperatorInteractionRequest.ConfirmOnly("First request");
        var next = OperatorInteractionRequest.ConfirmOnly("Next request");
        var started = false;
        control.OperatorStateChanged += () =>
        {
            if (control.PendingInteraction?.Id == first.Id)
            {
                control.Resume(OperatorInteractionResponse.Continue(first.Id));
            }
            else if (!started && !control.IsAwaitingOperator)
            {
                started = true;
                control.BeginPendingInteraction(next);
            }
        };

        var firstResponse = await Task.Run(() => control.HandleInteraction(first)).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(first.Id, firstResponse.RequestId);
        Assert.False(firstResponse.Cancelled);
        Assert.Same(next, control.PendingInteraction);
        Assert.True(control.IsAwaitingOperator);
        Assert.True(control.IsPaused);
        Assert.False(control.WaitPauseGate(0));
        var nextWaiting = Task.Run(() => control.WaitForInteractionResponse(next.Id));
        Assert.NotSame(nextWaiting, await Task.WhenAny(nextWaiting, Task.Delay(50)));

        // A duplicate completion cannot release or overwrite the next request.
        control.Resume(firstResponse);
        Assert.Same(next, control.PendingInteraction);
        Assert.False(control.WaitPauseGate(0));
        Assert.NotSame(nextWaiting, await Task.WhenAny(nextWaiting, Task.Delay(50)));
        control.Resume(OperatorInteractionResponse.Continue(next.Id));
        var nextResponse = await nextWaiting.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(next.Id, nextResponse.RequestId);
        Assert.False(nextResponse.Cancelled);
        Assert.False(control.IsAwaitingOperator);
        Assert.False(control.IsPaused);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completion_notification_can_start_another_interaction_without_reopening_its_gates(bool abort)
    {
        using var control = new OpenTapRunControlState();
        var first = OperatorInteractionRequest.ConfirmOnly("First request");
        var next = OperatorInteractionRequest.ConfirmOnly("Next request");
        control.BeginPendingInteraction(first);
        var started = false;
        control.OperatorStateChanged += () =>
        {
            if (started || control.IsAwaitingOperator) return;
            started = true;
            control.BeginPendingInteraction(next);
        };

        // No active run: Abort tests the notification transition independently of
        // cancellation, which intentionally releases the gates of a cancelled run.
        if (abort) control.Abort();
        else control.Resume();

        Assert.True(started);
        Assert.Same(next, control.PendingInteraction);
        Assert.True(control.IsAwaitingOperator);
        Assert.True(control.IsPaused);
        Assert.False(control.WaitPauseGate(0));
        var firstResponse = control.WaitForInteractionResponse(first.Id);
        Assert.Equal(first.Id, firstResponse.RequestId);
        Assert.Equal(abort, firstResponse.Cancelled);
        var nextWaiting = Task.Run(() => control.WaitForInteractionResponse(next.Id));
        Assert.NotSame(nextWaiting, await Task.WhenAny(nextWaiting, Task.Delay(50)));
        control.Resume();
        var nextResponse = await nextWaiting.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(next.Id, nextResponse.RequestId);
        Assert.False(nextResponse.Cancelled);
    }

    [Fact]
    public async Task Pending_notification_can_resume_immediately_and_leave_execution_unpaused()
    {
        using var control = new OpenTapRunControlState();
        control.BeginRun(CancellationToken.None);
        var request = OperatorInteractionRequest.ConfirmOnly("Immediate continue");
        control.OperatorStateChanged += () =>
        {
            if (control.IsAwaitingOperator)
                control.Resume(OperatorInteractionResponse.Continue(control.PendingInteraction!.Id));
        };

        var response = await Task.Run(() => control.HandleInteraction(request)).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(response.Cancelled);
        Assert.Equal(request.Id, response.RequestId);
        await Task.Run(control.WaitIfPaused).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(control.IsAwaitingOperator);
        Assert.False(control.IsPaused);
    }

    [Fact]
    public async Task Concurrent_polling_resume_does_not_lose_the_pause_release()
    {
        using var control = new OpenTapRunControlState();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        control.BeginRun(timeout.Token);
        for (var iteration = 0; iteration < 100; iteration++)
        {
            var request = OperatorInteractionRequest.ConfirmOnly($"Request {iteration}");
            var waiting = Task.Run(() =>
            {
                var response = control.HandleInteraction(request);
                control.WaitIfPaused();
                return response;
            });
            var resuming = Task.Run(() =>
            {
                while (!control.IsAwaitingOperator)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    _ = Thread.Yield();
                }
                control.Resume(OperatorInteractionResponse.Continue(request.Id));
            });
            await resuming.WaitAsync(timeout.Token);
            var response = await waiting.WaitAsync(timeout.Token);
            Assert.Equal(request.Id, response.RequestId);
            Assert.False(response.Cancelled);
            Assert.False(control.IsPaused);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Abort_and_external_cancellation_release_pause_and_complete_the_cancelled_request(bool external)
    {
        using var control = new OpenTapRunControlState();
        using var cancellation = new CancellationTokenSource();
        control.BeginRun(cancellation.Token);
        var request = OperatorInteractionRequest.ConfirmOnly("Cancel request");
        control.BeginPendingInteraction(request);

        if (external) cancellation.Cancel();
        else control.Abort();

        var response = await Task.Run(() => control.WaitForInteractionResponse(request.Id)).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(response.Cancelled);
        Assert.Equal(request.Id, response.RequestId);
        Assert.True(control.IsCancellationRequested);
        Assert.False(control.IsAwaitingOperator);
        Assert.Null(control.PendingInteraction);
        Assert.Null(control.OperatorPromptMessage);
        Assert.False(control.IsPaused);
        Assert.True(control.WaitPauseGate(0));
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Task.Run(control.WaitIfPaused).WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void Abort_signals_cancellation_before_opening_the_pause_gate()
    {
        using var control = new OpenTapRunControlState();
        control.BeginRun(CancellationToken.None);
        control.Pause();
        bool? gateWasOpen = null;
        // The newest cancellation callback runs before the control's own callback.
        using var observer = control.Token.Register(() => { gateWasOpen = control.WaitPauseGate(0); });

        control.Abort();

        Assert.False(gateWasOpen);
        Assert.True(control.WaitPauseGate(0));
        _ = Assert.ThrowsAny<OperationCanceledException>(control.WaitIfPaused);
    }

    [Fact]
    public async Task Interaction_started_after_run_cancellation_returns_cancelled_without_blocking()
    {
        using var control = new OpenTapRunControlState();
        using var cancellation = new CancellationTokenSource();
        control.BeginRun(cancellation.Token);
        cancellation.Cancel();
        var request = OperatorInteractionRequest.ConfirmOnly("Already cancelled");

        var response = await Task.Run(() => control.HandleInteraction(request)).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(request.Id, response.RequestId);
        Assert.True(response.Cancelled);
        Assert.False(control.IsAwaitingOperator);
        Assert.Null(control.PendingInteraction);
        Assert.Null(control.OperatorPromptMessage);
        Assert.False(control.IsPaused);
        Assert.True(control.WaitPauseGate(0));
    }
}
