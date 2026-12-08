using HardwareTest.OpenTap.Host;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

public sealed class RunControlCompletionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completion_detaches_without_holding_state_lock_across_cancellation_drain(bool localAbort)
    {
        using var parent = new CancellationTokenSource();
        using var control = new OpenTapRunControlState();
        control.BeginRun(parent.Token);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var callback = control.Token.Register(() =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test callback was not released.");
        });
        var cancel = Task.Run(() => { if (localAbort) control.Abort(); else parent.Cancel(); });
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var complete = Task.Run(control.CompleteRun);
        try
        {
            Assert.True(SpinWait.SpinUntil(() => !control.Token.CanBeCanceled, TimeSpan.FromSeconds(5)));
            // A retired callback must never clear a replacement run's pause or token.
            control.BeginRun(CancellationToken.None);
            control.Pause();
            Assert.False(control.IsCancellationRequested);
        }
        finally { release.Set(); }
        await Task.WhenAll(cancel, complete).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(control.IsPaused);
        Assert.False(control.IsCancellationRequested);
        control.Abort();
        Assert.True(control.IsCancellationRequested);
    }

    [Fact]
    public void Throwing_operator_observer_cannot_prevent_admitted_cancellation_or_retire_its_lease()
    {
        using var control = new OpenTapRunControlState(); control.BeginRun(CancellationToken.None);
        static void observer()
        {
            throw new InvalidOperationException("operator observer fixture");
        }

        control.OperatorStateChanged += observer;
        try { _ = Assert.Throws<InvalidOperationException>(control.Abort); }
        finally { control.OperatorStateChanged -= observer; }
        Assert.True(control.IsCancellationRequested);
        control.CompleteRun();
        control.BeginRun(CancellationToken.None);
        Assert.False(control.IsCancellationRequested);
    }

    [Fact]
    public void Already_cancelled_parent_is_observed_at_admission()
    {
        using var parent = new CancellationTokenSource(); parent.Cancel();
        using var control = new OpenTapRunControlState();
        control.BeginRun(parent.Token);
        Assert.True(control.IsCancellationRequested);
        _ = Assert.Throws<OperationCanceledException>(control.WaitIfPaused);
        control.CompleteRun();
        control.BeginRun(CancellationToken.None);
        Assert.False(control.IsCancellationRequested);
    }
}
