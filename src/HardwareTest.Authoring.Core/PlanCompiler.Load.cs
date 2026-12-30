using System.Globalization;
using System.Reflection;
using System.Xml.Linq;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;

namespace HardwareTest.Authoring;

public sealed partial class PlanCompiler
{
    private static readonly string[] SettingPropertyNames =
    [
        "Arguments",
        "SampleCount",
        "IntervalMs",
        "DwellLimitMs",
        "ScriptedValues",
        "PublishSummaries",
        "OffsetVolts",
        "AgeHours",
        "MaxAgeHours",
        "ResultSource",
        "MockCalPath",
        "Channel",
        "Threshold",
        "Value",
        "Unit",
        "MetricName",
        "BitCount",
        "SeriesCompliance",
        "FailWhenOutOfBand",
        "Values",
        "ElapsedMs",
        "EventName",
        "EventLabel",
        "EventValue",
        "Index",
        "OffsetLimitLow",
        "OffsetLimitHigh",
        "InputChannel",
        "ProducerStepId",
        "Numerator",
        "Denominator",
        "TsSeconds",
        "Method",
    ];
    private static readonly string[] WorkflowSettingPropertyNames =
    [
        "TimeoutMilliseconds", "CleanupTimeoutMilliseconds", "Operation", "Count", "DelayAfterCompletionMilliseconds",
        "ExclusiveControlConfirmed", "ZeroTriggerDelayAuthorized", "CaptureChannels", "HostDeclaredAvailableChannels",
        "HostDeclaredRepresentation", "RequiredRepresentation", "MaximumTotalVoltageValues", "CarrierHz", "InputOhms",
        "AmplitudeUnit", "ReferenceLevel", "SweepSeconds", "SweepTimeToleranceSeconds", "HostDeclaredDbmCalibrationImpedanceOhms",
        "UngatedNormalModeConfirmed", "ReadinessPollIntervalMilliseconds", "MaximumReadinessQueries",
    ];

