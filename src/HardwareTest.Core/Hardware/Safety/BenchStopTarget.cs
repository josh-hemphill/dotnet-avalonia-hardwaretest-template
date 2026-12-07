namespace HardwareTest.Core.Hardware.Safety;

// The target is private application composition, bound to one immutable owner.
// Returning a non-awaitable receipt prevents an async lambda binding as async
// void. Started asynchronous controls belong to pre-reserved registrar slots.
internal interface IBenchStopTarget
{
    BenchStopInitiation RequestStop(BenchStopContext context);
    BenchTargetRelease ReleaseResources();
}
public enum BenchControlKind { Cancellation, AbortRequest, Watchdog, Retirement }
// Started records control-starter entry, not RPC delivery or physical state.
// NoStart records a reserved slot which never entered that starter.
internal sealed record BenchControlOutcome(Guid Id, BenchControlKind Kind, bool Started, bool NoStart, Exception? Failure, bool OutcomeUnconfirmed = false);
internal sealed record BenchControlOwnershipOutcome(BenchControlOutcome Actual, bool OwnershipUnresolved, Exception? SupervisionFailure,
    Exception? ObservationFailure = null, Exception? FinalizationFailure = null)
{
    internal Guid Id => Actual.Id;
    internal BenchControlKind Kind => Actual.Kind;
    internal bool Started => Actual.Started;
    internal bool NoStart => Actual.NoStart;
    internal Exception? Failure => Actual.Failure;
}
internal sealed record BenchStopInitiationOutcome(Exception? Failure, IReadOnlyList<BenchControlObservation> Controls);

internal sealed class BenchControlObservation(Guid id, BenchControlKind kind, Task<BenchControlOutcome> completion, object publicationKey)
{
    private BenchControlOutcome? _current;
    private sealed class OwnershipChannel
    {
        internal readonly TaskCompletionSource<BenchControlOwnershipOutcome> Source = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly BenchCompletion<BenchControlOwnershipOutcome> Wait;
        internal OwnershipChannel() => Wait = new(Source.Task);
    }
    private readonly OwnershipChannel _ownership = new();
    private BenchControlOwnershipOutcome? _currentOwnership;
    private Exception? _notificationFailure;
    internal Exception? NotificationFailure => Volatile.Read(ref _notificationFailure);
    internal void RecordNotificationFailure(object key, Exception error)
    { if (!ReferenceEquals(key, _key)) throw new InvalidOperationException("Control notification has no publication authority."); _ = Interlocked.CompareExchange(ref _notificationFailure, error, null); }
    internal BenchControlOwnershipOutcome? CurrentOwnership => Volatile.Read(ref _currentOwnership);
    internal BenchCompletion<BenchControlOwnershipOutcome> Ownership => _ownership.Wait;
    internal BenchControlOwnershipOutcome PublishOwnership(object key, BenchControlOwnershipOutcome outcome)
    {
        if (!ReferenceEquals(key, _key)) throw new InvalidOperationException("Control ownership has no publication authority.");
        var prior = Interlocked.CompareExchange(ref _currentOwnership, outcome, null);
        if (prior is not null) return prior;
        _ = _ownership.Source.TrySetResult(outcome); return outcome;
    }
    internal Guid Id { get; } = id;
    internal BenchControlKind Kind { get; } = kind;
    internal BenchCompletion<BenchControlOutcome> Completion { get; } = new(completion);
    internal BenchControlOutcome? Current => Volatile.Read(ref _current);
    private BenchOwnedOperationObservation? _work;
    internal BenchOwnedOperationObservation Work => _work!;
    internal void BindWork(object key, BenchOwnedOperationObservation work)
    {
        if (!ReferenceEquals(key, _key) || _work is not null) throw new InvalidOperationException("Control work has no matching publication authority.");
        _work = work;
    }
    // Only the exact private slot owns the matching publication key.
    private readonly object _key = publicationKey;
    internal BenchControlOutcome RecoverMissingPublication(object key, BenchControlOutcome outcome)
    {
        if (!ReferenceEquals(key, _key)) throw new InvalidOperationException("Control observation has no publication authority.");
        return Interlocked.CompareExchange(ref _current, outcome, null) ?? outcome;
    }
    internal void Publish(object key, BenchControlOutcome outcome)
    {
        if (!ReferenceEquals(key, _key)) throw new InvalidOperationException("Control observation has no publication authority.");
        if (Interlocked.CompareExchange(ref _current, outcome, null) is not null)
            throw new InvalidOperationException("Control outcome is already terminal.");
    }
}
internal sealed class BenchStopInitiation
{
    private readonly object _key;
    private int _consumed;
    internal BenchStopInitiation(object key) => _key = key;
    internal bool Consume(object key) => ReferenceEquals(key, _key) && Interlocked.Exchange(ref _consumed, 1) == 0;
}

