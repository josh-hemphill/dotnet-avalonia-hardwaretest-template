using System.Globalization;
using HardwareTest.Core.Runs;
using HardwareTest.FormulaEngine;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Authoring;

/// Checks every formula and filter of a program over a recording. The board preview calculates them, so both give the same answer.
public static class FormulaDatasetEval
{
    /// The calculated samples in program order, once for each repeat, with a row verdict where limits or a condition decided. The first formula that cannot be calculated or does not pass stops it.
    public static IReadOnlyList<StoredSample> EvaluateProgram(ProgramDraft draft, TestRunRecord run)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(run);
        RunDatasetCatalog.RequireNoWorkerLoss(run);
        draft = BoardPreviewBuilder.WithImportedFilters(draft);
        var nodes = BoardPreviewBuilder.AllSteps(draft.Measure);
        var formulas = nodes.OfType<MetricNode>().Where(node => node.Metric.Source is ExpressionAlgorithm or TransferFunctionAlgorithm)
            .ToDictionary(node => node.NodeId, node => node.Metric);
        var results = new List<StoredSample>();
        foreach (var step in BoardPreviewBuilder.Build(draft, run).GroupBy(tile => tile.NodeId))
        {
            if (!formulas.TryGetValue(step.Key, out var metric)) continue;
            var tiles = step.ToArray();
            for (var index = 0; index < tiles.Length; index++)
            {
                var tile = tiles[index];
                if (tile.Calculated.Count == 0) throw new AuthoringWorkspaceException(tile.Preview.Note ?? $"'{metric.ChannelKey}' could not be calculated.");
                if (tile.Withheld is { } reason) throw new AuthoringWorkspaceException(reason);
                if (metric.Source is ExpressionAlgorithm expression && RequirePass(metric, FormulaParser.Parse(expression.Source), tiles, index))
                    foreach (var sample in tile.Calculated) sample.RowVerdict = nameof(global::OpenTap.Verdict.Pass);
                results.AddRange(tile.Calculated);
            }
        }

        if (nodes.OfType<RawStepNode>().SelectMany(ImportedChecks).FirstOrDefault() is { } missed)
            throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.FormulaEval}: Formula Check '{missed}' was imported in a form that this command cannot calculate, so the recording was not compared with it. Create it again with Formula… in the editor.");
        return results;
    }

    /// Names of the enabled Formula Checks in a step that is kept as imported, such as a plain group from the OpenTAP editor.
    private static IEnumerable<string> ImportedChecks(RawStepNode raw)
        => PlanCompiler.CalculatingSteps(raw)
            .Where(step => PlanCompiler.SerializedStepType(step) == typeof(FormulaCheckStep).FullName
                && step.AncestorsAndSelf("TestStep").All(part => !bool.TryParse(part.Element("Enabled")?.Value, out var enabled) || enabled))
            .Select(PlanCompiler.SerializedStepName);

    /// False when nothing decides the result: a filter, or a number without limits.
    private static bool RequirePass(MetricDraft metric, FormulaAst ast, BoardPreviewTile[] tiles, int index)
    {
        var tile = tiles[index];
        if (FormulaLowerer.RecipeFor(ast, metric.Limits) == FormulaRecipe.TransferFunction) return false;
        AuthoringCriteria.Validate(metric);
        if (tile.Preview.Passed is true) return true;
        var result = new FormulaResult(tile.Preview.CannedValue, AuthoringCriteria.FormulaCheckKind(metric) == FormulaKind.Condition);
        var (low, high) = AuthoringCriteria.FormulaLimits(metric.Limits);
        if (!result.IsCondition && low is null && high is null)
        {
            // The preview gives no verdict for a number without limits. Here the limits that the recording holds decide, if it has any.
            (low, high) = tile.RecordedLimits;
            if (low is null && high is null) return false;
        }

        if (FormulaEvaluator.Guard(() => FormulaCriterion.Passes(result, low, high))) return true;
        var decision = result.IsCondition ? "is false"
            : result.Value < low ? string.Create(CultureInfo.InvariantCulture, $"{result.Value} is below {(metric.Limits?.Threshold == low ? "threshold" : "limit")} {low}")
            : string.Create(CultureInfo.InvariantCulture, $"{result.Value} is above limit {high}");
        var where = tile.Calculated[0].IterationIndex is { } iteration ? $" in repeat {iteration}" : string.Empty;
        // Another run of a repeat, or another repeat, starts at one again, so the number alone does not say which result failed.
        var results = tiles.Where(other => other.Calculated.Count > 0).Select(other => other.Calculated[0]).ToArray();
        if (results.Select(result => (result.LoopRunId, result.LoopPath)).Distinct().Skip(1).Any()) where += $" (result {index + 1} of {results.Length})";
        throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.FormulaEval}: '{metric.ChannelKey}' {decision}{where}.");
    }
}
