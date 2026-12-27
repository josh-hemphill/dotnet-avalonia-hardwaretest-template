using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

/// The countdown against a manual clock. The tick callback runs on the waiting thread, so an
/// action inside it lands at an exact point: after the time was read and before it is read again.
public sealed class TimedWaitClockTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Only_a_freezing_pause_stops_the_countdown_and_repeated_pauses_add_up()
    {
        foreach (var freezes in new[] { true, false })
        {
            var time = new ManualTime();
            using var control = Started(time, out var request, freezes ? WaitPausePolicy.FreezeCountdown : WaitPausePolicy.AfterWait);
            var ready = new TaskCompletionSource();
            var wait = Task.Run(() => control.WaitForElapsed(request.Id, TimeSpan.FromSeconds(60), _ => ready.TrySetResult(), freezes));
            await ready.Task.WaitAsync(Limit);
            for (var pause = 0; pause < 3; pause++)
            {
                time.Advance(10);
                control.Pause();
                control.Pause(); // A second Pause must not bank the same time twice.
                time.Advance(5);
                control.Resume(transportOnly: true);
                Assert.Equal(request.Id, control.PendingInteraction?.Id);
            }

            Assert.False(wait.IsCompleted);
            time.Advance(freezes ? 30 : 15);
            var response = await wait.WaitAsync(Limit);
            Assert.True(response.WaitElapsed);
            Assert.Equal(60, response.WaitedSeconds);
            Assert.False(control.IsPaused);
        }
    }

    [Fact]
    public async Task Frozen_wait_does_not_poll_and_does_not_elapse()
    {
        var time = new ManualTime();
        using var control = Started(time, out var request, WaitPausePolicy.FreezeCountdown);
        control.Pause();
        var ticks = 0;
        var wait = Task.Run(() => control.WaitForElapsed(request.Id, TimeSpan.FromSeconds(60), _ => Interlocked.Increment(ref ticks), freezes: true));
        time.Advance(1_000);
        await Task.Delay(700);
        Assert.False(wait.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref ticks));
        control.Abort();
        var response = await wait.WaitAsync(Limit);
        Assert.True(response.Cancelled);
        Assert.Equal(0, response.WaitedSeconds);
    }

    [Fact]
    public void Skip_after_the_time_is_up_is_refused_and_the_wait_elapses()
    {
        var time = new ManualTime();
        using var control = Started(time, out var request, WaitPausePolicy.Never, canSkip: true);
        bool? accepted = null;
        var response = control.WaitForElapsed(request.Id, TimeSpan.FromSeconds(60), _ =>
        {
            time.Advance(60);
            accepted = control.TryResume(OperatorInteractionResponse.Skip(request.Id), transportOnly: false);
        });
        Assert.False(accepted);
        Assert.True(response.WaitElapsed);
        Assert.False(response.Skipped);
    }

    [Fact]
    public void Skip_in_the_last_moment_is_accepted_with_its_exact_time()
    {
        var time = new ManualTime();
        using var control = Started(time, out var request, WaitPausePolicy.Never, canSkip: true);
        var response = control.WaitForElapsed(request.Id, TimeSpan.FromSeconds(60), _ =>
        {
            time.Advance(59.5);
            Assert.True(control.TryResume(OperatorInteractionResponse.Skip(request.Id), transportOnly: false));
            Assert.False(control.TryResume(OperatorInteractionResponse.Skip(request.Id), transportOnly: false));
        });
        Assert.True(response.Skipped);
        Assert.False(response.WaitElapsed);
        Assert.Equal(59.5, response.WaitedSeconds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pause_after_the_time_is_up_still_holds_the_program(bool freezes)
    {
        var time = new ManualTime();
        using var control = Started(time, out var request, WaitPausePolicy.AfterWait);
        var response = control.WaitForElapsed(request.Id, TimeSpan.FromSeconds(60), _ => { time.Advance(61); control.Pause(); }, freezes);
        Assert.True(response.WaitElapsed);
        Assert.False(control.IsAwaitingOperator);
        Assert.True(control.IsPaused);
        control.Resume(transportOnly: true);
        Assert.False(control.IsPaused);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Wait_elapses_although_another_prompt_replaced_it(bool answered)
    {
        var time = new ManualTime();
        using var control = Started(time, out var request, WaitPausePolicy.Never);
        var other = OperatorInteractionRequest.ConfirmOnly("Close the door");
        var opened = false;
        var response = control.WaitForElapsed(request.Id, TimeSpan.FromSeconds(60), _ =>
        {
            if (opened) return;
            opened = true;
            control.BeginPendingInteraction(other);
            if (answered) Assert.True(control.TryResume(OperatorInteractionResponse.Continue(other.Id), transportOnly: false));
            time.Advance(60);
        });
        Assert.True(response.WaitElapsed);
        Assert.Equal(answered ? null : other.Id, control.PendingInteraction?.Id);
        Assert.Equal(!answered, control.IsPaused);
        Assert.Equal(!answered, control.IsAwaitingOperator);
    }

    [Theory]
    [InlineData(OperatorPromptSeverity.Normal)]
    [InlineData(OperatorPromptSeverity.Safety)]
    public void Skip_never_answers_an_ordinary_or_Safety_prompt(OperatorPromptSeverity severity)
    {
        using var control = new OpenTapRunControlState();
        control.BeginRun(CancellationToken.None);
        var prompt = OperatorInteractionRequest.ConfirmOnly("Remove the shorting bar") with { Severity = severity };
        control.BeginPendingInteraction(prompt);
        Assert.False(control.TryResume(OperatorInteractionResponse.Skip(prompt.Id), transportOnly: false));
        Assert.Equal(prompt.Id, control.PendingInteraction?.Id);
        Assert.True(control.TryResume(OperatorInteractionResponse.Continue(prompt.Id), transportOnly: false));
    }

    private static OpenTapRunControlState Started(TimeProvider time, out OperatorInteractionRequest request, WaitPausePolicy policy, bool canSkip = false)
    {
        var control = new OpenTapRunControlState(time);
        control.BeginRun(CancellationToken.None);
        request = OperatorInteractionRequest.ForWait("Soak", "Soak", 60, canSkip, running: true, policy);
        control.BeginPendingInteraction(request);
        return control;
    }
}
