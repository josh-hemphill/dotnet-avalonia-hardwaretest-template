using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

/// Steps of parallel branches can ask the operator at the same time. One request is on screen,
/// and no request may be lost behind another.
[Collection("OpenTapSerial")]
public sealed class ParallelInteractionTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    private static OperatorInteractionRequest Wait(string name, double seconds, bool running = true)
        => OperatorInteractionRequest.ForWait(name, name, seconds, canSkip: true, running);

    private static bool Answer(OpenTapRunControlState control, OperatorInteractionRequest request)
        => control.TryResume(OperatorInteractionResponse.Continue(request.Id), transportOnly: false);

    [Theory]
    [InlineData(20, false)]
    [InlineData(20, true)]
    [InlineData(60, false)]
    public async Task Branch_that_the_engine_ends_takes_only_its_own_wait_along(int seconds, bool paused)
    {
        var time = new ManualTime();
        using var stop = new CancellationTokenSource();
        using var control = new OpenTapRunControlState(time);
        control.BeginRun(stop.Token);
        OperatorInteractionRequest other = Wait("Oven", 90), soak = Wait("Soak", 60);
        control.BeginPendingInteraction(other);
        control.BeginPendingInteraction(soak);
        var waiting = Task.Run(() => control.WaitForElapsed(soak.Id, TimeSpan.FromSeconds(60), _ => { }, freezes: true));
        await time.Counting.WaitAsync(Limit);
        time.Advance(seconds);
        if (paused) control.Pause();
        // A wait whose time is up stays complete.
        Assert.Equal(seconds < 60, control.EndWait(soak.Id));
        var ended = await waiting.WaitAsync(Limit);
        Assert.Equal((seconds < 60, seconds >= 60, seconds), (ended.Cancelled, ended.WaitElapsed, ended.WaitedSeconds));
        Assert.Equal((other.Id, other.Message, true), (control.PendingInteraction?.Id, control.OperatorPromptMessage, control.IsPaused));
        Assert.False(control.EndWait(soak.Id));

        // Stop Run decides its waits itself, also when the engine ends the branches first.
        bool? overruled = null;
        control.StopArrived = () => overruled = control.EndWait(other.Id);
        stop.Cancel();
        Assert.False(overruled);
    }

    [Fact]
    public void Newest_question_shows_first_and_the_covered_one_returns()
    {
        using var control = new OpenTapRunControlState();
        control.BeginRun(CancellationToken.None);
        OperatorInteractionRequest first = OperatorInteractionRequest.ConfirmOnly("Close the door"), second = Wait("Oven", 60, running: false);
        control.BeginPendingInteraction(first);
        control.BeginPendingInteraction(second);
        Assert.Equal((second.Id, second.Message), (control.PendingInteraction?.Id, control.OperatorPromptMessage));
        Assert.False(Answer(control, first)); // Only the request on screen can be answered.
        Assert.True(Answer(control, second));
        Assert.Equal((first.Id, first.Message), (control.PendingInteraction?.Id, control.OperatorPromptMessage));
        Assert.True(control.IsAwaitingOperator && control.IsPaused);
        Assert.False(control.WaitPauseGate(0));
        Assert.True(Answer(control, first));
        Assert.Null(control.PendingInteraction);
        Assert.False(control.IsAwaitingOperator || control.IsPaused);
        Assert.True(control.WaitPauseGate(0));
    }

    [Fact]
    public void Countdown_never_covers_a_question_and_returns_with_its_current_time()
    {
        var time = new ManualTime();
        using var control = new OpenTapRunControlState(time);
        control.BeginRun(CancellationToken.None);
        OperatorInteractionRequest question = OperatorInteractionRequest.ConfirmOnly("Close the door"), older = Wait("Oven", 60), newer = Wait("Soak", 60);
        control.BeginPendingInteraction(older);
        control.BeginPendingInteraction(question);
        control.BeginPendingInteraction(newer);
        Assert.Equal(question.Id, control.PendingInteraction?.Id);
        Assert.False(control.UpdatePendingReadout(older with { Readout = new("Time remaining", "s", 41), ReadoutSequence = 1 }));
        Assert.True(Answer(control, question));
        Assert.Equal(newer.Id, control.PendingInteraction?.Id);
        // The clock ends the newer countdown. The older one is still running.
        Assert.True(control.WaitForElapsed(newer.Id, TimeSpan.FromSeconds(60), _ => time.Advance(60)).WaitElapsed);
        Assert.Equal((older.Id, 41), (control.PendingInteraction?.Id, control.PendingInteraction?.Readout?.Value));
        Assert.True(control.IsAwaitingOperator && control.IsPaused);
        Assert.True(control.WaitForElapsed(older.Id, TimeSpan.FromSeconds(60), _ => time.Advance(60)).WaitElapsed);
        Assert.False(control.IsAwaitingOperator || control.IsPaused);
    }

    [Fact]
    public void Countdown_that_ends_behind_a_guarded_reading_leaves_it_ready_and_a_covered_reading_expires()
    {
        var time = new ManualTime();
        using var control = new OpenTapRunControlState(time);
        control.BeginRun(CancellationToken.None);
        var guarded = OperatorInteractionRequest.ConfirmOnly("Adjust") with
        {
            Readout = new("Meter", "V") { Target = 1, LimitLow = 0.9, LimitHigh = 1.1, RequireInRange = true },
        };
        OperatorInteractionResponse Reply(long sequence)
        {
            return OperatorInteractionResponse.Continue(guarded.Id, null, sequence);
        }

        bool Read(long sequence)
        {
            return control.UpdatePendingReadout(guarded with { Readout = guarded.Readout! with { Value = 1 }, ReadoutSequence = sequence });
        }

        control.BeginPendingInteraction(guarded);
        Assert.True(Read(1));
        var question = OperatorInteractionRequest.ConfirmOnly("Close the door");
        control.BeginPendingInteraction(question);
        Assert.True(Answer(control, question));
        Assert.False(control.TryResume(Reply(1), transportOnly: false)); // The reading is from before the prompt covered it.
        Assert.Equal((1, null), (control.PendingInteraction!.ReadoutSequence, control.PendingInteraction.Readout!.Value));

        var soak = Wait("Soak", 60);
        control.BeginPendingInteraction(soak);
        Assert.True(Read(2));
        time.PerRead = TimeSpan.FromSeconds(60); // The countdown is over at its first look at the clock, so the reading stays fresh.
        Assert.True(control.WaitForElapsed(soak.Id, TimeSpan.FromSeconds(60), _ => Assert.Fail("The time was up.")).WaitElapsed);
        Assert.True(control.TryResume(Reply(2), transportOnly: false));
    }

    [Fact]
    public async Task Fixed_reading_of_a_covered_prompt_returns_with_it()
    {
        using var control = new OpenTapRunControlState();
        using var context = new OpenTapRunContext(new AppSettings { UseMockVisa = true }, Serilog.Log.Logger, cancelExecuteWithToken: true, clock: null,
            referenceAcceptancePrepared: false, referenceAcquisition: false, control);
        using ManualResetEventSlim shown = new();
        // Nobody takes this reading again, whatever sequence its author gave it.
        var advice = OperatorInteractionRequest.ConfirmOnly("Check the supply") with { Readout = new("Supply", "V", 4) { LimitLow = 5 }, ReadoutSequence = 7 };
        var door = OperatorInteractionRequest.ConfirmOnly("Close the door");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var running = RunBranches(context, new AskStep { Name = "First", Request = advice },
            new AskStep { Name = "Second", Request = door, Before = () => _ = shown.Wait(Limit) }, value =>
            {
                if (value.InteractionRequest?.Id == advice.Id) shown.Set();
            }, timeout.Token);
        await Until(() => control.PendingInteraction?.Id == door.Id);
        Assert.True(Answer(control, door));
        Assert.Equal((advice.Id, 4), (control.PendingInteraction?.Id, control.PendingInteraction?.Readout?.Value));
        Assert.True(Answer(control, advice));
        Assert.Equal(RunResult.Passed, (await running.WaitAsync(Limit)).Result);
    }

    [Fact]
    public void Prompt_cannot_use_the_fresh_reading_of_the_one_that_it_covers()
    {
        using var control = new OpenTapRunControlState();
        control.BeginRun(CancellationToken.None);
        // A request can arrive with a value and a number that belong to no reading of this prompt.
        static OperatorInteractionRequest Guarded(string message)
        {
            return OperatorInteractionRequest.ConfirmOnly(message) with
            {
                Readout = new("Meter", "V", 1) { Target = 1, LimitLow = 0.9, LimitHigh = 1.1, RequireInRange = true },
                ReadoutSequence = 1,
            };
        }

        OperatorInteractionRequest older = Guarded("Adjust the supply"), newer = Guarded("Adjust the load");
        control.BeginPendingInteraction(older);
        Assert.True(control.UpdatePendingReadout(older with { ReadoutSequence = 2 }));
        control.BeginPendingInteraction(newer);
        Assert.False(control.TryResume(OperatorInteractionResponse.Continue(newer.Id, null, 1), transportOnly: false));
        Assert.True(control.UpdatePendingReadout(newer with { ReadoutSequence = 2 }));
        Assert.True(control.TryResume(OperatorInteractionResponse.Continue(newer.Id, null, 2), transportOnly: false));
    }

    [Fact]
    public async Task Paused_countdown_behind_a_guarded_reading_can_be_resumed_without_answering_it()
    {
        var time = new ManualTime();
        using var control = new OpenTapRunControlState(time);
        control.BeginRun(CancellationToken.None);
        var soak = OperatorInteractionRequest.ForWait("Soak", "Soak", 60, canSkip: true, running: true, WaitPausePolicy.FreezeCountdown);
        var guarded = OperatorInteractionRequest.ConfirmOnly("Adjust") with
        {
            Readout = new("Meter", "V") { Target = 1, LimitLow = 0.9, LimitHigh = 1.1, RequireInRange = true },
        };
        bool Publish(long sequence)
        {
            return control.UpdatePendingReadout(guarded with { Readout = guarded.Readout! with { Value = 1 }, ReadoutSequence = sequence });
        }

        bool Continue(long sequence)
        {
            return control.TryResume(OperatorInteractionResponse.Continue(guarded.Id, null, sequence), transportOnly: false);
        }

        control.BeginPendingInteraction(soak);
        var counting = Task.Run(() => control.WaitForElapsed(soak.Id, TimeSpan.FromSeconds(60), _ => { }, freezes: true));
        await time.Counting.WaitAsync(Limit);
        time.Advance(20);
        control.BeginPendingInteraction(guarded);
        Assert.True(Publish(1));
        control.Pause();
        Assert.Null(control.ReadPending(guarded.Id, _ => throw new InvalidOperationException("Reading while paused.")));
        Assert.False(Continue(1));
        time.Advance(300); // Nothing counts during the pause.

        Assert.True(control.TryResume(null, transportOnly: true));
        Assert.Equal(guarded.Id, control.PendingInteraction?.Id);
        Assert.False(control.WaitPauseGate(0));
        Assert.False(Continue(1)); // The reading is from before the pause ended.
        Assert.Equal(1, control.ReadPending(guarded.Id, _ => 1));
        Assert.True(Publish(2));
        Assert.True(Continue(2));
        Assert.Equal(soak.Id, control.PendingInteraction?.Id);
        time.Advance(40);
        var answer = await counting.WaitAsync(Limit);
        Assert.True(answer.WaitElapsed);
        Assert.Equal(60, answer.WaitedSeconds);
        Assert.True(control.WaitPauseGate(0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reading_that_began_before_an_interruption_never_authorizes(bool paused)
    {
        using var control = new OpenTapRunControlState();
        using var context = new OpenTapRunContext(new AppSettings { UseMockVisa = true }, Serilog.Log.Logger, cancelExecuteWithToken: true, clock: null,
            referenceAcceptancePrepared: false, referenceAcquisition: false, control);
        control.BeginRun(CancellationToken.None);
        var guarded = OperatorInteractionRequest.ConfirmOnly("Adjust") with
        {
            Readout = new("Meter", "V") { Target = 1, LimitLow = 0.9, LimitHigh = 1.1, RequireInRange = true },
        };
        using ManualResetEventSlim first = new(), release = new(), second = new(), publish = new();
        var reads = 0;
        var answer = Task.Run(() => context.RequestInteraction(guarded, _ =>
        {
            if (++reads == 1)
            {
                // The meter has answered. The value is still on its way.
                first.Set();
                Assert.True(release.Wait(Limit));
            }
            else
            {
                second.Set();
                Assert.True(publish.Wait(Limit));
            }

            return 1;
        }));
        Assert.True(first.Wait(Limit));
        if (paused)
        {
            control.Pause();
            Assert.True(control.TryResume(null, transportOnly: true));
        }
        else
        {
            var question = OperatorInteractionRequest.ConfirmOnly("Close the door");
            control.BeginPendingInteraction(question);
            Assert.True(Answer(control, question));
        }

        bool Continue(long sequence)
        {
            return control.TryResume(OperatorInteractionResponse.Continue(guarded.Id, null, sequence), transportOnly: false);
        }

        release.Set();
        Assert.True(second.Wait(Limit));
        // The next reading has begun and is held, so the interrupted one has either been published by now or never will be.
        Assert.Equal((0, null), (control.PendingInteraction!.ReadoutSequence, control.PendingInteraction.Readout!.Value));
        Assert.All(new long[] { 0, 1 }, sequence => Assert.False(Continue(sequence)));
        publish.Set();
        await Until(() => Continue(control.PendingInteraction!.ReadoutSequence));
        Assert.True((await answer.WaitAsync(Limit)).ReadoutSequence >= 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stop_ends_every_open_request(bool running)
    {
        using var control = new OpenTapRunControlState();
        if (running) control.BeginRun(CancellationToken.None);
        OperatorInteractionRequest[] requests = [Wait("Oven", 60), OperatorInteractionRequest.ConfirmOnly("One"), OperatorInteractionRequest.ConfirmOnly("Two")];
        foreach (var request in requests) control.BeginPendingInteraction(request);
        var answers = requests.Select(request => Task.Run(() => request.Wait is null ? control.WaitForInteractionResponse(request.Id)
            : control.WaitForElapsed(request.Id, TimeSpan.FromSeconds(60), _ => { }))).ToArray();
        control.Abort();
        Assert.All(await Task.WhenAll(answers).WaitAsync(Limit), answer => Assert.True(answer.Cancelled));
        Assert.Null(control.PendingInteraction);
        Assert.False(control.IsAwaitingOperator || control.IsPaused);
    }

    [Theory]
    [InlineData(true, 59.9)]
    [InlineData(false, 59.9)]
    [InlineData(true, 60.1)]
    [InlineData(false, 60.1)]
    public async Task Stop_decides_a_covered_countdown_when_it_arrives(bool throughToken, double stoppedAt)
    {
        var time = new ManualTime();
        using var stop = new CancellationTokenSource();
        using var control = new OpenTapRunControlState(time);
        control.BeginRun(stop.Token);
        // Whatever else the stop has to do first takes time. That time is not part of the wait.
        using var slow = control.Token.Register(() => time.Advance(0.2));
        OperatorInteractionRequest soak = Wait("Soak", 60), question = OperatorInteractionRequest.ConfirmOnly("Close the door");
        control.BeginPendingInteraction(soak);
        var asked = false;
        var answer = await Task.Run(() => control.WaitForElapsed(soak.Id, TimeSpan.FromSeconds(60), _ =>
        {
            if (asked) return;
            asked = true;
            time.Advance(stoppedAt);
            control.BeginPendingInteraction(question);
            if (throughToken) stop.Cancel();
            else control.Abort();
        })).WaitAsync(Limit);
        Assert.Equal((stoppedAt < 60, stoppedAt >= 60, stoppedAt), (answer.Cancelled, answer.WaitElapsed, answer.WaitedSeconds));
        Assert.True(control.WaitForInteractionResponse(question.Id).Cancelled);
        Assert.Null(control.PendingInteraction);
        Assert.True(control.WaitPauseGate(0));
    }

    [Fact]
    public async Task Countdown_that_starts_while_a_stop_is_on_its_way_counts_nothing()
    {
        var time = new ManualTime();
        using var stop = new CancellationTokenSource();
        using var control = new OpenTapRunControlState(time);
        control.BeginRun(stop.Token);
        var soak = Wait("Soak", 60);
        control.BeginPendingInteraction(soak);
        using var started = new ManualResetEventSlim();
        Task<OperatorInteractionResponse>? counting = null;
        using var slow = control.Token.Register(() =>
        {
            counting = Task.Run(() => control.WaitForElapsed(soak.Id, TimeSpan.FromSeconds(60), _ => started.Set()));
            _ = started.Wait(Limit);
            time.Advance(60);
        });
        stop.Cancel();
        var answer = await counting!.WaitAsync(Limit);
        Assert.Equal((true, 0d), (answer.Cancelled, answer.WaitedSeconds));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_moment_decides_every_countdown_that_a_stop_ends(bool throughToken)
    {
        var time = new ManualTime();
        using var stop = new CancellationTokenSource();
        using var control = new OpenTapRunControlState(time);
        control.BeginRun(stop.Token);
        OperatorInteractionRequest[] waits = [Wait("Oven", 60), Wait("Soak", 60)];
        foreach (var wait in waits) control.BeginPendingInteraction(wait);
        using var counting = new CountdownEvent(2);
        var answers = waits.Select(wait =>
        {
            var first = true;
            return Task.Run(() => control.WaitForElapsed(wait.Id, TimeSpan.FromSeconds(60), remaining =>
            {
                if (!first) return;
                first = false;
                _ = counting.Signal();
            }));
        }).ToArray();
        Assert.True(counting.Wait(Limit));
        time.Advance(59.9);
        // The stop takes 0.2 s for each look at the clock. Only its first look counts.
        var stopping = Environment.CurrentManagedThreadId;
        time.AfterRead = () => { if (Environment.CurrentManagedThreadId == stopping) time.Advance(0.2); };
        if (throughToken) stop.Cancel();
        else control.Abort();
        Assert.All(await Task.WhenAll(answers).WaitAsync(Limit), answer => Assert.Equal((true, 59.9), (answer.Cancelled, answer.WaitedSeconds)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Resume_that_arrives_with_a_stop_does_not_let_the_program_go_on(bool throughToken)
    {
        using var stop = new CancellationTokenSource();
        using var control = new OpenTapRunControlState();
        control.BeginRun(stop.Token);
        control.Pause();
        var held = Task.Run(control.WaitIfPaused);
        control.StopArrived = () =>
        {
            Assert.False(control.TryResume(null, transportOnly: true));
            Assert.False(control.WaitPauseGate(300) || held.IsCompleted);
        };
        if (throughToken) stop.Cancel();
        else control.Abort();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => held.WaitAsync(Limit));

        // The next run starts with an open gate, also when the last one ended before its stop got through.
        control.EndRun();
        Assert.False(control.IsPaused);
        Assert.True(control.WaitPauseGate(0));
        control.BeginRun(CancellationToken.None);
        control.StopArrived = control.EndRun;
        control.Abort();
        Assert.True(control.WaitPauseGate(0));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void Answer_that_arrives_while_a_stop_is_closing_the_requests_is_refused(bool wait, bool paused)
    {
        using var stop = new CancellationTokenSource();
        using var control = new OpenTapRunControlState();
        control.BeginRun(stop.Token);
        var request = wait ? OperatorInteractionRequest.ForWait("Soak", "Soak", 60, canSkip: true, running: false) : OperatorInteractionRequest.ConfirmOnly("Close the door");
        control.BeginPendingInteraction(request);
        if (paused) control.Pause();
        var accepted = new List<bool>();
        using var late = control.Token.Register(() =>
        {
            accepted.Add(control.TryResume(null, transportOnly: true));
            accepted.Add(control.TryResume(OperatorInteractionResponse.Continue(request.Id), transportOnly: false));
            accepted.Add(control.TryResume(OperatorInteractionResponse.Skip(request.Id), transportOnly: false));
        });
        stop.Cancel();
        Assert.Equal([false, false, false], accepted);
        var answer = control.WaitForInteractionResponse(request.Id);
        Assert.Equal((true, false), (answer.Cancelled, answer.Skipped));
        Assert.Null(control.PendingInteraction);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Both_branches_finish_and_the_client_sees_each_request_again(bool countdownLast)
    {
        OpenTapPluginSearch.SearchSerialized();
        using var asked = new ManualResetEventSlim();
        using var worker = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true });
        var time = new ManualTime();
        using var control = new OpenTapRunControlState(time);
        using var context = new OpenTapRunContext(new AppSettings { UseMockVisa = true }, Serilog.Log.Logger, cancelExecuteWithToken: true, clock: null,
            referenceAcceptancePrepared: false, referenceAcquisition: false, control);
        // Both branches start before either asks, so that the first request cannot hold the second at its start.
        using var started = new Barrier(2);
        OperatorInteractionRequest question = OperatorInteractionRequest.ConfirmOnly("Close the door"), soak = Wait("Soak", 60);
        var ask = new AskStep { Name = "Door", Request = question, Before = () => { _ = started.SignalAndWait(Limit); if (!countdownLast) _ = asked.Wait(Limit); } };
        var wait = new AskStep { Name = "Soak", Request = soak, Before = () => { _ = started.SignalAndWait(Limit); if (countdownLast) _ = asked.Wait(Limit); } };
        var shown = new List<string>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var running = RunBranches(context, ask, wait, value =>
        {
            worker.ApplyFromProgress(value);
            if (value.InteractionRequest is not { } request || value.IsInteractionUpdate) return;
            lock (shown) shown.Add(request.Message);
            asked.Set();
        }, timeout.Token);

        // The countdown owns its clock, behind the question or in front of it.
        await time.Counting.WaitAsync(Limit);
        await Until(() => worker.PendingInteraction?.Id == question.Id);
        if (countdownLast)
        {
            time.Advance(60);
            await Until(() => wait.Response is not null);
            Assert.True(wait.Response!.WaitElapsed);
        }

        Assert.Equal(question.Id, worker.PendingInteraction?.Id);
        Assert.True(Answer(control, question));
        if (!countdownLast)
        {
            await Until(() => worker.PendingInteraction?.Id == soak.Id);
            time.Advance(60);
        }

        var run = await running.WaitAsync(Limit);
        Assert.True(wait.Response!.WaitElapsed);
        Assert.False(ask.Response!.Cancelled);
        Assert.Equal(RunResult.Passed, run.Result);
        Assert.Equal(countdownLast ? [question.Message] : [soak.Message, question.Message, soak.Message], shown);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Client_learns_of_a_request_that_is_covered_before_it_is_announced(bool countdown)
    {
        OpenTapPluginSearch.SearchSerialized();
        using var worker = new OpenTapWorkerClient(new AppSettings { UseMockVisa = true });
        var time = new ManualTime();
        using var control = new OpenTapRunControlState(time);
        using var context = new OpenTapRunContext(new AppSettings { UseMockVisa = true }, Serilog.Log.Logger, cancelExecuteWithToken: true, clock: null,
            referenceAcceptancePrepared: false, referenceAcquisition: false, control);
        using var started = new Barrier(2);
        using ManualResetEventSlim opened = new(), covered = new();
        OperatorInteractionRequest first = countdown ? Wait("Soak", 60) : OperatorInteractionRequest.ConfirmOnly("Open the valve"),
            second = OperatorInteractionRequest.ConfirmOnly("Close the door");
        // The first branch stops between opening its request and announcing it, until the other one has announced its own.
        control.OperatorStateChanged += () =>
        {
            if (opened.IsSet || control.PendingInteraction?.Id != first.Id) return;
            opened.Set();
            Assert.True(covered.Wait(Limit));
        };
        var early = new AskStep { Name = "First", Request = first, Before = () => started.SignalAndWait(Limit) };
        var late = new AskStep { Name = "Second", Request = second, Before = () => { _ = started.SignalAndWait(Limit); _ = opened.Wait(Limit); } };
        var frames = new List<(string Message, string? Status, bool Covered)>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var running = RunBranches(context, early, late, value =>
        {
            worker.ApplyFromProgress(value);
            if (value.ClosedInteractionId is { } closed)
                lock (frames) frames.Add(("Closed", closed, false));
            if (value.InteractionRequest is not { } request || value.StatusText is null) return;
            lock (frames) frames.Add((request.Message, value.StatusText, value.IsInteractionUpdate));
            if (request.Id == second.Id) covered.Set();
        }, timeout.Token);
        var status = countdown ? "Running" : "Awaiting operator";
        await Until(() => { lock (frames) return frames.Count == 2; });
        // The card keeps the newer request.
        Assert.Equal(second.Id, worker.PendingInteraction?.Id);
        Assert.True(Answer(control, second));
        await Until(() => worker.PendingInteraction?.Id == first.Id);
        if (countdown)
        {
            // Its card can return before its clock has started.
            await time.Counting.WaitAsync(Limit);
            time.Advance(60);
        }
        else
        {
            Assert.True(Answer(control, first));
        }

        Assert.Equal(RunResult.Passed, (await running.WaitAsync(Limit)).Result);
        // The client learns that its answer counted before it shows the next card.
        Assert.Equal([(second.Message, "Awaiting operator", false), (first.Message, status, true),
            ("Closed", second.Id, false), (first.Message, status, false), ("Closed", first.Id, false)], frames);
        Assert.Null(worker.PendingInteraction);
    }

    [Fact]
    public async Task Client_sees_the_newer_of_two_countdowns_and_then_the_other_one_again()
    {
        OpenTapPluginSearch.SearchSerialized();
        var time = new ManualTime();
        using var control = new OpenTapRunControlState(time);
        using var context = new OpenTapRunContext(new AppSettings { UseMockVisa = true }, Serilog.Log.Logger, cancelExecuteWithToken: true, clock: null,
            referenceAcceptancePrepared: false, referenceAcquisition: false, control);
        using var started = new Barrier(2);
        using var announced = new ManualResetEventSlim();
        OperatorInteractionRequest first = Wait("Soak", 60), second = Wait("Settle", 30);
        // A countdown starts a moment after its card. The second read of the time in a branch shows that its clock runs.
        var reads = new System.Collections.Concurrent.ConcurrentDictionary<int, int>();
        time.BeforeRead = () => _ = reads.AddOrUpdate(Environment.CurrentManagedThreadId, 1, (_, count) => count + 1);
        var early = new AskStep { Name = "First", Request = first, Before = () => started.SignalAndWait(Limit) };
        var late = new AskStep { Name = "Second", Request = second, Before = () => { _ = started.SignalAndWait(Limit); _ = announced.Wait(Limit); } };
        var shown = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var running = RunBranches(context, early, late, value =>
        {
            if (value.InteractionRequest is not { } request || value.IsInteractionUpdate) return;
            shown.Enqueue(request.Id);
            announced.Set();
        }, timeout.Token);
        await Until(() => reads.Count(branch => branch.Value > 1) == 2);
        time.Advance(30);
        await Until(() => shown.Count == 3);
        time.Advance(30);
        Assert.Equal(RunResult.Passed, (await running.WaitAsync(Limit)).Result);
        Assert.Equal([first.Id, second.Id, first.Id], shown);
    }

    [Fact]
    public async Task Client_sees_a_prompt_that_reuses_the_ID_of_one_that_was_just_answered()
    {
        OpenTapPluginSearch.SearchSerialized();
        using var control = new OpenTapRunControlState();
        using var context = new OpenTapRunContext(new AppSettings { UseMockVisa = true }, Serilog.Log.Logger, cancelExecuteWithToken: true, clock: null,
            referenceAcceptancePrepared: false, referenceAcquisition: false, control);
        using var started = new Barrier(2);
        using ManualResetEventSlim cancelled = new(), reused = new();
        OperatorInteractionRequest first = OperatorInteractionRequest.ConfirmOnly("Open the valve") with { Id = "confirm" },
            second = OperatorInteractionRequest.ConfirmOnly("Close the door") with { Id = "confirm" };
        // The first branch has taken its answer and stops before it says so, until the other branch has asked with the same ID.
        var branch = 0;
        control.OperatorStateChanged += () =>
        {
            if (control.PendingInteraction?.Message == second.Message) reused.Set();
            if (Environment.CurrentManagedThreadId != branch || control.LastInteractionResponse?.Cancelled != true) return;
            cancelled.Set();
            Assert.True(reused.Wait(Limit));
        };
        var early = new AskStep { Name = "First", Request = first, Before = () => { branch = Environment.CurrentManagedThreadId; _ = started.SignalAndWait(Limit); } };
        var late = new AskStep { Name = "Second", Request = second, Before = () => { _ = started.SignalAndWait(Limit); _ = cancelled.Wait(Limit); } };
        var shown = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var running = RunBranches(context, early, late, value =>
        {
            if (value.InteractionRequest is { } request) shown.Enqueue(request.Message);
            if (value.ClosedInteractionId is not null) shown.Enqueue("Closed");
        }, timeout.Token);
        await Until(() => !shown.IsEmpty);
        Assert.True(control.TryResume(OperatorInteractionResponse.Cancel(first.Id), transportOnly: false));
        await Until(() => shown.Count == 3);
        // Only a closed card can take a new request with the same ID.
        Assert.Equal([first.Message, "Closed", second.Message], shown);
        Assert.True(Answer(control, second));
        _ = await running.WaitAsync(Limit);
    }

    [Fact]
    public async Task Offer_that_the_engine_ends_announces_the_request_that_it_covered()
    {
        using var control = new OpenTapRunControlState();
        control.BeginRun(CancellationToken.None);
        OperatorInteractionRequest covered = Wait("Oven", 90), offer = Wait("Soak", 60, running: false);
        control.BeginPendingInteraction(covered);
        control.BeginPendingInteraction(offer);
        Assert.Equal(offer.Id, control.PendingInteraction?.Id);
        var waiting = Task.Run(() => control.WaitForInteractionResponse(offer.Id));
        var announced = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        control.OperatorStateChanged += () => announced.Enqueue(control.PendingInteraction?.Id);
        Assert.True(control.EndWait(offer.Id));
        Assert.True((await waiting.WaitAsync(Limit)).Cancelled);
        Assert.Equal([covered.Id], announced);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Measurement_that_starts_during_a_wait_leaves_the_meter_alone_until_the_hold_ends(bool mean, bool stop)
    {
        using var control = new OpenTapRunControlState();
        using var context = new OpenTapRunContext(new AppSettings { UseMockVisa = true }, Serilog.Log.Logger, cancelExecuteWithToken: true, clock: null,
            referenceAcceptancePrepared: false, referenceAcquisition: false, control);
        using ManualResetEventSlim shown = new(), starting = new();
        var meter = new CountingMeter();
        var soak = Wait("Soak", 60);
        var late = new LateParent { Name = "Late", Before = () => { _ = shown.Wait(Limit); starting.Set(); } };
        late.ChildTestSteps.Add(mean ? new MeanGteStep { Name = "Mean", Instrument = meter, SampleCount = 2 }
            : new AcquireVoltageStep { Name = "Acquire", Instrument = meter, SampleCount = 2, IntervalMs = 0 });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var running = RunBranches(context, new AskStep { Name = "Soak", Request = soak }, late, value =>
        {
            if (value.InteractionRequest?.Id == soak.Id) shown.Set();
        }, timeout.Token);
        await Until(() => starting.IsSet);
        await Task.Delay(300);
        Assert.Equal((0, 0), (meter.Configured, meter.Read));
        control.Pause();
        Assert.True(control.TryResume(OperatorInteractionResponse.Skip(soak.Id), transportOnly: false));
        await Task.Delay(300);
        Assert.Equal((0, 0, true), (meter.Configured, meter.Read, control.IsPaused));
        if (stop) control.Abort();
        else control.Resume(transportOnly: true);
        _ = await running.WaitAsync(Limit);
        Assert.Equal((stop || mean ? 0 : 1, stop ? 0 : 2), (meter.Configured, meter.Read));
    }

    [Fact]
    public async Task Starting_an_offered_wait_does_not_let_a_step_of_another_branch_in()
    {
        var time = new ManualTime();
        using var control = new OpenTapRunControlState(time);
        using var context = new OpenTapRunContext(new AppSettings { UseMockVisa = true }, Serilog.Log.Logger, cancelExecuteWithToken: true, clock: null,
            referenceAcceptancePrepared: false, referenceAcquisition: false, control);
        using ManualResetEventSlim shown = new(), starting = new();
        var meter = new CountingMeter();
        var late = new LateParent { Name = "Late", Before = () => { _ = shown.Wait(Limit); starting.Set(); } };
        late.ChildTestSteps.Add(new AcquireVoltageStep { Name = "Acquire", Instrument = meter, SampleCount = 2, IntervalMs = 0 });
        bool started = false, held = false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var running = RunBranches(context, new TimedWaitStep { Name = "Soak", DurationSeconds = 60, Skip = WaitSkipPolicy.BeforeStart }, late, value =>
        {
            if (value.InteractionRequest is not { Wait.Running: false } offer) return;
            shown.Set();
            Assert.True(starting.Wait(Limit));
            Thread.Sleep(200); // The other step waits for the hold by now.
            started = Answer(control, offer);
            // This is the thread of the wait, so its countdown cannot open yet. Only the hold keeps the gate closed.
            held = !control.WaitPauseGate(0);
            Thread.Sleep(300);
        }, timeout.Token);
        await time.Counting.WaitAsync(Limit);
        Assert.True(started && held);
        Assert.Equal((0, 0), (meter.Configured, meter.Read));
        time.Advance(60);
        Assert.Equal(RunResult.Passed, (await running.WaitAsync(Limit)).Result);
        Assert.Equal((1, 2), (meter.Configured, meter.Read));
        Assert.True(control.WaitPauseGate(0));
    }

    private static Task<OpenTapRunSummary> RunBranches(OpenTapRunContext context, ITestStep one, ITestStep two, Action<OpenTapProgress> report, CancellationToken stop)
    {
        var parallel = (ITestStep)TypeData.GetTypeData("OpenTap.Plugins.BasicSteps.ParallelStep").CreateInstance();
        parallel.ChildTestSteps.Add(one);
        parallel.ChildTestSteps.Add(two);
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(parallel);
        return Task.Run(() => context.ExecuteAsync(plan, "parallel", null, null, new Observer(report), stop, "parallel-run",
            (_, _, _, _, _) => { }, (_, name) => name, null, null, null));
    }

    private static async Task Until(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(Limit);
        while (!condition()) await Task.Delay(10, limit.Token);
    }

    [AllowAnyChild]
    public sealed class LateParent : TestStep
    {
        internal Action Before { get; init; } = () => { };

        public override void Run()
        {
            Before();
            _ = RunChildSteps();
        }
    }

    public sealed class CountingMeter : HardwareDmm
    {
        internal int Configured { get; private set; }
        internal int Read { get; private set; }

        public override string QueryIdn() => "Meter";
        public override void ConfigureDcVolts() => Configured++;
        public override double ReadVoltage() => ++Read;
        public override void OutputOff() { }
        public override void Reset() { }
    }

    public sealed class AskStep : RuntimeAwareTestStep
    {
        internal Action? Before { get; init; }
        internal OperatorInteractionRequest? Request { get; init; }
        internal OperatorInteractionResponse? Response { get; private set; }

        public override void Run()
        {
            Before?.Invoke();
            Response = RequestInteraction(Request!);
            UpgradeVerdict(Response.Cancelled ? Verdict.Aborted : Verdict.Pass);
        }
    }

    private sealed class Observer(Action<OpenTapProgress> report) : IProgress<OpenTapProgress>
    {
        public void Report(OpenTapProgress value) => report(value);
    }
}
