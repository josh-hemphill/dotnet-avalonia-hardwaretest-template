using System;
using System.Collections.Generic;
using System.Linq;
using HardwareTest.Core.Runs;
using ReactiveUI;

namespace HardwareTest.Features.RunTest;

/// Row rebuilds, rollup and live status projection for <see cref="StepTreeViewModel"/>.
public partial class StepTreeViewModel
{
    private void ApplyStageFilter(string? preserveStepPath = null)
    {
        RebuildSubsections();
        RebuildVisibleStepList();
        ResolveSelectedStep(preserveStepPath);
        ApplyAttemptTexts();
        _refreshHero();
    }

    private void RebuildSubsections()
    {
        Subsections.Clear();
        var stageStep = SelectedStage?.Step;
        if (stageStep is null)
        {
            HasSubsections = false;
            ClearNestedSubsectionsInternal();
            return;
        }

        foreach (var child in stageStep.Children.Where(c => c.IsStage || c.Children.Count > 0))
        {
            var item = new StageItemViewModel(child, child.Name);
            HierarchyRollup.ApplyToStage(item, _fullHierarchy);
            Subsections.Add(item);
        }

        HasSubsections = Subsections.Count > 0;
        ClearNestedSubsectionsInternal();
    }

    private void ClearNestedSubsectionsInternal()
    {
        NestedSubsections.Clear();
        HasNestedSubsections = false;
        _suppressNestedFilter = true;
        try
        {
            SelectedNestedSubsection = null;
        }
        finally
        {
            _suppressNestedFilter = false;
        }
    }

    private void RebuildNestedSubsections()
    {
        NestedSubsections.Clear();
        var subStep = SelectedSubsection?.Step;
        if (subStep is null)
        {
            HasNestedSubsections = false;
            return;
        }

        foreach (var child in subStep.Children.Where(c => c.IsStage || c.Children.Count > 0))
        {
            var item = new StageItemViewModel(child, child.Name);
            HierarchyRollup.ApplyToStage(item, _fullHierarchy);
            NestedSubsections.Add(item);
        }

        HasNestedSubsections = NestedSubsections.Count > 0;
    }

    private void RebuildVisibleStepList()
    {
        var items = StepRowBuilder.Build(_fullHierarchy, ActiveScopeStep, StepStatusFilter, StepSearchText);

        // Keep list-item identity when only live status/key fields changed. Clearing the
        // ObservableCollection under the pointer recreates ListBox rows and jumps focus/scroll.
        if (HasSameStepListStructure(StepListItems, items))
        {
            RefreshBreadcrumb();
            SyncSelectedStepListItem();
            return;
        }

        StepRows.Clear();
        foreach (var item in items)
        {
            if (!item.IsHeader && item.Step is not null)
            {
                StepRows.Add(item.Step);
            }
        }

        // Replace the scope as one collection so a selected, realized row from
        // the previous scope cannot survive a sequence of clear/add notifications.
        StepListItems = items;
        RefreshBreadcrumb();
        SyncSelectedStepListItem();
    }

    private static bool HasSameStepListStructure(
        IReadOnlyList<StepListItemViewModel> current,
        IReadOnlyList<StepListItemViewModel> next)
    {
        if (current.Count != next.Count)
        {
            return false;
        }

        for (var i = 0; i < current.Count; i++)
        {
            var a = current[i];
            var b = next[i];
            if (a.IsHeader != b.IsHeader || a.IsCurrentScope != b.IsCurrentScope || a.Depth != b.Depth
                || !string.Equals(a.DisplayName, b.DisplayName, StringComparison.Ordinal)
                || !ReferenceEquals(a.Step, b.Step))
            {
                return false;
            }
        }

        return true;
    }

