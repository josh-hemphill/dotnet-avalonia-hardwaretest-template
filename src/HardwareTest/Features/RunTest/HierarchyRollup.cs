using HardwareTest.Core.Runs;

namespace HardwareTest.Features.RunTest;

/// Computes terminal rollup and progress for hierarchy / stage nodes.
public static class HierarchyRollup
{
    public static void Apply(IEnumerable<HierarchyStepViewModel> roots)
    {
        foreach (var root in roots)
        {
            RollupNode(root);
        }
    }

    public static void ApplyToStage(
        StageItemViewModel stage,
        IReadOnlyList<HierarchyStepViewModel> fullHierarchy,
        string? programOutcome = null)
    {
        var (status, completed, total, failed) = stage.Step is null
            ? Summarize(fullHierarchy, programOutcome) : Summarize([stage.Step], stage.Step.CompletedGroupOutcome);
        stage.StatusText = status;
        stage.Verdict = status;
        stage.ChipText = StatusChip.FromStatus(status);
        stage.CompletedLeaves = completed;
        stage.TotalLeaves = total;
        stage.FailedLeaves = failed;
        stage.ProgressPercent = total == 0 ? 0 : 100.0 * completed / total;
        // Say where a failure comes from that no step shows any more.
        var earlier = stage.Step is null && programOutcome is not null && StatusChip.NeedsAttention(programOutcome)
            && status == programOutcome && Summarize(fullHierarchy, null).Status != status;
        stage.ProgressText = FormatProgressText(completed, total, failed) + (earlier ? " · last full run" : "");

        if (stage.Step is not null)
        {
            stage.Step.Node.StatusText = status;
            stage.Step.Node.Verdict = status;
        }
    }

    public static string FormatProgressText(int completed, int total, int failed)
        => failed > 0 ? $"{completed}/{total} · {failed}F" : $"{completed}/{total}";

    public static IEnumerable<HierarchyStepViewModel> EnumerateLeaves(IEnumerable<HierarchyStepViewModel> roots)
    {
        foreach (var root in roots)
        {
            if (root.Children.Count == 0)
            {
                yield return root;
                continue;
            }

            foreach (var leaf in EnumerateLeaves(root.Children))
            {
                yield return leaf;
            }
        }
    }

    /// Whether anything under these steps took a reading and passed the last time it ran.
    internal static bool HasReading(IEnumerable<HierarchyStepViewModel> roots)
        => StepHierarchy.Flatten(roots).Any(step => step.Measured && (step.Children.Count > 0 || step.ChipText == "Pass"));

    private static void RollupNode(HierarchyStepViewModel node)
    {
        if (node.Children.Count == 0)
        {
            node.ChipText = StatusChip.FromStatus(node.StatusText, node.Verdict);
            node.TotalLeaves = 1;
            node.CompletedLeaves = IsTerminalChip(node.ChipText) ? 1 : 0;
            node.FailedLeaves = node.ChipText == "Fail" ? 1 : 0;
            node.ProgressPercent = node.CompletedLeaves * 100.0;
            node.ProgressText = string.Empty;
            node.Node.StatusText = node.StatusText;
            node.Node.Verdict = node.Verdict;
            return;
        }

        foreach (var child in node.Children)
        {
            RollupNode(child);
        }

        var (status, completed, total, failed) = Summarize([node], node.CompletedGroupOutcome);
        node.StatusText = status;
        node.Verdict = status;
        node.ChipText = StatusChip.FromStatus(status);
        node.CompletedLeaves = completed;
        node.TotalLeaves = total;
        node.FailedLeaves = failed;
        node.ProgressPercent = total == 0 ? 0 : 100.0 * completed / total;
        node.ProgressText = FormatProgressText(completed, total, failed);
        node.Node.StatusText = status;
        node.Node.Verdict = status;
    }

    private static (string Status, int Completed, int Total, int Failed) Summarize(
        IReadOnlyList<HierarchyStepViewModel> roots, string? outcome)
    {
        var leaves = EnumerateLeaves(roots).ToList();
        var total = leaves.Count;
        if (total == 0)
        {
            return ("Pending", 0, 0, 0);
        }

        var chips = leaves
            .Select(l => StatusChip.FromStatus(l.StatusText, l.Verdict))
            .ToList();
        var completed = chips.Count(IsTerminalChip);
        var failed = chips.Count(c => c == "Fail");

        // A container can fail or pass independently of its children. Only a completed
        // engine result can supply this override, never a previous derived chip.
        // A loop can pass although its last round, which the leaves show, skipped everything.
        // A mixed leaf can legitimately say Pass even when it contains a
        // skipped row. The leaf chip alone cannot identify those groups.
        chips.AddRange(StepHierarchy.Flatten(roots).Select(node => node.CompletedGroupOutcome).OfType<string>()
            .Where(own => own == "Pass" || StatusChip.NeedsAttention(own)));

        // A run can end worse than any step shows, also before every step had its turn. Its
        // result says nothing about the run that is under way.
        var ended = chips.Any(chip => chip is "Awaiting" or "Running" or "Paused") ? null : outcome;
        foreach (var worst in new[] { "Error", "Fail", "Cancelled" })
        {
            if (chips.Contains(worst) || ended == worst) return (worst, completed, total, failed);
        }

        if (chips.Contains("Awaiting"))
        {
            return ("Awaiting", completed, total, failed);
        }

        if (chips.Contains("Running") || outcome == "Running")
        {
            return ("Running", completed, total, failed);
        }

        if (chips.Contains("Paused")) return ("Paused", completed, total, failed);

        if (completed == total)
        {
            // A prompt or cleanup step can pass beside a skip without qualifying anything.
            var skipped = outcome == ObservationVerdict.Skipped || (outcome != "Pass" && !chips.Contains("Pass"));
            return (skipped ? "Skipped" : "Pass", completed, total, failed);
        }

        return ("Pending", completed, total, failed);
    }

    private static bool IsTerminalChip(string chip)
        => StatusChip.IsTerminal(chip);
}
