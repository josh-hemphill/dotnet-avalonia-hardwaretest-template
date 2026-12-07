using System.Reflection;
using HardwareTest.Core.Crash;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Hardware.Safety;
using Xunit;

namespace HardwareTest.Tests.Hardware.Safety;

public sealed class BenchSafetyServiceTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class Adapter(Action action) : ISafetyController
    {
        public bool IsArmed => throw new InvalidOperationException("No diagnostic adapter getters");
        public string StatusText => throw new InvalidOperationException("No diagnostic adapter getters");
        public IReadOnlyList<string> Channels => throw new InvalidOperationException("No diagnostic adapter getters");
        public void SafeIdle() => action();
    }
    private sealed class Target(Func<BenchStopContext, BenchStopInitiation> stop, Func<BenchTargetRelease>? release = null) : IBenchStopTarget
    {
        public BenchStopInitiation RequestStop(BenchStopContext context) => stop(context);
        public BenchTargetRelease ReleaseResources() => release?.Invoke() ?? BenchTargetRelease.Completed;
    }
    private sealed class HostileException(object capability, Exception? inner = null) : Exception("private", inner)
    {
        public object Capability { get; } = capability;
        public override string Message => throw new InvalidOperationException("Message was invoked");
        public override string ToString() => throw new InvalidOperationException("ToString was invoked");
        public override bool Equals(object? obj) => throw new InvalidOperationException("Equals was invoked");
        public override int GetHashCode() => throw new InvalidOperationException("GetHashCode was invoked");
    }

    [Fact]
    public void Null_adapter_is_invalid_without_implicit_commissioning()
        => Assert.Throws<ArgumentNullException>(() => new BenchSafetyService(null!));

    [Fact]
    public async Task Noop_and_logical_shutdown_are_distinct_and_all_explicit_postseal_requests_refuse()
    {
        using var noAdapter = new BenchSafetyService(new NoOpSafetyController());
        var emergency = noAdapter.RequestStop(); Assert.Equal(SafetyStopDisposition.NoAdapter, emergency.Disposition);
        Assert.Equal(BenchEmergencyOutcome.NoAdapter, (await emergency.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        Assert.True((await emergency.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).AdmissionReopened);
        var shutdown = noAdapter.BeginShutdown();
        var closed = await shutdown.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchOwnershipSettlement.Drained, closed.Ownership); Assert.False(closed.AdmissionReopened);
        Assert.Equal(BenchEmergencyState.NeverRequested, closed.EmergencyStateAtSettlement);
        Assert.Equal(BenchEmergencyOutcome.NeverRequested, (await shutdown.AdapterCompletion).Outcome);
        _ = Assert.Throws<ObjectDisposedException>(noAdapter.RequestStop);
        _ = Assert.Throws<ObjectDisposedException>(noAdapter.RequestExitStop);
        _ = Assert.Throws<ObjectDisposedException>(noAdapter.BeginShutdown); noAdapter.Dispose(); noAdapter.Dispose();
    }

    [Fact]
    public async Task Held_adapter_coalesces_exact_views_and_cancelled_or_timed_out_wait_does_not_release_it()
    {
        var entered = Signal(); var finish = Signal(); var calls = 0;
        using var owner = new BenchSafetyService(new Adapter(() =>
        { _ = Interlocked.Increment(ref calls); entered.SetResult(); finish.Task.GetAwaiter().GetResult(); }));
        var first = owner.RequestStop(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var second = owner.RequestStop(); Assert.Equal(SafetyStopDisposition.Coalesced, second.Disposition);
            Assert.Equal(first.AttemptId, second.AttemptId); Assert.Equal(first.ActionId, second.ActionId);
            Assert.Same(first.AdapterCompletion, second.AdapterCompletion); Assert.Same(first.DrainCompletion, second.DrainCompletion);
            Assert.Same(first.SettlementCompletion, second.SettlementCompletion);
            using var stop = new CancellationTokenSource(); stop.Cancel();
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await first.AdapterCompletion.WaitAsync(stop.Token));
            _ = await Assert.ThrowsAsync<TimeoutException>(async () => await first.DrainCompletion.WaitAsync(TimeSpan.FromMilliseconds(1)));
            Assert.False(first.AdapterCompletion.IsCompleted); Assert.False(first.DrainCompletion.IsCompleted);
            Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _)); Assert.Equal(1, calls);
            var live = first.Diagnostics; Assert.True(live.AdapterFacts.Entered); Assert.False(live.AdapterFacts.Returned);
        }
        finally { _ = finish.TrySetResult(); }
        var result = await first.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5)); Assert.True(result.AdmissionReopened);
        Assert.Equal(SafetyAttemptStatus.Unverified, (await first.AdapterCompletion).Status); Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Combined_exit_never_reopens_and_dispose_in_accepted_adapter_callback_keeps_the_same_action()
    {
        var entered = Signal(); var finish = Signal(); BenchSafetyService? owner = null;
        owner = new(new Adapter(() =>
        {
            owner!.Dispose();
            _ = Assert.Throws<InvalidOperationException>(() => owner.BeginShutdown());
            _ = Assert.Throws<InvalidOperationException>(() => owner.RequestStop());
            entered.SetResult(); finish.Task.GetAwaiter().GetResult();
        }));
        using (owner)
        {
            var request = owner.RequestExitStop();
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.False(owner.TryEnter(BenchOperation.IdQuery, out _, out _));
                var repeat = owner.RequestExitStop(); Assert.Equal(request.ActionId, repeat.ActionId);
            }
            finally { _ = finish.TrySetResult(); }
            Assert.False((await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).AdmissionReopened);
            Assert.Equal(BenchEmergencyOutcome.Invoked, (await request.AdapterCompletion).Outcome);
        }
    }

    [Fact]
    public async Task Captured_public_awaiters_and_nested_wait_views_refuse_callback_joins_but_allow_status_polling()
    {
        using var completed = new BenchSafetyService(new NoOpSafetyController()); var prior = completed.RequestStop();
        _ = await prior.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        var adapter = prior.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5)).WaitAsync(CancellationToken.None).GetAwaiter();
        var drain = prior.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5)).WaitAsync(CancellationToken.None).GetAwaiter();
        var settlement = prior.SettlementCompletion.GetAwaiter();
        using var owner = new BenchSafetyService(new Adapter(() =>
        {
            Assert.True(adapter.IsCompleted); Assert.True(drain.IsCompleted); Assert.True(settlement.IsCompleted);
            _ = Assert.Throws<InvalidOperationException>(() => adapter.GetResult());
            _ = Assert.Throws<InvalidOperationException>(() => drain.GetResult());
            _ = Assert.Throws<InvalidOperationException>(() => settlement.GetResult());
            _ = Assert.Throws<InvalidOperationException>(() => adapter.OnCompleted(() => throw new InvalidOperationException("must not register")));
            _ = Assert.Throws<InvalidOperationException>(() => adapter.UnsafeOnCompleted(() => throw new InvalidOperationException("must not register")));
            _ = Assert.Throws<InvalidOperationException>(() => drain.OnCompleted(() => throw new InvalidOperationException("must not register")));
            _ = Assert.Throws<InvalidOperationException>(() => drain.UnsafeOnCompleted(() => throw new InvalidOperationException("must not register")));
            _ = Assert.Throws<InvalidOperationException>(() => prior.DrainCompletion.WaitAsync(CancellationToken.None));
            _ = Assert.Throws<InvalidOperationException>(() => prior.AdapterCompletion.GetAwaiter());
            Assert.False(completed.TryEnter(BenchOperation.Run, out _, out _));
        }));
        var request = owner.RequestStop(); var result = await request.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(result.Failures); Assert.True((await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).AdmissionReopened);
    }

    [Fact]
    public async Task Public_projection_keeps_hostile_errors_private_with_stable_reference_ids_and_aggregate_causes()
    {
        var capability = new object(); var one = new HostileException(capability); var two = new HostileException(capability);
        var primary = new AggregateException(one, two);
        using var owner = new BenchSafetyService(new Adapter(() => throw primary));
        var request = owner.RequestStop(); var adapter = await request.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        var settled = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        var live = request.Diagnostics;
        Assert.Equal(BenchEmergencyOutcome.Invoked, adapter.Outcome); Assert.Equal(SafetyAttemptStatus.Failed, adapter.Status);
        var error = Assert.Single(adapter.Failures).Error;
        Assert.Equal(2, error.Causes.Count); Assert.NotEqual(error.Causes[0].ErrorId, error.Causes[1].ErrorId);
        Assert.All(error.Causes, cause => Assert.Equal(typeof(HostileException).FullName, cause.TypeName));
        Assert.False(error.Truncated);
        Assert.Contains(live.Failures, failure => failure.Phase == "Adapter.Invocation" && failure.Error.ErrorId == error.ErrorId);
        Assert.Equal(error.ErrorId, Assert.Single(settled.AdapterResult!.Failures).Error.ErrorId);
        Assert.DoesNotContain(typeof(BenchError).GetProperties(), property => typeof(Exception).IsAssignableFrom(property.PropertyType));
        _ = Assert.Throws<NotSupportedException>(() => ((IList<BenchErrorCause>)error.Causes).Clear());
        Assert.True((await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).AdmissionReopened);
    }

    [Fact]
    public async Task Dormant_unresolved_settlement_stays_immutable_after_later_first_emergency_and_retains_pending_sibling()
    {
        var held = Signal(); var entered = Signal(); var failure = new HostileException(new object()); var calls = 0;
        using var owner = new BenchSafetyService(new Adapter(() => Interlocked.Increment(ref calls)));
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _)); var admission = Assert.IsType<BenchSafetyCoordinator.Lease>(lease);
        var failed = owner.Coordinator.RegisterParticipant(admission, new Target(context => context.Initiated,
            () => BenchTargetRelease.FromTask(Task.FromException(failure))));
        var slow = owner.Coordinator.RegisterParticipant(admission, new Target(context =>
        {
            context.ReserveAll([BenchControlKind.Retirement])[0].Start(async () => { entered.SetResult(); await held.Task; });
            return context.Initiated;
        }));
        lease!.Dispose(); var shutdown = owner.BeginShutdown(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        failed.MarkRetired(); slow.MarkRetired();
        try
        {
            var early = await shutdown.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BenchOwnershipSettlement.Unresolved, early.Ownership); Assert.Equal(BenchEmergencyState.Dormant, early.EmergencyStateAtSettlement);
            Assert.Null(early.AdapterResult); Assert.Equal(0, calls); Assert.False(shutdown.AdapterCompletion.IsCompleted);
            var pending = Assert.Single(early.Participants, participant => participant.Id == slow.Id);
            Assert.True(pending.ControlJoinPending); Assert.Equal(BenchObservationState.Pending, pending.ControlsState); Assert.True(pending.ReleasePending);
            Assert.Contains(early.Failures, item => item.OwnerId == failed.Id && item.Phase == "Release.Result");
            var fault = await Assert.ThrowsAsync<BenchOwnershipUnresolvedException>(async () => await shutdown.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Same(early, fault.Settlement); Assert.Null(fault.InnerException);
            var emergency = owner.RequestExitStop(); Assert.Equal(shutdown.AttemptId, emergency.AttemptId); Assert.Equal(shutdown.ActionId, emergency.ActionId);
            Assert.Equal(BenchEmergencyOutcome.Invoked, (await emergency.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
            Assert.Equal(1, calls); Assert.Equal(BenchEmergencyState.Dormant, early.EmergencyStateAtSettlement); Assert.Null(early.AdapterResult);
            Assert.True(Assert.Single(emergency.Diagnostics.Participants, participant => participant.Id == slow.Id).ReleasePending);
        }
        finally { _ = held.TrySetResult(); }
        Assert.Null((await slow.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
    }

    [Fact]
    public async Task Error_cause_width_and_depth_are_bounded_with_explicit_truncation()
    {
        Exception deep = new HostileException(new object());
        for (var depth = 0; depth < 20; depth++) deep = new Exception("private", deep);
        var wide = new AggregateException(Enumerable.Range(0, 50).Select(_ => new Exception("private")));
        using var owner = new BenchSafetyService(new Adapter(() => throw new AggregateException(deep, wide)));
        var request = owner.RequestStop(); var error = Assert.Single((await request.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Failures).Error;
        Assert.True(error.Truncated); Assert.InRange(error.Causes.Count, 1, 32);
        Assert.True((await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).AdmissionReopened);
    }

    private sealed class Launcher(Action<BenchOwnedWorkKind>? beforeEntry = null, Action? afterPage = null,
        BenchOwnedWorkKind? reject = null) : IBenchOwnedThreadLauncher
    {
        public void Prepare(BenchOwnedWorkKind kind) { }
        public void Start(BenchOwnedWorkKind kind, Thread thread)
        { if (reject == kind) throw new IOException("private scheduling rejection"); thread.UnsafeStart(); }
        public void BeforeObserverEntry(BenchOwnedWorkKind kind) => beforeEntry?.Invoke(kind);
        public void AfterPageRetirementRequest() => afterPage?.Invoke();
    }
    private static BenchEpochWriter Writer(BenchSafetyService owner)
        => (BenchEpochWriter)typeof(BenchSafetyCoordinator).GetField("_writer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner.Coordinator)!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Public_captured_joins_and_all_wait_layers_refuse_actual_release_teardown(bool suspend)
    {
        using var priorOwner = new BenchSafetyService(new NoOpSafetyController()); var prior = priorOwner.RequestStop();
        _ = await prior.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        var adapterView = prior.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5)).WaitAsync(CancellationToken.None);
        var drainView = prior.DrainCompletion.WaitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        var settlementView = prior.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5)).WaitAsync(CancellationToken.None);
        var adapter = adapterView.GetAwaiter(); var drain = drainView.GetAwaiter(); var settlement = settlementView.GetAwaiter();
        var releaseEntered = Signal(); var continueRelease = Signal(); var continuations = 0;
        async ValueTask Release()
        {
            releaseEntered.SetResult(); if (suspend) await continueRelease.Task.ConfigureAwait(false);
            Assert.True(adapter.IsCompleted); Assert.True(drain.IsCompleted);
            _ = Assert.Throws<InvalidOperationException>(adapter.GetResult);
            _ = Assert.Throws<InvalidOperationException>(drain.GetResult);
            _ = Assert.Throws<InvalidOperationException>(settlement.GetResult);
            _ = Assert.Throws<InvalidOperationException>(() => adapter.OnCompleted(() => Interlocked.Increment(ref continuations)));
            _ = Assert.Throws<InvalidOperationException>(() => adapter.UnsafeOnCompleted(() => Interlocked.Increment(ref continuations)));
            _ = Assert.Throws<InvalidOperationException>(() => drain.OnCompleted(() => Interlocked.Increment(ref continuations)));
            _ = Assert.Throws<InvalidOperationException>(() => drain.UnsafeOnCompleted(() => Interlocked.Increment(ref continuations)));
            _ = Assert.Throws<InvalidOperationException>(() => settlement.OnCompleted(() => Interlocked.Increment(ref continuations)));
            _ = Assert.Throws<InvalidOperationException>(() => settlement.UnsafeOnCompleted(() => Interlocked.Increment(ref continuations)));
            _ = Assert.Throws<InvalidOperationException>(() => adapterView.WaitAsync(TimeSpan.FromSeconds(5)));
            _ = Assert.Throws<InvalidOperationException>(() => adapterView.WaitAsync(CancellationToken.None));
            _ = Assert.Throws<InvalidOperationException>(() => drainView.WaitAsync(TimeSpan.FromSeconds(5)));
            _ = Assert.Throws<InvalidOperationException>(() => drainView.WaitAsync(CancellationToken.None));
            _ = Assert.Throws<InvalidOperationException>(() => settlementView.WaitAsync(TimeSpan.FromSeconds(5)));
            _ = Assert.Throws<InvalidOperationException>(() => settlementView.WaitAsync(CancellationToken.None));
            _ = Assert.Throws<InvalidOperationException>(priorOwner.RequestStop);
            Assert.False(priorOwner.TryEnter(BenchOperation.Run, out _, out _));
            Assert.Equal(BenchEmergencyOutcome.NoAdapter, prior.Diagnostics.AdapterResult!.Outcome);
            Assert.Equal(0, continuations);
        }
        using var owner = new BenchSafetyService(new NoOpSafetyController());
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.Coordinator.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease),
            new Target(context => context.Initiated, () => BenchTargetRelease.FromValueTask(Release())));
        lease!.Dispose(); participant.MarkRetired();
        try
        {
            await releaseEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (suspend)
            {
                Assert.True(SpinWait.SpinUntil(() => participant.Observation.ReleaseWork.Current is
                { ActualReturned: true, RawValueTaskRetained: true, RawResultReturned: false }, TimeSpan.FromSeconds(5)));
                Assert.False(participant.Observation.Release.IsCompleted);
            }
        }
        finally { _ = continueRelease.TrySetResult(); }
        Assert.Null((await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
        Assert.Equal(0, continuations);
    }

    [Fact]
    public async Task Dispose_from_an_ordinary_stop_adapter_permanently_closes_the_same_owner()
    {
        BenchSafetyService? owner = null; var entered = Signal(); var finish = Signal();
        owner = new(new Adapter(() => { owner!.Dispose(); entered.SetResult(); finish.Task.GetAwaiter().GetResult(); }));
        using (owner)
        {
            var stop = owner.RequestStop();
            try { await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _)); }
            finally { _ = finish.TrySetResult(); }
            var result = await stop.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(result.AdmissionReopened); Assert.Equal(BenchOwnershipSettlement.Drained, result.Ownership);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Live_terminal_adapter_projection_is_readable_without_join_in_callback(bool rejected)
    {
        using var priorOwner = rejected ? new BenchSafetyService(new Adapter(() => throw new InvalidOperationException("must not enter")),
            new Launcher(reject: BenchOwnedWorkKind.Adapter)) : new BenchSafetyService(new NoOpSafetyController());
        var prior = priorOwner.RequestStop(); _ = await prior.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        using var observer = new BenchSafetyService(new Adapter(() =>
        {
            var live = prior.Diagnostics;
            Assert.Equal(BenchEmergencyState.Terminal, live.Emergency);
            Assert.Equal(rejected ? BenchEmergencyOutcome.DispatchNotEntered : BenchEmergencyOutcome.NoAdapter, live.AdapterResult!.Outcome);
            Assert.Equal(prior.AttemptId, live.AdapterResult.AttemptId); Assert.Equal(prior.ActionId, live.AdapterResult.ActionId);
            _ = Assert.Throws<InvalidOperationException>(() => prior.AdapterCompletion.GetAwaiter());
        }));
        var stop = observer.RequestStop(); Assert.Empty((await stop.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Failures);
        _ = await stop.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Public_map_progress_distinguishes_actual_held_pin_from_frozen_unresolved_snapshot()
    {
        using var owner = new BenchSafetyService(new NoOpSafetyController(), new Launcher(afterPage: () => throw new IOException("after producer")));
        var pin = Writer(owner).RetainLifetime(); var stop = owner.BeginShutdown();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => stop.Diagnostics.Map.LiveStage == BenchPageReleaseStage.WaitingForPins, TimeSpan.FromSeconds(5)));
            var live = stop.Diagnostics;
            Assert.True(live.Map.PageRequested); Assert.False(live.Map.PinsDrained); Assert.True(live.Map.BorrowsDrained);
            Assert.False(live.Map.PageWork!.ActualEntered); Assert.All(live.Map.LiveResources, resource => Assert.False(resource.NativeEntered));
            var early = await stop.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BenchOwnershipSettlement.Unresolved, early.Ownership); Assert.Null(early.Map.PinsDrained);
            Assert.True(early.Map.PageProjectionPending); Assert.Contains(early.Failures, failure => failure.Phase == "Map.Close");
            pin.Dispose();
            Assert.True(SpinWait.SpinUntil(() => stop.Diagnostics.Map.Page is { OwnershipConfirmed: true }, TimeSpan.FromSeconds(5)));
            var later = stop.Diagnostics; Assert.True(later.Map.PinsDrained); Assert.True(later.Map.Page!.OwnershipConfirmed);
            Assert.Null(early.Map.Page); Assert.True(early.Map.PageProjectionPending);
        }
        finally { pin.Dispose(); }
    }

    [Fact]
    public async Task Public_unavailable_observation_lanes_preserve_held_control_and_pending_sibling_without_false_pending_aggregate()
    {
        var held = Signal(); var entered = Signal(); var siblingHeld = Signal(); var siblingEntered = Signal();
        BenchStopContext.BenchControlSlot? actual = null;
        using var owner = new BenchSafetyService(new NoOpSafetyController());
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _)); var admission = Assert.IsType<BenchSafetyCoordinator.Lease>(lease);
        var failed = owner.Coordinator.RegisterParticipant(admission, new Target(context =>
        {
            actual = context.ReserveAll([BenchControlKind.Retirement])[0]; actual.Start(() => { entered.SetResult(); return held.Task; });
            // Private fault: destroy only aggregate projection roster, leaving exact owned slot/work intact.
            typeof(BenchStopContext).GetField("_slots", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(context, null);
            throw new IOException("actual stop failure");
        }));
        var sibling = owner.Coordinator.RegisterParticipant(admission, new Target(context =>
        {
            context.ReserveAll([BenchControlKind.Retirement])[0].Start(() => { siblingEntered.SetResult(); return siblingHeld.Task; });
            return context.Initiated;
        }));
        lease!.Dispose(); var stop = owner.BeginShutdown();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); await siblingEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            _ = await Assert.ThrowsAsync<BenchParticipantObservationUnavailableException>(async () => await failed.Observation.Initiation.WaitAsync(TimeSpan.FromSeconds(5)));
            _ = await Assert.ThrowsAsync<BenchParticipantObservationUnavailableException>(async () => await failed.Observation.Controls.WaitAsync(TimeSpan.FromSeconds(5)));
            var live = stop.Diagnostics; var failedLive = Assert.Single(live.Participants, participant => participant.Id == failed.Id);
            Assert.Equal(BenchObservationState.Unavailable, failedLive.InitiationState); Assert.Equal(BenchObservationState.Unavailable, failedLive.ControlsState);
            Assert.Null(failedLive.ControlJoinPending); Assert.True(Assert.Single(failedLive.Controls).Work!.ActualTaskPending);
            Assert.Contains(live.Failures, failure => failure.OwnerId == failed.Id && failure.Phase == "Stop.Observation");
            Assert.Contains(live.Failures, failure => failure.OwnerId == failed.Id && failure.Phase == "Stop.ControlsObservation");
            Assert.Equal(BenchObservationState.Pending, Assert.Single(live.Participants, participant => participant.Id == sibling.Id).ControlsState);
            var early = await stop.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            var failedFrozen = Assert.Single(early.Participants, participant => participant.Id == failed.Id);
            // Root may publish its as-of quarantine before recovery faults the observation lanes.
            Assert.Equal(BenchObservationState.Pending, failedFrozen.ControlsState); Assert.True(failedFrozen.ControlJoinPending);
            _ = held.TrySetResult(); _ = await actual!.Observation.Ownership.WaitAsync(TimeSpan.FromSeconds(5));
            var later = Assert.Single(stop.Diagnostics.Participants, participant => participant.Id == failed.Id);
            Assert.Equal(BenchObservationState.Unavailable, later.ControlsState); Assert.Null(later.ControlJoinPending);
            Assert.False(Assert.Single(later.Controls).Work!.ActualTaskPending);
            Assert.Equal(BenchObservationState.Pending, Assert.Single(stop.Diagnostics.Participants, participant => participant.Id == sibling.Id).ControlsState);
            failed.MarkRetired(); sibling.MarkRetired();
        }
        finally { _ = held.TrySetResult(); _ = siblingHeld.TrySetResult(); }
        Assert.Null((await sibling.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
    }

}
