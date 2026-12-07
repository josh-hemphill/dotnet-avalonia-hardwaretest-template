namespace HardwareTest.Core.Hardware.Safety;

internal sealed partial class BenchSafetyCoordinator
{
    private void ScheduleParticipant(Attempt attempt, ParticipantState state)
    {
        var work = state.StopWork!;
        try
        {
            _launcher.BeforeObserverRegistration(BenchOwnedWorkKind.Participant);
            var observer = BenchCallOrigin.PrepareObserver(() => state.StopObserver = ObserveParticipantWork(attempt, state));
            if (observer.IsCompleted)
                throw state.Observation.StopObserverFailure ?? (Exception?)observer.Exception ?? state.MissingStopObservation;
            work.Start(_tokenKey);
        }
        catch (Exception error)
        {
            state.Observation.RecordStopObserverFailure(_tokenKey, error);
            if (work.Current.Handoff == BenchOwnedHandoffState.Prepared)
            {
                // No target entered and no controls could have started. Publish
                // that original cause before unused Work wakes its observer.
                try { RecoverParticipantInitiation(attempt, state, error); PublishControls(state, []); }
                catch (Exception recoveryFailure)
                {
                    state.StopPreflightRecovery = RecoverParticipantObservationFailure(attempt, state, recoveryFailure);
                    BlockParticipantRelease(state, recoveryFailure);
                }
                finally
                {
                    work.CompleteWithoutStart(_tokenKey);
                    lock (_sync)
                    {
                        state.StopWorkJoined = true;
                        if ((state.StopObserver is null || state.StopObserver.IsCompleted) && state.Controls is not null) state.StopRecoveryJoined = true;
                        CompleteDrain(attempt);
                    }
                    ScheduleReadyReleases();
                }
            }
            else
            {
                BlockParticipantRelease(state, error);
            }
        }
    }
    private static Exception? ParticipantNoEntryCause(BenchOwnedOperationSnapshot fact)
        => fact.Handoff == BenchOwnedHandoffState.Rejected ? fact.LauncherFailure ?? fact.PreparationFailure
            : fact.SupervisorFailure ?? fact.BodyTaskFailure;
    private void RecoverParticipantInitiation(Attempt attempt, ParticipantState state, Exception fallback)
    {
        var invocation = state.Observation.StopInvocation;
        var cause = invocation.Returned || state.StopSkipped ? invocation.Failure : fallback;
        var outcome = state.Context.RecoverFrozen(_tokenKey, state.StopReturnedReceipt, cause);
        var dispatch = state.StopSkipped ? BenchStopDispatch.SkippedRetired
            : invocation.Entered ? invocation.Returned ? BenchStopDispatch.Invoked : BenchStopDispatch.InvocationUnconfirmed
            : BenchStopDispatch.SchedulingFailed;
        PublishInitiation(attempt, state, dispatch, outcome);
    }
    private void BlockParticipantRelease(ParticipantState state, Exception error)
    {
        state.Observation.RecordStopObserverFailure(_tokenKey, error);
        var prepared = new BenchParticipantRelease(state.Id, error, BenchParticipantReleaseKind.BlockedByParticipant);
        lock (_sync)
        {
            if (state.ReleaseClaimed) return;
            state.ReleaseClaimed = true;
            CloseUnusedTargetRelease(state);
            CommitRelease(state, prepared);
        }
        ScheduleReadyReleases();
    }
    private async Task RecoverParticipantObservationFailure(Attempt attempt, ParticipantState state, Exception failure)
    {
        Task<BenchControlOwnershipOutcome[]>? controls = null;
        using (BenchCallOrigin.EnterPublication())
        {
            try { RecoverParticipantInitiation(attempt, state, failure); }
            catch (Exception error)
            {
                var unavailable = new BenchParticipantObservationUnavailableException(state.Id, "initiation", error);
                lock (_sync)
                {
                    state.StopObservationFailure ??= unavailable;
                    state.Observation.FailInitiation(_tokenKey, state.StopObservationFailure);
                    if (!state.StopCounted) { state.StopCounted = true; attempt.PendingStops--; }
                    CompleteStops(attempt);
                }
            }
            try { controls = state.StopRecoveryControls as Task<BenchControlOwnershipOutcome[]> ?? state.Context.JoinOwnedControls(_tokenKey); state.StopRecoveryControls = controls; }
            catch (Exception error) { FailParticipantControlObservation(state, error); }
        }
        if (controls is null) return;
        try
        {
            var outcomes = await controls.ConfigureAwait(false);
            using var publication = BenchCallOrigin.EnterPublication(); PublishControls(state, outcomes);
        }
        catch (Exception error)
        { using var publication = BenchCallOrigin.EnterPublication(); FailParticipantControlObservation(state, error); }
    }
    private void FailParticipantControlObservation(ParticipantState state, Exception error)
    {
        var unavailable = new BenchParticipantObservationUnavailableException(state.Id, "controls", error);
        lock (_sync)
        { state.ControlObservationFailure ??= unavailable; state.Observation.FailControls(_tokenKey, state.ControlObservationFailure); }
    }
    private async Task ObserveParticipantWork(Attempt attempt, ParticipantState state)
    {
        IDisposable? flowed = null;
        try
        {
            var fact = await state.StopWork!.JoinOwnedCompletion(_tokenKey).ConfigureAwait(false);
            Task<BenchControlOwnershipOutcome[]> controls;
            using (BenchCallOrigin.EnterPublication())
            {
                lock (_sync) state.StopWorkJoined = true;
                _launcher.BeforeObserverEntry(BenchOwnedWorkKind.Participant);
                flowed = state.StopObserverOrigin.EnterFlowed();
                var cause = ParticipantNoEntryCause(fact) ?? fact.PublicationFailure ?? state.MissingStopObservation;
                RecoverParticipantInitiation(attempt, state, cause);
                // Latch the veto before any control publication can run the
                // common scheduler, including a concurrent retirement report.
                if (state.Observation.StopInvocation is { Entered: true, Returned: false }) BlockParticipantRelease(state, state.MissingStopObservation);
                controls = state.Context.JoinOwnedControls(_tokenKey);
                state.StopRecoveryControls = controls;
            }
            var outcomes = await controls.ConfigureAwait(false);
            using (BenchCallOrigin.EnterPublication())
            {
                PublishControls(state, outcomes);
                lock (_sync) CompleteDrain(attempt);
            }
        }
        catch (Exception error)
        {
            using (BenchCallOrigin.EnterPublication())
            {
                state.Observation.RecordStopObserverFailure(_tokenKey, error);
                if (state.StopWork!.Current.Handoff == BenchOwnedHandoffState.Prepared) return;
                BlockParticipantRelease(state, error);
            }
            // Observation recovery never invokes or retries a target/control.
            // Exact controls remain owned even if projecting their aggregate
            // fails; affected public joins then fault explicitly, not forever.
            var fact = state.StopWork!.Current;
            await RecoverParticipantObservationFailure(attempt, state, ParticipantNoEntryCause(fact) ?? fact.PublicationFailure ?? error).ConfigureAwait(false);
        }
        finally
        {
            using var publication = BenchCallOrigin.EnterPublication();
            Exception? restorationFailure = null;
            try { flowed?.Dispose(); }
            catch (Exception error) { restorationFailure = error; }
            finally { state.StopObserverOrigin.Retire(); }
            if (restorationFailure is not null)
            {
                state.Observation.RecordStopRestorationFailure(_tokenKey, restorationFailure);
                BlockParticipantRelease(state, restorationFailure);
            }
            // Recovery is part of supervision. Its flow scope has now restored
            // and retired; only this final publication makes release eligible.
            lock (_sync)
            {
                state.StopRecoveryJoined = state.StopWorkJoined && state.Controls is not null;
                CompleteDrain(attempt);
            }
            ScheduleReadyReleases();
        }
    }
}
