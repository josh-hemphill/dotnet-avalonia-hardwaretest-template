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
/// The planned and counted seconds are recorded either way, also when the run stops during the wait.
[Display("Timed Wait", Groups: ["HardwareTest", "Operator"], Description: "Wait for a fixed time with a countdown on the Run board. No hardware actions or measurements.")]
public sealed class TimedWaitStep : RuntimeAwareTestStep
{
    public const string ResultName = "OperatorWait";
    public const string CompletedOutcome = "Completed";
    public const string SkippedOutcome = "Skipped";
    public const string StoppedOutcome = "Stopped";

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
            FormattableString.Invariant($"Duration must be {BasicExecutionLimits.MinimumWaitSeconds} to {BasicExecutionLimits.MaximumWaitSeconds} seconds."), nameof(DurationSeconds));

    public override void Run()
    {
        TapThread.ThrowIfAborted();
        BasicExecutionLimits.ValidateWait(DurationSeconds, nameof(DurationSeconds));
        try
        {
            WaitIfPaused();
        }
        catch (OperationCanceledException)
        {
            Finish(StoppedOutcome, 0);
            throw;
        }

        string outcome;
        double waited;
        // Start closes the offer before the countdown opens. No other branch may begin a step in between.
        using (HoldOtherSteps()) (outcome, waited) = OfferAndCount();
        // Record first. A stop that arrives now ends the program, not the wait that already ended.
        Finish(outcome, waited);
        // The answer can also arrive just before the stop itself.
        HoldIfPaused();
    }

    private (string Outcome, double Waited) OfferAndCount()
    {
        if (Skip is WaitSkipPolicy.BeforeStart or WaitSkipPolicy.BeforeStartOrWhileWaiting)
        {
            var offer = RequestInteraction(OperatorInteractionRequest.ForWait(Message, Name, DurationSeconds, canSkip: true, running: false, Pause,
                canSkipLater: Skip == WaitSkipPolicy.BeforeStartOrWhileWaiting));
            if (offer.Skipped) return (SkippedOutcome, 0);
            if (offer.Cancelled || TapThread.Current.AbortToken.IsCancellationRequested) return (StoppedOutcome, 0);
        }

        Log.Info("Timed wait: {0} s. {1}", DurationSeconds, Message);
        var response = RequestInteraction(OperatorInteractionRequest.ForWait(Message, Name, DurationSeconds,
            canSkip: Skip is WaitSkipPolicy.WhileWaiting or WaitSkipPolicy.BeforeStartOrWhileWaiting, running: true, Pause));
        if (response.Cancelled) return (StoppedOutcome, response.WaitedSeconds);
        if (response.Skipped) return (SkippedOutcome, response.WaitedSeconds);
        if (response.WaitElapsed) return (CompletedOutcome, response.WaitedSeconds);
        // A host that merely acknowledges the prompt did not hold the procedure.
        TapThread.ThrowIfAborted();
        throw new InvalidOperationException("This plan requires a host that supports timed waits.");
    }

    /// Holds here, not in the next step: not every step can pause before it touches hardware. The pause comes first,
    /// because the program goes on after a Time Guard that ended this step. A stopped run ends the pause itself.
    private void HoldIfPaused()
    {
        WaitIfPaused();
        TapThread.ThrowIfAborted();
    }

    private void Finish(string outcome, double elapsed)
    {
        // Rounding up would make a wait that was cut short at the last moment read as a full one.
        elapsed = (double)decimal.Round((decimal)elapsed, 3, outcome == CompletedOutcome ? MidpointRounding.ToEven : MidpointRounding.ToZero);
        // Nor may a full one read as cut short when its duration has more decimals.
        if (outcome == CompletedOutcome) elapsed = Math.Max(elapsed, DurationSeconds);
        Results.Publish(ResultName, ["Outcome", "PlannedSeconds", "WaitedSeconds"], outcome, DurationSeconds, elapsed);
        switch (outcome)
        {
            case CompletedOutcome: UpgradeVerdict(Verdict.Pass); break;
            case StoppedOutcome: UpgradeVerdict(Verdict.Aborted); break;
            default: Log.Info("Timed wait skipped by the operator."); break;
        }
    }
}
