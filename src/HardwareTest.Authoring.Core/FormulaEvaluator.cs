using HardwareTest.Core.Runs;
using HardwareTest.FormulaEngine;

namespace HardwareTest.Authoring;

/// Runs the bench's own formula calculator over preview or recorded samples.
public static class FormulaEvaluator
{
    /// The single value of a formula. A condition is 1 when true and 0 when false.
    public static double Evaluate(FormulaAst ast, IReadOnlyDictionary<string, IReadOnlyList<StoredSample>> series)
        => Calculate(ast, series).Value;

    public static FormulaResult Calculate(FormulaAst ast, IReadOnlyDictionary<string, IReadOnlyList<StoredSample>> series)
    {
        ArgumentNullException.ThrowIfNull(ast);
        ArgumentNullException.ThrowIfNull(series);
        return Guard(() => FormulaCalculator.Evaluate(ast, ast.Channels
            .Where(channel => TryGetSeries(series, channel, out _))
            .ToDictionary(channel => channel, channel => ToSeries(series, channel), StringComparer.OrdinalIgnoreCase)));
    }

    /// Mistakes that do not depend on samples, such as comparing a condition with a number.
    public static FormulaAnalysis Check(FormulaAst ast) => Guard(() => FormulaChecker.Check(ast));

    internal static T Guard<T>(Func<T> calculate)
    {
        try
        {
            return calculate();
        }
        catch (FormulaException ex)
        {
            throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.FormulaEval}: {ex.Message}.", ex);
        }
    }

    internal static bool TryGetSeries(
        IReadOnlyDictionary<string, IReadOnlyList<StoredSample>> series,
        string name,
        out IReadOnlyList<StoredSample> samples)
    {
        if (series.TryGetValue(name, out samples!))
        {
            return true;
        }

        foreach (var (key, value) in series)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                samples = value;
                return true;
            }
        }

        samples = [];
        return false;
    }

    private static FormulaSeries ToSeries(IReadOnlyDictionary<string, IReadOnlyList<StoredSample>> series, string channel)
    {
        _ = TryGetSeries(series, channel, out var samples);
        return new FormulaSeries([.. samples.Select(sample => sample.Value)], [.. samples.Select(sample => sample.ElapsedMs ?? double.NaN)]);
    }
}
