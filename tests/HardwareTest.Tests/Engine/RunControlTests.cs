using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using Xunit;

namespace HardwareTest.Tests.Engine;

public sealed class RunControlTests
{
    [Fact]
    public void Pause_and_resume_toggle_flags()
    {
        var gate = new VisaSessionGate();
        var control = new RunControl(gate);
        using var cts = new CancellationTokenSource();
        control.AttachRun(cts);
        Assert.True(control.IsRunning);

        control.Pause();
        Assert.True(control.IsPaused);

        control.Resume();
        Assert.False(control.IsPaused);

        control.DetachRun();
        Assert.False(control.IsRunning);
    }

    [Fact]
    public void RequestSafetyStop_cancels_and_marks_flag()
    {
        var gate = new VisaSessionGate();
        var control = new RunControl(gate);
        using var cts = new CancellationTokenSource();
        control.AttachRun(cts);

        control.RequestSafetyStop();
        Assert.True(control.WasSafetyStopRequested);
        Assert.True(control.IsSafetyStopping);
        Assert.True(cts.IsCancellationRequested);
    }

    [Fact]
    public void Safety_stop_dispatch_observes_set_flags_before_ordinary_token_cancellation()
    {
        IRunControl control = new RunControl(new VisaSessionGate());
        using var cts = new CancellationTokenSource();
        control.AttachRun(cts);
        control.Pause();

        control.RequestSafetyStop(_ =>
        {
            Assert.True(control.IsSafetyStopping);
            Assert.True(control.WasSafetyStopRequested);
            Assert.False(control.IsPaused);
            Assert.False(cts.IsCancellationRequested);
        });

        Assert.True(cts.IsCancellationRequested);
    }

    [Fact]
    public async Task Preparation_cancellation_sets_the_token_while_callbacks_drain_independently()
    {
        IRunControl control = new RunControl(new VisaSessionGate());
        using var cts = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registered = cts.Token.Register(() =>
        {
            _ = callback.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Test callback was never released.");
        });
        control.AttachRun(cts);

        try
        {
            control.RequestSafetyStop(cancelPreparation =>
            {
                cancelPreparation();
                Assert.True(cts.IsCancellationRequested);
            });
            await callback.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(control.IsSafetyStopping);
        }
        finally { release.Set(); }
    }

    [Fact]
    public void Stop_after_concurrent_preparation_disposal_keeps_safety_stop_state()
    {
        IRunControl control = new RunControl(new VisaSessionGate());
        using var cts = new CancellationTokenSource();
        control.AttachRun(cts);

        control.RequestSafetyStop(cancelPreparation =>
        {
            cts.Dispose();
            cancelPreparation();
        });

        Assert.True(control.IsSafetyStopping);
        Assert.True(control.WasSafetyStopRequested);
    }

    [Fact]
    public void Soft_cancel_and_shutdown_cancel_target_separate_tokens()
    {
        IRunControl control = new RunControl(new VisaSessionGate());
        using var cts = new CancellationTokenSource();
        Assert.Equal(CancellationToken.None, control.SafetyShutdownToken);
        control.AttachRun(cts);
        control.Pause();

        control.RequestCancel();
        Assert.False(control.IsPaused);
        Assert.False(control.WasSafetyStopRequested);
        Assert.True(cts.IsCancellationRequested);
        Assert.False(control.SafetyShutdownToken.IsCancellationRequested);

        control.CancelSafetyShutdown();
        Assert.True(control.SafetyShutdownToken.IsCancellationRequested);
    }

    [Fact]
    public async Task WaitIfPausedAsync_unblocks_on_resume()
    {
        var gate = new VisaSessionGate();
        var control = new RunControl(gate);
        using var cts = new CancellationTokenSource();
        control.AttachRun(cts);
        control.Pause();

        var wait = control.WaitIfPausedAsync(cts.Token);
        await Task.Delay(30);
        Assert.False(wait.IsCompleted);
        control.Resume();
        await wait;
    }
}
