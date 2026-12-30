using System.Collections.Frozen;
using System.Text.Json;

namespace HardwareTest.OpenTap.Plugins.Basic;

/// Per-run pause and operator interaction. Assigned onto steps before Execute — not process-global.
/// Called on the OpenTAP plan thread; must not touch Avalonia controls directly.
public interface IStepRuntime
{
    /// Confirmed custom Operator entries, keyed by the sidecar field ID.
    IReadOnlyDictionary<string, JsonElement> SessionFields => FrozenDictionary<string, JsonElement>.Empty;

    void WaitIfPaused();

    /// Keeps other steps waiting in <see cref="WaitIfPaused"/> until it is disposed, also between two requests.
    /// The step that holds them must not call WaitIfPaused itself. Null if the runtime cannot do this.
    IDisposable? HoldOtherSteps() => null;

    /// Blocks until the host returns a response (typically after Avalonia Continue).
    OperatorInteractionResponse RequestInteraction(OperatorInteractionRequest request);

    /// Samples on the owning OpenTAP plan thread while the prompt is pending.
    /// Keep each read bounded and honor the cancellation token.
    OperatorInteractionResponse RequestInteraction(OperatorInteractionRequest request, Func<CancellationToken, double?> read)
        => request.Readout is { RequireInRange: true }
            ? throw new NotSupportedException("This runtime does not support required live readings.")
            : RequestInteraction(request);

    /// Confirm-only attention: builds a request with no fields and invokes RequestInteraction.
    void RequestOperatorAttention(string message)
        => RequestInteraction(OperatorInteractionRequest.ConfirmOnly(message));
}

/// Runtime-owned meter for physical operations initiated by plan steps.
public interface IExecutionResourceBudget
{
    void ReserveHardwareOperations(int count);

    /// Safety cleanup has separate finite authority and is not charged to ordinary work.
    void ReserveSafetyCleanupOperations(int count) { }
}

/// <summary>
/// Trusted upper bounds for a step whose work cannot be inferred from a bundled
/// production step type. The host refuses safety cleanup without an explicit,
/// independently metered cleanup bound.
/// </summary>
public interface IExecutionResourceCost
{
    int MaximumHardwareOperations { get; }

    int MaximumSafetyCleanupOperations { get; }
}

/// Used when a step has no attached run context (idle / after detach).
public sealed class NoOpStepRuntime : IStepRuntime
{
    public static NoOpStepRuntime Instance { get; } = new();

    public void WaitIfPaused()
    {
    }

    public OperatorInteractionResponse RequestInteraction(OperatorInteractionRequest request)
        => OperatorInteractionResponse.Cancel(request.Id);
}
