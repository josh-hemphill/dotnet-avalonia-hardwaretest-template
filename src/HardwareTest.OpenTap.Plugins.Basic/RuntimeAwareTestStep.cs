using System.Collections.Frozen;
using System.Text.Json;
using OpenTap;

namespace HardwareTest.OpenTap.Plugins.Basic;

/// OpenTAP step that receives a per-run <see cref="IStepRuntime"/> from the host.
public interface IRuntimeAwareStep
{
    IStepRuntime? Runtime { get; }

    void AttachRuntime(IStepRuntime runtime);
}

/// Base for HardwareTest steps that honor pause and operator interaction.
public abstract class RuntimeAwareTestStep : TestStep, IRuntimeAwareStep
{
    private IStepRuntime? _runtime;

    IStepRuntime? IRuntimeAwareStep.Runtime => _runtime;

    public void AttachRuntime(IStepRuntime runtime)
        => _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));

    protected IReadOnlyDictionary<string, JsonElement> SessionFields =>
        _runtime?.SessionFields ?? FrozenDictionary<string, JsonElement>.Empty;

    protected void WaitIfPaused() => _runtime?.WaitIfPaused();

    /// <inheritdoc cref="IStepRuntime.HoldOtherSteps"/>
    protected IDisposable? HoldOtherSteps() => _runtime?.HoldOtherSteps();

    protected void ReserveHardwareOperations(int count)
        => (_runtime as IExecutionResourceBudget)?.ReserveHardwareOperations(count);

    protected void ReserveSafetyCleanupOperations(int count)
        => (_runtime as IExecutionResourceBudget)?.ReserveSafetyCleanupOperations(count);

    protected OperatorInteractionResponse RequestInteraction(OperatorInteractionRequest request)
        => _runtime?.RequestInteraction(request.ForStep(Id, Name))
           ?? OperatorInteractionResponse.Cancel(request.Id);

    protected OperatorInteractionResponse RequestInteraction(OperatorInteractionRequest request, Func<CancellationToken, double?> read)
        => _runtime?.RequestInteraction(request.ForStep(Id, Name), read)
           ?? OperatorInteractionResponse.Cancel(request.Id);

    protected void RequestOperatorAttention(string message)
        => _runtime?.RequestOperatorAttention(message);
}
