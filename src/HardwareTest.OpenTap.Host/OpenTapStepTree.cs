using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

/// Plan-tree helpers shared by the session façade (not run-state).
internal static class OpenTapStepTree
{
    public static IEnumerable<ITestStep> Flatten(ITestStepParent parent)
    {
        foreach (var child in parent.ChildTestSteps)
        {
            yield return child;
            foreach (var nested in Flatten(child))
            {
                yield return nested;
            }
        }
    }

    public static HardwareDut? FindDut(TestPlan plan)
        => Flatten(plan).OfType<IdentityCheckStep>().Select(s => s.Dut).FirstOrDefault();

    public static bool IsInSubtree(ITestStep candidate, ITestStep root)
    {
        if (ReferenceEquals(candidate, root) || candidate.Id == root.Id)
        {
            return true;
        }

        return Flatten(root).Any(s => s.Id == candidate.Id);
    }

    /// True when candidate is an ancestor group that must stay enabled for selected to execute.
    public static bool IsAncestorOf(ITestStep candidate, ITestStep selected)
        => Flatten(candidate).Any(s => s.Id == selected.Id);

    public static OpenTapStepNode? FindNode(IEnumerable<OpenTapStepNode> nodes, string id)
    {
        foreach (var node in nodes)
        {
            if (string.Equals(node.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }

            var nested = FindNode(node.Children, id);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    // Capture from the executing plan. Display rows can be replaced and step names can repeat.
    public static IReadOnlyDictionary<string, string> CapturePaths(TestPlan plan)
    {
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Visit(ITestStepParent parent, string parentPath)
        {
            foreach (var step in parent.ChildTestSteps)
            {
                var path = StepPath(parentPath, step.Name);
                if (!paths.TryAdd(step.Id.ToString(), path))
                    throw new InvalidOperationException("Duplicate step ID. Reload the authored program.");
                Visit(step, path);
            }
        }

        Visit(plan, string.Empty);
        return paths;
    }

    public static void ResetLiveState(IEnumerable<OpenTapStepNode> nodes, HashSet<string>? resetIds = null)
    {
        foreach (var node in nodes)
        {
            if (resetIds is null || resetIds.Contains(node.Id))
            {
                node.StatusText = "Pending";
                node.Verdict = "NotSet";
                node.KeyValue = null;
            }

            ResetLiveState(node.Children, resetIds);
        }
    }

    public static bool IsPathUnderAnyScope(string? path, IReadOnlyList<string> scopeRoots)
    {
        if (string.IsNullOrWhiteSpace(path) || scopeRoots.Count == 0)
        {
            return false;
        }

        foreach (var root in scopeRoots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var prefix = root.TrimEnd('/') + "/";
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // The old name of a root is also a full path. A nested step must
    // never inherit that path via short-name lookup in this plan load.
    internal sealed class RootPathHistory
    {
        private readonly HashSet<string> _retired = new(StringComparer.OrdinalIgnoreCase);
        private bool _fullPathsOnly;

        internal void Observe(TestPlan plan, List<OpenTapStepNode> roots)
        {
            // Record all moves before visiting any children. A child of the
            // first root can have the old name of the last root.
            for (var i = 0; !_fullPathsOnly && i < Math.Min(roots.Count, plan.ChildTestSteps.Count); i++)
            {
                var path = roots[i].Path;
                if (path.Contains('/') || string.Equals(path, plan.ChildTestSteps[i].Name, StringComparison.OrdinalIgnoreCase))
                    continue;
                // Bound memory even if a parameter continually renames a root.
                if (path.Length > 1024 || _retired.Count >= 1024) _fullPathsOnly = true;
                else _ = _retired.Add(path);
            }
        }

        internal bool RequiresFullPath(string name) => _fullPathsOnly || _retired.Contains(name);
    }

    // Keep live results on renamed nodes. Recompute all descendant paths
    // when a parent changes, including a change of spelling or case.
    public static void RefreshSettings(TestPlan plan, List<OpenTapStepNode> tree, RootPathHistory history)
    {
        history.Observe(plan, tree);
        void Sync(ITestStepParent parent, List<OpenTapStepNode> nodes, string parentPath, bool moved)
        {
            for (var i = 0; i < Math.Min(nodes.Count, parent.ChildTestSteps.Count); i++)
            {
                var step = parent.ChildTestSteps[i];
                var node = nodes[i];
                var renamed = moved || node.Name != step.Name;
                if (renamed)
                {
                    nodes[i] = node = new OpenTapStepNode
                    {
                        Id = node.Id,
                        AuthoredEnabled = node.AuthoredEnabled,
                        Guard = node.Guard,
                        IsSafeShutdown = node.IsSafeShutdown,
                        Name = step.Name,
                        Path = StepPath(parentPath, step.Name),
                        IsStage = node.IsStage,
                        MeasurementSettings = node.MeasurementSettings,
                        Children = node.Children,
                        Verdict = node.Verdict,
                        StatusText = node.StatusText,
                        KeyValue = node.KeyValue,
                    };
                }
                node.RequiresFullPath = history.RequiresFullPath(node.Name);
                node.Enabled = step.Enabled;
                Sync(step, node.Children, node.Path, renamed);
            }
        }

        Sync(plan, tree, string.Empty, false);
    }

    private static string StepPath(string parentPath, string name)
        => string.IsNullOrEmpty(parentPath) ? name : $"{parentPath}/{name}";

    public static List<OpenTapStepNode> Build(TestPlan plan, IReadOnlyDictionary<ITestStep, bool>? authored = null, RootPathHistory? history = null, bool physical = false)
    {
        OpenTapStepNode Map(ITestStep step, string parentPath)
        {
            var path = StepPath(parentPath, step.Name);
            var shutdown = OpenTapStepKinds.IsSafeShutdown(step);
            var node = new OpenTapStepNode
            {
                Id = step.Id.ToString(),
                Name = step.Name,
                Path = path,
                // Preserve single-selection shutdown and reference support.
                // A physical run must never activate disabled shutdown equipment.
                IsSafeShutdown = shutdown,
                Guard = step is RequireOperatorReferenceAcceptanceStep || (!physical && shutdown)
                    ? DiagnosticGuard.Required : OpenTapStepKinds.IsRunGuard(step) ? DiagnosticGuard.IfEnabled : DiagnosticGuard.None,
                AuthoredEnabled = authored?[step] ?? step.Enabled,
                RequiresFullPath = history?.RequiresFullPath(step.Name) ?? false,
                Enabled = step.Enabled,
                IsStage = step is TestGroupStep || step.ChildTestSteps.Count > 0,
                MeasurementSettings = step switch
                {
                    AcquireVoltageStep => DebugMeasurementSettings.Acquisition,
                    MeanGteStep => DebugMeasurementSettings.MeanThreshold,
                    _ => DebugMeasurementSettings.None,
                },
            };
            foreach (var child in step.ChildTestSteps)
            {
                node.Children.Add(Map(child, path));
            }

            return node;
        }

        return [.. plan.ChildTestSteps.Select(s => Map(s, string.Empty))];
    }
}
