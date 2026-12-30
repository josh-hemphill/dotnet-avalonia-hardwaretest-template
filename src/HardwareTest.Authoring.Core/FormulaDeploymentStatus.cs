using HardwareTest.Core.Runs;
using HardwareTest.FormulaEngine;

namespace HardwareTest.Authoring;

public enum FormulaDeploymentStatusKind { DeployableRecipe, CannotCalculate, InvalidExpression, MissingRequirements }

public sealed record FormulaDeploymentStatus(FormulaDeploymentStatusKind Kind, string Label,
    string Target, string Requirements, string Message)
{
    public string RecordingEvidence { get; init; } = string.Empty;
}

/// Deployment classification uses the same parser, lowerer, criteria and clocks as compilation.
public static class FormulaDeploymentClassifier
{
    public static FormulaDeploymentStatus Classify(MetricDraft metric, ProgramDraft? draft = null,
        IReadOnlyDictionary<string, IReadOnlyList<StoredSample>>? series = null, Guid? nodeId = null)
    {
        if (metric.Source is not ExpressionAlgorithm expression)
            throw new ArgumentException("An expression metric is required.", nameof(metric));
        if (!FormulaParser.TryParse(expression.Source, out var ast, out var error))
            return new(FormulaDeploymentStatusKind.InvalidExpression, "Invalid expression", "None", "Valid expression required.", error ?? "Invalid expression.");
        string? shape;
        FormulaKind kind;
        try { (shape, kind) = (FormulaLowerer.ShapeIssue(ast!), FormulaEvaluator.Check(ast!).Result); }
        catch (AuthoringWorkspaceException ex)
        {
            return new(FormulaDeploymentStatusKind.InvalidExpression, "Invalid expression", "None", "Valid expression required.", ex.Message);
        }

        var recipe = FormulaLowerer.RecipeFor(ast!, metric.Limits);
        var target = shape is not null ? "None" : recipe switch
        {
            FormulaRecipe.ChannelAverage => "Channel Average",
            FormulaRecipe.TransferFunction => "Apply Transfer Function",
            _ => "Formula Check"
        };
        var requirements = $"Inputs: {(ast!.Channels.Count == 0 ? "none" : string.Join(", ", ast.Channels))}. " + (shape is not null ? "No supported deployment recipe."
            : recipe switch
            {
                FormulaRecipe.TransferFunction => "A supported preceding Sample producer in the same sequence; at least two samples on a uniform, strictly increasing elapsedMs grid at 0.005 s. A recording needs the same period, unless the formula is only for exploration.",
                FormulaRecipe.ChannelAverage => "A threshold, which is a lower limit, or inclusive limits; and exactly one supported preceding Sample producer in the same actual execution scope.",
                _ => (kind == FormulaKind.Condition ? "A condition passes when true and takes no limits." : "At least one inclusive limit required.")
                    + " Each input needs exactly one supported preceding Sample producer in the same actual execution scope."
            });
        try
        {
            _ = FormulaLowerer.Lower(expression, metric.Limits);
            AuthoringCriteria.Validate(metric);
            if (draft is not null)
            {
                var identity = nodeId ?? MetricPreviewBuilder.ResolveNodeId(draft.Measure, metric);
                var deployment = DeploymentContext(metric, draft, identity);
                PlanCompiler.ValidateFormulaInput(deployment.Measure, metric.ChannelKey, deployment.AuthoringState, identity);
            }
            return new(FormulaDeploymentStatusKind.DeployableRecipe, "Deployable recipe", target, requirements, $"Deploys as {target}.")
            { RecordingEvidence = DescribeRecording(metric, series) };
        }
        catch (AuthoringWorkspaceException ex)
        {
            if (ex.Message.StartsWith(AuthoringCompileCodes.FormulaNoLower, StringComparison.Ordinal))
                return new(FormulaDeploymentStatusKind.CannotCalculate, "Cannot be calculated", target, requirements, ex.Message);
            return new(FormulaDeploymentStatusKind.MissingRequirements, "Missing deployment requirements", target, requirements, ex.Message);
        }
    }

    internal static ProgramDraft DeploymentContext(MetricDraft metric, ProgramDraft draft, Guid? nodeId = null)
    {
        // Assess the selected expression even when it is exploration, preserving all other exclusions.
        var identity = nodeId ?? MetricPreviewBuilder.ResolveNodeId(draft.Measure, metric);
        var state = draft.AuthoringState.Clone();
        foreach (var node in AuthoringDependencyIndex.Build(draft).Nodes.Where(node =>
            identity is { } id ? node.NodeId == id : string.Equals(node.ProducedChannel, metric.ChannelKey, StringComparison.OrdinalIgnoreCase)))
        {
            _ = state.FormulaIntent.Remove(node.NodeId);
        }

        return AuthoringFormulaDeployment.Project(draft with { AuthoringState = state });
    }

    public static string DescribeRecording(MetricDraft metric,
        IReadOnlyDictionary<string, IReadOnlyList<StoredSample>>? series)
    {
        if (series is null || metric.Source is not ExpressionAlgorithm expression) return string.Empty;
        try
        {
            var lowered = FormulaLowerer.Lower(expression, metric.Limits, series);
            return lowered is TransferFunctionAlgorithm tf
                ? $"Selected recording: uniform grid at {tf.TsSeconds:g} s. The bench filter runs at {FormulaLowerer.DefaultTsSeconds:g} s; only an exploration formula uses another period."
                : "Selected recording is preview evidence; it is not a saved build input.";
        }
        catch (AuthoringWorkspaceException error)
        {
            return $"Selected recording preview: {error.Message} The saved build validates deployment sources independently.";
        }
    }

}

/// Preserves source documents while producing a deployment graph with exploration nodes excluded.
public static class AuthoringFormulaDeployment
{
    public static IReadOnlyList<Guid> ExcludedNodes(ProgramDraft draft)
        => Nodes(draft.Measure).Where(node => node.Metric.Source is ExpressionAlgorithm
            && draft.AuthoringState.FormulaIntent.GetValueOrDefault(node.NodeId) == FormulaDeploymentIntent.Explore)
            .Select(node => node.NodeId).ToArray();

    public static ProgramDraft Project(ProgramDraft draft)
    {
        var excluded = ExcludedNodes(draft).ToHashSet();
        var state = draft.AuthoringState.Clone();
        foreach (var key in state.IncompleteNumericText.Keys.Where(key =>
            Guid.TryParse(key.Split('/')[0], out var id) && excluded.Contains(id)).ToArray())
        {
            _ = state.IncompleteNumericText.Remove(key);
        }

        return draft with { Measure = ProjectNodes(draft.Measure, excluded), AuthoringState = state };
    }

    private static IReadOnlyList<MeasureNode> ProjectNodes(IReadOnlyList<MeasureNode> nodes, HashSet<Guid> excluded)
        => nodes.Where(node => !excluded.Contains(node.NodeId)).Select(node => node switch
        {
            RepeatNode repeat => repeat with { Children = ProjectNodes(repeat.Children, excluded) },
            SectionNode section => section with { Children = ProjectNodes(section.Children, excluded) },
            _ => node,
        }).ToArray();

    private static IEnumerable<MetricNode> Nodes(IEnumerable<MeasureNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node is MetricNode metric) yield return metric;
            if (node is SectionNode section)
                foreach (var child in Nodes(section.Children)) yield return child;
            if (node is RepeatNode repeat)
                foreach (var child in Nodes(repeat.Children)) yield return child;
        }
    }
}
