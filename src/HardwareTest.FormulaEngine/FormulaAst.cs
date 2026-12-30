namespace HardwareTest.FormulaEngine;

/// MATLAB-flavored subset. Not MATLAB Runtime. Definitions are named values, in order; Root is the result.
public sealed record FormulaAst(FormulaExpr Root)
{
    public IReadOnlyList<FormulaDefinition> Definitions { get; init; } = [];

    /// Channels the whole formula reads, including untaken branches. Named values are not channels.
    public IReadOnlyList<string> Channels
        => Definitions.SelectMany(definition => FormulaExprWalk.Identifiers(definition.Value))
            .Concat(FormulaExprWalk.Identifiers(Root))
            .Where(name => !Defines(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public bool ContainsFilter
        => Definitions.Any(definition => FormulaExprWalk.ContainsFilter(definition.Value)) || FormulaExprWalk.ContainsFilter(Root);

    public bool Defines(string name)
        => Definitions.Any(definition => string.Equals(definition.Name, name, StringComparison.OrdinalIgnoreCase));

    /// A named value hides a channel of the same name, so the formula would not read what its author sees.
    /// Null when no name does that; otherwise what is wrong.
    public string? HiddenChannelIssue(Func<string, bool> isChannel)
        => Definitions.FirstOrDefault(definition => isChannel(definition.Name)) is { } hidden
            ? $"'{hidden.Name}' names a value in this formula and is also a channel. Choose another name for the value" : null;
}

public sealed record FormulaDefinition(string Name, FormulaExpr Value);

public abstract record FormulaExpr;

public sealed record NumberExpr(double Value) : FormulaExpr;

public sealed record IdentExpr(string Name) : FormulaExpr;

public sealed record UnaryExpr(string Op, FormulaExpr Operand) : FormulaExpr;

public sealed record BinaryExpr(string Op, FormulaExpr Left, FormulaExpr Right) : FormulaExpr;

public sealed record CallExpr(string Name, IReadOnlyList<FormulaExpr> Args) : FormulaExpr;

public sealed record VectorExpr(IReadOnlyList<double> Values) : FormulaExpr;

public sealed record FilterCallExpr(
    IReadOnlyList<double> Numerator,
    IReadOnlyList<double> Denominator,
    string Channel,
    string Method) : FormulaExpr;

public static class FormulaExprWalk
{
    /// Identifiers in one expression (not function names). Use FormulaAst.Channels for a whole formula.
    public static IReadOnlyList<string> Identifiers(FormulaExpr expr)
    {
        var names = new List<string>();
        Collect(expr, names);
        return names
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void Collect(FormulaExpr expr, List<string> names)
    {
        switch (expr)
        {
            case IdentExpr ident:
                names.Add(ident.Name);
                break;
            case UnaryExpr unary:
                Collect(unary.Operand, names);
                break;
            case BinaryExpr binary:
                Collect(binary.Left, names);
                Collect(binary.Right, names);
                break;
            case CallExpr call:
                foreach (var arg in call.Args)
                {
                    Collect(arg, names);
                }

                break;
            case FilterCallExpr filter:
                names.Add(filter.Channel);
                break;
        }
    }

    public static bool ContainsFilter(FormulaExpr expr)
        => expr switch
        {
            FilterCallExpr => true,
            UnaryExpr unary => ContainsFilter(unary.Operand),
            BinaryExpr binary => ContainsFilter(binary.Left) || ContainsFilter(binary.Right),
            CallExpr call => call.Args.Any(ContainsFilter),
            _ => false,
        };
}
