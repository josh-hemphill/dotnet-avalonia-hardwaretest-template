using System.Globalization;

namespace HardwareTest.FormulaEngine;

/// One entry per function: the name, arguments and help an engineer sees, and the code that runs.
/// Add a function here and it reaches the editor, the preview and the bench together.
public sealed record FormulaFunction(string Name, string Signature, string Summary, int MinArguments, int MaxArguments)
{
    /// Whether a series argument gives a series back. Every other function reduces it to one value.
    internal bool KeepsSeries { get; init; }

    /// Whether one value is never enough for the first argument.
    internal bool NeedsSeries { get; init; }

    /// Whether the first argument must be a channel name, because the function reads that channel's clock.
    internal bool ReadsClock { get; init; }

    /// Whether every argument after the first must be one value, such as a level.
    internal bool TakesLevels { get; init; }

    /// Null for `if`, `rise_time` and filters, which need more than evaluated arguments.
    internal Func<IReadOnlyList<FormulaOperand>, FormulaOperand>? Apply { get; init; }
}

public static class FormulaFunctions
{
    public static IReadOnlyList<FormulaFunction> All { get; } =
    [
        new("mean", "mean(x)", "average", 1, 1) { Apply = args => One(SeriesStatistics.MeanOfPlainSum(args[0].Values)) },
        new("max", "max(x) or max(a, b)", "largest value", 1, int.MaxValue) { Apply = args => One(args.Max(arg => arg.Values.Max())) },
        new("min", "min(x) or min(a, b)", "smallest value", 1, int.MaxValue) { Apply = args => One(args.Min(arg => arg.Values.Min())) },
        new("std", "std(x)", "sample standard deviation (n - 1)", 1, 1) { NeedsSeries = true, Apply = args => One(SeriesStatistics.StandardDeviation(args[0].Values)) },
        new("median", "median(x)", "middle value", 1, 1) { Apply = args => One(SeriesStatistics.Median(args[0].Values)) },
        new("sum", "sum(x)", "total", 1, 1) { Apply = args => One(args[0].Values.Sum()) },
        new("length", "length(x)", "number of samples", 1, 1) { Apply = args => One(args[0].Values.Count) },
        new("inband_pct", "inband_pct(x, lo, hi)", "percent of samples from lo to hi, inclusive", 3, 3) { TakesLevels = true, Apply = InBandPercent },
        new("rise_time", "rise_time(channel, lo, hi)", "milliseconds from the first crossing of lo to the first crossing of hi", 3, 3) { ReadsClock = true, TakesLevels = true },
        new("rise_samples", "rise_samples(x, lo, hi)", "samples from the first at or above lo to the first at or above hi", 3, 3) { NeedsSeries = true, TakesLevels = true, Apply = RiseSamples },
        new("abs", "abs(x)", "size without sign", 1, 1) { KeepsSeries = true, Apply = args => args[0].Map(Math.Abs) },
        new("sqrt", "sqrt(x)", "square root", 1, 1) { KeepsSeries = true, Apply = args => args[0].Map(Math.Sqrt) },
        new("diff", "diff(x)", "change from each sample to the next", 1, 1) { KeepsSeries = true, NeedsSeries = true, Apply = Differences },
        new("if", "if(condition, a, b)", "a when the condition is true, otherwise b", 3, 3),
        new("filter", "filter(b, a, channel)", "causal IIR filter", 3, 3) { KeepsSeries = true },
        new("filtfilt", "filtfilt(b, a, channel)", "zero-phase IIR filter", 3, 3) { KeepsSeries = true },
    ];

    /// Names engineers may expect from MATLAB that are deliberately not available.
    public static IReadOnlyList<string> ReservedUnknown { get; } = ["fft", "tf", "plot", "eval"];

    private static readonly Dictionary<string, FormulaFunction> ByName = All.ToDictionary(function => function.Name, StringComparer.Ordinal);
    private static readonly HashSet<string> Reserved = new([.. All.Select(function => function.Name), .. ReservedUnknown], StringComparer.OrdinalIgnoreCase);

    public static bool TryGet(string name, out FormulaFunction function) => ByName.TryGetValue(name, out function!);

    public static bool IsReserved(string name) => Reserved.Contains(name);

    private static FormulaOperand One(double value) => FormulaOperand.One(value);

    private static FormulaOperand InBandPercent(IReadOnlyList<FormulaOperand> args)
    {
        var (low, high) = (args[1].Single("inband_pct lower limit"), args[2].Single("inband_pct upper limit"));
        if (low > high) throw new FormulaException(FormulaStage.Evaluate, "inband_pct needs lo at or below hi");
        return One(SeriesStatistics.InBandPercent(args[0].Values, low, high));
    }

    private static FormulaOperand RiseSamples(IReadOnlyList<FormulaOperand> args)
    {
        var (from, to) = Rise("rise_samples", "the signal", args[0].Values, args[1].Single("the rise_samples lower level"), args[2].Single("the rise_samples upper level"));
        return One(to - from);
    }

    /// The first sample that reaches each level. A signal that starts at or above the lower level hides when its rise began.
    internal static (int From, int To) Rise(string function, string signal, IReadOnlyList<double> values, double low, double high)
    {
        if (low >= high) throw new FormulaException(FormulaStage.Evaluate, $"{function} needs lo below hi");
        if (values[0] >= low) throw new FormulaException(FormulaStage.Evaluate, $"{function}: {signal} already starts at or above {Text(low)}, so the rise was not captured");
        return (FirstAt(low), FirstAt(high));

        int FirstAt(double level)
        {
            for (var index = 1; index < values.Count; index++)
                if (values[index] >= level) return index;
            throw new FormulaException(FormulaStage.Evaluate, $"{function}: {signal} never reaches {Text(level)}");
        }

        static string Text(double level)
        {
            return level.ToString("G6", CultureInfo.InvariantCulture);
        }
    }

    private static FormulaOperand Differences(IReadOnlyList<FormulaOperand> args)
    {
        var values = args[0].Values;
        if (values.Count < 2) throw new FormulaException(FormulaStage.Evaluate, "diff needs at least 2 samples");
        return FormulaOperand.Series([.. values.Skip(1).Select((value, index) => value - values[index])]);
    }
}