// Created by the coordinator BEFORE target entry. The fixed roster owns every
// accepted slot before any starter runs, including entry failure and no-start.
internal sealed class BenchStopContext
{
    internal const int MaximumControls = 8;
    private readonly object _sync = new();
    private readonly object _receiptKey = new();
    private readonly object _ownerKey;
    private readonly object _lifetimeOwner;
    private readonly BenchParticipantObservation? _observation;
    private readonly IBenchOwnedThreadLauncher _launcher;
    private readonly BenchOwnedOperation? _lifetimeEntry;
    private readonly Action<BenchControlOwnershipOutcome>? _ownershipPublished;
    private readonly List<BenchControlSlot> _slots = [];
    // Stable lifetime roster is independent of allocating aggregate projection.
    private BenchControlSlot[] _ownedSlots = [];
    private readonly Exception?[] _lifetimeUnusedCloseFailures = new Exception?[MaximumControls];
    private bool _frozen;
    private bool _prepared, _validationRecorded;
    private Exception? _validationFailure;
    private readonly Exception _missingReceipt = new InvalidOperationException("Target returned a missing, foreign or reused initiation receipt.");
    private BenchStopInitiationOutcome? _frozenOutcome;
    internal BenchStopContext(object ownerKey, object? lifetimeOwner = null, BenchParticipantObservation? observation = null, IBenchOwnedThreadLauncher? launcher = null, Action<BenchControlOwnershipOutcome>? ownershipPublished = null, BenchOwnedOperation? lifetimeEntry = null)
    {
        _lifetimeEntry = lifetimeEntry;
        _ownershipPublished = ownershipPublished;
        _ownerKey = ownerKey; _lifetimeOwner = lifetimeOwner ?? ownerKey; _observation = observation;
        _launcher = launcher ?? BenchOwnedThreadLauncher.Instance; Initiated = new(_receiptKey);
    }
    internal BenchStopInitiation Initiated { get; }

