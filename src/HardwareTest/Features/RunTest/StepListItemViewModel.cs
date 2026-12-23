using Avalonia;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.RunTest;

/// One row in the flat step list (section header or leaf step).
public partial class StepListItemViewModel : ReactiveObject
{
    public static StepListItemViewModel Header(string text, HierarchyStepViewModel? scope = null, int depth = 0, bool current = false)
        => new()
        {
            IsHeader = true,
            IsCurrentScope = current,
            Depth = depth,
            DisplayName = text,
            Step = scope,
        };

    public static StepListItemViewModel Leaf(HierarchyStepViewModel step, int depth = 0)
        => new()
        {
            IsHeader = false,
            Depth = depth,
            Step = step,
            DisplayName = step.Name,
        };

    public bool IsHeader { get; init; }
    public bool IsCurrentScope { get; init; }
    public bool CanOpenGroup => IsHeader && !IsCurrentScope;
    public int Depth { get; init; }
    public Thickness Indent => new(Math.Min(Depth, 6) * 14, 0, 0, 0);
    public string LevelLabel => IsCurrentScope ? "Current group" : "Group";
    public HierarchyStepViewModel? Step { get; init; }
    public string DisplayName { get; init; } = string.Empty;

    /// True when this row can be Run Selected (leaf or section/group scope).
    public bool IsRunnable => Step is { IsReadOnlyEvidence: false };

    public string ChipText => Step?.ChipText ?? string.Empty;
    public string? KeyValue => Step?.KeyValue;
    public string AttemptsText => Step?.AttemptsText ?? string.Empty;
    public string Path => Step?.Path ?? string.Empty;
}

/// Status filter for the Run board step list.
public static class StepStatusFilter
{
    public const string All = "All";
    public const string Pass = "Pass";
    public const string Fail = "Fail";
    public const string Running = "Running";
    public const string Pending = "Pending";
    public const string Attention = "Attention";
    public const string Error = "Error";
    public const string Cancelled = "Cancelled";
    public const string Skipped = "Skipped";
}
