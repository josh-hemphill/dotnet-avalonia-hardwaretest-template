using System.Runtime.ExceptionServices;

namespace HardwareTest.Core.Hardware.Safety;

internal sealed partial class BenchSafetyCoordinator
{
    private void CloseUnusedTargetRelease(ParticipantState state)
    {
        state.ReleaseWork.CompleteWithoutStart(_tokenKey);
        state.ReleaseObserverOrigin.Retire(); Volatile.Write(ref state.ReleaseWorkJoined, true);
    }
    private void ScheduleTargetRelease(ParticipantState state)
    {
        try
        {
            _launcher.BeforeObserverRegistration(BenchOwnedWorkKind.TargetRelease);
            var observer = BenchCallOrigin.PrepareObserver(() => state.ReleaseObserver = ObserveTargetRelease(state));
            if (observer.IsCompleted)
                throw state.ReleaseObserverFailure ?? (Exception?)observer.Exception ?? state.MissingRelease;
        }
        catch (Exception error)
        {
            state.ReleaseRegistrationFailure = error; state.ReleaseDispatchFailure = error;
            // This scheduling owner publishes the exact pre-entry cause before
            // closing unused Work can wake an installed observer.
            try
            {
                PublishTargetRelease(state, error, BenchParticipantReleaseKind.DispatchNotEntered,
                dispatchFailure: error, observationFailure: error);
            }
            finally { CloseUnusedTargetRelease(state); }
            return;
        }
        state.ReleaseWork.Start(_tokenKey);
    }
    private async Task InvokeTargetRelease(ParticipantState state, BenchOwnedOperation operation)
    {
        operation.RecordActualEntry(_tokenKey); Volatile.Write(ref state.ReleaseEntered, true);
        try { state.ReleaseReturnedValue = state.Target.ReleaseResources(); state.ReleaseHasValue = true; }
        catch (Exception error) { state.ReleaseInvocationFailure = error; state.ReleaseActualFailure = error; state.ReleaseUnconfirmed = true; }
        Volatile.Write(ref state.ReleaseReturned, true);
        Task? returned = null;
        if (state.ReleaseHasValue)
        {
            // The whole tagged value was retained before inspecting its form.
            var value = state.ReleaseReturnedValue;
            try
            {
                switch (value.Form)
                {
                    case BenchTargetReleaseForm.Completed:
                        Volatile.Write(ref state.ReleaseCompletionKnown, true); break;
                    case BenchTargetReleaseForm.Task when value.Task is { } task:
                        returned = task; state.ReleaseReturnedTask = task;
                        operation.RetainActualTask(_tokenKey, task); break;
                    case BenchTargetReleaseForm.ValueTask:
                        operation.RetainRawValueTask(_tokenKey, value.ValueTask);
                        returned = operation.AttachRetainedValueTask(_tokenKey);
                        state.ReleaseReturnedTask = returned; break;
                    default:
                        state.ReleaseUnconfirmed = true; state.ReleaseAdoptionFailure = state.InvalidRelease; break;
                }
            }
            catch (Exception error)
            {
                state.ReleaseAdoptionFailure = error;
                // A known Task is independently retained and still joined.
                // A raw-source attachment is never retried or re-consumed.
                if (value.Form != BenchTargetReleaseForm.Task || returned is null) state.ReleaseUnconfirmed = true;
            }
        }
        try { operation.RecordActualReturn(_tokenKey, state.ReleaseInvocationFailure); }
        catch (Exception error) { state.ReleaseReturnBookkeepingFailure = error; }
        if (returned is not null)
        {
            if (state.ReleaseReturnedValue.Form == BenchTargetReleaseForm.Task)
            {
                try { await returned.ConfigureAwait(false); }
                catch (Exception error) { state.ReleaseActualFailure = returned.Exception is { InnerExceptions.Count: > 1 } all ? all : error; }
                Volatile.Write(ref state.ReleaseCompletionKnown, true);
            }
            else
            {
                // The bridge Task also represents guard supervision. Only the
                // raw GetResult return fact proves actual source completion.
                try { await returned.ConfigureAwait(false); } catch (Exception) { }
                RecordRawReleaseFacts(state, operation.Current);
            }
        }
        if (state.ReleaseAdoptionFailure is { } adoption && state.ReleaseReturnBookkeepingFailure is { } bookkeeping)
            throw new AggregateException(adoption, bookkeeping);
        if ((state.ReleaseAdoptionFailure ?? state.ReleaseReturnBookkeepingFailure) is { } failure)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }
    private static Exception? TargetReleaseNoEntryCause(BenchOwnedOperationSnapshot fact)
        => fact.Handoff == BenchOwnedHandoffState.Rejected ? fact.LauncherFailure ?? fact.PreparationFailure
            : fact.SupervisorFailure ?? fact.BodyTaskFailure;
    private void RecordRawReleaseFacts(ParticipantState state, BenchOwnedOperationSnapshot fact)
    {
        state.ReleaseActualFailure = fact.RawResultFailure;
        if (fact.RawResultReturned) Volatile.Write(ref state.ReleaseCompletionKnown, true);
        if (fact.SourceSupervisionFailure is not null || fact.AttachmentFailure is not null) state.ReleaseUnconfirmed = true;
    }
    private async Task ObserveTargetRelease(ParticipantState state)
    {
        BenchOwnedOperationSnapshot fact;
        try { fact = await state.ReleaseWork.JoinOwnedCompletion(_tokenKey).ConfigureAwait(false); }
        catch (Exception error)
        {
            using var publication = BenchCallOrigin.EnterPublication();
            state.ReleaseObserverFailure = error; state.ReleaseObserverOrigin.Retire();
            if (state.ReleaseWork.Current.Handoff == BenchOwnedHandoffState.Prepared) return;
            PublishTargetRelease(state, error, BenchParticipantReleaseKind.Unconfirmed, observationFailure: error); return;
        }
        Volatile.Write(ref state.ReleaseWorkJoined, true);
        // An independent state reference survives failed generic adoption or
        // body bookkeeping. Task await never reattaches a raw source. Ambiguous
        // raw registration intentionally stays fenced without waiting forever.
        if (state.ReleaseReturnedTask is { } retained &&
            (state.ReleaseReturnedValue.Form == BenchTargetReleaseForm.Task || fact.AttachmentFailure is null))
        {
            try { await retained.ConfigureAwait(false); }
            catch (Exception error)
            {
                if (state.ReleaseReturnedValue.Form == BenchTargetReleaseForm.Task)
                    state.ReleaseActualFailure = retained.Exception is { InnerExceptions.Count: > 1 } all ? all : error;
            }
            if (state.ReleaseReturnedValue.Form == BenchTargetReleaseForm.Task) Volatile.Write(ref state.ReleaseCompletionKnown, true);
        }
        fact = state.ReleaseWork.Current;
        if (state.ReleaseHasValue && state.ReleaseReturnedValue.Form == BenchTargetReleaseForm.ValueTask) RecordRawReleaseFacts(state, fact);
        using var publicationScope = BenchCallOrigin.EnterPublication();
        IDisposable? flowed = null;
        try
        {
            _launcher.BeforeObserverEntry(BenchOwnedWorkKind.TargetRelease);
            flowed = state.ReleaseObserverOrigin.EnterFlowed();
        }
        catch (Exception error) { state.ReleaseObserverFailure = error; }
        finally
        {
            try { flowed?.Dispose(); }
            catch (Exception error) { state.ReleaseRestorationFailure = error; }
            finally { state.ReleaseObserverOrigin.Retire(); }
        }
        var dispatch = state.ReleaseEntered ? null : state.ReleaseDispatchFailure ?? TargetReleaseNoEntryCause(fact);
        var observation = state.ReleaseObserverFailure ?? state.ReleaseRestorationFailure ?? state.ReleaseRegistrationFailure
            ?? state.ReleaseAdoptionFailure ?? state.ReleaseReturnBookkeepingFailure ?? fact.SourceSupervisionFailure ?? fact.AttachmentFailure
            ?? fact.PublicationFailure ?? fact.SupervisorFailure;
        var unknown = state.ReleaseUnconfirmed || (state.ReleaseEntered && (!state.ReleaseReturned || !state.ReleaseHasValue || !state.ReleaseCompletionKnown))
            || fact.ReturnedOwnershipUnresolved || observation is not null;
        if (!state.ReleaseEntered && dispatch is null) { unknown = true; observation ??= state.MissingRelease; }
        var actual = state.ReleaseActualFailure;
        var failure = actual ?? dispatch ?? observation;
        if (unknown && failure is null) failure = state.MissingRelease;
        state.ReleaseUnconfirmed |= unknown;
        var kind = !state.ReleaseEntered && dispatch is not null ? BenchParticipantReleaseKind.DispatchNotEntered
            : unknown ? BenchParticipantReleaseKind.Unconfirmed : BenchParticipantReleaseKind.Returned;
        PublishTargetRelease(state, failure, kind, actualFailure: actual, dispatchFailure: dispatch, observationFailure: observation);
    }
    private void PublishTargetRelease(ParticipantState state, Exception? failure, BenchParticipantReleaseKind kind,
        Exception? actualFailure = null, Exception? dispatchFailure = null, Exception? observationFailure = null)
    {
        using var publication = BenchCallOrigin.EnterPublication();
        try
        {
            _launcher.BeforeObservationPublication(BenchOwnedWorkKind.TargetRelease);
            PublishRelease(state, failure, kind, actualFailure: actualFailure, dispatchFailure: dispatchFailure, observationFailure: observationFailure);
        }
        catch (Exception error)
        {
            state.ReleasePublicationFailure = error; state.ReleaseUnconfirmed = true;
            // Recovery projects only retained facts, bypassing the failed
            // publication hook. The preowned last resort needs no new record.
            BenchParticipantRelease recovered;
            try
            {
                recovered = new(state.Id, actualFailure ?? dispatchFailure ?? error,
                    kind == BenchParticipantReleaseKind.DispatchNotEntered ? kind : BenchParticipantReleaseKind.Unconfirmed,
                    ActualFailure: actualFailure, DispatchFailure: dispatchFailure, ObservationFailure: error);
            }
            catch (Exception) { recovered = state.ReleaseFallback; }
            lock (_sync) CommitRelease(state, state.Release ?? recovered);
            ScheduleReadyReleases();
        }
    }
    private static BenchTargetReleaseSettlementFact SnapshotTargetRelease(ParticipantState state)
    {
        // Completion implies a retained valid return. Acquire that barrier FIRST
        // so concurrent progress cannot produce a completed pending invocation.
        var joined = Volatile.Read(ref state.ReleaseWorkJoined);
        var work = state.ReleaseWork.Current;
        var completed = Volatile.Read(ref state.ReleaseCompletionKnown);
        var returned = completed || Volatile.Read(ref state.ReleaseReturned);
        var form = returned && state.ReleaseHasValue ? state.ReleaseReturnedValue.Form : BenchTargetReleaseForm.Invalid;
        // Ambiguous attachment may finish after an immutable negative receipt.
        // The live source facts retain that later actual result independently.
        var rawReturned = form == BenchTargetReleaseForm.ValueTask && work.RawResultReturned;
        completed |= rawReturned;
        var unconfirmed = state.ReleaseUnconfirmed || work.ReturnedOwnershipUnresolved || work.SourceSupervisionFailure is not null
            || work.AttachmentFailure is not null || state.ReleaseObserverFailure is not null || state.ReleaseRestorationFailure is not null
            || state.ReleaseRegistrationFailure is not null || state.ReleasePublicationFailure is not null;
        return new(new(returned || Volatile.Read(ref state.ReleaseEntered), returned, returned ? state.ReleaseInvocationFailure : null),
            form, completed, rawReturned ? work.RawResultFailure : completed ? state.ReleaseActualFailure : returned ? state.ReleaseInvocationFailure : null,
            unconfirmed, work, joined, state.ReleaseObserverFailure, state.ReleaseRestorationFailure,
            state.ReleaseRegistrationFailure, state.ReleasePublicationFailure, state.ReleaseReturnedTask is { IsCompleted: false });
    }
}
