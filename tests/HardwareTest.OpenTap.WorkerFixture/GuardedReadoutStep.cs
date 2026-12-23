using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;

namespace HardwareTest.OpenTap.WorkerFixture;

/// A scripted live prompt for the real isolated Worker. No instrument or timer thread.
[Display("Guarded readout fixture")]
public sealed class GuardedReadoutStep : RuntimeAwareTestStep, IExecutionResourceCost
{
    public int MaximumHardwareOperations => 0;
    public int MaximumSafetyCleanupOperations => 0;
    public bool StartInRange { get; set; }

    public override void Run()
    {
        var sequence = 0;
        var prompt = OperatorInteractionRequest.ConfirmOnly("Adjust fixture") with
        {
            Severity = OperatorPromptSeverity.Safety,
            ReadoutSequence = 17,
            Readout = new("Meter", "V", 1) { Target = 1, LimitLow = 0.995, LimitHigh = 1.005, Format = "F3", RequireInRange = true },
        };
        var response = RequestInteraction(prompt, token =>
        {
            token.ThrowIfCancellationRequested();
            return ++sequence switch
            {
                1 => StartInRange ? 0.995 : 0.990,
                2 => throw new IOException("Scripted lost reading"),
                3 => double.NaN,
                4 => 1.010,
                _ => 1.005,
            };
        });
        UpgradeVerdict(response.Cancelled ? Verdict.Aborted :
            response.ReadoutSequence == sequence && sequence >= 5 ? Verdict.Pass : Verdict.Fail);
    }
}
