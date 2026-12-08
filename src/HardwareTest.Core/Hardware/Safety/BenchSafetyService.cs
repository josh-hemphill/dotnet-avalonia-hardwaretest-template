using System.Runtime.CompilerServices;
using HardwareTest.Core.Crash;
using HardwareTest.Core.Engine;

namespace HardwareTest.Core.Hardware.Safety;

/// <summary>
/// Parent application admission and stop owner for one bench. A returned adapter
/// invocation is not evidence of electrical safe state. Worker/provider enrollment
/// must also be installed before this service can fence those hardware paths.
/// </summary>
public sealed class BenchSafetyService : IBenchOperationCoordinator, IDisposable
{
    internal BenchSafetyCoordinator Coordinator { get; }
    public BenchSafetyService(ISafetyController adapter) => Coordinator = new(adapter);
    internal BenchSafetyService(ISafetyController adapter, IBenchOwnedThreadLauncher launcher)
        => Coordinator = new(adapter, launcher);
    public BenchOperation? Current => Coordinator.Current;
    public bool TryEnter(BenchOperation operation, out IDisposable? lease, out string statusMessage)
        => Coordinator.TryEnter(operation, out lease, out statusMessage);

    /// <summary>Requests the one adapter action and independently retires ordinary work.</summary>
    /// <exception cref="ObjectDisposedException">The owner has already sealed.</exception>
    public BenchStopAttempt RequestStop() => new(Coordinator.RequestStop());
    /// <summary>Atomically closes admission permanently and reserves the adapter action.</summary>
    /// <exception cref="ObjectDisposedException">The owner has already sealed.</exception>
    public BenchStopAttempt RequestExitStop() => new(Coordinator.RequestExitStop());
    /// <summary>Closes admission without requesting a physical adapter action.</summary>
    /// <exception cref="ObjectDisposedException">The owner has already sealed.</exception>
    public BenchStopAttempt BeginShutdown() => new(Coordinator.RequestShutdown());
    /// <summary>Idempotent logical closure; does not wait or request the adapter.</summary>
    public void Dispose() => Coordinator.Dispose();
}

/// <summary>One request's disposition and shared observations of the accepted attempt.</summary>
public sealed class BenchStopAttempt
{
    private readonly BenchPublicStopViews _views;
    internal BenchStopAttempt(BenchSafetyRequest request)
    { _views = request.PublicViews; Disposition = request.Disposition; }
    public Guid AttemptId => _views.AttemptId;
    public Guid ActionId => _views.ActionId;
    public SafetyStopDisposition Disposition { get; }
    public BenchAdapterCompletion AdapterCompletion => _views.Adapter;
    public BenchRetirementCompletion SettlementCompletion => _views.Settlement;
    public BenchRetirementCompletion DrainCompletion => _views.Drain;
    /// <summary>A data-only sample of independent live channels, not an atomic global snapshot.</summary>
    public BenchLiveDiagnostics Diagnostics => _views.Read();
}

/// <summary>A caller wait; timeout/cancellation never cancels the actual adapter action.</summary>
public sealed class BenchAdapterCompletion
{
    private readonly BenchCompletion<BenchSafetyReceipt> _source;
    internal BenchAdapterCompletion(BenchCompletion<BenchSafetyReceipt> source) => _source = source;
    public bool IsCompleted => _source.IsCompleted;
    public BenchAdapterCompletion WaitAsync(TimeSpan timeout) => new(_source.WaitAsync(timeout));
    public BenchAdapterCompletion WaitAsync(CancellationToken stop) => new(_source.WaitAsync(stop));
    public Awaiter GetAwaiter() => new(_source.GetAwaiter());
    public readonly struct Awaiter : ICriticalNotifyCompletion
    {
        private readonly BenchCompletion<BenchSafetyReceipt>.Awaiter _inner;
        internal Awaiter(BenchCompletion<BenchSafetyReceipt>.Awaiter inner) => _inner = inner;
        public bool IsCompleted => _inner.IsCompleted;
        public BenchAdapterResult GetResult() => BenchStopProjection.Adapter(_inner.GetResult());
        public void OnCompleted(Action continuation) => _inner.OnCompleted(continuation);
        public void UnsafeOnCompleted(Action continuation) => _inner.UnsafeOnCompleted(continuation);
    }
}

/// <summary>A guarded retirement wait; an unresolved drain throws a typed data-only fault.</summary>
public sealed class BenchRetirementCompletion
{
    private readonly BenchCompletion<BenchStopReceipt> _source;
    internal BenchRetirementCompletion(BenchCompletion<BenchStopReceipt> source) => _source = source;
    public bool IsCompleted => _source.IsCompleted;
    public BenchRetirementCompletion WaitAsync(TimeSpan timeout) => new(_source.WaitAsync(timeout));
    public BenchRetirementCompletion WaitAsync(CancellationToken stop) => new(_source.WaitAsync(stop));
    public Awaiter GetAwaiter() => new(_source.GetAwaiter());
    public readonly struct Awaiter : ICriticalNotifyCompletion
    {
        private readonly BenchCompletion<BenchStopReceipt>.Awaiter _inner;
        internal Awaiter(BenchCompletion<BenchStopReceipt>.Awaiter inner) => _inner = inner;
        public bool IsCompleted => _inner.IsCompleted;
        public BenchOwnershipResult GetResult()
        {
            BenchStopReceipt receipt;
            try { receipt = _inner.GetResult(); }
            catch (BenchOwnershipSettlementException failure)
            { throw new BenchOwnershipUnresolvedException(BenchStopProjection.Settlement(failure.Receipt)); }
            return BenchStopProjection.Settlement(receipt);
        }
        public void OnCompleted(Action continuation) => _inner.OnCompleted(continuation);
        public void UnsafeOnCompleted(Action continuation) => _inner.UnsafeOnCompleted(continuation);
    }
}

