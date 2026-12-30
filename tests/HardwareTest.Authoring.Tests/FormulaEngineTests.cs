using System.Globalization;
using HardwareTest.FormulaEngine;
using Xunit;

namespace HardwareTest.Authoring.Tests;

/// Language rules shared by the editor, the preview and the bench.
public sealed class FormulaEngineTests
{
    private static readonly Dictionary<string, FormulaSeries> Channels = new()
    {
        ["V"] = new([1, 2, 4, 3], [0, 10, 20, 40]),
        ["I"] = new([2, 2, 2, 2], [0, 10, 20, 40]),
        ["rail.one"] = new([5], [0]),
        ["short"] = new([1, 2], [0, 1]),
        ["untimed"] = new([0, 1, 2], [double.NaN, double.NaN, double.NaN]),
        ["broken"] = new([1, double.NaN, 2], [0, 1, 2]),
        ["empty"] = new([], []),
    };

    private static FormulaResult Run(string source) => FormulaCalculator.Evaluate(FormulaSyntax.Parse(source), Channels);

    [Theory]
    [InlineData("max(V) - min(V)", 3)]
    [InlineData("mean(V .* I)", 5)]
    [InlineData("std(V)", 1.2909944487358056)]
    [InlineData("median(V)", 2.5)]
    [InlineData("sum(V) / length(V)", 2.5)]
    [InlineData("max(abs(diff(V)))", 2)]
    [InlineData("max(mean(V), 2, 9)", 9)]
    [InlineData("inband_pct(V, 2, 3)", 50)]
    [InlineData("-2^2 + 0 * max(V)", -4)]
    [InlineData("max(rail.one) * 2", 10)]
    public void Numbers_have_one_exact_value(string source, double expected)
        => Assert.Equal(new FormulaResult(expected, false), Run(source));

    [Theory]
    [InlineData("max(V) < 4.5", true)]
    [InlineData("max(V) < 4", false)]
    [InlineData("max(V) <= 4", true)]
    [InlineData("min(V) >= 1 && max(V) <= 4", true)]
    [InlineData("min(V) > 1 || max(V) > 3", true)]
    [InlineData("min(V) > 1 || max(V) > 5", false)]
    [InlineData("length(V) == 4", true)]
    [InlineData("length(V) != 4", false)]
    // and binds tighter than or; arithmetic binds tighter than comparison.
    [InlineData("max(V) < 5 || 1 < 2 && 2 < 1", true)]
    [InlineData("max(V) - 1 < 2 + 2", true)]
    [InlineData("if(mean(V) > 2, max(V) < 5, max(V) < 3)", true)]
    public void Conditions_are_true_or_false(string source, bool expected)
        => Assert.Equal(new FormulaResult(expected ? 1 : 0, true), Run(source));

    [Fact]
    public void Named_values_read_top_to_bottom_and_brackets_may_span_lines()
    {
        const string source = """
            peak = max(V)
            Low = min(V); ripple = peak - low

            if(ripple < 5,
               100 * ripple / mean(V),
               0)
            """;
        Assert.Equal(120, Run(source).Value);
        Assert.Equal(120, Run(source.ReplaceLineEndings("\r\n")).Value);
        var ast = FormulaSyntax.Parse(source);
        Assert.Equal(["V"], ast.Channels);
        Assert.Equal(["peak", "Low", "ripple"], ast.Definitions.Select(definition => definition.Name));
    }

