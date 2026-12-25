using OpenTap;

namespace HardwareTest.OpenTap.Plugins.Basic;

/// When the operator may skip a timed wait.
public enum WaitSkipPolicy
{
    [Display("Not allowed")]
    Never,
    [Display("Before it starts")]
    BeforeStart,
    [Display("While waiting")]
    WhileWaiting,
    [Display("Before it starts or while waiting")]
    BeforeStartOrWhileWaiting,
}

/// What the operator's Pause does during a timed wait. Both choices stop the procedure between
/// operations, so nothing is left half measured.
public enum WaitPausePolicy
{
    [Display("Not allowed")]
    Never,
    [Display("Finish the wait, then pause")]
    AfterWait,
    [Display("Freeze the countdown")]
    FreezeCountdown,
}

/// Holds the procedure for a fixed time and shows a countdown. It performs no hardware work and
/// publishes no measurement: Pass means the full wait elapsed, NotSet means the operator skipped it.
[Display("Timed Wait", Groups: ["HardwareTest", "Operator"], Description: "Wait for a fixed time with a countdown on the Run board. No hardware actions or measurements.")]
public sealed class TimedWaitStep : RuntimeAwareTestStep
{
    public const string ResultName = "OperatorWait";
    public const string CompletedOutcome = "Completed";
    public const string SkippedOutcome = "Skipped";

    [Display("Message", Order: 1, Description: "Tells the technician what the procedure is waiting for.")]
    public string Message { get; set; } = "Waiting before the next step.";

    [Display("Duration", Order: 2)]
    [Unit("s")]
    public double DurationSeconds { get; set; } = 30;

    [Display("Operator can skip", Order: 3, Description: "Choosing 'before it starts' holds the procedure until the operator starts or skips the wait.")]
    public WaitSkipPolicy Skip { get; set; }

    [Display("Operator can pause", Order: 4, Description: "Lets the operator pause the program here instead of between measurements.")]
    public WaitPausePolicy Pause { get; set; }

    public TimedWaitStep()
        => Rules.Add(() => BasicExecutionLimits.IsValidWait(DurationSeconds),
            $"Duration must be greater than 0 and at most {BasicExecutionLimits.MaximumWaitSeconds} seconds.", nameof(DurationSeconds));

    public override void Run()
    {
        TapThread.ThrowIfAborted();
        BasicExecutionLimits.ValidateWait(DurationSeconds, nameof(DurationSeconds));
        WaitIfPaused();
        if (Skip is WaitSkipPolicy.BeforeStart or WaitSkipPolicy.BeforeStartOrWhileWaiting)
        {
            var offer = RequestInteraction(OperatorInteractionRequest.ForWait(Message, Name, DurationSeconds, canSkip: true, running: false));
            TapThread.ThrowIfAborted();
            if (offer.Cancelled)
            {
                UpgradeVerdict(Verdict.Aborted);
                return;
            }

            if (offer.Skipped)
            {
                Finish(SkippedOutcome, 0);
                WaitIfPaused();
                return;
            }
        }

        Log.Info("Timed wait: {0} s. {1}", DurationSeconds, Message);
        var response = RequestInteraction(OperatorInteractionRequest.ForWait(Message, Name, DurationSeconds,
            canSkip: Skip is WaitSkipPolicy.WhileWaiting or WaitSkipPolicy.BeforeStartOrWhileWaiting, running: true, Pause));
        TapThread.ThrowIfAborted();
        if (response.Cancelled)
        {
            UpgradeVerdict(Verdict.Aborted);
            return;
        }

        // A host that merely acknowledges the prompt did not hold the procedure.
        if (!response.Skipped && !response.WaitElapsed)
            throw new InvalidOperationException("This plan requires a host that supports timed waits.");
        Finish(response.Skipped ? SkippedOutcome : CompletedOutcome, response.WaitedSeconds);
        // Hold here, not in the next step: not every step can pause before it touches hardware.
        WaitIfPaused();
    }

    private void Finish(string outcome, double elapsed)
    {
        Results.Publish(ResultName, ["Outcome", "PlannedSeconds", "ElapsedSeconds"], outcome, DurationSeconds, Math.Round(elapsed, 3));
        if (outcome == CompletedOutcome) UpgradeVerdict(Verdict.Pass);
        else Log.Info("Timed wait skipped by the operator.");
    }
}
