using System.Runtime.CompilerServices;

namespace HardwareTest.Core.Hardware.Safety;

// Trusted application composition only. Each target owns one exact preallocated
// process and its request/control/resource roster for the entire lifetime.
internal interface IBenchLifetimeTarget : IBenchStopTarget
{
    Task RunLifetimeAsync(BenchLifetimeContext context);
}

internal enum BenchLifetimeStartState { Reserved, StartCommitted, NeverStarted, LaunchNotEntered }
internal enum BenchLifetimeStartResult { Committed, ClosedBeforeCommit, AlreadyCommitted, InvalidAdmission }
internal readonly record struct BenchLifetimeInitialization(bool Succeeded, Exception? Failure);
internal readonly record struct BenchLifetimeInvocationRegistration(bool Registered, Exception? Failure);
internal readonly record struct BenchLifetimeSettlementFact(BenchLifetimeStartState Start,
    bool InitializationSettled, bool StartupActivityPending, bool ResourceRetirementReported,
    BenchOwnedOperationSnapshot Work, bool WorkJoined, bool ObserverJoined,
    IReadOnlyList<BenchControlOwnershipOutcome>? Controls, Exception? InvocationFailure,
    Exception? BookkeepingFailure, Exception? ObserverFailure, Exception? RestorationFailure,
    Exception? InitializationFailure, Exception? ObserverExitFailure, Exception? RevocationFailure,
    bool InvocationRegistered, bool InitializationSuccessRequested);

// This context grants no ordinary admission or general transport bypass. Only
// its exact active owned lifetime may settle initialization or report resource
// facts; neither report implies the reporting task/control has returned.
internal sealed class BenchLifetimeContext
{
    private readonly BenchSafetyCoordinator _owner;
    private readonly BenchSafetyCoordinator.Lifetime _lifetime;
    private readonly BenchLifetimeControlJoin _controls;
    internal BenchLifetimeInvocationReady InvocationReady { get; }
    internal IReadOnlyList<BenchStopContext.BenchControlSlot> Controls { get; }
    internal BenchLifetimeContext(BenchSafetyCoordinator owner, BenchSafetyCoordinator.Lifetime lifetime,
        IReadOnlyList<BenchStopContext.BenchControlSlot> controls, Task<BenchControlOwnershipOutcome[]> ownedControls,
        Task<BenchLifetimeInvocationRegistration> invocationReady)
    {
        _owner = owner; _lifetime = lifetime; Controls = controls; _controls = new(owner, lifetime, ownedControls);
        InvocationReady = new(owner, lifetime, invocationReady);
    }
    internal BenchLifetimeRetirementSignal Retirement => _lifetime.Retirement;
    internal BenchLifetimeControlJoin JoinControls()
    { _owner.RequireLifetimeControlJoin(_lifetime); return _controls; }
    internal void RequestRetirement() => _owner.RequestLifetimeRetirement(_lifetime);
    internal void ReportInitialized() => _owner.ReportLifetimeInitialization(_lifetime, null);
    internal void ReportInitializationFailure(Exception failure)
    { ArgumentNullException.ThrowIfNull(failure); _owner.ReportLifetimeInitialization(_lifetime, failure); }
    internal void ReportResourcesRetired() => _owner.ReportLifetimeRetirement(_lifetime);
}

