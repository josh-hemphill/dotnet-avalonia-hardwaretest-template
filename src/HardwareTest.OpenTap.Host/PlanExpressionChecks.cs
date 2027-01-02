using System.Collections;
using System.Xml;
using System.Xml.Linq;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

/// An OpenTAP expression replaces a stored setting while the plan runs. When it fails, or its package is
/// missing, OpenTAP keeps the stored value without a verdict, so a limit can pass on a stale number.
/// A plan loaded without the package no longer contains its expressions, so these checks also read the plan file.
public static class PlanExpressionChecks
{
    private const string ListName = "OpenTap.Expressions";
    private const string ReferenceStep = "OpenTap.Plugins.BasicSteps.TestPlanReference";
    private static readonly string[] LimitWords = ["Limit", "Threshold", "Tolerance", "MaximumError"];
    private static readonly string[] DecisionSettings = ["FailWhenOutOfBand", "SeriesCompliance", "Formula", "MaxAgeHours", "RefuseOtherPublishers"];

    /// The program decides whether an expression may switch a step on or off: some programs choose their checks that way, in others it could skip one.
    internal static bool IsKnownRule(string? expressionOnEnabled) => MayEnable(expressionOnEnabled) || Is(expressionOnEnabled, "block");

    /// A rule that is not known counts as "block".
    private static bool MayEnable(string? expressionOnEnabled) => string.IsNullOrWhiteSpace(expressionOnEnabled) || Is(expressionOnEnabled, "warn");

    private static bool Is(string? rule, string known) => string.Equals(rule?.Trim(), known, StringComparison.OrdinalIgnoreCase);

    /// False for a file that is not XML: OpenTAP cannot load it, so it has no expressions to lose.
    public static bool UsesExpressions(string planPath)
    {
        using var planFile = File.OpenRead(planPath);
        try { return Written(XDocument.Load(planFile)).Any(); }
        catch (XmlException) { return false; }
    }

    /// A missing package is only a warning while authoring, where the plan does not run.
    internal static void Analyze(Stream planFile, TestPlan loaded, ProgramSidecar? program, bool executing, List<PlanContractFinding> findings)
    {
        var paths = OpenTapStepTree.CapturePaths(loaded);
        var steps = OpenTapStepTree.Flatten(loaded).ToArray();
        var calculated = steps.Prepend<ITestStepParent>(loaded).SelectMany(Calculated).ToHashSet();
        var written = WrittenFor(planFile, loaded).ToList();
        foreach (var reference in steps.Where(step => step.GetType().FullName == ReferenceStep && step.ChildTestSteps.Count > 0))
        {
            using var referenced = File.OpenRead((string)TypeData.GetTypeData(reference).GetMember("Path")!.GetValue(reference)!);
            written.AddRange(WrittenFor(referenced, reference));
        }

        // The package decides how it writes its expressions, so one that is only in the loaded plan counts too.
        foreach (var (owner, member) in written.Union(calculated))
        {
            var id = (owner as ITestStep)?.Id;
            var fed = SettingsFedBy(TypeData.GetTypeData(owner).GetMember(member));
            var path = id is null ? null : paths.GetValueOrDefault(id.Value.ToString());
            var target = new PlanContractTarget(CompiledStepId: id, Section: "Configure");
            if (fed.Prepend(member).FirstOrDefault(DecidesVerdict) is { } limit)
            {
                findings.Add(new(PlanContractSeverity.Error, PlanContractValidator.Codes.ExpressionOnLimit,
                    $"'{limit}' decides pass or fail but is set by an OpenTAP expression{(limit == member ? "" : $" on '{member}'")}. If the expression fails, the run silently uses the old value. Enter a fixed limit, or use a Formula Check step.",
                    path)
                { Target = target });
            }
            else if (fed.Prepend(member).Contains(nameof(ITestStep.Enabled), StringComparer.OrdinalIgnoreCase))
            {
                var allowed = MayEnable(program?.ExpressionOnEnabled);
                findings.Add(new(allowed ? PlanContractSeverity.Warning : PlanContractSeverity.Error, PlanContractValidator.Codes.ExpressionOnEnabled,
                    $"'Enabled' is set by an OpenTAP expression{(Is(member, "Enabled") ? "" : $" on '{member}'")}, which can skip a check. If the expression fails, the run silently uses the old value. "
                    + (allowed ? "To refuse this, set expressionOnEnabled to block in the program's .program.json file." : "This program does not allow it (expressionOnEnabled). Remove the expression."),
                    path)
                { Target = target });
            }
            else
            {
                findings.Add(new(PlanContractSeverity.Warning, PlanContractValidator.Codes.ExpressionOnSetting,
                    $"'{member}' is set by an OpenTAP expression. If the expression fails, the run silently uses the old value. Use a Formula Check step for anything that affects pass or fail.",
                    path)
                { Target = target });
            }
        }

        if (written.Any(expression => !calculated.Contains(expression)))
        {
            findings.Add(new(executing ? PlanContractSeverity.Error : PlanContractSeverity.Warning, PlanContractValidator.Codes.ExpressionsNotLoaded,
                "The plan contains OpenTAP expressions, but the Expressions package is not loaded here, so every expression would be ignored. Install the package or remove the expressions."));
        }
    }

