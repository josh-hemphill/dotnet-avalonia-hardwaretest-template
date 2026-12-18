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

    public static OpenTapStepNode? FindNodeByName(IEnumerable<OpenTapStepNode> nodes, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        foreach (var node in nodes)
        {
            if (string.Equals(node.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }

            var nested = FindNodeByName(node.Children, name);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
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

    // Keep live results on renamed nodes. Recompute all descendant paths
    // when a parent changes, including a change of spelling or case.
    public static void RefreshSettings(TestPlan plan, List<OpenTapStepNode> tree)
    {
        static void Sync(ITestStepParent parent, List<OpenTapStepNode> nodes, string parentPath, bool moved)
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
                node.Enabled = step.Enabled;
                Sync(step, node.Children, node.Path, renamed);
            }
        }

        Sync(plan, tree, string.Empty, false);
    }

    private static string StepPath(string parentPath, string name)
        => string.IsNullOrEmpty(parentPath) ? name : $"{parentPath}/{name}";

    public static List<OpenTapStepNode> Build(TestPlan plan)
    {
        static OpenTapStepNode Map(ITestStep step, string parentPath)
        {
            var path = StepPath(parentPath, step.Name);
            var node = new OpenTapStepNode
            {
                Id = step.Id.ToString(),
                Name = step.Name,
                Path = path,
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
