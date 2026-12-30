using System.Globalization;

namespace HardwareTest.FormulaEngine;

/// Samples of one channel. ElapsedMs is the channel's own clock, or empty when it has none.
public sealed record FormulaSeries(IReadOnlyList<double> Values, IReadOnlyList<double> ElapsedMs);

/// A condition's Value is 1 when true and 0 when false.
public readonly record struct FormulaResult(double Value, bool IsCondition)
{
    public string Describe() => IsCondition ? (Value != 0 ? "true" : "false") : Value.ToString("G6", CultureInfo.InvariantCulture);
}

/// Runs a formula for the preview, recorded data and the bench. It returns one finite value or throws
/// FormulaException: a missing channel, a non-finite value and a leftover series are never turned into a result.
public static class FormulaCalculator
{
    public static FormulaResult Evaluate(FormulaAst ast, IReadOnlyDictionary<string, FormulaSeries> channels)
    {
        ArgumentNullException.ThrowIfNull(channels);
        var analysis = FormulaChecker.Check(ast);
        if (ast.ContainsFilter) throw Fail(FormulaCriterion.FilterIssue);
        if (analysis.Issue is { } issue) throw Fail(issue);
        var run = new Run();
        // Every channel must be present and finite, even in an answer that is not taken.
        foreach (var name in ast.Channels) run.Channels[name] = Require(name, channels);
        foreach (var definition in ast.Definitions) run.Names[definition.Name] = run.Eval(definition.Value);
        var result = run.Eval(ast.Root);
        return result.IsCondition ? new FormulaResult(result.IsTrue ? 1 : 0, true) : new FormulaResult(result.Single("the result"), false);
    }

    private static FormulaSeries Require(string name, IReadOnlyDictionary<string, FormulaSeries> channels)
    {
        if (!channels.TryGetValue(name, out var series))
            series = channels.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        if (series is null || series.Values.Count == 0) throw Fail($"missing series '{name}'");
        return series.Values.All(double.IsFinite) ? series : throw Fail($"channel '{name}' contains a value that is not a finite number");
    }

