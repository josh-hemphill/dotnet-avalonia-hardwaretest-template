namespace HardwareTest.Core.Hardware.Safety;

internal sealed partial class BenchSafetyCoordinator
{
    // The token never exposes its target or an origin constructor. All facts
    // which permit release remain in the parent's private participant state.
    internal sealed class Lifetime
    {
        private readonly BenchSafetyCoordinator _owner;
        private readonly TaskCompletionSource<BenchLifetimeInitialization> _initialization = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<BenchLifetimeSettlementFact> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<BenchLifetimeInvocationRegistration> _invocationReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Participant Participant { get; }
        internal Lease OriginalAdmission { get; }
        internal long Epoch { get; }
        internal long RetirementGraceTicks { get; }
        internal BenchLifetimeRetirementSignal Retirement { get; }
        internal BenchOwnedOperation Work { get; }
        internal BenchStopContext FixedControls { get; }
        private readonly Task<BenchControlOwnershipOutcome[]> _controlsTask;
        internal BenchLifetimeContext Context { get; }
        internal BenchCallOrigin ObserverOrigin { get; } = new(BenchOriginKind.Teardown);
        internal Exception MissingRetirement { get; } = new InvalidOperationException("Lifetime work ended without positive resource retirement.");
        internal Exception MissingInitialization { get; } = new InvalidOperationException("Lifetime ended before initialization.");
        internal Exception InitializationAdmissionClosed { get; } = new InvalidOperationException("The startup admission closed before initialization settled.");
        internal Exception UnknownOwnership { get; } = new InvalidOperationException("Lifetime work has unresolved returned ownership.");
        internal BenchCompletion<BenchLifetimeInitialization> Initialization { get; }
        internal BenchCompletion<BenchLifetimeSettlementFact> Completion { get; }
        internal Lifetime(BenchSafetyCoordinator owner, Participant participant, Lease admission,
            long epoch, long retirementGraceTicks, object key, object identity)
        {
            _owner = owner; Participant = participant; OriginalAdmission = admission; Epoch = epoch;
            RetirementGraceTicks = retirementGraceTicks; Retirement = new(key);
            Work = new(key, BenchOwnedWorkKind.Lifetime, operation => owner.InvokeLifetime(this, operation),
                (operation, error) => { /* Exact work retains phase-specific faults. */ }, BenchOriginKind.StopControl, identity, launcher: owner._launcher);
            FixedControls = new(key, identity, launcher: owner._launcher,
                ownershipPublished: outcome => owner.ReportLifetimeControl(this, outcome), lifetimeEntry: Work);
            var controls = FixedControls.PrepareLifetimeControls(key);
            _controlsTask = FixedControls.JoinPreparedLifetimeControls(key);
            Context = new(owner, this, controls, _controlsTask, _invocationReady.Task); Completion = new(_completion.Task); Initialization = new(_initialization.Task);
        }
        internal BenchLifetimeStartResult TryStart(Lease admission) => _owner.TryStartLifetime(this, admission);
        internal void CancelStartup() => _owner.CancelLifetimeStartup(this);
        internal IDisposable AcquireActivity(Lease admission) => Participant.AcquireActivity(admission);
        internal BenchLifetimeSettlementFact Current => _owner.ReadLifetime(this);
        internal BenchLifetimeSettlementFact? Completed => _completion.Task.IsCompletedSuccessfully ? _completion.Task.GetAwaiter().GetResult() : null;
        internal Task<BenchControlOwnershipOutcome[]> JoinOwnedControls(object key)
        {
            if (!ReferenceEquals(key, _owner._tokenKey)) throw new InvalidOperationException("Control ownership has no root join authority.");
            return _controlsTask;
        }
        internal void PublishInvocationRegistration(object key, BenchLifetimeInvocationRegistration value)
        {
            if (!ReferenceEquals(key, _owner._tokenKey)) throw new InvalidOperationException("Invocation registration has no root authority.");
            _ = _invocationReady.TrySetResult(value);
        }
        internal void PublishInitialization(object key, BenchLifetimeInitialization value)
        {
            if (!ReferenceEquals(key, _owner._tokenKey)) throw new InvalidOperationException("Initialization has no publication authority.");
            _ = _initialization.TrySetResult(value);
        }
        internal void PublishCompletion(object key, BenchLifetimeSettlementFact value)
        {
            if (!ReferenceEquals(key, _owner._tokenKey)) throw new InvalidOperationException("Lifetime completion has no publication authority.");
            _ = _completion.TrySetResult(value);
        }
    }

