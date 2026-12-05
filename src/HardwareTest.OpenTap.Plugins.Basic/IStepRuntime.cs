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

    /// Blocks until the host returns a response (typically after Avalonia Continue).
    OperatorInteractionResponse RequestInteraction(OperatorInteractionRequest request);

    /// Samples on the owning OpenTAP plan thread while the prompt is pending.
    /// Keep each read bounded and honor the cancellation token.
    OperatorInteractionResponse RequestInteraction(OperatorInteractionRequest request, Func<CancellationToken, double?> read)
        => RequestInteraction(request);

    /// Confirm-only attention: builds a request with no fields and invokes RequestInteraction.
    void RequestOperatorAttention(string message)
        => RequestInteraction(OperatorInteractionRequest.ConfirmOnly(message));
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