    private static ProgramDraft Decompile(
        string planId,
        TestPlan plan,
        ProgramSidecar sidecar,
        IReadOnlyDictionary<string, XElement> xmlById, IReadOnlySet<string> availableLibraryTypes)
    {
        var instruments = new Dictionary<string, InstrumentRef>(StringComparer.OrdinalIgnoreCase);
        var setup = new List<SetupAction>();
        var measure = new List<MeasureNode>();
        var cleanup = new CleanupPolicy(false, string.Empty);
        if (FlattenSteps(plan).Any(step => step is RequireOperatorReferenceAcceptanceStep)
            && sidecar.ReferenceRules is not { Count: > 0 })
        {
            throw new AuthoringWorkspaceException("REFERENCE_REQUIREMENTS_MISSING: This compiled program requires operator reference acceptance, but its reference declarations are missing. Restore the matching sidecar before importing it.");
        }

        var usedNames = FlattenSteps(plan).SelectMany(step => ReadChannels(step).Concat(ValueNames(step))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var step in plan.ChildTestSteps)
        {
            Walk(step, instruments, setup, measure, ref cleanup, xmlById, usedNames);
        }

        // Resources which OpenTAP cannot materialize still belong to the source document.
        foreach (var pair in xmlById.Where(pair => pair.Key.StartsWith("resource:", StringComparison.Ordinal)))
        {
            var resource = pair.Value;
            var serializedType = (string?)resource.Attribute("type");
            var typeId = serializedType is null ? null : ResourceTypeId(serializedType);
            if (string.IsNullOrWhiteSpace(typeId) || (AuthoringInstrumentCatalog.TryGet(typeId, out _)
                && (!AuthoringInstrumentCatalog.IsLibrary(typeId) || availableLibraryTypes.Contains(typeId))))
            {
                continue;
            }

            var slot = resource.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value;
            if (string.IsNullOrWhiteSpace(slot)) continue;
            var address = new[] { "VisaAddress", "ResourceName", "Address" }
                .Select(name => resource.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
            instruments[slot] = new InstrumentRef(slot, typeId, address)
            {
                OpaqueResourceXml = resource.ToString(SaveOptions.DisableFormatting),
                Settings = resource.Elements().Where(e => AuthoringInstrumentCatalog.TryGet(typeId, out var adapter)
                    ? adapter.ConfigurationFields.Contains(e.Name.LocalName, StringComparer.Ordinal)
                    : AuthoringInstrumentCatalog.IsLibrary(typeId) ? e.Name.LocalName is "IoTimeoutMilliseconds" or "DriverId"
                    : !e.HasElements && e.Name.LocalName is not ("Name" or "VisaAddress" or "ResourceName" or "Address"))
                    .GroupBy(e => e.Name.LocalName, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First().Value, StringComparer.Ordinal)
            };
        }

        cleanup = AuthoringCleanup.FromPlan(cleanup, sidecar);

        return new ProgramDraft(
            planId,
            sidecar,
            instruments.Values.ToArray(),
            setup,
            measure,
            cleanup);
    }

    private static void Walk(
        ITestStep step,
        Dictionary<string, InstrumentRef> instruments,
        List<SetupAction> setup,
        List<MeasureNode> measure,
        ref CleanupPolicy cleanup,
        IReadOnlyDictionary<string, XElement> xmlById,
        HashSet<string> usedNames)
    {
        var inSetup = step.Parent is TestGroupStep { Name: SetupGroupName } group && group.Id != MeasureGroupNamedSetup;
        if (step is RequireOperatorReferenceAcceptanceStep) return;
        if (IsColdLibraryCarrier(step, xmlById))
        {
            measure.Add(ToRaw(step, xmlById));
            return;
        }
        CollectInstrument(step, instruments);

        if (!step.Enabled)
        {
            measure.Add(DecompileMeasure(step, instruments, xmlById, usedNames));
            return;
        }

        if (step is TestGroupStep { AuthoringSection: true })
        {
            measure.Add(DecompileMeasure(step, instruments, xmlById, usedNames));
            return;
        }

        if (step is TestGroupStep)
        {
            foreach (var child in step.ChildTestSteps)
            {
                Walk(child, instruments, setup, measure, ref cleanup, xmlById, usedNames);
            }

            return;
        }

        if (step is RepeatLoopStep repeat)
        {
            var children = new List<MeasureNode>();
            foreach (var child in repeat.ChildTestSteps)
            {
                children.Add(DecompileMeasure(child, instruments, xmlById, usedNames));
            }

            measure.Add(new RepeatNode(repeat.Count, children) { NodeId = step.Id });
            return;
        }

        if (OpenTapStepKinds.IsIdentity(step) || (step is OpenTap.Plugins.Instruments.IRegisteredDeviceOperationStep { Operation: "QueryIdentity" } && inSetup))
        {
            setup.Add(new IdentitySetup(ImportedInstrumentSlot(step, xmlById)) { NodeId = step.Id });
            return;
        }

        if (step is PhysicalInterventionStep handoff)
        {
            setup.Add(new OperatorPromptSetup(handoff.Name, handoff.Message)
            {
                NodeId = step.Id,
                RestorationActionId = handoff.RestorationActionId ?? "",
                RestorationInstructions = handoff.RestorationInstructions ?? "",
            });
            return;
        }

        if (step is OperatorPromptStep prompt)
        {
            setup.Add(new OperatorPromptSetup(prompt.Name, prompt.Message) { NodeId = step.Id });
            return;
        }

        if (step is OperatorInputStep input)
        {
            setup.Add(new OperatorInputSetup(
                input.Name,
                input.Title,
                input.Message,
                string.IsNullOrWhiteSpace(input.StringFieldId) ? null : input.StringFieldId,
                string.IsNullOrWhiteSpace(input.NumberFieldId) ? null : input.NumberFieldId)
            { NodeId = step.Id });
            return;
        }

        if (step is TimedWaitStep wait && inSetup)
        {
            setup.Add(new TimedWaitSetup(ToWait(wait)) { NodeId = step.Id });
            return;
        }

        if (OpenTapStepKinds.IsKnownSafeShutdown(step) || (step is OpenTap.Plugins.Instruments.IRegisteredDeviceOperationStep { Operation: "Shutdown" } && step.Parent is TestGroupStep { Name: CleanupGroupName }))
        {
            var slots = cleanup.InstrumentSlots.ToList();
            var slot = ImportedInstrumentSlot(step, xmlById);
            if (!string.IsNullOrWhiteSpace(slot)
                && !slots.Any(existing => string.Equals(existing, slot, StringComparison.OrdinalIgnoreCase)))
            {
                slots.Add(slot);
            }

            cleanup = cleanup with { IncludeSafeShutdown = true, InstrumentSlots = slots, NodeId = cleanup.IncludeSafeShutdown ? cleanup.NodeId : step.Id };
            return;
        }

        measure.Add(DecompileMeasure(step, instruments, xmlById, usedNames));
    }

    private static MeasureNode DecompileMeasure(
        ITestStep step,
        Dictionary<string, InstrumentRef> instruments,
        IReadOnlyDictionary<string, XElement> xmlById,
        HashSet<string> usedNames)
    {
        if (IsColdLibraryCarrier(step, xmlById)) return ToRaw(step, xmlById);
        CollectInstrument(step, instruments);

        // Typed authoring nodes cannot represent Enabled=false; keep the entire inactive payload.
        if (!step.Enabled)
        {
            foreach (var child in FlattenSteps(step)) CollectInstrument(child, instruments);
            return ToRaw(step, xmlById);
        }

        // A typed node has one name for its channel and for its results. Keep a step that has two when another step uses one of them.
        if (SampleChannel(step) is { } channel && OpenTapPresentation.TryReadMixin(step)?.ChannelKey is { } shown
            && !string.Equals(channel, shown, StringComparison.OrdinalIgnoreCase) && (usedNames.Contains(channel) || usedNames.Contains(shown)))
        {
            return ToRaw(step, xmlById);
        }

        if (OpenTapStepKinds.IsApplyTransferFunction(step) && step is ApplyTransferFunctionStep tfStep)
        {
            return new MetricNode(ToTransferFunctionMetric(tfStep)) { NodeId = step.Id };
        }

        // A Formula Check opens in the formula editor. A filter there never runs, so keep that step as imported.
        if (step is FormulaCheckStep check)
        {
            return FormulaParser.TryParse(check.Formula, out var ast, out _) && ast!.ContainsFilter
                ? ToRaw(step, xmlById)
                : new MetricNode(ToFormulaMetric(check)) { NodeId = step.Id };
        }

        if (step is RepeatLoopStep repeat)
        {
            var children = new List<MeasureNode>();
            foreach (var child in repeat.ChildTestSteps)
            {
                children.Add(DecompileMeasure(child, instruments, xmlById, usedNames));
            }

            return new RepeatNode(repeat.Count, children) { NodeId = step.Id };
        }

        if (step is TestGroupStep)
        {
            if (step is TestGroupStep { AuthoringSection: true })
                return new SectionNode(step.Name, step.ChildTestSteps.Select(child => DecompileMeasure(child, instruments, xmlById, usedNames)).ToArray()) { NodeId = step.Id };
            // Imported groups retain their opaque wrapper unless explicitly authored as sections.
            return ToRaw(step, xmlById);
        }

        if (step is TimedWaitStep wait) return new WaitNode(ToWait(wait)) { NodeId = step.Id };

        if (AuthoringFunctionCatalog.TryGetByStep(step, out var spec))
        {
            return new MetricNode(ToMetricDraft(step, spec, xmlById)) { NodeId = step.Id };
        }

        return ToRaw(step, xmlById);
    }

    private static TimedWaitDraft ToWait(TimedWaitStep step)
        => new(step.Name, step.Message, step.DurationSeconds, step.Skip, step.Pause);

    private static MetricDraft ToMetricDraft(ITestStep step, AuthoringFunctionSpec spec, IReadOnlyDictionary<string, XElement> xmlById)
    {
        var hints = OpenTapPresentation.TryReadMixin(step);
        var settings = ReadSettings(step);
        var slot = ImportedInstrumentSlot(step, xmlById);
        if (string.IsNullOrWhiteSpace(slot) && xmlById.TryGetValue(step.Id.ToString(), out var stepXml))
        {
            slot = stepXml.Elements().FirstOrDefault(e => e.Name.LocalName == "Instrument")?.Elements()
                .FirstOrDefault(e => e.Name.LocalName == "Name")?.Value ?? string.Empty;
        }
        MetricSource source;
        if (spec.IsAlgorithm)
        {
            var inputs = step is ChannelAverageStep average ? new[] { average.InputChannel } : [];
            source = new AlgorithmSource(spec.Id, inputs, settings)
            {
                InstrumentSlot = spec.NeedsInstrument ? slot : null,
            };
        }
        else
        {
            source = new MeasureSource(slot, spec.Id, settings);
        }

        return new MetricDraft(
            step.Name,
            hints?.ChannelKey ?? settings.GetValueOrDefault("Channel", string.Empty),
            hints?.DisplayRole ?? string.Empty,
            hints?.YUnit ?? settings.GetValueOrDefault("Unit", string.Empty),
            ReadLimits(step),
            hints is null
                ? null
                : new HistorySpec(hints.HistoryEnabled, hints.HistoryWatchPercent, hints.HistoryAlertPercent),
            source);
    }

    private static RawStepNode ToRaw(ITestStep step, IReadOnlyDictionary<string, XElement> xmlById)
    {
        var typeName = step.GetType().FullName ?? step.GetType().Name;
        if (!xmlById.TryGetValue(step.Id.ToString(), out var element))
        {
            return new RawStepNode(typeName, string.Empty) { NodeId = step.Id };
        }

        return new RawStepNode(ResourceTypeId((string?)element.Attribute("type") ?? typeName), element.ToString(SaveOptions.DisableFormatting)) { NodeId = step.Id };
    }

    private static IReadOnlyDictionary<string, string> ReadSettings(ITestStep step, bool includeEmpty = false)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var type = step.GetType();
        IEnumerable<string> names = SettingPropertyNames;
        // The registered operation interface is safe to inspect before an execution library is loaded.
        if (step is OpenTap.Plugins.Instruments.IRegisteredDeviceOperationStep operation)
        {
            names = names.Append("PublicationPolicy");
            if (operation.Operation == "SpectrumAnalyzerMarkerY")
                names = names.Append("MarkerLimitUnit");
        }
        else if (step is OpenTap.Plugins.Instruments.IRegisteredDeviceValidationStep
            && AuthoringFunctionCatalog.TryGetByStep(step, out var function) && function.Id.StartsWith("Workflow.", StringComparison.Ordinal))
        {
            names = names.Concat(WorkflowSettingPropertyNames);
        }

        foreach (var name in names.Distinct(StringComparer.Ordinal))
        {
            var prop = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            if (prop is null || !prop.CanRead)
            {
                continue;
            }

            var raw = prop.GetValue(step);
            if (raw is null && !includeEmpty)
            {
                continue;
            }

            if (raw is double[] vector)
            {
                map[name] = string.Join(",", vector.Select(v => v.ToString(CultureInfo.InvariantCulture)));
                continue;
            }

            if (AuthoringCriteria.IsRuntimeLimit(name)) continue;
            map[name] = Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        return map;
    }

    private static MetricDraft ToTransferFunctionMetric(ApplyTransferFunctionStep step)
    {
        var hints = OpenTapPresentation.TryReadMixin(step);
        return new MetricDraft(
            step.Name,
            hints?.ChannelKey ?? step.Channel,
            hints?.DisplayRole ?? string.Empty,
            hints?.YUnit ?? string.Empty,
            null,
            hints is null
                ? null
                : new HistorySpec(hints.HistoryEnabled, hints.HistoryWatchPercent, hints.HistoryAlertPercent),
            new TransferFunctionAlgorithm(
                step.InputChannel,
                step.Numerator ?? [1],
                step.Denominator ?? [1],
                step.TsSeconds,
                string.IsNullOrWhiteSpace(step.Method) ? "filter" : step.Method));
    }

    /// The filter in a step that was kept as imported, under the channel that other steps read; null for another step or one that is switched off.
    internal static MetricNode? ImportedFilter(RawStepNode raw)
        => raw.TypeName == typeof(ApplyTransferFunctionStep).FullName && LoadRawStep(raw) is ApplyTransferFunctionStep { Enabled: true } filter
            ? new(ToTransferFunctionMetric(filter) with { ChannelKey = filter.Channel }) { NodeId = raw.NodeId }
            : null;

    private static MetricDraft ToFormulaMetric(FormulaCheckStep step)
    {
        var hints = OpenTapPresentation.TryReadMixin(step);
        return new MetricDraft(
            step.Name,
            hints?.ChannelKey ?? step.Channel,
            hints?.DisplayRole ?? string.Empty,
            hints?.YUnit ?? step.Unit,
            ReadLimits(step),
            hints is null
                ? null
                : new HistorySpec(hints.HistoryEnabled, hints.HistoryWatchPercent, hints.HistoryAlertPercent),
            new ExpressionAlgorithm(FormulaChannels(step.Formula), step.Formula));
    }

    private static LimitSpec? ReadLimits(ITestStep step)
    {
        var low = ReadNullableDouble(step, "LimitLow") ?? ReadNullableDouble(step, "OffsetLimitLow");
        var high = ReadNullableDouble(step, "LimitHigh") ?? ReadNullableDouble(step, "OffsetLimitHigh");
        var threshold = ReadNullableDouble(step, "Threshold");
        if (low is null && high is null && threshold is null)
        {
            return null;
        }

        return new LimitSpec(low, high, threshold);
    }

    private static double? ReadNullableDouble(ITestStep step, string name)
    {
        var prop = step.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
        if (prop is null || !prop.CanRead)
        {
            return null;
        }

        var raw = prop.GetValue(step);
        if (raw is null)
        {
            return null;
        }

        if (raw is double d)
        {
            return d;
        }

        if (double.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static void CollectInstrument(ITestStep step, Dictionary<string, InstrumentRef> instruments)
    {
        var prop = step.GetType().GetProperty("Instrument", BindingFlags.Instance | BindingFlags.Public);
        if (prop is null || !prop.CanRead)
        {
            return;
        }

        if (prop.GetValue(step) is not Instrument instrument)
        {
            return;
        }

        var name = string.IsNullOrWhiteSpace(instrument.Name) ? instrument.GetType().Name : instrument.Name;
        if (instruments.ContainsKey(name))
        {
            return;
        }

        var visa = ReadInstrumentAddress(instrument);
        var typeId = instrument.GetType().FullName ?? instrument.GetType().Name;
        instruments[name] = AuthoringInstrumentCatalog.TryGet(typeId, out var adapter)
            ? adapter.Serialize(instrument) : new InstrumentRef(name, typeId, visa);
    }

    private static string InstrumentSlotName(ITestStep step)
    {
        var prop = step.GetType().GetProperty("Instrument", BindingFlags.Instance | BindingFlags.Public);
        if (prop?.GetValue(step) is Instrument instrument && !string.IsNullOrWhiteSpace(instrument.Name))
        {
            return instrument.Name;
        }

        return string.Empty;
    }

    private static string ReadInstrumentAddress(Instrument instrument)
    {
        foreach (var name in new[] { "VisaAddress", "ResourceName", "Address" })
        {
            var prop = instrument.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            var value = prop?.GetValue(instrument) as string;
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return string.Empty;
    }

    private static Dictionary<string, XElement> IndexStepXml(string tapPlanPath)
    {
        var map = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        XDocument document;
        try
        {
            document = XDocument.Load(tapPlanPath);
        }
        catch
        {
            return map;
        }

        foreach (var element in document.Descendants().Where(e => e.Name.LocalName == "TestStep"))
        {
            var id = (string?)element.Attribute("Id");
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            map[id] = element;
        }

        var resourceIndex = 0;
        foreach (var element in document.Descendants().Where(e => e.Name.LocalName == "Instrument" && e.Attribute("type") is not null))
        {
            map[$"resource:{resourceIndex++}"] = element;
        }

        return map;
    }
}
