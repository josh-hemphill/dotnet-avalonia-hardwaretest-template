namespace HardwareTest.FormulaEngine;

/// A value inside a running formula: one number, a channel's samples, or true/false.
internal readonly struct FormulaOperand
{
    private readonly bool _isSeries;
    private readonly bool _isTrue;

    private FormulaOperand(IReadOnlyList<double> values, bool isSeries, bool isCondition, bool isTrue)
        => (Values, _isSeries, IsCondition, _isTrue) = (values, isSeries, isCondition, isTrue);

    public IReadOnlyList<double> Values { get; }
    public bool IsCondition { get; }
    public bool IsTrue => IsCondition ? _isTrue : throw Fail("a condition was expected");

    public static FormulaOperand One(double value) => new([value], false, false, false);
    public static FormulaOperand Series(IReadOnlyList<double> values) => new(values, true, false, false);
    public static FormulaOperand Condition(bool isTrue) => new([], false, true, isTrue);

    /// FormulaChecker already refuses a series here. One sample never stands in for a channel.
    public double Single(string use) => _isSeries ? throw Fail(FormulaChecker.WholeSeries(use)) : Values[0];

    public FormulaOperand Map(Func<double, double> map) => new([.. Values.Select(map)], _isSeries, false, false);

    /// A number applies to every sample. Two series pair by position and must have the same length.
    public FormulaOperand Zip(string op, FormulaOperand right, Func<double, double, double> combine)
    {
        if (!right._isSeries)
        {
            var value = right.Values[0];
            return Map(sample => combine(sample, value));
        }

        if (!_isSeries)
        {
            var value = Values[0];
            return right.Map(sample => combine(value, sample));
        }

        return Values.Count == right.Values.Count
            ? Series([.. Values.Zip(right.Values, combine)])
            : throw Fail($"'{op}' length mismatch ({Values.Count} vs {right.Values.Count} samples); record both channels together, or reduce one to a single value such as mean(channel)");
    }

    private static FormulaException Fail(string message) => new(FormulaStage.Evaluate, message);
}