    internal static bool DecidesVerdict(string setting)
        => LimitWords.Any(word => setting.Contains(word, StringComparison.OrdinalIgnoreCase))
            || DecisionSettings.Contains(setting, StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<(XElement Owner, string Member)> Written(XDocument planFile)
        => from list in planFile.Descendants()
           where list.Name.LocalName == ListName && list.Parent is not null
           from item in list.Elements()
           let member = item.Elements().FirstOrDefault(value => value.Name.LocalName == "Member")?.Value
           where !string.IsNullOrWhiteSpace(member)
           select (list.Parent!, member);

    /// Expressions outside a step belong to the plan itself, or to the step that refers to that plan.
    private static IEnumerable<Expression> WrittenFor(Stream planFile, ITestStepParent root)
    {
        var plan = XDocument.Load(planFile);
        var steps = LoadedSteps(plan.Root!, root).ToDictionary(step => step.Written, ITestStepParent (step) => step.Loaded);
        return Written(plan).Select(item => new Expression(steps.GetValueOrDefault(item.Owner, root), item.Member));
    }

    /// The loaded step for each step in the file. Their order tells which one it is: OpenTAP loads all steps of a plan or none, and gives
    /// a step of a referenced plan a new ID when the plan already has a step with that ID.
    private static IEnumerable<(XElement Written, ITestStep Loaded)> LoadedSteps(XElement writtenParent, ITestStepParent loadedParent)
    {
        var written = writtenParent.Elements().Where(list => list.Name.LocalName is "Steps" or "ChildTestSteps")
            .Elements().Where(step => step.Name.LocalName == "TestStep");
        return written.Zip(loadedParent.ChildTestSteps).SelectMany(step => LoadedSteps(step.First, step.Second).Prepend(step));
    }

    /// The package adds this setting to a step or plan that has expressions. It lists the ones OpenTAP will calculate.
    private static IEnumerable<Expression> Calculated(ITestStepParent owner)
        => TypeData.GetTypeData(owner).GetMember(ListName)?.GetValue(owner) is IEnumerable list
            ? list.Cast<object>().Select(item => new Expression(owner, (string)TypeData.GetTypeData(item).GetMember("Member")!.GetValue(item)!))
            : [];

    /// Every step setting that gets its value from this parameter of a group, a plan or a referenced plan.
    private static IEnumerable<string> SettingsFedBy(IMemberData? parameter)
        => parameter is IParameterMemberData { ParameterizedMembers: var targets }
            ? targets.SelectMany(target => SettingsFedBy(target.Member).Prepend(target.Member.Name))
            : [];

    private readonly record struct Expression(ITestStepParent Owner, string Member);
}
