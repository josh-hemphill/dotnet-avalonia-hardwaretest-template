using HardwareTest.Core.Runs;
using HardwareTest.FormulaEngine;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Authoring;

public enum FormulaSaveOutcomeKind
{
    None,
    PacksChannelAverage,
    PacksTransferFunction,
    PacksFormulaCheck,
    CannotCalculate,
    SaveBlocked,
}

public readonly record struct FormulaSaveOutcome(FormulaSaveOutcomeKind Kind, string Message);

/// The bench step a formula becomes.
public enum FormulaRecipe { ChannelAverage, TransferFunction, FormulaCheck }

/// Lowers a formula to a bench step, or fails closed.
public static class FormulaLowerer
{
    public const double DefaultTsSeconds = 0.005;

    public static FormulaRecipe RecipeFor(FormulaAst ast, LimitSpec? limits)
        => ast is { Definitions.Count: 0, Root: FilterCallExpr } ? FormulaRecipe.TransferFunction
            : MeanChannel(ast) is not null && limits is null or { Low: null, High: null } ? FormulaRecipe.ChannelAverage
            : FormulaRecipe.FormulaCheck;

    /// The channel of a formula that is exactly mean(channel).
    public static string? MeanChannel(FormulaAst ast)
        => ast is { Definitions.Count: 0, Root: CallExpr { Name: "mean", Args: [IdentExpr channel] } } ? channel.Name : null;

    /// Why no bench step can run this formula, whatever its limits; null when one can.
    public static string? ShapeIssue(FormulaAst ast)
    {
        if (RecipeFor(ast, null) == FormulaRecipe.TransferFunction) return null;
        return ast.ContainsFilter ? FormulaCriterion.FilterIssue : FormulaEvaluator.Check(ast).Issue;
    }

    /// Lowers the formula's inputs and shape while its pass limits are still incomplete.
    internal static MetricSource LowerShape(ExpressionAlgorithm expr)
        => Lower(expr, FormulaEvaluator.Check(FormulaParser.Parse(expr.Source)).Result == FormulaKind.Condition ? null : new LimitSpec(null, null, 0));

    /// Keeps a lower bound in the field its formula uses, so an edit never leaves a hidden limit behind.
    internal static LimitSpec? CarryLimits(FormulaAst ast, LimitSpec? limits)
    {
        if (limits is null || RecipeFor(ast, null) == FormulaRecipe.TransferFunction) return null; // A filter step judges nothing.
        FormulaKind kind;
        try { kind = FormulaEvaluator.Check(ast).Result; }
        catch (AuthoringWorkspaceException) { return limits; }
        if (kind == FormulaKind.Condition) return null;
        if (MeanChannel(ast) is not null)
            return limits is { Low: { } low, High: null, Threshold: null } ? new LimitSpec(null, null, low) : limits;
        if (kind == FormulaKind.Series || limits.Threshold is null) return limits;
        var (lower, upper) = AuthoringCriteria.FormulaLimits(limits);
        return new LimitSpec(lower, upper, null);
    }