    internal IReadOnlyList<BenchControlSlot> ReserveAll(ReadOnlySpan<BenchControlKind> kinds)
    {
        EnsureEntry();
        return ReserveCore(kinds);
    }
    internal IReadOnlyList<BenchControlSlot> PrepareLifetimeControls(object ownerKey)
    {
        if (_lifetimeEntry is null || !ReferenceEquals(ownerKey, _ownerKey))
            throw new InvalidOperationException("Only the exact lifetime preparer may own this fixed control roster.");
        return ReserveCore([BenchControlKind.Cancellation, BenchControlKind.AbortRequest, BenchControlKind.Watchdog]);
    }
    internal Task<BenchControlOwnershipOutcome[]> JoinPreparedLifetimeControls(object ownerKey)
    {
        if (_lifetimeEntry is null || !ReferenceEquals(ownerKey, _ownerKey) || !_prepared)
            throw new InvalidOperationException("Only the exact prepared lifetime may retain its fixed control join.");
        return JoinControls(_ownedSlots);
    }
    internal Exception? CloseLifetimeUnusedControls(object ownerKey)
    {
        if (_lifetimeEntry is null || !ReferenceEquals(ownerKey, _ownerKey))
            throw new InvalidOperationException("Unused lifetime controls have no matching owner.");
        lock (_sync)
        {
            _frozen = true;
            for (var index = 0; index < _ownedSlots.Length; index++)
            {
                try { _ownedSlots[index].SettleNoStartIfReserved(_receiptKey); }
                catch (Exception error) { _lifetimeUnusedCloseFailures[index] ??= error; }
            }
            // Every slot is independently closed before projecting failures.
            // Retain the bounded originals even if aggregate allocation fails.
            var failures = _lifetimeUnusedCloseFailures.OfType<Exception>().ToArray();
            return failures.Length switch { 0 => null, 1 => failures[0], _ => new AggregateException("Unused lifetime control closure failed.", failures) };
        }
    }
    private IReadOnlyList<BenchControlSlot> ReserveCore(ReadOnlySpan<BenchControlKind> kinds)
    {
        if (kinds.Length > MaximumControls) throw new InvalidOperationException("Stop control capacity exceeded before any start.");
        var owned = kinds.ToArray();
        if (owned.Any(kind => !Enum.IsDefined(kind))) throw new ArgumentOutOfRangeException(nameof(kinds));
        lock (_sync)
        {
            if (_frozen || _prepared) throw new InvalidOperationException("Stop control roster is already frozen or prepared.");
            var slots = owned.Select(kind => new BenchControlSlot(this, _receiptKey, kind)).ToArray();
            var observations = Array.AsReadOnly(slots.Select(slot => slot.Observation).ToArray());
            _ownedSlots = slots;
            _slots.AddRange(slots); _prepared = true;
            _observation?.PublishReservedControls(_ownerKey, observations);
            return Array.AsReadOnly(slots);
        }
    }
    internal void Start(BenchControlSlot slot, Func<Task> starter)
    {
        EnsureEntry();
        ArgumentNullException.ThrowIfNull(starter);
        lock (_sync)
        {
            if (_frozen || !_slots.Contains(slot) || !slot.TryClaim(_receiptKey))
                throw new InvalidOperationException("Stop control slot cannot be started or reused.");
            slot.SetStarter(_receiptKey, starter);
        }
        // Slot/TCS was already owned at Reserve. Starting the worker cannot
        // introduce a fallible after-launch registration gap.
        slot.StartOwned(_receiptKey);
    }
    private void EnsureEntry()
    {
        var allowed = _lifetimeEntry is not null ? _lifetimeEntry.IsCurrentSynchronousOwner
            : _observation is null ? !BenchCallOrigin.DeniesNewAuthority : BenchCallOrigin.IsSynchronousTarget(_lifetimeOwner);
        if (!allowed) throw new InvalidOperationException("Only the exact live synchronous target entry can prepare or start these controls.");
    }
    private static async Task RunControl(BenchControlSlot slot, Func<Task> starter, object key, BenchOwnedOperation operation)
    {
        Exception? actualFailure = null, supervisionFailure = null; Task? returned = null;
        operation.RecordActualEntry(key); var started = true;
        try { returned = starter() ?? throw new InvalidOperationException("Control starter returned no owned task."); }
        catch (Exception error) { actualFailure = error; }
        // The returned task is the remaining obligation. Drop the one-use
        // starter and its unrelated captures before an indefinitely held await.
        finally { _ = Interlocked.Exchange(ref starter, null!); }
        // Slot storage owns the returned task before fallible observation or
        // adoption bookkeeping. Its independent join survives a failed frame.
        if (returned is not null) slot.RetainReturnedTask(key, returned);
        try
        {
            if (returned is not null) operation.RetainActualTask(key, returned);
            operation.RecordActualReturn(key, actualFailure);
        }
        catch (Exception error) { supervisionFailure = error; }
        if (returned is not null)
        {
            try { await returned.ConfigureAwait(false); }
            catch (Exception error) { actualFailure = returned.Exception is { InnerExceptions.Count: > 1 } all ? all : error; }
        }
        slot.Settle(key, started, noStart: false, actualFailure);
        if (supervisionFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(supervisionFailure).Throw();
    }
    internal BenchStopInitiationOutcome Freeze(object ownerKey, BenchStopInitiation? receipt, Exception? entryFailure)
    {
        if (!ReferenceEquals(ownerKey, _ownerKey)) throw new InvalidOperationException("Stop freeze has no owner authority.");
        lock (_sync)
        {
            if (_frozen) throw new InvalidOperationException("Stop context was already frozen.");
            return FreezeCore(receipt, entryFailure);
        }
    }
    internal BenchStopInitiationOutcome RecoverFrozen(object ownerKey, BenchStopInitiation? receipt, Exception? entryFailure)
    {
        if (!ReferenceEquals(ownerKey, _ownerKey)) throw new InvalidOperationException("Stop recovery has no owner authority.");
        lock (_sync) return _frozenOutcome ?? FreezeCore(receipt, entryFailure);
    }
    private BenchStopInitiationOutcome FreezeCore(BenchStopInitiation? receipt, Exception? entryFailure)
    {
        IReadOnlyList<BenchControlObservation> controls;
        try { controls = Array.AsReadOnly(_slots.Select(slot => slot.Observation).ToArray()); }
        catch
        {
            // Even an unavailable aggregate cannot abandon an accepted unused
            // slot. Every started slot independently observes its exact work.
            foreach (var slot in _ownedSlots) slot.SettleNoStartIfReserved(_receiptKey);
            throw;
        }
        if (!_validationRecorded)
        {
            _validationFailure = entryFailure;
            if (_validationFailure is null && (receipt is null || !receipt.Consume(_receiptKey))) _validationFailure = _missingReceipt;
            _validationRecorded = true;
        }
        // Record validation once. A later allocation/publication failure may
        // recover the same result without consuming or refreezing its receipt.
        var outcome = new BenchStopInitiationOutcome(_validationFailure, controls);
        foreach (var slot in _ownedSlots) slot.SettleNoStartIfReserved(_receiptKey);
        _frozenOutcome = outcome; _frozen = true; return outcome;
    }
    internal Task<BenchControlOwnershipOutcome[]> JoinOwnedControls(object ownerKey)
    {
        if (!ReferenceEquals(ownerKey, _ownerKey)) throw new InvalidOperationException("Stop drain has no owner authority.");
        lock (_sync)
        {
            if (!_frozen) throw new InvalidOperationException("Stop initiation must freeze before drain.");
            return JoinControls([.. _slots]);
        }
    }
    private Task<BenchControlOwnershipOutcome[]> JoinControls(BenchControlSlot[] slots)
        => Task.WhenAll(slots.Select(slot => slot.JoinOwnedOwnership(_receiptKey)));
    internal sealed class BenchControlSlot
    {
        private readonly BenchStopContext _owner;
        private readonly TaskCompletionSource<BenchControlOutcome> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _publication = new();
        private int _state; // 0 reserved, 1 start committed, 2 terminal.
        private bool _acceptedStart;
        private Func<Task>? _starter;
        private Task? _returnedTask;
        private readonly Exception _missingOutcome = new InvalidOperationException("Actual control result publication is unconfirmed; inspect its owned work diagnostics.");
        private readonly BenchControlOutcome _noStartOutcome;
        private readonly BenchOwnedOperation _work;
        private readonly Task<BenchControlOwnershipOutcome> _ownershipTask;
        private readonly BenchCallOrigin _observerOrigin = new(BenchOriginKind.Teardown);
        internal BenchControlObservation Observation { get; }
        internal BenchControlSlot(BenchStopContext owner, object key, BenchControlKind kind)
        {
            _owner = owner; Validate(key);
            Observation = new(Guid.NewGuid(), kind, _completion.Task, _publication);
            _noStartOutcome = new(Observation.Id, kind, false, true, null);
            _work = new(key, BenchOwnedWorkKind.Control, operation => RunControl(this, TakeStarter(key), key, operation),
                (operation, failure) =>
                {
                    _starter = null;
                    var fact = operation.Current;
                    // Entered work has its own known actual result or an
                    // explicitly unconfirmed fallback at the owned join.
                    if (Observation.Current is not null || _returnedTask is not null || fact.ActualEntered) return;
                    Settle(key, started: false, noStart: false, failure);
                }, BenchOriginKind.StopControl, owner._lifetimeOwner, launcher: owner._launcher);
            Observation.BindWork(_publication, _work.Observation);
            // Retain the final per-slot observer before this slot is exposed
            // or any starter can run. Aggregate joins consume this exact task.
            _ownershipTask = (Task<BenchControlOwnershipOutcome>)BenchCallOrigin.PrepareObserver(() => ObserveOwnedOwnership(key));
        }
        internal void SetStarter(object key, Func<Task> starter) { Validate(key); _starter = starter; }
        private Func<Task> TakeStarter(object key)
        { Validate(key); var starter = _starter ?? throw new InvalidOperationException("Control starter was not transferred."); _starter = null; return starter; }
        internal void RetainReturnedTask(object key, Task task) { Validate(key); _returnedTask = task; }
        internal void StartOwned(object key) { Validate(key); _work.Start(key); }
        private void Validate(object key)
        { if (!ReferenceEquals(key, _owner._receiptKey)) throw new InvalidOperationException("Stop slot has no owner authority."); }
        internal bool TryClaim(object key)
        {
            Validate(key);
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0) return false;
            _acceptedStart = true; return true;
        }
        internal void Start(Func<Task> starter) => _owner.Start(this, starter);
        internal Task<BenchControlOutcome> GetOwnedTerminal(object key) { Validate(key); return _completion.Task; }
        internal Task GetOwnedWorkTerminal(object key) { Validate(key); return _work.JoinOwnedCompletion(key); }
        internal void SettleNoStartIfReserved(object key)
        {
            Validate(key);
            if (Interlocked.CompareExchange(ref _state, 2, 0) == 0)
            {
                // Publish the exact preowned result before waking its independent
                // observer. Closing remains mandatory if publication fails.
                try { Publish(_noStartOutcome); }
                finally
                {
                    _work.CompleteWithoutStart(key);
                    _owner._launcher.AfterUnusedWorkClosed(BenchOwnedWorkKind.Control);
                }
            }
        }
        internal void Settle(object key, bool started, bool noStart, Exception? failure, bool outcomeUnconfirmed = false)
        {
            Validate(key);
            var outcome = new BenchControlOutcome(Observation.Id, Observation.Kind, started, noStart, failure, outcomeUnconfirmed);
            if (Interlocked.CompareExchange(ref _state, 2, 1) != 1)
                throw new InvalidOperationException("Control completion has no claimed owner.");
            Publish(outcome);
        }
        private void Publish(BenchControlOutcome outcome)
        {
            Observation.Publish(_publication, outcome);
            _ = _completion.TrySetResult(outcome);
        }
        internal Task<BenchControlOwnershipOutcome> JoinOwnedOwnership(object key)
        { Validate(key); return _ownershipTask; }
        private async Task<BenchControlOwnershipOutcome> ObserveOwnedOwnership(object key)
        {
            Validate(key);
            await GetOwnedWorkTerminal(key).ConfigureAwait(false);
            IDisposable? flowed = null; BenchControlOwnershipOutcome? outcome = null;
            Exception? observationFailure = null, finalizationFailure = null;
            try
            {
                using (BenchCallOrigin.EnterPublication())
                {
                    _owner._launcher.BeforeObserverEntry(BenchOwnedWorkKind.Control);
                    flowed = _observerOrigin.EnterFlowed();
                }
                outcome = await ProjectOwnedOwnership().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                observationFailure = error;
                // Scope setup may fail before projection. Recover from the
                // same phase-aware actual facts and exact retained Task; no
                // starter or failed observer hook is invoked again.
                try { outcome = await ProjectOwnedOwnership().ConfigureAwait(false); }
                catch (Exception recoveryFailure) { observationFailure = new AggregateException(error, recoveryFailure); }
            }
            finally
            {
                using var publication = BenchCallOrigin.EnterPublication();
                try { _owner._launcher.BeforeObserverExit(BenchOwnedWorkKind.Control); }
                catch (Exception error) { finalizationFailure = error; }
                finally
                {
                    try { flowed?.Dispose(); }
                    catch (Exception error)
                    { finalizationFailure = finalizationFailure is null ? error : new AggregateException(finalizationFailure, error); }
                    finally { _observerOrigin.Retire(); }
                }
            }
            using var finalPublication = BenchCallOrigin.EnterPublication();
            if (outcome is null)
            {
                var work = _work.Current;
                var actual = RecoverActualOutcome(work, null); _ = _completion.TrySetResult(actual);
                outcome = new(actual, true, work.PublicationFailure ?? work.SupervisorFailure);
            }
            if (observationFailure is not null || finalizationFailure is not null)
                outcome = outcome with { OwnershipUnresolved = true, ObservationFailure = observationFailure, FinalizationFailure = finalizationFailure };
            // This is the sole final publisher, AFTER scope restoration/retirement.
            var published = Observation.PublishOwnership(_publication, outcome);
            try { _owner._ownershipPublished?.Invoke(published); }
            catch (Exception error) { Observation.RecordNotificationFailure(_publication, error); throw; }
            return published;
        }
        private BenchControlOutcome RecoverActualOutcome(BenchOwnedOperationSnapshot work, Exception? returnedFailure)
        {
            var actual = Observation.Current;
            if (actual is null)
            {
                // Owned supervision is terminal, so a missing actual receipt is
                // an explicit unknown outcome, not an unbounded TCS wait.
                var actualKnown = !work.ActualEntered || (work.ActualReturned && !work.ReturnedOwnershipUnresolved);
                var rejectionFailure = !work.ActualEntered && _acceptedStart
                    ? work.Handoff == BenchOwnedHandoffState.Rejected
                        ? work.LauncherFailure ?? work.PreparationFailure
                        : work.SupervisorFailure ?? work.BodyTaskFailure
                    : null;
                actual = new(Observation.Id, Observation.Kind, work.ActualEntered, !_acceptedStart,
                    actualKnown ? returnedFailure ?? work.ActualFailure ?? rejectionFailure
                        : returnedFailure ?? work.ActualFailure ?? work.PublicationFailure ?? work.SupervisorFailure ?? _missingOutcome,
                    !actualKnown);
                actual = Observation.RecoverMissingPublication(_publication, actual);
            }
            return actual;
        }
        private async Task<BenchControlOwnershipOutcome> ProjectOwnedOwnership()
        {
            var work = Observation.Work.Current;
            Exception? returnedFailure = null; var retained = _returnedTask;
            if (retained is not null)
            {
                try { await retained.ConfigureAwait(false); }
                catch (Exception error) { returnedFailure = retained.Exception is { InnerExceptions.Count: > 1 } all ? all : error; }
            }
            var actual = RecoverActualOutcome(work, returnedFailure);
            _ = _completion.TrySetResult(actual);
            var final = new BenchControlOwnershipOutcome(actual, actual.OutcomeUnconfirmed || work.ReturnedOwnershipUnresolved,
                work.PublicationFailure ?? work.SupervisorFailure);
            return final;
        }
    }
}
