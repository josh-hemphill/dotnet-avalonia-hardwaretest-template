namespace HardwareTest.FormulaEngine;

/// Decides pass or fail for a formula, identically in the preview, over recorded data and on the bench.
public static class FormulaCriterion
{
    public const string FilterIssue = "filter and filtfilt run as their own step; give the filter a formula of its own and use its channel here";

    /// Null when the formula and limits form a complete check; otherwise what is wrong.
    public static string? Issue(FormulaAst ast, double? low, double? high)
    {
        ArgumentNullException.ThrowIfNull(ast);
        var analysis = FormulaChecker.Check(ast);
        if (ast.ContainsFilter) return FilterIssue;
        return analysis.Issue ?? LimitIssue(analysis.Result, low, high);
    }

    public static string? LimitIssue(FormulaKind result, double? low, double? high)
    {
        if (result == FormulaKind.Condition)
            return low is null && high is null ? null : "a condition passes when it is true, so it takes no limits; clear them";
        if (low is null && high is null) return "a number needs a lower or upper limit to pass or fail";
        if (low is { } lower && !double.IsFinite(lower)) return "the lower limit must be a finite number";
        if (high is { } upper && !double.IsFinite(upper)) return "the upper limit must be a finite number";
        return low > high ? "the lower limit is above the upper limit" : null;
    }

    /// Limits are inclusive.
    public static bool Passes(FormulaResult result, double? low, double? high)
    {
        if (LimitIssue(result.IsCondition ? FormulaKind.Condition : FormulaKind.Number, low, high) is { } issue)
            throw new FormulaException(FormulaStage.Evaluate, issue);
        return result.IsCondition ? result.Value != 0
            : double.IsFinite(result.Value) && SeriesStatistics.IsInBand(result.Value, low, high);
    }
}
