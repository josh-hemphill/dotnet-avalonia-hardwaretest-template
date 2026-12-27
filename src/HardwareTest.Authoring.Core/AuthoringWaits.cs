using System.Globalization;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Authoring;

/// Defaults, row text and lookup for timed waits in either phase.
public static class AuthoringWaits
{
    public static readonly string DurationRequirement =
        $"Enter a wait time greater than 0 and at most {BasicExecutionLimits.MaximumWaitSeconds} seconds.";

    public static readonly string DurationHelp =
        $"The whole program can wait and acquire for up to {BasicExecutionLimits.MaximumPlannedDwellMilliseconds / 1_000} seconds ({BasicExecutionLimits.MaximumPlannedDwellMilliseconds / 60_000} minutes), repeats included.";

    internal static TimedWaitDraft NewWait { get; } = new("Timed Wait", "Waiting before the next step.", 30);

    public static string Describe(TimedWaitDraft wait)
    {
        ArgumentNullException.ThrowIfNull(wait);
        var text = $"Wait {wait.DurationSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s";
        if (wait.Skip != WaitSkipPolicy.Never) text += " · can skip";
        if (wait.Pause != WaitPausePolicy.Never) text += " · can pause";
        return text;
    }

    /// Operator refuses a program whose waits and timed acquisitions exceed the run's dwell budget.
    /// Reported only when a wait contributes, at the wait that takes the most time. A wait
    /// with an unusable time is its own problem, so the total waits until that is fixed.
    internal static (Guid NodeId, string Message)? TotalIssue(ProgramDraft draft)
    {
        var parts = draft.Setup.OfType<TimedWaitSetup>()
            .Select(action => (action.NodeId, IsWait: true, Milliseconds: WaitMilliseconds(action.Wait)))
            .Concat(Dwell(draft.Measure, 1)).ToArray();
        var total = parts.Sum(part => part.Milliseconds);
        const long Limit = BasicExecutionLimits.MaximumPlannedDwellMilliseconds;
        if (!(total > Limit) || !parts.Any(part => part.IsWait)) return null;
        static string Seconds(double milliseconds)
        {
            return (milliseconds / 1_000).ToString("0.###", CultureInfo.InvariantCulture);
        }

        return (parts.Where(part => part.IsWait).MaxBy(part => part.Milliseconds).NodeId,
            $"Waits and timed acquisitions take {Seconds(total)} s in one run, repeats included. Operator refuses to run a program above {Seconds(Limit)} s. Shorten a wait or repeat it less often.");
    }

    private static IEnumerable<(Guid NodeId, bool IsWait, double Milliseconds)> Dwell(IEnumerable<MeasureNode> nodes, double times)
        => nodes.SelectMany(node => node switch
        {
            WaitNode wait => [(wait.NodeId, true, WaitMilliseconds(wait.Wait) * times)],
            SectionNode section => Dwell(section.Children, times),
            RepeatNode repeat => Dwell(repeat.Children, times * Math.Max(repeat.Count, 1)),
            MetricNode { Metric.Source: MeasureSource source } => [(node.NodeId, false, AcquisitionMilliseconds(source) * times)],
            _ => Array.Empty<(Guid, bool, double)>(),
        });

    /// An unusable time makes the total not a number, so it cannot exceed the limit.
    private static double WaitMilliseconds(TimedWaitDraft wait)
        => BasicExecutionLimits.IsValidWait(wait.DurationSeconds) ? BasicExecutionLimits.WaitMilliseconds(wait.DurationSeconds) : double.NaN;

    private static double AcquisitionMilliseconds(MeasureSource source)
    {
        var count = source.FunctionId switch
        {
            AuthoringFunctionIds.BasicAcquireVoltage => "SampleCount",
            AuthoringFunctionIds.BasicBitSweepAcquire => "BitCount",
            _ => null,
        };
        return count is not null
            && int.TryParse(source.Settings.GetValueOrDefault(count), CultureInfo.InvariantCulture, out var samples)
            && int.TryParse(source.Settings.GetValueOrDefault("IntervalMs"), CultureInfo.InvariantCulture, out var interval)
            ? Math.Max(samples - 1d, 0) * Math.Max(interval, 0) : 0;
    }

    internal static IEnumerable<(Guid NodeId, TimedWaitDraft Wait)> In(ProgramDraft draft)
        => draft.Setup.OfType<TimedWaitSetup>().Select(action => (action.NodeId, action.Wait)).Concat(In(draft.Measure));

    private static IEnumerable<(Guid NodeId, TimedWaitDraft Wait)> In(IEnumerable<MeasureNode> nodes)
        => nodes.SelectMany(node => node switch
        {
            WaitNode wait => [(wait.NodeId, wait.Wait)],
            SectionNode section => In(section.Children),
            RepeatNode repeat => In(repeat.Children),
            _ => [],
        });
}
