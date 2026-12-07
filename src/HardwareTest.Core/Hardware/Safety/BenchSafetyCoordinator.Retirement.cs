using HardwareTest.Core.Crash;

namespace HardwareTest.Core.Hardware.Safety;

internal sealed partial class BenchSafetyCoordinator
{
    private bool ResourcesSettled(Attempt attempt) => ReferenceEquals(_stopping, attempt) && attempt.PendingStops == 0
        && _current is null && attempt.Participants.All(state => state.ResourceRetired && state.Activities == 0
            && state.Controls is not null && state.StopWorkJoined && state.StopRecoveryJoined && state.Release is not null);

    // Called with the admission gate held. This never joins an adapter, target,
    // exported map pin, native disposal, or an asynchronous control.
    private void CompleteDrain(Attempt attempt)
    {
        if (!ReferenceEquals(_stopping, attempt) || attempt.Settlement.Task.IsCompleted) return;
        var blocked = attempt.Participants.Any(state => state.Release?.Failure is not null);
        if (!blocked && !attempt.AdapterOwnershipUnresolved && !ResourcesSettled(attempt)) return;
        var map = attempt.MapObservation.Current;
        if (map.State == BenchMapRetirementState.NotRequested && attempt.Participants.Any(state => state.Release?.Failure is not null))
        {
            CloseUnusedMap(attempt);
            map = new(BenchMapRetirementState.BlockedByParticipantRelease, null, null, null,
                Array.AsReadOnly(attempt.Participants.Where(state => state.Release?.Failure is not null).Select(state => state.Release!).ToArray()), SnapshotMap(attempt));
            attempt.MapObservation.Publish(_observationKey, map);
        }
        // Direct map-close diagnostics are visible immediately, while this
        // settlement still joins the separately owned actual retirement.
        if (map.State == BenchMapRetirementState.Pending && map.CloseFailure is null && map.SupervisionFailure is null
            && !blocked && !attempt.AdapterOwnershipUnresolved)
        {
            return;
        }

        var unresolved = attempt.AdapterOwnershipUnresolved || attempt.RevocationFailure is not null || map.CloseFailure is not null || map.SupervisionFailure is not null
            || attempt.Participants.Any(state => state.Release?.Failure is not null)
            || (map.Page is { } failedMap && !failedMap.OwnershipConfirmed);
        if (unresolved)
        {
            // This immutable snapshot labels a dormant slot explicitly. It does
            // not consume the one first emergency that remains independently
            // callable during quarantine or later logical shutdown.
            PublishSettlement(attempt, false, BenchOwnershipSettlement.Unresolved);
            return;
        }
        if (attempt.Emergency == BenchEmergencyState.Requested || (attempt.Emergency == BenchEmergencyState.Terminal && (!attempt.AdapterWorkJoined || attempt.Receipt is null))) return;
        if (!_closing)
        {
            if (attempt.Emergency != BenchEmergencyState.Terminal) return;
            // Prepare the immutable receipt before reopening. Publication
            // failures must not be misclassified as a failed epoch store.
            var prospective = SnapshotMap(attempt);
            prospective = prospective with { Work = prospective.Work with { Handoff = BenchOwnedHandoffState.NotStarted }, WorkJoined = true };
            var notApplicable = new BenchMapRetirementResult(BenchMapRetirementState.NotApplicable, null, null, null, WorkFacts: prospective);
            var prepared = CreateSettlement(attempt, true, BenchOwnershipSettlement.Drained, notApplicable);
            try { _ = _writer.Reopen(); }
            catch (Exception error) { attempt.ReopenFailure = error; _closing = true; }
            if (!_closing)
            {
                CloseUnusedMap(attempt);
                attempt.MapObservation.Publish(_observationKey, notApplicable);
                _stopping = null; PublishPreparedSettlement(attempt, prepared); return;
            }
        }
        // Logical shutdown alone cannot consume the first emergency while
        // actual exported pins, read borrows, or owned map disposal are held.
        if (map.State != BenchMapRetirementState.Terminal) return;
        var finalState = attempt.Emergency == BenchEmergencyState.Dormant ? BenchEmergencyState.NeverRequested : attempt.Emergency;
        var safety = attempt.Receipt ?? new BenchSafetyReceipt(attempt.Id, attempt.ActionId,
            BenchEmergencyOutcome.NeverRequested, SafetyAttemptStatus.NotAttempted, null);
        var adapterFacts = SnapshotAdapter(attempt);
        if (attempt.Emergency == BenchEmergencyState.Dormant)
            adapterFacts = adapterFacts with { Work = adapterFacts.Work is { } unused ? unused with { Handoff = BenchOwnedHandoffState.NotStarted } : null, WorkJoined = true };
        var finalSettlement = CreateSettlement(attempt, false, BenchOwnershipSettlement.Drained, safety: safety, emergency: finalState, adapter: adapterFacts);
        if (attempt.Emergency == BenchEmergencyState.Dormant)
        {
            attempt.AdapterWork?.CompleteWithoutStart(_tokenKey); attempt.AdapterWorkJoined = true;
            attempt.Emergency = finalState; attempt.Receipt = safety; attempt.Observation.RecordReceipt(_observationKey, safety);
            attempt.Observation.RecordEmergency(_observationKey, finalState);
            _ = attempt.Adapter.TrySetResult(safety);
        }
        _fullyDisposed = true;
        PublishPreparedSettlement(attempt, finalSettlement);
    }
    private BenchStopReceipt CreateSettlement(Attempt attempt, bool reopened, BenchOwnershipSettlement ownership, BenchMapRetirementResult? map = null,
        BenchSafetyReceipt? safety = null, BenchEmergencyState? emergency = null, BenchAdapterSettlementFact? adapter = null)
    {
        var participants = Array.AsReadOnly(attempt.Participants.Select(SnapshotParticipant).ToArray());
        return new(attempt.Id, safety ?? attempt.Receipt,
            Array.AsReadOnly(participants.Where(fact => fact.Initiation is not null).Select(fact => fact.Initiation!).ToArray()), reopened, attempt.ReopenFailure,
            Array.AsReadOnly(participants.Where(fact => fact.Release is not null).Select(fact => fact.Release!).ToArray()), ownership,
            emergency ?? attempt.Emergency, attempt.RevocationFailure, map ?? attempt.MapObservation.Current,
            _current is not null, participants,
            adapter ?? SnapshotAdapter(attempt));
    }
    private static BenchAdapterSettlementFact SnapshotAdapter(Attempt attempt)
    {
        var invocation = attempt.Observation.Invocation;
        return new(invocation.Entered, invocation.Returned, invocation.Failure, attempt.AdapterWork?.Current, attempt.AdapterWorkJoined,
            attempt.Observation.AdapterSupervisorFailure, attempt.Observation.AdapterObserverFailure);
    }
    private static BenchParticipantSettlementFact SnapshotParticipant(ParticipantState state)
    {
        var initiationCompleted = state.Observation.Initiation.IsCompleted;
        var controlsCompleted = state.Observation.Controls.IsCompleted;
        return new(state.Id, state.ResourceRetired, state.Activities,
            state.Stop is { } stop ? new BenchParticipantStopSettlement(stop.ParticipantId, stop.Dispatch, stop.Failure,
                Array.AsReadOnly(stop.Controls.Select(control => control.Id).ToArray())) : null, state.Controls is null,
            state.Observation.ReservedControls is { } controls ? Array.AsReadOnly(controls.Select(control =>
            {
                var ownership = control.CurrentOwnership;
                return new BenchControlSettlementFact(control.Id, control.Kind, ownership?.Actual ?? control.Current, ownership, control.NotificationFailure);
            }).ToArray()) : null, state.Release, state.StopWork?.Current, state.StopWorkJoined, state.Observation.StopObserverFailure, state.StopRecoveryJoined, state.Observation.StopInvocation, state.StopObservationFailure, state.ControlObservationFailure, state.Observation.StopRestorationFailure, SnapshotTargetRelease(state),
            state.Stop is not null ? BenchObservationState.Available : initiationCompleted ? BenchObservationState.Unavailable : BenchObservationState.Pending,
            state.Controls is not null ? BenchObservationState.Available : controlsCompleted ? BenchObservationState.Unavailable : BenchObservationState.Pending);
    }
    private void PublishSettlement(Attempt attempt, bool reopened, BenchOwnershipSettlement ownership)
        => PublishPreparedSettlement(attempt, CreateSettlement(attempt, reopened, ownership));
    private static void PublishPreparedSettlement(Attempt attempt, BenchStopReceipt receipt)
    {
        attempt.Quarantined = receipt.Ownership == BenchOwnershipSettlement.Unresolved;
        _ = attempt.Settlement.TrySetResult(receipt);
        if (!attempt.Quarantined)
        {
            _ = attempt.Drain.TrySetResult(receipt);
        }
        else
        {
            _ = attempt.Drain.TrySetException(new BenchOwnershipSettlementException(receipt));
            _ = attempt.Drain.Task.Exception;
        }
    }
    private void ScheduleMapRetirement()
    {
        Attempt attempt;
        lock (_sync)
        {
            if (!_closing || _stopping is not { } accepted || accepted.MapClaimed || !ResourcesSettled(accepted)
                || accepted.Participants.Any(state => state.Release!.Failure is not null))
            {
                return;
            }

            attempt = accepted; attempt.MapClaimed = true;
            attempt.MapObservation.Publish(_observationKey, new(BenchMapRetirementState.Pending, null, null, null));
        }
        StartMapSupervisor(attempt);
    }
    private void CloseUnusedMap(Attempt attempt)
    {
        if (attempt.MapWork.Current.Handoff != BenchOwnedHandoffState.Prepared) return;
        attempt.MapWork.CompleteWithoutStart(_tokenKey); Volatile.Write(ref attempt.MapWorkJoined, true); attempt.MapObserverOrigin.Retire();
    }
    private void StartMapSupervisor(Attempt attempt)
    {
        try
        {
            _launcher.BeforeObserverRegistration(BenchOwnedWorkKind.MapSupervisor);
            var observer = BenchCallOrigin.PrepareObserver(() => attempt.MapObserver = ObserveMapSupervisor(attempt));
            if (observer.IsCompleted) throw attempt.MapObserverFailure ?? (Exception?)observer.Exception ?? attempt.MissingMapProducer;
        }
        catch (Exception error)
        {
            attempt.MapPreflightFailure = error;
            try { PublishObservedMap(attempt); }
            finally { CloseUnusedMap(attempt); }
            return;
        }
        attempt.MapWork.Start(_tokenKey);
    }
    private async Task RetireMap(Attempt attempt, BenchOwnedOperation operation)
    {
        operation.RecordActualEntry(_tokenKey); Volatile.Write(ref attempt.MapCloseEntered, true);
        try { _writer.Dispose(); }
        catch (Exception error) { attempt.MapCloseFailure = error; }
        Volatile.Write(ref attempt.MapCloseReturned, true);
        attempt.PageRequested = _writer.RetirementRequested;
        try
        {
            operation.RecordActualReturn(_tokenKey, attempt.MapCloseFailure);
            if (attempt.PageRequested) operation.RetainActualTask(_tokenKey, attempt.ActualPageLifetime);
        }
        catch (Exception error) { attempt.MapBookkeepingFailure = error; }
        if (attempt.MapCloseFailure is { } closeFailure)
        {
            using var publication = BenchCallOrigin.EnterPublication();
            try
            {
                lock (_sync)
                {
                    attempt.Observation.RecordOwnerCloseFailure(_observationKey, closeFailure);
                    attempt.MapObservation.Publish(_observationKey, new(BenchMapRetirementState.Pending, null, closeFailure, null, WorkFacts: SnapshotMap(attempt)));
                    CompleteDrain(attempt);
                }
            }
            catch (Exception error) { attempt.MapBookkeepingFailure ??= error; }
        }
        // A captured Task has no producer until the exact page commits retirement.
        if (attempt.PageRequested)
        {
            try { _ = await attempt.ActualPageLifetime.ConfigureAwait(false); Volatile.Write(ref attempt.PageWorkJoined, true); }
            catch (Exception error) { attempt.MapBookkeepingFailure ??= error; }
            try { attempt.PageOutcome = await attempt.PageProjection.ConfigureAwait(false); }
            catch (Exception error) { attempt.MapBookkeepingFailure ??= error; }
        }
        if (attempt.MapBookkeepingFailure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
    private async Task ObserveMapSupervisor(Attempt attempt)
    {
        IDisposable? flowed = null;
        try
        {
            _ = await attempt.MapWork.JoinOwnedCompletion(_tokenKey).ConfigureAwait(false);
            Volatile.Write(ref attempt.MapWorkJoined, true);
            if (_writer.RetirementRequested && attempt.MapCloseEntered)
            {
                attempt.PageRequested = true;
                try { _ = await attempt.ActualPageLifetime.ConfigureAwait(false); Volatile.Write(ref attempt.PageWorkJoined, true); }
                catch (Exception error) { attempt.MapBookkeepingFailure ??= error; }
                try { attempt.PageOutcome ??= await attempt.PageProjection.ConfigureAwait(false); }
                catch (Exception error) { attempt.MapBookkeepingFailure ??= error; }
            }
            using var publication = BenchCallOrigin.EnterPublication();
            _launcher.BeforeObserverEntry(BenchOwnedWorkKind.MapSupervisor); flowed = attempt.MapObserverOrigin.EnterFlowed();
        }
        catch (Exception error)
        {
            using var publication = BenchCallOrigin.EnterPublication();
            attempt.MapObserverFailure = error;
            if (attempt.MapWork.Current.Handoff == BenchOwnedHandoffState.Prepared) return;
        }
        finally
        {
            using var publication = BenchCallOrigin.EnterPublication();
            try { _launcher.BeforeObserverExit(BenchOwnedWorkKind.MapSupervisor); }
            catch (Exception error) { attempt.MapFinalizationFailure = error; }
            finally
            {
                try { flowed?.Dispose(); }
                catch (Exception error) { attempt.MapFinalizationFailure = attempt.MapFinalizationFailure is null ? error : new AggregateException(attempt.MapFinalizationFailure, error); }
                finally { attempt.MapObserverOrigin.Retire(); }
            }
        }
        PublishObservedMap(attempt);
    }
    private BenchMapSupervisionFact SnapshotMap(Attempt attempt)
    {
        var projectionCompleted = attempt.PageProjection.IsCompleted;
        var joined = Volatile.Read(ref attempt.MapWorkJoined); var work = attempt.MapWork.Current;
        var returned = Volatile.Read(ref attempt.MapCloseReturned);
        var pageJoined = Volatile.Read(ref attempt.PageWorkJoined); var pageWork = _writer.ReleaseWork.Current;
        var requested = _writer.RetirementRequested;
        return new(work, joined, new(returned || Volatile.Read(ref attempt.MapCloseEntered), returned, returned ? attempt.MapCloseFailure : null),
            requested, pageJoined, pageWork, requested && !projectionCompleted,
            attempt.MapBookkeepingFailure, attempt.MapObserverFailure ?? attempt.MapPreflightFailure, attempt.MapFinalizationFailure, attempt.MapPublicationFailure);
    }
    private void PublishObservedMap(Attempt attempt)
    {
        using var publication = BenchCallOrigin.EnterPublication();
        try { _launcher.BeforeObservationPublication(BenchOwnedWorkKind.MapSupervisor); CommitObservedMap(attempt); }
        catch (Exception error) { attempt.MapPublicationFailure = error; CommitObservedMap(attempt); }
    }
    private void CommitObservedMap(Attempt attempt)
    {
        lock (_sync)
        {
            var fact = attempt.MapWork.Current;
            var dispatch = !attempt.MapCloseEntered
                ? fact.Handoff == BenchOwnedHandoffState.Rejected ? fact.LauncherFailure ?? fact.PreparationFailure
                    : attempt.MapPreflightFailure ?? fact.SupervisorFailure ?? fact.BodyTaskFailure : null;
            var supervision = dispatch ?? attempt.MapBookkeepingFailure ?? attempt.MapObserverFailure ?? attempt.MapPreflightFailure
                ?? attempt.MapFinalizationFailure ?? attempt.MapPublicationFailure ?? fact.PublicationFailure ?? fact.SupervisorFailure;
            if (!attempt.PageRequested || !attempt.PageWorkJoined || attempt.PageOutcome is null) supervision ??= attempt.MissingMapProducer;
            var state = supervision is null ? BenchMapRetirementState.Terminal : BenchMapRetirementState.SupervisionFailed;
            var result = new BenchMapRetirementResult(state, attempt.PageOutcome, attempt.MapCloseFailure, supervision, WorkFacts: SnapshotMap(attempt));
            if (attempt.MapObservation.Completion.IsCompleted)
            { if (supervision is not null) attempt.MapObservation.RecordLateSupervisionFailure(_observationKey, supervision); }
            else
            {
                attempt.MapObservation.Publish(_observationKey, result);
            }

            if (attempt.MapCloseFailure is { } close) attempt.Observation.RecordOwnerCloseFailure(_observationKey, close);
            CompleteDrain(attempt);
        }
    }
}
