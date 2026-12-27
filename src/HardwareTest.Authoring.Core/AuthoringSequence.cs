using System.ComponentModel;
using HardwareTest.OpenTap.Host;

namespace HardwareTest.Authoring;

public enum SequenceSection
{
    Setup,
    Measure,
    Cleanup,
}

public enum SequenceRowKind
{
    Header,
    Setup,
    Metric,
    Repeat,
    Section,
    Raw,
    Cleanup,
    Wait,
}

/// One row in the sectioned Setup / Measure / Cleanup list. Not a TreeView node.
public sealed record SequenceRow(
    string Key,
    SequenceSection Section,
    SequenceRowKind Kind,
    bool IsSelectable,
    int Depth,
    int Indent,
    string Label,
    string Detail,
    IReadOnlyList<int> IndexPath) : INotifyPropertyChanged
{
    public Guid? NodeId { get; init; }
    public bool IsSection => Kind == SequenceRowKind.Section;
    public bool IsExpanded { get; internal set; } = true;
    public string SectionToggleLabel => IsExpanded ? $"Collapse {Label}" : $"Expand {Label}";

    public string Label { get; private set; } = Label;
    public string Detail { get; private set; } = Detail;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void RefreshPresentation(SequenceRow next)
    {
        if (IsExpanded != next.IsExpanded)
        {
            IsExpanded = next.IsExpanded;
            PropertyChanged?.Invoke(this, new(nameof(IsExpanded)));
            PropertyChanged?.Invoke(this, new(nameof(SectionToggleLabel)));
        }
        if (Label != next.Label)
        {
            Label = next.Label;
            PropertyChanged?.Invoke(this, new(nameof(Label)));
            PropertyChanged?.Invoke(this, new(nameof(SectionToggleLabel)));
        }
        if (Detail != next.Detail)
        {
            Detail = next.Detail;
            PropertyChanged?.Invoke(this, new(nameof(Detail)));
        }
    }
}

/// Column titles and purpose copy for the Program tab (Avalonia-free).
public static class AuthoringChrome
{
    public const string ProgramsTitle = "Programs";
    public const string ProgramsPurpose = "Pick which locked plan you are editing.";
    public const string SequenceTitle = "Sequence";
    public const string SequencePurpose =
        "Rename and arrange device-system sections between fixed Setup and Shutdown.";
    public const string InspectorTitle = "Inspector";
    public const string InspectorPurpose =
        "Edit this step’s metric, algorithm, or prompt — not the whole program.";
    public const string InspectorEmptySelectionHint =
        "Select a step in the sequence to see its properties.";
    public const string PreviewTitle = "Operator preview";
    public const string PreviewPurpose =
        "How this metric will look on the operator board, from canned samples or a recording — not Execute.";
    public const string ProgramSettingsTitle = "Program settings";
    public const string ProgramSettingsPurpose =
        "Sidecar for this program: identity, operator session, reports, classification, and instrument slots.";
    public const string CatalogsPurpose =
        "Report kinds, program kinds, required DUT fields, and instrument slots come from this workspace and the open programs — not the in-repo demos. Add a token to use it on this program.";
    public const string RequiredFieldsPurpose =
        "Require the operator session fields this program needs. serial, partNumber, revision, and operator map to the sidecar flags; add other ids for later operator surfaces.";
    public const string AddRecipeActionSummary =
        "Insert before or after the selected step, or at the end of its section. Identity/Prompt go to Setup; measurements go to the selected section; Repeat wraps the selected measurement; Safe Shutdown updates Shutdown.";
    public const string RecipeAddHint =
        "Steps edited outside this app re-open as read-only Raw rows after you save the TapPlan and re-open the workspace.";
    public const string RecipeAdvancedHint =
        "Bit sweep, timed sample, and InstrumentComponents steps are not recipes yet.";
    public const string AddRecipeToolTip =
        AddRecipeActionSummary + "\n\n" + RecipeAddHint + " " + RecipeAdvancedHint;
    public const string RawStepsBanner =
        "{0} Raw step(s) — read-only here. Select a Raw row to see its type.";
    public const string ShipPurpose =
        "What this workspace will pack: program TapPackage contents, extra plugin TapPackages, bake-time shell apps, and the isolated OpenTAP home.";
    public const string SettingsTitle = "Settings";
    public const string SettingsPurpose =
        "Theme and workstation prefs for this engineer PC. Not operator appliance policy.";
    public const string LastWorkspaceOffer = "Open last workspace";
    public const string RemoveSelectedTitle = "Remove selected";
    public const string RemoveSelectedPurpose =
        "Remove the selected step. Removing a section or Repeat keeps its steps in run order. Safe Shutdown turns shutdown actions off.";
    public const string RemoveProgramTitle = "Remove program";
    public const string RemoveProgramPurpose =
        "Drop this program from the session. Deletes its TapPlan and sidecar when those files exist.";
    public const string SetupHeader = "Setup";
    public const string SetupPurpose = "Identity, operator prompts and waits before measurements.";
    public const string MeasureHeader = "Test steps";
    public const string MeasurePurpose = "Rename, reorder, and remove sections here. Setup and Shutdown remain at the boundaries.";
    public const string CleanupHeader = "Shutdown";
    public const string CleanupPurpose =
        "Safe Shutdown after the suite for each selected instrument (unless sidecar excludes it).";
    public const string EmptyMeasureHint =
        "No test steps yet. Add a section or choose Add step.";
    public const string TestGroupHint =
        "Add, rename, and arrange sections by device system. Only Setup and Shutdown stay fixed.";
}

