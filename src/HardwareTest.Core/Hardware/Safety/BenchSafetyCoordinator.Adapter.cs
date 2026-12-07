namespace HardwareTest.Core.Hardware.Safety;

internal sealed partial class BenchSafetyCoordinator
{
    private void ScheduleAdapter(Attempt attempt)
    {
        if (attempt.NoAdapter) { SettleAdapter(attempt, null, BenchEmergencyOutcome.NoAdapter); return; }
        var work = attempt.AdapterWork!;
        // Install and retain the private observer BEFORE handoff, so there is no
        // fallible after-launch observation registration or lost accepted call.
        try
        {
            // Store before flow restoration as well: even its failure leaves
            // this accepted observer and its terminal observation reachable.
            var observer = BenchCallOrigin.PrepareObserver(() => attempt.AdapterObserver = ObserveAdapterWork(attempt));
            if (observer.IsCompleted)
                throw attempt.Observation.AdapterObserverFailure ?? (Exception?)observer.Exception ?? attempt.MissingAdapterReceipt;
        }
        catch (Exception error)
        {
            attempt.Observation.RecordAdapterObserverFailure(_observationKey, error);
            lock (_sync) attempt.AdapterOwnershipUnresolved = true;
            // Publish the exact pre-entry cause before waking the observer by
            // closing unused Work. It cannot recover a synthetic missing cause
            // or reopen admission between unused-work closure and quarantine.
            SettleAdapter(attempt, error, BenchEmergencyOutcome.DispatchNotEntered);
            work.CompleteWithoutStart(_tokenKey);
            lock (_sync) { attempt.AdapterWorkJoined = true; CompleteDrain(attempt); }
            ScheduleReadyReleases();
            return;
        }
        work.Start(_tokenKey);
    }
    private Task InvokeAdapter(Attempt attempt, BenchOwnedOperation operation)
    {
        operation.RecordActualEntry(_tokenKey);
        attempt.Observation.RecordInvocationEntered(_observationKey);
        Exception? failure = null;
        try { _adapter.SafeIdle(); }
        catch (Exception error) { failure = error; }
        // Retain the actual synchronous result before any fallible result or
        // private-supervision publication. It is never output-off evidence.
        attempt.Observation.RecordInvocationReturn(_observationKey, failure);
        operation.RecordActualReturn(_tokenKey, failure);
        SettleAdapter(attempt, failure, BenchEmergencyOutcome.Invoked);
        return Task.CompletedTask;
    }
    private void HandleAdapterWorkFailure(Attempt attempt, Exception error)
    {
        attempt.Observation.RecordAdapterSupervisorFailure(_observationKey, error);
        RecoverAdapterReceipt(attempt, error);
    }
    private void RecoverAdapterReceipt(Attempt attempt, Exception error)
    {
        if (attempt.Observation.InvocationReturned)
        {
            SettleAdapter(attempt, attempt.Observation.InvocationFailure, BenchEmergencyOutcome.Invoked);
        }
        else if (!attempt.Observation.InvocationEntered)
        {
            SettleAdapter(attempt, error, BenchEmergencyOutcome.DispatchNotEntered);
        }
        else
        {
            lock (_sync) attempt.AdapterOwnershipUnresolved = true;
            SettleAdapter(attempt, error, BenchEmergencyOutcome.InvocationUnconfirmed);
        }
    }
    private static Exception? AdapterNoEntryCause(BenchOwnedOperationSnapshot fact)
        => fact.ActualEntered ? null : fact.Handoff == BenchOwnedHandoffState.Rejected ? fact.LauncherFailure ?? fact.PreparationFailure
            : fact.SupervisorFailure ?? fact.BodyTaskFailure;
    private void TerminalizeAdapterObservationFailure(Attempt attempt, Exception error, Exception? dispatchFailure = null)
    {
        attempt.Observation.RecordAdapterObserverFailure(_observationKey, error);
        lock (_sync)
        {
            attempt.AdapterOwnershipUnresolved = true;
            if (!attempt.Adapter.Task.IsCompleted)
            {
                var observation = attempt.Observation; var invocation = observation.Invocation;
                var outcome = invocation.Returned ? BenchEmergencyOutcome.Invoked
                    : invocation.Entered ? BenchEmergencyOutcome.InvocationUnconfirmed
                    : dispatchFailure is not null ? BenchEmergencyOutcome.DispatchNotEntered : BenchEmergencyOutcome.ObservationUnresolved;
                var receipt = new BenchSafetyReceipt(attempt.Id, attempt.ActionId, outcome, observation.Status,
                    invocation.Returned ? invocation.Failure : null,
                    outcome == BenchEmergencyOutcome.DispatchNotEntered ? dispatchFailure : null, error);
                attempt.Receipt = receipt; attempt.Observation.RecordReceipt(_observationKey, receipt); attempt.Emergency = BenchEmergencyState.Terminal;
                attempt.Observation.RecordEmergency(_observationKey, attempt.Emergency);
                _ = attempt.Adapter.TrySetResult(receipt);
            }
            CompleteDrain(attempt);
        }
        ScheduleReadyReleases();
    }
    private async Task ObserveAdapterWork(Attempt attempt)
    {
        try
        {
            // Registration is made without caller EC. Establish denial before
            // any observer publication on the resumed neutral execution.
            var fact = await attempt.AdapterWork!.JoinOwnedCompletion(_tokenKey).ConfigureAwait(false);
            using var publicationScope = BenchCallOrigin.EnterPublication();
            using var flowed = attempt.AdapterObserverOrigin.EnterFlowed();
            if (fact.SupervisorFailure is { } supervision)
                attempt.Observation.RecordAdapterSupervisorFailure(_observationKey, supervision);
            if (fact.PublicationFailure is { } publication)
                attempt.Observation.RecordAdapterSupervisorFailure(_observationKey, publication);
            lock (_sync) attempt.AdapterWorkJoined = true;
            var cause = AdapterNoEntryCause(fact) ?? fact.PublicationFailure ?? attempt.MissingAdapterReceipt;
            if (!attempt.Adapter.Task.IsCompleted) RecoverAdapterReceipt(attempt, cause);
            if (!attempt.Adapter.Task.IsCompleted) TerminalizeAdapterObservationFailure(attempt, attempt.MissingAdapterReceipt, AdapterNoEntryCause(fact));
            lock (_sync)
            {
                attempt.AdapterWorkJoined = true;
                CompleteDrain(attempt);
            }
            ScheduleReadyReleases();
        }
        catch (Exception error)
        {
            using var publicationScope = BenchCallOrigin.EnterPublication();
            var fact = attempt.AdapterWork!.Current;
            attempt.Observation.RecordAdapterObserverFailure(_observationKey, error);
            // A failure during synchronous registration precedes handoff. Its
            // scheduling owner publishes the exact no-entry cause before Start.
            if (fact.Handoff == BenchOwnedHandoffState.Prepared) return;
            TerminalizeAdapterObservationFailure(attempt, error, AdapterNoEntryCause(fact));
        }
        finally { attempt.AdapterObserverOrigin.Retire(); }
    }
}
