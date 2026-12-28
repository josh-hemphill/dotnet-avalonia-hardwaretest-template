using System.Globalization;
using System.Reflection;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;

namespace HardwareTest.Authoring;

public sealed partial class PlanCompiler
{
    private TestPlan BuildPlan(ProgramDraft draft, OpenTapHome? libraryHome)
    {
        var instruments = CreateInstruments(draft.Instruments, libraryHome);
        if (AuthoringWaits.TotalIssue(draft) is { } waits)
            throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.WaitTotal}: {waits.Message}");
        if (AuthoringLibraryLifecycle.OpaqueLifecycleNodes(draft.Measure).Any())
            throw new AuthoringWorkspaceException(AuthoringLibraryLifecycle.ReimportMessage);
        var dut = new HardwareDut
        {
            Name = "DUT",
            Family = string.IsNullOrWhiteSpace(draft.Sidecar.DutFamily) ? "generic" : draft.Sidecar.DutFamily,
        };

        var setupGroup = new TestGroupStep { Name = SetupGroupName };
        if (draft.Sidecar.ReferenceRules is { Count: > 0 })
        {
            var guardId = ReferenceGuardId(draft.PlanId);
            if (AuthoringDependencyIndex.Build(draft).Nodes.Any(node => node.NodeId == guardId))
                throw new AuthoringWorkspaceException("A source node conflicts with the generated reference capability guard. Give that node a new identity before compiling.");
            setupGroup.ChildTestSteps.Add(new RequireOperatorReferenceAcceptanceStep
            {
                Id = guardId,
                Name = "Check reference inputs",
            });
        }
        foreach (var action in draft.Setup)
        {
            setupGroup.ChildTestSteps.Add(CreateSetupStep(action, instruments, dut));
        }

        var suiteName = string.IsNullOrWhiteSpace(draft.Sidecar.DisplayName)
            ? draft.PlanId
            : draft.Sidecar.DisplayName!;
        var measureGroup = new TestGroupStep { Name = suiteName };
        if (suiteName == SetupGroupName) measureGroup.Id = MeasureGroupNamedSetup;
        foreach (var node in draft.Measure)
        {
            measureGroup.ChildTestSteps.Add(CreateMeasureStep(node, instruments));
        }

        var cleanupGroup = new TestGroupStep { Name = CleanupGroupName };
        if (draft.Cleanup.IncludeSafeShutdown)
        {
            var slots = AuthoringCleanup.ResolveSlots(draft);
            foreach (var slot in slots)
            {
                var name = slots.Count == 1 ? "Safe Shutdown" : $"Safe Shutdown · {slot}";
                var resource = ResolveInstrument(instruments, slot);
                var shutdown = AuthoringInstrumentCatalog.IsLibrary(resource.GetType().FullName!)
                    ? AuthoringLibraryLifecycle.Create(resource, false) : new SafeShutdownStep();
                shutdown.Name = name;
                shutdown.Id = AuthoringLibraryLifecycle.CleanupId(draft.Cleanup.NodeId, slot, slots[0]);
                AssignInstrument(shutdown, resource, AuthoringFunctionIds.BasicSafeShutdown);
                cleanupGroup.ChildTestSteps.Add(shutdown);
            }
        }

        var plan = new TestPlan();
        if (setupGroup.ChildTestSteps.Count > 0)
        {
            plan.ChildTestSteps.Add(setupGroup);
        }

        if (measureGroup.ChildTestSteps.Count > 0)
        {
            plan.ChildTestSteps.Add(measureGroup);
        }

        if (cleanupGroup.ChildTestSteps.Count > 0)
        {
            plan.ChildTestSteps.Add(cleanupGroup);
        }

