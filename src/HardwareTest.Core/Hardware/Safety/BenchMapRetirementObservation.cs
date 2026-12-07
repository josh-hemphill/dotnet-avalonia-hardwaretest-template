namespace HardwareTest.Core.Hardware.Safety;

public enum BenchMapRetirementState { NotRequested, NotApplicable, Pending, Terminal, SupervisionFailed, BlockedByParticipantRelease }
internal readonly record struct BenchMapSupervisionFact(BenchOwnedOperationSnapshot Work, bool WorkJoined, BenchInvocationFact Close,
    bool PageRequested, bool PageWorkJoined, BenchOwnedOperationSnapshot PageWork, bool PageProjectionPending,
    Exception? BookkeepingFailure, Exception? ObserverFailure, Exception? FinalizationFailure, Exception? PublicationFailure);
internal sealed record BenchMapRetirementResult(BenchMapRetirementState State, BenchPageRetirement? Page,
    Exception? CloseFailure, Exception? SupervisionFailure, IReadOnlyList<BenchParticipantRelease>? BlockingReleases = null, BenchMapSupervisionFact? WorkFacts = null);

// An earlier immutable ownership settlement cannot predict or hide a later
// owned map release. This separate preowned channel retains that exact outcome.
internal sealed class BenchMapRetirementObservation
{
    private readonly object _key;
    private BenchOwnedOperationObservation? _work, _pageWork;
    private Func<BenchMapSupervisionFact>? _facts;
    private Task<BenchPageRetirement>? _pageProjection;
    private BenchCompletion<BenchPageRetirement>? _pageCompletion;
    private BenchPageLifetimeObservation? _pageLifetime;
    internal BenchPageLifetimeObservation? PageLifetime => _pageLifetime;
    // A dormant task is not a pending retirement. Callers can observe the
    // explicit request fact and capture this join only after its producer exists.
    internal BenchCompletion<BenchPageRetirement>? PageCompletion => _pageLifetime?.Current.Requested == true ? _pageCompletion : null;
    internal BenchPageRetirement? CurrentPage => _pageProjection is { IsCompletedSuccessfully: true } ready ? ready.GetAwaiter().GetResult() : null;
    internal BenchOwnedOperationObservation? Work => _work;
    internal BenchOwnedOperationObservation? PageWork => _pageWork;
    internal BenchMapSupervisionFact? LiveFacts => _facts?.Invoke();
    internal void BindWork(object key, BenchOwnedOperationObservation work, BenchOwnedOperationObservation pageWork, Task<BenchPageRetirement> pageProjection, BenchPageLifetimeObservation pageLifetime, Func<BenchMapSupervisionFact> facts)
    {
        if (!ReferenceEquals(key, _key) || _work is not null) throw new InvalidOperationException("Map work has no matching publication authority.");
        _facts = facts; _pageWork = pageWork; _pageProjection = pageProjection; _pageCompletion = new(pageProjection); _pageLifetime = pageLifetime; _work = work;
    }
    private Exception? _lateSupervisionFailure;
    internal Exception? LateSupervisionFailure => Volatile.Read(ref _lateSupervisionFailure);
    internal void RecordLateSupervisionFailure(object key, Exception error)
    {
        if (!ReferenceEquals(key, _key)) throw new InvalidOperationException("Map observation has no owner publication authority.");
        _ = Interlocked.CompareExchange(ref _lateSupervisionFailure, error, null);
    }
    private readonly TaskCompletionSource<BenchMapRetirementResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private BenchMapRetirementResult _current = new(BenchMapRetirementState.NotRequested, null, null, null);
    internal Guid AttemptId { get; }
    internal BenchMapRetirementResult Current => Volatile.Read(ref _current);
    internal BenchCompletion<BenchMapRetirementResult> Completion { get; }
    internal BenchMapRetirementObservation(Guid attemptId, object key)
    { AttemptId = attemptId; _key = key; Completion = new(_completion.Task); }
    internal void Publish(object key, BenchMapRetirementResult result)
    {
        if (!ReferenceEquals(key, _key)) throw new InvalidOperationException("Map observation has no owner publication authority.");
        if (_completion.Task.IsCompleted) return;
        Volatile.Write(ref _current, result);
        if (result.State is BenchMapRetirementState.Terminal or BenchMapRetirementState.SupervisionFailed or BenchMapRetirementState.NotApplicable or BenchMapRetirementState.BlockedByParticipantRelease)
            _ = _completion.TrySetResult(result);
    }
}
