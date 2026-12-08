using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Hardware.Safety;
using Xunit;

namespace HardwareTest.Tests.Hardware.Safety;

public sealed class BenchStopContextTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Capacity_is_reserved_before_start_and_unused_slots_settle_without_invocation()
    {
        var key = new object(); var context = new BenchStopContext(key); var calls = 0;
        void TooLarge()
        {
            var slots = context.ReserveAll(new BenchControlKind[BenchStopContext.MaximumControls + 1]);
            slots[0].Start(() => { calls++; return Task.CompletedTask; });
        }
        _ = Assert.Throws<InvalidOperationException>(TooLarge);
        var reserved = context.ReserveAll(new BenchControlKind[BenchStopContext.MaximumControls]);
        var initiation = context.Freeze(key, context.Initiated, null);
        Assert.Null(initiation.Failure); Assert.Equal(0, calls);
        var outcomes = await context.JoinOwnedControls(key).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchStopContext.MaximumControls, outcomes.Length);
        Assert.All(outcomes, outcome => { Assert.True(outcome.NoStart); Assert.False(outcome.Started); Assert.Null(outcome.Failure); });
        Assert.All(reserved, slot =>
        {
            Assert.True(slot.Observation.Work.Completion.IsCompleted);
            Assert.Equal(BenchOwnedHandoffState.NotStarted, slot.Observation.Work.Current.Handoff);
            Assert.False(slot.Observation.Work.Current.BodyEntered);
        });
    }

    [Fact]
    public async Task Freeze_winning_before_start_invokes_zero_starter_code()
    {
        var key = new object(); var context = new BenchStopContext(key); var slot = context.ReserveAll([BenchControlKind.Watchdog])[0]; var calls = 0;
        _ = context.Freeze(key, context.Initiated, null);
        _ = Assert.Throws<InvalidOperationException>(() => slot.Start(() => { calls++; return Task.CompletedTask; }));
        var outcome = Assert.Single(await context.JoinOwnedControls(key));
        Assert.True(outcome.NoStart); Assert.Equal(0, calls);
    }

    [Fact]
    public async Task A_started_control_stays_owned_through_entry_failure_and_actual_completion()
    {
        var key = new object(); var context = new BenchStopContext(key); var entered = Signal(); var release = Signal();
        var slots = context.ReserveAll([BenchControlKind.AbortRequest, BenchControlKind.Retirement]); var active = slots[0]; var unused = slots[1];
        active.Start(() => { entered.SetResult(); return release.Task; });
        var failure = new InvalidOperationException("after control start");
        var initiation = context.Freeze(key, null, failure); Assert.Same(failure, initiation.Failure);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(active.Observation.Current); Assert.True(unused.Observation.Current!.NoStart);
            Assert.False(context.JoinOwnedControls(key).IsCompleted);
        }
        finally { _ = release.TrySetResult(); }
        var outcomes = await context.JoinOwnedControls(key).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcomes.Single(outcome => outcome.Id == active.Observation.Id).Started);
        Assert.Null(active.Observation.Current!.Failure);
    }

    [Fact]
    public async Task Each_control_failure_is_visible_while_a_sibling_is_held()
    {
        var key = new object(); var context = new BenchStopContext(key); var held = Signal(); var failure = new InvalidOperationException("exact control");
        var slots = context.ReserveAll([BenchControlKind.Cancellation, BenchControlKind.Watchdog]); var slow = slots[0]; var failed = slots[1];
        slow.Start(() => held.Task); failed.Start(() => Task.FromException(failure)); _ = context.Freeze(key, context.Initiated, null);
        try
        {
            var outcome = await failed.Observation.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(failure, outcome.Failure); Assert.Same(outcome, failed.Observation.Current);
            Assert.Null(slow.Observation.Current); Assert.False(context.JoinOwnedControls(key).IsCompleted);
        }
        finally { _ = held.TrySetResult(); }
        _ = await context.JoinOwnedControls(key).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Entry_and_multiple_control_failures_preserve_their_independent_identity()
    {
        var key = new object(); var context = new BenchStopContext(key);
        var first = new InvalidOperationException("first"); var second = new InvalidOperationException("second"); var entry = new InvalidOperationException("entry");
        var slots = context.ReserveAll([BenchControlKind.Cancellation, BenchControlKind.Watchdog]);
        slots[0].Start(() => throw first); slots[1].Start(() => Task.FromException(second));
        Assert.Same(entry, context.Freeze(key, null, entry).Failure);
        var outcomes = await context.JoinOwnedControls(key).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(outcomes, outcome => ReferenceEquals(outcome.Failure, first));
        Assert.Contains(outcomes, outcome => ReferenceEquals(outcome.Failure, second));
    }

    [Fact]
    public async Task A_slot_and_an_initiation_receipt_cannot_be_substituted_or_replayed()
    {
        var key = new object(); var context = new BenchStopContext(key); var otherKey = new object(); var other = new BenchStopContext(otherKey);
        var slot = context.ReserveAll([BenchControlKind.Retirement])[0]; var calls = 0;
        _ = Assert.Throws<InvalidOperationException>(() => other.Start(slot, () => { calls++; return Task.CompletedTask; }));
        slot.Start(() => { calls++; return Task.CompletedTask; });
        _ = Assert.Throws<InvalidOperationException>(() => slot.Start(() => { calls++; return Task.CompletedTask; }));
        Assert.NotNull(other.Freeze(otherKey, context.Initiated, null).Failure);
        Assert.Null(context.Freeze(key, context.Initiated, null).Failure);
        _ = await context.JoinOwnedControls(key).WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(1, calls);
        _ = Assert.Throws<InvalidOperationException>(() => context.Freeze(key, context.Initiated, null));
        _ = Assert.Throws<InvalidOperationException>(() => { _ = context.JoinOwnedControls(otherKey); });
    }

    [Fact]
    public async Task Late_registration_and_null_owned_task_fail_without_losing_the_original_slot()
    {
        var key = new object(); var context = new BenchStopContext(key); var slot = context.ReserveAll([BenchControlKind.AbortRequest])[0];
        slot.Start(() => null!); _ = context.Freeze(key, context.Initiated, null);
        _ = Assert.Throws<InvalidOperationException>(() => context.ReserveAll([BenchControlKind.Watchdog])[0]);
        var outcome = Assert.Single(await context.JoinOwnedControls(key).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(outcome.Started); Assert.False(outcome.NoStart); _ = Assert.IsType<InvalidOperationException>(outcome.Failure);
    }

    [Fact]
    public async Task Owned_control_does_not_inherit_authority_and_cannot_join_itself_or_admit_other_work()
    {
        var inherited = new AsyncLocal<object?> { Value = new object() }; var key = new object(); var context = new BenchStopContext(key);
        using var other = new BenchSafetyCoordinator(new NoOpSafetyController());
        var slot = context.ReserveAll([BenchControlKind.Cancellation])[0];
        slot.Start(() =>
        {
            Assert.Null(inherited.Value); Assert.False(Thread.CurrentThread.IsThreadPoolThread);
            Assert.True(BenchCallOrigin.DeniesNewAuthority);
            Assert.False(other.TryEnter(BenchOperation.Run, out _, out _));
            _ = Assert.Throws<InvalidOperationException>(() => other.RequestStop());
            _ = Assert.Throws<InvalidOperationException>(() => slot.Observation.Completion.GetAwaiter().GetResult());
            return Task.CompletedTask;
        });
        _ = context.Freeze(key, context.Initiated, null);
        var outcome = Assert.Single(await context.JoinOwnedControls(key).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(outcome.Failure); inherited.Value = null;
        Assert.True(other.TryEnter(BenchOperation.Run, out var independent, out _)); independent!.Dispose();
    }
    [Fact]
    public async Task One_combined_owned_task_preserves_all_of_its_terminal_faults()
    {
        var key = new object(); var context = new BenchStopContext(key);
        var first = new InvalidOperationException("combined first"); var second = new InvalidOperationException("combined second");
        context.ReserveAll([BenchControlKind.Retirement])[0].Start(() => Task.WhenAll(Task.FromException(first), Task.FromException(second)));
        _ = context.Freeze(key, context.Initiated, null);
        var outcome = Assert.Single(await context.JoinOwnedControls(key).WaitAsync(TimeSpan.FromSeconds(5)));
        var faults = Assert.IsType<AggregateException>(outcome.Failure).Flatten().InnerExceptions;
        Assert.Equal(2, faults.Count); Assert.Contains(first, faults); Assert.Contains(second, faults);
    }

    [Fact]
    public async Task Post_await_cancellation_delivery_guards_the_actual_registration_context()
    {
        using var cancellation = new CancellationTokenSource(); using var writer = new BenchEpochWriter();
        using var other = new BenchSafetyCoordinator(new NoOpSafetyController());
        using var grant = BenchForwardGrant.ForParent(writer);
        var observed = Signal();
        using var registration = cancellation.Token.Register(() =>
        {
            Assert.False(other.TryEnter(BenchOperation.Run, out _, out _));
            Assert.False(grant.TryCommit());
            _ = Assert.Throws<InvalidOperationException>(() => BenchForwardGrant.ForParent(writer));
            _ = Assert.Throws<InvalidOperationException>(() => other.RequestStop());
            observed.SetResult();
        });
        var key = new object(); var context = new BenchStopContext(key); var entered = Signal(); var release = Signal();
        context.ReserveAll([BenchControlKind.Cancellation])[0].Start(async () =>
        {
            entered.SetResult(); await release.Task.ConfigureAwait(false);
            BenchCallOrigin.DeliverCancellation(cancellation);
        });
        _ = context.Freeze(key, context.Initiated, null);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); release.SetResult();
        var outcome = Assert.Single(await context.JoinOwnedControls(key).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(outcome.Failure); Assert.True(observed.Task.IsCompletedSuccessfully);
        Assert.True(grant.TryCommit());
    }

    private sealed class RejectControlLauncher(bool preparing, Exception failure) : IBenchOwnedThreadLauncher
    {
        internal Thread? Thread;
        public void Prepare(BenchOwnedWorkKind kind) { if (preparing) throw failure; }
        public void Start(BenchOwnedWorkKind kind, Thread thread) { Thread = thread; throw failure; }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Actual_control_preparation_and_launch_rejection_settle_the_owned_slot_with_zero_starter_calls(bool preparing)
    {
        var key = new object(); var failure = new IOException("actual control handoff"); var calls = 0;
        var launcher = new RejectControlLauncher(preparing, failure); var context = new BenchStopContext(key, launcher: launcher);
        var slots = context.ReserveAll([BenchControlKind.Cancellation, BenchControlKind.Watchdog]);
        slots[0].Start(() => { calls++; return Task.CompletedTask; }); _ = context.Freeze(key, context.Initiated, null);
        var outcomes = await context.JoinOwnedControls(key).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(failure, outcomes[0].Failure); Assert.False(outcomes[0].Started); Assert.False(outcomes[0].NoStart);
        Assert.False(outcomes[0].OwnershipUnresolved); Assert.True(outcomes[1].NoStart);
        var work = await slots[0].Observation.Work.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchOwnedHandoffState.Rejected, work.Handoff); Assert.False(work.ActualEntered); Assert.Equal(0, calls);
        if (!preparing)
        {
            launcher.Thread!.UnsafeStart(); Assert.True(launcher.Thread.Join(TimeSpan.FromSeconds(5))); Assert.Equal(0, calls);
        }
        _ = Assert.Throws<InvalidOperationException>(() => slots[0].Start(() => { calls++; return Task.CompletedTask; }));
        var sibling = new BenchStopContext(key); var independent = sibling.ReserveAll([BenchControlKind.Watchdog])[0];
        independent.Start(() => Task.CompletedTask); _ = sibling.Freeze(key, sibling.Initiated, null);
        Assert.Null(Assert.Single(await sibling.JoinOwnedControls(key).WaitAsync(TimeSpan.FromSeconds(5))).Failure);
    }
    private sealed class LateControlLauncher(Action<Thread> start, Action? observerEntry = null) : IBenchOwnedThreadLauncher
    {
        public void Prepare(BenchOwnedWorkKind kind) { }
        public void Start(BenchOwnedWorkKind kind, Thread thread) => start(thread);
        public void BeforeObserverEntry(BenchOwnedWorkKind kind) { if (kind == BenchOwnedWorkKind.Control) observerEntry?.Invoke(); }
    }
    [Fact]
    public async Task A_launcher_error_after_actual_control_entry_cannot_abandon_the_held_control_or_invoke_it_twice()
    {
        var key = new object(); var failure = new IOException("control already entered"); var finish = Signal();
        using var entered = new ManualResetEventSlim(); var calls = 0;
        var launcher = new LateControlLauncher(thread =>
        { thread.UnsafeStart(); Assert.True(entered.Wait(TimeSpan.FromSeconds(5))); throw failure; });
        var context = new BenchStopContext(key, launcher: launcher); var slot = context.ReserveAll([BenchControlKind.AbortRequest])[0];
        slot.Start(() => { _ = Interlocked.Increment(ref calls); entered.Set(); return finish.Task; });
        _ = context.Freeze(key, context.Initiated, null);
        try
        {
            Assert.Same(failure, slot.Observation.Work.Current.LauncherFailure);
            Assert.Null(slot.Observation.Current); Assert.False(context.JoinOwnedControls(key).IsCompleted);
        }
        finally { _ = finish.TrySetResult(); }
        var outcome = Assert.Single(await context.JoinOwnedControls(key).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(outcome.Started); Assert.Null(outcome.Failure); Assert.Equal(1, calls);
        Assert.True(slot.Observation.Work.Completion.IsCompleted);
    }
    [Fact]
    public async Task Actual_control_completion_stays_immutable_when_the_launcher_reports_a_later_error()
    {
        var key = new object(); var failure = new IOException("after actual control completion"); var calls = 0;
        BenchStopContext.BenchControlSlot? slot = null;
        var launcher = new LateControlLauncher(thread =>
        {
            thread.UnsafeStart(); Assert.True(SpinWait.SpinUntil(() => slot!.Observation.Work.Completion.IsCompleted, TimeSpan.FromSeconds(5)));
            throw failure;
        });
        var context = new BenchStopContext(key, launcher: launcher); slot = context.ReserveAll([BenchControlKind.Retirement])[0];
        slot.Start(() => { _ = Interlocked.Increment(ref calls); return Task.CompletedTask; });
        _ = context.Freeze(key, context.Initiated, null);
        var result = Assert.Single(await context.JoinOwnedControls(key).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(result.Failure); Assert.True(result.Started); Assert.Equal(1, calls);
        Assert.Same(failure, slot.Observation.Work.Current.LauncherFailure);
        Assert.Null((await slot.Observation.Work.Completion).LauncherFailure);
    }

    private sealed class SelectiveControlLauncher(bool preparing, Exception failure) : IBenchOwnedThreadLauncher
    {
        private int _prepared, _started;
        public void Prepare(BenchOwnedWorkKind kind) { if (Interlocked.Increment(ref _prepared) == 1 && preparing) throw failure; }
        public void Start(BenchOwnedWorkKind kind, Thread thread)
        { if (Interlocked.Increment(ref _started) == 1 && !preparing) throw failure; thread.UnsafeStart(); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_control_rejection_does_not_prevent_a_started_sibling_in_the_same_accepted_roster(bool preparing)
    {
        var key = new object(); var failure = new IOException("one control only"); var failedCalls = 0; var siblingCalls = 0;
        var context = new BenchStopContext(key, launcher: new SelectiveControlLauncher(preparing, failure));
        var slots = context.ReserveAll([BenchControlKind.Cancellation, BenchControlKind.Watchdog]);
        slots[0].Start(() => { _ = Interlocked.Increment(ref failedCalls); return Task.CompletedTask; });
        slots[1].Start(() => { _ = Interlocked.Increment(ref siblingCalls); return Task.CompletedTask; });
        _ = context.Freeze(key, context.Initiated, null);
        var final = await context.JoinOwnedControls(key).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(failure, final[0].Failure); Assert.False(final[0].Started); Assert.Equal(0, failedCalls);
        Assert.True(final[1].Started); Assert.False(final[1].NoStart); Assert.Null(final[1].Failure); Assert.Equal(1, siblingCalls);
        for (var index = 0; index < slots.Count; index++)
        {
            Assert.Same(slots[index].Observation.Current, final[index].Actual);
            Assert.Same(final[index], await slots[index].Observation.Ownership.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Same(final[index], slots[index].Observation.CurrentOwnership);
            Assert.False(final[index].OwnershipUnresolved);
        }
    }

    [Fact]
    public async Task A_known_starter_throw_survives_a_separate_actual_receipt_publication_failure()
    {
        var key = new object(); var actual = new IOException("known actual starter failure"); var context = new BenchStopContext(key);
        var slot = context.ReserveAll([BenchControlKind.Cancellation])[0];
        slot.Start(() =>
        {
            // Reject this slot's actual receipt publication, without changing
            // the separately retained actual invocation/return facts.
            typeof(BenchStopContext.BenchControlSlot).GetField("_state", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(slot, 2);
            throw actual;
        });
        _ = context.Freeze(key, context.Initiated, null);
        var final = Assert.Single(await context.JoinOwnedControls(key).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(actual, final.Actual.Failure); Assert.False(final.Actual.OutcomeUnconfirmed);
        Assert.NotNull(final.SupervisionFailure); Assert.NotSame(actual, final.SupervisionFailure);
        Assert.Same(final.Actual, await slot.Observation.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(final, await slot.Observation.Ownership.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_zero_entry_rejection_keeps_its_cause_when_actual_receipt_publication_also_fails(bool failObserverEntry)
    {
        var key = new object(); var rejection = new IOException("launch rejected before entry"); var observerFailure = new IOException("independent observer entry"); var calls = 0;
        BenchStopContext.BenchControlSlot? slot = null;
        var launcher = new LateControlLauncher(thread =>
        {
            // Reject publication of the no-entry result, forcing the actual
            // owned-work fallback to preserve rejection and publication causes.
            typeof(BenchStopContext.BenchControlSlot).GetField("_state", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(slot, 2);
            throw rejection;
        }, observerEntry: () => { if (failObserverEntry) throw observerFailure; });
        var context = new BenchStopContext(key, launcher: launcher); slot = context.ReserveAll([BenchControlKind.Cancellation])[0];
        slot.Start(() => { calls++; return Task.CompletedTask; }); _ = context.Freeze(key, context.Initiated, null);
        var final = Assert.Single(await context.JoinOwnedControls(key).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, calls); Assert.False(final.Started); Assert.False(final.NoStart); Assert.Same(rejection, final.Failure);
        Assert.False(final.Actual.OutcomeUnconfirmed); Assert.NotNull(final.SupervisionFailure); Assert.NotSame(rejection, final.SupervisionFailure);
        Assert.Same(rejection, slot.Observation.Work.Current.LauncherFailure);
        Assert.Same(final.SupervisionFailure, slot.Observation.Work.Current.PublicationFailure);
        Assert.Same(final.Actual, await slot.Observation.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(failObserverEntry, final.OwnershipUnresolved);
        if (failObserverEntry) Assert.Same(observerFailure, final.ObservationFailure); else Assert.Null(final.ObservationFailure);
    }

    [Fact]
    public async Task Worker_owned_zero_entry_setup_failure_is_not_replaced_by_a_late_launcher_diagnostic()
    {
        var key = new object(); var late = new IOException("launcher after worker owned setup failure"); var calls = 0;
        BenchStopContext.BenchControlSlot? slot = null;
        var launcher = new LateControlLauncher(thread =>
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            // Fault only private setup/result publication, before any starter
            // executes. The real worker still wins the actual handoff claim.
            typeof(BenchStopContext.BenchControlSlot).GetField("_starter", flags)!.SetValue(slot, null);
            typeof(BenchStopContext.BenchControlSlot).GetField("_state", flags)!.SetValue(slot, 2);
            thread.UnsafeStart();
            Assert.True(SpinWait.SpinUntil(() => slot!.Observation.Work.Completion.IsCompleted, TimeSpan.FromSeconds(5)));
            throw late;
        });
        var context = new BenchStopContext(key, launcher: launcher); slot = context.ReserveAll([BenchControlKind.Cancellation])[0];
        slot.Start(() => { calls++; return Task.CompletedTask; }); _ = context.Freeze(key, context.Initiated, null);
        var final = Assert.Single(await context.JoinOwnedControls(key).WaitAsync(TimeSpan.FromSeconds(5)));
        var work = slot.Observation.Work.Current;
        Assert.Equal(BenchOwnedHandoffState.WorkerOwned, work.Handoff); Assert.False(work.ActualEntered); Assert.Equal(0, calls);
        Assert.NotNull(work.SupervisorFailure); Assert.Same(work.SupervisorFailure, final.Actual.Failure);
        Assert.NotSame(late, final.Actual.Failure); Assert.Same(late, work.LauncherFailure);
        Assert.NotNull(work.PublicationFailure); Assert.Same(work.PublicationFailure, final.SupervisionFailure);
        Assert.False(final.Actual.OutcomeUnconfirmed);
    }


    private sealed class StarterCapture(Task returned)
    {
        internal Task Invoke() => returned;
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference StartCapturedDelegate(BenchStopContext.BenchControlSlot slot, Task returned)
    {
        var capture = new StarterCapture(returned);
        slot.Start(capture.Invoke);
        return new(capture);
    }

    [Fact]
    public async Task Invoked_starter_capture_is_released_while_its_exact_returned_task_stays_owned()
    {
        var key = new object(); var context = new BenchStopContext(key); var held = Signal();
        var slot = context.ReserveAll([BenchControlKind.Retirement])[0];
        var capture = StartCapturedDelegate(slot, held.Task); _ = context.Freeze(key, context.Initiated, null);
        try
        {
            Assert.True(SpinWait.SpinUntil(() => slot.Observation.Work.Current is
            { BodyReturned: true, BodyTaskPending: true, ActualReturned: true, ActualTaskPending: true }, TimeSpan.FromSeconds(5)));
            for (var attempt = 0; attempt < 8 && capture.IsAlive; attempt++)
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            }
            Assert.False(capture.IsAlive);
            Assert.True(slot.Observation.Work.Current.ActualTaskPending);
            Assert.False(slot.Observation.Work.Completion.IsCompleted); Assert.False(slot.Observation.Ownership.IsCompleted);
        }
        finally
        {
            _ = held.TrySetResult();
            _ = await slot.Observation.Work.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }
        var final = Assert.Single(await context.JoinOwnedControls(key).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(final.OwnershipUnresolved); Assert.Null(final.Actual.Failure);
    }

}
