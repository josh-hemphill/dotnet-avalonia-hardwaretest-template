using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml;
using System.Xml.Linq;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;

namespace HardwareTest.Authoring;

/// Defaults, row text and lookup for timed waits in either phase.
public static class AuthoringWaits
{
    public static readonly string DurationRequirement =
        FormattableString.Invariant($"Enter a wait time from {BasicExecutionLimits.MinimumWaitSeconds} to {BasicExecutionLimits.MaximumWaitSeconds} seconds.");

    public static readonly string DurationHelp =
        $"The whole program can wait and acquire for up to {BasicExecutionLimits.MaximumPlannedDwellMilliseconds / 1_000} seconds ({BasicExecutionLimits.MaximumPlannedDwellMilliseconds / 60_000} minutes), repeats included.";

    internal static TimedWaitDraft NewWait { get; } = new("Timed Wait", "Waiting before the next step.", 30);

    /// Names a new or copied wait apart from every other step. Operator blocks a program in which two
    /// steps share a path, and two loops give their steps the same path.
    internal static TimedWaitDraft WithUniqueName(TimedWaitDraft wait, ISet<string> used)
    {
        var name = wait.Name;
        // "Soak 2" is followed by "Soak 3", not by "Soak 2 2".
        var space = name.LastIndexOf(' ');
        var (stem, number) = space > 0 && int.TryParse(name.AsSpan(space + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var last)
            && last < int.MaxValue / 2 ? (name[..space], last) : (name, 1);
        while (!used.Add(name)) name = $"{stem} {(++number).ToString(CultureInfo.InvariantCulture)}";
        return wait with { Name = name };
    }

    internal static HashSet<string> StepNames(ProgramDraft draft)
    {
        static IEnumerable<string> Names(IEnumerable<MeasureNode> nodes)
        {
            return nodes.SelectMany(node => node switch
            {
                WaitNode wait => [wait.Wait.Name],
                MetricNode metric => [metric.Metric.Name],
                SectionNode section => Names(section.Children).Prepend(section.Name),
                RepeatNode repeat => Names(repeat.Children),
                RawStepNode raw => ImportedNames(raw),
                _ => [],
            });
        }

        // A step that Authoring keeps as it was, such as a disabled one, still has its name in the program.
        static IEnumerable<string> ImportedNames(RawStepNode raw)
        {
            try
            {
                return XElement.Parse(raw.XmlFragment).DescendantsAndSelf().Where(element => element.Name.LocalName == "TestStep")
                    .Select(step => step.Elements().FirstOrDefault(element => element.Name.LocalName == "Name")?.Value ?? string.Empty);
            }
            catch (XmlException)
            {
                return []; // The compiler reports a step that cannot be read.
            }
        }

        return draft.Setup.Select(action => action switch
        {
            TimedWaitSetup wait => wait.Wait.Name,
            OperatorPromptSetup prompt => prompt.Name,
            OperatorInputSetup input => input.Name,
            _ => string.Empty,
        }).Concat(Names(draft.Measure)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static string Describe(TimedWaitDraft wait)
    {
        ArgumentNullException.ThrowIfNull(wait);
        var text = $"Wait {wait.DurationSeconds.ToString("0.#########", CultureInfo.InvariantCulture)} s";
        // Asking first stops an unattended station, so the row says so.
        if (wait.Skip is WaitSkipPolicy.BeforeStart or WaitSkipPolicy.BeforeStartOrWhileWaiting) text += " · asks first";
        if (wait.Skip is WaitSkipPolicy.WhileWaiting or WaitSkipPolicy.BeforeStartOrWhileWaiting) text += " · can skip";
        if (wait.Pause != WaitPausePolicy.Never) text += " · can pause";
        return text;
    }

    /// The field holds text that is not a usable time. The wait keeps its last usable time meanwhile.
    internal static bool HasUnfinishedTime(ProgramDraft draft, Guid nodeId)
        => draft.AuthoringState.IncompleteNumericText.ContainsKey(AuthoringDocumentState.FieldKey(nodeId, nameof(AuthoringWorkspaceViewModel.WaitDurationSeconds)));

    /// Operator refuses a program whose waits and timed acquisitions exceed the run's dwell budget.
    /// Reported only when a wait contributes, at the wait that takes the most time. A wait
    /// with an unusable time is its own problem, so the total waits until that is fixed.
    internal static (Guid NodeId, bool Editable, string Message)? TotalIssue(ProgramDraft draft)
    {
        if (!In(draft).Any() && !HasImportedWait(draft.Measure)) return null;
        if (In(draft).Any(wait => HasUnfinishedTime(draft, wait.NodeId))) return null;
        var parts = draft.Setup.OfType<TimedWaitSetup>()
            .Select(action => (action.NodeId, IsWait: true, Editable: true, Milliseconds: WaitMilliseconds(action.Wait)))
            .Concat(Dwell(draft.Measure, 1)).ToArray();
        var total = parts.Sum(part => part.Milliseconds);
        const long Limit = BasicExecutionLimits.MaximumPlannedDwellMilliseconds;
        if (!(total > Limit) || !parts.Any(part => part.IsWait)) return null;
        if (double.IsPositiveInfinity(total))
        {
            return (parts.First(part => double.IsPositiveInfinity(part.Milliseconds)).NodeId, false,
                "An imported repeat contains a timed wait but has no limit. Operator refuses to run it. Give the repeat a fixed count or a maximum count in the editor that created it.");
        }

        static string Seconds(double milliseconds)
        {
            return (milliseconds / 1_000).ToString("0.###", CultureInfo.InvariantCulture);
        }

        // No shorter wait can help when the acquisitions are over the limit by themselves.
        var acquisitions = parts.Where(part => !part.IsWait).ToArray();
        if (acquisitions.Sum(part => part.Milliseconds) is var acquired && acquired > Limit)
        {
            return (acquisitions.MaxBy(part => part.Milliseconds).NodeId, false,
                $"Timed acquisitions alone take {Seconds(acquired)} s in one run, repeats included. Operator refuses to run a program above {Seconds(Limit)} s, waits included. Take fewer samples, shorten the interval or repeat them less often.");
        }

        // An imported step has no wait form, so prefer a wait that the author can shorten here.
        var (nodeId, _, editable, _) = parts.Where(part => part.IsWait).MaxBy(part => (part.Editable, part.Milliseconds));
        return (nodeId, editable,
            $"Waits and timed acquisitions take {Seconds(total)} s in one run, repeats included. Operator refuses to run a program above {Seconds(Limit)} s. Shorten a wait or repeat it less often"
                + (editable ? "." : ". The waits are in imported steps, so change them in the editor that created them."));
    }

    private static IEnumerable<(Guid NodeId, bool IsWait, bool Editable, double Milliseconds)> Dwell(IEnumerable<MeasureNode> nodes, double times)
        => nodes.SelectMany(node => node switch
        {
            WaitNode wait => [(wait.NodeId, true, true, WaitMilliseconds(wait.Wait) * times)],
            SectionNode section => Dwell(section.Children, times),
            RepeatNode repeat => Dwell(repeat.Children, times * Math.Max(repeat.Count, 1)),
            _ when Estimate(node) is { Milliseconds: > 0 } dwell => [(node.NodeId, dwell.HasWait, false, dwell.Milliseconds * times)],
            _ => Array.Empty<(Guid, bool, bool, double)>(),
        });

    internal sealed record StepDwell(bool HasWait, double Milliseconds);

    /// Reading an imported step goes through a temporary file. Undo and the background checks copy the
    /// program but share the step's XML text, so the text finds the first estimate again.
    internal static readonly ConditionalWeakTable<string, StepDwell> ImportedDwell = [];

    private static readonly Lazy<(int Count, int IntervalMs)> AcquireDefaults = new(static () => { var step = new AcquireVoltageStep(); return (step.SampleCount, step.IntervalMs); });
    private static readonly Lazy<(int Count, int IntervalMs)> SweepDefaults = new(static () => { var step = new BitSweepAcquireStep(); return (step.BitCount, step.IntervalMs); });

    /// Asks the host's own budget about a measurement or an imported step, with everything inside it.
    private static StepDwell? Estimate(MeasureNode node)
        => node switch
        {
            RawStepNode raw => ImportedDwell.GetValue(raw.XmlFragment, _ => Of(() => PlanCompiler.PreviewRawStep(raw))),
            // The compiler builds the same step from either kind of source. Only a file edited by hand stores an acquisition as an algorithm.
            MetricNode { Metric.Source: MeasureSource source } => Timed(source.FunctionId, source.Settings),
            MetricNode { Metric.Source: AlgorithmSource source } => Timed(source.AlgorithmId, source.Settings),
            _ => null,
        };

    private static StepDwell? Timed(string functionId, IReadOnlyDictionary<string, string> settings)
        => functionId switch
        {
            AuthoringFunctionIds.BasicAcquireVoltage => Timed(settings, nameof(AcquireVoltageStep.SampleCount), AcquireDefaults.Value),
            AuthoringFunctionIds.BasicBitSweepAcquire => Timed(settings, nameof(BitSweepAcquireStep.BitCount), SweepDefaults.Value),
            _ => null, // No other function takes time that the host counts.
        };

    /// Every edit adds up the whole program, so this reads the settings that take time and builds no step.
    /// Null for a setting that cannot be used, which is reported by its own check.
    private static StepDwell? Timed(IReadOnlyDictionary<string, string> settings, string countName, (int Count, int IntervalMs) defaults)
    {
        // The compiler applies the settings in order and ignores the case of their names.
        string? Setting(string name)
        {
            return settings.LastOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
        }

        bool Number(string name, int fallback, out int value)
        {
            value = fallback;
            return Setting(name) is not { } text || int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        if (Setting(nameof(ITestStep.Enabled)) is { } enabled && !(bool.TryParse(enabled, out var on) && on)) return null;
        return Number(countName, defaults.Count, out var count) && Number(nameof(AcquireVoltageStep.IntervalMs), defaults.IntervalMs, out var interval)
            && PlanExecutionBudget.AcquisitionDwellMilliseconds(count, interval) is { } dwell ? new(false, dwell) : null;
    }

    private static StepDwell Of(Func<ITestStep> preview)
    {
        try
        {
            var (hasWait, milliseconds) = PlanExecutionBudget.Dwell(preview());
            return new(hasWait, milliseconds);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
        {
            return new(false, 0); // A step that cannot be built or estimated is reported by its own checks.
        }
    }

    private static bool HasImportedWait(IEnumerable<MeasureNode> nodes)
        => nodes.Any(node => node switch
        {
            RawStepNode raw => raw.XmlFragment.Contains(nameof(TimedWaitStep), StringComparison.Ordinal),
            SectionNode section => HasImportedWait(section.Children),
            RepeatNode repeat => HasImportedWait(repeat.Children),
            _ => false,
        });

    /// An unusable time makes the total not a number, so it cannot exceed the limit.
    private static double WaitMilliseconds(TimedWaitDraft wait)
        => BasicExecutionLimits.IsValidWait(wait.DurationSeconds) ? BasicExecutionLimits.WaitMilliseconds(wait.DurationSeconds) : double.NaN;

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
