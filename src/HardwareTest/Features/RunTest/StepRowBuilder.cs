using System;
using System.Collections.Generic;
using System.Linq;

namespace HardwareTest.Features.RunTest;

/// Flattens the plan tree into the visible step list, keeping stage / section markers in plan order.
public static class StepRowBuilder
{
    public static List<StepListItemViewModel> Build(
        IReadOnlyList<HierarchyStepViewModel> fullHierarchy,
        HierarchyStepViewModel? scope,
        string statusFilter,
        string? searchText)
    {
        var items = new List<StepListItemViewModel>();
        var roots = scope is null ? fullHierarchy : [scope];
        var leaves = FilterLeaves(HierarchyRollup.EnumerateLeaves(roots), statusFilter, searchText).ToHashSet();
        if (scope is not null && scope.Children.Any(leaves.Contains))
            items.Add(StepListItemViewModel.Header(scope.Name, scope, current: true));
        foreach (var root in scope is null ? roots : scope.Children)
            Append(root, items, leaves, 0);
        return items;
    }

    private static void Append(HierarchyStepViewModel step, List<StepListItemViewModel> items,
        HashSet<HierarchyStepViewModel> leaves, int depth)
    {
        if (step.Children.Count == 0)
        {
            if (!leaves.Contains(step)) return;
            items.Add(StepListItemViewModel.Leaf(step, depth));
            return;
        }

        var headerIndex = items.Count;
        foreach (var child in step.Children)
            Append(child, items, leaves, depth + 1);
        if (items.Count == headerIndex) return;
        items.Insert(headerIndex, StepListItemViewModel.Header(step.Name, step, depth));
    }

    public static List<HierarchyStepViewModel> FilterLeaves(
        IEnumerable<HierarchyStepViewModel> leaves,
        string statusFilter,
        string? searchText)
    {
        IEnumerable<HierarchyStepViewModel> query = leaves;
        if (!string.Equals(statusFilter, StepStatusFilter.All, StringComparison.Ordinal))
        {
            query = query.Where(l => statusFilter == StepStatusFilter.Attention
                ? StatusChip.NeedsAttention(StatusChip.FromStatus(l.StatusText, l.Verdict))
                : string.Equals(StatusChip.FromStatus(l.StatusText, l.Verdict), statusFilter, StringComparison.Ordinal));
        }

        if (!string.IsNullOrWhiteSpace(searchText))
        {
            var term = searchText.Trim();
            query = query.Where(l =>
                l.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                || l.Path.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        return [.. query];
    }
}
