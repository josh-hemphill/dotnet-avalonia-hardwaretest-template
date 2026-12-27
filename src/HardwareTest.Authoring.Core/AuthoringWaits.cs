using System.Globalization;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Authoring;

/// Defaults, row text and lookup for timed waits in either phase.
public static class AuthoringWaits
{
    public static readonly string DurationRequirement =
        $"Enter a wait time greater than 0 and at most {BasicExecutionLimits.MaximumWaitSeconds} seconds.";

    public static readonly string DurationHelp =
        $"At most {BasicExecutionLimits.MaximumWaitSeconds} seconds. All waits and timed acquisitions in one program, repeats included, can take {BasicExecutionLimits.MaximumPlannedDwellMilliseconds / 60_000} minutes together.";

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
        if (In(draft).Any(item => !BasicExecutionLimits.IsValidWait(item.Wait.DurationSeconds))) return null;
        var parts = draft.Setup.OfType<TimedWaitSetup>()
            .Select(action => (action.NodeId, IsWait: true, action.Wait.DurationSeconds))
            .Concat(Dwell(draft.Measure, 1))
            .Where(part => double.IsFinite(part.DurationSeconds) && part.DurationSeconds > 0).ToArray();
        var total = parts.Sum(part => part.DurationSeconds);
        const double Limit = BasicExecutionLimits.MaximumPlannedDwellMilliseconds / 1_000d;
        if (total <= Limit || !parts.Any(part => part.IsWait)) return null;
        static string Seconds(double value)
        {
            return value.ToString("#,0.#", CultureInfo.InvariantCulture);
        }

        return (parts.Where(part => part.IsWait).MaxBy(part => part.DurationSeconds).NodeId,
            $"Waits and timed acquisitions take {Seconds(total)} s in one run, repeats included. Operator refuses to run a program above {Seconds(Limit)} s. Shorten a wait or repeat it less often.");
    }

    private static IEnumerable<(Guid NodeId, bool IsWait, double DurationSeconds)> Dwell(IEnumerable<MeasureNode> nodes, double times)
        => nodes.SelectMany(node => node switch
        {
            WaitNode wait => [(wait.NodeId, true, wait.Wait.DurationSeconds * times)],
            SectionNode section => Dwell(section.Children, times),
            RepeatNode repeat => Dwell(repeat.Children, times * Math.Max(repeat.Count, 0)),
            MetricNode { Metric.Source: MeasureSource source } => [(node.NodeId, false, AcquisitionSeconds(source) * times)],
            _ => Array.Empty<(Guid, bool, double)>(),
        });

    private static double AcquisitionSeconds(MeasureSource source)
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
            ? (samples - 1d) * interval / 1_000 : 0;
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
