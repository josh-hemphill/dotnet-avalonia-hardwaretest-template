using System.Runtime.CompilerServices;

namespace HardwareTest.Core.Hardware.Safety;

public enum BenchOwnedWorkKind { Participant, Control, Adapter, TargetRelease, MapSupervisor, MapRelease, Lifetime, ProcessExit }
public enum BenchOwnedHandoffState { Prepared, WorkerOwned, Rejected, NotStarted }
internal interface IBenchOwnedThreadLauncher
{
    void Prepare(BenchOwnedWorkKind kind);
    // Private scheduling phases; failures remain distinguishable from a
    // provider invocation. Production scheduling needs no extra action here.
    void BeforeObserverRegistration(BenchOwnedWorkKind kind) { }
    void AfterObserverRegistration(BenchOwnedWorkKind kind) { }
    void BeforeObserverEntry(BenchOwnedWorkKind kind) { }
    void BeforeObserverExit(BenchOwnedWorkKind kind) { }
    void AfterUnusedWorkClosed(BenchOwnedWorkKind kind) { }
    void BeforeSourceEntry(BenchOwnedWorkKind kind) { }
    void BeforeSourceExit(BenchOwnedWorkKind kind) { }
    void BeforeObservationPublication(BenchOwnedWorkKind kind) { }
    void BeforePageRetirementRequest() { }
    void AfterPageRetirementRequest() { }
    void BeforePagePolicyEntry(BenchPageResource resource) { }
    void BeforePagePolicyExit(BenchPageResource resource) { }
    void Start(BenchOwnedWorkKind kind, Thread thread);
}
internal sealed class BenchOwnedThreadLauncher : IBenchOwnedThreadLauncher
{
    internal static readonly BenchOwnedThreadLauncher Instance = new();
    public void Prepare(BenchOwnedWorkKind kind) { }
    public void Start(BenchOwnedWorkKind kind, Thread thread) => thread.UnsafeStart();
}
internal readonly record struct BenchOwnedOperationSnapshot(Guid Id, BenchOwnedWorkKind Kind, BenchOwnedHandoffState Handoff,
    bool BodyEntered, bool BodyReturned, bool BodyTaskPending, bool ActualEntered, bool ActualReturned, bool ActualTaskPending,
    bool RawValueTaskRetained, bool AttachmentAttempted, bool AdoptionClosed, bool RawConsumptionEntered, bool RawResultReturned,
    bool ReturnedOwnershipUnresolved, Exception? PreparationFailure, Exception? LauncherFailure,
    Exception? SupervisorFailure, Exception? BodyTaskFailure, Exception? PublicationFailure, Exception? ActualFailure,
    Exception? ActualTaskFailure, Exception? AttachmentFailure, Exception? RawResultFailure, Exception? SourceSupervisionFailure);

internal sealed class BenchOwnedOperationObservation(BenchOwnedOperation owner)
{
    internal BenchOwnedOperationSnapshot Current => owner.Current;
    internal BenchCompletion<BenchOwnedOperationSnapshot> Completion => owner.Completion;
}

