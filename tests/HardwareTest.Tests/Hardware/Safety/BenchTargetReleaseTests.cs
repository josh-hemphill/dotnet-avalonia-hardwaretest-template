using System.Reflection;
using System.Threading.Tasks.Sources;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Hardware.Safety;
using Xunit;

namespace HardwareTest.Tests.Hardware.Safety;

public sealed class BenchTargetReleaseTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class Target(Func<BenchTargetRelease> release) : IBenchStopTarget
    {
        public BenchStopInitiation RequestStop(BenchStopContext context) => context.Initiated;
        public BenchTargetRelease ReleaseResources() => release();
    }
    private static BenchSafetyCoordinator.Participant Register(BenchSafetyCoordinator owner, IBenchStopTarget target)
    {
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _));
        var participant = owner.RegisterParticipant(Assert.IsType<BenchSafetyCoordinator.Lease>(lease), target);
        lease!.Dispose(); return participant;
    }
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Release_requires_an_explicit_valid_value_and_never_retries_default_or_null_task(int form)
    {
        var calls = 0;
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        var participant = Register(owner, new Target(() =>
        {
            _ = Interlocked.Increment(ref calls);
            return form switch
            {
                0 => default,
                1 => BenchTargetRelease.FromTask(null!),
                2 => BenchTargetRelease.FromValueTask(default),
                _ => BenchTargetRelease.Completed
            };
        }));
        var request = owner.RequestStop(); _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
        var release = await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, calls); Assert.Null(release.DispatchFailure);
        Assert.True(participant.Observation.ReleaseWork.Completion.IsCompleted);
        if (form < 2)
        {
            Assert.NotNull(release.Failure); Assert.Equal(BenchParticipantReleaseKind.Unconfirmed, release.Kind);
            if (form == 1) _ = Assert.IsType<ArgumentNullException>(release.ActualFailure); else Assert.Null(release.ActualFailure);
            var snapshot = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(BenchOwnershipSettlement.Unresolved, snapshot.Ownership);
            Assert.Equal(SafetyStopDisposition.RefusedQuarantined, owner.RequestStop().Disposition); Assert.Equal(1, calls);
            _ = await Assert.ThrowsAsync<BenchOwnershipSettlementException>(async () => { _ = await request.DrainCompletion; });
        }
        else
        {
            Assert.Null(release.Failure); Assert.Equal(BenchParticipantReleaseKind.Returned, release.Kind);
            Assert.True((await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).AdmissionReopened);
        }
    }
    [Fact]
    public async Task Explicit_task_release_preserves_all_known_task_faults()
    {
        var first = new IOException("first native wrapper"); var second = new IOException("second native wrapper");
        var task = Task.WhenAll(Task.FromException(first), Task.FromException(second));
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        var participant = Register(owner, new Target(() => BenchTargetRelease.FromTask(task)));
        var request = owner.RequestStop(); _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
        var release = await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5));
        var all = Assert.IsType<AggregateException>(release.ActualFailure); Assert.Contains(first, all.InnerExceptions); Assert.Contains(second, all.InnerExceptions);
        Assert.Same(all, release.Failure); Assert.Null(release.DispatchFailure);
        var snapshot = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Assert.Single(snapshot.ParticipantFacts).ReleaseFacts.CompletionKnown);
        Assert.Equal(BenchOwnershipSettlement.Unresolved, snapshot.Ownership);
    }
    [Fact]
    public async Task Held_exact_returned_release_task_keeps_replacement_and_drain_fenced()
    {
        var entered = Signal(); var held = Signal(); var calls = 0;
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        var participant = Register(owner, new Target(() => { _ = Interlocked.Increment(ref calls); entered.SetResult(); return BenchTargetRelease.FromTask(held.Task); }));
        var request = owner.RequestShutdown(); _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.False(participant.Observation.Release.IsCompleted);
            Assert.False(participant.Observation.ReleaseWork.Completion.IsCompleted); Assert.False(request.DrainCompletion.IsCompleted);
            Assert.False(owner.TryEnter(BenchOperation.Run, out _, out _)); held.SetResult();
            Assert.Null((await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
            Assert.Equal(BenchOwnershipSettlement.Drained, (await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Ownership); Assert.Equal(1, calls);
        }
        finally { _ = held.TrySetResult(); }
    }
    private sealed class ReleaseLauncher(bool prepareFailure, Exception error) : IBenchOwnedThreadLauncher
    {
        private int _prepares, _starts;
        public void Prepare(BenchOwnedWorkKind kind)
        { if (kind == BenchOwnedWorkKind.TargetRelease && Interlocked.Increment(ref _prepares) == 1 && prepareFailure) throw error; }
        public void Start(BenchOwnedWorkKind kind, Thread thread)
        { if (kind == BenchOwnedWorkKind.TargetRelease && Interlocked.Increment(ref _starts) == 1 && !prepareFailure) throw error; thread.UnsafeStart(); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Release_rejection_has_zero_actual_entry_while_a_sibling_and_emergency_still_progress(bool preparing)
    {
        var error = new IOException("target release dispatch"); var failedCalls = 0; var siblingCalls = 0;
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), new ReleaseLauncher(preparing, error));
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _)); var admission = Assert.IsType<BenchSafetyCoordinator.Lease>(lease);
        var failed = owner.RegisterParticipant(admission, new Target(() => { _ = Interlocked.Increment(ref failedCalls); return BenchTargetRelease.Completed; }));
        var sibling = owner.RegisterParticipant(admission, new Target(() => { _ = Interlocked.Increment(ref siblingCalls); return BenchTargetRelease.Completed; }));
        lease!.Dispose(); var shutdown = owner.RequestShutdown(); _ = await shutdown.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        failed.MarkRetired(); var release = await failed.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchParticipantReleaseKind.DispatchNotEntered, release.Kind); Assert.Same(error, release.DispatchFailure); Assert.Null(release.ActualFailure);
        var work = await failed.Observation.ReleaseWork.Completion.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(BenchOwnedHandoffState.Rejected, work.Handoff); Assert.False(work.ActualEntered);
        Assert.Equal(0, failedCalls); var frozen = await shutdown.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BenchOwnershipSettlement.Unresolved, frozen.Ownership); Assert.Contains(frozen.ParticipantFacts, fact => fact.Id == sibling.Id && !fact.ResourceRetirementConfirmed);
        sibling.MarkRetired(); Assert.Null((await sibling.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure); Assert.Equal(1, siblingCalls);
        var emergency = owner.RequestStop(); Assert.Equal(BenchEmergencyOutcome.NoAdapter, (await emergency.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        Assert.Equal(0, failedCalls); Assert.Equal(SafetyStopDisposition.RefusedQuarantined, owner.RequestStop().Disposition);
    }
    private sealed class RawReleaseSource(BenchSafetyCoordinator other, Exception? registrationError, Exception? resultError = null) : IValueTaskSource
    {
        private Action<object?>? _continuation; private object? _state; private int _done;
        internal int Results; internal bool LiveDenied;
        internal readonly TaskCompletionSource Registered = Signal(), Consumed = Signal(), AllowDescendant = Signal();
        internal Task<bool>? Descendant;
        public ValueTaskSourceStatus GetStatus(short token)
        { Assert.True(BenchCallOrigin.DeniesNewAuthority); return Volatile.Read(ref _done) == 0 ? ValueTaskSourceStatus.Pending : ValueTaskSourceStatus.Succeeded; }
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            Assert.True(BenchCallOrigin.DeniesNewAuthority); _continuation = continuation; _state = state; Registered.SetResult();
            if (registrationError is not null) throw registrationError;
        }
        public void GetResult(short token)
        {
            _ = Interlocked.Increment(ref Results); LiveDenied = BenchCallOrigin.DeniesNewAuthority && BenchCallOrigin.DeniesWait;
            Assert.False(other.TryEnter(BenchOperation.Run, out _, out _)); _ = Assert.Throws<InvalidOperationException>(other.RequestStop);
            Descendant = Task.Run(async () => { await AllowDescendant.Task; return BenchCallOrigin.DeniesNewAuthority && !other.TryEnter(BenchOperation.Run, out _, out _); });
            Consumed.SetResult(); if (resultError is not null) throw resultError;
        }
        internal void Complete()
        {
            Volatile.Write(ref _done, 1);
            _ = ThreadPool.UnsafeQueueUserWorkItem(static action => action(), () => _continuation!(_state), false);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Raw_release_consumes_once_on_neutral_delivery_with_live_and_stale_descendants_denied(bool ambiguousRegistration)
    {
        var registration = ambiguousRegistration ? new IOException("attached then threw") : null;
        using var other = new BenchSafetyCoordinator(new NoOpSafetyController());
        var source = new RawReleaseSource(other, registration); var calls = 0;
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        var participant = Register(owner, new Target(() => { _ = Interlocked.Increment(ref calls); return BenchTargetRelease.FromValueTask(new ValueTask(source, 0)); }));
        var request = owner.RequestShutdown(); _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
        BenchStopReceipt? early = null;
        try
        {
            await source.Registered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (ambiguousRegistration)
            {
                var release = await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(BenchParticipantReleaseKind.Unconfirmed, release.Kind);
                Assert.Same(registration, release.ObservationFailure); Assert.Null(release.ActualFailure);
                early = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(BenchOwnershipSettlement.Unresolved, early.Ownership);
            }
            else
            {
                Assert.False(participant.Observation.Release.IsCompleted);
            }

            source.Complete(); await source.Consumed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (!ambiguousRegistration) Assert.Null((await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
            Assert.True(SpinWait.SpinUntil(() => !participant.Observation.ReleaseWork.Current.ActualTaskPending, TimeSpan.FromSeconds(5)));
            source.AllowDescendant.SetResult(); Assert.True(await source.Descendant!.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(source.LiveDenied); Assert.Equal(1, source.Results); Assert.Equal(1, calls);
            if (ambiguousRegistration)
            {
                Assert.Equal(BenchParticipantReleaseKind.Unconfirmed, (await participant.Observation.Release).Kind);
                Assert.False(Assert.Single(early!.ParticipantFacts).ReleaseFacts.CompletionKnown);
                Assert.True(participant.Observation.ReleaseFacts!.Value.CompletionKnown);
                Assert.True(participant.Observation.ReleaseFacts!.Value.OutcomeUnconfirmed);
                var firstEmergency = owner.RequestStop();
                Assert.Equal(BenchEmergencyOutcome.NoAdapter, (await firstEmergency.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
                Assert.Equal(SafetyStopDisposition.RefusedQuarantined, owner.RequestStop().Disposition);
            }
            else
            {
                _ = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally { _ = source.AllowDescendant.TrySetResult(); }
    }
    private sealed class ReleasePhaseLauncher(Action<Thread>? start = null, Action? beforeRegistration = null, Action? beforeEntry = null,
        Action? beforeSourceEntry = null, Action? beforeSourceExit = null, Action? beforePublication = null) : IBenchOwnedThreadLauncher
    {
        public void Prepare(BenchOwnedWorkKind kind) { }
        public void BeforeObserverRegistration(BenchOwnedWorkKind kind) { if (kind == BenchOwnedWorkKind.TargetRelease) beforeRegistration?.Invoke(); }
        public void BeforeObserverEntry(BenchOwnedWorkKind kind) { if (kind == BenchOwnedWorkKind.TargetRelease) beforeEntry?.Invoke(); }
        public void BeforeSourceEntry(BenchOwnedWorkKind kind) { if (kind == BenchOwnedWorkKind.TargetRelease) beforeSourceEntry?.Invoke(); }
        public void BeforeSourceExit(BenchOwnedWorkKind kind) { if (kind == BenchOwnedWorkKind.TargetRelease) beforeSourceExit?.Invoke(); }
        public void BeforeObservationPublication(BenchOwnedWorkKind kind) { if (kind == BenchOwnedWorkKind.TargetRelease) beforePublication?.Invoke(); }
        public void Start(BenchOwnedWorkKind kind, Thread thread)
        { if (kind == BenchOwnedWorkKind.TargetRelease && start is not null) start(thread); else thread.UnsafeStart(); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Release_observer_phase_failure_remains_separate_from_actual_callback_and_terminal_work(bool preflight)
    {
        var error = new IOException("release observer phase"); var calls = 0;
        var launcher = new ReleasePhaseLauncher(beforeRegistration: () => { if (preflight) throw error; }, beforeEntry: () => { if (!preflight) throw error; });
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), launcher);
        var participant = Register(owner, new Target(() => { _ = Interlocked.Increment(ref calls); return BenchTargetRelease.Completed; }));
        var request = owner.RequestStop(); _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
        var release = await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(error, release.ObservationFailure); Assert.Null(release.ActualFailure); Assert.Equal(preflight ? 0 : 1, calls);
        var work = await participant.Observation.ReleaseWork.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(preflight ? BenchOwnedHandoffState.NotStarted : BenchOwnedHandoffState.WorkerOwned, work.Handoff);
        Assert.Equal(preflight ? BenchParticipantReleaseKind.DispatchNotEntered : BenchParticipantReleaseKind.Unconfirmed, release.Kind);
        Assert.Equal(preflight, release.DispatchFailure is not null);
        Assert.Equal(BenchOwnershipSettlement.Unresolved, (await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Ownership);
    }
    private static object SingleState(BenchSafetyCoordinator owner)
    {
        var roster = typeof(BenchSafetyCoordinator).GetField("_participants", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
        return Assert.Single(((System.Collections.IEnumerable)roster.GetType().GetProperty("Values")!.GetValue(roster)!).Cast<object>());
    }
    [Fact]
    public async Task Actual_release_error_survives_bookkeeping_failure_after_task_return_and_joins_the_exact_held_task()
    {
        var held = Signal(); var entered = Signal(); var actual = new IOException("actual wrapper task"); var calls = 0;
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        var participant = Register(owner, new Target(() =>
        {
            _ = Interlocked.Increment(ref calls); var state = SingleState(owner); var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var work = (BenchOwnedOperation)state.GetType().GetField("ReleaseWork", flags)!.GetValue(state)!;
            typeof(BenchOwnedOperation).GetField("_actualReturned", flags)!.SetValue(work, true);
            entered.SetResult(); return BenchTargetRelease.FromTask(held.Task);
        }));
        var request = owner.RequestShutdown(); _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.False(participant.Observation.Release.IsCompleted);
            Assert.False(participant.Observation.ReleaseWork.Completion.IsCompleted); held.SetException(actual);
            var result = await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Same(actual, result.ActualFailure); Assert.Same(actual, result.Failure);
            _ = Assert.IsType<InvalidOperationException>(result.ObservationFailure); Assert.Null(result.DispatchFailure);
            Assert.Equal(BenchParticipantReleaseKind.Unconfirmed, result.Kind); Assert.Equal(1, calls);
            var frozen = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(Assert.Single(frozen.ParticipantFacts).ReleaseFacts.CompletionKnown); Assert.Equal(BenchOwnershipSettlement.Unresolved, frozen.Ownership);
        }
        finally { _ = held.TrySetResult(); }
    }
    [Fact]
    public async Task Completed_release_and_late_launcher_error_keep_actual_receipt_immutable_and_diagnostic_live()
    {
        var late = new IOException("launcher returned late error"); var calls = 0; BenchSafetyCoordinator.Participant? participant = null;
        var launcher = new ReleasePhaseLauncher(start: thread =>
        {
            thread.UnsafeStart(); Assert.True(SpinWait.SpinUntil(() => participant!.Observation.ReleaseWork.Completion.IsCompleted, TimeSpan.FromSeconds(5))); throw late;
        });
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), launcher);
        participant = Register(owner, new Target(() => { _ = Interlocked.Increment(ref calls); return BenchTargetRelease.Completed; }));
        var request = owner.RequestStop(); _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
        var actual = await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Null(actual.Failure); Assert.Equal(BenchParticipantReleaseKind.Returned, actual.Kind);
        // Another readiness actor may own the launcher. Actual completion can
        // precede its later return/diagnostic; wait for that independent fact.
        Assert.True(SpinWait.SpinUntil(() => participant.Observation.ReleaseWork.Current.LauncherFailure is not null, TimeSpan.FromSeconds(5)));
        Assert.Same(late, participant.Observation.ReleaseWork.Current.LauncherFailure);
        Assert.Null((await participant.Observation.ReleaseWork.Completion).LauncherFailure);
        Assert.True((await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5))).AdmissionReopened); Assert.Equal(1, calls);
        Assert.Same(actual, await participant.Observation.Release);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Raw_source_guard_failure_is_separate_from_the_actual_GetResult_outcome(bool setupFailure, bool resultFailure)
    {
        var supervision = new IOException("raw source guard phase"); var actual = resultFailure ? new IOException("actual GetResult") : null;
        var launcher = new ReleasePhaseLauncher(beforeSourceEntry: () => { if (setupFailure) throw supervision; },
            beforeSourceExit: () => { if (!setupFailure) throw supervision; });
        using var other = new BenchSafetyCoordinator(new NoOpSafetyController()); var source = new RawReleaseSource(other, null, actual);
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), launcher);
        var calls = 0; var participant = Register(owner, new Target(() => { _ = Interlocked.Increment(ref calls); return BenchTargetRelease.FromValueTask(new ValueTask(source, 0)); }));
        var request = owner.RequestShutdown(); _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
        try
        {
            await source.Registered.Task.WaitAsync(TimeSpan.FromSeconds(5)); source.Complete();
            var release = await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BenchParticipantReleaseKind.Unconfirmed, release.Kind); Assert.Same(supervision, release.ObservationFailure); Assert.Same(actual, release.ActualFailure);
            var work = participant.Observation.ReleaseWork.Current; Assert.Same(supervision, work.SourceSupervisionFailure); Assert.Same(actual, work.RawResultFailure);
            Assert.Equal(!setupFailure, work.RawConsumptionEntered); Assert.Equal(!setupFailure, work.RawResultReturned); Assert.Equal(setupFailure ? 0 : 1, source.Results);
            var frozen = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5)); var facts = Assert.Single(frozen.ParticipantFacts).ReleaseFacts;
            Assert.Equal(!setupFailure, facts.CompletionKnown); Assert.Same(actual, facts.ActualFailure); Assert.True(facts.OutcomeUnconfirmed);
            Assert.Equal(BenchOwnershipSettlement.Unresolved, frozen.Ownership); Assert.Equal(1, calls);
            source.AllowDescendant.SetResult(); if (source.Descendant is { } descendant) Assert.True(await descendant.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { _ = source.AllowDescendant.TrySetResult(); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Receipt_publication_failure_has_a_finite_negative_recovery_without_reinvoking_release(bool failActual)
    {
        var publication = new IOException("release result projection"); var actual = failActual ? new IOException("actual release task") : null; var calls = 0;
        var launcher = new ReleasePhaseLauncher(beforePublication: () => throw publication);
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController(), launcher);
        var participant = Register(owner, new Target(() => { _ = Interlocked.Increment(ref calls); return actual is null ? BenchTargetRelease.Completed : BenchTargetRelease.FromTask(Task.FromException(actual)); }));
        var request = owner.RequestShutdown(); _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
        var result = await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(BenchParticipantReleaseKind.Unconfirmed, result.Kind);
        Assert.Same(actual, result.ActualFailure); Assert.Same(publication, result.ObservationFailure); Assert.Null(result.DispatchFailure);
        var snapshot = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5)); var facts = Assert.Single(snapshot.ParticipantFacts).ReleaseFacts;
        Assert.Same(publication, facts.PublicationFailure); Assert.Same(actual, facts.ActualFailure); Assert.True(facts.WorkJoined); Assert.Equal(1, calls);
        _ = await Assert.ThrowsAsync<BenchOwnershipSettlementException>(async () => { _ = await request.DrainCompletion; });
    }
    [Fact]
    public async Task Target_worker_owned_setup_failure_reports_zero_actual_release_and_original_setup_cause()
    {
        var calls = 0; BenchSafetyCoordinator? owner = null;
        var launcher = new ReleasePhaseLauncher(start: thread =>
        {
            var state = SingleState(owner!); var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var work = (BenchOwnedOperation)state.GetType().GetField("ReleaseWork", flags)!.GetValue(state)!;
            var field = typeof(BenchOwnedOperation).GetField("_body", flags)!; var original = (Func<BenchOwnedOperation, Task>)field.GetValue(work)!;
            field.SetValue(work, (Func<BenchOwnedOperation, Task>)(operation => { using var publication = BenchCallOrigin.EnterPublication(); return original(operation); }));
            thread.UnsafeStart();
        });
        owner = new(new NoOpSafetyController(), launcher);
        using (owner)
        {
            var participant = Register(owner, new Target(() => { _ = Interlocked.Increment(ref calls); return BenchTargetRelease.Completed; }));
            var request = owner.RequestStop(); _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
            var result = await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5)); var work = participant.Observation.ReleaseWork.Current;
            Assert.Equal(BenchOwnedHandoffState.WorkerOwned, work.Handoff); Assert.False(work.ActualEntered); Assert.Equal(0, calls);
            Assert.Equal(BenchParticipantReleaseKind.DispatchNotEntered, result.Kind); Assert.Same(work.SupervisorFailure, result.DispatchFailure); Assert.Null(result.ActualFailure);
            Assert.Equal(BenchOwnershipSettlement.Unresolved, (await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Ownership);
        }
    }
    [Fact]
    public async Task A_held_target_role_supervisor_prevents_release_receipt_even_after_actual_wrapper_completion()
    {
        var tail = Signal(); var entered = Signal(); BenchSafetyCoordinator? owner = null;
        var launcher = new ReleasePhaseLauncher(start: thread =>
        {
            var state = SingleState(owner!); var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var work = (BenchOwnedOperation)state.GetType().GetField("ReleaseWork", flags)!.GetValue(state)!;
            var field = typeof(BenchOwnedOperation).GetField("_body", flags)!; var original = (Func<BenchOwnedOperation, Task>)field.GetValue(work)!;
            field.SetValue(work, (Func<BenchOwnedOperation, Task>)(operation => Task.WhenAll(original(operation), tail.Task))); thread.UnsafeStart();
        });
        owner = new(new NoOpSafetyController(), launcher);
        using (owner)
        {
            var participant = Register(owner, new Target(() => { entered.SetResult(); return BenchTargetRelease.Completed; }));
            var request = owner.RequestShutdown(); _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(SpinWait.SpinUntil(() => participant.Observation.ReleaseWork.Current.ActualReturned, TimeSpan.FromSeconds(5)));
                Assert.False(participant.Observation.ReleaseWork.Completion.IsCompleted); Assert.False(participant.Observation.Release.IsCompleted); Assert.False(request.DrainCompletion.IsCompleted);
                tail.SetResult(); Assert.Null((await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
                _ = await request.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { _ = tail.TrySetResult(); }
        }
    }

    [Fact]
    public async Task Independent_retained_task_stays_joined_when_generic_adoption_and_body_observation_are_lost()
    {
        var held = Signal(); var entered = Signal(); var actual = new IOException("independently retained actual task");
        Task? isolatedBody = null; BenchSafetyCoordinator? owner = null; var calls = 0;
        var launcher = new ReleasePhaseLauncher(start: thread =>
        {
            var state = SingleState(owner!); var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var work = (BenchOwnedOperation)state.GetType().GetField("ReleaseWork", flags)!.GetValue(state)!;
            var field = typeof(BenchOwnedOperation).GetField("_body", flags)!; var original = (Func<BenchOwnedOperation, Task>)field.GetValue(work)!;
            field.SetValue(work, (Func<BenchOwnedOperation, Task>)(operation =>
            {
                // Private bookkeeping faults only: generic adoption has a
                // conflicting task and its body reference is lost. State still
                // retains the exact real returned operation before adoption.
                typeof(BenchOwnedOperation).GetField("_actualTask", flags)!.SetValue(work, Task.CompletedTask);
                isolatedBody = original(operation); return Task.CompletedTask;
            })); thread.UnsafeStart();
        });
        owner = new(new NoOpSafetyController(), launcher);
        using (owner)
        {
            var participant = Register(owner, new Target(() => { _ = Interlocked.Increment(ref calls); entered.SetResult(); return BenchTargetRelease.FromTask(held.Task); }));
            var request = owner.RequestShutdown(); _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); _ = await participant.Observation.ReleaseWork.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(participant.Observation.Release.IsCompleted); Assert.False(request.DrainCompletion.IsCompleted);
                Assert.True(participant.Observation.ReleaseFacts!.Value.RetainedTaskPending);
                held.SetException(actual); var result = await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Same(actual, result.ActualFailure); _ = Assert.IsType<InvalidOperationException>(result.ObservationFailure);
                _ = await Assert.ThrowsAsync<InvalidOperationException>(async () => await isolatedBody!);
                Assert.Equal(1, calls); Assert.Equal(BenchOwnershipSettlement.Unresolved, (await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Ownership);
            }
            finally { _ = held.TrySetResult(); }
        }
    }
    [Fact]
    public async Task Prepared_observer_failure_defers_zero_entry_publication_to_the_scheduling_owner()
    {
        var error = new IOException("private observer completion registration"); BenchSafetyCoordinator? owner = null; var calls = 0;
        var launcher = new ReleasePhaseLauncher(beforeRegistration: () =>
        {
            var state = SingleState(owner!); var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var work = (BenchOwnedOperation)state.GetType().GetField("ReleaseWork", flags)!.GetValue(state)!;
            // Inject a failed private completion before the observer registers.
            // Handoff/owner key remain unchanged and no actual thread starts.
            var completion = (TaskCompletionSource<BenchOwnedOperationSnapshot>)typeof(BenchOwnedOperation).GetField("_completion", flags)!.GetValue(work)!;
            Assert.True(completion.TrySetException(error));
        });
        owner = new(new NoOpSafetyController(), launcher);
        using (owner)
        {
            var participant = Register(owner, new Target(() => { _ = Interlocked.Increment(ref calls); return BenchTargetRelease.Completed; }));
            var request = owner.RequestStop(); _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
            var result = await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BenchParticipantReleaseKind.DispatchNotEntered, result.Kind); Assert.Same(error, result.DispatchFailure); Assert.Null(result.ActualFailure);
            Assert.Equal(0, calls);
            _ = await Assert.ThrowsAsync<IOException>(async () => { _ = await participant.Observation.ReleaseWork.Completion; });
            Assert.Same(error, participant.Observation.ReleaseFacts!.Value.RegistrationFailure);
            Assert.Equal(BenchOwnershipSettlement.Unresolved, (await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Ownership);
            // The release receipt precedes the scheduling owner's terminal handoff.
            Assert.Equal(BenchOwnedHandoffState.NotStarted, participant.Observation.ReleaseWork.Current.Handoff);
        }
    }
    [Fact]
    public async Task Installed_observer_and_preflight_failures_keep_both_causes_without_changing_the_first_receipt()
    {
        var registration = new IOException("flow restoration after observer install"); var entry = new IOException("observer after unused wake");
        BenchSafetyCoordinator? owner = null; var calls = 0;
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var launcher = new ReleasePhaseLauncher(beforeRegistration: () =>
        {
            var state = SingleState(owner!);
            var observerMethod = typeof(BenchSafetyCoordinator).GetMethod("ObserveTargetRelease", flags)!;
            // Simulate a private install followed by preparation failure. The
            // stored real observer waits the exact same preowned release Work.
            var observer = BenchCallOrigin.PrepareObserver(() => (Task)observerMethod.Invoke(owner, [state])!);
            state.GetType().GetField("ReleaseObserver", flags)!.SetValue(state, observer); throw registration;
        }, beforeEntry: () => throw entry);
        owner = new(new NoOpSafetyController(), launcher);
        using (owner)
        {
            var participant = Register(owner, new Target(() => { _ = Interlocked.Increment(ref calls); return BenchTargetRelease.Completed; }));
            var state = SingleState(owner); var request = owner.RequestStop(); _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
            var result = await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BenchParticipantReleaseKind.DispatchNotEntered, result.Kind); Assert.Same(registration, result.DispatchFailure);
            var frozen = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5)); var oldFacts = Assert.Single(frozen.ParticipantFacts).ReleaseFacts;
            Assert.Same(registration, oldFacts.RegistrationFailure); Assert.Null(oldFacts.ObserverFailure);
            await ((Task)state.GetType().GetField("ReleaseObserver", flags)!.GetValue(state)!).WaitAsync(TimeSpan.FromSeconds(5));
            var live = participant.Observation.ReleaseFacts!.Value; Assert.Same(registration, live.RegistrationFailure); Assert.Same(entry, live.ObserverFailure);
            Assert.Null(oldFacts.ObserverFailure); Assert.Same(result, await participant.Observation.Release); Assert.Equal(0, calls);
        }
    }
    private sealed class Adapter(Action callback) : ISafetyController
    {
        public bool IsArmed => true;
        public string StatusText => "synthetic callback";
        public IReadOnlyList<string> Channels => [];
        public void SafeIdle() => callback();
    }
    [Fact]
    public async Task A_first_actual_emergency_invokes_the_adapter_while_target_release_is_held_then_fails()
    {
        var entered = Signal(); var held = Signal(); var error = new IOException("held release fails"); var adapterCalls = 0; var releaseCalls = 0;
        using var owner = new BenchSafetyCoordinator(new Adapter(() => Interlocked.Increment(ref adapterCalls)));
        var participant = Register(owner, new Target(() => { _ = Interlocked.Increment(ref releaseCalls); entered.SetResult(); return BenchTargetRelease.FromTask(held.Task); }));
        var shutdown = owner.RequestShutdown(); _ = await shutdown.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); participant.MarkRetired();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); var emergency = owner.RequestStop();
            Assert.Equal(BenchEmergencyOutcome.Invoked, (await emergency.AdapterCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
            Assert.Equal(1, adapterCalls); Assert.False(participant.Observation.Release.IsCompleted); held.SetException(error);
            Assert.Same(error, (await participant.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).ActualFailure);
            Assert.Equal(BenchOwnershipSettlement.Unresolved, (await shutdown.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5))).Ownership);
            Assert.Equal(SafetyStopDisposition.RefusedQuarantined, owner.RequestStop().Disposition); Assert.Equal(1, adapterCalls); Assert.Equal(1, releaseCalls);
        }
        finally { _ = held.TrySetResult(); }
    }
    private static void AssertCoherent(BenchTargetReleaseSettlementFact fact)
    {
        if (fact.CompletionKnown)
        { Assert.True(fact.Invocation.Entered); Assert.True(fact.Invocation.Returned); Assert.NotEqual(BenchTargetReleaseForm.Invalid, fact.Form); }
        if (!fact.Invocation.Returned) { Assert.False(fact.CompletionKnown); Assert.Null(fact.ActualFailure); }
        if (fact.WorkJoined) Assert.False(fact.Work.BodyTaskPending);
    }
    [Fact]
    public async Task Live_and_early_negative_release_snapshots_obey_completion_and_work_join_invariants_during_progress()
    {
        var held = Signal(); var entered = Signal(); var failed = new IOException("independent sibling");
        using var owner = new BenchSafetyCoordinator(new NoOpSafetyController());
        Assert.True(owner.TryEnter(BenchOperation.Run, out var lease, out _)); var admission = Assert.IsType<BenchSafetyCoordinator.Lease>(lease);
        var healthy = owner.RegisterParticipant(admission, new Target(() => { entered.SetResult(); return BenchTargetRelease.FromTask(held.Task); }));
        var sibling = owner.RegisterParticipant(admission, new Target(() => BenchTargetRelease.FromTask(Task.FromException(failed))));
        lease!.Dispose(); var request = owner.RequestStop(); _ = await request.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5)); healthy.MarkRetired();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var progress = Task.Run(held.SetResult); sibling.MarkRetired();
            // Actor invariant supplement, not a forced recreation of a specific
            // machine instruction interleaving in the previous read ordering.
            for (var index = 0; index < 1024; index++) AssertCoherent(healthy.Observation.ReleaseFacts!.Value);
            await progress; var frozen = await request.SettlementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            foreach (var participant in frozen.ParticipantFacts) AssertCoherent(participant.ReleaseFacts);
            Assert.Null((await healthy.Observation.Release.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
            Assert.Equal(BenchOwnershipSettlement.Unresolved, frozen.Ownership);
        }
        finally { _ = held.TrySetResult(); }
    }

}