    [Theory]
    [InlineData("peak = max(V)\npeak = 3\npeak", "already defined")]
    [InlineData("peak = max(V)\nPEAK = 3\npeak", "already defined")]
    [InlineData("a = b\nb = 2\na", "used before it is defined")]
    [InlineData("a = a + 1\na", "used before it is defined")]
    [InlineData("mean = 2\nmean", "is a function name")]
    [InlineData("If = 2\nIf", "is a function name")]
    [InlineData("max(V)\nmin(V)", "line 1 must name a value")]
    [InlineData("peak = max(V)", "the last line must be the result")]
    [InlineData("a.b = 1\na.b", "line 1 must name a value")]
    [InlineData("a = \nmax(V)", "expected an expression")]
    [InlineData("max(V) = 4", "use == to compare")]
    [InlineData("if(max(V) = 4, 1, 2)", "use == to compare")]
    [InlineData("1 < max(V) < 3", "invalid syntax")]
    [InlineData("max(V) <", "invalid syntax")]
    [InlineData("max(V) & min(V)", "invalid syntax")]
    [InlineData("max(V) < 3 &&\nmin(V) > 2", "line 1 must name a value")]
    [InlineData("a = 1\r\n\r\n\r\nmax(V)\r\na", "line 4 must name a value")]
    [InlineData("a = max(\nV)\nb\na", "line 3 must name a value")]
    [InlineData("a = 1; max(V)\na", "line 1 must name a value")]
    [InlineData("max(V)\f+ 1", "position 6")]
    [InlineData("a = 1\u0085max(V) + a", "position 5")]
    [InlineData("Mean(V)", "unknown function 'Mean'")]
    [InlineData("fft(V)", "unknown function 'fft'")]
    [InlineData("max(V) # note", "invalid syntax")]
    [InlineData("peak = max(V\npeak < 5", "the bracket at position 10 is not closed")]
    [InlineData("max(V) + min(V", "the bracket at position 12 is not closed")]
    [InlineData("0,5 * max(V)", "invalid syntax")]
    [InlineData(" ; \n", "formula is empty")]
    public void Unclear_text_is_refused(string source, string reason)
    {
        var error = Assert.Throws<FormulaException>(() => FormulaSyntax.Parse(source));
        Assert.Equal(FormulaStage.Parse, error.Stage);
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Error_position_refers_to_the_text_as_written()
    {
        var error = Assert.Throws<FormulaException>(() => FormulaSyntax.Parse("a = 1\nb = 2 +\na"));
        Assert.Contains("position 13", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    // A series never becomes one value by taking its last sample.
    [InlineData("V", "one value, not a whole series")]
    [InlineData("V * 2", "one value, not a whole series")]
    [InlineData("V < 5", "one value, not a whole series")]
    [InlineData("if(max(V) > 1, V, 0)", "one value, not a whole series")]
    [InlineData("inband_pct(V, V, 3)", "one value, not a whole series")]
    // The same holds for a channel with one sample, so a formula never works by luck.
    [InlineData("rail.one", "one value, not a whole series")]
    [InlineData("rail.one < 5", "one value, not a whole series")]
    [InlineData("if(1 < 2, 1, V)", "one value, not a whole series")]
    // A formula that reads nothing says nothing about the unit under test.
    [InlineData("1 < 2", "must read at least one channel")]
    [InlineData("a = 2\na + 2", "must read at least one channel")]
    [InlineData("max(V + short)", "length mismatch (4 vs 2 samples)")]
    [InlineData("max(V - rail.one)", "length mismatch (4 vs 1 samples)")]
    // Every ignored extra argument was once a silently wrong answer.
    [InlineData("mean(V, I)", "mean(x) was given 2 arguments")]
    [InlineData("mean()", "mean(x) was given 0 arguments")]
    [InlineData("rise_time(V, 1)", "was given 2 arguments")]
    [InlineData("if(max(V) > 1, 2)", "was given 2 arguments")]
    // Numbers and conditions do not stand in for each other.
    [InlineData("max(V) && 1 < 2", "needs a condition")]
    [InlineData("if(max(V), 1, 2)", "needs a condition")]
    [InlineData("(max(V) < 5) + 1", "needs a number, not a condition")]
    [InlineData("max(max(V) < 5)", "needs a number, not a condition")]
    [InlineData("(1 < 2) == (3 < 4)", "needs a number, not a condition")]
    [InlineData("if(1 < 2, 1, 2 < 3)", "both answers of if")]
    [InlineData("[1 2]", "filter coefficients")]
    [InlineData("mean(filter([1],[1],V))", "run as their own step; give the filter a formula of its own")]
    // Missing and non-finite values never reach a comparison.
    [InlineData("mean(missing)", "missing series 'missing'")]
    [InlineData("mean(empty)", "missing series 'empty'")]
    [InlineData("if(1 < 2, 1, max(missing))", "missing series 'missing'")]
    [InlineData("1 < 2 || max(missing) > 1", "missing series 'missing'")]
    [InlineData("max(broken) != 9", "'broken' contains a value that is not a finite number")]
    [InlineData("1 / (min(V) - 1) != 0", "'/' did not give a finite number")]
    [InlineData("bad = 1 / 0\nmax(V)", "'/' did not give a finite number")]
    [InlineData("sqrt(-max(V)) < 5", "sqrt did not give a finite number")]
    [InlineData("1e999 > max(V)", "a number is too large")]
    [InlineData("10 ^ (100 * max(V))", "'^' did not give a finite number")]
    [InlineData("std(rail.one)", "standard deviation needs at least 2 samples")]
    [InlineData("max(diff(rail.one))", "diff needs at least 2 samples")]
    [InlineData("diff(max(V))", "diff needs the samples of a channel, not one value")]
    [InlineData("peak = max(V)\nstd(peak)", "std needs the samples of a channel, not one value")]
    [InlineData("inband_pct(V, 3, 2)", "lo at or below hi")]
    public void Results_that_cannot_be_trusted_are_refused(string source, string reason)
    {
        var error = Assert.Throws<FormulaException>(() => Run(source));
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("if(min(V) > 0, sum(V) / min(V), 0)", 10)]
    [InlineData("if(min(V) < 0, 1 / 0, 7)", 7)]
    [InlineData("if(max(V) < 5 || 1 / 0 > 1, 7, 8)", 7)]
    [InlineData("if(max(V) < 1 && 1 / 0 > 1, 7, 8)", 8)]
    public void Only_the_chosen_answer_is_calculated(string source, double expected) => Assert.Equal(expected, Run(source).Value);

    [Fact]
    public void Rise_time_is_elapsed_milliseconds_between_interpolated_crossings()
    {
        // V rises 1, 2, 4 at 0, 10 and 20 ms: it crosses 1.5 at 5 ms and 3 at 15 ms.
        Assert.Equal(10, Run("rise_time(V, 1.5, 3)").Value, 12);
        Assert.Equal(20, Run("rise_time(V, 1.0000001, 4)").Value, 5);
    }

    [Fact]
    public void Rise_time_uses_the_recorded_clock_when_samples_are_not_evenly_spaced()
    {
        // By hand: lo 2 is halfway through the 3 ms step from t=7 (1 V) to t=10 (3 V), so 8.5 ms;
        // hi 9 is three quarters through the 100 ms step from t=10 (3 V) to t=110 (11 V), so 85 ms.
        var channels = new Dictionary<string, FormulaSeries> { ["V"] = new([0, 1, 3, 11, 2, 12], [5, 7, 10, 110, 111, 112]) };
        Assert.Equal(76.5, FormulaCalculator.Evaluate(FormulaSyntax.Parse("rise_time(V, 2, 9)"), channels).Value, 9);
    }

    [Theory]
    [InlineData("rise_time(V, 1, 3)", "already starts at or above 1")]
    [InlineData("rise_time(V, 2, 9)", "never reaches 9")]
    [InlineData("rise_time(V, 3, 2)", "lo below hi")]
    [InlineData("rise_time(untimed, 0.5, 1)", "increasing elapsed-time clock")]
    [InlineData("rise_time(V * 2, 1.5, 3)", "needs a channel name first")]
    [InlineData("v2 = V * 2\nrise_time(v2, 1.5, 3)", "needs a channel name first")]
    public void Rise_time_refuses_a_rise_it_did_not_see(string source, string reason)
        => Assert.Contains(reason, Assert.Throws<FormulaException>(() => Run(source)).Message, StringComparison.Ordinal);

    [Fact]
    public void Rise_time_refuses_a_clock_that_goes_backwards()
    {
        var channels = new Dictionary<string, FormulaSeries> { ["V"] = new([0, 1, 2], [0, 5, 4]) };
        _ = Assert.Throws<FormulaException>(() => FormulaCalculator.Evaluate(FormulaSyntax.Parse("rise_time(V, 0.5, 2)"), channels));
    }

    [Theory]
    // By hand: 2 is reached at the third sample and 9 at the fourth. Time does not matter.
    [InlineData("rise_samples(V, 2, 9)", 1)]
    [InlineData("rise_samples(V, 1, 12)", 4)]
    // A level counts from the sample that is exactly on it.
    [InlineData("rise_samples(V, 1, 3)", 1)]
    // One step crosses both levels.
    [InlineData("rise_samples(V, 4, 11)", 0)]
    // It needs no clock, so it also reads a calculated series.
    [InlineData("rise_samples(-V + 0 * V + 2 * V, 2, 9)", 1)]
    [InlineData("v2 = V * 2\nrise_samples(v2, 4, 18)", 1)]
    [InlineData("rise_samples(untimed, 2, 9)", 1)]
    public void Rise_samples_counts_whole_samples_between_the_levels(string source, double expected)
    {
        double[] rise = [0, 1, 3, 11, 2, 12];
        var channels = new Dictionary<string, FormulaSeries> { ["V"] = new(rise, [5, 7, 10, 110, 111, 112]), ["untimed"] = new(rise, []) };
        Assert.Equal(expected, FormulaCalculator.Evaluate(FormulaSyntax.Parse(source), channels).Value);
    }

    [Theory]
    [InlineData("rise_samples(V, 1, 3)", "rise_samples: the signal already starts at or above 1")]
    [InlineData("rise_samples(V, 2, 9)", "rise_samples: the signal never reaches 9")]
    [InlineData("rise_samples(V, 3, 2)", "rise_samples needs lo below hi")]
    [InlineData("rise_samples(V, 2, 2)", "rise_samples needs lo below hi")]
    [InlineData("rise_samples(max(V), 1, 3)", "needs the samples of a channel")]
    [InlineData("rise_samples(V, V, 3)", "one value, not a whole series")]
    public void Rise_samples_refuses_a_rise_it_did_not_see(string source, string reason)
        => Assert.Contains(reason, Assert.Throws<FormulaException>(() => Run(source)).Message, StringComparison.Ordinal);

    [Fact]
    public void Every_function_accepts_the_arguments_its_help_shows()
    {
        foreach (var function in FormulaFunctions.All.Where(function => function.Name is not ("filter" or "filtfilt")))
        {
            var call = function.Signature.Split(" or ")[0].Replace("(channel, lo, hi)", "(V, 1.5, 3)").Replace("(x, lo, hi)", "(V, 1.5, 3)")
                .Replace("(x)", "(V)").Replace("(condition, a, b)", "(max(V) < 5, 3, 4)");
            var ast = FormulaSyntax.Parse(function.Name is "abs" or "sqrt" or "diff" ? $"max({call})" : call);
            Assert.True(double.IsFinite(FormulaCalculator.Evaluate(ast, Channels).Value), call);
        }
    }

    [Fact]
    public void Decimal_point_does_not_follow_the_station_language()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal(1.5, Run("0.5 * (max(V) - 1)").Value);
            Assert.Equal("1.5", Run("0.5 * (max(V) - 1)").Describe());
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    [Theory]
    [InlineData("(", ")")]
    [InlineData("-", "")]
    [InlineData("1+", "")]
    [InlineData("1^", "")]
    [InlineData("abs(", ")")]
    [InlineData("-(", ")")]
    [InlineData("abs(1^-1^", ")")]
    [InlineData("if(1<2&&1<2,-1+", ",1)")]
    public void Extreme_text_is_refused_or_calculated_without_exhausting_a_worker_stack(string open, string close)
    {
        foreach (var repeat in new[] { FormulaSyntax.MaxNesting, FormulaSyntax.MaxLineOperators, (FormulaSyntax.MaxLength - 1) / (open.Length + close.Length), FormulaSyntax.MaxLength })
        {
            Exception? failure = null;
            // A missing closing bracket takes a different path through the parser than a complete formula.
            var opened = string.Concat(Enumerable.Repeat(open, repeat)) + "1";
            var source = opened + string.Concat(Enumerable.Repeat(close, repeat));
            var worker = new Thread(() =>
            {
                try
                {
                    if (close.Length > 0) _ = Assert.Throws<FormulaException>(() => Run(opened));
                    Assert.True(double.IsFinite(Run(source).Value));
                }
                catch (Exception ex) { failure = ex; }
            }, 512 * 1024);
            worker.IsBackground = true;
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(20)), $"{open} x{repeat} did not finish");
            Assert.True(failure is null or FormulaException, failure?.ToString());
        }
    }

    [Fact]
    public void Long_formulas_split_across_named_lines()
    {
        var terms = string.Concat(Enumerable.Repeat("+1", FormulaSyntax.MaxLineOperators));
        Assert.Equal(204, Run($"a = max(V){terms}\nb = a{terms}\nb").Value);
        Assert.Contains("name part of it on its own line", Assert.Throws<FormulaException>(() => Run($"max(V){terms}+1")).Message, StringComparison.Ordinal);
        // Signs of filter coefficients are part of numbers, not operators.
        _ = FormulaSyntax.Parse($"filter([{string.Concat(Enumerable.Repeat("-1 ", 150))}],[1],V)");
    }

    [Fact]
    public void Constant_readings_average_to_exactly_that_reading()
    {
        // Adding ten readings of 1.2 and dividing by ten gives 1.1999999999999997, which would fail a limit of 1.2.
        foreach (var reading in new[] { 1.2, 3.3, 0.1, -4.7, double.MaxValue })
        {
            for (var count = 1; count < 70; count++)
                Assert.Equal(reading, SeriesStatistics.Mean(Enumerable.Repeat(reading, count).ToArray()));
        }
    }

    [Theory]
    [InlineData(2, new double[] { 1, 0, 5 })]
    [InlineData(0.2, new[] { 0.1, 0.2, 0.3 })]
    [InlineData(0.4, new[] { 0.1, 0.1, 1.0 })]
    [InlineData(1.0 / 3, new[] { 1e16, 1, -1e16 })]
    [InlineData(double.MaxValue / 2, new[] { double.MaxValue, double.MaxValue, -double.MaxValue, double.MaxValue })]
    public void A_mean_is_rounded_only_once(double expected, double[] readings)
        => Assert.Equal(expected, SeriesStatistics.Mean(readings));

    [Fact]
    public void Statistics_use_sample_deviation_and_expose_invalid_samples()
    {
        Assert.Equal(Math.Sqrt(2), SeriesStatistics.StandardDeviation([1, 3]), 15);
        Assert.Equal(0, SeriesStatistics.StandardDeviation([1.2, 1.2, 1.2]));
        Assert.Equal(Math.Sqrt(12.5), SeriesStatistics.RootMeanSquare([3, 4]), 15);
        foreach (var value in new[] { double.Epsilon, -double.Epsilon, 0.1 })
            Assert.Equal(value, SeriesStatistics.Median([value, value]));
        foreach (var invalid in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            Assert.True(double.IsNaN(SeriesStatistics.Mean([1, invalid])));
            Assert.True(double.IsNaN(SeriesStatistics.Median([1, invalid])));
        }

        // A reading that is not a number was once counted as inside the band.
        Assert.Equal(50, SeriesStatistics.InBandPercent([1, double.NaN], 0, 2));
        Assert.Equal(50, SeriesStatistics.InBandPercent([1, double.NaN], null, 2));
        Assert.True(HardwareTest.OpenTap.Plugins.Basic.SeriesComplianceModes.IsOutOfBand(double.NaN, 0, null));
        Assert.False(SeriesStatistics.IsInBand(double.PositiveInfinity, 0, null));
        Assert.False(SeriesStatistics.IsInBand(double.NegativeInfinity, null, 2));
        Assert.True(SeriesStatistics.IsInBand(double.NaN, null, null));
        Assert.False(HardwareTest.OpenTap.Plugins.Basic.SeriesComplianceModes.IsOutOfBand(2, 0, 2));
        _ = Assert.Throws<InvalidOperationException>(() => SeriesStatistics.Mean([]));
        _ = Assert.Throws<InvalidOperationException>(() => SeriesStatistics.StandardDeviation([1]));
    }

    [Theory]
    [InlineData("max(V)", null, null, "needs a lower or upper limit")]
    [InlineData("max(V)", 5d, 4d, "lower limit is above")]
    [InlineData("max(V)", double.NaN, null, "must be a finite number")]
    [InlineData("max(V)", null, double.PositiveInfinity, "must be a finite number")]
    [InlineData("max(V) < 5", 1d, null, "takes no limits")]
    [InlineData("V", 1d, null, "one value, not a whole series")]
    [InlineData("inband_pct(V, V, 3)", 1d, null, "one value, not a whole series")]
    [InlineData("1 < 2", null, null, "must read at least one channel")]
    [InlineData("filter([1],[1],V)", 1d, null, "run as their own step")]
    [InlineData("max(V)", 4d, null, null)]
    [InlineData("max(V)", null, 4d, null)]
    [InlineData("max(V) < 5", null, null, null)]
    public void A_check_needs_a_channel_and_a_way_to_fail(string source, double? low, double? high, string? reason)
    {
        var ast = FormulaSyntax.Parse(source);
        var issue = FormulaCriterion.Issue(ast, low, high);
        if (reason is null) { Assert.Null(issue); Assert.True(FormulaCriterion.Passes(Run(source), low, high)); }
        else { Assert.Contains(reason, issue, StringComparison.Ordinal); }
    }

    [Theory]
    [InlineData(2d, 4d, true)]
    [InlineData(4d, 4d, true)]
    [InlineData(4.0001, null, false)]
    [InlineData(null, 3.9999, false)]
    public void Limits_are_inclusive(double? low, double? high, bool passes)
        => Assert.Equal(passes, FormulaCriterion.Passes(Run("max(V)"), low, high));
}