        BindChannelProducers(plan);
        return plan;
    }

    private Dictionary<string, Instrument> CreateInstruments(IReadOnlyList<InstrumentRef> refs, OpenTapHome? libraryHome)
    {
        var map = new Dictionary<string, Instrument>(StringComparer.OrdinalIgnoreCase);
        var home = _selectedHome;
        foreach (var slot in refs)
        {
            if (!map.TryAdd(slot.SlotName, AuthoringInstrumentCatalog.Create(slot, AuthoringInstrumentCatalog.IsLibrary(slot.TypeId) ? libraryHome : home)))
                throw new AuthoringWorkspaceException($"Duplicate instrument slot '{slot.SlotName}'.");
        }

        return map;
    }

    private ITestStep CreateSetupStep(
        SetupAction action,
        IReadOnlyDictionary<string, Instrument> instruments,
        HardwareDut dut)
    {
        switch (action)
        {
            case IdentitySetup identity:
                {
                    var resource = ResolveInstrument(instruments, identity.InstrumentSlot);
                    var step = AuthoringInstrumentCatalog.IsLibrary(resource.GetType().FullName!)
                        ? AuthoringLibraryLifecycle.Create(resource, true) : new IdentityCheckStep { Dut = dut };
                    step.Id = action.NodeId; step.Name = "Identity Check";
                    AssignInstrument(step, resource, AuthoringFunctionIds.BasicIdentityCheck);
                    _ = OpenTapMixinAttach.AttachAnnotation(step);
                    return step;
                }
            case OperatorPromptSetup { RequiresRestoration: true } handoff:
                if (string.IsNullOrWhiteSpace(handoff.Message) ||
                    !Core.Hardware.RestorationNotice.ValidAction(handoff.RestorationActionId, handoff.RestorationInstructions))
                {
                    throw new InvalidDataException("Complete the physical intervention and restoration fields.");
                }

                return new PhysicalInterventionStep
                {
                    Id = action.NodeId,
                    Name = handoff.Name,
                    Message = handoff.Message,
                    RestorationActionId = handoff.RestorationActionId!,
                    RestorationInstructions = handoff.RestorationInstructions!,
                };
            case OperatorPromptSetup prompt:
                return new OperatorPromptStep { Id = action.NodeId, Name = prompt.Name, Message = prompt.Message };
            case OperatorInputSetup input:
                return new OperatorInputStep
                {
                    Id = action.NodeId,
                    Name = input.Name,
                    Title = input.Title,
                    Message = input.Message,
                    StringFieldId = input.StringFieldId ?? string.Empty,
                    NumberFieldId = input.NumberFieldId ?? string.Empty,
                };
            case TimedWaitSetup wait:
                return CreateWaitStep(wait.Wait, action.NodeId);
            default:
                throw new AuthoringWorkspaceException($"Unsupported setup action '{action.GetType().Name}'.");
        }
    }

    private static TimedWaitStep CreateWaitStep(TimedWaitDraft wait, Guid id)
    {
        if (!BasicExecutionLimits.IsValidWait(wait.DurationSeconds))
            throw new AuthoringWorkspaceException($"{AuthoringCompileCodes.WaitDuration}: '{wait.Name}': {AuthoringWaits.DurationRequirement}");
        return new()
        {
            Id = id,
            Name = wait.Name,
            Message = wait.Message,
            DurationSeconds = wait.DurationSeconds,
            Skip = wait.Skip,
            Pause = wait.Pause,
        };
    }

    private ITestStep CreateMeasureStep(
        MeasureNode node,
        IReadOnlyDictionary<string, Instrument> instruments)
    {
        switch (node)
        {
            case MetricNode metric:
                var step = CreateMetricStep(metric.Metric, instruments);
                step.Id = metric.NodeId;
                return step;
            case SectionNode section:
                var group = new TestGroupStep { Id = section.NodeId, Name = section.Name, AuthoringSection = true };
                foreach (var child in section.Children) group.ChildTestSteps.Add(CreateMeasureStep(child, instruments));
                return group;
            case RepeatNode repeat:
                {
                    var loop = new RepeatLoopStep { Id = repeat.NodeId, Name = "Repeat", Count = Math.Max(1, repeat.Count) };
                    foreach (var child in repeat.Children)
                    {
                        loop.ChildTestSteps.Add(CreateMeasureStep(child, instruments));
                    }

                    return loop;
                }
            case WaitNode wait:
                return CreateWaitStep(wait.Wait, node.NodeId);
            case RawStepNode raw:
                return LoadRawStep(raw);
            default:
                throw new AuthoringWorkspaceException($"Unsupported measure node '{node.GetType().Name}'.");
        }
    }

    private ITestStep CreateMetricStep(
        MetricDraft metric,
        IReadOnlyDictionary<string, Instrument> instruments)
    {
        var source = ResolveSource(metric);
        if (source is TransferFunctionAlgorithm tf)
        {
            var tfStep = new ApplyTransferFunctionStep
            {
                Name = metric.Name,
                InputChannel = tf.InputChannelKey,
                Channel = metric.ChannelKey,
                Numerator = [.. tf.Numerator],
                Denominator = [.. tf.Denominator],
                TsSeconds = tf.TsSeconds,
                Method = tf.Method,
            };
            PresentationAttach.Apply(tfStep, metric);
            return tfStep;
        }

        var functionId = source switch
        {
            MeasureSource measure => measure.FunctionId,
            AlgorithmSource algorithm => algorithm.AlgorithmId,
            _ => throw new AuthoringWorkspaceException($"Unsupported metric source '{source.GetType().Name}'."),
        };

        if (LooksLikeDialogName(functionId))
        {
            throw new AuthoringWorkspaceException(
                $"{AuthoringCompileCodes.DialogStep}: '{functionId}' is not an authoring function.");
        }

        var step = AuthoringFunctionCatalog.CreateStep(functionId);
        step.Name = metric.Name;
        ApplySource(step, source, instruments);
        var channelProperty = step.GetType().GetProperty("Channel");
        if (channelProperty?.CanWrite == true && channelProperty.PropertyType == typeof(string))
            channelProperty.SetValue(step, metric.ChannelKey);
        PresentationAttach.Apply(step, metric);
        return step;
    }

    private static MetricSource ResolveSource(MetricDraft metric)
        => metric.Source switch
        {
            ExpressionAlgorithm expr => FormulaLowerer.Lower(expr, metric.Limits),
            TransferFunctionAlgorithm tf => tf,
            var other => other,
        };

    private void ApplySource(
        ITestStep step,
        MetricSource source,
        IReadOnlyDictionary<string, Instrument> instruments)
    {
        switch (source)
        {
            case MeasureSource measure:
                ApplySettings(step, measure.Settings);
                if (AuthoringFunctionCatalog.TryGet(measure.FunctionId, out var measureSpec) && measureSpec.NeedsInstrument && string.IsNullOrWhiteSpace(measure.InstrumentSlot))
                    throw new AuthoringWorkspaceException($"Function '{measure.FunctionId}' needs an explicit instrument slot.");
                if (!string.IsNullOrWhiteSpace(measure.InstrumentSlot))
                {
                    AssignInstrument(step, ResolveInstrument(instruments, measure.InstrumentSlot), measure.FunctionId);
                }

                break;
            case AlgorithmSource algorithm:
                if (AuthoringFunctionCatalog.InputChannelIssue(algorithm.AlgorithmId, algorithm.InputChannelKeys) is { } inputIssue)
                    throw new AuthoringWorkspaceException(inputIssue);
                ApplySettings(step, algorithm.Settings);
                if (step is ChannelAverageStep average && algorithm.InputChannelKeys.Count == 1)
                    average.InputChannel = algorithm.InputChannelKeys[0];
                if (AuthoringFunctionCatalog.TryGet(algorithm.AlgorithmId, out var spec) && spec.NeedsInstrument)
                {
                    var slot = algorithm.InstrumentSlot
                               ?? throw new AuthoringWorkspaceException(
                                   $"Algorithm '{algorithm.AlgorithmId}' needs an instrument slot.");
                    AssignInstrument(step, ResolveInstrument(instruments, slot), algorithm.AlgorithmId);
                }

                break;
        }
    }

    private static Instrument ResolveInstrument(
        IReadOnlyDictionary<string, Instrument> instruments,
        string slotName)
    {
        if (instruments.TryGetValue(slotName, out var found))
        {
            return found;
        }

        throw new AuthoringWorkspaceException($"Unknown instrument slot '{slotName}'.");
    }

    private void AssignInstrument(ITestStep step, Instrument instrument, string functionId)
    {
        OpenTap.Plugins.Instruments.DeviceBinding? knownBinding = null;
        if (instrument is OpenTap.Plugins.Instruments.RegisteredInstrument registered)
        {
            if (!AuthoringInstrumentCatalog.TryGet(registered.GetType().FullName!, out var adapter)) throw new AuthoringWorkspaceException("Registered device authoring adapter is unavailable.");
            knownBinding = _stationContext?.ResolvePortable(_stationContext.PlanId, registered.Name, registered.Binding) ?? registered.Binding;
            var resolvedBinding = knownBinding;
            AuthoringInstrumentCatalog.EnsureCompatible(adapter.Serialize(registered), functionId,
                _stationContext is null ? null : _ => resolvedBinding);
        }
        else
        {
            AuthoringInstrumentCatalog.EnsureCompatible(instrument.GetType().FullName!, functionId);
        }

        var prop = step.GetType().GetProperty("Instrument", BindingFlags.Instance | BindingFlags.Public);
        if (prop is null || !prop.CanWrite)
        {
            throw new AuthoringWorkspaceException($"INSTRUMENT_INCOMPATIBLE: step '{step.Name}' has no writable instrument binding.");
        }

        if (prop.PropertyType.IsInstanceOfType(instrument))
        {
            prop.SetValue(step, instrument);
            if (step is OpenTap.Plugins.Instruments.IRegisteredDeviceValidationStep registeredStep && registeredStep.ValidationIssue(knownBinding, allowUnresolvedConfiguration: true) is { } issue)
                throw new AuthoringWorkspaceException("INSTRUMENT_INCOMPATIBLE: " + issue);
        }
        else
        {
            throw new AuthoringWorkspaceException($"INSTRUMENT_INCOMPATIBLE: '{instrument.GetType().FullName}' cannot bind to '{step.GetType().FullName}'.");
        }
    }

    private static void ApplySettings(ITestStep step, IReadOnlyDictionary<string, string> settings)
    {
        foreach (var (key, value) in settings)
        {
            var prop = step.GetType().GetProperty(key, BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
            if (prop is null || !prop.CanWrite)
            {
                continue;
            }

            if (AuthoringCriteria.IsRuntimeLimit(key)) continue;
            prop.SetValue(step, ConvertSetting(prop.PropertyType, value));
        }
    }

    private static object? ConvertSetting(Type type, string value)
    {
        var target = Nullable.GetUnderlyingType(type) ?? type;
        if (target == typeof(string))
        {
            return value;
        }

        if (string.IsNullOrWhiteSpace(value) && Nullable.GetUnderlyingType(type) is not null)
        {
            return null;
        }

        if (target == typeof(Guid)) return Guid.Parse(value);
        if (target.IsEnum)
        {
            if (Enum.TryParse(target, value, ignoreCase: false, out var option) && Enum.IsDefined(target, option)) return option;
            throw new AuthoringWorkspaceException($"INSTRUMENT_CONFIGURATION: '{value}' is not a defined {target.Name} option.");
        }

        if (target == typeof(bool))
        {
            return bool.Parse(value);
        }

        if (target == typeof(int))
        {
            return int.Parse(value, CultureInfo.InvariantCulture);
        }

        if (target == typeof(double))
        {
            return double.Parse(value, CultureInfo.InvariantCulture);
        }

        if (target == typeof(double[]))
        {
            return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(part => double.Parse(part, CultureInfo.InvariantCulture))
                .ToArray();
        }

        return Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
    }

    private static bool LooksLikeDialogName(string name)
        => name.Contains("Dialog", StringComparison.OrdinalIgnoreCase)
           || name.Contains("MessageBox", StringComparison.OrdinalIgnoreCase);

    private static ITestStep LoadRawStep(RawStepNode raw)
    {
        if (LooksLikeDialogName(raw.TypeName))
        {
            throw new AuthoringWorkspaceException(
                $"{AuthoringCompileCodes.DialogStep}: raw step '{raw.TypeName}' is not allowed.");
        }

        if (string.IsNullOrWhiteSpace(raw.XmlFragment))
        {
            throw new AuthoringWorkspaceException($"Raw step '{raw.TypeName}' has no XML fragment.");
        }

        var tmp = Path.Combine(Path.GetTempPath(), "ht-raw-" + Guid.NewGuid().ToString("N") + ".TapPlan");
        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <TestPlan type="OpenTap.TestPlan">
              <Steps>
                {raw.XmlFragment}
              </Steps>
            </TestPlan>
            """;
        File.WriteAllText(tmp, xml);
        try
        {
            var plan = TestPlan.Load(tmp);
            if (plan.ChildTestSteps.Count != 1)
            {
                throw new AuthoringWorkspaceException(
                    $"Raw step '{raw.TypeName}' XML must deserialize to one root step.");
            }

            return plan.ChildTestSteps[0];
        }
        catch (Exception error) when (error is TestPlan.PlanLoadException or System.Xml.XmlException)
        {
            throw new AuthoringWorkspaceException(
                $"RAW_STEP_UNAVAILABLE: Imported raw step '{raw.TypeName}' ({raw.NodeId:D}) could not load: {error.Message}", error);
        }
        finally
        {
            File.Delete(tmp);
        }
    }
}