    internal Lifetime RegisterLifetime(Lease admission, IBenchLifetimeTarget target, TimeSpan retirementGrace)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (DeniesOrdinaryAuthority) throw new InvalidOperationException("Callback contexts cannot register a process lifetime.");
        // All fallible role/observer preparation precedes ownership transfer.
        // No target method or process operation runs in this preparation.
        if (retirementGrace <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(retirementGrace));
        var graceTicks = checked((long)Math.Ceiling(retirementGrace.TotalSeconds * System.Diagnostics.Stopwatch.Frequency));
        if (graceTicks <= 0) throw new ArgumentOutOfRangeException(nameof(retirementGrace));
        var epoch = _writer.OpenEpoch;
        var participant = new Participant(this, _tokenKey, Guid.NewGuid());
        var state = new ParticipantState(this, participant.Id, target, _tokenKey);
        var lifetime = new Lifetime(this, participant, admission, epoch, graceTicks, _tokenKey, state.LifetimeOwner);
        state.Lifetime = lifetime; participant.SetObservation(_tokenKey, state.Observation);
        try
        {
            _launcher.BeforeObserverRegistration(BenchOwnedWorkKind.Lifetime);
            var observer = BenchCallOrigin.PrepareObserver(() => state.LifetimeObserver = ObserveLifetime(state));
            if (observer.IsCompleted) throw state.LifetimeObserverFailure ?? new InvalidOperationException("Lifetime observer failed before transfer.");
            lock (_sync)
            {
                RequireAdmission(admission);
                if (epoch != _writer.OpenEpoch) throw new InvalidOperationException("Startup epoch changed before transfer.");
                if (_participants.Count >= MaximumParticipants) throw new InvalidOperationException("Bench participant capacity exceeded.");
                _ = participant.GetHashCode(); // Precompute identity before the target transfers.
                try { AcceptedTargets.Add(target, new object()); }
                catch (ArgumentException error) { throw new InvalidOperationException("The exact target already transferred its lifetime ownership.", error); }
                state.LifetimeStartupActivity = true; state.Activities = 1;
                state.Observation.PublishActivities(_tokenKey, state.Activities);
                _participants.Add(participant, state); state.LifetimeAccepted = true;
            }
            return lifetime;
        }
        catch
        {
            // Still-unaccepted wrappers belong to the caller. Settle only the
            // preowned bookkeeping obligations; never invoke its release here.
            if (!state.LifetimeAccepted)
            {
                try { CloseUnusedLifetime(state); }
                finally { CloseUnusedTargetRelease(state); }
            }
            throw;
        }
    }

    private BenchLifetimeStartResult TryStartLifetime(Lifetime lifetime, Lease admission)
    {
        if (DeniesOrdinaryAuthority) throw new InvalidOperationException("Callback contexts cannot commit startup.");
        if (!ReferenceEquals(admission, lifetime.OriginalAdmission)) return BenchLifetimeStartResult.InvalidAdmission;
        ParticipantState state;
        lock (_sync)
        {
            if (!_participants.TryGetValue(lifetime.Participant, out state!) || !ReferenceEquals(state.Lifetime, lifetime))
            {
                return lifetime.Completed?.Start switch
                {
                    BenchLifetimeStartState.NeverStarted => BenchLifetimeStartResult.ClosedBeforeCommit,
                    BenchLifetimeStartState.StartCommitted or BenchLifetimeStartState.LaunchNotEntered => BenchLifetimeStartResult.AlreadyCommitted,
                    _ => BenchLifetimeStartResult.InvalidAdmission
                };
            }

            if (state.LifetimeStart is BenchLifetimeStartState.StartCommitted or BenchLifetimeStartState.LaunchNotEntered)
                return BenchLifetimeStartResult.AlreadyCommitted;
            if (state.LifetimeStart == BenchLifetimeStartState.NeverStarted)
                return BenchLifetimeStartResult.ClosedBeforeCommit;
            if (!ReferenceEquals(admission, lifetime.OriginalAdmission) || !ReferenceEquals(_current, admission))
                return BenchLifetimeStartResult.InvalidAdmission;
            if (_closing || _stopping is not null || !admission.Grant.TryCommit())
            { state.LifetimeStart = BenchLifetimeStartState.NeverStarted; }
            else
            {
                state.LifetimeStart = BenchLifetimeStartState.StartCommitted;
            }
        }
        if (state.LifetimeStart == BenchLifetimeStartState.NeverStarted)
        { CloseUnusedLifetime(state); return BenchLifetimeStartResult.ClosedBeforeCommit; }
        lifetime.Work.Start(_tokenKey); return BenchLifetimeStartResult.Committed;
    }

    private ParticipantState RequireLifetime(Lifetime lifetime)
    {
        if (!_participants.TryGetValue(lifetime.Participant, out var state) || !ReferenceEquals(state.Lifetime, lifetime))
            throw new InvalidOperationException("This exact lifetime is not registered with this owner.");
        return state;
    }
    private BenchLifetimeSettlementFact ReadLifetime(Lifetime lifetime)
    {
        lock (_sync)
        {
            if (_participants.TryGetValue(lifetime.Participant, out var state) && ReferenceEquals(state.Lifetime, lifetime))
                return SnapshotLifetime(state);
            return lifetime.Completed is { } completed ? completed with { Work = lifetime.Work.Current }
                : throw new InvalidOperationException("This lifetime has not published its retained completion.");
        }
    }
    internal void ReportLifetimeInitialization(Lifetime lifetime, Exception? failure)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_sync)
        {
            var state = RequireReportingLifetime(lifetime);
            if (state.LifetimeInitializationSettled || state.LifetimeInitializationSuccessRequested)
                throw new InvalidOperationException("Initialization is one-way.");
            if (failure is null)
            {
                if (!InitializationSourceOpen(state)) throw lifetime.InitializationAdmissionClosed;
                state.LifetimeInitializationSuccessRequested = true;
                // External success waits until its exact returned Task and fixed
                // roster are owned, including success requested by the prolog.
                if (state.LifetimeInvocationRegistered) PublishRequestedLifetimeInitialization(state, now);
                return;
            }
            state.LifetimeInitializationSettled = true;
            state.LifetimeInitializationFailure = failure;
            CloseLifetimeOrdinary(state);
            lifetime.Retirement.Request(_tokenKey, RetirementDeadline(lifetime, now));
            lifetime.PublishInitialization(_tokenKey, new(false, failure));
        }
    }
    private bool InitializationSourceOpen(ParticipantState state)
    {
        var lifetime = state.Lifetime!;
        return !_closing && _stopping is null && !state.LifetimeOrdinaryClosed && !state.ResourceRetired
            && state.LifetimeBookkeepingFailure is null && !lifetime.Retirement.Current.Requested
            && ReferenceEquals(_current, lifetime.OriginalAdmission) && lifetime.OriginalAdmission.StartupSourceStillOpen(_tokenKey);
    }
    private void PublishRequestedLifetimeInitialization(ParticipantState state, long now)
    {
        if (state.LifetimeInitializationSettled || !state.LifetimeInitializationSuccessRequested) return;
        if (!InitializationSourceOpen(state))
        {
            CloseLifetimeOrdinary(state);
            state.Lifetime!.Retirement.Request(_tokenKey, RetirementDeadline(state.Lifetime, now));
            SettleMissingLifetimeInitialization(state, state.Lifetime.InitializationAdmissionClosed); return;
        }
        // Registration proves retention, not a live Host body. A known-terminal
        // Task cannot publish ready; terminal handling below preserves its exact
        // error before settling the negative result, independently of controls.
        if (state.LifetimeActualTask is not { IsCompleted: false })
        {
            CloseLifetimeOrdinary(state);
            state.Lifetime!.Retirement.Request(_tokenKey, RetirementDeadline(state.Lifetime, now));
            return;
        }
        state.LifetimeInitializationSettled = true; ReleaseStartupActivity(state);
        state.Lifetime!.PublishInitialization(_tokenKey, new(true, null));
    }
    internal void ReportLifetimeRetirement(Lifetime lifetime)
    {
        lock (_sync)
        {
            var state = RequireReportingLifetime(lifetime);
            if (state.LifetimeStart != BenchLifetimeStartState.StartCommitted)
                throw new InvalidOperationException("A nonlaunch outcome is owned by the root observer.");
            if (state.LifetimeRetirementReported) throw new InvalidOperationException("Resource retirement is one-way.");
            CloseLifetimeOrdinary(state);
            state.LifetimeRetirementReported = true;
            // The reporting body is still retained. Release eligibility also
            // requires its actual task, fixed controls and observer to return.
            state.ResourceRetired = true; state.Observation.PublishResourceRetired(_tokenKey);
        }
        ScheduleReadyReleases();
    }
    private ParticipantState RequireReportingLifetime(Lifetime lifetime)
    {
        var state = RequireLiveLifetime(lifetime);
        if (state.ReleaseClaimed && state.Release?.Kind != BenchParticipantReleaseKind.BlockedByLifetime)
            throw new InvalidOperationException("Reporting requires the exact still-live lifetime work.");
        return state;
    }
    private ParticipantState RequireLiveLifetime(Lifetime lifetime)
    {
        var state = RequireLifetime(lifetime);
        if (!lifetime.Work.IsCurrentOwnedFlow || state.LifetimeObserverJoined || state.LifetimeWorkJoined
            || state.LifetimeReportingClosed || state.LifetimeActualTask is { IsCompleted: true }
            || (state.LifetimeActualTask is null && !lifetime.Work.IsCurrentSynchronousOwner))
        {
            throw new InvalidOperationException("The exact actual lifetime body no longer owns this operation.");
        }

        return state;
    }
    internal void RequireLifetimeControlJoin(Lifetime lifetime)
    {
        lock (_sync) _ = RequireLiveLifetime(lifetime);
    }
    internal void RequireLifetimeInvocationWait(Lifetime lifetime)
    {
        lock (_sync)
        {
            var state = RequireLifetime(lifetime);
            if (!lifetime.Work.IsCurrentOwnedFlow || state.LifetimeReportingClosed || state.LifetimeWorkJoined
                || state.LifetimeObserverJoined || state.LifetimeActualTask is { IsCompleted: true })
            {
                throw new InvalidOperationException("Invocation registration belongs to the exact still-live lifetime flow.");
            }
        }
    }
    private static bool OrdinaryOwnershipClosed(ParticipantState state)
        => state.ResourceRetired || state.ReleaseClaimed || state.LifetimeOrdinaryClosed
            || (state.LifetimeInvocationRegistered && state.LifetimeActualTask is { IsCompleted: true });
    private void CloseLifetimeOrdinary(ParticipantState state)
    {
        state.LifetimeOrdinaryClosed = true;
        _current?.RetireGrant(_tokenKey);
    }
    private void ReleaseStartupActivity(ParticipantState state)
    {
        if (!state.LifetimeStartupActivity) return;
        state.LifetimeStartupActivity = false; state.Activities--;
        state.Observation.PublishActivities(_tokenKey, state.Activities);
    }

    private async Task InvokeLifetime(Lifetime lifetime, BenchOwnedOperation operation)
    {
        ParticipantState state;
        lock (_sync) state = RequireLifetime(lifetime);
        operation.RecordActualEntry(_tokenKey);
        try
        {
            var actual = ((IBenchLifetimeTarget)state.Target).RunLifetimeAsync(lifetime.Context)
                ?? throw new InvalidOperationException("Lifetime invocation returned no owned task.");
            // Retain before fallible adoption. Publish the reference at the same
            // gate used by guarded asynchronous context consumers.
            Volatile.Write(ref state.LifetimeActualTask, actual);
            lock (_sync) state.LifetimeActualTask = actual;
        }
        catch (Exception error) { state.LifetimeInvocationFailure = error; }
        try
        {
            if (state.LifetimeActualTask is { } actual) operation.RetainActualTask(_tokenKey, actual);
            operation.RecordActualReturn(_tokenKey, state.LifetimeInvocationFailure);
            _ = lifetime.FixedControls.Freeze(_tokenKey, lifetime.FixedControls.Initiated, state.LifetimeInvocationFailure);
        }
        catch (Exception error) { state.LifetimeBookkeepingFailure = error; }
        finally
        {
            try
            {
                var unusedFailure = lifetime.FixedControls.CloseLifetimeUnusedControls(_tokenKey);
                state.LifetimeBookkeepingFailure ??= unusedFailure;
            }
            catch (Exception error) { state.LifetimeBookkeepingFailure ??= error; }
            finally
            {
                var registrationTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                lock (_sync)
                {
                    var registration = new BenchLifetimeInvocationRegistration(state.LifetimeActualTask is not null
                        && state.LifetimeBookkeepingFailure is null && state.LifetimeInvocationFailure is null,
                        state.LifetimeBookkeepingFailure ?? state.LifetimeInvocationFailure);
                    state.LifetimeInvocationRegistered = registration.Registered;
                    if (!registration.Registered)
                    {
                        CommitLifetimeBlock(state, new(state.Id, registration.Failure ?? lifetime.UnknownOwnership,
                            BenchParticipantReleaseKind.BlockedByLifetime), registrationTimestamp);
                    }
                    else
                    {
                        PublishRequestedLifetimeInitialization(state, registrationTimestamp);
                    }
                    lifetime.PublishInvocationRegistration(_tokenKey, registration);
                }
            }
        }
        ScheduleReadyReleases();
        if (state.LifetimeActualTask is { } retained)
        {
            try { await retained.ConfigureAwait(false); }
            catch (Exception error) { state.LifetimeInvocationFailure = retained.Exception is { InnerExceptions.Count: > 1 } all ? all : error; }
        }
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_sync)
        {
            state.LifetimeReportingClosed = true;
            CloseLifetimeOrdinary(state);
            if (!state.LifetimeRetirementReported)
                lifetime.Retirement.Request(_tokenKey, RetirementDeadline(lifetime, now));
            SettleMissingLifetimeInitialization(state, state.LifetimeBookkeepingFailure ?? state.LifetimeInvocationFailure ?? lifetime.MissingInitialization);
            if (state.LifetimeBookkeepingFailure is { } earlyBookkeeping)
                CommitLifetimeBlock(state, new(state.Id, earlyBookkeeping, BenchParticipantReleaseKind.BlockedByLifetime), now);
            else if (!state.LifetimeRetirementReported)
                CommitLifetimeBlock(state, new(state.Id, state.LifetimeInvocationFailure ?? lifetime.MissingRetirement, BenchParticipantReleaseKind.BlockedByLifetime), now);
        }
        ScheduleReadyReleases();
        _ = await lifetime.JoinOwnedControls(_tokenKey).ConfigureAwait(false);
        if (state.LifetimeBookkeepingFailure is { } bookkeeping) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(bookkeeping).Throw();
    }

    private async Task ObserveLifetime(ParticipantState state)
    {
        var lifetime = state.Lifetime!; IDisposable? flowed = null;
        try
        {
            _ = await lifetime.Work.JoinOwnedCompletion(_tokenKey).ConfigureAwait(false);
            state.LifetimeWorkJoined = true;
            if (!lifetime.Work.Current.ActualEntered)
            {
                var unusedFailure = lifetime.FixedControls.CloseLifetimeUnusedControls(_tokenKey);
                state.LifetimeBookkeepingFailure ??= unusedFailure;
            }
            // Independent retained references survive failed task adoption.
            if (state.LifetimeActualTask is { } actual)
            {
                try { await actual.ConfigureAwait(false); }
                catch (Exception error) { state.LifetimeInvocationFailure ??= actual.Exception is { InnerExceptions.Count: > 1 } all ? all : error; }
            }
            try { state.LifetimeControls = Array.AsReadOnly(await lifetime.JoinOwnedControls(_tokenKey).ConfigureAwait(false)); }
            catch (Exception error) { state.LifetimeBookkeepingFailure ??= error; }
            using var publication = BenchCallOrigin.EnterPublication();
            _launcher.BeforeObserverEntry(BenchOwnedWorkKind.Lifetime); flowed = lifetime.ObserverOrigin.EnterFlowed();
        }
        catch (Exception error) { state.LifetimeObserverFailure = error; }
        finally
        {
            using var publication = BenchCallOrigin.EnterPublication();
            try { _launcher.BeforeObserverExit(BenchOwnedWorkKind.Lifetime); }
            catch (Exception error) { state.LifetimeObserverExitFailure = error; }
            finally
            {
                try { flowed?.Dispose(); }
                catch (Exception error) { state.LifetimeRestorationFailure = error; }
                finally { lifetime.ObserverOrigin.Retire(); }
            }
        }
        var completionTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_sync)
        {
            state.LifetimeObserverJoined = true;
            var work = lifetime.Work.Current;
            if (!work.ActualEntered && (work.Handoff is BenchOwnedHandoffState.NotStarted or BenchOwnedHandoffState.Rejected or BenchOwnedHandoffState.WorkerOwned)
                && !work.ActualTaskPending && !work.ReturnedOwnershipUnresolved
                && state.LifetimeWorkJoined && state.LifetimeControls is not null
                && state.LifetimeControls.All(control => !control.OwnershipUnresolved)
                && state.LifetimeBookkeepingFailure is null && state.LifetimeObserverFailure is null
                && state.LifetimeObserverExitFailure is null && state.LifetimeRestorationFailure is null)
            {
                state.LifetimeStart = work.Handoff == BenchOwnedHandoffState.NotStarted
                    ? BenchLifetimeStartState.NeverStarted : BenchLifetimeStartState.LaunchNotEntered;
                state.LifetimeRetirementReported = true; state.ResourceRetired = true;
                state.Observation.PublishResourceRetired(_tokenKey);
            }
            if (state.LifetimeRetirementReported) ReleaseStartupActivity(state);
            SettleMissingLifetimeInitialization(state, state.LifetimeInvocationFailure ?? state.LifetimeObserverFailure
                ?? work.LauncherFailure ?? work.PreparationFailure ?? lifetime.MissingInitialization);
            if (state.LifetimeAccepted && !LifetimeReleaseReady(state))
            {
                CommitLifetimeBlock(state, new(state.Id, state.LifetimeBookkeepingFailure ?? state.LifetimeObserverFailure
                    ?? state.LifetimeObserverExitFailure ?? state.LifetimeRestorationFailure ?? state.LifetimeInvocationFailure ?? lifetime.UnknownOwnership,
                    BenchParticipantReleaseKind.BlockedByLifetime), completionTimestamp);
            }
            else if (state.LifetimeAccepted && !state.LifetimeRetirementReported)
            {
                CommitLifetimeBlock(state, new(state.Id, state.LifetimeInvocationFailure ?? lifetime.MissingRetirement, BenchParticipantReleaseKind.BlockedByLifetime), completionTimestamp);
            }

            lifetime.PublishCompletion(_tokenKey, SnapshotLifetime(state));
        }
        ScheduleReadyReleases();
    }
    private void ReportLifetimeControl(Lifetime lifetime, BenchControlOwnershipOutcome outcome)
    {
        if (!outcome.OwnershipUnresolved) return;
        ParticipantState? state;
        lock (_sync)
            state = _participants.TryGetValue(lifetime.Participant, out var accepted) && ReferenceEquals(accepted.Lifetime, lifetime) ? accepted : null;
        if (state is not null)
            BlockLifetimeRelease(state, new BenchControlOwnershipUnresolvedException(state.Id, Array.AsReadOnly([outcome])));
    }
    private void BlockLifetimeRelease(ParticipantState state, Exception failure)
    {
        var blocked = new BenchParticipantRelease(state.Id, failure, BenchParticipantReleaseKind.BlockedByLifetime);
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_sync)
        {
            CommitLifetimeBlock(state, blocked, now);
        }
        ScheduleReadyReleases();
    }
    // Gate-only transition. Callers schedule independent releases only after
    // their OUTERMOST admission monitor has exited.
    private void CommitLifetimeBlock(ParticipantState state, BenchParticipantRelease blocked, long now)
    {
        if (!state.LifetimeAccepted || state.ReleaseClaimed) return;
        CloseLifetimeOrdinary(state);
        state.Lifetime!.Retirement.Request(_tokenKey, RetirementDeadline(state.Lifetime, now));
        SettleMissingLifetimeInitialization(state, blocked.Failure ?? state.Lifetime.UnknownOwnership);
        // This permanent ownership quarantine revokes already-exported epochs
        // too. It does not create or consume an emergency adapter action.
        try { _writer.Close(); }
        catch (Exception error) { state.LifetimeRevocationFailure = error; }
        state.ReleaseClaimed = true; CloseUnusedTargetRelease(state); CommitRelease(state, blocked);
    }
    private void SettleMissingLifetimeInitialization(ParticipantState state, Exception failure)
    {
        if (state.LifetimeInitializationSettled) return;
        state.LifetimeInitializationSettled = true; state.LifetimeInitializationFailure = failure;
        state.Lifetime!.PublishInitialization(_tokenKey, new(false, failure));
    }
    private static BenchLifetimeSettlementFact SnapshotLifetime(ParticipantState state)
        => new(state.LifetimeStart, state.LifetimeInitializationSettled, state.LifetimeStartupActivity,
            state.LifetimeRetirementReported, state.Lifetime!.Work.Current, state.LifetimeWorkJoined,
            state.LifetimeObserverJoined, state.LifetimeControls, state.LifetimeInvocationFailure,
            state.LifetimeBookkeepingFailure, state.LifetimeObserverFailure, state.LifetimeRestorationFailure,
            state.LifetimeInitializationFailure, state.LifetimeObserverExitFailure, state.LifetimeRevocationFailure,
            state.LifetimeInvocationRegistered, state.LifetimeInitializationSuccessRequested);

    private void CloseUnusedLifetime(ParticipantState state)
    {
        var lifetime = state.Lifetime!;
        try
        {
            var failure = lifetime.FixedControls.CloseLifetimeUnusedControls(_tokenKey);
            state.LifetimeBookkeepingFailure ??= failure;
        }
        finally { lifetime.Work.CompleteWithoutStart(_tokenKey); }
    }
    private static long RetirementDeadline(Lifetime lifetime, long now)
        => now > long.MaxValue - lifetime.RetirementGraceTicks ? long.MaxValue : now + lifetime.RetirementGraceTicks;
    // Gate held: close reservations even if their callers never start them, and
    // latch committed-launch retirement before any eventual process binding.
    private ParticipantState[] CloseLifetimeReservations(long now, Lease? admission = null)
    {
        var unused = new List<ParticipantState>(MaximumParticipants);
        foreach (var state in _participants.Values)
        {
            if (state.Lifetime is not { } lifetime || (admission is not null
                && (!ReferenceEquals(lifetime.OriginalAdmission, admission) || !state.LifetimeStartupActivity)))
            {
                continue;
            }

            lifetime.Retirement.Request(_tokenKey, RetirementDeadline(lifetime, now));
            CloseLifetimeOrdinary(state);
            if (state.LifetimeStart != BenchLifetimeStartState.Reserved) continue;
            state.LifetimeStart = BenchLifetimeStartState.NeverStarted; unused.Add(state);
        }
        return [.. unused];
    }
    internal void RequestLifetimeRetirement(Lifetime lifetime)
    {
        if (!lifetime.Work.IsCurrentOwnedFlow) throw new InvalidOperationException("Only the exact live lifetime can signal its accepted retirement.");
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_sync)
        {
            var state = RequireLiveLifetime(lifetime);
            CloseLifetimeOrdinary(state);
            lifetime.Retirement.Request(_tokenKey, RetirementDeadline(lifetime, now));
        }
    }
    private void CancelLifetimeStartup(Lifetime lifetime)
    {
        if (DeniesOrdinaryAuthority) throw new InvalidOperationException("Callback contexts cannot cancel an unrelated startup.");
        var now = System.Diagnostics.Stopwatch.GetTimestamp(); ParticipantState? unused = null;
        lock (_sync)
        {
            if (!_participants.TryGetValue(lifetime.Participant, out var state) || !ReferenceEquals(state.Lifetime, lifetime)
                || !state.LifetimeStartupActivity)
            {
                return;
            }

            lifetime.Retirement.Request(_tokenKey, RetirementDeadline(lifetime, now));
            CloseLifetimeOrdinary(state);
            if (state.LifetimeStart == BenchLifetimeStartState.Reserved)
            { state.LifetimeStart = BenchLifetimeStartState.NeverStarted; unused = state; }
        }
        if (unused is not null) CloseUnusedLifetime(unused);
    }
    private static bool LifetimeReleaseReady(ParticipantState state)
        => state.Lifetime is null || (state.LifetimeWorkJoined && state.LifetimeObserverJoined
            && state.LifetimeControls is not null && state.LifetimeControls.All(control => !control.OwnershipUnresolved)
            && state.LifetimeBookkeepingFailure is null && state.LifetimeObserverFailure is null
            && state.LifetimeObserverExitFailure is null && state.LifetimeRestorationFailure is null
            && LifetimeWorkOwnershipKnown(state.Lifetime.Work.Current));
    private static bool LifetimeWorkOwnershipKnown(BenchOwnedOperationSnapshot work)
        => !work.BodyTaskPending && !work.ActualTaskPending && !work.ReturnedOwnershipUnresolved
            && (!work.ActualEntered || (work is
            {
                ActualReturned: true, AdoptionClosed: true,
                PreparationFailure: null, SupervisorFailure: null, BodyTaskFailure: null,
                PublicationFailure: null, AttachmentFailure: null, SourceSupervisionFailure: null
            }));
}