// The lifetime supervisor may join its fixed siblings. A slot, callback or stale
// captured awaiter cannot join an aggregate that may retain that same caller.
// No raw Task escapes this exact-flow view, including ConfigureAwait.
internal sealed class BenchLifetimeControlJoin(BenchSafetyCoordinator owner, BenchSafetyCoordinator.Lifetime lifetime,
    Task<BenchControlOwnershipOutcome[]> ownedControls)
{
    internal Awaiter GetAwaiter() => CreateAwaiter(false);
    internal Configured ConfigureAwait(bool continueOnCapturedContext) => new(this, continueOnCapturedContext);
    private Awaiter CreateAwaiter(bool capture)
    { owner.RequireLifetimeControlJoin(lifetime); return new(owner, lifetime, ownedControls.ConfigureAwait(capture).GetAwaiter()); }
    internal readonly struct Configured(BenchLifetimeControlJoin view, bool capture)
    { public Awaiter GetAwaiter() => view.CreateAwaiter(capture); }
    internal readonly struct Awaiter(BenchSafetyCoordinator owner, BenchSafetyCoordinator.Lifetime lifetime,
        ConfiguredTaskAwaitable<BenchControlOwnershipOutcome[]>.ConfiguredTaskAwaiter inner) : ICriticalNotifyCompletion
    {
        public bool IsCompleted { get { owner.RequireLifetimeControlJoin(lifetime); return inner.IsCompleted; } }
        public IReadOnlyList<BenchControlOwnershipOutcome> GetResult()
        {
            owner.RequireLifetimeControlJoin(lifetime);
            if (!inner.IsCompleted) throw new InvalidOperationException("Pending control ownership must be awaited asynchronously.");
            return Array.AsReadOnly(inner.GetResult());
        }
        public void OnCompleted(Action continuation)
        { owner.RequireLifetimeControlJoin(lifetime); inner.OnCompleted(continuation); }
        public void UnsafeOnCompleted(Action continuation)
        { owner.RequireLifetimeControlJoin(lifetime); inner.UnsafeOnCompleted(continuation); }
    }
}

// Await this at the first asynchronous phase, before reports or cleanup joins.
// The exact synchronous prolog may still start fixed controls/report directly.
// Its result becomes available only after Core retains the returned Task and
// seals unused slots. It never waits for the body or controls being registered.
internal sealed class BenchLifetimeInvocationReady(BenchSafetyCoordinator owner, BenchSafetyCoordinator.Lifetime lifetime,
    Task<BenchLifetimeInvocationRegistration> registered)
{
    internal Awaiter GetAwaiter() => CreateAwaiter(false);
    internal Configured ConfigureAwait(bool capture) => new(this, capture);
    private Awaiter CreateAwaiter(bool capture)
    { owner.RequireLifetimeInvocationWait(lifetime); return new(owner, lifetime, registered.ConfigureAwait(capture).GetAwaiter()); }
    internal readonly struct Configured(BenchLifetimeInvocationReady view, bool capture)
    { public Awaiter GetAwaiter() => view.CreateAwaiter(capture); }
    internal readonly struct Awaiter(BenchSafetyCoordinator owner, BenchSafetyCoordinator.Lifetime lifetime,
        ConfiguredTaskAwaitable<BenchLifetimeInvocationRegistration>.ConfiguredTaskAwaiter inner) : ICriticalNotifyCompletion
    {
        public bool IsCompleted { get { owner.RequireLifetimeInvocationWait(lifetime); return inner.IsCompleted; } }
        public BenchLifetimeInvocationRegistration GetResult()
        {
            owner.RequireLifetimeInvocationWait(lifetime);
            if (!inner.IsCompleted) throw new InvalidOperationException("Pending invocation registration must be awaited asynchronously.");
            return inner.GetResult();
        }
        public void OnCompleted(Action continuation)
        { owner.RequireLifetimeInvocationWait(lifetime); inner.OnCompleted(continuation); }
        public void UnsafeOnCompleted(Action continuation)
        { owner.RequireLifetimeInvocationWait(lifetime); inner.UnsafeOnCompleted(continuation); }
    }
}

internal readonly record struct BenchLifetimeRetirementRequest(bool Requested, long? Deadline);
// One wakeup, monotonically earlier deadlines. This is an accepted control
// signal, not permission to create another command or report process exit.
internal sealed class BenchLifetimeRetirementSignal(object key)
{
    private readonly object _key = key;
    private readonly TaskCompletionSource _requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _deadline;
    private int _hasRequest;
    internal Task Requested => _requested.Task;
    internal BenchLifetimeRetirementRequest Current
        => Volatile.Read(ref _hasRequest) != 0 ? new(true, Volatile.Read(ref _deadline)) : new(false, null);
    internal void Request(object key, long deadline)
    {
        if (!ReferenceEquals(key, _key)) throw new InvalidOperationException("Retirement has no accepted signal authority.");
        if (Volatile.Read(ref _hasRequest) == 0)
        {
            Volatile.Write(ref _deadline, deadline); Volatile.Write(ref _hasRequest, 1);
            _ = _requested.TrySetResult();
        }
        else if (deadline < Volatile.Read(ref _deadline))
        {
            Volatile.Write(ref _deadline, deadline);
        }
    }
}
