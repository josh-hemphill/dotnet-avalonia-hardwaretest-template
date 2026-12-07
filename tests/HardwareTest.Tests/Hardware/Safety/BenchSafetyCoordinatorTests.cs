using System.Reflection;
using HardwareTest.Core.Crash;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Hardware.Safety;
using Xunit;

namespace HardwareTest.Tests.Hardware.Safety;

public sealed class BenchSafetyCoordinatorTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private enum FixtureRole { ActiveWork, RetainedWorker }
    private sealed class Enrollment(BenchSafetyCoordinator.Participant owner, IDisposable? activity)
    {
        internal Guid Id => owner.Id;
        internal BenchParticipantObservation Observation => owner.Observation;
        internal void MarkRetired() { activity?.Dispose(); owner.MarkRetired(); }
    }
    private static Enrollment Register(BenchSafetyCoordinator owner, BenchSafetyCoordinator.Lease admission, Action stop)
        => new(owner.RegisterParticipant(admission, new Target(context => { stop(); return context.Initiated; })), null);
    private static Enrollment Enroll(BenchSafetyCoordinator owner, Action stop, out IDisposable lease,
        FixtureRole role = FixtureRole.ActiveWork)
    {
        Assert.True(owner.TryEnter(BenchOperation.Run, out var admitted, out _)); lease = admitted!;
        var admission = Assert.IsType<BenchSafetyCoordinator.Lease>(admitted);
        var participant = owner.RegisterParticipant(admission, new Target(context => { stop(); return context.Initiated; }));
        return new(participant, role == FixtureRole.ActiveWork ? participant.AcquireActivity(admission) : null);
    }
    private static async Task Retire(Enrollment participant)
    {
        participant.MarkRetired();
        Assert.Null((await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
    }
    private sealed class Target(Func<BenchStopContext, BenchStopInitiation> stop, Func<ValueTask>? release = null, Func<Task>? releaseTask = null) : IBenchStopTarget
    {
        public BenchStopInitiation RequestStop(BenchStopContext context) => stop(context);
        public BenchTargetRelease ReleaseResources() => releaseTask is not null ? BenchTargetRelease.FromTask(releaseTask())
            : release is null ? BenchTargetRelease.Completed : BenchTargetRelease.FromValueTask(release());
    }

    [Fact]
    public async Task One_exact_owner_survives_idle_active_idle_transitions_without_duplicate_stop_or_disposal()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController()); var stops = 0; var releases = 0;
        Assert.True(owner.TryEnter(BenchOperation.Run, out var first, out _));
        var target = new Target(context => { _ = Interlocked.Increment(ref stops); return context.Initiated; }, () => { _ = Interlocked.Increment(ref releases); return ValueTask.CompletedTask; });
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(first), target);
        _ = Assert.Throws<InvalidOperationException>(() => owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(first), target));
        using (participant.AcquireActivity(Assert.IsType<BenchSafetyCoordinator.Lease>(first))) { }
        first!.Dispose();
        Assert.Equal(0, releases);
        Assert.True(owner.TryEnter(BenchOperation.IdQuery, out var second, out _));
        var activity = participant.AcquireActivity(Assert.IsType<BenchSafetyCoordinator.Lease>(second)); second!.Dispose();
        Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
        var request = owner.RequestStop(); _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        participant.MarkRetired(); Assert.False(participant.Observation.Release.IsCompleted); activity.Dispose();
        var receipt = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(receipt.AdmissionReopened); Assert.Equal(1, stops); Assert.Equal(1, releases);
        Assert.Equal(participant.Id, Assert.Single(request.Participants).Id);
    }

    [Fact]
    public async Task A_transferred_target_cannot_gain_another_owner_across_benches_or_after_release()
    {
        using var first = new BenchSafetyCoordinator(new NoOpSafetyController()); using var second = new BenchSafetyCoordinator(new NoOpSafetyController());
        Assert.True(first.TryEnter(BenchOperation.Run, out var one, out _)); Assert.True(second.TryEnter(BenchOperation.Run, out var two, out _));
        var target = new Target(context => context.Initiated);
        var participant = first.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(one), target);
        _ = Assert.Throws<InvalidOperationException>(() => second.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(two), target));
        one!.Dispose(); participant.MarkRetired(); Assert.Null((await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
        _ = Assert.Throws<InvalidOperationException>(() => second.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(two), target)); two!.Dispose();
    }

    [Fact]
    public async Task One_release_retains_multiple_terminal_failures_without_reopening()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        var first = new IOException("release one"); var second = new IOException("release two");
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context => context.Initiated,
            releaseTask: () => Task.WhenAll(Task.FromException(first), Task.FromException(second))));
        lease!.Dispose(); participant.MarkRetired();
        var failure = Assert.IsType<AggregateException>((await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure).Flatten();
        Assert.Contains(first, failure.InnerExceptions); Assert.Contains(second, failure.InnerExceptions);
        Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
    }

    [Fact]
    public async Task A_reporting_control_can_retire_the_resource_without_self_join_and_release_waits_for_its_return()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        var entered = Signal(); var finish = Signal(); var disposed = 0;
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        BenchSafetyCoordinator.Participant? participant = null;
        participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        {
            context.ReserveAll([BenchControlKind.Retirement])[0].Start(async () =>
            {
                participant!.MarkRetired(); entered.SetResult(); await finish.Task.ConfigureAwait(false);
            });
            return context.Initiated;
        }, () => { _ = Interlocked.Increment(ref disposed); return ValueTask.CompletedTask; }));
        lease!.Dispose(); var request = owner.RequestStop();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(participant.Observation.Release.IsCompleted); Assert.Equal(0, disposed);
            Assert.False(request.DrainCompletion.IsCompleted);
        }
        finally { _ = finish.TrySetResult(); }
        Assert.True((await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).AdmissionReopened);
        Assert.Equal(1, disposed);
    }

    [Fact]
    public async Task Partial_initiation_failure_retains_the_held_control_and_exposes_other_control_failures()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController()); var held = Signal();
        var entry = new IOException("initiation"); var control = new IOException("control");
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        {
            var slots = context.ReserveAll([BenchControlKind.Cancellation, BenchControlKind.AbortRequest, BenchControlKind.Watchdog]);
            slots[0].Start(() => held.Task); slots[1].Start(() => Task.FromException(control)); throw entry;
        }));
        lease!.Dispose(); var request = owner.RequestStop();
        try
        {
            var observation = Assert.Single(request.Participants);
            var initiation = await observation.Initiation.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Same(entry, initiation.Failure);
            Assert.Same(control, (await initiation.Controls[1].Completion.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
            Assert.True(initiation.Controls[2].Current!.NoStart);
            participant.MarkRetired(); Assert.False(observation.Release.IsCompleted); Assert.False(observation.Controls.IsCompleted);
        }
        finally { _ = held.TrySetResult(); }
        var receipt = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(entry, Assert.Single(receipt.Stops).Failure);
    }

    [Fact]
    public async Task Release_failure_is_visible_while_a_sibling_is_held_and_permanently_fences_replacement()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController()); var held = Signal(); var failure = new IOException("wrapper release");
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _)); var admission = Assert.IsType<BenchSafetyCoordinator.Lease>(lease);
        var failed = owner.RegisterParticipant(admission, new Target(context => context.Initiated, () => ValueTask.FromException(failure)));
        var slow = owner.RegisterParticipant(admission, new Target(context => { context.ReserveAll([BenchControlKind.Retirement])[0].Start(() => held.Task); return context.Initiated; }));
        lease!.Dispose(); var request = owner.RequestStop();
        _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); failed.MarkRetired(); slow.MarkRetired();
        try
        {
            Assert.Same(failure, (await failed.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
            Assert.False(slow.Observation.Controls.IsCompleted);
            var early = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(Assert.Single(early.ParticipantFacts, fact => fact.Id == slow.Id).ControlJoinPending);
            Assert.Equal(BenchOwnershipSettlement.Unresolved, early.Ownership);
            Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
        }
        finally { _ = held.TrySetResult(); }
        var receipt = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null((await slow.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
        Assert.False(receipt.AdmissionReopened); _ = Assert.Single(receipt.Releases);
        Assert.True(Assert.Single(receipt.ParticipantFacts, fact => fact.Id == slow.Id).ControlJoinPending);
        Assert.Equal(BenchOwnershipSettlement.Unresolved, receipt.Ownership);
        _ = await Assert.ThrowsAsync<BenchOwnershipSettlementException>(async () => { _ = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5)); });
        var refused = owner.RequestStop(); Assert.Equal(request.AttemptId, refused.AttemptId);
        Assert.Equal(SafetyStopDisposition.RefusedQuarantined, refused.Disposition);
        Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
    }

    [Fact]
    public async Task Teardown_preserves_denial_across_await_and_context_restoring_callbacks_and_stale_descendants()
    {
        using var other = new BenchSafetyCoordinator(new NoOpSafetyController());
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        using var cancellation = new CancellationTokenSource(); var observed = Signal();
        using var registration = cancellation.Token.Register(() =>
        {
            Assert.False(other.TryEnter(BenchOperation.Run, out _, out _));
            _ = Assert.Throws<InvalidOperationException>(() => other.RequestStop()); observed.SetResult();
        });
        var entered = Signal(); var finish = Signal(); ExecutionContext? stale = null;
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context => context.Initiated, async () =>
        {
            stale = ExecutionContext.Capture(); entered.SetResult(); await finish.Task.ConfigureAwait(false);
            BenchCallOrigin.DeliverCancellation(cancellation);
            _ = Assert.Throws<InvalidOperationException>(() => owner.RequestStop());
            Assert.False(other.TryEnter(BenchOperation.Run, out _, out _));
        }));
        lease!.Dispose(); participant.MarkRetired();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.False(participant.Observation.Release.IsCompleted); finish.SetResult();
        Assert.Null((await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
        Assert.True(observed.Task.IsCompletedSuccessfully); Assert.NotNull(stale);
        ExecutionContext.Run(stale, unused =>
        {
            Assert.False(other.TryEnter(BenchOperation.Run, out _, out _));
            _ = Assert.Throws<InvalidOperationException>(() => other.RequestStop());
        }, null);
        Assert.True(other.TryEnter(BenchOperation.Run, out var independent, out _)); independent!.Dispose();
    }

    [Fact]
    public void Initiation_contract_has_no_async_void_compatible_callback_or_retirement_intention_method()
    {
        var registration = typeof(BenchSafetyCoordinator).GetMethod("RegisterParticipant", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Equal(typeof(IBenchStopTarget), registration.GetParameters()[1].ParameterType);
        Assert.Equal(typeof(BenchStopInitiation), typeof(IBenchStopTarget).GetMethod("RequestStop")!.ReturnType);
        Assert.Null(typeof(BenchSafetyCoordinator.Participant).GetMethod("BeginRetirement", BindingFlags.Instance | BindingFlags.NonPublic));
    }

    [Fact]
    public async Task Existing_admission_cannot_replace_a_target_or_start_activity_during_wrapper_release()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController()); var entered = Signal(); var release = Signal();
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _)); var admission = Assert.IsType<BenchSafetyCoordinator.Lease>(lease);
        var retiring = owner.RegisterParticipant(admission, new Target(context => context.Initiated, () => { entered.SetResult(); return new(release.Task); }));
        var idle = owner.RegisterParticipant(admission, new Target(context => context.Initiated));
        retiring.MarkRetired();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            _ = Assert.Throws<InvalidOperationException>(() => owner.RegisterParticipant(admission, new Target(context => context.Initiated)));
            _ = Assert.Throws<InvalidOperationException>(() => idle.AcquireActivity(admission));
        }
        finally { _ = release.TrySetResult(); }
        Assert.Null((await retiring.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
        using (idle.AcquireActivity(admission)) { }
        idle.MarkRetired(); lease!.Dispose(); Assert.Null((await idle.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
    }

    [Fact]
    public async Task Plain_shutdown_drives_exact_owned_retirement_without_an_adapter_command_or_self_join()
    {
        var adapterCalls = 0; var controls = Signal(); var finish = Signal(); var releases = 0;
        using var owner = new BenchSafetyCoordinator(new Adapter(() => Interlocked.Increment(ref adapterCalls)));
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        BenchSafetyCoordinator.Participant? participant = null;
        participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        {
            context.ReserveAll([BenchControlKind.Retirement])[0].Start(async () =>
            {
                controls.SetResult(); await finish.Task.ConfigureAwait(false); participant!.MarkRetired();
            });
            return context.Initiated;
        }, () => { _ = Interlocked.Increment(ref releases); return ValueTask.CompletedTask; }));
        lease!.Dispose(); owner.Dispose(); var shutdown = owner.RequestShutdown();
        try
        {
            await controls.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(0, releases); Assert.Equal(0, adapterCalls);
            Assert.Equal(SafetyStopDisposition.Shutdown, shutdown.Disposition); Assert.False(shutdown.DrainCompletion.IsCompleted);
            Assert.Equal(BenchEmergencyState.Dormant, shutdown.Observation.Emergency);
        }
        finally { _ = finish.TrySetResult(); }
        var receipt = await shutdown.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchOwnershipSettlement.Drained, receipt.Ownership); Assert.False(receipt.AdmissionReopened);
        Assert.Equal(SafetyAttemptStatus.NotAttempted, receipt.Safety!.Value.Status); Assert.Equal(1, releases); Assert.Equal(0, adapterCalls);
    }

    [Fact]
    public async Task Teardown_cannot_retire_or_release_activity_of_another_owner_and_captured_stale_context_is_refused()
    {
        using var first = new BenchSafetyCoordinator(new NoOpSafetyController()); using var other = new BenchSafetyCoordinator(new NoOpSafetyController());
        Assert.True(other.TryEnter(BenchOperation.Run, out var otherLease, out _));
        var token = other.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(otherLease), new Target(context => context.Initiated));
        var activity = token.AcquireActivity(Assert.IsType<BenchSafetyCoordinator.Lease>(otherLease));
        Assert.True(first.TryEnter(BenchOperation.Run, out var lease, out _)); ExecutionContext? stale = null;
        var participant = first.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context => context.Initiated, () =>
        {
            _ = Assert.Throws<InvalidOperationException>(token.MarkRetired); _ = Assert.Throws<InvalidOperationException>(activity.Dispose);
            _ = Assert.Throws<InvalidOperationException>(other.Dispose); stale = ExecutionContext.Capture(); return ValueTask.CompletedTask;
        }));
        lease!.Dispose(); participant.MarkRetired(); Assert.Null((await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
        Assert.NotNull(stale); ExecutionContext.Run(stale, unused => { _ = Assert.Throws<InvalidOperationException>(token.MarkRetired); _ = Assert.Throws<InvalidOperationException>(activity.Dispose); }, null);
        Assert.Null(token.Observation.CurrentRelease);
        activity.Dispose(); token.MarkRetired(); otherLease!.Dispose(); Assert.Null((await token.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
    }

    [Fact]
    public async Task A_control_failure_is_observable_before_the_targets_synchronous_initiation_returns()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController()); var entered = Signal(); var finish = Signal(); var failure = new IOException("early watchdog");
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        {
            context.ReserveAll([BenchControlKind.Watchdog])[0].Start(() => Task.FromException(failure));
            entered.SetResult(); finish.Task.GetAwaiter().GetResult(); return context.Initiated;
        }));
        lease!.Dispose(); var request = owner.RequestStop();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var observation = Assert.Single(request.Participants); Assert.Null(observation.CurrentStop);
            var control = Assert.Single(observation.ReservedControls!);
            Assert.Same(failure, (await control.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
            Assert.False(request.StopCompletion.IsCompleted); participant.MarkRetired(); Assert.False(observation.Release.IsCompleted);
        }
        finally { _ = finish.TrySetResult(); }
        _ = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Foreign_callbacks_and_stale_later_attempts_cannot_dispose_an_independent_stopping_owner()
    {
        var otherEntered = Signal(); var laterEntered = Signal(); var finish = Signal(); ExecutionContext? stale = null; var calls = 0;
        using var other = new BenchSafetyCoordinator(new Adapter(() => { otherEntered.SetResult(); finish.Task.GetAwaiter().GetResult(); }));
        using var first = new BenchSafetyCoordinator(new Adapter(() =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            { _ = Assert.Throws<InvalidOperationException>(other.Dispose); stale = ExecutionContext.Capture(); }
            else { laterEntered.SetResult(); finish.Task.GetAwaiter().GetResult(); }
        }));
        var otherRequest = other.RequestStop(); await otherEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var initial = first.RequestStop(); Assert.True((await initial.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).AdmissionReopened);
        var later = first.RequestStop();
        try
        {
            await laterEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.NotNull(stale);
            ExecutionContext.Run(stale, unused => { _ = Assert.Throws<InvalidOperationException>(first.Dispose); _ = Assert.Throws<InvalidOperationException>(other.Dispose); }, null);
        }
        finally { _ = finish.TrySetResult(); }
        Assert.True((await later.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).AdmissionReopened);
        Assert.True((await otherRequest.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).AdmissionReopened);
    }

    [Fact]
    public async Task Callback_and_stale_contexts_cannot_release_a_lease_or_its_ordinary_forward_grant()
    {
        using var other = new BenchSafetyCoordinator(new NoOpSafetyController());
        Assert.True(other.TryEnter(BenchOperation.Run, out var lease, out _)); var admission = Assert.IsType<BenchSafetyCoordinator.Lease>(lease);
        using var writer = new BenchEpochWriter(); using var raw = BenchForwardGrant.ForParent(writer); ExecutionContext? stale = null;
        using var first = new BenchSafetyCoordinator(new Adapter(() =>
        {
            _ = Assert.Throws<InvalidOperationException>(lease!.Dispose); _ = Assert.Throws<InvalidOperationException>(raw.Retire); _ = Assert.Throws<InvalidOperationException>(raw.Dispose);
            stale = ExecutionContext.Capture();
        }));
        Assert.Null((await first.RequestStop().DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Safety!.Value.CallbackFailure);
        Assert.True(admission.Grant.TryCommit()); Assert.True(raw.TryCommit());
        Assert.Equal(typeof(IBenchForwardCheck), typeof(BenchSafetyCoordinator.Lease).GetProperty("Grant", BindingFlags.Instance | BindingFlags.NonPublic)!.PropertyType);
        Assert.NotNull(stale); ExecutionContext.Run(stale, unused => { _ = Assert.Throws<InvalidOperationException>(lease!.Dispose); _ = Assert.Throws<InvalidOperationException>(raw.Dispose); }, null);
        Assert.False(other.TryEnter(BenchOperation.Run, out _, out _)); Assert.True(raw.TryCommit()); lease!.Dispose();
        Assert.True(other.TryEnter(BenchOperation.Run, out var next, out _)); next!.Dispose();
    }

    [Fact]
    public async Task Accepted_control_slots_refuse_callback_delivery_foreign_and_external_starters_before_freeze()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController()); using var cancellation = new CancellationTokenSource();
        var entered = Signal(); var finish = Signal(); var calls = 0;
        BenchStopContext? captured = null; BenchStopContext.BenchControlSlot? slot = null;
        using var registration = cancellation.Token.Register(() =>
        {
            _ = Assert.Throws<InvalidOperationException>(() => slot!.Start(() => { _ = Interlocked.Increment(ref calls); return Task.CompletedTask; }));
            _ = Assert.Throws<InvalidOperationException>(() => captured!.ReserveAll([BenchControlKind.AbortRequest]));
        });
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        {
            captured = context; slot = context.ReserveAll([BenchControlKind.Watchdog])[0];
            BenchCallOrigin.DeliverCancellation(cancellation); entered.SetResult(); finish.Task.GetAwaiter().GetResult();
            slot.Start(() => { _ = Interlocked.Increment(ref calls); return Task.CompletedTask; }); return context.Initiated;
        }));
        lease!.Dispose(); var request = owner.RequestStop();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            _ = Assert.Throws<InvalidOperationException>(() => slot!.Start(() => { _ = Interlocked.Increment(ref calls); return Task.CompletedTask; }));
            using var foreign = new BenchSafetyCoordinator(new Adapter(() => Assert.Throws<InvalidOperationException>(() => slot!.Start(() => Task.CompletedTask))));
            Assert.Null((await foreign.RequestStop().DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Safety!.Value.CallbackFailure);
            Assert.Equal(0, calls);
        }
        finally { _ = finish.TrySetResult(); }
        _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
        _ = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Held_adapter_coalesces_a_thousand_requests_while_exact_stop_progresses_once()
    {
        var entered = Signal(); var release = Signal(); var stopped = Signal(); var calls = 0; var stops = 0;
        using var owner = new BenchSafetyCoordinator(new Adapter(() =>
        { _ = Interlocked.Increment(ref calls); entered.SetResult(); release.Task.GetAwaiter().GetResult(); }));
        var participant = Enroll(owner, () => { _ = Interlocked.Increment(ref stops); stopped.SetResult(); }, out var lease);
        var grant = Assert.IsType<BenchSafetyCoordinator.Lease>(lease).Grant; Assert.True(grant.TryCommit());
        var first = owner.RequestStop();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var i = 0; i < 1000; i++)
            {
                var second = owner.RequestStop();
                Assert.Equal(first.AttemptId, second.AttemptId); Assert.Same(first.AdapterCompletion, second.AdapterCompletion);
                Assert.Same(first.DrainCompletion, second.DrainCompletion); Assert.Same(first.StopCompletion, second.StopCompletion);
                Assert.Equal(SafetyStopDisposition.Coalesced, second.Disposition);
            }
            Assert.False(grant.TryCommit()); await Retire(participant); lease.Dispose();
            Assert.False(owner.TryEnter(BenchOperation.IdQuery, out _, out _)); Assert.False(first.AdapterCompletion.IsCompleted);
            Assert.Equal(SafetyAttemptStatus.Unverified, first.Observation.Status);
        }
        finally { _ = release.TrySetResult(); await Retire(participant); lease.Dispose(); }
        var receipt = await first.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SafetyAttemptStatus.Unverified, receipt.Safety!.Value.Status);
        Assert.Null(Assert.Single(receipt.Stops).Failure); Assert.Equal(1, calls); Assert.Equal(1, stops); Assert.True(receipt.AdmissionReopened);
        Assert.True(owner.TryEnter(BenchOperation.IdQuery, out var next, out _));
        using (next) Assert.True(Assert.IsType<BenchSafetyCoordinator.Lease>(next).Grant.TryCommit()); Assert.False(grant.TryCommit());
    }

    [Fact]
    public async Task Claimed_stop_retains_its_callback_resources_and_fence_until_actual_return()
    {
        var entered = Signal(); var release = Signal();
        using var owner = new BenchSafetyCoordinator(new Adapter(() => { }));
        var participant = Enroll(owner, () => { entered.SetResult(); release.Task.GetAwaiter().GetResult(); }, out var lease);
        var request = owner.RequestStop();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); _ = await request.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            lease.Dispose(); participant.MarkRetired();
            Assert.False(participant.Observation.Release.IsCompleted);
            Assert.False(request.StopCompletion.IsCompleted); Assert.False(request.DrainCompletion.IsCompleted);
            Assert.False(owner.TryEnter(BenchOperation.ModeSwap, out _, out _));
        }
        finally { _ = release.TrySetResult(); lease.Dispose(); await Retire(participant); }
        _ = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(owner.TryEnter(BenchOperation.ModeSwap, out var next, out _)); next!.Dispose();
    }

    [Fact]
    public async Task Retirement_winning_after_snapshot_but_before_claim_prevents_stale_stop_invocation()
    {
        var calls = 0; using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        var participant = Enroll(owner, () => Interlocked.Increment(ref calls), out var lease); lease.Dispose();
        var gate = typeof(BenchSafetyCoordinator).GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
        BenchSafetyRequest request;
        // Hold the real gate only in this test to force queued callbacks to wait
        // after the real snapshot. Retirement wins before they can claim.
        lock (gate)
        {
            request = owner.RequestStop();
            participant.MarkRetired();
        }
        var controls = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchStopDispatch.SkippedRetired, Assert.Single(controls).Dispatch); Assert.Equal(0, calls);
        _ = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Failed_stop_is_observable_but_never_substitutes_for_positive_retirement()
    {
        var failure = new InvalidOperationException("stop");
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        var participant = Enroll(owner, () => throw failure, out var lease); lease.Dispose();
        var request = owner.RequestStop();
        var controls = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(failure, Assert.Single(controls).Failure); Assert.Equal(participant.Id, Assert.Single(controls).ParticipantId);
        Assert.False(request.DrainCompletion.IsCompleted); Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
        await Retire(participant);
        var result = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SafetyStopDisposition.NoAdapter, request.Disposition); Assert.True(result.AdmissionReopened);
        Assert.Same(failure, Assert.Single(result.Stops).Failure);
    }

    [Fact]
    public async Task Active_work_retains_ordinary_exclusion_after_its_outer_lease_exits()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        var participant = Enroll(owner, () => { }, out var lease); lease.Dispose();
        Assert.Null(owner.Current); Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
        await Retire(participant);
        Assert.True(owner.TryEnter(BenchOperation.Run, out var next, out _)); next!.Dispose();
    }

    [Fact]
    public async Task Idle_retained_worker_is_distinct_from_active_work_but_is_owned_by_emergency()
    {
        var stopped = Signal(); using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        var participant = Enroll(owner, stopped.SetResult, out var lease, FixtureRole.RetainedWorker); lease.Dispose();
        Assert.True(owner.TryEnter(BenchOperation.Run, out var next, out _)); next!.Dispose();
        var request = owner.RequestStop(); await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(request.DrainCompletion.IsCompleted); Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
        await Retire(participant); _ = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Missing_adapter_closes_old_authority_without_fabricating_hardware_activity()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var grant = Assert.IsType<BenchSafetyCoordinator.Lease>(lease).Grant;
        var request = owner.RequestStop(); Assert.False(grant.TryCommit()); lease!.Dispose();
        var result = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SafetyAttemptStatus.NotAttempted, request.Observation.Status); Assert.Equal(SafetyAttemptStatus.NotAttempted, result.Safety!.Value.Status);
        Assert.Null(result.Safety!.Value.CallbackFailure); Assert.Empty(result.Stops);
    }

    [Fact]
    public async Task Callback_and_stop_failures_are_retained_independently_after_actual_retirement()
    {
        var callbackFailure = new InvalidOperationException("callback"); var stopFailure = new InvalidOperationException("stop");
        using var owner = new BenchSafetyCoordinator(new Adapter(() => throw callbackFailure));
        var participant = Enroll(owner, () => throw stopFailure, out var lease); lease.Dispose();
        var request = owner.RequestStop(); _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); await Retire(participant);
        var result = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SafetyAttemptStatus.Failed, result.Safety!.Value.Status); Assert.Equal(SafetyAttemptStatus.Failed, request.Observation.Status);
        Assert.Same(callbackFailure, result.Safety!.Value.CallbackFailure); Assert.Same(stopFailure, Assert.Single(result.Stops).Failure);
    }

    [Fact]
    public async Task Reentrant_disposal_never_waits_on_its_own_callback_or_reopens_admission()
    {
        BenchSafetyCoordinator? owner = null; owner = new BenchSafetyCoordinator(new Adapter(() => owner!.Dispose()));
        using (owner)
        {
            var request = owner.RequestStop(); var result = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(SafetyAttemptStatus.Unverified, result.Safety!.Value.Status); Assert.False(result.AdmissionReopened);
            Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _)); _ = Assert.Throws<ObjectDisposedException>(() => owner.RequestStop());
        }
    }

    [Fact]
    public async Task Both_callback_entries_refuse_reentry_and_previously_captured_completion_waits()
    {
        var entered = Signal(); var release = Signal(); var stopEntered = Signal();
        BenchSafetyCoordinator? owner = null; BenchSafetyRequest? request = null;
        owner = new BenchSafetyCoordinator(new Adapter(() =>
        {
            entered.SetResult(); release.Task.GetAwaiter().GetResult();
            _ = Assert.Throws<InvalidOperationException>(() => owner!.RequestStop());
            _ = Assert.Throws<InvalidOperationException>(() => request!.AdapterCompletion.GetAwaiter().GetResult());
        }));
        using (owner)
        {
            var participant = Enroll(owner, () =>
            {
                stopEntered.SetResult(); release.Task.GetAwaiter().GetResult();
                _ = Assert.Throws<InvalidOperationException>(() => owner.RequestStop());
                _ = Assert.Throws<InvalidOperationException>(() => request!.DrainCompletion.GetAwaiter().GetResult());
            }, out var lease); lease.Dispose(); request = owner.RequestStop();
            try { await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); await stopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { _ = release.TrySetResult(); await Retire(participant); }
            var result = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(result.Safety!.Value.CallbackFailure); Assert.Null(Assert.Single(result.Stops).Failure);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Registration_time_execution_context_cannot_hide_a_synchronous_stop_callback(bool fromControl)
    {
        using var cancellation = new CancellationTokenSource(); var observed = Signal(); BenchSafetyCoordinator? owner = null;
        using var registration = cancellation.Token.Register(() =>
        {
            _ = Assert.Throws<InvalidOperationException>(() => owner!.RequestStop()); observed.SetResult();
        });
        owner = new BenchSafetyCoordinator(new Adapter(() => { if (!fromControl) cancellation.Cancel(); }));
        using (owner)
        {
            Enrollment? participant = null;
            if (fromControl) { participant = Enroll(owner, cancellation.Cancel, out var lease); lease.Dispose(); }
            var request = owner.RequestStop(); await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); if (participant is not null) await Retire(participant);
            var result = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Null(result.Safety!.Value.CallbackFailure);
            Assert.DoesNotContain(result.Stops, item => item.Failure is not null);
        }
    }

    [Fact]
    public async Task Callback_origins_cannot_forward_stop_actions_or_wait_across_benches()
    {
        var enteredA = Signal(); var enteredB = Signal(); var release = Signal();
        var requestedA = Signal(); var requestedB = Signal();
        BenchSafetyCoordinator? first = null, second = null; BenchSafetyRequest? requestA = null, requestB = null;
        first = new BenchSafetyCoordinator(new Adapter(() =>
        {
            enteredA.SetResult(); release.Task.GetAwaiter().GetResult();
            try { _ = Assert.Throws<InvalidOperationException>(() => second!.RequestStop()); }
            finally { _ = requestedA.TrySetResult(); }
            requestedB.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            _ = Assert.Throws<InvalidOperationException>(() => requestB!.AdapterCompletion.GetAwaiter().GetResult());
        }));
        second = new BenchSafetyCoordinator(new Adapter(() =>
        {
            enteredB.SetResult(); release.Task.GetAwaiter().GetResult();
            try { _ = Assert.Throws<InvalidOperationException>(() => first.RequestStop()); }
            finally { _ = requestedB.TrySetResult(); }
            requestedA.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            _ = Assert.Throws<InvalidOperationException>(() => requestA!.DrainCompletion.GetAwaiter().GetResult());
        }));
        using (first) using (second)
        {
            requestA = first.RequestStop(); requestB = second.RequestStop();
            try { await enteredA.Task.WaitAsync(TimeSpan.FromSeconds(5)); await enteredB.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { _ = release.TrySetResult(); }
            Assert.Null((await requestA.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Safety!.Value.CallbackFailure);
            Assert.Null((await requestB.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Safety!.Value.CallbackFailure);
        }
    }

    [Fact]
    public async Task Callback_entries_are_dedicated_independent_and_do_not_inherit_ambient_authority()
    {
        var ambient = new AsyncLocal<object?> { Value = new object() }; var entered = Signal(); var release = Signal();
        using var owner = new BenchSafetyCoordinator(new Adapter(() => { Assert.Null(ambient.Value); Assert.False(Thread.CurrentThread.IsThreadPoolThread); }));
        var participant = Enroll(owner, () =>
        {
            Assert.Null(ambient.Value); Assert.False(Thread.CurrentThread.IsThreadPoolThread);
            entered.SetResult(); release.Task.GetAwaiter().GetResult();
        }, out var lease); lease.Dispose(); var request = owner.RequestStop();
        try { await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); _ = await request.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5)); Assert.False(request.StopCompletion.IsCompleted); }
        finally { _ = release.TrySetResult(); await Retire(participant); ambient.Value = null; }
        var result = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(result.Stops, item => item.Failure is not null); Assert.Null(result.Safety!.Value.CallbackFailure);
    }

    [Fact]
    public async Task Exhausted_epoch_settles_true_drain_without_rearming_admission()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        var writer = (BenchEpochWriter)typeof(BenchSafetyCoordinator).GetField("_writer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
        var publisher = (BenchEpochPage.WriterAccess)typeof(BenchEpochWriter).GetField("_writer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(writer)!;
        publisher.Publish(long.MaxValue - 1); var request = owner.RequestStop();
        var result = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.AdmissionReopened); _ = Assert.IsType<InvalidOperationException>(result.ReopenFailure);
        var map = await request.Map.Completion.WaitAsync(TimeSpan.FromSeconds(5)); var work = request.Map.Work!.Current;
        Assert.Equal(BenchOwnedHandoffState.WorkerOwned, work.Handoff); Assert.True(work.ActualEntered); Assert.True(work.ActualReturned);
        Assert.Equal(work.Id, map.WorkFacts!.Value.Work.Id); Assert.True(map.WorkFacts.Value.PageRequested); Assert.True(map.WorkFacts.Value.PageWorkJoined);
        Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
    }

    [Fact]
    public async Task Participant_capacity_and_closed_epoch_refuse_new_registration()
    {
        var release = Signal(); var entered = Signal();
        using var owner = new BenchSafetyCoordinator(new Adapter(() => { entered.SetResult(); release.Task.GetAwaiter().GetResult(); }));
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _)); var admitted = Assert.IsType<BenchSafetyCoordinator.Lease>(lease);
        var participants = Enumerable.Range(0, BenchSafetyCoordinator.MaximumParticipants).Select(_ => Register(owner, admitted, () => { })).ToArray();
        _ = Assert.Throws<InvalidOperationException>(() => Register(owner, admitted, () => { })); var request = owner.RequestStop();
        try { await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); _ = Assert.Throws<InvalidOperationException>(() => Register(owner, admitted, () => { })); }
        finally { foreach (var participant in participants) await Retire(participant); lease!.Dispose(); _ = release.TrySetResult(); }
        _ = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
    }
    [Fact]
    public async Task Callback_and_stale_captured_context_cannot_mint_ordinary_authority_on_another_bench()
    {
        using var idle = new BenchSafetyCoordinator(new NoOpSafetyController());
        using var held = new BenchSafetyCoordinator(new NoOpSafetyController());
        Assert.True(held.TryEnter(BenchOperation.Run, out var lease, out _));
        using (lease)
        {
            var admitted = Assert.IsType<BenchSafetyCoordinator.Lease>(lease);
            ExecutionContext? captured = null;
            using var first = new BenchSafetyCoordinator(new Adapter(() =>
            {
                Assert.False(idle.TryEnter(BenchOperation.Run, out _, out _));
                Assert.False(admitted.Grant.TryCommit());
                _ = Assert.Throws<InvalidOperationException>(() => Register(held, admitted, () => { }));
                _ = Assert.Throws<InvalidOperationException>(() => idle.RequestStop());
                captured = ExecutionContext.Capture();
            }));
            var request = first.RequestStop();
            Assert.Null((await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Safety!.Value.CallbackFailure);
            Assert.NotNull(captured);
            ExecutionContext.Run(captured, unused =>
            {
                Assert.False(idle.TryEnter(BenchOperation.Run, out _, out _));
                Assert.False(admitted.Grant.TryCommit());
                _ = Assert.Throws<InvalidOperationException>(() => idle.RequestStop());
            }, null);
            Assert.True(admitted.Grant.TryCommit());
            Assert.True(idle.TryEnter(BenchOperation.Run, out var independent, out _)); independent!.Dispose();
        }
    }


    private static BenchEpochWriter GetWriter(BenchSafetyCoordinator owner)
        => (BenchEpochWriter)typeof(BenchSafetyCoordinator).GetField("_writer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
    private static void InstallReleasePolicy(BenchSafetyCoordinator owner, IBenchPageRelease policy)
    {
        var original = GetWriter(owner);
        typeof(BenchSafetyCoordinator).GetField("_writer", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(owner, new BenchEpochWriter(policy));
        original.Dispose();
    }

    [Fact]
    public async Task First_independent_emergency_during_shutdown_is_not_held_by_cancellation_and_never_restarts_the_roster()
    {
        var cancelEntered = Signal(); var watchdogEntered = Signal(); var adapterEntered = Signal(); var finish = Signal();
        var calls = 0; var stops = 0;
        using var owner = new BenchSafetyCoordinator(new Adapter(() => { _ = Interlocked.Increment(ref calls); adapterEntered.SetResult(); }));
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        {
            _ = Interlocked.Increment(ref stops);
            var controls = context.ReserveAll([BenchControlKind.Cancellation, BenchControlKind.Watchdog]);
            controls[0].Start(() => { cancelEntered.SetResult(); finish.Task.GetAwaiter().GetResult(); return Task.CompletedTask; });
            controls[1].Start(() => { watchdogEntered.SetResult(); return Task.CompletedTask; });
            return context.Initiated;
        }));
        lease!.Dispose(); var shutdown = owner.RequestShutdown();
        try
        {
            await cancelEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await watchdogEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(shutdown.AdapterCompletion.IsCompleted);
            var emergency = owner.RequestStop();
            Assert.Equal(shutdown.ActionId, emergency.ActionId); Assert.Equal(shutdown.AttemptId, emergency.AttemptId);
            await adapterEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BenchEmergencyOutcome.Invoked, (await emergency.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
            for (var index = 0; index < 1000; index++)
            {
                var repeated = owner.RequestStop(); Assert.Equal(emergency.ActionId, repeated.ActionId);
                Assert.Equal(SafetyStopDisposition.Coalesced, repeated.Disposition);
            }
            participant.MarkRetired(); Assert.False(shutdown.DrainCompletion.IsCompleted);
            Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
        }
        finally { _ = finish.TrySetResult(); }
        var receipt = await shutdown.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(receipt.AdmissionReopened); Assert.Equal(BenchEmergencyState.Terminal, receipt.EmergencyStateAtSettlement);
        Assert.Equal(1, calls); Assert.Equal(1, stops);
    }

    [Fact]
    public async Task An_unresolved_dormant_settlement_preserves_one_later_emergency_without_rewriting_the_snapshot()
    {
        var calls = 0; var stops = 0; var failure = new IOException("release before first emergency");
        using var owner = new BenchSafetyCoordinator(new Adapter(() => Interlocked.Increment(ref calls)));
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        { _ = Interlocked.Increment(ref stops); return context.Initiated; }, () => ValueTask.FromException(failure)));
        lease!.Dispose(); var shutdown = owner.RequestShutdown();
        _ = await shutdown.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
        var snapshot = await shutdown.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchOwnershipSettlement.Unresolved, snapshot.Ownership);
        Assert.Equal(BenchEmergencyState.Dormant, snapshot.EmergencyStateAtSettlement); Assert.Null(snapshot.Safety);
        var blocked = await shutdown.Map.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchMapRetirementState.BlockedByParticipantRelease, blocked.State);
        Assert.Same(failure, Assert.Single(blocked.BlockingReleases!).Failure);
        Assert.False(shutdown.AdapterCompletion.IsCompleted);
        var emergency = owner.RequestStop();
        Assert.Equal(SafetyStopDisposition.Started, emergency.Disposition);
        _ = await emergency.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SafetyStopDisposition.RefusedQuarantined, owner.RequestStop().Disposition);
        Assert.Equal(BenchEmergencyState.Dormant, snapshot.EmergencyStateAtSettlement); Assert.Null(snapshot.Safety);
        Assert.Equal(1, calls); Assert.Equal(1, stops);
        _ = await Assert.ThrowsAsync<BenchOwnershipSettlementException>(async () => { _ = await emergency.DrainCompletion; });
    }

    [Fact]
    public async Task A_held_actual_last_map_pin_keeps_first_emergency_available_and_adapter_return_holds_final_seal()
    {
        var entered = Signal(); var finish = Signal(); var calls = 0;
        using var owner = new BenchSafetyCoordinator(new Adapter(() =>
        { _ = Interlocked.Increment(ref calls); entered.SetResult(); finish.Task.GetAwaiter().GetResult(); }));
        var writer = GetWriter(owner); var export = writer.RetainLifetime(); var shutdown = owner.RequestShutdown();
        try
        {
            Assert.False(shutdown.DrainCompletion.IsCompleted); Assert.Equal(BenchEmergencyState.Dormant, shutdown.Observation.Emergency);
            var emergency = owner.RequestStop(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            export.Dispose(); _ = await writer.JoinOwnedRetirement().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(emergency.AdapterCompletion.IsCompleted); Assert.False(shutdown.DrainCompletion.IsCompleted);
            Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
        }
        finally { export.Dispose(); _ = finish.TrySetResult(); }
        var receipt = await shutdown.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchOwnershipSettlement.Drained, receipt.Ownership); Assert.Equal(1, calls);
        _ = Assert.Throws<ObjectDisposedException>(owner.RequestStop);
    }

    private sealed class FailedMapRelease : IBenchPageRelease
    {
        internal readonly IOException Failure = new("actual final wrapper policy failure");
        public BenchPageReleaseReceipt Release(BenchPageReleaseOperation operation)
        {
            var receipt = operation.Release();
            if (operation.Resource == BenchPageResource.Mapping) throw Failure;
            return receipt;
        }
    }
    [Fact]
    public async Task Failed_map_retirement_does_not_consume_the_first_emergency_even_after_all_wrappers_report_disposed()
    {
        var calls = 0; var policy = new FailedMapRelease();
        using var owner = new BenchSafetyCoordinator(new Adapter(() => Interlocked.Increment(ref calls)));
        InstallReleasePolicy(owner, policy);
        var shutdown = owner.RequestShutdown(); var snapshot = await shutdown.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchOwnershipSettlement.Unresolved, snapshot.Ownership);
        Assert.True(snapshot.MapAtSettlement.Page!.Value.WrapperDisposalsCompleted);
        Assert.Same(policy.Failure, Assert.Single(snapshot.MapAtSettlement.Page!.Value.ReleaseFailures));
        Assert.Equal(BenchEmergencyState.Dormant, snapshot.EmergencyStateAtSettlement);
        var emergency = owner.RequestExitStop(); Assert.Equal(shutdown.ActionId, emergency.ActionId);
        _ = await emergency.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, calls); Assert.Equal(SafetyStopDisposition.RefusedQuarantined, owner.RequestStop().Disposition);
    }

    [Fact]
    public async Task Plain_shutdown_final_seal_winning_finishes_never_requested_and_refuses_a_later_emergency()
    {
        var calls = 0; using var owner = new BenchSafetyCoordinator(new Adapter(() => Interlocked.Increment(ref calls)));
        var shutdown = owner.RequestShutdown(); var receipt = await shutdown.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchEmergencyState.NeverRequested, receipt.EmergencyStateAtSettlement);
        Assert.Equal(BenchEmergencyOutcome.NeverRequested, (await shutdown.AdapterCompletion).Outcome);
        Assert.True(receipt.AdapterFacts.WorkJoined); Assert.Equal(BenchOwnedHandoffState.NotStarted, receipt.AdapterFacts.Work!.Value.Handoff);
        Assert.Equal(BenchOwnedHandoffState.NotStarted, shutdown.Observation.AdapterWork!.Current.Handoff);
        Assert.False(receipt.AdapterFacts.InvocationEntered); Assert.False(receipt.AdapterFacts.InvocationReturned);
        Assert.Equal(0, calls); _ = Assert.Throws<ObjectDisposedException>(owner.RequestStop);
    }

    [Fact]
    public async Task First_emergency_winning_the_actual_seal_gate_is_owned_until_its_actual_return()
    {
        var calls = 0; var entered = Signal(); var finish = Signal();
        using var owner = new BenchSafetyCoordinator(new Adapter(() =>
        { _ = Interlocked.Increment(ref calls); entered.SetResult(); finish.Task.GetAwaiter().GetResult(); }));
        var gate = typeof(BenchSafetyCoordinator).GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
        BenchSafetyRequest shutdown, emergency;
        lock (gate)
        {
            shutdown = owner.RequestShutdown();
            // Actual owned wrappers finish independently while the coordinator's
            // final seal must still acquire this real gate.
            var actualMap = GetWriter(owner).JoinOwnedRetirement();
            Assert.True(SpinWait.SpinUntil(() => actualMap.IsCompletedSuccessfully, TimeSpan.FromSeconds(5)));
            emergency = owner.RequestStop();
        }
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(shutdown.ActionId, emergency.ActionId); Assert.False(shutdown.DrainCompletion.IsCompleted);
        }
        finally { _ = finish.TrySetResult(); }
        Assert.Equal(BenchEmergencyState.Terminal, (await shutdown.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).EmergencyStateAtSettlement);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Combined_exit_stop_cannot_reopen_an_empty_no_adapter_bench_for_an_ordinary_contender()
    {
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        var gate = typeof(BenchSafetyCoordinator).GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
        BenchSafetyRequest exit; Task<bool> contender;
        lock (gate)
        {
            exit = owner.RequestExitStop(); contender = Task.Run(() => owner.TryEnter(BenchOperation.Run, out _, out _));
            Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
        }
        Assert.False(await contender.WaitAsync(TimeSpan.FromSeconds(5)));
        var receipt = await exit.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(receipt.AdmissionReopened); Assert.Equal(BenchEmergencyOutcome.NoAdapter, receipt.Safety!.Value.Outcome);
    }

    [Fact]
    public async Task Failed_initial_publication_retains_local_fence_logical_retirement_and_independent_emergency_without_claiming_child_cut()
    {
        var calls = 0; var stops = 0;
        using var owner = new BenchSafetyCoordinator(new Adapter(() => Interlocked.Increment(ref calls)));
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _)); var admission = Assert.IsType<BenchSafetyCoordinator.Lease>(lease);
        var participant = owner.RegisterParticipant(admission, new Target(context => { _ = Interlocked.Increment(ref stops); return context.Initiated; }));
        var writer = GetWriter(owner); var epoch = writer.OpenEpoch;
        using var reader = BenchEpochPage.Open(writer.Path, writer.Identity); using var read = reader.Acquire();
        var disposed = typeof(BenchEpochWriter).GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic)!;
        disposed.SetValue(writer, true); // Force pre-store Close failure while the actual shared word remains open.
        try
        {
            var request = owner.RequestStop(); Assert.False(admission.Grant.TryCommit()); Assert.Equal(epoch, read.Read());
            Assert.NotNull(request.Observation.RevocationFailure);
            _ = await request.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            lease!.Dispose(); participant.MarkRetired();
            var snapshot = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BenchOwnershipSettlement.Unresolved, snapshot.Ownership);
            Assert.Same(request.Observation.RevocationFailure, snapshot.RevocationFailure);
            Assert.False(snapshot.AdmissionReopened); Assert.Equal(1, calls); Assert.Equal(1, stops);
            Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
        }
        finally { disposed.SetValue(writer, false); writer.Dispose(); }
    }


    [Fact]
    public async Task A_late_page_failure_remains_visible_after_immutable_revocation_and_missing_map_producer_results()
    {
        var calls = 0; var policy = new FailedMapRelease();
        using var owner = new BenchSafetyCoordinator(new Adapter(() => Interlocked.Increment(ref calls)));
        InstallReleasePolicy(owner, policy); var writer = GetWriter(owner); var export = writer.RetainLifetime();
        var disposed = typeof(BenchEpochWriter).GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic)!;
        disposed.SetValue(writer, true);
        try
        {
            var shutdown = owner.RequestShutdown(); var snapshot = await shutdown.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(shutdown.AttemptId, snapshot.AttemptId); Assert.Equal(shutdown.AttemptId, shutdown.Map.AttemptId);
            Assert.Equal(BenchMapRetirementState.NotRequested, snapshot.MapAtSettlement.State);
            Assert.NotNull(snapshot.RevocationFailure); Assert.Null(snapshot.MapAtSettlement.Page);
            var map = await shutdown.Map.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BenchMapRetirementState.SupervisionFailed, map.State);
            Assert.False(shutdown.Map.LiveFacts!.Value.PageRequested); Assert.Null(map.Page);
            Assert.Null(shutdown.Map.PageCompletion);
            disposed.SetValue(writer, false); writer.Dispose();
            var actualPage = Assert.IsType<BenchCompletion<BenchPageRetirement>>(shutdown.Map.PageCompletion);
            Assert.False(actualPage.IsCompleted);
            export.Dispose(); var page = await actualPage.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(page.WrapperDisposalsCompleted); Assert.Same(policy.Failure, Assert.Single(page.ReleaseFailures));
            Assert.Equal(page, shutdown.Map.CurrentPage); Assert.Same(map, await shutdown.Map.Completion);
            Assert.Equal(BenchMapRetirementState.SupervisionFailed, shutdown.Map.Current.State);
            Assert.Equal(BenchMapRetirementState.NotRequested, snapshot.MapAtSettlement.State);
            Assert.Null(snapshot.MapAtSettlement.Page);
            var emergency = owner.RequestStop();
            _ = await emergency.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(1, calls);
            var error = await Assert.ThrowsAsync<BenchOwnershipSettlementException>(async () => { _ = await shutdown.DrainCompletion; });
            Assert.Same(snapshot, error.Receipt); Assert.Equal(shutdown.AttemptId, error.Receipt.AttemptId);
        }
        finally { disposed.SetValue(writer, false); export.Dispose(); writer.Dispose(); }
    }


    [Fact]
    public async Task Terminal_unresolved_control_publishes_blocked_release_and_quarantine_without_disposal_and_preserves_first_emergency()
    {
        var held = Signal(); var entered = Signal(); var releases = 0; var stops = 0; var adapterCalls = 0;
        using var owner = new BenchSafetyCoordinator(new Adapter(() => Interlocked.Increment(ref adapterCalls)));
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        BenchStopContext.BenchControlSlot? slot = null;
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        {
            _ = Interlocked.Increment(ref stops); slot = context.ReserveAll([BenchControlKind.Retirement])[0];
            slot.Start(() => { entered.SetResult(); return held.Task; }); return context.Initiated;
        }, () => { _ = Interlocked.Increment(ref releases); return ValueTask.CompletedTask; }));
        lease!.Dispose(); var shutdown = owner.RequestShutdown();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.NotNull(slot);
            var work = (BenchOwnedOperation)typeof(BenchStopContext.BenchControlSlot).GetField("_work", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(slot)!;
            Assert.True(SpinWait.SpinUntil(() => work.Current.ActualReturned, TimeSpan.FromSeconds(5)));
            // Fault injection removes a private bookkeeping fact after the real
            // starter returned its held task. This does not simulate hardware
            // failure or heap exhaustion; it drives the actual unresolved path.
            typeof(BenchOwnedOperation).GetField("_actualReturned", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(work, false);
            participant.MarkRetired(); Assert.False(shutdown.DrainCompletion.IsCompleted);
        }
        finally { _ = held.TrySetResult(); }
        var controls = await participant.Observation.Controls.WaitAsync(TimeSpan.FromSeconds(5)); var control = Assert.Single(controls);
        Assert.True(control.OwnershipUnresolved); Assert.NotNull(control.SupervisionFailure);
        Assert.True(control.Actual.Started); Assert.Null(control.Actual.Failure);
        Assert.Same(slot!.Observation.Current, control.Actual);
        Assert.Same(control, await slot.Observation.Ownership.WaitAsync(TimeSpan.FromSeconds(5)));
        var release = await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchParticipantReleaseKind.BlockedByControl, release.Kind);
        var blocked = Assert.IsType<BenchControlOwnershipUnresolvedException>(release.Failure);
        Assert.Equal(participant.Id, blocked.ParticipantId); Assert.Same(control, Assert.Single(blocked.Controls));
        Assert.Same(control, Assert.Single(release.BlockingControls!)); Assert.Equal(0, releases);
        var snapshot = await shutdown.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchOwnershipSettlement.Unresolved, snapshot.Ownership); Assert.Equal(BenchEmergencyState.Dormant, snapshot.EmergencyStateAtSettlement);
        var map = await shutdown.Map.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchMapRetirementState.BlockedByParticipantRelease, map.State);
        Assert.Same(release, Assert.Single(map.BlockingReleases!));
        var error = await Assert.ThrowsAsync<BenchOwnershipSettlementException>(async () => { _ = await shutdown.DrainCompletion; });
        Assert.Same(snapshot, error.Receipt);
        var emergency = owner.RequestStop(); _ = await emergency.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, adapterCalls); Assert.Equal(1, stops); Assert.Equal(0, releases);
        Assert.Equal(SafetyStopDisposition.RefusedQuarantined, owner.RequestStop().Disposition);
        Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
    }


    [Fact]
    public async Task Known_control_quarantine_does_not_require_retirement_activity_or_sibling_drain_evidence()
    {
        var held = Signal(); var siblingHeld = Signal(); var entered = Signal(); var releases = 0; var stops = 0; var adapterCalls = 0;
        using var owner = new BenchSafetyCoordinator(new Adapter(() => Interlocked.Increment(ref adapterCalls)));
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var admission = Assert.IsType<BenchSafetyCoordinator.Lease>(lease);
        BenchStopContext.BenchControlSlot? unknownSlot = null, sibling = null;
        var participant = owner.RegisterParticipant(admission, new Target(context =>
        {
            _ = Interlocked.Increment(ref stops); var slots = context.ReserveAll([BenchControlKind.Retirement, BenchControlKind.Watchdog]);
            unknownSlot = slots[0]; sibling = slots[1];
            unknownSlot.Start(() => { entered.SetResult(); return held.Task; }); sibling.Start(() => siblingHeld.Task); return context.Initiated;
        }, () => { _ = Interlocked.Increment(ref releases); return ValueTask.CompletedTask; }));
        var activity = participant.AcquireActivity(admission); var shutdown = owner.RequestShutdown();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.NotNull(unknownSlot);
            // This fixture asserts a frozen initiation. Starting a control does
            // not itself establish that the target has returned its receipt.
            _ = await shutdown.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            var work = (BenchOwnedOperation)typeof(BenchStopContext.BenchControlSlot).GetField("_work", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(unknownSlot)!;
            Assert.True(SpinWait.SpinUntil(() => work.Current.ActualReturned, TimeSpan.FromSeconds(5)));
            typeof(BenchOwnedOperation).GetField("_actualReturned", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(work, false);
            held.SetResult();
            var snapshot = await shutdown.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BenchOwnershipSettlement.Unresolved, snapshot.Ownership); Assert.True(snapshot.OrdinaryAdmissionPending);
            var facts = Assert.Single(snapshot.ParticipantFacts);
            Assert.False(facts.ResourceRetirementConfirmed); Assert.Equal(1, facts.ActivitiesPending); Assert.True(facts.ControlJoinPending);
            Assert.Contains(facts.Controls!, control => control.Id == unknownSlot.Observation.Id && control.Ownership is { OwnershipUnresolved: true });
            Assert.NotNull(sibling);
            Assert.Contains(facts.Controls!, control => control.Id == sibling.Observation.Id && control.Kind == BenchControlKind.Watchdog && control.Ownership is null);
            var frozenStop = Assert.Single(snapshot.Stops); Assert.Same(facts.Initiation, frozenStop);
            Assert.Equal(new[] { unknownSlot.Observation.Id, sibling.Observation.Id }, frozenStop.ControlIds);
            var frozenSibling = facts.Controls!.Single(control => control.Id == sibling.Observation.Id);
            Assert.Null(frozenSibling.Actual); Assert.Null(frozenSibling.Ownership);
            Assert.False(sibling.Observation.Work.Completion.IsCompleted);
            Assert.False(participant.Observation.ResourceRetirementConfirmed); Assert.Equal(1, participant.Observation.ActivitiesPending);
            var release = Assert.Single(snapshot.Releases); Assert.Equal(BenchParticipantReleaseKind.BlockedByControl, release.Kind);
            Assert.Equal(0, releases); Assert.False(participant.Observation.Controls.IsCompleted);
            Assert.Equal(BenchMapRetirementState.BlockedByParticipantRelease, (await shutdown.Map.Completion.WaitAsync(TimeSpan.FromSeconds(5))).State);
            _ = await Assert.ThrowsAsync<BenchOwnershipSettlementException>(async () => { _ = await shutdown.DrainCompletion; });
            var emergency = owner.RequestStop(); _ = await emergency.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, adapterCalls); Assert.Equal(1, stops); Assert.Equal(SafetyStopDisposition.RefusedQuarantined, owner.RequestStop().Disposition);
            Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
            siblingHeld.SetResult(); activity.Dispose(); lease!.Dispose(); participant.MarkRetired();
            _ = await participant.Observation.Controls.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(participant.Observation.ResourceRetirementConfirmed); Assert.Equal(0, participant.Observation.ActivitiesPending);
            Assert.False(facts.ResourceRetirementConfirmed); Assert.Equal(1, facts.ActivitiesPending); Assert.Equal(0, releases);
            Assert.Same(frozenStop, Assert.Single(snapshot.Stops)); Assert.Same(frozenStop, facts.Initiation);
            Assert.Equal(new[] { unknownSlot.Observation.Id, sibling.Observation.Id }, frozenStop.ControlIds);
            Assert.Null(frozenSibling.Actual); Assert.Null(frozenSibling.Ownership);
            Assert.True(sibling.Observation.CurrentOwnership is { OwnershipUnresolved: false });
        }
        finally { _ = held.TrySetResult(); _ = siblingHeld.TrySetResult(); activity.Dispose(); lease!.Dispose(); }
    }


    private sealed class AdapterLauncher(bool preparing, Exception failure) : IBenchOwnedThreadLauncher
    {
        internal int Prepares, Starts;
        public void Prepare(BenchOwnedWorkKind kind)
        { if (kind == BenchOwnedWorkKind.Adapter) { Prepares++; if (preparing) throw failure; } }
        public void Start(BenchOwnedWorkKind kind, Thread thread)
        { if (kind == BenchOwnedWorkKind.Adapter) { Starts++; throw failure; } thread.UnsafeStart(); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Actual_adapter_rejection_is_zero_entry_logical_retirement_still_progresses_and_quarantine_never_retries(bool preparing)
    {
        var launchFailure = new IOException("adapter handoff"); var releaseFailure = new IOException("wrapper release");
        var launcher = new AdapterLauncher(preparing, launchFailure); var calls = 0; var stops = 0;
        using var owner = new BenchSafetyCoordinator(new Adapter(() => Interlocked.Increment(ref calls)), launcher);
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        { _ = Interlocked.Increment(ref stops); return context.Initiated; }, () => ValueTask.FromException(releaseFailure)));
        lease!.Dispose(); var request = owner.RequestStop();
        var action = await request.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchEmergencyOutcome.DispatchNotEntered, action.Outcome); Assert.Null(action.CallbackFailure); Assert.Same(launchFailure, action.DispatchFailure);
        Assert.Equal(SafetyAttemptStatus.NotAttempted, action.Status);
        Assert.False(request.Observation.InvocationEntered); Assert.False(request.Observation.InvocationReturned);
        Assert.NotNull(request.Observation.AdapterWork);
        var work = await request.Observation.AdapterWork.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchOwnedHandoffState.Rejected, work.Handoff); Assert.False(work.ActualEntered); Assert.Equal(0, calls);
        _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
        var snapshot = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchOwnershipSettlement.Unresolved, snapshot.Ownership); Assert.Same(releaseFailure, Assert.Single(snapshot.Releases).Failure);
        Assert.Equal(1, stops); Assert.Equal(1, launcher.Prepares); Assert.Equal(preparing ? 0 : 1, launcher.Starts);
        Assert.Equal(SafetyStopDisposition.RefusedQuarantined, owner.RequestStop().Disposition); Assert.Equal(0, calls);
    }
    [Fact]
    public async Task Known_no_adapter_uses_no_handoff_and_stays_distinct_from_failed_dispatch_after_quarantine()
    {
        var launcher = new AdapterLauncher(true, new IOException("must not prepare absent adapter")); var failure = new IOException("release");
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), launcher);
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context => context.Initiated,
            () => ValueTask.FromException(failure)));
        lease!.Dispose(); var request = owner.RequestStop();
        Assert.Equal(BenchEmergencyOutcome.NoAdapter, (await request.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        Assert.Null(request.Observation.AdapterWork); Assert.Equal(0, launcher.Prepares); Assert.Equal(0, launcher.Starts);
        _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
        _ = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SafetyStopDisposition.RefusedQuarantined, owner.RequestStop().Disposition);
    }
    private sealed class LateAdapterLauncher(Action<Thread> start) : IBenchOwnedThreadLauncher
    {
        public void Prepare(BenchOwnedWorkKind kind) { }
        public void Start(BenchOwnedWorkKind kind, Thread thread)
        { if (kind == BenchOwnedWorkKind.Adapter) start(thread); else thread.UnsafeStart(); }
    }
    [Fact]
    public async Task An_actual_adapter_that_finishes_before_a_late_launcher_error_keeps_its_actual_result_and_separate_diagnostic()
    {
        var late = new IOException("late actual adapter launcher"); var calls = 0; BenchSafetyCoordinator? owner = null;
        var launcher = new LateAdapterLauncher(thread =>
        {
            thread.UnsafeStart();
            var attempt = typeof(BenchSafetyCoordinator).GetField("_stopping", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
            var observation = (BenchSafetyObservation)attempt.GetType().GetField("Observation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(attempt)!;
            Assert.True(SpinWait.SpinUntil(() => observation.AdapterWork!.Completion.IsCompleted, TimeSpan.FromSeconds(5)));
            throw late;
        });
        owner = new(new Adapter(() => Interlocked.Increment(ref calls)), launcher);
        using (owner)
        {
            // Keep an actual map export so the closing owner remains observable
            // during the isolated test launcher's deliberately delayed return.
            using var export = GetWriter(owner).RetainLifetime(); var request = owner.RequestExitStop();
            var actual = await request.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BenchEmergencyOutcome.Invoked, actual.Outcome); Assert.Null(actual.CallbackFailure); Assert.Equal(1, calls);
            Assert.True(request.Observation.InvocationReturned); Assert.NotNull(request.Observation.AdapterWork);
            Assert.Same(late, request.Observation.AdapterWork.Current.LauncherFailure);
            Assert.Null((await request.Observation.AdapterWork.Completion).LauncherFailure);
            export.Dispose(); Assert.False((await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).AdmissionReopened);
        }
    }
    [Fact]
    public async Task Actual_adapter_failure_survives_private_return_bookkeeping_failure_after_the_real_call()
    {
        var actualFailure = new IOException("actual adapter call"); var calls = 0; BenchSafetyCoordinator? owner = null;
        owner = new(new Adapter(() =>
        {
            _ = Interlocked.Increment(ref calls);
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var attempt = typeof(BenchSafetyCoordinator).GetField("_stopping", flags)!.GetValue(owner)!;
            var operation = (BenchOwnedOperation)attempt.GetType().GetField("AdapterWork", flags)!.GetValue(attempt)!;
            // Inject a duplicate private return marker. The independent raw
            // invocation facts must keep the real callback failure observable.
            typeof(BenchOwnedOperation).GetField("_actualReturned", flags)!.SetValue(operation, true);
            throw actualFailure;
        }));
        using (owner)
        {
            var request = owner.RequestExitStop(); var receipt = await request.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BenchEmergencyOutcome.Invoked, receipt.Outcome); Assert.Same(actualFailure, receipt.CallbackFailure);
            Assert.True(request.Observation.InvocationEntered); Assert.True(request.Observation.InvocationReturned);
            Assert.Same(actualFailure, request.Observation.InvocationFailure);
            Assert.NotNull(request.Observation.AdapterWork);
            var work = await request.Observation.AdapterWork.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(work.SupervisorFailure); Assert.NotSame(actualFailure, work.SupervisorFailure);
            Assert.Same(work.SupervisorFailure, request.Observation.AdapterSupervisorFailure);
            Assert.Equal(1, calls); _ = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }


    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_missing_adapter_receipt_after_terminal_work_gets_a_joinable_phase_accurate_unresolved_result(bool actualCall, bool bookkeepingFault)
    {
        var rejection = new IOException("rejected before actual callback"); var calls = 0; BenchSafetyCoordinator? owner = null;
        void CorruptReceiptPublication()
        {
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var attempt = typeof(BenchSafetyCoordinator).GetField("_stopping", flags)!.GetValue(owner)!;
            // Lose only the physical receipt's publication state. Independently
            // retained raw invocation facts and actual Work remain untouched.
            attempt.GetType().GetField("Emergency", flags)!.SetValue(attempt, BenchEmergencyState.Terminal);
        }
        var launcher = actualCall ? null : new LateAdapterLauncher(thread => { CorruptReceiptPublication(); throw rejection; });
        owner = new(new Adapter(() =>
        {
            _ = Interlocked.Increment(ref calls); CorruptReceiptPublication();
            if (bookkeepingFault)
            {
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var attempt = typeof(BenchSafetyCoordinator).GetField("_stopping", flags)!.GetValue(owner)!;
                var operation = (BenchOwnedOperation)attempt.GetType().GetField("AdapterWork", flags)!.GetValue(attempt)!;
                typeof(BenchOwnedOperation).GetField("_actualReturned", flags)!.SetValue(operation, true);
            }
        }), launcher);
        using (owner)
        {
            var request = owner.RequestExitStop(); var action = await request.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(actualCall ? 1 : 0, calls); Assert.Null(action.CallbackFailure); Assert.NotNull(action.ObservationFailure);
            Assert.Equal(actualCall ? SafetyAttemptStatus.Unverified : SafetyAttemptStatus.NotAttempted, action.Status);
            Assert.Equal(actualCall ? BenchEmergencyOutcome.Invoked : BenchEmergencyOutcome.DispatchNotEntered, action.Outcome);
            if (!actualCall) Assert.Same(rejection, action.DispatchFailure);
            else Assert.Null(action.DispatchFailure);
            Assert.Same(action.ObservationFailure, request.Observation.AdapterObserverFailure);
            Assert.Equal(BenchEmergencyState.Terminal, request.Observation.Emergency);
            var snapshot = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BenchOwnershipSettlement.Unresolved, snapshot.Ownership);
            Assert.Same(action.ObservationFailure, snapshot.AdapterFacts.ObserverFailure);
            Assert.Equal(actualCall, snapshot.AdapterFacts.InvocationEntered); Assert.Equal(actualCall, snapshot.AdapterFacts.InvocationReturned);
            Assert.True(snapshot.AdapterFacts.WorkJoined);
            _ = await Assert.ThrowsAsync<BenchOwnershipSettlementException>(async () => { _ = await request.DrainCompletion; });
            Assert.Equal(SafetyStopDisposition.RefusedQuarantined, owner.RequestStop().Disposition);
        }
    }


    [Fact]
    public async Task Terminal_adapter_uncertainty_is_quarantined_while_actual_map_release_is_still_held()
    {
        var entered = Signal(); var finish = Signal(); var calls = 0; BenchSafetyCoordinator? owner = null;
        owner = new(new Adapter(() =>
        {
            _ = Interlocked.Increment(ref calls); entered.SetResult(); finish.Task.GetAwaiter().GetResult();
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var attempt = typeof(BenchSafetyCoordinator).GetField("_stopping", flags)!.GetValue(owner)!;
            attempt.GetType().GetField("Emergency", flags)!.SetValue(attempt, BenchEmergencyState.Terminal);
        }));
        using (owner)
        using (var export = GetWriter(owner).RetainLifetime())
        {
            var request = owner.RequestExitStop();
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(SpinWait.SpinUntil(() => request.Map.Current.State == BenchMapRetirementState.Pending, TimeSpan.FromSeconds(5)));
                finish.SetResult();
                var action = await request.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(BenchEmergencyOutcome.Invoked, action.Outcome); Assert.NotNull(action.ObservationFailure); Assert.Null(action.DispatchFailure);
                var snapshot = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(BenchOwnershipSettlement.Unresolved, snapshot.Ownership);
                Assert.Equal(BenchMapRetirementState.Pending, snapshot.MapAtSettlement.State);
                Assert.False(request.Map.Completion.IsCompleted); Assert.True(snapshot.AdapterFacts.WorkJoined);
                Assert.Equal(SafetyStopDisposition.RefusedQuarantined, owner.RequestStop().Disposition); Assert.Equal(1, calls);
                export.Dispose(); var map = await request.Map.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(map.Page!.Value.WrapperDisposalsCompleted); Assert.Equal(BenchMapRetirementState.Pending, snapshot.MapAtSettlement.State);
            }
            finally { _ = finish.TrySetResult(); }
        }
    }
    [Fact]
    public async Task Raw_adapter_invocation_snapshots_never_publish_a_return_without_entry_or_a_pending_result()
    {
        var key = new object(); var failure = new IOException("actual result");
        for (var iteration = 0; iteration < 64; iteration++)
        {
            var observation = new BenchSafetyObservation(key);
            var actor = Task.Run(() =>
            {
                observation.RecordInvocationEntered(key); _ = Thread.Yield(); observation.RecordInvocationReturn(key, failure);
            });
            do
            {
                var fact = observation.Invocation;
                Assert.True(!fact.Returned || fact.Entered);
                if (!fact.Returned) Assert.Null(fact.Failure);
                else Assert.Same(failure, fact.Failure);
            } while (!actor.IsCompleted);
            await actor.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new BenchInvocationFact(true, true, failure), observation.Invocation);
        }
    }

    private sealed class Adapter(Action callback) : ISafetyController
    {
        public bool IsArmed => true;
        public string StatusText => "synthetic callback";
        public IReadOnlyList<string> Channels => [];
        public void SafeIdle() => callback();
    }

    private sealed class ParticipantLauncher(Action<Thread> start, Exception? prepareFailure = null,
        Action? beforeRegistration = null, Action? beforeObserverEntry = null) : IBenchOwnedThreadLauncher
    {
        public void Prepare(BenchOwnedWorkKind kind)
        { if (kind == BenchOwnedWorkKind.Participant && prepareFailure is not null) throw prepareFailure; }
        public void BeforeObserverRegistration(BenchOwnedWorkKind kind) { if (kind == BenchOwnedWorkKind.Participant) beforeRegistration?.Invoke(); }
        public void BeforeObserverEntry(BenchOwnedWorkKind kind) { if (kind == BenchOwnedWorkKind.Participant) beforeObserverEntry?.Invoke(); }
        public void Start(BenchOwnedWorkKind kind, Thread thread)
        { if (kind == BenchOwnedWorkKind.Participant) start(thread); else thread.UnsafeStart(); }
    }
    private static BenchOwnedOperation[] ActualParticipantWorks(BenchSafetyCoordinator owner)
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var attempt = typeof(BenchSafetyCoordinator).GetField("_stopping", flags)!.GetValue(owner)!;
        return (BenchOwnedOperation[])attempt.GetType().GetField("StopWorks", flags)!.GetValue(attempt)!;
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Actual_participant_rejection_has_zero_stop_entry_and_retains_its_cause_without_blocking_adapter(bool preparing)
    {
        var failure = new IOException("participant handoff"); var stops = 0; var releases = 0; var adapterCalls = 0;
        var launcher = new ParticipantLauncher(_ => throw failure, preparing ? failure : null);
        using var owner = new BenchSafetyCoordinator(new Adapter(() => Interlocked.Increment(ref adapterCalls)), launcher);
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        { _ = Interlocked.Increment(ref stops); return context.Initiated; }, () => { _ = Interlocked.Increment(ref releases); return ValueTask.CompletedTask; }));
        lease!.Dispose(); var request = owner.RequestStop();
        var stop = Assert.Single(await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(BenchStopDispatch.SchedulingFailed, stop.Dispatch); Assert.Same(failure, stop.Failure);
        var work = await participant.Observation.StopWork!.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchOwnedHandoffState.Rejected, work.Handoff); Assert.False(work.ActualEntered);
        Assert.Equal(BenchEmergencyOutcome.Invoked, (await request.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        Assert.Empty(await participant.Observation.Controls.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, stops); Assert.Equal(0, releases); Assert.Equal(1, adapterCalls);
        // Rejected stop dispatch supplies no positive resource-retirement fact.
        participant.MarkRetired(); Assert.Null((await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
        Assert.True((await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).AdmissionReopened);
        Assert.Equal(1, releases); Assert.Equal(0, stops);
    }
    [Fact]
    public async Task Claimed_target_release_joins_the_actual_participant_supervisor_after_stop_and_controls_publish()
    {
        var tail = Signal(); var stops = 0; var releases = 0; BenchSafetyCoordinator? owner = null;
        var launcher = new ParticipantLauncher(thread =>
        {
            var work = Assert.Single(ActualParticipantWorks(owner!));
            var field = typeof(BenchOwnedOperation).GetField("_body", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var original = (Func<BenchOwnedOperation, Task>)field.GetValue(work)!;
            // Hold the real role's supervisor with a private fixture tail. The
            // actual coordinator body still enters on its exact owned boundary.
            field.SetValue(work, (Func<BenchOwnedOperation, Task>)(operation => Task.WhenAll(original(operation), tail.Task)));
            thread.UnsafeStart();
        });
        owner = new(new NoOpSafetyController(), launcher);
        using (owner)
        {
            Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
            var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
            { _ = Interlocked.Increment(ref stops); return context.Initiated; }, () => { _ = Interlocked.Increment(ref releases); return ValueTask.CompletedTask; }));
            lease!.Dispose(); var request = owner.RequestStop();
            try
            {
                _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Empty(await participant.Observation.Controls.WaitAsync(TimeSpan.FromSeconds(5)));
                participant.MarkRetired(); Assert.Equal(1, stops); Assert.Equal(0, releases);
                Assert.False(participant.Observation.StopWork!.Completion.IsCompleted); Assert.False(participant.Observation.Release.IsCompleted);
                tail.SetResult(); _ = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(participant.Observation.StopWork.Completion.IsCompleted); Assert.Equal(1, releases);
            }
            finally { _ = tail.TrySetResult(); }
        }
    }
    [Fact]
    public async Task Participant_raw_failure_and_started_control_survive_private_return_bookkeeping_failure_without_reentry()
    {
        var actual = new IOException("actual target stop"); var controlFailure = new IOException("actual control");
        var held = Signal(); var entered = Signal(); var calls = 0; var releases = 0;
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        {
            _ = Interlocked.Increment(ref calls);
            context.ReserveAll([BenchControlKind.AbortRequest])[0].Start(async () => { entered.SetResult(); await held.Task; throw controlFailure; });
            var work = Assert.Single(ActualParticipantWorks(owner));
            typeof(BenchOwnedOperation).GetField("_actualReturned", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(work, true);
            throw actual;
        }, () =>
        {
            var state = ActualSingleParticipantState(owner);
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            Assert.False(((BenchCallOrigin)state.GetType().GetField("StopObserverOrigin", flags)!.GetValue(state)!).Active);
            Assert.True((bool)state.GetType().GetField("StopRecoveryJoined", flags)!.GetValue(state)!);
            _ = Interlocked.Increment(ref releases); return ValueTask.CompletedTask;
        }));
        lease!.Dispose(); var request = owner.RequestStop();
        try
        {
            var stop = Assert.Single(await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(BenchStopDispatch.Invoked, stop.Dispatch); Assert.Same(actual, stop.Failure);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
            Assert.False(participant.Observation.Controls.IsCompleted); Assert.Equal(0, releases);
            held.SetResult(); var controls = await participant.Observation.Controls.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(controlFailure, Assert.Single(controls).Failure);
            var settled = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, calls); Assert.Equal(1, releases);
            var fact = Assert.Single(settled.ParticipantFacts); Assert.True(fact.StopWorkJoined);
            Assert.NotNull(fact.StopWork!.Value.SupervisorFailure); Assert.NotSame(actual, fact.StopWork.Value.SupervisorFailure);
            Assert.Same(actual, fact.Initiation!.Failure); Assert.Null(fact.StopObserverFailure);
            Assert.True(fact.StopInvocation.Returned); Assert.Same(actual, fact.StopInvocation.Failure);
        }
        finally { _ = held.TrySetResult(); }
    }

    private static object ActualSingleParticipantState(BenchSafetyCoordinator owner)
    {
        var roster = typeof(BenchSafetyCoordinator).GetField("_participants", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
        var values = (System.Collections.IEnumerable)roster.GetType().GetProperty("Values")!.GetValue(roster)!;
        return Assert.Single(values.Cast<object>());
    }
    [Fact]
    public async Task Missing_raw_stop_return_blocks_release_before_control_publication_even_with_positive_retirement()
    {
        var held = Signal(); var beforeRecovery = Signal(); var allowRecovery = Signal(); var releaseCalls = 0; BenchSafetyCoordinator? owner = null;
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var launcher = new ParticipantLauncher(thread =>
        {
            var work = Assert.Single(ActualParticipantWorks(owner!));
            var field = typeof(BenchOwnedOperation).GetField("_body", flags)!;
            var original = (Func<BenchOwnedOperation, Task>)field.GetValue(work)!;
            async Task LoseRawReturn(Task body)
            {
                try { await body; } catch (InvalidOperationException) { }
                var state = ActualSingleParticipantState(owner!);
                // Lose the raw private return fact after a bookkeeping fault,
                // before its supervisor observer reconstructs any initiation.
                var observation = (BenchParticipantObservation)state.GetType().GetField("Observation", flags)!.GetValue(state)!;
                typeof(BenchParticipantObservation).GetField("_stopReturned", flags)!.SetValue(observation, 0);
                beforeRecovery.SetResult(); await allowRecovery.Task;
            }
            field.SetValue(work, (Func<BenchOwnedOperation, Task>)(operation => LoseRawReturn(original(operation))));
            thread.UnsafeStart();
        });
        owner = new(new NoOpSafetyController(), launcher);
        using (owner)
        {
            Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
            var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
            {
                context.ReserveAll([BenchControlKind.Retirement])[0].Start(() => held.Task);
                typeof(BenchOwnedOperation).GetField("_actualReturned", flags)!.SetValue(Assert.Single(ActualParticipantWorks(owner)), true);
                return context.Initiated;
            }, () => { _ = Interlocked.Increment(ref releaseCalls); return ValueTask.CompletedTask; }));
            lease!.Dispose(); var request = owner.RequestShutdown();
            try
            {
                await beforeRecovery.Task.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired(); allowRecovery.SetResult();
                var stop = Assert.Single(await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(BenchStopDispatch.InvocationUnconfirmed, stop.Dispatch);
                var blocked = await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(BenchParticipantReleaseKind.BlockedByParticipant, blocked.Kind);
                var snapshot = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(BenchOwnershipSettlement.Unresolved, snapshot.Ownership);
                Assert.True(Assert.Single(snapshot.ParticipantFacts).ControlJoinPending); Assert.Equal(0, releaseCalls);
                Assert.False(participant.Observation.Controls.IsCompleted);
                held.SetResult(); _ = await participant.Observation.Controls.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(0, releaseCalls); Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _));
                _ = await Assert.ThrowsAsync<BenchOwnershipSettlementException>(async () => { _ = await request.DrainCompletion; });
            }
            finally { _ = held.TrySetResult(); _ = allowRecovery.TrySetResult(); }
        }
    }
    [Fact]
    public async Task Partial_stop_and_controls_observation_publication_is_idempotently_repaired_without_duplicate_counting()
    {
        var held = Signal(); var observationKey = new object();
        var observation = new BenchParticipantObservation(Guid.NewGuid(), observationKey);
        var stop = new BenchParticipantStop(observation.Id, BenchStopDispatch.SchedulingFailed, new IOException("known stop"), []);
        var controls = Array.AsReadOnly(Array.Empty<BenchControlOwnershipOutcome>());
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        // Simulate interruption between immutable observation storage and its
        // completion-source publication, without invoking any hardware code.
        typeof(BenchParticipantObservation).GetField("_currentStop", flags)!.SetValue(observation, stop);
        typeof(BenchParticipantObservation).GetField("_currentControls", flags)!.SetValue(observation, controls);
        Assert.False(observation.Initiation.IsCompleted); Assert.False(observation.Controls.IsCompleted);
        Assert.Same(stop, observation.PublishStop(observationKey, stop)); observation.PublishControls(observationKey, controls);
        Assert.Same(stop, await observation.Initiation); Assert.Same(controls, await observation.Controls);
        Assert.Same(stop, observation.PublishStop(observationKey, stop)); observation.PublishControls(observationKey, controls);
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        {
            context.ReserveAll([BenchControlKind.Retirement])[0].Start(() => held.Task);
            var state = ActualSingleParticipantState(owner);
            // A retained coordinator result must still publish and decrement its
            // attempt exactly once when the normal path resumes.
            var retainedObservation = (BenchParticipantObservation)state.GetType().GetField("Observation", flags)!.GetValue(state)!;
            state.GetType().GetField("Stop", flags)!.SetValue(state, new BenchParticipantStop(retainedObservation.Id,
                BenchStopDispatch.Invoked, null, retainedObservation.ReservedControls!));
            return context.Initiated;
        }));
        lease!.Dispose(); var request = owner.RequestStop();
        try
        {
            _ = Assert.Single(await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)));
            participant.MarkRetired(); held.SetResult();
            _ = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            var attempt = typeof(BenchSafetyCoordinator).GetField("_stopping", flags)!.GetValue(owner);
            Assert.Null(attempt); // no duplicate decrement can strand the drain
        }
        finally { _ = held.TrySetResult(); }
    }

    [Fact]
    public async Task Pre_registration_abort_has_no_observer_or_target_entry_and_reaches_settlement_after_positive_retirement()
    {
        var failure = new IOException("before observer registration"); var calls = 0; var releases = 0;
        var launcher = new ParticipantLauncher(thread => thread.UnsafeStart(), beforeRegistration: () => throw failure);
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), launcher);
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        { _ = Interlocked.Increment(ref calls); return context.Initiated; }, () => { _ = Interlocked.Increment(ref releases); return ValueTask.CompletedTask; }));
        lease!.Dispose(); var request = owner.RequestStop();
        var stop = Assert.Single(await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(failure, stop.Failure); Assert.Equal(BenchStopDispatch.SchedulingFailed, stop.Dispatch);
        var state = ActualSingleParticipantState(owner); var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        Assert.Null(state.GetType().GetField("StopObserver", flags)!.GetValue(state));
        Assert.Equal(BenchOwnedHandoffState.NotStarted, participant.Observation.StopWork!.Current.Handoff);
        participant.MarkRetired(); var settled = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Assert.Single(settled.ParticipantFacts).StopRecoveryJoined); Assert.Equal(0, calls); Assert.Equal(1, releases);
    }
    [Fact]
    public async Task Claimed_worker_with_rejected_actual_entry_has_explicit_zero_entry_and_can_release_after_positive_retirement()
    {
        var calls = 0; var releases = 0; BenchSafetyCoordinator? owner = null;
        var launcher = new ParticipantLauncher(thread =>
        {
            var work = Assert.Single(ActualParticipantWorks(owner!)); var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var field = typeof(BenchOwnedOperation).GetField("_body", flags)!;
            var original = (Func<BenchOwnedOperation, Task>)field.GetValue(work)!;
            field.SetValue(work, (Func<BenchOwnedOperation, Task>)(operation =>
            { using var publication = BenchCallOrigin.EnterPublication(); return original(operation); }));
            thread.UnsafeStart();
        });
        owner = new(new NoOpSafetyController(), launcher);
        using (owner)
        {
            Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
            var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
            { _ = Interlocked.Increment(ref calls); return context.Initiated; }, () => { _ = Interlocked.Increment(ref releases); return ValueTask.CompletedTask; }));
            lease!.Dispose(); var request = owner.RequestStop();
            var stop = Assert.Single(await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(BenchStopDispatch.SchedulingFailed, stop.Dispatch); _ = Assert.IsType<InvalidOperationException>(stop.Failure);
            var work = await participant.Observation.StopWork!.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BenchOwnedHandoffState.WorkerOwned, work.Handoff); Assert.False(work.ActualEntered);
            participant.MarkRetired(); var settled = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BenchOwnershipSettlement.Drained, settled.Ownership); Assert.Equal(0, calls); Assert.Equal(1, releases);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Observer_phase_failure_keeps_held_actual_controls_owned_and_terminalizes_unavailable_projection(bool loseProjectionRoster)
    {
        var held = Signal(); var entry = Signal(); var observerFailure = new IOException("observer scope setup");
        var actualFailure = new IOException("actual target"); var releases = 0; BenchSafetyCoordinator? owner = null;
        BenchStopContext.BenchControlSlot? actualSlot = null, unusedSlot = null;
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var launcher = new ParticipantLauncher(thread => thread.UnsafeStart(), beforeObserverEntry: () =>
        {
            if (loseProjectionRoster)
            {
                var state = ActualSingleParticipantState(owner!);
                var context = (BenchStopContext)state.GetType().GetField("Context", flags)!.GetValue(state)!;
                // Private projection-state loss only. The independently owned
                // real control slot/work/returned task remain retained below.
                typeof(BenchStopContext).GetField("_slots", flags)!.SetValue(context, null);
            }
            throw observerFailure;
        });
        owner = new(new NoOpSafetyController(), launcher);
        using (owner)
        {
            Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
            var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
            {
                var slots = context.ReserveAll([BenchControlKind.Retirement, BenchControlKind.Watchdog]);
                actualSlot = slots[0]; unusedSlot = slots[1];
                actualSlot.Start(() => { entry.SetResult(); return held.Task; });
                typeof(BenchOwnedOperation).GetField("_actualReturned", flags)!.SetValue(Assert.Single(ActualParticipantWorks(owner)), true);
                throw actualFailure;
            }, () => { _ = Interlocked.Increment(ref releases); return ValueTask.CompletedTask; }));
            lease!.Dispose(); var request = owner.RequestShutdown();
            try
            {
                await entry.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (loseProjectionRoster)
                {
                    var error = await Assert.ThrowsAsync<BenchParticipantObservationUnavailableException>(async () => { _ = await participant.Observation.Initiation.WaitAsync(TimeSpan.FromSeconds(5)); });
                    Assert.Equal("initiation", error.Phase);
                    _ = await Assert.ThrowsAsync<BenchParticipantObservationUnavailableException>(async () => { _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); });
                    var controlError = await Assert.ThrowsAsync<BenchParticipantObservationUnavailableException>(async () => { _ = await participant.Observation.Controls.WaitAsync(TimeSpan.FromSeconds(5)); });
                    Assert.Equal("controls", controlError.Phase);
                }
                else
                {
                    var stop = Assert.Single(await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5))); Assert.Same(actualFailure, stop.Failure);
                    Assert.False(participant.Observation.Controls.IsCompleted);
                }
                Assert.True(participant.Observation.StopInvocation.Returned); Assert.Same(actualFailure, participant.Observation.StopInvocation.Failure);
                Assert.Same(observerFailure, participant.Observation.StopObserverFailure);
                Assert.NotSame(observerFailure, participant.Observation.StopWork!.Current.SupervisorFailure);
                participant.MarkRetired(); var snapshot = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(BenchOwnershipSettlement.Unresolved, snapshot.Ownership); Assert.Equal(0, releases);
                Assert.False(actualSlot!.Observation.Work.Completion.IsCompleted);
                held.SetResult(); var actualWork = await actualSlot.Observation.Work.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(actualWork.ActualTaskPending); Assert.Null(actualWork.ActualTaskFailure);
                var actualOwnership = await actualSlot.Observation.Ownership.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(actualOwnership.OwnershipUnresolved); Assert.True(actualOwnership.Started); Assert.Null(actualOwnership.Failure);
                var noStart = await unusedSlot!.Observation.Completion.WaitAsync(TimeSpan.FromSeconds(5)); Assert.True(noStart.NoStart);
                var unusedWork = await unusedSlot.Observation.Work.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(BenchOwnedHandoffState.NotStarted, unusedWork.Handoff);
                Assert.True((await unusedSlot.Observation.Ownership.WaitAsync(TimeSpan.FromSeconds(5))).NoStart);
                if (!loseProjectionRoster) Assert.Equal(2, (await participant.Observation.Controls.WaitAsync(TimeSpan.FromSeconds(5))).Count);
                Assert.Equal(0, releases);
            }
            finally { _ = held.TrySetResult(); }
        }
    }

    [Fact]
    public async Task Rejected_participant_and_failed_observer_keep_the_original_dispatch_and_observer_causes_separate()
    {
        var dispatchFailure = new IOException("original dispatch"); var observerFailure = new IOException("observer entry");
        var calls = 0;
        var launcher = new ParticipantLauncher(_ => throw dispatchFailure, beforeObserverEntry: () => throw observerFailure);
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), launcher);
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        { _ = Interlocked.Increment(ref calls); return context.Initiated; }));
        lease!.Dispose(); var request = owner.RequestShutdown();
        var stop = Assert.Single(await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(BenchStopDispatch.SchedulingFailed, stop.Dispatch); Assert.Same(dispatchFailure, stop.Failure);
        Assert.Same(observerFailure, participant.Observation.StopObserverFailure);
        Assert.Same(dispatchFailure, participant.Observation.StopWork!.Current.LauncherFailure);
        Assert.Equal(0, calls); Assert.Empty(await participant.Observation.Controls.WaitAsync(TimeSpan.FromSeconds(5)));
        participant.MarkRetired(); Assert.Equal(BenchOwnershipSettlement.Unresolved, (await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Ownership);
        Assert.Equal(BenchParticipantReleaseKind.BlockedByParticipant, (await participant.Observation.Release).Kind);
    }
    private sealed class SelectiveControlLauncher(Exception failure) : IBenchOwnedThreadLauncher
    {
        private int _controls;
        public void Prepare(BenchOwnedWorkKind kind) { }
        public void Start(BenchOwnedWorkKind kind, Thread thread)
        { if (kind == BenchOwnedWorkKind.Control && Interlocked.Increment(ref _controls) == 1) throw failure; thread.UnsafeStart(); }
    }
    [Fact]
    public async Task Actual_coordinator_controls_use_the_same_dispatcher_and_one_rejection_does_not_block_a_sibling()
    {
        var rejection = new IOException("one control dispatch"); var rejectedCalls = 0; var siblingCalls = 0;
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), new SelectiveControlLauncher(rejection));
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        {
            var slots = context.ReserveAll([BenchControlKind.AbortRequest, BenchControlKind.Watchdog]);
            slots[0].Start(() => { _ = Interlocked.Increment(ref rejectedCalls); return Task.CompletedTask; });
            slots[1].Start(() => { _ = Interlocked.Increment(ref siblingCalls); return Task.CompletedTask; }); return context.Initiated;
        }));
        lease!.Dispose(); var request = owner.RequestStop();
        _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        var controls = await participant.Observation.Controls.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(2, controls.Count);
        Assert.False(controls[0].Started); Assert.False(controls[0].NoStart); Assert.Same(rejection, controls[0].Failure);
        Assert.True(controls[1].Started); Assert.Null(controls[1].Failure); Assert.Equal(0, rejectedCalls); Assert.Equal(1, siblingCalls);
        participant.MarkRetired(); _ = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class ControlPhaseLauncher(Action? afterUnused = null, Action? beforeExit = null) : IBenchOwnedThreadLauncher
    {
        public void Prepare(BenchOwnedWorkKind kind) { }
        public void Start(BenchOwnedWorkKind kind, Thread thread) => thread.UnsafeStart();
        public void AfterUnusedWorkClosed(BenchOwnedWorkKind kind) { if (kind == BenchOwnedWorkKind.Control) afterUnused?.Invoke(); }
        public void BeforeObserverExit(BenchOwnedWorkKind kind) { if (kind == BenchOwnedWorkKind.Control) beforeExit?.Invoke(); }
    }
    [Fact]
    public async Task Unused_control_publishes_the_canonical_actual_receipt_before_its_observer_is_allowed_to_finish()
    {
        BenchStopContext.BenchControlSlot? slot = null; var observed = 0;
        var launcher = new ControlPhaseLauncher(afterUnused: () =>
        {
            // Force the observer to finish before the freeze caller proceeds
            // beyond Work closure. It must find the original canonical receipt.
            Assert.True(SpinWait.SpinUntil(() => slot!.Observation.Ownership.IsCompleted, TimeSpan.FromSeconds(5)));
            var canonical = typeof(BenchStopContext.BenchControlSlot).GetField("_noStartOutcome", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(slot);
            Assert.Same(canonical, slot!.Observation.Current); _ = Interlocked.Increment(ref observed);
        });
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), launcher);
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        { slot = context.ReserveAll([BenchControlKind.Watchdog])[0]; return context.Initiated; }));
        lease!.Dispose(); var request = owner.RequestStop();
        Assert.Null(Assert.Single(await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
        Assert.True(Assert.Single(await participant.Observation.Controls.WaitAsync(TimeSpan.FromSeconds(5))).NoStart);
        participant.MarkRetired(); _ = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, observed); Assert.Null(participant.Observation.StopWork!.Current.SupervisorFailure);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Final_control_ownership_waits_for_held_observer_exit_and_retains_finalization_failure(bool failExit)
    {
        var exitEntered = Signal(); using var allowExit = new ManualResetEventSlim(); var releases = 0;
        var failure = new IOException("control observer finalization"); BenchStopContext.BenchControlSlot? slot = null;
        var launcher = new ControlPhaseLauncher(beforeExit: () =>
        {
            exitEntered.SetResult(); Assert.True(allowExit.Wait(TimeSpan.FromSeconds(5)));
            if (failExit) throw failure;
        });
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), launcher);
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        {
            slot = context.ReserveAll([BenchControlKind.AbortRequest])[0]; slot.Start(() => Task.CompletedTask); return context.Initiated;
        }, () => { _ = Interlocked.Increment(ref releases); return ValueTask.CompletedTask; }));
        lease!.Dispose(); var request = owner.RequestStop();
        try
        {
            _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); await exitEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            participant.MarkRetired(); Assert.True(slot!.Observation.Work.Completion.IsCompleted);
            Assert.False(slot.Observation.Ownership.IsCompleted); Assert.Null(slot.Observation.CurrentOwnership); Assert.Equal(0, releases);
            allowExit.Set(); var outcome = await slot.Observation.Ownership.WaitAsync(TimeSpan.FromSeconds(5));
            var origin = (BenchCallOrigin)typeof(BenchStopContext.BenchControlSlot).GetField("_observerOrigin", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(slot)!;
            Assert.False(origin.Active); Assert.Null(outcome.Failure); Assert.Null(outcome.ObservationFailure);
            if (failExit)
            {
                Assert.True(outcome.OwnershipUnresolved); Assert.Same(failure, outcome.FinalizationFailure);
                Assert.Equal(BenchParticipantReleaseKind.BlockedByControl, (await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Kind);
                Assert.Equal(BenchOwnedHandoffState.NotStarted, (await participant.Observation.ReleaseWork.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Handoff);
                Assert.Equal(BenchOwnershipSettlement.Unresolved, (await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Ownership);
                Assert.Equal(0, releases);
            }
            else
            {
                Assert.False(outcome.OwnershipUnresolved); Assert.Null(outcome.FinalizationFailure);
                _ = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(1, releases);
            }
        }
        finally { allowExit.Set(); }
    }

    [Fact]
    public async Task A_late_control_notification_error_faults_aggregate_supervision_and_cannot_publish_successful_bench_drain()
    {
        var notificationFailure = new IOException("late control notification"); var releases = 0;
        BenchStopContext.BenchControlSlot? slot = null;
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        {
            var field = typeof(BenchStopContext).GetField("_ownershipPublished", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var original = (Action<BenchControlOwnershipOutcome>)field.GetValue(context)!;
            field.SetValue(context, (Action<BenchControlOwnershipOutcome>)(outcome => { original(outcome); throw notificationFailure; }));
            slot = context.ReserveAll([BenchControlKind.AbortRequest])[0]; slot.Start(() => Task.CompletedTask); return context.Initiated;
        }, () => { _ = Interlocked.Increment(ref releases); return ValueTask.CompletedTask; }));
        lease!.Dispose(); var request = owner.RequestShutdown();
        _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        var actualOwnership = await slot!.Observation.Ownership.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(actualOwnership.OwnershipUnresolved); Assert.Null(actualOwnership.Failure);
        var blocked = await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchParticipantReleaseKind.BlockedByParticipant, blocked.Kind); Assert.Equal(0, releases);
        var snapshot = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchOwnershipSettlement.Unresolved, snapshot.Ownership); Assert.Same(notificationFailure, slot.Observation.NotificationFailure);
        Assert.Same(notificationFailure, Assert.Single(Assert.Single(snapshot.ParticipantFacts).Controls!).NotificationFailure);
        _ = await Assert.ThrowsAsync<BenchParticipantObservationUnavailableException>(async () => { _ = await participant.Observation.Controls.WaitAsync(TimeSpan.FromSeconds(5)); });
        _ = await Assert.ThrowsAsync<BenchOwnershipSettlementException>(async () => { _ = await request.DrainCompletion; });
        participant.MarkRetired(); Assert.Equal(0, releases);
    }

    [Fact]
    public async Task Early_control_quarantine_keeps_pending_target_initiation_explicit_and_old_snapshot_immutable()
    {
        var heldControl = Signal(); var entered = Signal(); using var allowTargetReturn = new ManualResetEventSlim();
        BenchStopContext.BenchControlSlot? slot = null; var releases = 0;
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), new Target(context =>
        {
            slot = context.ReserveAll([BenchControlKind.AbortRequest])[0]; slot.Start(() => heldControl.Task);
            entered.SetResult(); Assert.True(allowTargetReturn.Wait(TimeSpan.FromSeconds(5))); return context.Initiated;
        }, () => { _ = Interlocked.Increment(ref releases); return ValueTask.CompletedTask; }));
        lease!.Dispose(); var request = owner.RequestShutdown();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var work = (BenchOwnedOperation)typeof(BenchStopContext.BenchControlSlot).GetField("_work", flags)!.GetValue(slot)!;
            Assert.True(SpinWait.SpinUntil(() => work.Current.ActualReturned, TimeSpan.FromSeconds(5)));
            typeof(BenchOwnedOperation).GetField("_actualReturned", flags)!.SetValue(work, false); heldControl.SetResult();
            var frozen = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BenchOwnershipSettlement.Unresolved, frozen.Ownership); Assert.Empty(frozen.Stops);
            var facts = Assert.Single(frozen.ParticipantFacts); Assert.Null(facts.Initiation); Assert.False(request.StopCompletion.IsCompleted);
            Assert.Equal(BenchParticipantReleaseKind.BlockedByControl, Assert.Single(frozen.Releases).Kind);
            Assert.Equal(BenchOwnedHandoffState.NotStarted, participant.Observation.ReleaseWork.Current.Handoff); Assert.Equal(0, releases);
            allowTargetReturn.Set(); _ = Assert.Single(await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)));
            _ = await participant.Observation.Controls.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(frozen.Stops); Assert.Null(facts.Initiation); Assert.NotNull(participant.Observation.CurrentStop);
            participant.MarkRetired(); Assert.Equal(0, releases);
        }
        finally { _ = heldControl.TrySetResult(); allowTargetReturn.Set(); }
    }

}
