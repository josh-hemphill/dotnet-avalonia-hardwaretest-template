namespace HardwareTest.Core.Hardware.Safety;

internal sealed class BenchParticipantObservationUnavailableException(Guid participantId, string phase, Exception inner)
    : InvalidOperationException($"Participant {phase} observation is unavailable; inspect retained actual work and invocation facts.", inner)
{ internal Guid ParticipantId { get; } = participantId; internal string Phase { get; } = phase; }
public enum BenchParticipantReleaseKind { Returned, BlockedByControl, BlockedByParticipant, DispatchNotEntered, Unconfirmed, BlockedByLifetime }
internal sealed record BenchParticipantRelease(Guid ParticipantId, Exception? Failure,
    BenchParticipantReleaseKind Kind = BenchParticipantReleaseKind.Returned, IReadOnlyList<BenchControlOwnershipOutcome>? BlockingControls = null,
    Exception? ActualFailure = null, Exception? DispatchFailure = null, Exception? ObservationFailure = null);
internal sealed class BenchControlOwnershipUnresolvedException(Guid participantId, IReadOnlyList<BenchControlOwnershipOutcome> controls)
    : InvalidOperationException("Target disposal is blocked by unresolved control ownership; no disposal was invoked.")
{
    internal Guid ParticipantId { get; } = participantId;
    internal IReadOnlyList<BenchControlOwnershipOutcome> Controls { get; } = controls;
}

// Immutable facts become observable independently. No getter calls a target,
// waits for a sibling, formats an exception or returns a mutable task source.
internal sealed class BenchParticipantObservation
{
    private readonly object _key;
    private Exception? _initiationObservationFailure, _controlObservationFailure;
    internal Exception? InitiationObservationFailure => Volatile.Read(ref _initiationObservationFailure);
    internal Exception? ControlObservationFailure => Volatile.Read(ref _controlObservationFailure);
    private int _resourceRetired, _activities, _stopEntered, _stopReturned;
    private Exception? _stopActualFailure;
    internal BenchInvocationFact StopInvocation
        => Volatile.Read(ref _stopReturned) != 0 ? new(true, true, Volatile.Read(ref _stopActualFailure))
            : new(Volatile.Read(ref _stopEntered) != 0, false, null);
    internal void RecordStopEntry(object key) { Validate(key); Volatile.Write(ref _stopEntered, 1); }
    internal void RecordStopReturn(object key, Exception? failure)
    { Validate(key); _stopActualFailure = failure; Volatile.Write(ref _stopReturned, 1); }
    private BenchOwnedOperationObservation? _releaseWork;
    private Func<BenchTargetReleaseSettlementFact>? _releaseFacts;
    internal BenchOwnedOperationObservation ReleaseWork => _releaseWork!;
    internal BenchTargetReleaseSettlementFact? ReleaseFacts => _releaseFacts?.Invoke();
    internal void BindReleaseWork(object key, BenchOwnedOperationObservation work, Func<BenchTargetReleaseSettlementFact> facts)
    {
        Validate(key);
        if (_releaseWork is not null) throw new InvalidOperationException("Release work is already bound.");
        _releaseFacts = facts; Volatile.Write(ref _releaseWork, work);
    }
    private BenchOwnedOperationObservation? _stopWork;
    private Exception? _stopObserverFailure, _stopRestorationFailure;
    internal Exception? StopRestorationFailure => Volatile.Read(ref _stopRestorationFailure);
    internal void RecordStopRestorationFailure(object key, Exception error)
    { Validate(key); _ = Interlocked.CompareExchange(ref _stopRestorationFailure, error, null); }
    internal BenchOwnedOperationObservation? StopWork => Volatile.Read(ref _stopWork);
    internal Exception? StopObserverFailure => Volatile.Read(ref _stopObserverFailure);
    internal void BindStopWork(object key, BenchOwnedOperationObservation work)
    {
        Validate(key);
        if (Interlocked.CompareExchange(ref _stopWork, work, null) is not null) throw new InvalidOperationException("Stop work is already bound.");
    }
    internal void RecordStopObserverFailure(object key, Exception error)
    { Validate(key); _ = Interlocked.CompareExchange(ref _stopObserverFailure, error, null); }
    internal bool ResourceRetirementConfirmed => Volatile.Read(ref _resourceRetired) != 0;
    internal int ActivitiesPending => Volatile.Read(ref _activities);
    internal void PublishResourceRetired(object key) { Validate(key); Volatile.Write(ref _resourceRetired, 1); }
    internal void PublishActivities(object key, int count) { Validate(key); Volatile.Write(ref _activities, count); }
    private readonly TaskCompletionSource<BenchParticipantStop> _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<IReadOnlyList<BenchControlOwnershipOutcome>> _controls = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<BenchParticipantRelease> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private BenchParticipantStop? _currentStop;
    private IReadOnlyList<BenchControlOwnershipOutcome>? _currentControls;
    private BenchParticipantRelease? _currentRelease;
    private IReadOnlyList<BenchControlObservation>? _reservedControls;
    internal BenchParticipantObservation(Guid id, object ownerKey)
    {
        Id = id; _key = ownerKey;
        Initiation = new(_stop.Task); Controls = new(_controls.Task); Release = new(_release.Task);
    }
    internal Guid Id { get; }
    internal BenchParticipantStop? CurrentStop => Volatile.Read(ref _currentStop);
    internal IReadOnlyList<BenchControlOwnershipOutcome>? CurrentControls => Volatile.Read(ref _currentControls);
    internal BenchParticipantRelease? CurrentRelease => Volatile.Read(ref _currentRelease);
    internal IReadOnlyList<BenchControlObservation>? ReservedControls => Volatile.Read(ref _reservedControls);
    internal BenchCompletion<BenchParticipantStop> Initiation { get; }
    internal BenchCompletion<IReadOnlyList<BenchControlOwnershipOutcome>> Controls { get; }
    internal BenchCompletion<BenchParticipantRelease> Release { get; }
    private void Validate(object key)
    { if (!ReferenceEquals(key, _key)) throw new InvalidOperationException("Participant observation has no publication authority."); }
    internal void PublishReservedControls(object key, IReadOnlyList<BenchControlObservation> controls)
    {
        Validate(key);
        if (Interlocked.CompareExchange(ref _reservedControls, controls, null) is not null) throw new InvalidOperationException("Control roster is already accepted.");
    }
    internal BenchParticipantStop PublishStop(object key, BenchParticipantStop outcome)
    {
        Validate(key);
        var published = Interlocked.CompareExchange(ref _currentStop, outcome, null) ?? outcome;
        _ = _stop.TrySetResult(published); return published;
    }
    internal void FailInitiation(object key, Exception failure)
    { Validate(key); Volatile.Write(ref _initiationObservationFailure, failure); _ = _stop.TrySetException(failure); _ = _stop.Task.Exception; }
    internal void FailControls(object key, Exception failure)
    { Validate(key); Volatile.Write(ref _controlObservationFailure, failure); _ = _controls.TrySetException(failure); _ = _controls.Task.Exception; }
    internal void PublishControls(object key, IReadOnlyList<BenchControlOwnershipOutcome> outcomes)
    {
        Validate(key);
        var published = Interlocked.CompareExchange(ref _currentControls, outcomes, null) ?? outcomes;
        _ = _controls.TrySetResult(published);
    }
    internal BenchParticipantRelease PublishRelease(object key, BenchParticipantRelease outcome)
    {
        Validate(key);
        var published = Interlocked.CompareExchange(ref _currentRelease, outcome, null) ?? outcome;
        _ = _release.TrySetResult(published); return published;
    }
}
