using System.Runtime.CompilerServices;
using HardwareTest.Core.Crash;
using HardwareTest.Core.Engine;

namespace HardwareTest.Core.Hardware.Safety;

public enum SafetyStopDisposition { Started, Coalesced, NoAdapter, Shutdown, RefusedQuarantined }
public enum BenchEmergencyState { Dormant, Requested, Terminal, NeverRequested }
public enum BenchEmergencyOutcome { Invoked, NoAdapter, DispatchNotEntered, NeverRequested, InvocationUnconfirmed, ObservationUnresolved }
public enum BenchOwnershipSettlement { Drained, Unresolved }
public enum BenchStopDispatch { Invoked, SkippedRetired, SchedulingFailed, InvocationUnconfirmed }
internal sealed record BenchParticipantStop(Guid ParticipantId, BenchStopDispatch Dispatch, Exception? Failure, IReadOnlyList<BenchControlObservation> Controls);
internal readonly record struct BenchSafetyReceipt(Guid AttemptId, Guid ActionId, BenchEmergencyOutcome Outcome, SafetyAttemptStatus Status,
    Exception? CallbackFailure, Exception? DispatchFailure = null, Exception? ObservationFailure = null);
internal sealed record BenchParticipantStopSettlement(Guid ParticipantId, BenchStopDispatch Dispatch, Exception? Failure, IReadOnlyList<Guid> ControlIds);
internal sealed record BenchControlSettlementFact(Guid Id, BenchControlKind Kind, BenchControlOutcome? Actual, BenchControlOwnershipOutcome? Ownership, Exception? NotificationFailure = null);
internal sealed record BenchParticipantSettlementFact(Guid Id, bool ResourceRetirementConfirmed, int ActivitiesPending,
    BenchParticipantStopSettlement? Initiation, bool ControlJoinPending, IReadOnlyList<BenchControlSettlementFact>? Controls, BenchParticipantRelease? Release,
    BenchOwnedOperationSnapshot? StopWork, bool StopWorkJoined, Exception? StopObserverFailure, bool StopRecoveryJoined, BenchInvocationFact StopInvocation, Exception? StopObservationFailure, Exception? ControlObservationFailure, Exception? StopRestorationFailure, BenchTargetReleaseSettlementFact ReleaseFacts,
    BenchObservationState InitiationState, BenchObservationState ControlsState);
internal readonly record struct BenchInvocationFact(bool Entered, bool Returned, Exception? Failure);
internal readonly record struct BenchAdapterSettlementFact(bool InvocationEntered, bool InvocationReturned, Exception? InvocationFailure,
    BenchOwnedOperationSnapshot? Work, bool WorkJoined, Exception? SupervisionFailure, Exception? ObserverFailure);
internal sealed record BenchStopReceipt(Guid AttemptId, BenchSafetyReceipt? Safety, IReadOnlyList<BenchParticipantStopSettlement> Stops,
    bool AdmissionReopened, Exception? ReopenFailure, IReadOnlyList<BenchParticipantRelease> Releases, BenchOwnershipSettlement Ownership,
    BenchEmergencyState EmergencyStateAtSettlement, Exception? RevocationFailure, BenchMapRetirementResult MapAtSettlement,
    bool OrdinaryAdmissionPending, IReadOnlyList<BenchParticipantSettlementFact> ParticipantFacts, BenchAdapterSettlementFact AdapterFacts);
internal sealed record BenchSafetyRequest(Guid AttemptId, Guid ActionId, SafetyStopDisposition Disposition, BenchSafetyObservation Observation,
    BenchCompletion<BenchSafetyReceipt> AdapterCompletion, BenchCompletion<IReadOnlyList<BenchParticipantStop>> StopCompletion,
    BenchCompletion<BenchStopReceipt> DrainCompletion, IReadOnlyList<BenchParticipantObservation> Participants,
    BenchCompletion<BenchStopReceipt> SettlementCompletion, BenchMapRetirementObservation Map, BenchPublicStopViews PublicViews);
internal sealed class BenchOwnershipSettlementException(BenchStopReceipt receipt)
    : InvalidOperationException("Bench ownership is unresolved; inspect the retained settlement before replacement.")
{ internal BenchStopReceipt Receipt { get; } = receipt; }

// Underlying tasks remain private. Previously captured awaiters also refuse a
// wait from a stop callback, including callbacks on a different bench.
internal sealed class BenchCompletion<T>(Task<T> task)
{
    internal bool IsCompleted => task.IsCompleted;
    internal BenchCompletion<T> WaitAsync(TimeSpan timeout)
    { BenchSafetyCoordinator.EnsureCanWait(); return new(task.WaitAsync(timeout)); }
    internal BenchCompletion<T> WaitAsync(CancellationToken stop)
    { BenchSafetyCoordinator.EnsureCanWait(); return new(task.WaitAsync(stop)); }
    public Awaiter GetAwaiter() { BenchSafetyCoordinator.EnsureCanWait(); return new(task.GetAwaiter()); }
    internal readonly struct Awaiter(TaskAwaiter<T> inner) : ICriticalNotifyCompletion
    {
        public bool IsCompleted => inner.IsCompleted;
        public T GetResult() { BenchSafetyCoordinator.EnsureCanWait(); return inner.GetResult(); }
        public void OnCompleted(Action continuation) { BenchSafetyCoordinator.EnsureCanWait(); inner.OnCompleted(continuation); }
        public void UnsafeOnCompleted(Action continuation) { BenchSafetyCoordinator.EnsureCanWait(); inner.UnsafeOnCompleted(continuation); }
    }
}

