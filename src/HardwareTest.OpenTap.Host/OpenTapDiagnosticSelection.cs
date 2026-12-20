using System.Collections.Frozen;
using HardwareTest.Core.Runs;

namespace HardwareTest.OpenTap.Host;

/// Resolve against the current tree, never by a path prefix. Visit even covered
/// descendants so a disabled, ambiguous or missing request cannot disappear
/// when its ancestor is also selected.
public sealed class OpenTapDiagnosticSelection
{
    public DiagnosticRoots Roots { get; }
    public FrozenSet<string> EnabledIds { get; }

    private OpenTapDiagnosticSelection(DiagnosticRoots roots, HashSet<string> enabled)
    {
        Roots = roots;
        EnabledIds = enabled.ToFrozenSet(StringComparer.Ordinal);
    }

    public static OpenTapDiagnosticSelection Resolve(IReadOnlyList<OpenTapStepNode> tree, IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count is < 1 or > DiagnosticRoots.MaxCount)
            throw new InvalidOperationException($"Choose 1 to {DiagnosticRoots.MaxCount} diagnostic paths.");

        var requested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalLength = 0;
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > DiagnosticRoots.MaxPathLength)
                throw new InvalidOperationException($"Choose a full step path of up to {DiagnosticRoots.MaxPathLength} characters.");
            totalLength += path.Length;
            if (totalLength > DiagnosticRoots.MaxTotalLength)
                throw new InvalidOperationException($"Choose diagnostic paths totaling at most {DiagnosticRoots.MaxTotalLength} characters.");
            _ = requested.Add(path);
        }

        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new List<DiagnosticRoot>();
        var enabled = new HashSet<string>(StringComparer.Ordinal);
        bool Visit(OpenTapStepNode step, bool parentEnabled, bool covered)
        {
            if (!ids.Add(step.Id)) throw new InvalidOperationException("Duplicate step ID. Reload the authored program.");
            var effective = parentEnabled && step.Enabled;
            if (requested.Contains(step.Path))
            {
                if (!found.Add(step.Path)) throw new InvalidOperationException($"Ambiguous step path: {step.Path}");
                if (!effective) throw new InvalidOperationException($"Enabled step not found: {step.Path}");
                if (!covered) roots.Add(new(step.Id, step.Path));
                covered = true;
            }
            var include = step.Guard == DiagnosticGuard.Required || (effective && (covered || step.Guard == DiagnosticGuard.IfEnabled));
            foreach (var child in step.Children)
                include |= Visit(child, effective, covered);
            if (include) _ = enabled.Add(step.Id);
            return include;
        }

        foreach (var step in tree) _ = Visit(step, true, false);
        if (found.Count != requested.Count) throw new InvalidOperationException("Missing diagnostic step. Reload and select the full path again.");
        return new(new DiagnosticRoots([.. roots]), enabled);
    }
}
