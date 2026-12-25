using System.Globalization;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Authoring;

/// Defaults, row text and lookup for timed waits in either phase.
public static class AuthoringWaits
{
    public static readonly string DurationRequirement =
        $"Enter a wait time greater than 0 and at most {BasicExecutionLimits.MaximumWaitSeconds} seconds.";

    internal static TimedWaitDraft NewWait { get; } = new("Timed Wait", "Waiting before the next step.", 30);

    public static string Describe(TimedWaitDraft wait)
    {
        ArgumentNullException.ThrowIfNull(wait);
        var text = $"Wait {wait.DurationSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s";
        if (wait.Skip != WaitSkipPolicy.Never) text += " · can skip";
        if (wait.Pause != WaitPausePolicy.Never) text += " · can pause";
        return text;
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