    /// Keeps a usable selection after a rebuild: preferred path, then the same instance, then same path, then first row.
    public void ResolveSelectedStep(string? preserveStepPath = null)
    {
        var listSteps = StepListItems.Where(i => i.Step is not null).Select(i => i.Step!).ToList();
        var flat = StepRows.Count > 0 ? [.. StepRows] : listSteps;
        if (flat.Count == 0)
        {
            flat = [.. HierarchyRollup.EnumerateLeaves(_fullHierarchy)];
        }

        if (!string.IsNullOrWhiteSpace(preserveStepPath))
        {
            var match = ActiveScopeStep is { } active && string.Equals(active.Path, preserveStepPath, StringComparison.OrdinalIgnoreCase)
                ? active : listSteps.FirstOrDefault(s =>
                            string.Equals(s.Path, preserveStepPath, StringComparison.OrdinalIgnoreCase))
                        ?? flat.FirstOrDefault(s =>
                            string.Equals(s.Path, preserveStepPath, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                SelectedStep = match;
                SyncSelectedStepListItem();
                return;
            }
        }

        if (CurrentGroupSelected || (SelectedStep is not null && listSteps.Any(s => ReferenceEquals(s, SelectedStep))))
        {
            SyncSelectedStepListItem();
            return;
        }

        if (SelectedStep is not null)
        {
            var byPath = listSteps.FirstOrDefault(s =>
                             string.Equals(s.Path, SelectedStep.Path, StringComparison.OrdinalIgnoreCase))
                         ?? flat.FirstOrDefault(s =>
                             string.Equals(s.Path, SelectedStep.Path, StringComparison.OrdinalIgnoreCase));
            if (byPath is not null)
            {
                SelectedStep = byPath;
                SyncSelectedStepListItem();
                return;
            }
        }

        SelectedStep = flat.FirstOrDefault();
        SyncSelectedStepListItem();
    }

    private void SyncSelectedStepListItem()
    {
        var match = StepListItems.FirstOrDefault(i => ReferenceEquals(i.Step, SelectedStep));
        if (ReferenceEquals(SelectedStepListItem, match))
        {
            return;
        }

        var wasSyncing = _syncingListSelection;
        _syncingListSelection = true;
        try
        {
            SelectedStepListItem = match;
        }
        finally
        {
            _syncingListSelection = wasSyncing;
        }
    }

    /// Two-way ListBox may land on a stage header when a selected leaf is filtered out.
    /// Keep the hidden leaf so Run Selected refuses instead of running the stage.
    private void AdoptSelectedStepListItem()
    {
        if (SelectedStepListItem?.Step is null)
        {
            return;
        }

        if (SelectedStepListItem.IsHeader
            && SelectedStep is not null
            && !ReferenceEquals(SelectedStepListItem.Step, SelectedStep)
            && !IsSelectedStepVisible())
        {
            SyncSelectedStepListItem();
            return;
        }

        SelectedStep = SelectedStepListItem.Step;
    }

    public void RollupParentStatuses()
    {
        HierarchyRollup.Apply(_fullHierarchy);
        var program = _underWay ? "Running" : _programOutcome ?? (_programUnmeasured ? ObservationVerdict.Skipped : null);
        foreach (var stage in Stages)
        {
            HierarchyRollup.ApplyToStage(stage, _fullHierarchy, program);
        }

        foreach (var subsection in Subsections)
        {
            HierarchyRollup.ApplyToStage(subsection, _fullHierarchy, program);
        }

        foreach (var nested in NestedSubsections)
        {
            HierarchyRollup.ApplyToStage(nested, _fullHierarchy, program);
        }

        ReorderStagesByPriority();
        RefreshSuiteSummary();
        RebuildVisibleStepList();
    }

    /// Re-mirrors host node state onto the tree (used on every UI flush during a run).
    public void SyncFromNodes()
    {
        foreach (var root in _fullHierarchy)
        {
            root.SyncFromNode();
        }

        RollupParentStatuses();
    }

    // The whole program has no step of its own to carry the result of the run, which can also
    // fail or pass where no step shows it, such as in a spectrum envelope. Only a run of the
    // whole program sets this, and it stays until the next one. A selection says nothing about
    // the other steps, nor about what failed outside them.
    private string? _programOutcome;

    // Without such a result, the steps decide. Like a group, they do not pass beside a skip
    // when none of them measured anything.
    private bool _programUnmeasured;

    // From the start of a run of the whole program until its results are here. Between two steps
    // none of them is running, and the program must not fall back to its earlier result.
    private bool _underWay;

    /// Projects the finished run's per-step verdicts onto the tree.
    public void ApplyStepResults(IEnumerable<StepResultRecord> steps, RunResult result = RunResult.Unknown,
        bool selectionOnly = false, IReadOnlyCollection<StoredSample>? samples = null)
    {
        _underWay = false;
        if (!selectionOnly)
        {
            _programOutcome = result switch
            {
                RunResult.Passed => "Pass",
                RunResult.Skipped => ObservationVerdict.Skipped,
                RunResult.Failed => "Fail",
                RunResult.Error => "Error",
                RunResult.Cancelled => "Cancelled",
                // A run that never got a result says nothing about an earlier failure.
                _ => _programOutcome is { } earlier && StatusChip.NeedsAttention(earlier) ? earlier : null,
            };
        }
        var ran = new HashSet<HierarchyStepViewModel>();
        // The last result of a repeated group counts.
        var groups = new Dictionary<HierarchyStepViewModel, string?>();
        var finished = steps.ToArray();
        ReplaceReferenceAcceptanceResults(finished.Where(step => step.StepType == "Bench reference acceptance"
            && step.StepId.StartsWith("reference:", StringComparison.Ordinal)).ToArray());
        var flat = StepHierarchy.Flatten(_fullHierarchy).ToList();
        var readings = (samples ?? []).Where(ObservationVerdict.IsReading).ToLookup(row => row.RowVerdict == "Pass", row => row.ProducerStepId);
        HashSet<string?> Producers(bool judged)
        {
            return readings[judged].Distinct().Select(id => id?.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        // A row that the step judged counts by itself. Any other reading needs the verdict of the
        // step that took it, and says nothing for a step with children.
        HashSet<string?> judged = Producers(true), taken = Producers(false);
        var skippedWaits = finished.Any(step => step.TimedWait is { Outcome: TimedWaitResult.Skipped });
        foreach (var step in finished)
        {
            if (step.StepId.StartsWith("spectrum:", StringComparison.Ordinal)) continue; // It has no row, and a step can have the same name.
            var vm = step.StepId.StartsWith("reference:", StringComparison.Ordinal)
                ? flat.FirstOrDefault(item => item.Id == step.StepId) : StepHierarchy.Find(flat, step.StepId, step.StepPath, step.StepType);
            if (vm is null) continue;
            var status = vm.IsReadOnlyEvidence ? step.Passed ? "Pass" : "Fail" : ResolveStatusText(step);
            vm.StatusText = status;
            vm.Verdict = status;
            vm.Node.StatusText = status;
            vm.Node.Verdict = status;
            vm.ChipText = StatusChip.FromStatus(status);
            vm.SkippedWait = status == ObservationVerdict.Skipped && (step.TimedWait is not null || (skippedWaits && step.OutcomeDetail is null));
            _ = ran.Add(vm);
            if (vm.Children.Count > 0) groups[vm] = step.Message;
            else vm.Measured = judged.Contains(step.StepId) || (step.Message == "Pass" && taken.Contains(step.StepId));
            if ((status == ObservationVerdict.Skipped || step.TimedWait is not null) && step.OutcomeDetail is { } detail)
                vm.KeyValue = vm.Node.KeyValue = vm.Extra = detail;
        }

        // A lost Worker can report a terminal run result without finishing every live step.
        // Clear those placeholders before groups decide which outcomes to keep.
        _ = ClearUnfinishedSteps(flat);
        // Inner groups first, because an outer one asks what they measured.
        foreach (var group in flat.Where(step => step.Children.Count > 0).Reverse())
        {
            // A run that stops early can end without a result for a group that it started.
            var recorded = groups.TryGetValue(group, out var message);
            if (!recorded && group.CompletedGroupOutcome is not null) continue;
            var leaves = HierarchyRollup.EnumerateLeaves([group]).ToList();
            var lacking = leaves.Where(leaf => leaf.LacksReading).ToList();
            var negative = recorded && StatusChip.NeedsAttention(group.ChipText);
            var skipped = recorded && group.ChipText == "Skipped";
            if (recorded && (judged.Contains(group.Id) || lacking.Any(ran.Contains)))
            {
                // The engine lets a group pass beside a skip only for a reading or its analysis.
                group.Measured = !negative && !skipped && !HierarchyRollup.HasReading(group.Children);
            }
            group.SkippedWait &= lacking.Count == 0;
            // The engine judges only what ran, and a failure hides the skip. What the steps last
            // did tells whether anything was measured, whichever runs that took.
            var unmeasured = selectionOnly || !recorded
                ? (group.LacksReading || lacking.Count > 0) && !HierarchyRollup.HasReading([group])
                : skipped;
            group.CompletedGroupOutcome = negative ? group.ChipText
                : unmeasured ? "Skipped"
                // It can judge a reading of its own while everything in it was skipped.
                : recorded && message == "Pass" && !leaves.Any(leaf => leaf.ChipText == "Pass") ? "Pass" : null;
        }

        _programUnmeasured = flat.Any(step => step.LacksReading || (step.CompletedGroupOutcome == "Skipped" && !step.SkippedWait))
            && !HierarchyRollup.HasReading(_fullHierarchy);
        RollupParentStatuses();
        _refreshHero();
    }

    internal HierarchyStepViewModel? FindStepById(string id)
        => StepHierarchy.Flatten(_fullHierarchy).FirstOrDefault(step => string.Equals(step.Id, id, StringComparison.OrdinalIgnoreCase));

    /// Applies one streaming status update; returns the touched node so the coordinator can update the hero.
    public HierarchyStepViewModel? ApplyLiveStep(
        string? stepId,
        string? stepPath,
        string? statusText,
        string? verdict,
        string? keyValue)
    {
        if (string.IsNullOrWhiteSpace(stepId)
            && string.IsNullOrWhiteSpace(stepPath)
            && string.IsNullOrWhiteSpace(statusText)
            && string.IsNullOrWhiteSpace(verdict)
            && keyValue is null)
        {
            return null;
        }

        var vm = StepHierarchy.Find(
            StepHierarchy.Flatten(_fullHierarchy).ToList(),
            stepId,
            stepPath,
            stepName: null);
        if (vm is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(statusText))
        {
            if (statusText == "Running")
            {
                vm.CompletedGroupOutcome = null;
                vm.SkippedWait = false;
                // Its next result says again whether it measured. A group may run only in part.
                if (vm.Children.Count == 0) vm.Measured = false;
            }
            vm.StatusText = statusText;
            vm.Node.StatusText = statusText;
        }

        if (!string.IsNullOrWhiteSpace(verdict))
        {
            vm.Verdict = verdict;
            vm.Node.Verdict = verdict;
        }

        if (keyValue is not null)
        {
            vm.KeyValue = keyValue;
            vm.Extra = keyValue;
            vm.Node.KeyValue = keyValue;
        }

        vm.ChipText = StatusChip.FromStatus(vm.StatusText, vm.Verdict);
        return vm;
    }

    public void ApplyAttemptTexts()
    {
        foreach (var root in _fullHierarchy)
        {
            ApplyAttemptTexts(root);
        }
    }

    /// Clears execution state in the existing tree while preserving selection and plan settings.
    public void ClearRunState(bool keepProgramOutcome = false)
    {
        if (!keepProgramOutcome) _programOutcome = null;
        _underWay = false;
        ResetSteps();
        SyncFromNodes();
        ResolveSelectedStep();
        _refreshHero();
    }

    /// Forgets what the steps showed, before a run of all of them. Otherwise a step that this run
    /// has not reached would go on showing the result of an earlier one. The program shows its
    /// earlier result again if this run ends without one. The caller refreshes the tree.
    public void StartFullRun()
    {
        _underWay = true;
        ResetSteps();
    }

    /// A run can end before it publishes a summary, even after streaming step updates.
    public void EndFullRun()
    {
        var cleared = ClearUnfinishedSteps(StepHierarchy.Flatten(_fullHierarchy));
        if (!_underWay && !cleared) return;
        _underWay = false;
        RollupParentStatuses();
    }

    // Without a final step record there is no step verdict to infer from the run.
    // Reset the backing node too, so the next UI refresh cannot restore a live status.
    private static bool ClearUnfinishedSteps(IEnumerable<HierarchyStepViewModel> steps)
    {
        var cleared = false;
        foreach (var step in steps)
        {
            if (step.Children.Count != 0 || step.ChipText is not ("Running" or "Awaiting" or "Paused")) continue;
            step.Measured = false;
            step.Node.StatusText = "Pending";
            step.Node.Verdict = "NotSet";
            step.Node.KeyValue = null;
            step.SyncFromNode();
            cleared = true;
        }
        return cleared;
    }

    private void ResetSteps()
    {
        // Pending steps would be missing from a list of failed ones.
        StepStatusFilter = global::HardwareTest.Features.RunTest.StepStatusFilter.All;
        ReplaceReferenceAcceptanceResults([]);
        _programUnmeasured = false;
        foreach (var step in StepHierarchy.Flatten(_fullHierarchy))
        {
            step.CompletedGroupOutcome = null;
            step.Measured = false;
            step.SkippedWait = false;
            step.Node.StatusText = "Pending";
            step.Node.Verdict = "NotSet";
            step.Node.KeyValue = null;
        }
    }

    public void ClearAttemptTexts()
    {
        foreach (var root in _fullHierarchy)
        {
            ClearAttemptTexts(root);
        }
    }

    private void ApplyAttemptTexts(HierarchyStepViewModel node)
    {
        node.AttemptsText = _attemptLookup(node.Path)?.Display ?? string.Empty;

        foreach (var child in node.Children)
        {
            ApplyAttemptTexts(child);
        }
    }

    private static void ClearAttemptTexts(HierarchyStepViewModel node)
    {
        node.AttemptsText = string.Empty;
        foreach (var child in node.Children)
        {
            ClearAttemptTexts(child);
        }
    }

    private static string ResolveStatusText(StepResultRecord step)
    {
        if (!step.Passed)
        {
            return string.IsNullOrWhiteSpace(step.Message) ? "Fail" : step.Message;
        }

        var status = string.IsNullOrWhiteSpace(step.Message)
            || string.Equals(step.Message, "NotSet", StringComparison.OrdinalIgnoreCase)
            || StatusChip.FromStatus(step.Message) == "Pending"
            ? "Pass"
            : step.Message;
        return StatusChip.FromStatus(status) == "Pending" ? "Pass" : status;
    }

    private void ReorderStagesByPriority()
    {
        if (Stages.Count < 2)
        {
            return;
        }

        var ordered = Stages
            .Select((stage, index) => (stage, index))
            .OrderBy(x => StagePriority(x.stage))
            .ThenBy(x => x.index)
            .Select(x => x.stage)
            .ToList();

        for (var i = 0; i < ordered.Count; i++)
        {
            if (!ReferenceEquals(Stages[i], ordered[i]))
            {
                Stages.Move(Stages.IndexOf(ordered[i]), i);
            }
        }
    }

    private static int StagePriority(StageItemViewModel stage)
    {
        if (stage.Step is null)
        {
            return 0;
        }

        return StatusChip.NeedsAttention(stage.ChipText) ? 1 : 2;
    }

    private void RefreshSuiteSummary()
    {
        var chips = HierarchyRollup.EnumerateLeaves(_fullHierarchy)
            .Select(l => StatusChip.FromStatus(l.StatusText, l.Verdict))
            .ToList();
        SuitePassedCount = chips.Count(c => c == "Pass");
        SuiteFailedCount = chips.Count(c => c == "Fail");
        SuiteErrorCount = chips.Count(c => c == "Error");
        SuiteCancelledCount = chips.Count(c => c == "Cancelled");
        SuiteSkippedCount = chips.Count(c => c == "Skipped");
        SuitePendingCount = chips.Count(c => !StatusChip.IsTerminal(c));
        this.RaisePropertyChanged(nameof(HasFailedLeaves));
    }

    private void RefreshBreadcrumb()
    {
        var scope = ActiveScopeStep;
        var ancestors = scope is null ? [] : StepHierarchy.Flatten(_fullHierarchy)
            .Where(step => !ReferenceEquals(step, scope) && StepHierarchy.IsWithin(step, scope))
            .Select(step => new StepScopeLink(step.Name, step)).Prepend(new("Entire program", null)).ToArray();
        if (!ScopeAncestors.SequenceEqual(ancestors)) ScopeAncestors = ancestors;
        CurrentScopeName = scope?.Name ?? "Entire program";
        this.RaisePropertyChanged(nameof(ShowGroupSelector));
        RaiseCurrentGroupSelection();
        BreadcrumbText = string.Join(" › ", ancestors.Select(link => link.Label).Append(CurrentScopeName));

        var leaves = HierarchyRollup.EnumerateLeaves(scope is null ? _fullHierarchy : [scope]).ToArray();
        var completed = leaves.Count(leaf => StatusChip.IsTerminal(leaf.ChipText));
        var failed = leaves.Count(leaf => leaf.ChipText is "Fail" or "Error"); // Stopping a run is not a failure.
        BreadcrumbDetailText = leaves.Length == 0 ? string.Empty : HierarchyRollup.FormatProgressText(completed, leaves.Length, failed);
    }
}

public sealed record StepScopeLink(string Label, HierarchyStepViewModel? Step);