internal sealed class BenchSafetyObservation(object writerKey)
{
    private readonly object _writerKey = writerKey;
    private int _status, _emergency, _receiptPublished;
    private BenchSafetyReceipt _receipt;
    internal BenchSafetyReceipt? CurrentReceipt => Volatile.Read(ref _receiptPublished) != 0 ? _receipt : null;
    internal void RecordReceipt(object key, BenchSafetyReceipt receipt)
    { Validate(key); _receipt = receipt; Volatile.Write(ref _receiptPublished, 1); }
    private Exception? _ownerCloseFailure, _revocationFailure, _adapterSupervisorFailure, _adapterObserverFailure, _invocationFailure;
    private int _invocationEntered, _invocationReturned;

    internal BenchOwnedOperationObservation? AdapterWork { get; private set; }
    internal BenchInvocationFact Invocation
    {
        get
        {
            // Return publication is the release barrier for its complete tuple.
            // A pending sample never exposes a concurrently stored result.
            if (Volatile.Read(ref _invocationReturned) != 0) return new(true, true, Volatile.Read(ref _invocationFailure));
            return new(Volatile.Read(ref _invocationEntered) != 0, false, null);
        }
    }
    internal bool InvocationEntered => Volatile.Read(ref _invocationEntered) != 0;
    internal bool InvocationReturned => Volatile.Read(ref _invocationReturned) != 0;
    internal Exception? InvocationFailure => Volatile.Read(ref _invocationFailure);
    internal Exception? AdapterSupervisorFailure => Volatile.Read(ref _adapterSupervisorFailure);
    internal Exception? AdapterObserverFailure => Volatile.Read(ref _adapterObserverFailure);
    internal void RecordAdapterObserverFailure(object key, Exception error)
    { Validate(key); _ = Interlocked.CompareExchange(ref _adapterObserverFailure, error, null); }
    internal void BindAdapterWork(object key, BenchOwnedOperationObservation work) { Validate(key); AdapterWork = work; }
    internal void RecordInvocationEntered(object key)
    { Validate(key); Volatile.Write(ref _status, (int)SafetyAttemptStatus.Unverified); Volatile.Write(ref _invocationEntered, 1); }
    internal void RecordInvocationReturn(object key, Exception? error)
    { Validate(key); Volatile.Write(ref _invocationFailure, error); if (error is not null) Volatile.Write(ref _status, (int)SafetyAttemptStatus.Failed); Volatile.Write(ref _invocationReturned, 1); }
    internal void RecordAdapterSupervisorFailure(object key, Exception error)
    { Validate(key); _ = Interlocked.CompareExchange(ref _adapterSupervisorFailure, error, null); }
    internal BenchEmergencyState Emergency => (BenchEmergencyState)Volatile.Read(ref _emergency);
    internal Exception? RevocationFailure => Volatile.Read(ref _revocationFailure);
    internal void RecordEmergency(object key, BenchEmergencyState state) { Validate(key); Volatile.Write(ref _emergency, (int)state); }
    internal void RecordRevocationFailure(object key, Exception error) { Validate(key); Volatile.Write(ref _revocationFailure, error); }
    internal SafetyAttemptStatus Status => (SafetyAttemptStatus)Volatile.Read(ref _status);
    internal Exception? OwnerCloseFailure => Volatile.Read(ref _ownerCloseFailure);
    internal void RecordOwnerCloseFailure(object key, Exception error)
    { Validate(key); _ = Interlocked.CompareExchange(ref _ownerCloseFailure, error, null); }
    private void Validate(object key)
    { if (!ReferenceEquals(key, _writerKey)) throw new InvalidOperationException("Observation has no publication authority."); }
}

// Application policy independent of Worker/client lifetimes. Product wiring is
// withheld until the exact peer and actual transport fences are qualified.
internal sealed partial class BenchSafetyCoordinator : IBenchOperationCoordinator, IDisposable
{
    internal const int MaximumParticipants = 16;
    internal const int MaximumActivities = 8;
    private static readonly ConditionalWeakTable<IBenchStopTarget, object> AcceptedTargets = [];
    private readonly object _sync = new();
    private readonly object _tokenKey = new();
    private readonly object _observationKey = new();
    private readonly BenchEpochWriter _writer;
    private readonly ISafetyController _adapter;
    private readonly IBenchOwnedThreadLauncher _launcher;
    private readonly Dictionary<Participant, ParticipantState> _participants = new(MaximumParticipants);
    private Lease? _current;
    private Attempt? _stopping;
    private bool _closing, _fullyDisposed;

