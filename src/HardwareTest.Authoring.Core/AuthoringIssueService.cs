using HardwareTest.FormulaEngine;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Authoring;

public sealed record AuthoringEditingIssue(string Code, string Message, string PlanId, Guid NodeId)
{
    public PlanContractSeverity Severity { get; init; } = HardwareTest.OpenTap.Host.PlanContractSeverity.Error;
    public string? Section { get; init; }
    public string? Field { get; init; }
    public string NavigationLabel => Section == "ProgramSettings" ? "Open program settings" : Field is null ? "Open location" : "Go to field";
    public AuthoringRecoveryArea RecoveryArea { get; init; }
    public string Headline => Code == "INSTRUMENT_UNAVAILABLE"
        ? RecoveryArea == AuthoringRecoveryArea.Environment ? "The instrument package is not ready" : "This instrument type needs an authoring adapter"
        : AuthoringIssuePresentation.Headline(Code);
    public string RecoverySummary => Code == "INSTRUMENT_UNAVAILABLE"
        ? RecoveryArea == AuthoringRecoveryArea.Environment
            ? "Prepare or import the required package in Environment. Your instrument binding and draft are retained."
            : "Choose a supported instrument type, or keep working in the original editor. Imported source is retained."
        : AuthoringIssuePresentation.RecoverySummary(Code, Message);
    public string RecoveryLabel => RecoveryArea switch
    {
        AuthoringRecoveryArea.Environment => "Open Environment",
        AuthoringRecoveryArea.Instruments => "Configure instruments",
        AuthoringRecoveryArea.Sequence => "Open Sequence",
        _ => NavigationLabel == "Go to field" ? AuthoringIssuePresentation.FieldAction(Field) ?? NavigationLabel : NavigationLabel
    };
}

/// Editing findings supplement compiler findings without blocking persistence.
public static class AuthoringIssueService
{
    public static IReadOnlyList<AuthoringEditingIssue> GetIssues(ProgramDraft draft) => GetIssues(draft, null);

