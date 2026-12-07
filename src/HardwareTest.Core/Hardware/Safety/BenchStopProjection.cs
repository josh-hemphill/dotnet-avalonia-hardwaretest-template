using System.Runtime.CompilerServices;

namespace HardwareTest.Core.Hardware.Safety;

// This mapper reads only concrete owned data. It never formats an exception or
// calls an adapter, target, user clock, or capability/property supplied by one.
internal static class BenchStopProjection
{
    private sealed class ErrorIdentity { internal readonly Guid Id = Guid.NewGuid(); }
    private static readonly ConditionalWeakTable<Exception, ErrorIdentity> ErrorIds = new();
    private static readonly ConditionalWeakTable<BenchStopReceipt, BenchOwnershipResult> Settlements = new();
    private static Guid ErrorId(Exception error) => ErrorIds.GetValue(error, static _ => new()).Id;
    private static string TypeName(Exception error)
    {
        var name = error.GetType().FullName ?? error.GetType().Name;
        return name.Length <= 512 ? name : name[..512];
    }
    private static BenchError Error(Exception error)
    {
        const int maximumNodes = 32, maximumDepth = 8, maximumWidth = 16;
        var causes = new List<BenchErrorCause>(); var truncated = false;
        // Reference identity avoids arbitrary Equals/GetHashCode overrides.
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance) { error };
        void Visit(Exception parent, int parentIndex, int depth)
        {
            IReadOnlyList<Exception> children = parent is AggregateException aggregate ? aggregate.InnerExceptions
                : parent.InnerException is { } inner ? Array.AsReadOnly(new[] { inner }) : Array.Empty<Exception>();
            if (children.Count == 0) return;
            if (depth == maximumDepth) { truncated = true; return; }
            var count = Math.Min(children.Count, maximumWidth);
            if (count != children.Count) truncated = true;
            for (var index = 0; index < count; index++)
            {
                if (causes.Count == maximumNodes) { truncated = true; return; }
                var child = children[index];
                if (!visited.Add(child)) { truncated = true; continue; }
                var childIndex = causes.Count;
                causes.Add(new(ErrorId(child), TypeName(child), parentIndex));
                Visit(child, childIndex, depth + 1);
            }
        }
        Visit(error, -1, 0);
        return new(ErrorId(error), TypeName(error), causes.AsReadOnly(), truncated);
    }
    private sealed class Facts
    {
        private readonly List<BenchFailure> _failures = [];
        internal IReadOnlyList<BenchFailure> Failures => _failures.AsReadOnly();
        internal void Failure(Guid id, string phase, Exception? error)
        { if (error is not null) _failures.Add(new(id, phase, Error(error))); }
        internal BenchWorkFacts? Work(BenchOwnedOperationSnapshot? value)
        {
            if (value is not { } work) return null;
            Failure(work.Id, "Work.Preparation", work.PreparationFailure); Failure(work.Id, "Work.Launcher", work.LauncherFailure);
            Failure(work.Id, "Work.Supervisor", work.SupervisorFailure); Failure(work.Id, "Work.BodyTask", work.BodyTaskFailure);
            Failure(work.Id, "Work.Publication", work.PublicationFailure); Failure(work.Id, "Work.Actual", work.ActualFailure);
            Failure(work.Id, "Work.ActualTask", work.ActualTaskFailure); Failure(work.Id, "Work.Attachment", work.AttachmentFailure);
            Failure(work.Id, "Work.RawResult", work.RawResultFailure); Failure(work.Id, "Work.SourceSupervision", work.SourceSupervisionFailure);
            return new(work.Id, work.Kind, work.Handoff, work.BodyEntered, work.BodyReturned, work.BodyTaskPending,
                work.ActualEntered, work.ActualReturned, work.ActualTaskPending, work.RawValueTaskRetained,
                work.AttachmentAttempted, work.AdoptionClosed, work.RawConsumptionEntered, work.RawResultReturned, work.ReturnedOwnershipUnresolved);
        }
        internal BenchControlFacts Control(Guid id, BenchControlKind kind, BenchControlOutcome? actual,
            BenchControlOwnershipOutcome? ownership, Exception? notification, BenchOwnedOperationSnapshot? work = null)
        {
            Failure(id, "Control.Actual", actual?.Failure); Failure(id, "Control.Supervision", ownership?.SupervisionFailure);
            Failure(id, "Control.Observation", ownership?.ObservationFailure); Failure(id, "Control.Finalization", ownership?.FinalizationFailure);
            Failure(id, "Control.Notification", notification);
            return new(id, kind, actual is not null, actual?.Started ?? false, actual?.NoStart ?? false,
                actual?.OutcomeUnconfirmed ?? false, ownership is not null, ownership?.OwnershipUnresolved ?? false, Work(work));
        }
        internal BenchReleaseFacts Release(Guid id, BenchTargetReleaseSettlementFact value)
        {
            Failure(id, "Release.Invocation", value.Invocation.Failure); Failure(id, "Release.Actual", value.ActualFailure);
            Failure(id, "Release.Observer", value.ObserverFailure); Failure(id, "Release.Restoration", value.RestorationFailure);
            Failure(id, "Release.Registration", value.RegistrationFailure); Failure(id, "Release.Publication", value.PublicationFailure);
            return new(value.Form, value.Invocation.Entered, value.Invocation.Returned, value.CompletionKnown,
                value.OutcomeUnconfirmed, value.WorkJoined, value.RetainedTaskPending, Work(value.Work)!);
        }
        internal void ReleaseResult(BenchParticipantRelease? result)
        {
            if (result is null) return;
            Failure(result.ParticipantId, "Release.Result", result.Failure); Failure(result.ParticipantId, "Release.ResultActual", result.ActualFailure);
            Failure(result.ParticipantId, "Release.Dispatch", result.DispatchFailure); Failure(result.ParticipantId, "Release.Observation", result.ObservationFailure);
            if (result.BlockingControls is { } blocking)
                foreach (var control in blocking) _ = Control(control.Id, control.Kind, control.Actual, control, null);
        }
        internal BenchParticipantFacts Participant(BenchParticipantSettlementFact value)
        {
            Failure(value.Id, "Stop.Invocation", value.StopInvocation.Failure); Failure(value.Id, "Stop.Initiation", value.Initiation?.Failure);
            Failure(value.Id, "Stop.Observer", value.StopObserverFailure); Failure(value.Id, "Stop.Observation", value.StopObservationFailure);
            Failure(value.Id, "Stop.ControlsObservation", value.ControlObservationFailure); Failure(value.Id, "Stop.Restoration", value.StopRestorationFailure);
            ReleaseResult(value.Release);
            var controls = value.Controls is { } available ? Array.AsReadOnly(available.Select(control =>
                Control(control.Id, control.Kind, control.Actual, control.Ownership, control.NotificationFailure)).ToArray()) : Array.AsReadOnly(Array.Empty<BenchControlFacts>());
            return new(value.Id, value.ResourceRetirementConfirmed, value.ActivitiesPending,
                value.InitiationState, value.ControlsState,
                value.Initiation?.Dispatch, value.StopInvocation.Entered, value.StopInvocation.Returned, value.StopWorkJoined,
                value.StopRecoveryJoined, value.ControlsState == BenchObservationState.Unavailable ? null : value.ControlJoinPending, value.Release is null, value.Release?.Kind,
                Work(value.StopWork), Release(value.Id, value.ReleaseFacts), controls);
        }
        internal BenchParticipantFacts Participant(BenchParticipantObservation value)
        {
            // Completed projections precede their prerequisite/work samples.
            // These independently sampled live channels are not a global lock snapshot.
            var initiationCompleted = value.Initiation.IsCompleted; var controlsCompleted = value.Controls.IsCompleted;
            var release = value.CurrentRelease; var controlsDone = value.CurrentControls;
            var initiation = value.CurrentStop; var invocation = value.StopInvocation;
            var controls = value.ReservedControls is { } available ? Array.AsReadOnly(available.Select(control =>
            {
                var ownership = control.CurrentOwnership; var actual = ownership?.Actual ?? control.Current;
                return Control(control.Id, control.Kind, actual, ownership, control.NotificationFailure, control.Work.Current);
            }).ToArray()) : Array.AsReadOnly(Array.Empty<BenchControlFacts>());
            Failure(value.Id, "Stop.Invocation", invocation.Failure); Failure(value.Id, "Stop.Initiation", initiation?.Failure);
            Failure(value.Id, "Stop.Observer", value.StopObserverFailure); Failure(value.Id, "Stop.Restoration", value.StopRestorationFailure);
            Failure(value.Id, "Stop.Observation", value.InitiationObservationFailure);
            Failure(value.Id, "Stop.ControlsObservation", value.ControlObservationFailure);
            ReleaseResult(release);
            var stopWork = value.StopWork?.Current;
            return new(value.Id, value.ResourceRetirementConfirmed, value.ActivitiesPending,
                initiation is not null ? BenchObservationState.Available : initiationCompleted ? BenchObservationState.Unavailable : BenchObservationState.Pending,
                controlsDone is not null ? BenchObservationState.Available : controlsCompleted ? BenchObservationState.Unavailable : BenchObservationState.Pending,
                initiation?.Dispatch, invocation.Entered, invocation.Returned,
                // A live work snapshot alone does not prove the owner's join.
                null, null, controlsDone is not null ? false : controlsCompleted ? null : true, release is null, release?.Kind, Work(stopWork),
                value.ReleaseFacts is { } facts ? Release(value.Id, facts) : null, controls);
        }
        internal BenchResourceFacts Resource(Guid id, BenchPageResourceFact value)
        {
            var prefix = "Page." + value.Resource + ".";
            Failure(id, prefix + "Native", value.NativeFailure); Failure(id, prefix + "Policy", value.PolicyFailure);
            Failure(id, prefix + "Delivery", value.DeliveryFailure); Failure(id, prefix + "Observation", value.ObservationFailure);
            Failure(id, prefix + "DeliverySetup", value.DeliverySetupFailure); Failure(id, prefix + "DeliveryExit", value.DeliveryExitFailure);
            Failure(id, prefix + "DeliveryRestoration", value.DeliveryRestorationFailure);
            return new(value.Resource, value.NativeEntered, value.NativeReturned, value.NativeSucceeded, value.PolicyEntered, value.PolicyReturned);
        }
        internal BenchPageFacts? Page(Guid id, BenchPageRetirement? page)
        {
            if (page is not { } value) return null;
            Failure(id, "Page.Publication", value.PublicationFailure); Failure(id, "Page.Observer", value.ObserverFailure);
            Failure(id, "Page.Finalization", value.FinalizationFailure); Failure(id, "Page.ObservationPublication", value.ObservationPublicationFailure);
            foreach (var error in value.ReleaseFailures) Failure(id, "Page.Release", error);
            var resources = value.Resources is { } available ? Array.AsReadOnly(available.Select(resource => Resource(id, resource)).ToArray())
                : Array.AsReadOnly(Array.Empty<BenchResourceFacts>());
            return new(value.OwnershipConfirmed, value.WrapperDisposalsCompleted, value.WorkJoined, value.ExpectedResources, Work(value.Work), resources);
        }
        internal BenchMapFacts Map(Guid id, BenchMapRetirementResult value, BenchMapSupervisionFact? live = null,
            BenchPageLifetimeFact? lifetime = null, IReadOnlyList<BenchPageReleaseOperationObservation>? resources = null,
            BenchPageRetirement? currentPage = null, Exception? lateFailure = null)
        {
            Failure(id, "Map.Close", value.CloseFailure); Failure(id, "Map.Supervision", value.SupervisionFailure);
            Failure(id, "Map.LateSupervision", lateFailure);
            if (value.BlockingReleases is { } blocking) foreach (var release in blocking) ReleaseResult(release);
            var facts = live ?? value.WorkFacts;
            if (facts is { } work)
            {
                Failure(id, "Map.CloseInvocation", work.Close.Failure); Failure(id, "Map.Bookkeeping", work.BookkeepingFailure);
                Failure(id, "Map.Observer", work.ObserverFailure); Failure(id, "Map.Finalization", work.FinalizationFailure);
                Failure(id, "Map.Publication", work.PublicationFailure);
            }
            var liveResources = resources is { } sources ? Array.AsReadOnly(sources.Select(resource => Resource(id, resource.Current)).ToArray())
                : Array.AsReadOnly(Array.Empty<BenchResourceFacts>());
            return new(value.State, facts?.PageRequested == true || lifetime?.Requested == true, facts?.PageProjectionPending ?? false,
                facts?.WorkJoined ?? false, facts?.PageWorkJoined ?? false, facts?.Close.Entered ?? false, facts?.Close.Returned ?? false,
                Work(facts?.Work), Work(facts?.PageWork ?? lifetime?.Work), Page(id, currentPage ?? value.Page),
                lifetime?.Stage, lifetime?.PinsDrained, lifetime?.BorrowsDrained, liveResources);
        }
        internal BenchAdapterFacts Adapter(Guid id, BenchAdapterSettlementFact value)
        {
            Failure(id, "Adapter.Invocation", value.InvocationFailure); Failure(id, "Adapter.Supervision", value.SupervisionFailure);
            Failure(id, "Adapter.Observer", value.ObserverFailure);
            return new(value.InvocationEntered, value.InvocationReturned, Work(value.Work), value.WorkJoined);
        }
    }
    internal static BenchAdapterResult Adapter(BenchSafetyReceipt value)
    {
        var facts = new Facts();
        facts.Failure(value.AttemptId, "Adapter.Invocation", value.CallbackFailure);
        facts.Failure(value.AttemptId, "Adapter.Dispatch", value.DispatchFailure);
        facts.Failure(value.AttemptId, "Adapter.Observation", value.ObservationFailure);
        return new(value.AttemptId, value.ActionId, value.Outcome, value.Status, facts.Failures);
    }
    internal static BenchOwnershipResult Settlement(BenchStopReceipt value) => Settlements.GetValue(value, static source =>
    {
        var facts = new Facts();
        facts.Failure(source.AttemptId, "Owner.Reopen", source.ReopenFailure);
        facts.Failure(source.AttemptId, "Owner.Revocation", source.RevocationFailure);
        var participants = Array.AsReadOnly(source.ParticipantFacts.Select(facts.Participant).ToArray());
        var adapter = facts.Adapter(source.AttemptId, source.AdapterFacts); var map = facts.Map(source.AttemptId, source.MapAtSettlement);
        return new(source.AttemptId, source.Ownership, source.AdmissionReopened, source.EmergencyStateAtSettlement,
            source.Safety is { } safety ? Adapter(safety) : null, source.OrdinaryAdmissionPending, participants, adapter, map, facts.Failures);
    });
    internal static BenchLiveDiagnostics Live(Guid id, BenchSafetyObservation observation,
        IReadOnlyList<BenchParticipantObservation> participants, BenchMapRetirementObservation map)
    {
        var facts = new Facts();
        var emergency = observation.Emergency; var receipt = observation.CurrentReceipt;
        if (receipt is { } published) emergency = published.Outcome == BenchEmergencyOutcome.NeverRequested ? BenchEmergencyState.NeverRequested : BenchEmergencyState.Terminal;
        var currentMap = map.Current; var currentPage = map.CurrentPage;
        var lifetime = map.PageLifetime?.Current; var mapFacts = map.LiveFacts;
        var publicMap = facts.Map(id, currentMap, mapFacts, lifetime, map.PageLifetime?.Resources, currentPage, map.LateSupervisionFailure);
        var publicParticipants = Array.AsReadOnly(participants.Select(facts.Participant).ToArray());
        var invocation = observation.Invocation;
        facts.Failure(id, "Owner.Close", observation.OwnerCloseFailure); facts.Failure(id, "Owner.Revocation", observation.RevocationFailure);
        facts.Failure(id, "Adapter.Invocation", invocation.Failure); facts.Failure(id, "Adapter.Supervision", observation.AdapterSupervisorFailure);
        facts.Failure(id, "Adapter.Observer", observation.AdapterObserverFailure);
        var adapter = new BenchAdapterFacts(invocation.Entered, invocation.Returned, facts.Work(observation.AdapterWork?.Current), null);
        return new(id, emergency, observation.Status, receipt is { } terminal ? Adapter(terminal) : null, adapter, publicParticipants, publicMap, facts.Failures);
    }
}