/// <summary>No raw adapter exception or capability is exposed through this fault.</summary>
public sealed class BenchOwnershipUnresolvedException : InvalidOperationException
{
    public BenchOwnershipResult Settlement { get; }
    internal BenchOwnershipUnresolvedException(BenchOwnershipResult settlement)
        : base("Bench ownership is unresolved; inspect Settlement before replacement.") => Settlement = settlement;
}

// Public records are data, never grants. Collections produced by the service
// are copied/read-only; original exceptions remain private to the owned attempt.
public sealed record BenchErrorCause(Guid ErrorId, string TypeName, int ParentIndex);
public sealed record BenchError(Guid ErrorId, string TypeName, IReadOnlyList<BenchErrorCause> Causes, bool Truncated);
public sealed record BenchFailure(Guid OwnerId, string Phase, BenchError Error);
public sealed record BenchAdapterResult(Guid AttemptId, Guid ActionId, BenchEmergencyOutcome Outcome,
    SafetyAttemptStatus Status, IReadOnlyList<BenchFailure> Failures);
public sealed record BenchWorkFacts(Guid Id, BenchOwnedWorkKind Kind, BenchOwnedHandoffState Handoff,
    bool BodyEntered, bool BodyReturned, bool BodyTaskPending, bool ActualEntered, bool ActualReturned,
    bool ActualTaskPending, bool RawValueTaskRetained, bool AttachmentAttempted, bool AdoptionClosed,
    bool RawConsumptionEntered, bool RawResultReturned, bool ReturnedOwnershipUnresolved);
public sealed record BenchControlFacts(Guid Id, BenchControlKind Kind, bool ActualKnown, bool Started,
    bool NoStart, bool OutcomeUnconfirmed, bool OwnershipKnown, bool OwnershipUnresolved, BenchWorkFacts? Work);
public sealed record BenchReleaseFacts(BenchTargetReleaseForm Form, bool Entered, bool Returned, bool CompletionKnown,
    bool OutcomeUnconfirmed, bool WorkJoined, bool RetainedTaskPending, BenchWorkFacts Work);
public enum BenchObservationState { Pending, Available, Unavailable }
public sealed record BenchParticipantFacts(Guid Id, bool ResourceRetirementConfirmed, int ActivitiesPending,
    BenchObservationState InitiationState, BenchObservationState ControlsState, BenchStopDispatch? Dispatch, bool StopEntered, bool StopReturned, bool? StopWorkJoined,
    bool? StopRecoveryJoined, bool? ControlJoinPending, bool ReleasePending, BenchParticipantReleaseKind? ReleaseKind,
    BenchWorkFacts? StopWork, BenchReleaseFacts? Release, IReadOnlyList<BenchControlFacts> Controls);
public sealed record BenchResourceFacts(BenchPageResource Resource, bool NativeEntered, bool NativeReturned,
    bool NativeSucceeded, bool PolicyEntered, bool PolicyReturned);
public sealed record BenchPageFacts(bool OwnershipConfirmed, bool WrapperDisposalsCompleted, bool WorkJoined,
    int ExpectedResources, BenchWorkFacts? Work, IReadOnlyList<BenchResourceFacts> Resources);
public sealed record BenchMapFacts(BenchMapRetirementState State, bool PageRequested, bool PageProjectionPending,
    bool WorkJoined, bool PageWorkJoined, bool CloseEntered, bool CloseReturned, BenchWorkFacts? Work,
    BenchWorkFacts? PageWork, BenchPageFacts? Page, BenchPageReleaseStage? LiveStage,
    bool? PinsDrained, bool? BorrowsDrained, IReadOnlyList<BenchResourceFacts> LiveResources);
public sealed record BenchAdapterFacts(bool Entered, bool Returned, BenchWorkFacts? Work, bool? WorkJoined);
public sealed record BenchOwnershipResult(Guid AttemptId, BenchOwnershipSettlement Ownership, bool AdmissionReopened,
    BenchEmergencyState EmergencyStateAtSettlement, BenchAdapterResult? AdapterResult, bool OrdinaryAdmissionPending,
    IReadOnlyList<BenchParticipantFacts> Participants, BenchAdapterFacts AdapterFacts, BenchMapFacts Map,
    IReadOnlyList<BenchFailure> Failures);
public sealed record BenchLiveDiagnostics(Guid AttemptId, BenchEmergencyState Emergency, SafetyAttemptStatus AdapterStatus,
    BenchAdapterResult? AdapterResult, BenchAdapterFacts AdapterFacts, IReadOnlyList<BenchParticipantFacts> Participants, BenchMapFacts Map,
    IReadOnlyList<BenchFailure> Failures);

// Allocated with Attempt before acceptance/dispatch. Public handles only retain
// these exact shared views; no mapping task or user continuation owns retirement.
internal sealed class BenchPublicStopViews(Guid attemptId, Guid actionId,
    BenchCompletion<BenchSafetyReceipt> adapter, BenchCompletion<BenchStopReceipt> settlement,
    BenchCompletion<BenchStopReceipt> drain, BenchSafetyObservation observation,
    IReadOnlyList<BenchParticipantObservation> participants, BenchMapRetirementObservation map)
{
    internal Guid AttemptId { get; } = attemptId;
    internal Guid ActionId { get; } = actionId;
    internal BenchAdapterCompletion Adapter { get; } = new(adapter);
    internal BenchRetirementCompletion Settlement { get; } = new(settlement);
    internal BenchRetirementCompletion Drain { get; } = new(drain);
    internal BenchLiveDiagnostics Read() => BenchStopProjection.Live(AttemptId, observation, participants, map);
}
