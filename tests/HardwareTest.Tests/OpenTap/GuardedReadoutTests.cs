using System.Diagnostics;
using System.Text.Json;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class GuardedReadoutTests
{
    private static OperatorInteractionRequest Prompt() => OperatorInteractionRequest.ConfirmOnly("Adjust") with
    {
        Readout = new("Meter", "V") { Target = 1, LimitLow = 0.995, LimitHigh = 1.005, Format = "F3", RequireInRange = true },
    };

    [Fact]
    public async Task An_idle_direct_session_cannot_acknowledge_a_response_to_an_absent_prompt()
    {
        IOpenTapRunSession run = new OpenTapSession(new AppSettings { UseMockVisa = true });
        Assert.False(await run.SubmitOperatorResponseAsync(OperatorInteractionResponse.Continue("expired", null, 2)));
        Assert.False(await run.SubmitOperatorResponseAsync(OperatorInteractionResponse.Continue("expired")));
    }

    [Fact]
    public void Unguarded_forms_keep_their_existing_payload_and_do_not_need_a_sequence()
    {
        var snapshot = JsonSerializer.Deserialize("""
            {
              "pendingInteraction":{
                "id":"form", "message":"Choose a range", "readout":{"label":"Meter","unit":"V"},
                "fields":[{"id":"range","label":"Range","choices":["A","B"]}]
              }
            }
            """, WorkerJsonContext.Default.WorkerSnapshot)!;
        var request = Assert.IsType<OperatorInteractionRequest>(snapshot.PendingInteraction);
        Assert.Null(snapshot.OperatorResponseAccepted);
        Assert.False(request.Readout!.RequireInRange);
        Assert.Equal(0, request.ReadoutSequence);
        Assert.True(request.CanContinueWithReadout());
        Assert.Equal(["A", "B"], Assert.Single(request.Fields).Choices);
        var reply = JsonSerializer.Deserialize("""
            {"response":{"requestId":"form","values":{"range":"A"}}}
            """, WorkerJsonContext.Default.WorkerResumeRequest)!.Response!;
        Assert.Null(reply.ReadoutSequence);
        using var control = new OpenTapRunControlState();
        control.BeginRun(CancellationToken.None);
        control.BeginPendingInteraction(request);
        Assert.True(control.TryResume(reply, false));
        Assert.Equal("A", control.WaitForInteractionResponse(request.Id).Values["range"]);
        Assert.False(control.TryResume(reply, false));
    }

    [Fact]
    public void Immediate_read_runs_serially_on_the_step_thread_and_waits_after_a_slow_call()
    {
        using var control = new OpenTapRunControlState();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        control.BeginRun(timeout.Token);
        var request = Prompt();
        control.BeginPendingInteraction(request);
        var thread = Environment.CurrentManagedThreadId;
        var calls = 0;
        var watch = Stopwatch.StartNew();
        var result = control.WaitForInteractionResponse(request.Id, () =>
        {
            Assert.Equal(thread, Environment.CurrentManagedThreadId);
            if (Interlocked.Increment(ref calls) == 1)
            {
                Assert.True(watch.ElapsedMilliseconds < 200, $"First callback took {watch.ElapsedMilliseconds} ms.");
                Assert.False(timeout.Token.WaitHandle.WaitOne(300));
                Assert.Equal(1, calls);
                watch.Restart();
                return;
            }
            Assert.True(watch.ElapsedMilliseconds >= 230);
            control.Resume(OperatorInteractionResponse.Cancel(request.Id));
        });
        Assert.True(result.Cancelled);
        Assert.Equal(2, calls);

        var done = Prompt();
        control.BeginPendingInteraction(done);
        control.Abort();
        Assert.True(control.WaitForInteractionResponse(done.Id, () => Assert.Fail("Already cancelled.")).Cancelled);
    }

    [Theory]
    [InlineData(0.995)]
    [InlineData(1.005)]
    public void Only_current_finite_inclusive_sample_can_release_guarded_prompt(double edge)
    {
        using var control = new OpenTapRunControlState();
        control.BeginRun(default);
        var request = Prompt() with { Severity = OperatorPromptSeverity.Safety };
        control.BeginPendingInteraction(request);
        OperatorInteractionResponse Reply(long sequence)
        {
            return OperatorInteractionResponse.Continue(request.Id, null, sequence);
        }

        void Publish(long sequence, double? value)
        {
            Assert.True(control.UpdatePendingReadout(request with
            {
                ReadoutSequence = sequence,
                Readout = new("Other", "") { Value = value, LimitLow = -1e3 },
                Severity = OperatorPromptSeverity.Normal,
            }));
            Assert.Equal(request.Readout! with { Value = value is { } v && double.IsFinite(v) ? v : null }, control.PendingInteraction!.Readout);
        }

        control.Resume(Reply(0));
        var sequence = 0L;
        foreach (var invalid in new double?[] { null, double.NaN, double.PositiveInfinity, double.NegativeInfinity, 0.994999, 1.005001 })
        {
            Publish(++sequence, invalid);
            control.Resume(Reply(sequence));
            Assert.True(control.IsAwaitingOperator);
            Assert.False(control.WaitPauseGate(0));
        }
        Publish(++sequence, edge);
        Assert.False(control.UpdatePendingReadout(request with { ReadoutSequence = sequence }));
        Assert.False(control.UpdatePendingReadout(request with { ReadoutSequence = sequence - 1 }));
        control.Resume();
        control.Resume(transportOnly: true);
        control.Resume(OperatorInteractionResponse.Continue("another", null, sequence));
        control.Resume(OperatorInteractionResponse.Continue(request.Id));
        control.Resume(Reply(sequence - 1));
        control.Resume(Reply(sequence + 1));
        Assert.True(control.IsAwaitingOperator);
        Assert.Null(control.LastInteractionResponse);
        Assert.True(control.TryResume(Reply(sequence), false));
        Assert.False(control.TryResume(Reply(sequence), false));
        Assert.Equal(sequence, control.WaitForInteractionResponse(request.Id).ReadoutSequence);
        _ = Assert.Throws<InvalidOperationException>(() => control.BeginPendingInteraction(request with { Severity = OperatorPromptSeverity.Normal }));
        _ = Assert.Throws<InvalidOperationException>(() => control.BeginPendingInteraction(OperatorInteractionRequest.ConfirmOnly("Different") with { Id = request.Id }));
        _ = Assert.Throws<InvalidOperationException>(() => control.BeginPendingInteraction(request with { Id = " " }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pause_racing_a_guarded_prompt_blocks_the_last_value_and_preserves_deliberate_stop(bool continueOnly)
    {
        using var control = new OpenTapRunControlState();
        control.BeginRun(default);
        var request = Prompt() with { ContinueOnly = continueOnly, Severity = OperatorPromptSeverity.Safety };
        control.BeginPendingInteraction(request);
        Assert.True(control.UpdatePendingReadout(request with
        {
            Readout = request.Readout! with { Value = 1 },
            ReadoutSequence = 1,
        }));
        control.Pause();
        var prior = OperatorInteractionResponse.Continue(request.Id, null, 1);
        Assert.False(control.TryResume(prior, false));
        Assert.Null(control.ReadPending(request.Id, _ => throw new InvalidOperationException("Polling while paused.")));
        // Resume withdraws the pause so that reading can start again. It is no answer, and the last value stays refused.
        Assert.True(control.TryResume(null, transportOnly: true));
        Assert.False(control.TryResume(null, transportOnly: true));
        Assert.False(control.TryResume(prior, false));
        Assert.Equal(1, control.ReadPending(request.Id, _ => 1));
        Assert.True(control.IsAwaitingOperator);
        Assert.False(control.WaitPauseGate(0));
        Assert.Equal(!continueOnly, control.TryResume(OperatorInteractionResponse.Cancel(request.Id), false));
        if (continueOnly)
        {
            Assert.True(control.IsAwaitingOperator);
            control.Abort();
        }
        Assert.True(control.WaitForInteractionResponse(request.Id).Cancelled);
        Assert.Null(control.PendingInteraction);
        Assert.False(control.TryResume(prior, false));
    }

    [Fact]
    public void A_paused_prompt_reports_its_missing_reading_once()
    {
        using var control = new OpenTapRunControlState();
        control.BeginRun(default);
        var request = Prompt();
        control.BeginPendingInteraction(request);
        bool Publish(long sequence, double? value)
        {
            return control.UpdatePendingReadout(request with { Readout = request.Readout! with { Value = value }, ReadoutSequence = sequence });
        }

        Assert.True(Publish(1, 1));
        control.Pause();
        Assert.True(Publish(2, null));
        Assert.Null(control.PendingInteraction!.Readout!.Value);
        Assert.False(Publish(3, null));
        Assert.False(Publish(4, null));
        control.Resume(transportOnly: true);
        Assert.True(Publish(5, 1));
        Assert.True(control.PendingInteraction!.CanContinueWithReadout());
        // A meter that stops answering without a pause keeps reporting that it has no value.
        Assert.True(Publish(6, null));
        Assert.True(Publish(7, null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pause_before_a_guarded_prompt_waits_for_Resume_instead_of_opening_it(bool stop)
    {
        using var context = new OpenTapRunContext(new AppSettings { UseMockVisa = true }, Serilog.Log.Logger);
        var control = context.Control;
        context.BeginRun(default);
        control.Pause();
        var asking = Task.Run(() => context.RequestInteraction(Prompt(), _ => 1));
        await Task.Delay(200);
        Assert.False(asking.IsCompleted);
        Assert.Null(control.PendingInteraction);
        Assert.True(control.IsPaused);
        if (stop)
        {
            control.Abort();
            Assert.True((await asking.WaitAsync(TimeSpan.FromSeconds(5))).Cancelled);
            return;
        }
        control.Resume(transportOnly: true);
        await Answer();
        Assert.False((await asking.WaitAsync(TimeSpan.FromSeconds(5))).Cancelled);

        // Pause can also land just after the prompt opens. Resume then restarts its readings.
        asking = Task.Run(() => context.RequestInteraction(Prompt(), _ => 1));
        Assert.True(SpinWait.SpinUntil(() => control.PendingInteraction is not null, TimeSpan.FromSeconds(5)));
        control.Pause();
        await Task.Delay(300);
        Assert.False(control.PendingInteraction!.CanContinueWithReadout());
        control.Resume(transportOnly: true);
        Assert.False(asking.IsCompleted);
        await Answer();
        Assert.False((await asking.WaitAsync(TimeSpan.FromSeconds(5))).Cancelled);
        Assert.False(control.IsPaused);

        async Task Answer()
        {
            var until = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < until)
            {
                if (control.PendingInteraction is { } pending && pending.CanContinueWithReadout()
                    && control.TryResume(OperatorInteractionResponse.Continue(pending.Id, null, pending.ReadoutSequence), false))
                {
                    return;
                }
                await Task.Delay(20);
            }
            Assert.Fail("The prompt never accepted a current reading.");
        }
    }

    [Fact]
    public async Task A_reading_that_began_before_a_pause_is_never_published_after_Resume()
    {
        using var context = new OpenTapRunContext(new AppSettings { UseMockVisa = true }, Serilog.Log.Logger);
        var control = context.Control;
        context.BeginRun(default);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var fresh = new ManualResetEventSlim();
        var reads = 0;
        var asking = Task.Run(() => context.RequestInteraction(Prompt(), _ =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                // This instrument ignores cancellation and answers late.
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
                return 1;
            }
            Assert.True(fresh.Wait(TimeSpan.FromSeconds(5)));
            return 1.001;
        }));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            control.Pause();
            control.Resume(transportOnly: true);
            release.Set();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reads) == 2, TimeSpan.FromSeconds(5)));
            Assert.Null(control.PendingInteraction!.Readout!.Value);
            Assert.False(control.PendingInteraction.CanContinueWithReadout());
        }
        finally
        {
            release.Set();
            fresh.Set();
        }
        Assert.True(SpinWait.SpinUntil(() => control.PendingInteraction?.CanContinueWithReadout() == true, TimeSpan.FromSeconds(5)));
        Assert.Equal(1.001, control.PendingInteraction!.Readout!.Value);
        control.Abort();
        Assert.True((await asking.WaitAsync(TimeSpan.FromSeconds(5))).Cancelled);
    }

    [Fact]
    public async Task Expiration_and_refresh_retire_the_last_good_sample_even_before_a_failure_is_published()
    {
        using var control = new OpenTapRunControlState();
        control.BeginRun(default);
        var request = Prompt();
        control.BeginPendingInteraction(request);
        var good = request with { Readout = request.Readout! with { Value = 1 }, ReadoutSequence = 1 };
        Assert.True(control.UpdatePendingReadout(good));
        await Task.Delay(1100);
        Assert.False(control.TryResume(OperatorInteractionResponse.Continue(request.Id, null, 1), false));

        Assert.True(control.UpdatePendingReadout(good with { ReadoutSequence = 2 }));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var refreshing = Task.Run(() => control.ReadPending(request.Id, stop =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5), stop)) throw new TimeoutException();
            return null;
        }));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(control.TryResume(OperatorInteractionResponse.Continue(request.Id, null, 2), false));
            Assert.True(control.TryResume(OperatorInteractionResponse.Cancel(request.Id), false));
        }
        finally { release.Set(); }
        Assert.Null(await refreshing);
        Assert.False(control.UpdatePendingReadout(good with { ReadoutSequence = 3 }));
        Assert.True(control.WaitForInteractionResponse(request.Id).Cancelled);
    }

    [Fact]
    public void Invalid_contracts_fail_before_presentation_and_guard_requires_live_runtime()
    {
        var request = Prompt();
        var valid = request.Readout!;
        (valid with { LimitHigh = null, Format = "E17" }).Validate();
        (valid with { LimitLow = null, Format = "g" }).Validate();
        foreach (var invalid in new[]
        {
            valid with { LimitLow = double.NaN }, valid with { LimitHigh = double.PositiveInfinity },
            valid with { Target = double.NaN }, valid with { Target = 2 }, valid with { LimitHigh = 0 },
            valid with { LimitLow = null, LimitHigh = null },
            valid with { Format = "F99999999" }, valid with { Format = "F18" }, valid with { Format = "G+" },
            valid with { Format = "" }, valid with { Format = "'pass'" }, valid with { Format = "P2" },
        })
        {
            _ = Assert.Throws<ArgumentException>(invalid.Validate);
        }

        using var context = new OpenTapRunContext(new AppSettings { UseMockVisa = true }, Serilog.Log.Logger);
        context.BeginRun(default);
        _ = Assert.Throws<ArgumentException>(() => context.RequestInteraction(request));
        _ = Assert.Throws<ArgumentException>(() => context.RequestInteraction(request with { Readout = valid with { Format = "X" } }, _ => 1));
        IStepRuntime fallback = NoOpStepRuntime.Instance;
        _ = Assert.Throws<NotSupportedException>(() => fallback.RequestInteraction(request, _ => 1));
        Assert.Null(context.PendingInteraction);
    }
}