    internal BenchSafetyCoordinator(ISafetyController adapter, IBenchOwnedThreadLauncher? launcher = null, IBenchPageRelease? pageRelease = null)
    { _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter)); _launcher = launcher ?? BenchOwnedThreadLauncher.Instance; _writer = new(pageRelease, _launcher); }
    internal static bool DeniesOrdinaryAuthority => BenchCallOrigin.DeniesNewAuthority;
    internal static void EnsureCanWait() => BenchCallOrigin.EnsureCanWait();
    public BenchOperation? Current { get { lock (_sync) return _current?.Operation; } }
    public bool TryEnter(BenchOperation operation, out IDisposable? lease, out string statusMessage)
    {
        lease = null;
        if (DeniesOrdinaryAuthority) { statusMessage = "Callback and teardown contexts cannot admit ordinary work."; return false; }
        lock (_sync)
        {
            if (_closing) { statusMessage = "The bench admission owner is retired."; return false; }
            if (_stopping is not null) { statusMessage = "A bench safety stop is still draining."; return false; }
            if (_current is { } held) { statusMessage = BenchOperationCoordinator.BusyMessage(operation, held.Operation); return false; }
            if (_participants.Values.Any(state => state.Activities != 0 || OrdinaryOwnershipClosed(state)))
            { statusMessage = "Prior bench work or resource release is still draining."; return false; }
            var admitted = new Lease(this, operation, BenchForwardGrant.ForParent(_writer, _tokenKey));
            _current = admitted; lease = admitted; statusMessage = string.Empty; return true;
        }
    }

    // Exactly one target per concrete lifetime; activity is a separate hold and
    // never re-registers, disposes or fabricates process retirement.
    internal Participant RegisterParticipant(Lease admission, IBenchStopTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target is IBenchLifetimeTarget) throw new InvalidOperationException("Process targets require their preowned startup registration.");
        if (DeniesOrdinaryAuthority) throw new InvalidOperationException("Callback and teardown contexts cannot register owners.");
        lock (_sync)
        {
            RequireAdmission(admission);
            if (_participants.Count >= MaximumParticipants) throw new InvalidOperationException("Bench participant capacity exceeded.");
            var participant = new Participant(this, _tokenKey, Guid.NewGuid());
            var state = new ParticipantState(this, participant.Id, target, _tokenKey);
            participant.SetObservation(_tokenKey, state.Observation);
            // Weak keys retain one-use identity without keeping retired targets
            // alive. Transfer is global across benches and cannot reuse a
            // disposed wrapper after its old registration leaves the roster.
            try { AcceptedTargets.Add(target, new object()); }
            catch (ArgumentException error) { throw new InvalidOperationException("This exact target already transferred its lifetime ownership.", error); }
            _participants.Add(participant, state); return participant;
        }
    }
    private void RequireAdmission(Lease admission)
    {
        ObjectDisposedException.ThrowIf(_closing, this);
        if (_stopping is not null || !ReferenceEquals(_current, admission) || !admission.Grant.TryCommit())
            throw new InvalidOperationException("This action requires the exact active bench admission.");
        if (_participants.Values.Any(OrdinaryOwnershipClosed))
            throw new InvalidOperationException("Resource wrapper release must settle before new lifetime or activity admission.");
    }
    private IDisposable AcquireActivity(Participant participant, Lease admission)
    {
        if (DeniesOrdinaryAuthority) throw new InvalidOperationException("Callback and teardown contexts cannot admit activity.");
        lock (_sync)
        {
            RequireAdmission(admission);
            if (!_participants.TryGetValue(participant, out var state) || state.ResourceRetired || state.ReleaseClaimed)
                throw new InvalidOperationException("The exact lifetime owner is retired.");
            if (state.Lifetime is not null && (!state.LifetimeInitializationSettled || state.LifetimeInitializationFailure is not null
                || state.LifetimeStart != BenchLifetimeStartState.StartCommitted || state.LifetimeOrdinaryClosed))
            {
                throw new InvalidOperationException("Ordinary activity requires the exact initialized, open lifetime.");
            }

            if (state.Activities >= MaximumActivities) throw new InvalidOperationException("Bench activity capacity exceeded.");
            var activity = new Activity(this, state); state.Activities++; state.Observation.PublishActivities(_tokenKey, state.Activities); return activity;
        }
    }
    private void ReleaseActivity(ParticipantState state)
    {
        lock (_sync)
        {
            state.Activities--; state.Observation.PublishActivities(_tokenKey, state.Activities);
            if (_stopping is { } attempt) CompleteDrain(attempt);
        }
        ScheduleReadyReleases();
    }

    internal BenchSafetyRequest RequestStop() => RequestEmergency(exit: false);
    // Exit must close admission and claim the emergency at the same real gate.
    // Two separate Stop/Shutdown calls could allow a fast stop to reopen.
    internal BenchSafetyRequest RequestExitStop() => RequestEmergency(exit: true);
    private BenchSafetyRequest RequestEmergency(bool exit)
    {
        if (DeniesOrdinaryAuthority) throw new InvalidOperationException("Callback and teardown contexts cannot mint a central stop action.");
        var cutTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        Attempt attempt; bool start, dispatch; SafetyStopDisposition disposition; ParticipantState[] unused;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_fullyDisposed, this);
            if (exit) _closing = true;
            (attempt, start) = AcceptRetirement();
            unused = CloseLifetimeReservations(cutTimestamp);
            dispatch = attempt.Emergency == BenchEmergencyState.Dormant;
            if (dispatch)
            {
                attempt.Emergency = BenchEmergencyState.Requested;
                attempt.Observation.RecordEmergency(_observationKey, attempt.Emergency);
            }
            disposition = dispatch ? attempt.NoAdapter ? SafetyStopDisposition.NoAdapter : SafetyStopDisposition.Started
                : attempt.Quarantined && attempt.Emergency == BenchEmergencyState.Terminal
                    ? SafetyStopDisposition.RefusedQuarantined : SafetyStopDisposition.Coalesced;
        }
        // Both accepted branches retain their own handoff even if the other
        // branch's bookkeeping fails. Physical dispatch is not behind logical
        // roster receipt construction or synchronous cancellation.
        try { if (dispatch) ScheduleAdapter(attempt); }
        finally
        {
            foreach (var state in unused) CloseUnusedLifetime(state);
            if (start) ScheduleAttempt(attempt);
        }
        ScheduleReadyReleases();
        return CreateRequest(attempt, disposition);
    }
    // Gate held. Install the bounded attempt and local fence before publication.
    // A failed store never discards retirement or a first independent emergency.
    private (Attempt Attempt, bool Start) AcceptRetirement()
    {
        if (_stopping is { } existing) return (existing, false);
        var attempt = new Attempt(this, _adapter is NoOpSafetyController, [.. _participants.Values], _observationKey);
        for (var index = 0; index < attempt.Participants.Length; index++)
        {
            var state = attempt.Participants[index]; state.StopWork = attempt.StopWorks[index];
            state.Observation.BindStopWork(_tokenKey, state.StopWork.Observation);
        }
        _stopping = attempt;
        _current?.RetireGrant(_tokenKey);
        try { _writer.Close(); }
        catch (Exception error)
        {
            attempt.RevocationFailure = error;
            attempt.Observation.RecordRevocationFailure(_observationKey, error);
        }
        return (attempt, true);
    }
    private static BenchSafetyRequest CreateRequest(Attempt attempt, SafetyStopDisposition disposition)
        => new(attempt.Id, attempt.ActionId, disposition, attempt.Observation, attempt.AdapterWait, attempt.StopsWait, attempt.DrainWait,
            attempt.Observations, attempt.SettlementWait, attempt.MapObservation, attempt.PublicViews);
    private void ScheduleAttempt(Attempt attempt)
    {
        foreach (var state in attempt.Participants)
        {
            try { ScheduleParticipant(attempt, state); }
            catch (Exception error) { BlockParticipantRelease(state, error); }
        }
        lock (_sync) { CompleteStops(attempt); CompleteDrain(attempt); }
        ScheduleReadyReleases();
    }
    private async Task InvokeStop(Attempt attempt, ParticipantState state, BenchOwnedOperation operation)
    {
        bool skipped;
        lock (_sync) { skipped = state.ResourceRetired; state.StopSkipped = skipped; if (!skipped) state.Claimed = true; }
        if (!skipped)
        {
            operation.RecordActualEntry(_tokenKey); state.Observation.RecordStopEntry(_tokenKey);
            try { state.StopReturnedReceipt = state.Target.RequestStop(state.Context); }
            catch (Exception error) { state.StopActualFailure = error; }
            state.Observation.RecordStopReturn(_tokenKey, state.StopActualFailure);
            operation.RecordActualReturn(_tokenKey, state.StopActualFailure);
        }
        else
        {
            state.StopReturnedReceipt = state.Context.Initiated;
        }

        var outcome = state.Context.Freeze(_tokenKey, state.StopReturnedReceipt, state.StopActualFailure);
        PublishInitiation(attempt, state, skipped ? BenchStopDispatch.SkippedRetired : BenchStopDispatch.Invoked, outcome);
        var controls = await state.Context.JoinOwnedControls(_tokenKey).ConfigureAwait(false);
        PublishControls(state, controls);
    }
    private void PublishInitiation(Attempt attempt, ParticipantState state, BenchStopDispatch dispatch, BenchStopInitiationOutcome outcome)
    {
        lock (_sync)
        {
            var stop = state.Stop ?? new BenchParticipantStop(state.Id, dispatch, outcome.Failure, outcome.Controls);
            state.Stop = state.Observation.PublishStop(_tokenKey, stop);
            if (!state.StopCounted) { state.StopCounted = true; attempt.PendingStops--; }
            CompleteStops(attempt); CompleteDrain(attempt);
        }
        ScheduleReadyReleases();
    }
    private void PublishControls(ParticipantState state, BenchControlOwnershipOutcome[] outcomes)
    {
        lock (_sync)
        {
            state.Controls ??= Array.AsReadOnly(outcomes);
            state.Observation.PublishControls(_tokenKey, state.Controls);
            if (_stopping is { } attempt) CompleteDrain(attempt);
        }
        ScheduleReadyReleases();
    }
    private static void CompleteStops(Attempt attempt)
    {
        if (attempt.PendingStops != 0 || attempt.Stops.Task.IsCompleted) return;
        var failures = attempt.Participants.Where(state => state.StopObservationFailure is not null).Select(state => state.StopObservationFailure!).ToArray();
        if (failures.Length == 0)
        {
            _ = attempt.Stops.TrySetResult(Array.AsReadOnly(attempt.Participants.Select(state => state.Stop!).ToArray()));
        }
        else { _ = attempt.Stops.TrySetException(failures); _ = attempt.Stops.Task.Exception; }
    }
    private void SettleAdapter(Attempt attempt, Exception? failure, BenchEmergencyOutcome outcome)
    {
        lock (_sync)
        {
            if (attempt.Emergency != BenchEmergencyState.Requested) return;
            var receipt = new BenchSafetyReceipt(attempt.Id, attempt.ActionId, outcome, attempt.Observation.Status,
                outcome == BenchEmergencyOutcome.Invoked ? failure : null,
                outcome == BenchEmergencyOutcome.DispatchNotEntered ? failure : null,
                outcome is BenchEmergencyOutcome.InvocationUnconfirmed or BenchEmergencyOutcome.ObservationUnresolved ? failure : null);
            attempt.Receipt = receipt; attempt.Observation.RecordReceipt(_observationKey, receipt);
            attempt.Emergency = BenchEmergencyState.Terminal;
            attempt.Observation.RecordEmergency(_observationKey, attempt.Emergency); _ = attempt.Adapter.TrySetResult(receipt); CompleteDrain(attempt);
        }
        ScheduleReadyReleases();
    }

    // This reports a positive resource fact, never an intention, abort or ACK.
    // The reporting control may still be running; its slot retains the target.
    private void Retire(Participant participant)
    {
        lock (_sync)
        {
            if (!_participants.TryGetValue(participant, out var state)) return;
            if (state.Lifetime is not null) throw new InvalidOperationException("A process lifetime must report through its exact owned lifetime context.");
            if (!BenchCallOrigin.CanReportRetirement(state.LifetimeOwner))
                throw new InvalidOperationException("Only the exact live lifetime owner or its matching stop control can report retirement.");
            state.ResourceRetired = true; state.Observation.PublishResourceRetired(_tokenKey);
        }
        ScheduleReadyReleases();
    }
    private void ReportControlOwnership(ParticipantState state, BenchControlOwnershipOutcome outcome)
    {
        if (!outcome.OwnershipUnresolved) return;
        var controls = Array.AsReadOnly([outcome]);
        var failure = new BenchControlOwnershipUnresolvedException(state.Id, controls);
        var prepared = new BenchParticipantRelease(state.Id, failure, BenchParticipantReleaseKind.BlockedByControl, controls);
        lock (_sync)
        {
            if (state.ReleaseClaimed) return;
            // A permanently blocked disposal is known without inventing a
            // positive process-retirement or activity-drain fact.
            state.ReleaseClaimed = true;
            CloseUnusedTargetRelease(state);
            CommitRelease(state, prepared);
        }
        ScheduleReadyReleases();
    }
    private void ScheduleReadyReleases()
    {
        ParticipantState[] ready;
        lock (_sync)
        {
            ready = [.. _participants.Values.Where(state => state.ResourceRetired && state.Activities == 0 && !state.ReleaseClaimed && LifetimeReleaseReady(state)
                && (!state.Claimed || (state.StopWorkJoined && state.StopRecoveryJoined && (!state.Observation.StopInvocation.Entered || state.Observation.StopInvocation.Returned)
                    && state.Stop is { Dispatch: not BenchStopDispatch.InvocationUnconfirmed } && state.Controls is not null)))];
            foreach (var state in ready) state.ReleaseClaimed = true;
        }
        foreach (var state in ready)
        {
            if (state.Controls is { } controls && controls.Any(control => control.OwnershipUnresolved))
            {
                var blocked = Array.AsReadOnly(controls.Where(control => control.OwnershipUnresolved).ToArray());
                CloseUnusedTargetRelease(state);
                PublishRelease(state, new BenchControlOwnershipUnresolvedException(state.Id, blocked), BenchParticipantReleaseKind.BlockedByControl, blocked);
                continue;
            }
            ScheduleTargetRelease(state);
        }
        ScheduleMapRetirement();
    }
    private void PublishRelease(ParticipantState state, Exception? failure, BenchParticipantReleaseKind kind = BenchParticipantReleaseKind.Returned,
        IReadOnlyList<BenchControlOwnershipOutcome>? blockingControls = null, Exception? actualFailure = null,
        Exception? dispatchFailure = null, Exception? observationFailure = null)
    {
        var outcome = new BenchParticipantRelease(state.Id, failure, kind, blockingControls, actualFailure, dispatchFailure, observationFailure);
        lock (_sync) CommitRelease(state, outcome);
        ScheduleReadyReleases();
    }
    // Prepared immutable result and one-shot claim commit at the same gate.
    // All target/native calls and scheduling remain outside this gate.
    private void CommitRelease(ParticipantState state, BenchParticipantRelease outcome)
    {
        if (outcome.Failure is null && !state.ReleaseWorkJoined) throw state.MissingRelease;
        var published = state.Observation.PublishRelease(_tokenKey, state.Release ?? outcome);
        state.Release = published;
        if (published.Failure is null)
        {
            foreach (var pair in _participants)
                if (ReferenceEquals(pair.Value, state)) { _ = _participants.Remove(pair.Key); break; }
        }
        if (_stopping is { } attempt) CompleteDrain(attempt);
    }
    private void Exit(Lease lease)
    {
        if (DeniesOrdinaryAuthority) throw new InvalidOperationException("Callbacks cannot release an ordinary bench admission.");
        var cutTimestamp = System.Diagnostics.Stopwatch.GetTimestamp(); ParticipantState[] unused;
        lock (_sync)
        {
            if (!ReferenceEquals(_current, lease)) return;
            unused = CloseLifetimeReservations(cutTimestamp, lease);
            lease.ReleaseGrant(_tokenKey); _current = null;
            if (_stopping is { } attempt) CompleteDrain(attempt);
        }
        foreach (var state in unused) CloseUnusedLifetime(state);
        ScheduleReadyReleases();
    }
    internal BenchSafetyRequest RequestShutdown()
    {
        if (DeniesOrdinaryAuthority) throw new InvalidOperationException("Callbacks cannot mint a shutdown action.");
        return BeginShutdown(requestOnly: true);
    }
    private BenchSafetyRequest BeginShutdown(bool requestOnly = false)
    {
        var cutTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        Attempt attempt; bool start; ParticipantState[] unused;
        lock (_sync)
        {
            if (requestOnly) ObjectDisposedException.ThrowIf(_fullyDisposed, this);
            if (DeniesOrdinaryAuthority && (_stopping is null || !BenchCallOrigin.CanCloseAcceptedAction(_stopping)))
                throw new InvalidOperationException("Only the actual live callback for this accepted action may close its owner reentrantly.");
            if (_stopping is null && DeniesOrdinaryAuthority) throw new InvalidOperationException("Callbacks cannot mint a shutdown action.");
            _closing = true;
            (attempt, start) = AcceptRetirement();
            unused = CloseLifetimeReservations(cutTimestamp);
            CompleteDrain(attempt);
        }
        foreach (var state in unused) CloseUnusedLifetime(state);
        if (start) ScheduleAttempt(attempt);
        ScheduleReadyReleases();
        return CreateRequest(attempt, attempt.Quarantined ? SafetyStopDisposition.RefusedQuarantined : SafetyStopDisposition.Shutdown);
    }
    public void Dispose() => _ = BeginShutdown();
    internal sealed class Participant
    {
        private readonly BenchSafetyCoordinator _owner;
        private BenchParticipantObservation? _observation;
        internal Guid Id { get; }
        internal BenchParticipantObservation Observation => _observation!;
        internal Participant(BenchSafetyCoordinator owner, object key, Guid id)
        {
            if (!ReferenceEquals(key, owner._tokenKey)) throw new InvalidOperationException("Participant has no owner registration.");
            _owner = owner; Id = id;
        }
        internal void SetObservation(object key, BenchParticipantObservation observation)
        {
            if (!ReferenceEquals(key, _owner._tokenKey) || _observation is not null) throw new InvalidOperationException("Observation has no owner binding.");
            _observation = observation;
        }
        internal IDisposable AcquireActivity(Lease admission) => _owner.AcquireActivity(this, admission);
        internal void MarkRetired() => _owner.Retire(this);
    }
    private sealed class ParticipantState
    {
        internal readonly Guid Id;
        internal readonly IBenchStopTarget Target;
        internal Lifetime? Lifetime;
        internal BenchLifetimeStartState LifetimeStart;
        internal bool LifetimeAccepted, LifetimeInitializationSettled, LifetimeStartupActivity,
            LifetimeRetirementReported, LifetimeWorkJoined, LifetimeObserverJoined, LifetimeOrdinaryClosed, LifetimeReportingClosed,
            LifetimeInitializationSuccessRequested, LifetimeInvocationRegistered;
        internal Task? LifetimeActualTask, LifetimeObserver;
        internal IReadOnlyList<BenchControlOwnershipOutcome>? LifetimeControls;
        internal Exception? LifetimeInvocationFailure, LifetimeBookkeepingFailure, LifetimeObserverFailure, LifetimeRestorationFailure,
            LifetimeInitializationFailure, LifetimeObserverExitFailure, LifetimeRevocationFailure;
        internal readonly object LifetimeOwner = new();
        internal readonly BenchStopContext Context;
        internal readonly BenchParticipantObservation Observation;
        internal ParticipantState(BenchSafetyCoordinator owner, Guid id, IBenchStopTarget target, object ownerKey)
        {
            Id = id; Target = target; Observation = new(id, ownerKey);
            InvalidRelease = new BenchTargetReleaseUnconfirmedException(id, "default or invalid returned value");
            MissingRelease = new BenchTargetReleaseUnconfirmedException(id, "owned invocation or result observation is unavailable");
            Context = new(ownerKey, LifetimeOwner, Observation, launcher: owner._launcher, ownershipPublished: outcome => owner.ReportControlOwnership(this, outcome));
            ReleaseWork = new(ownerKey, BenchOwnedWorkKind.TargetRelease, operation => owner.InvokeTargetRelease(this, operation),
                (operation, error) => { /* Exact Work retains phase-specific failure. */ }, BenchOriginKind.Teardown, LifetimeOwner, launcher: owner._launcher);
            Observation.BindReleaseWork(ownerKey, ReleaseWork.Observation, () => SnapshotTargetRelease(this));
            ReleaseFallback = new(Id, MissingRelease, BenchParticipantReleaseKind.Unconfirmed, ObservationFailure: MissingRelease);
        }
        internal readonly BenchParticipantRelease ReleaseFallback;
        internal readonly BenchOwnedOperation ReleaseWork;
        internal readonly BenchCallOrigin ReleaseObserverOrigin = new(BenchOriginKind.Teardown);
        internal Task? ReleaseObserver, ReleaseReturnedTask;
        internal BenchTargetRelease ReleaseReturnedValue;
        internal bool ReleaseEntered, ReleaseReturned, ReleaseHasValue, ReleaseCompletionKnown, ReleaseUnconfirmed, ReleaseWorkJoined;
        internal Exception? ReleaseInvocationFailure, ReleaseActualFailure, ReleaseAdoptionFailure, ReleaseReturnBookkeepingFailure,
            ReleaseObserverFailure, ReleaseRestorationFailure, ReleaseDispatchFailure, ReleaseRegistrationFailure, ReleasePublicationFailure;
        internal readonly Exception InvalidRelease, MissingRelease;
        internal int Activities;
        internal bool ResourceRetired, Claimed, ReleaseClaimed;
        internal BenchOwnedOperation? StopWork;
        internal readonly BenchCallOrigin StopObserverOrigin = new(BenchOriginKind.Teardown);
        internal Task? StopObserver, StopRecoveryControls, StopPreflightRecovery;
        internal bool StopWorkJoined, StopRecoveryJoined, StopCounted, StopSkipped;
        internal Exception? StopObservationFailure, ControlObservationFailure;
        internal BenchStopInitiation? StopReturnedReceipt;
        internal Exception? StopActualFailure;
        internal readonly Exception MissingStopObservation = new InvalidOperationException("Participant stop supervision did not produce complete invocation/control evidence.");
        internal BenchParticipantStop? Stop;
        internal IReadOnlyList<BenchControlOwnershipOutcome>? Controls;
        internal BenchParticipantRelease? Release;
    }
    private sealed class Activity(BenchSafetyCoordinator owner, ParticipantState state) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (!BenchCallOrigin.CanReportRetirement(state.LifetimeOwner)) throw new InvalidOperationException("This origin cannot release another lifetime's activity.");
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.ReleaseActivity(state);
        }
    }
    private sealed class Attempt
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal readonly Guid ActionId = Guid.NewGuid();
        internal BenchEmergencyState Emergency;
        internal bool MapClaimed, AdapterWorkJoined, AdapterOwnershipUnresolved;
        internal readonly BenchOwnedOperation MapWork;
        internal readonly Task<BenchOwnedOperationSnapshot> ActualPageLifetime;
        internal readonly Task<BenchPageRetirement> PageProjection;
        internal readonly BenchCallOrigin MapObserverOrigin = new(BenchOriginKind.Teardown);
        internal Task? MapObserver;
        internal bool MapWorkJoined, MapCloseEntered, MapCloseReturned, PageRequested, PageWorkJoined;
        internal BenchPageRetirement? PageOutcome;
        internal Exception? MapCloseFailure, MapBookkeepingFailure, MapObserverFailure, MapFinalizationFailure, MapPublicationFailure, MapPreflightFailure;
        internal readonly Exception MissingMapProducer = new InvalidOperationException("Page retirement was not requested; its dormant lifetime cannot be joined as completed.");
        internal readonly BenchOwnedOperation? AdapterWork;
        internal Task? AdapterObserver;
        internal readonly BenchCallOrigin AdapterObserverOrigin = new(BenchOriginKind.Teardown);
        internal readonly Exception MissingAdapterReceipt = new InvalidOperationException("Owned adapter work ended without a publishable action receipt.");
        internal Exception? RevocationFailure, ReopenFailure;
        internal readonly bool NoAdapter;
        internal readonly ParticipantState[] Participants;
        internal readonly BenchOwnedOperation[] StopWorks;
        internal readonly IReadOnlyList<BenchParticipantObservation> Observations;
        internal readonly BenchSafetyObservation Observation;
        internal readonly BenchMapRetirementObservation MapObservation;
        internal readonly TaskCompletionSource<BenchSafetyReceipt> Adapter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<IReadOnlyList<BenchParticipantStop>> Stops = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<BenchStopReceipt> Drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<BenchStopReceipt> Settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly BenchCompletion<BenchStopReceipt> SettlementWait;
        internal readonly BenchPublicStopViews PublicViews;
        internal volatile bool Quarantined;
        internal readonly BenchCompletion<BenchSafetyReceipt> AdapterWait;
        internal readonly BenchCompletion<IReadOnlyList<BenchParticipantStop>> StopsWait;
        internal readonly BenchCompletion<BenchStopReceipt> DrainWait;
        internal int PendingStops;
        internal BenchSafetyReceipt? Receipt;
        internal Attempt(BenchSafetyCoordinator owner, bool noAdapter, ParticipantState[] participants, object observationKey)
        {
            NoAdapter = noAdapter; Participants = participants; PendingStops = participants.Length;
            StopWorks = [.. participants.Select(state => new BenchOwnedOperation(owner._tokenKey, BenchOwnedWorkKind.Participant,
                operation => owner.InvokeStop(this, state, operation), (operation, error) => { /* Exact Work retains its own failure; observer diagnostics are separate. */ },
                BenchOriginKind.SafetyCallback, state.LifetimeOwner, this, owner._launcher))];
            Observations = Array.AsReadOnly(participants.Select(state => state.Observation).ToArray());
            if (participants.Length == 0) _ = Stops.TrySetResult(Array.Empty<BenchParticipantStop>());
            Observation = new(observationKey); MapObservation = new(Id, observationKey);
            ActualPageLifetime = owner._writer.JoinActualRetirement(); PageProjection = owner._writer.JoinOwnedRetirement();
            MapWork = new(owner._tokenKey, BenchOwnedWorkKind.MapSupervisor, operation => owner.RetireMap(this, operation),
                (operation, error) => { /* Exact Work keeps phase failures. */ }, BenchOriginKind.Teardown, owner, launcher: owner._launcher);
            MapObservation.BindWork(observationKey, MapWork.Observation, owner._writer.ReleaseWork, PageProjection, owner._writer.PageLifetime, () => owner.SnapshotMap(this));
            AdapterWorkJoined = noAdapter;
            if (!noAdapter)
            {
                AdapterWork = new(owner._tokenKey, BenchOwnedWorkKind.Adapter, operation => owner.InvokeAdapter(this, operation),
                    (operation, error) => owner.HandleAdapterWorkFailure(this, error), BenchOriginKind.SafetyCallback,
                    acceptedAction: this, launcher: owner._launcher);
                Observation.BindAdapterWork(observationKey, AdapterWork.Observation);
            }
            AdapterWait = new(Adapter.Task); StopsWait = new(Stops.Task); DrainWait = new(Drain.Task); SettlementWait = new(Settlement.Task);
            PublicViews = new(Id, ActionId, AdapterWait, SettlementWait, DrainWait, Observation, Observations, MapObservation);
        }
    }
    internal sealed class Lease(BenchSafetyCoordinator owner, BenchOperation operation, BenchForwardGrant grant) : IDisposable
    {
        internal BenchOperation Operation { get; } = operation;
        internal IBenchForwardCheck Grant { get; } = grant;
        internal void RetireGrant(object key)
        {
            if (!ReferenceEquals(key, owner._tokenKey)) throw new InvalidOperationException("This grant has no owner retirement authority.");
            grant.RetireOwned(key);
        }
        internal bool StartupSourceStillOpen(object key)
        {
            if (!ReferenceEquals(key, owner._tokenKey)) throw new InvalidOperationException("This startup has no parent source authority.");
            return grant.ValidateOwnedSource(key);
        }
        internal void ReleaseGrant(object key)
        {
            if (!ReferenceEquals(key, owner._tokenKey)) throw new InvalidOperationException("This grant has no owner release authority.");
            grant.Dispose();
        }
        public void Dispose() => owner.Exit(this);
    }
}
