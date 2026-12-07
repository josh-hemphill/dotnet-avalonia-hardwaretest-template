namespace HardwareTest.Core.Hardware.Safety;

public enum BenchTargetReleaseForm { Invalid, Completed, Task, ValueTask }

// Known task composition preserves all aggregate errors. Raw sources retain
// their exact ValueTask for one guarded attachment/consumption. Default is never
// a successful release; select Completed explicitly for a synchronous no-op.
internal readonly struct BenchTargetRelease
{
    internal BenchTargetReleaseForm Form { get; }
    internal Task? Task { get; }
    internal ValueTask ValueTask { get; }
    private BenchTargetRelease(BenchTargetReleaseForm form, Task? task = null, ValueTask valueTask = default)
    { Form = form; Task = task; ValueTask = valueTask; }
    internal static BenchTargetRelease Completed => new(BenchTargetReleaseForm.Completed);
    internal static BenchTargetRelease FromTask(Task task)
    { ArgumentNullException.ThrowIfNull(task); return new(BenchTargetReleaseForm.Task, task); }
    internal static BenchTargetRelease FromValueTask(ValueTask valueTask) => new(BenchTargetReleaseForm.ValueTask, valueTask: valueTask);
}
internal sealed class BenchTargetReleaseUnconfirmedException(Guid participantId, string reason, Exception? inner = null)
    : InvalidOperationException($"Target wrapper release is unconfirmed: {reason}. No release will be retried.", inner)
{ internal Guid ParticipantId { get; } = participantId; }
internal readonly record struct BenchTargetReleaseSettlementFact(BenchInvocationFact Invocation, BenchTargetReleaseForm Form,
    bool CompletionKnown, Exception? ActualFailure, bool OutcomeUnconfirmed, BenchOwnedOperationSnapshot Work,
    bool WorkJoined, Exception? ObserverFailure, Exception? RestorationFailure, Exception? RegistrationFailure,
    Exception? PublicationFailure, bool RetainedTaskPending);