    /// mean(x) + threshold → ChannelAverage. Top-level filter/filtfilt → TransferFunctionAlgorithm.
    /// Any other single value or condition → FormulaCheck.
    public static MetricSource Lower(
        ExpressionAlgorithm expr,
        LimitSpec? limits,
        IReadOnlyDictionary<string, IReadOnlyList<StoredSample>>? series = null)
    {
        ArgumentNullException.ThrowIfNull(expr);
        var ast = FormulaParser.Parse(expr.Source);
        if (ShapeIssue(ast) is { } shape)
            throw new AuthoringWorkspaceException(NoClosedRecipeMessage(expr.Source, shape));

        var recipe = RecipeFor(ast, limits);
        if (recipe == FormulaRecipe.TransferFunction && ast.Root is FilterCallExpr filter)
        {
            try
            {
                var (num, den) = TransferFunctionFilter.Normalize(filter.Numerator, filter.Denominator);
                return new TransferFunctionAlgorithm(
                    filter.Channel,
                    num,
                    den,
                    ResolveTsSeconds(filter.Channel, series),
                    filter.Method);
            }
            catch (InvalidOperationException ex)
            {
                var code = ex.Message.StartsWith(AuthoringCompileCodes.TfDenLeadingZero, StringComparison.Ordinal)
                    ? AuthoringCompileCodes.TfDenLeadingZero
                    : AuthoringCompileCodes.TfGrid;
                var message = ex.Message.StartsWith(code, StringComparison.Ordinal)
                    ? ex.Message
                    : $"{code}: {ex.Message}";
                throw new AuthoringWorkspaceException(message, ex);
            }
        }

        if (recipe == FormulaRecipe.ChannelAverage && MeanChannel(ast) is { } channel)
        {
            var threshold = limits?.Threshold
                            ?? throw new AuthoringWorkspaceException(
                                $"{AuthoringCompileCodes.MissingLimits}: mean({channel}) on its own checks an average, so it needs a threshold or a limit.");
            if (!double.IsFinite(threshold))
                throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.MissingLimits}: threshold must be finite.");
            return new AlgorithmSource(
                AuthoringFunctionIds.BasicChannelAverage,
                [channel],
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["InputChannel"] = channel,
                });
        }

        var (low, high) = AuthoringCriteria.FormulaLimits(limits);
        if (FormulaCriterion.LimitIssue(FormulaEvaluator.Check(ast).Result, low, high) is { } issue)
            throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.MissingLimits}: {issue}.");
        return new AlgorithmSource(
            AuthoringFunctionIds.BasicFormulaCheck,
            ast.Channels,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                // XML keeps only \n, so the compiled plan reads back exactly as written here.
                ["Formula"] = expr.Source.Trim().Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'),
            });
    }

    /// One-line pack preview. Parse failures are empty so the inspector FormulaError owns them.
    public static string DescribeSave(string source, LimitSpec? limits)
        => DescribeSaveOutcome(source, limits).Message;

    public static FormulaSaveOutcome DescribeSaveOutcome(string source, LimitSpec? limits)
    {
        if (!FormulaParser.TryParse(source, out var ast, out _))
        {
            return new FormulaSaveOutcome(FormulaSaveOutcomeKind.None, string.Empty);
        }

        try
        {
            if (ShapeIssue(ast!) is { } shape)
                return new FormulaSaveOutcome(FormulaSaveOutcomeKind.CannotCalculate, $"Cannot be calculated — {shape}.");
            return Lower(new ExpressionAlgorithm([], source), limits) switch
            {
                AlgorithmSource { AlgorithmId: AuthoringFunctionIds.BasicChannelAverage }
                    => new FormulaSaveOutcome(FormulaSaveOutcomeKind.PacksChannelAverage, "Will save as Channel Average."),
                TransferFunctionAlgorithm
                    => new FormulaSaveOutcome(
                        FormulaSaveOutcomeKind.PacksTransferFunction,
                        "Will save as Apply Transfer Function."),
                _ => new FormulaSaveOutcome(FormulaSaveOutcomeKind.PacksFormulaCheck, "Will save as Formula Check."),
            };
        }
        catch (AuthoringWorkspaceException ex)
        {
            return new FormulaSaveOutcome(FormulaSaveOutcomeKind.SaveBlocked, ex.Message);
        }
    }

    internal static void RequireDistinctNames(FormulaAst ast, Func<string, bool> isChannel)
    {
        if (ast.HiddenChannelIssue(isChannel) is { } issue) throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.FormulaParse}: {issue}.");
    }

    public static string NoClosedRecipeMessage(string source, string reason)
        => $"{AuthoringCompileCodes.FormulaNoLower}: '{source}' cannot run on the bench: {reason}.";

    private static double ResolveTsSeconds(
        string channel,
        IReadOnlyDictionary<string, IReadOnlyList<StoredSample>>? series)
    {
        if (series is null) return DefaultTsSeconds;
        if (!FormulaEvaluator.TryGetSeries(series, channel, out var input) || input.Count == 0)
            throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.FormulaEval}: missing series '{channel}'.");

        return TransferFunctionGrid.MedianTsSeconds(TransferFunctionTimeBase.ElapsedMs(input));
    }
}