/// Flattens ProgramDraft into a sectioned, indented list (no TreeView).
public static class AuthoringSequence
{
    // Repeats only contain steps; opaque imported steps retain their existing leaf behavior.
    public static bool HasMeasurement(IReadOnlyList<MeasureNode> nodes)
        => nodes.Any(node => node is RepeatNode repeat
            ? HasMeasurement(repeat.Children)
            : node is SectionNode section ? HasMeasurement(section.Children) : node is MetricNode or RawStepNode);

    public const int IndentPerDepth = 16;

    public static IReadOnlyList<SequenceRow> Flatten(ProgramDraft? draft)
    {
        if (draft is null)
        {
            return [];
        }

        var rows = new List<SequenceRow>
        {
            Header(SequenceSection.Setup, AuthoringChrome.SetupHeader, AuthoringChrome.SetupPurpose),
        };
        for (var i = 0; i < draft.Setup.Count; i++)
        {
            rows.Add(DescribeSetup(draft.Setup[i], i));
        }

        AppendMeasure(rows, draft.Measure, []);

        rows.Add(Header(SequenceSection.Cleanup, AuthoringChrome.CleanupHeader, AuthoringChrome.CleanupPurpose));
        rows.Add(DescribeCleanup(draft));
        return rows;
    }

    public static bool SameKeys(IReadOnlyList<SequenceRow> left, IReadOnlyList<SequenceRow> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i].Key, right[i].Key, StringComparison.Ordinal)
                || left[i].Kind != right[i].Kind
                || left[i].Depth != right[i].Depth)
            {
                return false;
            }
        }

        return true;
    }

    public static int IndexOfKey(IReadOnlyList<SequenceRow> rows, string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || rows.Count == 0)
        {
            return -1;
        }

        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].IsSelectable && string.Equals(rows[i].Key, key, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    public static int FirstSelectableIndex(IReadOnlyList<SequenceRow> rows)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].IsSelectable)
            {
                return i;
            }
        }

        return -1;
    }

    public static int IndexOfTopLevelMeasure(IReadOnlyList<SequenceRow> rows, int measureIndex)
    {
        if (measureIndex < 0)
        {
            return -1;
        }

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Section != SequenceSection.Measure
                || !row.IsSelectable
                || row.IndexPath.Count != 1
                || row.IndexPath[0] != measureIndex)
            {
                continue;
            }

            return i;
        }

        return -1;
    }

    public static MeasureNode? ResolveMeasure(ProgramDraft draft, IReadOnlyList<int> path)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (path.Count == 0)
        {
            return null;
        }

        IReadOnlyList<MeasureNode> nodes = draft.Measure;
        MeasureNode? current = null;
        foreach (var index in path)
        {
            if (index < 0 || index >= nodes.Count)
            {
                return null;
            }

            current = nodes[index];
            nodes = current switch { RepeatNode repeat => repeat.Children, SectionNode section => section.Children, _ => [] };
        }

        return current;
    }

    public static SetupAction? ResolveSetup(ProgramDraft draft, IReadOnlyList<int> path)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (path.Count != 1 || path[0] < 0 || path[0] >= draft.Setup.Count)
        {
            return null;
        }

        return draft.Setup[path[0]];
    }

    public static IReadOnlyList<MeasureNode> MutateMeasure(
        IReadOnlyList<MeasureNode> nodes,
        IReadOnlyList<int> path,
        Func<MeasureNode, MeasureNode> mutate)
        => MutateMeasure(nodes, path, mutate, depth: 0);

    /// Drop the node at path. A Repeat at that path unwraps its children into the parent list.
    public static IReadOnlyList<MeasureNode> RemoveMeasure(
        IReadOnlyList<MeasureNode> nodes,
        IReadOnlyList<int> path)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        if (path.Count == 0)
        {
            return nodes;
        }

        if (path.Count == 1)
        {
            return RemoveAt(nodes, path[0]);
        }

        var parent = path.Take(path.Count - 1).ToArray();
        var child = path[^1];
        return MutateMeasure(nodes, parent, node => node switch { RepeatNode repeat => repeat with { Children = RemoveAt(repeat.Children, child) }, SectionNode section => section with { Children = RemoveAt(section.Children, child) }, _ => node });
    }

    public static bool CanRemove(SequenceRow? row, ProgramDraft? draft)
    {
        if (row is null || !row.IsSelectable || draft is null)
        {
            return false;
        }

        return row.Kind switch
        {
            SequenceRowKind.Setup or SequenceRowKind.Metric or SequenceRowKind.Repeat or SequenceRowKind.Section or SequenceRowKind.Raw or SequenceRowKind.Wait => true,
            SequenceRowKind.Cleanup => draft.Cleanup.IncludeSafeShutdown,
            _ => false,
        };
    }

    private static IReadOnlyList<MeasureNode> MutateMeasure(
        IReadOnlyList<MeasureNode> nodes,
        IReadOnlyList<int> path,
        Func<MeasureNode, MeasureNode> mutate,
        int depth)
    {
        if (path.Count == 0 || depth >= path.Count)
        {
            return nodes;
        }

        var index = path[depth];
        if (index < 0 || index >= nodes.Count)
        {
            return nodes;
        }

        var copy = nodes.ToArray();
        if (depth == path.Count - 1)
        {
            var original = copy[index];
            copy[index] = mutate(original) with { NodeId = original.NodeId };
            return copy;
        }

        if (copy[index] is RepeatNode repeat)
        {
            copy[index] = repeat with
            {
                Children = MutateMeasure(repeat.Children, path, mutate, depth + 1),
            };
        }

        if (copy[index] is SectionNode section)
            copy[index] = section with { Children = MutateMeasure(section.Children, path, mutate, depth + 1) };
        return copy;
    }

    private static IReadOnlyList<MeasureNode> RemoveAt(IReadOnlyList<MeasureNode> nodes, int index)
    {
        if (index < 0 || index >= nodes.Count)
        {
            return nodes;
        }

        var result = new List<MeasureNode>(nodes.Count);
        for (var i = 0; i < nodes.Count; i++)
        {
            if (i != index)
            {
                result.Add(nodes[i]);
                continue;
            }

            if (nodes[i] is RepeatNode repeat)
            {
                result.AddRange(repeat.Children);
            }
            else if (nodes[i] is SectionNode section)
            {
                result.AddRange(section.Children);
            }
        }

        return result;
    }

    private static SequenceRow Header(SequenceSection section, string label, string detail)
        => new(
            $"header:{section.ToString().ToLowerInvariant()}",
            section,
            SequenceRowKind.Header,
            false,
            0,
            0,
            label,
            detail,
            []);

    private static SequenceRow DescribeSetup(SetupAction action, int index)
    {
        var (label, detail) = action switch
        {
            IdentitySetup identity => ("Identity Check", identity.InstrumentSlot),
            OperatorPromptSetup prompt => ("Operator Prompt", prompt.Name),
            OperatorInputSetup input => ("Operator Input", input.Name),
            TimedWaitSetup wait => (wait.Wait.Name, AuthoringWaits.Describe(wait.Wait)),
            _ => (action.GetType().Name, string.Empty),
        };
        return new SequenceRow(
            $"setup:{action.NodeId:N}",
            SequenceSection.Setup,
            SequenceRowKind.Setup,
            true,
            0,
            0,
            label,
            detail,
            [index])
        { NodeId = action.NodeId };
    }

    private static void AppendMeasure(
        List<SequenceRow> rows,
        IReadOnlyList<MeasureNode> nodes,
        IReadOnlyList<int> prefix)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var path = prefix.Count == 0 ? [i] : prefix.Concat([i]).ToArray();
            var depth = prefix.Count;
            var indent = depth * IndentPerDepth;
            switch (nodes[i])
            {
                case MetricNode metric:
                    rows.Add(new SequenceRow(
                        MeasureKey(nodes[i].NodeId),
                        SequenceSection.Measure,
                        SequenceRowKind.Metric,
                        true,
                        depth,
                        indent,
                        metric.Metric.Name,
                        $"{metric.Metric.DisplayRole} · {metric.Metric.ChannelKey}",
                        path)
                    { NodeId = nodes[i].NodeId });
                    break;
                case SectionNode section:
                    rows.Add(new SequenceRow(MeasureKey(section.NodeId), SequenceSection.Measure,
                        SequenceRowKind.Section, true, depth, indent, section.Name,
                        $"{section.Children.Count} item(s) · section", path)
                    { NodeId = section.NodeId });
                    AppendMeasure(rows, section.Children, path);
                    break;
                case RepeatNode repeat:
                    rows.Add(new SequenceRow(
                        MeasureKey(nodes[i].NodeId),
                        SequenceSection.Measure,
                        SequenceRowKind.Repeat,
                        true,
                        depth,
                        indent,
                        $"Repeat x{repeat.Count}",
                        $"{repeat.Children.Count} step(s)",
                        path)
                    { NodeId = nodes[i].NodeId });
                    AppendMeasure(rows, repeat.Children, path);
                    break;
                case WaitNode wait:
                    rows.Add(new SequenceRow(MeasureKey(wait.NodeId), SequenceSection.Measure,
                        SequenceRowKind.Wait, true, depth, indent, wait.Wait.Name,
                        AuthoringWaits.Describe(wait.Wait), path)
                    { NodeId = wait.NodeId });
                    break;
                case RawStepNode raw:
                    rows.Add(new SequenceRow(
                        MeasureKey(nodes[i].NodeId),
                        SequenceSection.Measure,
                        SequenceRowKind.Raw,
                        true,
                        depth,
                        indent,
                        raw.TypeName,
                        "Raw step",
                        path)
                    { NodeId = nodes[i].NodeId });
                    break;
                default:
                    rows.Add(new SequenceRow(
                        MeasureKey(nodes[i].NodeId),
                        SequenceSection.Measure,
                        SequenceRowKind.Raw,
                        true,
                        depth,
                        indent,
                        nodes[i].GetType().Name,
                        string.Empty,
                        path)
                    { NodeId = nodes[i].NodeId });
                    break;
            }
        }
    }

    private static SequenceRow DescribeCleanup(ProgramDraft draft)
    {
        var included = draft.Cleanup.IncludeSafeShutdown;
        return new SequenceRow(
            $"cleanup:{draft.Cleanup.NodeId:N}",
            SequenceSection.Cleanup,
            SequenceRowKind.Cleanup,
            true,
            0,
            0,
            included ? "Safe Shutdown" : "Shutdown skipped",
            included ? FormatCleanupDetail(draft) : "Sidecar excludes Safe Shutdown from Run Selected",
            [])
        { NodeId = draft.Cleanup.NodeId };
    }

    private static string FormatCleanupDetail(ProgramDraft draft)
    {
        var parts = AuthoringCleanup.ResolveSlots(draft);
        return parts.Count == 0 ? "no instruments selected" : string.Join(" · ", parts);
    }

    private static string MeasureKey(Guid nodeId)
        => $"measure:{nodeId:N}";
}
