using System.Collections.Immutable;
using HardwareTest.FormulaEngine;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;

namespace HardwareTest.Authoring;

public sealed partial class PlanCompiler
{
    private static void BindChannelProducers(TestPlan plan) => BindSequence(plan.ChildTestSteps);

    // Capture requires a preceding Sample publisher in the same actual execution scope.
    private static void BindSequence(IEnumerable<ITestStep> steps, bool bindProducer = true, string? onlyOutput = null, bool safeScope = true,
        IReadOnlyDictionary<string, string>? incompleteFields = null, IReadOnlyList<Guid>? scopeNodes = null,
        Action<double>? scalarExample = null, Guid? onlyNodeId = null)
    {
        // Immutable, so each step can keep what precedes it without a copy.
        var producers = ImmutableDictionary.Create<string, ImmutableList<ITestStep>>(StringComparer.OrdinalIgnoreCase);
        var validations = new Dictionary<ITestStep, Action>(ReferenceEqualityComparer.Instance);
        var completed = new HashSet<ITestStep>(ReferenceEqualityComparer.Instance);
        foreach (var step in FlattenSectionSteps(steps))
        {
            // Disabled imported scopes and their descendants never participate in execution.
            if (!step.Enabled) continue;
            Action? validate = null;
            string? output = null;
            if (step is ChannelAverageStep average)
            {
                output = average.Channel;
                var preceding = producers;
                validate = () =>
                {
                    if (completed.Contains(step)) return;
                    RequireCompleteInput(step.Id, incompleteFields);
                    foreach (var scope in scopeNodes ?? []) RequireCompleteInput(scope, incompleteFields);
                    RequireKnownScope(safeScope);
                    if (string.IsNullOrWhiteSpace(average.InputChannel))
                        throw new AuthoringWorkspaceException(AuthoringFunctionCatalog.InputChannelIssue(AuthoringFunctionIds.BasicChannelAverage, [])!);
                    if (scalarExample is not null && (onlyNodeId is { } scalarTarget ? step.Id == scalarTarget : string.Equals(output, onlyOutput, StringComparison.OrdinalIgnoreCase))
                        && preceding.TryGetValue(average.InputChannel, out var scalarMatches)
                        && scalarMatches is [PublishBandScalarStep scalar])
                    {
                        RequireCompleteInput(scalar.Id, incompleteFields);
                        if (!double.IsFinite(scalar.Value)) throw new AuthoringWorkspaceException("FORMULA_EVAL: Scalar preview example requires a finite value.");
                        scalarExample(scalar.Value);
                        _ = completed.Add(step);
                        return;
                    }
                    RequireSampleInput(preceding, average.InputChannel, filter: false, out var matches);
                    ValidateDependencies(matches, validations, incompleteFields);
                    if (bindProducer)
                    {
                        average.ProducerStepId = matches[0].Id;
                        average.RefuseOtherPublishers = true;
                        average.Unit = OpenTapPresentation.TryReadMixin(step)?.YUnit ?? string.Empty;
                        average.Channel = OpenTapPresentation.TryReadMixin(step)?.ChannelKey ?? average.Channel;
                    }
                    _ = completed.Add(step);
                };
            }
            else if (step is FormulaCheckStep check)
            {
                output = check.Channel;
                var preceding = producers;
                validate = () =>
                {
                    if (completed.Contains(step)) return;
                    RequireCompleteInput(step.Id, incompleteFields);
                    foreach (var scope in scopeNodes ?? []) RequireCompleteInput(scope, incompleteFields);
                    RequireKnownScope(safeScope);
                    var ast = FormulaParser.Parse(check.Formula);
                    if (FormulaEvaluator.Guard(() => FormulaCriterion.Issue(ast, check.LimitLow, check.LimitHigh)) is { } issue)
                        throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.MissingLimits}: '{step.Name}': {issue}.");
                    FormulaLowerer.RequireDistinctNames(ast, preceding.ContainsKey);
                    foreach (var input in ast.Channels)
                    {
                        RequireSampleInput(preceding, input, filter: false, out var matches);
                        ValidateDependencies(matches, validations, incompleteFields);
                    }
                    if (bindProducer)
                    {
                        check.Unit = OpenTapPresentation.TryReadMixin(step)?.YUnit ?? check.Unit;
                        check.Channel = OpenTapPresentation.TryReadMixin(step)?.ChannelKey ?? check.Channel;
                    }
                    _ = completed.Add(step);
                };
            }
            else if (step is ApplyTransferFunctionStep filter)
            {
                output = filter.Channel;
                var preceding = producers;
                validate = () =>
                {
                    if (completed.Contains(step)) return;
                    RequireCompleteInput(step.Id, incompleteFields);
                    foreach (var scope in scopeNodes ?? []) RequireCompleteInput(scope, incompleteFields);
                    RequireKnownScope(safeScope);
                    RequireSampleInput(preceding, filter.InputChannel, filter: true, out var matches);
                    ValidateDependencies(matches, validations, incompleteFields);
                    RequireFilterGrid(matches, filter);
                    if (bindProducer) filter.RefuseOtherPublishers = true;
                    _ = completed.Add(step);
                };
            }
            if (validate is not null)
            {
                validations[step] = validate;
                if (onlyNodeId is { } validationTarget ? step.Id == validationTarget : onlyOutput is null || string.Equals(output, onlyOutput, StringComparison.OrdinalIgnoreCase)) validate();
            }
            if (step.ChildTestSteps.Count > 0)
            {
                BindSequence(step.ChildTestSteps, bindProducer, onlyOutput,
                safeScope && (step is TestGroupStep or RepeatLoopStep), incompleteFields, [.. scopeNodes ?? [], step.Id], scalarExample, onlyNodeId);
            }

            var channel = DeclaredChannel(step);
            if (!string.IsNullOrWhiteSpace(channel))
            {
                producers = producers.SetItem(channel, producers.GetValueOrDefault(channel, []).Add(step));
            }
        }
    }

    private static IEnumerable<ITestStep> FlattenSectionSteps(IEnumerable<ITestStep> steps)
    {
        foreach (var step in steps)
        {
            if (step.Enabled && step is TestGroupStep { AuthoringSection: true })
            {
                foreach (var child in FlattenSectionSteps(step.ChildTestSteps)) yield return child;
            }
            else
            {
                yield return step;
            }
        }
    }

    private static void ValidateDependencies(IReadOnlyList<ITestStep> producers, Dictionary<ITestStep, Action> validations,
        IReadOnlyDictionary<string, string>? incompleteFields)
    {
        foreach (var producer in producers)
        {
            RequireCompleteInput(producer.Id, incompleteFields);
            if (validations.TryGetValue(producer, out var validate)) validate();
        }
    }

    internal static void RequireCompleteInput(Guid nodeId, IReadOnlyDictionary<string, string>? incompleteFields)
    {
        if (IncompleteInput(nodeId, incompleteFields) is { } issue) throw new AuthoringWorkspaceException(issue);
    }

    /// Null when every number on the step is finished; otherwise which field is not.
    internal static string? IncompleteInput(Guid nodeId, IReadOnlyDictionary<string, string>? incompleteFields)
        => incompleteFields?.Keys.Order(StringComparer.Ordinal).FirstOrDefault(key => key.StartsWith($"{nodeId:D}/", StringComparison.Ordinal)) is { } key
            ? $"BUILD_INCOMPLETE: Deployment field '{key[(key.IndexOf('/') + 1)..]}' on step '{nodeId:D}' contains incomplete numeric text. Repair this field before deploying."
            : null;

    private static void RequireKnownScope(bool safeScope)
    {
        if (!safeScope) throw new AuthoringWorkspaceException("SAMPLE_SCOPE: unsupported execution boundary; place the producer and check in a Basic Test Group or Repeat Loop.");
    }

}