    public static IReadOnlyList<AuthoringEditingIssue> GetIssues(ProgramDraft draft, OpenTapHome? home, string? homeResolutionError = null, IReadOnlyCollection<string>? declaredPackages = null)
    {
        var index = AuthoringDependencyIndex.Build(draft);
        var issues = new List<AuthoringEditingIssue>();
        foreach (var finding in AuthoringReferenceRules.Validate(draft))
        {
            issues.Add(new("REFERENCE_CRITERION", finding.Message, draft.PlanId, finding.NodeId)
            { Section = "Configure", Field = finding.RuleId is { Length: > 0 } ruleId ? finding.Field + ":" + ruleId : finding.Field });
        }

        foreach (var raw in AuthoringLibraryLifecycle.OpaqueLifecycleNodes(draft.Measure))
            issues.Add(new("LIBRARY_LIFECYCLE_REIMPORT", AuthoringLibraryLifecycle.ReimportMessage, draft.PlanId, raw.NodeId));
        if (homeResolutionError is not null)
            issues.Add(new("INVALID_OPENTAP_HOME", homeResolutionError, draft.PlanId, Guid.Empty) { RecoveryArea = AuthoringRecoveryArea.Environment });
        if (!AuthoringSequence.HasMeasurement(draft.Measure))
            issues.Add(new("EMPTY_MEASURE", "Add a measurement and choose its hardware before deployment.", draft.PlanId, Guid.Empty) { RecoveryArea = AuthoringRecoveryArea.Sequence });
        if (RequiredFieldIds.Contains(RequiredFieldIds.FromSidecar(draft.Sidecar), RequiredFieldIds.Serial)
            && !draft.Setup.OfType<IdentitySetup>().Any())
        {
            issues.Add(new("MISSING_IDENTITY", "DUT serial is required; add an instrument identity check before deployment.", draft.PlanId, Guid.Empty)
            { Section = "ProgramSettings", Field = "RequireSerial" });
        }

        foreach (var handoff in draft.Setup.OfType<OperatorPromptSetup>().Where(prompt => prompt.RequiresRestoration))
        {
            if (string.IsNullOrWhiteSpace(handoff.Message)
                || !Core.Hardware.RestorationNotice.ValidAction(handoff.RestorationActionId, handoff.RestorationInstructions))
            {
                issues.Add(new(PlanContractValidator.Codes.Restoration,
                    "Add a prompt message, an action ID of 1–64 letters, digits, dots, hyphens or underscores and single-line restoration instructions of up to 512 characters.",
                    draft.PlanId, handoff.NodeId));
            }
        }

        // Text that is not a usable time yet has its own issue below, which also shows the text.
        foreach (var (nodeId, wait) in AuthoringWaits.In(draft).Where(item => !BasicExecutionLimits.IsValidWait(item.Wait.DurationSeconds)
            && !AuthoringWaits.HasUnfinishedTime(draft, item.NodeId)))
        {
            issues.Add(WaitDurationIssue(nodeId, wait, string.Empty));
        }

        if (AuthoringWaits.TotalIssue(draft) is { } total)
        {
            // An imported step has no field to open, so its finding opens the step itself.
            var issue = new AuthoringEditingIssue(AuthoringCompileCodes.WaitTotal, total.Message, draft.PlanId, total.NodeId);
            issues.Add(total.Editable ? issue with { Section = "Configure", Field = nameof(AuthoringWorkspaceViewModel.WaitDurationSeconds) } : issue);
        }

        AuthoringEditingIssue WaitDurationIssue(Guid nodeId, TimedWaitDraft wait, string suffix)
        {
            return new(AuthoringCompileCodes.WaitDuration, $"'{wait.Name}': {AuthoringWaits.DurationRequirement}{suffix}", draft.PlanId, nodeId)
            { Section = "Configure", Field = nameof(AuthoringWorkspaceViewModel.WaitDurationSeconds) };
        }

        foreach (var incomplete in draft.AuthoringState.IncompleteNumericText)
        {
            var parts = incomplete.Key.Split('/', 2);
            if (parts.Length != 2 || !Guid.TryParse(parts[0], out var nodeId)) continue;
            // Native consumers and formulas already use the shared compiler input finding.
            if (AuthoringReferenceRules.BaseField(parts[1]) != nameof(AuthoringWorkspaceViewModel.ReferenceTolerance)
                && EnumerateMetricNodes(draft.Measure).Any(node => node.NodeId == nodeId
                && node.Metric.Source is ExpressionAlgorithm or TransferFunctionAlgorithm
                    or AlgorithmSource { AlgorithmId: AuthoringFunctionIds.BasicChannelAverage }))
            {
                continue;
            }

            if (parts[1] == nameof(AuthoringWorkspaceViewModel.WaitDurationSeconds)
                && AuthoringWaits.In(draft).FirstOrDefault(item => item.NodeId == nodeId).Wait is { } edited)
            {
                issues.Add(WaitDurationIssue(nodeId, edited, $" Saved input: '{incomplete.Value}'."));
                continue;
            }

            var field = parts[1].StartsWith("MetricSetting:", StringComparison.Ordinal) ? parts[1]["MetricSetting:".Length..] : parts[1];
            issues.Add(new("INCOMPLETE_NUMERIC_INPUT", $"Complete {AuthoringReferenceRules.BaseField(field)} before compiling; saved input: '{incomplete.Value}'.", draft.PlanId, nodeId)
            { Section = "Configure", Field = field });
        }
        var sharedInputNodes = EnumerateMetricNodes(draft.Measure).Where(node => UsesCompilerInputValidation(node.Metric.Source))
            .Select(node => node.NodeId).ToHashSet();
        var channels = index.Nodes.Where(node => node.ProducedChannel is not null)
            .GroupBy(node => node.ProducedChannel!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var slots = draft.Instruments.GroupBy(instrument => instrument.SlotName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        foreach (var duplicate in index.Nodes.GroupBy(node => node.NodeId).Where(group => group.Count() > 1))
            foreach (var node in duplicate) Add("DUPLICATE_NODE_ID", "Another row uses this node identity.", node);
        foreach (var node in index.Nodes)
        {
            if (node.NodeId == Guid.Empty) Add("MISSING_NODE_ID", "The row has an empty node identity.", node);
            if (node.ProducedChannel is { } channel && channels[channel].Length > 1)
                Add("DUPLICATE_CHANNEL", $"Channel '{channel}' has multiple producers.", node);
            foreach (var repeated in node.InputChannels.GroupBy(input => input, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1))
                Add("DUPLICATE_INPUT_CHANNEL", $"Input channel '{repeated.Key}' is referenced more than once.", node);
            foreach (var input in node.InputChannels)
            {
                if (!sharedInputNodes.Contains(node.NodeId) && !channels.ContainsKey(input)) Add("MISSING_CHANNEL", $"Input channel '{input}' has no supported producer.", node);
            }
            foreach (var slot in node.InstrumentSlots)
            {
                if (!slots.TryGetValue(slot, out var count)) Add("MISSING_INSTRUMENT", $"Instrument '{slot}' is not configured.", node);
                else if (count > 1) Add("DUPLICATE_INSTRUMENT", $"Instrument '{slot}' has multiple definitions.", node);
            }
            if (node.IsOpaque) Add("OPAQUE_REFERENCES", "Raw steps may contain references that cannot be indexed.", node);
        }
        foreach (var metricNode in EnumerateMetricNodes(draft.Measure))
        {
            if (metricNode.Metric.Source is AlgorithmSource algorithm
                && AuthoringFunctionCatalog.InputChannelIssue(algorithm.AlgorithmId, algorithm.InputChannelKeys) is { } inputIssue)
            {
                issues.Add(new("INPUT_CHANNEL_CARDINALITY", inputIssue, draft.PlanId, metricNode.NodeId));
            }

            if (metricNode.Metric.Source is ExpressionAlgorithm)
            {
                var excluded = AuthoringFormulaDeployment.ExcludedNodes(draft).Contains(metricNode.NodeId);
                var status = FormulaDeploymentClassifier.Classify(metricNode.Metric, draft, nodeId: metricNode.NodeId);
                if (excluded)
                {
                    issues.Add(new("FORMULA_EXCLUDED", "Exploration formula is saved unchanged and excluded from deployment.", draft.PlanId, metricNode.NodeId));
                }
                else if (status.Kind != FormulaDeploymentStatusKind.DeployableRecipe)
                {
                    issues.Add(new(status.Kind == FormulaDeploymentStatusKind.MissingRequirements
                        ? RequirementCode(status.Message) : "FORMULA_DEPLOYMENT", status.Message, draft.PlanId, metricNode.NodeId));
                }
            }
            else if (metricNode.Metric.Source is TransferFunctionAlgorithm or AlgorithmSource { AlgorithmId: AuthoringFunctionIds.BasicChannelAverage })
            {
                try
                {
                    var projected = AuthoringFormulaDeployment.Project(draft);
                    PlanCompiler.ValidateFormulaInput(projected.Measure, metricNode.Metric.ChannelKey, projected.AuthoringState, metricNode.NodeId);
                }
                catch (AuthoringWorkspaceException error)
                { issues.Add(new(RequirementCode(error.Message), error.Message, draft.PlanId, metricNode.NodeId)); }
            }
            var required = metricNode.Metric.Source switch
            {
                MeasureSource m when AuthoringFunctionCatalog.TryGet(m.FunctionId, out var spec) && spec.NeedsInstrument => m.InstrumentSlot,
                AlgorithmSource a when AuthoringFunctionCatalog.TryGet(a.AlgorithmId, out var spec) && spec.NeedsInstrument => a.InstrumentSlot,
                _ => "unused"
            };
            if (string.IsNullOrWhiteSpace(required))
                issues.Add(new("MISSING_INSTRUMENT_BINDING", "Select an instrument slot for this function before compiling.", draft.PlanId, metricNode.NodeId));
        }
        foreach (var instrument in draft.Instruments)
        {
            if (instrument.TypeId == global::HardwareTest.OpenTap.Plugins.Instruments.DeviceDriverCatalog.RegisteredTypeId)
            {
                try
                {
                    var binding = AuthoringInstrumentCatalog.DeviceBindingFor(instrument);
                    global::HardwareTest.OpenTap.Plugins.Instruments.DeviceBindingSettings.Validate(binding);
                    if (!string.IsNullOrWhiteSpace(binding.DriverId))
                    {
                        if (global::HardwareTest.OpenTap.Plugins.Instruments.DeviceDriverCatalog.InspectConfiguredOperations(binding) is null)
                            issues.Add(new("INSTRUMENT_CONFIGURATION_UNRESOLVED", instrument.SlotName + ": commissioning is inherited from the deployment station; this draft does not establish opened support.", draft.PlanId, Guid.Empty) { Severity = HardwareTest.OpenTap.Host.PlanContractSeverity.Warning });
                    }
                    if (binding.DriverId == "keysight.hp3585b" && binding.UngatedZeroSpanNormalModeConfirmed is null)
                    {
                        issues.Add(new("INSTRUMENT_AUTHORITY_UNRESOLVED", instrument.SlotName + ": ungated zero-span authority is inherited from the selected station. This draft does not establish it; execution requires an effective true declaration and opened support.", draft.PlanId, Guid.Empty)
                        { Severity = HardwareTest.OpenTap.Host.PlanContractSeverity.Warning });
                    }
                }
                catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or InstrumentComponents.Drivers.DriverException)
                { issues.Add(new("INSTRUMENT_CONFIGURATION", instrument.SlotName + ": " + error.Message, draft.PlanId, Guid.Empty)); }
            }
            if (AuthoringInstrumentCatalog.IsLibrary(instrument.TypeId) && declaredPackages is not null
                && !declaredPackages.Contains(AuthoringInstrumentCatalog.LibraryPackage, StringComparer.OrdinalIgnoreCase))
            {
                issues.Add(new("INSTRUMENT_DEPENDENCY_MISSING", "Declare Instrument Components in Environment, then Save All before preparing/importing the package or building. The exact binding is retained in this draft.", draft.PlanId, Guid.Empty) { RecoveryArea = AuthoringRecoveryArea.Environment });
            }

            if (!AuthoringInstrumentCatalog.TryGet(instrument.TypeId, out var adapter))
                issues.Add(new("INSTRUMENT_UNAVAILABLE", $"Instrument '{instrument.SlotName}' type '{instrument.TypeId}' has no authoring adapter; imported source is preserved.", draft.PlanId, Guid.Empty) { RecoveryArea = AuthoringRecoveryArea.Instruments });
            else if (homeResolutionError is null && adapter.Availability(home) is { Available: false } unavailable)
                issues.Add(new("INSTRUMENT_UNAVAILABLE", unavailable.Reason!, draft.PlanId, Guid.Empty) { RecoveryArea = AuthoringRecoveryArea.Environment });
            if (AuthoringInstrumentCatalog.IsLibrary(instrument.TypeId)
                && instrument.Settings.TryGetValue("IoTimeoutMilliseconds", out var timeout)
                && (!int.TryParse(timeout, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) || value is < 100 or > 120000))
            {
                issues.Add(new("INSTRUMENT_CONFIGURATION", $"Instrument '{instrument.SlotName}' I/O timeout must be between 100 and 120000 milliseconds. Entered text is retained in the draft.", draft.PlanId, Guid.Empty) { RecoveryArea = AuthoringRecoveryArea.Instruments });
            }
        }
        foreach (var instrument in draft.Instruments)
        {
            if (!AuthoringInstrumentCatalog.CanReplace(draft, instrument.SlotName, instrument))
                issues.Add(new("INSTRUMENT_INCOMPATIBLE", $"Instrument '{instrument.SlotName}' lacks capabilities required by its bindings. Choose a compatible instrument or function.", draft.PlanId, Guid.Empty) { RecoveryArea = AuthoringRecoveryArea.Instruments });
        }

        var formulaChecks = EnumerateMetricNodes(draft.Measure).Where(node => AuthoringCriteria.FormulaCheckKind(node.Metric) is not null)
            .Select(node => node.NodeId).ToHashSet();
        return issues.Select(issue =>
        {
            if (issue.Code == AuthoringCompileCodes.MissingLimits)
            {
                var destination = AuthoringFindingNavigation.Resolve(draft, issue.NodeId,
                    new(ProgramId: draft.PlanId, NodeId: issue.NodeId, Section: "Configure", Field: formulaChecks.Contains(issue.NodeId) ? "LimitLow" : "Threshold"));
                return issue with { Section = destination.Target.Section, Field = destination.Target.Field };
            }
            return issue.Code is "OPAQUE_REFERENCES" or "FORMULA_EXCLUDED"
                ? issue with { Severity = HardwareTest.OpenTap.Host.PlanContractSeverity.Warning } : issue;
        }).ToArray();

        void Add(string code, string message, AuthoringNodeDependency node)
        {
            issues.Add(new(code, message, draft.PlanId, node.NodeId));
        }
    }
    private static bool UsesCompilerInputValidation(MetricSource source) => source switch
    {
        TransferFunctionAlgorithm or AlgorithmSource { AlgorithmId: AuthoringFunctionIds.BasicChannelAverage } => true,
        ExpressionAlgorithm expression when FormulaParser.TryParse(expression.Source, out var ast, out _) => HasBenchShape(ast!),
        _ => false,
    };

    private static bool HasBenchShape(FormulaAst ast)
    {
        try { return FormulaLowerer.ShapeIssue(ast) is null; }
        catch (AuthoringWorkspaceException) { return false; }
    }

    private static string RequirementCode(string message)
    {
        var code = message.Split(':')[0];
        return code is "MISSING_CHANNEL" or AuthoringCompileCodes.MissingLimits or AuthoringCompileCodes.TfMissingElapsed
            or AuthoringCompileCodes.TfGrid or "SAMPLE_SCOPE" ? code : "FORMULA_DEPLOYMENT";
    }

    private static IEnumerable<MetricNode> EnumerateMetricNodes(IEnumerable<MeasureNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node is MetricNode metric) yield return metric;
            if (node is SectionNode section)
                foreach (var child in EnumerateMetricNodes(section.Children)) yield return child;
            if (node is RepeatNode repeat)
                foreach (var child in EnumerateMetricNodes(repeat.Children)) yield return child;
        }
    }
}
