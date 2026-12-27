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
        foreach (var stage in Stages)
        {
            HierarchyRollup.ApplyToStage(stage, _fullHierarchy, _programOutcome);
        }

        foreach (var subsection in Subsections)
        {
            HierarchyRollup.ApplyToStage(subsection, _fullHierarchy, _programOutcome);
        }

        foreach (var nested in NestedSubsections)
        {
            HierarchyRollup.ApplyToStage(nested, _fullHierarchy, _programOutcome);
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
    // fail or pass where no step shows it, such as in a spectrum envelope. A result that a step
    // shows is not kept here, so it changes when that step runs again. Only a run of the whole
    // program sets this. A selection says nothing about the other steps.
    private string? _programOutcome;

    /// Projects the finished run's per-step verdicts onto the tree.
    public void ApplyStepResults(IEnumerable<StepResultRecord> steps, RunResult result = RunResult.Unknown,
        bool selectionOnly = false)
    {
        var hidden = false;
        var passed = new HashSet<HierarchyStepViewModel>();
        var finished = steps.ToArray();
        ReplaceReferenceAcceptanceResults(finished.Where(step => step.StepType == "Bench reference acceptance"
            && step.StepId.StartsWith("reference:", StringComparison.Ordinal)).ToArray());
        var flat = StepHierarchy.Flatten(_fullHierarchy).ToList();
        foreach (var step in finished)
        {
            var vm = step.StepId.StartsWith("reference:", StringComparison.Ordinal)
                ? flat.FirstOrDefault(item => item.Id == step.StepId)
                : StepHierarchy.Find(flat, step.StepId, step.StepPath, step.StepType);
            if (vm is null)
            {
                hidden |= StatusChip.NeedsAttention(StatusChip.FromStatus(ResolveStatusText(step)));
                continue;
            }

            var status = vm.IsReadOnlyEvidence ? step.Passed ? "Pass" : "Fail" : ResolveStatusText(step);
            vm.StatusText = status;
            vm.Verdict = status;
            vm.Node.StatusText = status;
            vm.Node.Verdict = status;
            vm.ChipText = StatusChip.FromStatus(status);
            if (vm.Children.Count > 0)
            {
                vm.CompletedGroupOutcome = StatusChip.NeedsAttention(vm.ChipText) || vm.ChipText == "Skipped" ? vm.ChipText : null;
                // The last result of a repeated group counts.
                _ = step.Message == "Pass" ? passed.Add(vm) : passed.Remove(vm);
            }
            if (status == ObservationVerdict.Skipped && step.OutcomeDetail is { } detail)
                vm.KeyValue = vm.Node.KeyValue = vm.Extra = detail;
        }

        // A group can judge a reading of its own while everything in it was skipped.
        foreach (var group in passed.Where(group => !HierarchyRollup.EnumerateLeaves([group]).Any(leaf => leaf.ChipText == "Pass")))
            group.CompletedGroupOutcome = "Pass";

        if (!selectionOnly)
        {
            // A repeated step shows only its last result.
            var results = flat.Select(item => item.Children.Count == 0 ? item.ChipText : item.CompletedGroupOutcome).OfType<string>().ToArray();
            var shown = results.Any(StatusChip.NeedsAttention);
            _programOutcome = result switch
            {
                RunResult.Skipped => ObservationVerdict.Skipped,
                RunResult.Passed when !results.Contains("Pass") => "Pass",
                RunResult.Failed when hidden || !shown => "Fail",
                RunResult.Error when hidden || !shown => "Error",
                RunResult.Cancelled when hidden || !shown => "Cancelled",
                _ => null,
            };
        }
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
            if (statusText == "Running") vm.CompletedGroupOutcome = null;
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
    public void ClearRunState()
    {
        ReplaceReferenceAcceptanceResults([]);
        _programOutcome = null;
        foreach (var step in StepHierarchy.Flatten(_fullHierarchy))
        {
            step.CompletedGroupOutcome = null;
            step.Node.StatusText = "Pending";
            step.Node.Verdict = "NotSet";
            step.Node.KeyValue = null;
        }

        StepStatusFilter = global::HardwareTest.Features.RunTest.StepStatusFilter.All;
        SyncFromNodes();
        ResolveSelectedStep();
        _refreshHero();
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
        var failed = leaves.Count(leaf => StatusChip.NeedsAttention(leaf.ChipText));
        BreadcrumbDetailText = leaves.Length == 0 ? string.Empty : HierarchyRollup.FormatProgressText(completed, leaves.Length, failed);
    }
}

public sealed record StepScopeLink(string Label, HierarchyStepViewModel? Step);
