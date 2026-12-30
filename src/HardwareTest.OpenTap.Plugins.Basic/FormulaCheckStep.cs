using System.ComponentModel;
using System.Globalization;
using System.Xml.Serialization;
using HardwareTest.FormulaEngine;
using OpenTap;

namespace HardwareTest.OpenTap.Plugins.Basic;

[Display("Formula Check", Groups: ["HardwareTest", "Analyze"],
    Description: "Calculate one value from earlier Sample channels and pass or fail it. A condition passes when true; a number passes within its inclusive limits.")]
public sealed class FormulaCheckStep : RuntimeAwareTestStep
{
    private readonly SampleTableCapture _capture = new();

    public FormulaCheckStep()
        => Rules.Add(() => Issue() is null, () => Issue() ?? string.Empty, nameof(Formula), nameof(LimitLow), nameof(LimitHigh));

    [Display("Formula", Order: 1, Description: "Example: max(VDC) - min(VDC). Name a value on its own line, such as 'peak = max(VDC)'; the last line is the result.")]
    [Layout(LayoutMode.Normal, 4)]
    public string Formula { get; set; } = string.Empty;

    [Display("Channel", Order: 2, Description: "Name of the published result.")]
    public string Channel { get; set; } = string.Empty;

    [Display("Unit", Order: 3)]
    public string Unit { get; set; } = string.Empty;

    [Display("Limit low", Order: 4, Description: "Inclusive lower limit for a number. Leave empty for a condition.")]
    public double? LimitLow { get; set; }

    [Display("Limit high", Order: 5, Description: "Inclusive upper limit for a number. Leave empty for a condition.")]
    public double? LimitHigh { get; set; }

    [Browsable(false)]
    [XmlIgnore]
    [AnnotationIgnore]
    public IResultSink SampleCapture => _capture;

    public override void Run()
    {
        WaitIfPaused();
        PlanRun?.WaitForResults();
        try
        {
            var ast = FormulaSyntax.Parse(Formula);
            if ((FormulaCriterion.Issue(ast, LimitLow, LimitHigh) ?? ast.HiddenChannelIssue(name => _capture.HasChannel(name, StepRun, this))) is { } issue)
                throw new InvalidOperationException(issue);
            var result = FormulaCalculator.Evaluate(ast,
                ast.Channels.ToDictionary(channel => channel, channel => _capture.SeriesFor(channel, StepRun, this), StringComparer.OrdinalIgnoreCase));
            // A condition is published as 1 or 0 with a lower limit of 1, so reports show the same decision.
            Results.Publish("Scalar", ["Name", "Value", "Unit", "LimitLow", "LimitHigh"],
                string.IsNullOrWhiteSpace(Channel) ? Name : Channel,
                result.Value,
                result.IsCondition ? string.Empty : Unit ?? string.Empty,
                result.IsCondition ? 1 : LimitLow ?? double.NaN,
                LimitHigh ?? double.NaN);
            var passed = FormulaCriterion.Passes(result, LimitLow, LimitHigh);
            Log.Info("{0} = {1}", Formula, result.Describe());
            var name = string.IsNullOrWhiteSpace(Channel) ? Name : Channel;
            if (!passed && result.IsCondition) Log.Error("{0} is false.", name);
            else if (!passed) Log.Error("{0}", string.Create(CultureInfo.InvariantCulture, $"{name} = {result.Value} is outside its limits [{LimitLow} … {LimitHigh}]."));
            UpgradeVerdict(passed ? Verdict.Pass : Verdict.Fail);
        }
        catch (InvalidOperationException ex)
        {
            Log.Error("FORMULA_CHECK: {0}.", ex.Message);
            UpgradeVerdict(Verdict.Fail);
        }
    }

    /// Null when the formula and limits form a complete check; otherwise what is wrong.
    public string? Issue()
    {
        try
        {
            return FormulaCriterion.Issue(FormulaSyntax.Parse(Formula), LimitLow, LimitHigh);
        }
        catch (FormulaException ex)
        {
            return ex.Message;
        }
    }
}