    private sealed class Run
    {
        public Dictionary<string, FormulaSeries> Channels { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, FormulaOperand> Names { get; } = new(StringComparer.OrdinalIgnoreCase);

        public FormulaOperand Eval(FormulaExpr expr)
        {
            var value = expr switch
            {
                NumberExpr number => FormulaOperand.One(number.Value),
                IdentExpr ident => Names.TryGetValue(ident.Name, out var named) ? named : FormulaOperand.Series(Channels[ident.Name].Values),
                UnaryExpr unary => Eval(unary.Operand).Map(operand => unary.Op == "-" ? -operand : operand),
                BinaryExpr { Op: "&&" } both => FormulaOperand.Condition(Eval(both.Left).IsTrue && Eval(both.Right).IsTrue),
                BinaryExpr { Op: "||" } either => FormulaOperand.Condition(Eval(either.Left).IsTrue || Eval(either.Right).IsTrue),
                BinaryExpr binary => Binary(binary.Op, Eval(binary.Left), Eval(binary.Right)),
                CallExpr { Name: "if" } choice => Eval(choice.Args[0]).IsTrue ? Eval(choice.Args[1]) : Eval(choice.Args[2]),
                CallExpr { Name: "rise_time" } rise => FormulaOperand.One(RiseTime(((IdentExpr)rise.Args[0]).Name, Eval(rise.Args[1]), Eval(rise.Args[2]))),
                CallExpr call => Call(call),
                _ => throw Fail($"unsupported expression '{expr.GetType().Name}'"),
            };
            return value.IsCondition || value.Values.All(double.IsFinite) ? value
                : throw Fail($"{Describe(expr)} did not give a finite number");
        }

        private FormulaOperand Call(CallExpr call)
        {
            _ = FormulaFunctions.TryGet(call.Name, out var function);
            try { return function.Apply!([.. call.Args.Select(Eval)]); }
            catch (InvalidOperationException ex) when (ex is not FormulaException) { throw Fail($"{call.Name}: {ex.Message}"); }
        }

        private double RiseTime(string channel, FormulaOperand low, FormulaOperand high)
        {
            var (lo, hi) = (low.Single("the rise_time lower level"), high.Single("the rise_time upper level"));
            if (lo >= hi) throw Fail("rise_time needs lo below hi");
            var (values, clock) = Channels[channel];
            if (clock.Count != values.Count || clock.Any(time => !double.IsFinite(time))
                || clock.Zip(clock.Skip(1)).Any(pair => pair.Second <= pair.First))
                throw Fail($"rise_time needs an increasing elapsed-time clock on channel '{channel}'");
            if (values[0] >= lo) throw Fail($"rise_time: channel '{channel}' already starts at or above {Number(lo)}, so the rise was not captured");
            var (from, to) = (FirstAt(lo), FirstAt(hi));
            // Interpolating keeps a fast edge from being reported as zero. Adding only the parts between the crossings keeps
            // a very large clock, or a long wait before the edge, from rounding a short rise away.
            return from == to ? Milliseconds(to, lo, hi)
                : Milliseconds(from, lo, values[from]) + (clock[to - 1] - clock[from]) + Milliseconds(to, values[to - 1], hi);

            int FirstAt(double level)
            {
                for (var index = 1; index < values.Count; index++)
                    if (values[index] >= level) return index;
                throw Fail($"rise_time: channel '{channel}' never reaches {Number(level)}");
            }

            // The time from one level to another on the straight line that ends at this sample.
            double Milliseconds(int sample, double start, double end)
            {
                var (part, step, time) = (Span(start, end), Span(values[sample - 1], values[sample]), Span(clock[sample - 1], clock[sample]));
                return Math.ScaleB(part.Size / step.Size * time.Size, part.Exponent - step.Exponent + time.Exponent);
            }

            // The distance as a size between 1 and 2 and a power of two. A plain division could give infinity or zero, which would report a rise of zero.
            static (double Size, int Exponent) Span(double from, double to)
            {
                var (distance, halved) = (to - from, 0);
                if (!double.IsFinite(distance)) (distance, halved) = ((to / 2) - (from / 2), 1);
                if (distance == 0) return (0, 0);
                var exponent = Math.ILogB(distance);
                return (Math.ScaleB(distance, -exponent), exponent + halved);
            }
        }
    }

    private static FormulaOperand Binary(string op, FormulaOperand left, FormulaOperand right)
        => op switch
        {
            "<" => FormulaOperand.Condition(left.Single("each side of '<'") < right.Single("each side of '<'")),
            "<=" => FormulaOperand.Condition(left.Single("each side of '<='") <= right.Single("each side of '<='")),
            ">" => FormulaOperand.Condition(left.Single("each side of '>'") > right.Single("each side of '>'")),
            ">=" => FormulaOperand.Condition(left.Single("each side of '>='") >= right.Single("each side of '>='")),
            "==" => FormulaOperand.Condition(left.Single("each side of '=='") == right.Single("each side of '=='")),
            "!=" => FormulaOperand.Condition(left.Single("each side of '!='") != right.Single("each side of '!='")),
            "+" => left.Zip(op, right, static (a, b) => a + b),
            "-" => left.Zip(op, right, static (a, b) => a - b),
            "*" or ".*" => left.Zip(op, right, static (a, b) => a * b),
            "/" or "./" => left.Zip(op, right, static (a, b) => a / b),
            "^" or ".^" => left.Zip(op, right, Math.Pow),
            _ => throw Fail($"unknown operator '{op}'"),
        };

    private static string Describe(FormulaExpr expr)
        => expr switch
        {
            BinaryExpr binary => $"'{binary.Op}'",
            CallExpr call => call.Name,
            _ => "the formula",
        };

    private static string Number(double value) => value.ToString("G6", CultureInfo.InvariantCulture);

    private static FormulaException Fail(string message) => new(FormulaStage.Evaluate, message);
}