// Private finite application composition. Construct the exact operation before
// accepting its lifetime. The launcher receives no outcome publication authority.
internal sealed class BenchOwnedOperation
{
    private readonly object _sync = new();
    private readonly object _ownerKey;
    private readonly BenchOwnedWorkKind _kind;
    private readonly Func<BenchOwnedOperation, Task> _body;
    private readonly Action<BenchOwnedOperation, Exception> _failure;
    private readonly IBenchOwnedThreadLauncher _launcher;
    private readonly BenchCallOrigin _origin;
    private readonly BenchCallOrigin _sourceOrigin = new(BenchOriginKind.CallbackDelivery);
    private readonly Exception _missingActualReturnFailure = new InvalidOperationException("Actual entry has no recorded invocation return.");
    private readonly Exception _unattachedRawFailure = new InvalidOperationException("The exact returned disposal was retained but no completion attachment was established.");
    private Thread? _thread;
    private readonly TaskCompletionSource<BenchOwnedOperationSnapshot> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Guid _id = Guid.NewGuid();
    private int _handoff, _startRequested;
    private bool _bodyEntered, _bodyReturned, _actualEntered, _actualReturned, _rawValueTaskRetained, _attachmentAttempted, _adoptionClosed, _rawConsumptionEntered, _rawResultReturned;
    private Task? _bodyTask, _actualTask;
    private ValueTask _rawValueTask;
    private ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter _rawAwaiter;
    private readonly TaskCompletionSource _attachedValueTask = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action _completeRawValueTask;
    private int _rawConsumptionClaimed;
    private Exception? _preparationFailure, _launcherFailure, _supervisorFailure, _bodyTaskFailure, _publicationFailure, _actualFailure, _actualTaskFailure, _attachmentFailure, _rawResultFailure, _sourceSupervisionFailure;
    internal BenchCompletion<BenchOwnedOperationSnapshot> Completion { get; }
    internal BenchOwnedOperationObservation Observation { get; }
    internal BenchOwnedOperationSnapshot Current
    {
        get
        {
            lock (_sync)
            {
                return new(_id, _kind, (BenchOwnedHandoffState)Volatile.Read(ref _handoff),
                _bodyEntered, _bodyReturned, _bodyTask is { IsCompleted: false }, _actualEntered, _actualReturned,
                _actualTask is { IsCompleted: false }, _rawValueTaskRetained, _attachmentAttempted, _adoptionClosed, _rawConsumptionEntered, _rawResultReturned,
                _attachmentFailure is not null || (_rawValueTaskRetained && !_attachmentAttempted)
                    || (_supervisorFailure is not null && _actualTask is { IsCompleted: false })
                    || (_adoptionClosed && _actualEntered && !_actualReturned), _preparationFailure,
                _launcherFailure, _supervisorFailure, _bodyTaskFailure, _publicationFailure, _actualFailure, _actualTaskFailure,
                _attachmentFailure, _rawResultFailure, _sourceSupervisionFailure);
            }
        }
    }
    internal BenchOwnedOperation(object ownerKey, BenchOwnedWorkKind kind, Func<BenchOwnedOperation, Task> body,
        Action<BenchOwnedOperation, Exception> failure, BenchOriginKind originKind,
        object? lifetimeOwner = null, object? acceptedAction = null, IBenchOwnedThreadLauncher? launcher = null)
    {
        _ownerKey = ownerKey; _kind = kind; _body = body; _failure = failure;
        _launcher = launcher ?? BenchOwnedThreadLauncher.Instance;
        _origin = new(originKind, lifetimeOwner, acceptedAction);
        _completeRawValueTask = CompleteReturnedValueTask;
        Completion = new(_completion.Task); Observation = new(this);
        try { _launcher.Prepare(kind); }
        catch (Exception error) { _preparationFailure = error; }
    }
    internal bool IsCurrentOwnedFlow => BenchCallOrigin.IsOwnedFlow(_origin);
    internal bool IsCurrentSynchronousOwner => BenchCallOrigin.IsSynchronousOwned(_origin);
    internal Task<BenchOwnedOperationSnapshot> JoinOwnedCompletion(object key) { Validate(key); return _completion.Task; }
    internal void Start(object key)
    {
        Validate(key);
        lock (_sync)
        {
            if (_startRequested != 0 || (BenchOwnedHandoffState)_handoff != BenchOwnedHandoffState.Prepared)
                throw new InvalidOperationException("An owned handoff cannot be retried or started after its unused slot closed.");
            _startRequested = 1;
        }
        if (_preparationFailure is { } preparation) { RejectOrRecordLaunchFailure(preparation); return; }
        // The accepted record/delegates/sink already own this obligation. A
        // finalizable page can reach Start after its object graph was queued
        // for finalization; an old preconstructed Thread may have finalized too.
        // Allocate a fresh Thread at handoff, before launching, and route any
        // creation/configuration failure through the same preowned rejection.
        try { _thread = new Thread(Enter) { IsBackground = true }; }
        catch (Exception error)
        {
            lock (_sync) _preparationFailure = error;
            RejectOrRecordLaunchFailure(error); return;
        }
        try { _launcher.Start(_kind, _thread); }
        catch (Exception error) { RejectOrRecordLaunchFailure(error); }
    }
    internal void CompleteWithoutStart(object key)
    {
        Validate(key);
        lock (_sync)
        {
            if (_startRequested != 0 || (BenchOwnedHandoffState)_handoff != BenchOwnedHandoffState.Prepared)
                throw new InvalidOperationException("Only an unclaimed owned dispatch can close without entry.");
            Volatile.Write(ref _handoff, (int)BenchOwnedHandoffState.NotStarted);
        }
        _origin.Retire(); _sourceOrigin.Retire(); _ = _completion.TrySetResult(Current);
    }
    private void RejectOrRecordLaunchFailure(Exception error)
    {
        lock (_sync) _launcherFailure = error;
        if (Interlocked.CompareExchange(ref _handoff, (int)BenchOwnedHandoffState.Rejected, (int)BenchOwnedHandoffState.Prepared)
            != (int)BenchOwnedHandoffState.Prepared)
        {
            return;
        }

        _origin.Retire(); PublishFailure(error);
        _ = _completion.TrySetResult(Current);
    }
    private void Enter()
    {
        if (Volatile.Read(ref _startRequested) == 0 || !ReferenceEquals(Thread.CurrentThread, _thread)) return;
        if (Interlocked.CompareExchange(ref _handoff, (int)BenchOwnedHandoffState.WorkerOwned, (int)BenchOwnedHandoffState.Prepared)
            != (int)BenchOwnedHandoffState.Prepared)
        {
            return;
        }

        try { _ = Run(); }
        catch (Exception error) { FinishFailedEntry(error); }
    }
    private async Task Run()
    {
        Exception? failure = null, bodyFailure = null; var bodyObserved = false;
        try
        {
            using var flowed = _origin.EnterFlowed();
            Task owned;
            using (_origin.EnterPhysical())
            {
                lock (_sync) _bodyEntered = true;
                owned = _body(this) ?? throw new InvalidOperationException("Owned body returned no task.");
                lock (_sync) { _bodyTask = owned; _bodyReturned = true; }
            }
            // Actual await failure is distinct from a scope setup/restoration
            // failure. An aliased canceled async Task can rethrow its own OCE.
            try { await owned.ConfigureAwait(false); }
            catch (Exception error) { bodyFailure = owned.Exception is { InnerExceptions.Count: > 1 } all ? all : error; }
            finally { bodyObserved = true; }
        }
        catch (Exception error) { lock (_sync) _supervisorFailure = error; failure = error; }
        Task? body, actual; bool indeterminateAttachment;
        lock (_sync)
        {
            _adoptionClosed = true;
            if (_actualEntered && !_actualReturned) _supervisorFailure ??= _missingActualReturnFailure;
            failure ??= _supervisorFailure;
            if (_rawValueTaskRetained && !_attachmentAttempted) _attachmentFailure = _unattachedRawFailure;
            body = _bodyTask; actual = _actualTask; indeterminateAttachment = _attachmentFailure is not null;
            failure ??= _attachmentFailure;
        }
        if (body is not null && !bodyObserved)
        {
            try { await body.ConfigureAwait(false); }
            catch (Exception error) { bodyFailure = body.Exception is { InnerExceptions.Count: > 1 } all ? all : error; }
        }
        if (bodyFailure is not null && !ReferenceEquals(body, actual))
        {
            lock (_sync) { _bodyTaskFailure = bodyFailure; _supervisorFailure ??= bodyFailure; }
            failure ??= bodyFailure;
        }
        if (actual is not null && !indeterminateAttachment)
        {
            try { await actual.ConfigureAwait(false); }
            catch (Exception error)
            {
                var actualFailure = actual.Exception is { InnerExceptions.Count: > 1 } all ? all : error;
                lock (_sync) { _actualTaskFailure = actualFailure; failure = _supervisorFailure ?? actualFailure; }
            }
        }
        _origin.Retire();
        if (failure is not null) PublishFailure(failure);
        _ = _completion.TrySetResult(Current);
    }
    private void FinishFailedEntry(Exception error)
    {
        lock (_sync) _supervisorFailure = error;
        _origin.Retire(); PublishFailure(error); _ = _completion.TrySetResult(Current);
    }
    private void PublishFailure(Exception error)
    {
        // No allocation is needed to establish the synchronous denial boundary,
        // even when origin construction or a flow setup operation failed.
        using var publication = BenchCallOrigin.EnterPublication();
        try { _failure(this, error); }
        catch (Exception publicationFailure) { lock (_sync) _publicationFailure ??= publicationFailure; }
    }
    private void Validate(object key)
    { if (!ReferenceEquals(key, _ownerKey)) throw new InvalidOperationException("Owned operation has no matching lifetime authority."); }
    internal IDisposable EnterResumedPhysical(object key)
    {
        RequireActualPublication(key);
        return _origin.EnterPhysical();
    }
    internal void RecordActualEntry(object key)
    {
        Validate(key);
        if (!BenchCallOrigin.IsSynchronousOwned(_origin)) throw new InvalidOperationException("Actual entry requires this operation's exact synchronous body.");
        lock (_sync)
        {
            if (_adoptionClosed || _actualEntered) throw new InvalidOperationException("Actual operation entry is one-use.");
            _actualEntered = true;
        }
    }
    private void RequireActualPublication(object key)
    {
        Validate(key);
        if (!BenchCallOrigin.IsOwnedFlow(_origin)) throw new InvalidOperationException("Actual facts require the exact live owned body.");
    }
    internal void RecordActualReturn(object key, Exception? error)
    {
        RequireActualPublication(key);
        lock (_sync)
        {
            if (_adoptionClosed || !_actualEntered || _actualReturned) throw new InvalidOperationException("Actual return requires one prior entry and is one-use.");
            _actualReturned = true; _actualFailure = error;
        }
    }
    internal void RetainActualTask(object key, Task task)
    {
        RequireActualPublication(key); ArgumentNullException.ThrowIfNull(task);
        lock (_sync)
        {
            if (_adoptionClosed || !_actualEntered || _rawValueTaskRetained || _actualTask is not null) throw new InvalidOperationException("Returned work cannot be replaced.");
            _actualTask = task;
        }
    }
    internal void RetainRawValueTask(object key, ValueTask returned)
    {
        RequireActualPublication(key);
        lock (_sync)
        {
            if (_adoptionClosed || !_actualEntered || _rawValueTaskRetained || _actualTask is not null) throw new InvalidOperationException("Returned disposal cannot be replaced.");
            _rawValueTask = returned; _rawValueTaskRetained = true;
        }
    }
    internal Task AttachRetainedValueTask(object key)
    {
        RequireActualPublication(key);
        if (!BenchCallOrigin.IsSynchronousOwned(_origin))
            throw new InvalidOperationException("Disposal attachment requires the exact synchronous invocation boundary.");
        lock (_sync)
        {
            if (_adoptionClosed || !_rawValueTaskRetained || _attachmentAttempted || _actualTask is not null)
                throw new InvalidOperationException("Disposal attachment is one-use.");
            _attachmentAttempted = true;
            _rawAwaiter = _rawValueTask.ConfigureAwait(false).GetAwaiter();
            _actualTask = _attachedValueTask.Task;
        }
        try
        {
            // Source callbacks can restore EC or run later on a neutral thread.
            // Guard actual GetStatus/registration now and GetResult at delivery.
            using var publication = BenchCallOrigin.EnterPublication();
            if (_rawAwaiter.IsCompleted) CompleteReturnedValueTask();
            else _rawAwaiter.UnsafeOnCompleted(_completeRawValueTask);
            return _attachedValueTask.Task;
        }
        catch (Exception error) { lock (_sync) _attachmentFailure = error; throw; }
    }
    private void CompleteReturnedValueTask()
    {
        if (Interlocked.Exchange(ref _rawConsumptionClaimed, 1) != 0) return;
        using var publication = BenchCallOrigin.EnterPublication();
        Exception? resultFailure = null, scopeFailure = null;
        try
        {
            _launcher.BeforeSourceEntry(_kind);
            using var flowed = _sourceOrigin.EnterFlowed();
            lock (_sync) _rawConsumptionEntered = true;
            // Capture the source's own result before any scope restoration,
            // preserving both if restoration fails after GetResult throws.
            try { _rawAwaiter.GetResult(); }
            catch (Exception error) { resultFailure = error; lock (_sync) _rawResultFailure = error; }
            finally { lock (_sync) _rawResultReturned = true; }
            _launcher.BeforeSourceExit(_kind);
        }
        catch (Exception error)
        {
            scopeFailure = error;
            lock (_sync)
            {
                if (!_rawConsumptionEntered) _attachmentFailure ??= error;
                _sourceSupervisionFailure = error;
            }
        }
        finally { _sourceOrigin.Retire(); }
        var failure = resultFailure ?? scopeFailure;
        if (failure is null)
        {
            _ = _attachedValueTask.TrySetResult();
        }
        else
        {
            lock (_sync) _actualTaskFailure = failure;
            _ = _attachedValueTask.TrySetException(failure);
            _ = _attachedValueTask.Task.Exception;
        }
    }
}
