using OpenTap;

namespace HardwareTest.OpenTap.Plugins.Basic;

/// Implemented only by hosts that persist a restoration duty before presenting a physical change.
public interface IPhysicalInterventionRuntime : IStepRuntime
{
}

/// A separate type prevents an older prompt step from silently discarding restoration duties.
[Display("Physical intervention", Groups: ["HardwareTest", "Operator"])]
public sealed class PhysicalInterventionStep : RuntimeAwareTestStep
{
    [Display("Message", Order: 1)]
    public string Message { get; set; } = string.Empty;

    [Display("Restoration action ID", Order: 2)]
    public string RestorationActionId { get; set; } = string.Empty;

    [Display("Restoration instructions", Order: 3)]
    public string RestorationInstructions { get; set; } = string.Empty;

    public override void PrePlanRun()
    {
        if (((IRuntimeAwareStep)this).Runtime is not IPhysicalInterventionRuntime)
            throw new InvalidOperationException("This plan requires a host with durable physical restoration support.");
        base.PrePlanRun();
    }

    public override void Run()
    {
        TapThread.ThrowIfAborted();
        var request = OperatorInteractionRequest.ConfirmOnly(Message) with
        {
            Severity = OperatorPromptSeverity.Safety,
            Restoration = new(RestorationActionId, RestorationInstructions),
        };
        var response = RequestInteraction(request);
        TapThread.ThrowIfAborted();
        if (response.Cancelled)
        {
            UpgradeVerdict(Verdict.Aborted);
            return;
        }
        WaitIfPaused();
        Results.Publish("PhysicalIntervention", ["ActionId", "PromptId"], RestorationActionId, request.Id);
        UpgradeVerdict(Verdict.Pass);
    }
}
