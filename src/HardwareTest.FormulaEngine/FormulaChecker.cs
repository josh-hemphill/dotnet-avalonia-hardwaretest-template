namespace HardwareTest.FormulaEngine;

public enum FormulaKind { Number, Series, Condition }

/// Issue explains why the formula cannot give a result for any samples: it reads no channel, or it uses a whole
/// channel where one value is needed. The second would only work when the channel happens to have one sample.
public sealed record FormulaAnalysis(FormulaKind Result, string? Issue);

/// Finds mistakes that do not depend on the samples. Numbers and conditions never convert into each other.
public static class FormulaChecker
{
    public static FormulaAnalysis Check(FormulaAst ast)
    {
        ArgumentNullException.ThrowIfNull(ast);
        var walk = new Walk(ast);
        foreach (var definition in ast.Definitions) walk.Names[definition.Name] = walk.KindOf(definition.Value);
        var result = walk.KindOf(ast.Root);
        if (result == FormulaKind.Series) walk.Single(result, "the result");
        return new FormulaAnalysis(result, ast.Channels.Count == 0 ? "a formula must read at least one channel" : walk.WholeSeriesUse);
    }

    internal static string WholeSeries(string use)
        => $"{use} must be one value, not a whole series; summarize the channel with max, min, mean or another function";

    private sealed class Walk(FormulaAst ast)
    {
        public Dictionary<string, FormulaKind> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? WholeSeriesUse { get; private set; }

        public FormulaKind KindOf(FormulaExpr expr)
            => expr switch
            {
                NumberExpr number => double.IsFinite(number.Value) ? FormulaKind.Number : throw Fail("a number is too large"),
                IdentExpr ident => Names.TryGetValue(ident.Name, out var kind) ? kind : FormulaKind.Series,
                UnaryExpr unary => Numeric(unary.Operand, $"'{unary.Op}'"),
                BinaryExpr { Op: "&&" or "||" } logic => Condition(logic.Left, logic.Op, logic.Right),
                BinaryExpr { Op: "<" or "<=" or ">" or ">=" or "==" or "!=" } comparison => Comparison(comparison),
                BinaryExpr binary => Widest(Numeric(binary.Left, $"'{binary.Op}'"), Numeric(binary.Right, $"'{binary.Op}'")),
                CallExpr call => Call(call),
                FilterCallExpr filter => ast.Defines(filter.Channel)
                    ? throw Fail($"{filter.Method} needs a channel, not the named value '{filter.Channel}'") : FormulaKind.Series,
                VectorExpr => throw Fail("a list in [ ] can only hold filter coefficients"),
                _ => throw Fail($"unsupported expression '{expr.GetType().Name}'"),
            };

        public void Single(FormulaKind kind, string use)
        {
            if (kind == FormulaKind.Series) WholeSeriesUse ??= WholeSeries(use);
        }

        private FormulaKind Call(CallExpr call)
        {
            if (!FormulaFunctions.TryGet(call.Name, out var function)) throw Fail($"unknown function '{call.Name}'");
            if (call.Args.Count < function.MinArguments || call.Args.Count > function.MaxArguments)
                throw Fail($"{function.Signature} was given {call.Args.Count} argument{(call.Args.Count == 1 ? "" : "s")}");
            if (call.Name == "if")
            {
                RequireCondition(call.Args[0], "the first argument of if");
                var (then, otherwise) = (KindOf(call.Args[1]), KindOf(call.Args[2]));
                if ((then == FormulaKind.Condition) != (otherwise == FormulaKind.Condition))
                    throw Fail("both answers of if must be numbers, or both must be conditions");
                return then == FormulaKind.Condition ? then : Widest(then, otherwise);
            }

            if (function.ReadsClock && (call.Args[0] is not IdentExpr channel || Names.ContainsKey(channel.Name)))
                throw Fail($"{call.Name} needs a channel name first, because it reads the channel's clock");
            var kinds = call.Args.Select(arg => Numeric(arg, call.Name)).ToArray();
            if (function.NeedsSeries && kinds[0] != FormulaKind.Series) throw Fail($"{call.Name} needs the samples of a channel, not one value");
            if (function.TakesLevels)
                foreach (var level in kinds[1..]) Single(level, $"a {call.Name} limit");
            return function.KeepsSeries ? kinds[0] : FormulaKind.Number;
        }

        private FormulaKind Numeric(FormulaExpr expr, string user)
        {
            var kind = KindOf(expr);
            return kind != FormulaKind.Condition ? kind
                : throw Fail($"{user} needs a number, not a condition; use if(condition, a, b) to choose a number");
        }

        private FormulaKind Condition(FormulaExpr left, string op, FormulaExpr right)
        {
            RequireCondition(left, $"'{op}'");
            RequireCondition(right, $"'{op}'");
            return FormulaKind.Condition;
        }

        private void RequireCondition(FormulaExpr expr, string user)
        {
            if (KindOf(expr) != FormulaKind.Condition) throw Fail($"{user} needs a condition such as max(VDC) < 3.4, not a number");
        }

        private FormulaKind Comparison(BinaryExpr comparison)
        {
            Single(Numeric(comparison.Left, $"'{comparison.Op}'"), $"each side of '{comparison.Op}'");
            Single(Numeric(comparison.Right, $"'{comparison.Op}'"), $"each side of '{comparison.Op}'");
            return FormulaKind.Condition;
        }

        private static FormulaKind Widest(FormulaKind left, FormulaKind right)
            => left == FormulaKind.Series || right == FormulaKind.Series ? FormulaKind.Series : FormulaKind.Number;
    }

    private static FormulaException Fail(string message) => new(FormulaStage.Evaluate, message);
}
