namespace HardwareTest.FormulaEngine;

public enum FormulaStage
{
    /// The text is not a formula.
    Parse,
    /// The formula cannot produce a trustworthy result.
    Evaluate,
}

/// Every refusal of a formula. There is no fallback value: a caller must not treat this as a result.
public sealed class FormulaException(FormulaStage stage, string message) : InvalidOperationException(message)
{
    public FormulaStage Stage { get; } = stage;
}
