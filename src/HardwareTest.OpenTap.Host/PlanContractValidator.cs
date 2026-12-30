using System.Text;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.OpenTap.Plugins.Mixins;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

public enum PlanContractSeverity
{
    Warning,
    Error,
}

public sealed record PlanContractFinding(
    PlanContractSeverity Severity,
    string Code,
    string Message,
    string? Path = null)
{
    public PlanContractTarget? Target { get; init; }
}

/// Explicit producer metadata; display paths and messages are never navigation identities.
public sealed record PlanContractTarget(string? ProgramId = null, Guid? NodeId = null, Guid? CompiledStepId = null,
    string? Section = null, string? Field = null);

public sealed class PlanContractReport
{
    public required string TargetPath { get; init; }
    public IReadOnlyList<PlanContractFinding> Findings { get; init; } = [];

    public bool HasErrors => Findings.Any(f => f.Severity == PlanContractSeverity.Error);

    public int ErrorCount => Findings.Count(f => f.Severity == PlanContractSeverity.Error);

    public int WarningCount => Findings.Count(f => f.Severity == PlanContractSeverity.Warning);
}

public sealed class PlanContractBatchReport
{
    public IReadOnlyList<PlanContractReport> Plans { get; init; } = [];

    public bool HasErrors => Plans.Any(p => p.HasErrors);

    public int ErrorCount => Plans.Sum(p => p.ErrorCount);

    public int WarningCount => Plans.Sum(p => p.WarningCount);
}

/// Authoring checks for TapPlans destined for the HardwareTest Run board.
/// Operator physical execution reuses the safety-relevant error subset immediately before Run.
public static class PlanContractValidator
{
    public const int ChromeUsefulNestDepth = 3;

    public static class Codes
    {
        public const string FileNotFound = "FILE_NOT_FOUND";
        public const string NoPlans = "NO_PLANS";
        public const string PlanLoadFailed = "PLAN_LOAD_FAILED";
        public const string DuplicateLeafPath = "DUPLICATE_LEAF_PATH";
        public const string NestDepth = "NEST_DEPTH";
        public const string MissingSafeShutdown = "MISSING_SAFE_SHUTDOWN";
        public const string UnprovenShutdownSequence = "UNPROVEN_SHUTDOWN_SEQUENCE";
        public const string UnsafeShutdownOrder = "UNSAFE_SHUTDOWN_ORDER";
        public const string NoRebindableSlot = "NO_REBINDABLE_SLOT";
        public const string Restoration = "INVALID_RESTORATION";
        public const string DialogStep = "DIALOG_STEP";
        public const string SidecarMissing = "SIDECAR_MISSING";
        public const string SidecarInvalid = "SIDECAR_INVALID";
        public const string SidecarEmpty = "SIDECAR_EMPTY";
        public const string SidecarUnknownProperty = "SIDECAR_UNKNOWN_PROPERTY";
        public const string SidecarReportKinds = "SIDECAR_REPORT_KINDS";
        public const string SidecarDefaultReportKind = "SIDECAR_DEFAULT_REPORT_KIND";
        public const string MissingIdentity = "MISSING_IDENTITY";
        public const string MissingDut = "MISSING_DUT";
        public const string DuplicateChannelKey = "DUPLICATE_CHANNEL_KEY";
        public const string EmptyChannelKey = "EMPTY_CHANNEL_KEY";
        public const string MissingPresentation = "MISSING_PRESENTATION";
        public const string MissingLimits = "MISSING_LIMITS";
        public const string PresentationTimeseriesOnly = "PRESENTATION_TIMESERIES_ONLY";
        public const string ComplianceWithoutLimits = "COMPLIANCE_WITHOUT_LIMITS";
        public const string SidecarProgramKind = "SIDECAR_PROGRAM_KIND";
        public const string SidecarStationHealthGate = "SIDECAR_STATION_HEALTH_GATE";
        public const string SidecarStationHealthRequire = "SIDECAR_STATION_HEALTH_REQUIRE";
        public const string SidecarRequiredFields = "SIDECAR_REQUIRED_FIELDS";
        public const string ReferenceRules = "REFERENCE_RULES";
        public const string ReferenceGuard = "REFERENCE_RUNTIME_GUARD";
        public const string StationSerialBinding = "STATION_SERIAL_BINDING";
        public const string ExpressionOnLimit = "EXPRESSION_ON_LIMIT";
        public const string ExpressionOnEnabled = "EXPRESSION_ON_ENABLED";
        public const string ExpressionOnSetting = "EXPRESSION_ON_SETTING";
        public const string SidecarExpressionOnEnabled = "SIDECAR_EXPRESSION_ON_ENABLED";
        public const string ExpressionsNotLoaded = "EXPRESSIONS_NOT_LOADED";
    }

    private static readonly HashSet<string> ExecutionBlockingCodes = new(StringComparer.Ordinal)
    {
        Codes.DuplicateLeafPath,
        Codes.MissingSafeShutdown,
        Codes.UnsafeShutdownOrder,
        Codes.UnprovenShutdownSequence,
        Codes.NoRebindableSlot,
        Codes.Restoration,
        Codes.DialogStep,
        Codes.MissingIdentity,
        Codes.MissingDut,
        Codes.ReferenceRules,
        Codes.ReferenceGuard,
        Codes.SidecarInvalid,
        "DEVICE_CONFIGURATION",
        "DEVICE_TRANSPORT",
        "DEVICE_STATION_UNRESOLVED",
    };

    internal static IReadOnlyList<PlanContractFinding> ValidateExecution(TestPlan plan, ProgramSidecar? sidecar)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var findings = new List<PlanContractFinding>();
        AnalyzePlan(plan, true, sidecar, findings, null, "loaded", false);
        // Only a loaded physical plan has final device bindings. Authored templates
        // can contain multiple serialized copies of the same logical instrument.
        ValidateShutdownOrder(plan, findings);
        return findings
            .Where(finding => finding.Severity == PlanContractSeverity.Error
                && ExecutionBlockingCodes.Contains(finding.Code))
            .ToArray();
    }

    public static PlanContractBatchReport Validate(
        IReadOnlyList<string> targets,
        AppSettings? settings = null,
        bool trustConfiguredPluginDirectories = false)
        => Validate(
            targets,
            new PlanContractOptions
            {
                Settings = settings,
                TrustConfiguredPluginDirectories = trustConfiguredPluginDirectories,
            });

    public static PlanContractBatchReport Validate(
        IReadOnlyList<string> targets,
        PlanContractOptions options)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(options);
        if (targets.Count == 0)
        {
            return new PlanContractBatchReport
            {
                Plans =
                [
                    new PlanContractReport
                    {
                        TargetPath = string.Empty,
                        Findings =
                        [
                            Error(Codes.NoPlans, "Pass a .TapPlan file or a directory of plans."),
                        ],
                    },
                ],
            };
        }

        var reports = new List<PlanContractReport>();
        foreach (var target in targets)
        {
            foreach (var path in ExpandTarget(target))
            {
                reports.Add(ValidateFile(path, options));
            }
        }

        return new PlanContractBatchReport { Plans = reports };
    }

    public static PlanContractReport ValidateFile(
        string tapPlanPath,
        AppSettings? settings = null,
        bool trustConfiguredPluginDirectories = false)
        => ValidateFile(
            tapPlanPath,
            new PlanContractOptions
            {
                Settings = settings,
                TrustConfiguredPluginDirectories = trustConfiguredPluginDirectories,
            });

    public static PlanContractReport ValidateFile(string tapPlanPath, PlanContractOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tapPlanPath);
        ArgumentNullException.ThrowIfNull(options);
        var findings = new List<PlanContractFinding>();
        if (!File.Exists(tapPlanPath))
        {
            if (Directory.Exists(tapPlanPath))
            {
                findings.Add(Error(
                    Codes.NoPlans,
                    $"No .TapPlan files in directory '{tapPlanPath}'."));
            }
            else
            {
                findings.Add(Error(Codes.FileNotFound, $"Test plan not found: {tapPlanPath}"));
            }

            return new PlanContractReport { TargetPath = tapPlanPath, Findings = findings };
        }

        var includeCleanup = true;
        var sidecar = AnalyzeSidecar(tapPlanPath, options.Strict, findings, ref includeCleanup);

        try
        {
            if (options.ValidateNativeInventory)
            {
                var issue = options.Settings?.NativeGpibEndpoints is { Count: > 0 } routes
                    ? NativeGpibEndpoint.ValidationError(routes) : "The native station seed has no routes.";
                if (issue is not null)
                {
                    findings.Add(Error("NATIVE_INVENTORY", issue));
                    return new PlanContractReport { TargetPath = tapPlanPath, Findings = findings };
                }
            }
            if (options.ValidateNativeInventory && options.Settings is { NativeGpibSimulation.IsMapped: true } scripted)
            {
                var profile = scripted.NativeGpibSimulation;
                var selected = profile.Select(Path.GetFileNameWithoutExtension(tapPlanPath));
                if (selected.Scenario != sidecar?.NativeGpibSimulationScenario)
                    throw new InvalidDataException($"Program '{selected.ProgramId}' must declare native GPIB scenario '{selected.Scenario}'.");
                _ = OpenTapHostCatalog.LoadSimulation(scripted, profile with { Scenarios = [selected] },
                    Worker.WorkerStartupConfiguration.CanonicalRoutes(scripted.NativeGpibEndpoints));
            }
            // Load-only: do not Register a VISA broker. Typed instrument XML deserializes
            // without Open(); registering would leak into the serial OpenTapSerial suite.
            var catalog = new OpenTapHostCatalog(
                options.Settings ?? new AppSettings { UseMockVisa = true },
                Serilog.Log.Logger.ForContext(typeof(PlanContractValidator)),
                visaBroker: null,
                trustConfiguredPluginDirectories: options.TrustConfiguredPluginDirectories,
                enablePhysicalExecution: options.EnablePhysicalExecution);
            catalog.EnsurePlugins(options.LoadInstrumentLibrary || options.ValidateNativeInventory);
            var planId = Path.GetFileNameWithoutExtension(tapPlanPath);
            var context = options.StationContext;
            if (options.ValidateNativeInventory)
            {
                try
                {
                    context = StationDeviceContext.ForDeployment(planId, options.Settings ?? throw new ArgumentException("Missing station settings."));
                }
                catch (ArgumentException error)
                {
                    findings.Add(Error("NATIVE_INVENTORY", error.Message));
                    return new PlanContractReport { TargetPath = tapPlanPath, Findings = findings };
                }
            }
            var plan = TestPlan.Load(tapPlanPath);
            using (var planFile = File.OpenRead(tapPlanPath)) PlanExpressionChecks.Analyze(planFile, plan, sidecar, executing: false, findings);
            if (options.ValidateNativeInventory) LogicalInstrumentBindings.Canonicalize(plan, tapPlanPath);
            if (options.ValidateStationSerialBindings) CheckStationSerialBindings(plan, options.Settings, context, findings);
            AnalyzePlan(plan, includeCleanup, sidecar, findings, context, planId, options.ValidateNativeInventory);
            if (options.ValidateNativeInventory)
            {
                try { PlanDeviceOverlay.ValidateVisaBindings(plan, context!); }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or InstrumentComponents.Drivers.DriverException)
                {
                    findings.Add(Error("DEVICE_STATION_BINDING", error.Message));
                }
            }
            foreach (var step in plan.ChildTestSteps.OfType<IProcedureAuthoring>())
            {
                try { step.ValidateAuthoring(); }
                catch (Exception error)
                {
                    findings.Add(Error("PROCEDURE_CONFIGURATION", error.Message));
                }
            }
        }
        catch (Exception ex)
        {
            findings.Add(Error(Codes.PlanLoadFailed, $"Failed to load plan: {ex.Message}"));
        }

        return new PlanContractReport { TargetPath = tapPlanPath, Findings = findings };
    }

    private static void CheckStationSerialBindings(TestPlan plan, AppSettings? settings, StationDeviceContext? station, List<PlanContractFinding> findings)
    {
        var scriptedNativeGpib = settings?.NativeGpibSimulation is not null;
        var mapped = StationSerialEndpoint.Canonicalize(settings?.SerialEndpoints, allowMock: scriptedNativeGpib && settings?.UseMockVisa == true)
            .ToDictionary(endpoint => endpoint.Slot, StringComparer.OrdinalIgnoreCase);
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var resources = InstrumentResourceAccess.CollectFromSteps(OpenTapStepTree.Flatten(plan).Where(PlanDeviceOverlay.IsEnabled));
        foreach (var resource in resources.OfType<IStationSerialResource>())
        {
            var instrument = (Instrument)resource;
            var name = string.IsNullOrWhiteSpace(instrument.Name) ? instrument.GetType().Name : instrument.Name;
            if (resource.StationSerialSlot is not { Length: > 0 } slot)
            {
                if (!scriptedNativeGpib) continue;
                var raw = InstrumentResourceAccess.GetResource(instrument);
                var address = station?.ResolveIndependentAddress(name, raw) ?? raw;
                if (!address.StartsWith("MOCK::", StringComparison.OrdinalIgnoreCase))
                    findings.Add(Error(Codes.StationSerialBinding, $"Serial resource '{name}' needs an explicit mock address for scripted native GPIB."));
                else if (StationSerialEndpoint.IsMockAddress(address) && !claimed.Add(address.ToUpperInvariant()))
                    findings.Add(Error(Codes.StationSerialBinding, $"Distinct serial resources cannot share endpoint '{address}'."));
                continue;
            }
            if (!mapped.TryGetValue(slot, out var endpoint))
                findings.Add(Error(Codes.StationSerialBinding, $"Configure the serial station slot '{slot}' in the station seed."));
            else if (PlanDeviceOverlay.SerialMappingIssue(resource, endpoint, scriptedNativeGpib, station?.IndependentAddressOverride(name)) is { } issue)
                findings.Add(Error(Codes.StationSerialBinding, issue));
            else if (!claimed.Add(endpoint.Address))
                findings.Add(Error(Codes.StationSerialBinding, $"Distinct serial resources cannot share endpoint '{endpoint.Address}'."));
        }
    }

    public static string Format(PlanContractBatchReport batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var sb = new StringBuilder();
        if (batch.Plans.Count == 0)
        {
            _ = sb.AppendLine("No plans to validate.");
            return sb.ToString();
        }

        foreach (var report in batch.Plans)
        {
            var label = string.IsNullOrWhiteSpace(report.TargetPath) ? "(no path)" : report.TargetPath;
            var status = report.HasErrors ? "FAIL" : "OK";
            _ = sb.Append(status);
            _ = sb.Append("  ");
            _ = sb.Append(label);
            _ = sb.Append("  (");
            _ = sb.Append(report.ErrorCount);
            _ = sb.Append(" error");
            if (report.ErrorCount != 1)
            {
                _ = sb.Append('s');
            }

            _ = sb.Append(", ");
            _ = sb.Append(report.WarningCount);
            _ = sb.Append(" warning");
            if (report.WarningCount != 1)
            {
                _ = sb.Append('s');
            }

            _ = sb.Append(')');
            _ = sb.AppendLine();
            foreach (var finding in report.Findings)
            {
                _ = sb.Append("  ");
                _ = sb.Append(finding.Severity == PlanContractSeverity.Error ? "error" : "warning");
                _ = sb.Append(' ');
                _ = sb.Append(finding.Code);
                _ = sb.Append("  ");
                _ = sb.Append(finding.Message);
                if (!string.IsNullOrWhiteSpace(finding.Path))
                {
                    _ = sb.Append("  [");
                    _ = sb.Append(finding.Path);
                    _ = sb.Append(']');
                }

                _ = sb.AppendLine();
            }
        }

        _ = sb.Append(batch.Plans.Count);
        _ = sb.Append(batch.Plans.Count == 1 ? " plan" : " plans");
        _ = sb.Append(", ");
        _ = sb.Append(batch.ErrorCount);
        _ = sb.Append(batch.ErrorCount == 1 ? " error" : " errors");
        _ = sb.Append(", ");
        _ = sb.Append(batch.WarningCount);
        _ = sb.Append(batch.WarningCount == 1 ? " warning." : " warnings.");
        _ = sb.AppendLine();
        return sb.ToString();
    }

    public static int ExitCode(PlanContractBatchReport batch)
        => batch.HasErrors ? 1 : 0;

    internal static IReadOnlyList<string> ExpandTarget(string target)
    {
        if (Directory.Exists(target))
        {
            var files = Directory.EnumerateFiles(target, "*.TapPlan", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return files.Count == 0 ? [target] : files;
        }

        return [target];
    }

    private static ProgramSidecar? AnalyzeSidecar(
        string tapPlanPath,
        bool strict,
        List<PlanContractFinding> findings,
        ref bool includeCleanup)
    {
        var id = Path.GetFileNameWithoutExtension(tapPlanPath);
        var sidecarPath = Path.Combine(Path.GetDirectoryName(tapPlanPath) ?? string.Empty, $"{id}.program.json");
        if (!File.Exists(sidecarPath))
        {
            var message =
                $"Missing sidecar {id}.program.json beside {Path.GetFileName(tapPlanPath)}. Copy plans/opentap/template.program.json.";
            findings.Add(strict
                ? Error(Codes.SidecarMissing, message)
                : Warning(Codes.SidecarMissing, message));
            return null;
        }

        var parsed = PlanContractSidecar.Analyze(sidecarPath, id, findings);
        if (parsed is null)
        {
            return null;
        }

        includeCleanup = parsed.SelectionIncludesCleanup ?? true;
        return parsed;
    }

    private static void AnalyzePlan(
        TestPlan plan,
        bool includeCleanup,
        ProgramSidecar? sidecar,
        List<PlanContractFinding> findings,
        StationDeviceContext? stationContext, string planId, bool requireResolved)
    {
        var tree = OpenTapStepTree.Build(plan);
        var leaves = Flatten(tree).Where(n => n.Children.Count == 0).ToList();
        var duplicatePaths = leaves
            .GroupBy(l => l.Path, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        foreach (var path in duplicatePaths)
        {
            findings.Add(Error(
                Codes.DuplicateLeafPath,
                "Duplicate leaf path; rename a sibling or nest under unique groups so Run Selected can address this step.",
                path));
        }

        var nestDepth = MaxGroupDepth(plan, 0);
        if (nestDepth > ChromeUsefulNestDepth)
        {
            findings.Add(Warning(
                Codes.NestDepth,
                $"Nest depth {nestDepth} exceeds chrome-useful depth {ChromeUsefulNestDepth} (Stages → Sections → Nested). Deeper groups still run as leaves."));
        }

        var hasSafeShutdown = OpenTapStepTree.Flatten(plan)
            .Any(step => OpenTapStepKinds.IsSafeShutdown(step) && PlanDeviceOverlay.IsEnabled(step));
        if (includeCleanup && !hasSafeShutdown)
        {
            findings.Add(Error(
                Codes.MissingSafeShutdown,
                "Plan has no enabled Safe Shutdown step (HardwareTest or Instrument Components). Add one; sidecar cleanup opt-out applies only to mock software execution."));
        }

        var hasRebindable = InstrumentResourceAccess.CollectFromPlan(plan).Any(InstrumentResourceAccess.HasWritableResourceProperty);
        if (!hasRebindable)
        {
            findings.Add(Error(
                Codes.NoRebindableSlot,
                "Plan has no rebindable instrument slot (writable VisaAddress, ResourceName, or Address). Instruments cannot bind this plan."));
        }

        foreach (var step in OpenTapStepTree.Flatten(plan))
        {
            if (!LooksLikeDialogStep(step))
            {
                continue;
            }

            var path = Flatten(tree).FirstOrDefault(n => string.Equals(n.Id, step.Id.ToString(), StringComparison.OrdinalIgnoreCase))?.Path
                       ?? step.Name;
            findings.Add(Error(
                Codes.DialogStep,
                $"Step '{step.Name}' looks like an OpenTAP/OS dialog. Use OperatorPromptStep / OperatorInputStep (in-panel) instead.",
                path));
        }

        foreach (var step in OpenTapStepTree.Flatten(plan).OfType<PhysicalInterventionStep>())
        {
            if (string.IsNullOrWhiteSpace(step.Message)
                || !Core.Hardware.RestorationNotice.ValidAction(step.RestorationActionId, step.RestorationInstructions))
            {
                findings.Add(Error(Codes.Restoration, "Provide a handoff message, restoration action ID and instructions.", step.Name));
            }
        }

        foreach (var deviceStep in OpenTapStepTree.Flatten(plan).Where(PlanDeviceOverlay.IsEnabled).OfType<Plugins.Instruments.IRegisteredDeviceValidationStep>())
        {
            try
            {
                var raw = deviceStep.Instrument?.Binding;
                var effective = raw is null ? null : stationContext?.ResolvePortable(planId, deviceStep.Instrument!.Name, raw);
                if (requireResolved)
                {
                    if (effective is null) throw new ArgumentException("A station resource address is required.");
                    var instrument = deviceStep.Instrument!;
                    Plugins.Instruments.RegisteredInstrument.ValidatePresentation(effective, instrument.ExecutionPolicy, instrument.Name);
                }
                var binding = effective ?? raw;
                var issue = deviceStep.ValidationIssue(binding, allowUnresolvedConfiguration: true);
                if (issue is not null) { findings.Add(Error("DEVICE_CONFIGURATION", ((ITestStep)deviceStep).Name + ": " + issue)); continue; }
                var unresolved = binding is not null && (Plugins.Instruments.DeviceDriverCatalog.InspectConfiguredOperations(binding) is null
                    || (binding.UngatedZeroSpanNormalModeConfirmed is null && deviceStep is Plugins.Instruments.IRegisteredDeviceTransportStep declared
                        && declared.RequiredOperations.Any(operation => operation is "SpectrumAnalyzerCaptureTimeTrace" or "SpectrumAnalyzerFetchCompletedTimeTrace")));
                if (unresolved)
                {
                    var message = ((ITestStep)deviceStep).Name + ": station inventory or permissions are unresolved; run admission remains required.";
                    findings.Add(requireResolved ? Error("DEVICE_STATION_UNRESOLVED", message) : Warning("DEVICE_STATION_UNRESOLVED", message));
                }
                else if (stationContext is not null && binding is not null && deviceStep is Plugins.Instruments.IRegisteredDeviceTransportStep transport
                    && transport.ConfiguredTransportIssue(stationContext.Capabilities(binding.Address), managedTextKnown: true, binding) is { } transportIssue)
                {
                    findings.Add(Error("DEVICE_TRANSPORT", ((ITestStep)deviceStep).Name + ": " + transportIssue));
                }
            }
            catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or InstrumentComponents.Drivers.DriverException)
            { findings.Add(Error("DEVICE_CONFIGURATION", ((ITestStep)deviceStep).Name + ": " + error.Message)); }
        }

        var roles = new List<string>();
        foreach (var step in OpenTapStepTree.Flatten(plan))
        {
            if (step.ChildTestSteps.Count > 0)
            {
                continue;
            }

            if (step is IEvaluatedResultStep)
            {
                roles.Add(PresentationDisplayRoles.Passband);
                continue;
            }

            var hints = OpenTapPresentation.TryReadMixin(step);
            if (hints is null || string.IsNullOrWhiteSpace(hints.DisplayRole))
            {
                continue;
            }

            roles.Add(hints.DisplayRole);
        }

        if (roles.Count > 0
            && roles.All(r => string.Equals(r, PresentationDisplayRoles.Timeseries, StringComparison.OrdinalIgnoreCase)))
        {
            findings.Add(Warning(
                Codes.PresentationTimeseriesOnly,
                "Every Presentation mixin uses DisplayRole timeseries. Prefer scalar/passband for pass criteria (band-first cookbook)."));
        }

        AnalyzeReferenceAcceptance(plan, sidecar, findings);
        if (ProgramSpectrumDeclarations.ProducerError(sidecar?.SpectrumEnvelopes, plan) is { } spectrumError)
            findings.Add(Error(Codes.SidecarInvalid, spectrumError));
        PlanContractPlanChecks.Analyze(plan, sidecar, findings);
    }

    private static void ValidateShutdownOrder(TestPlan plan, List<PlanContractFinding> findings)
    {
        var enabled = OpenTapStepTree.Flatten(plan).Where(PlanDeviceOverlay.IsEnabled).ToArray();
        var order = new Dictionary<Instrument, (int LastOperation, int LastShutdown)>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < enabled.Length; index++)
        {
            var step = enabled[index];
            var shutdown = OpenTapStepKinds.IsSafeShutdown(step);
            var ordinaryOperation = !shutdown && !OpenTapStepKinds.IsIdentity(step) && step.ChildTestSteps.Count == 0;
            if (!shutdown && !ordinaryOperation) continue;
            var devices = InstrumentResourceAccess.CollectFromStep(step).ToArray();
            // Flattened positions only imply execution order inside known serial containers.
            // A custom parent can skip, reorder or overlap its children, even when enabled.
            if ((shutdown || devices.Length != 0) && !HasSerialAncestors(step))
            {
                findings.Add(Error(Codes.UnprovenShutdownSequence,
                    $"Cannot prove device cleanup order for '{step.Name}'. Use serial groups or positive bounded repeats."));
                continue;
            }
            foreach (var instrument in devices)
            {
                var (LastOperation, LastShutdown) = order.GetValueOrDefault(instrument, (LastOperation: -1, LastShutdown: -1));
                order[instrument] = shutdown ? (LastOperation, index) : (index, LastShutdown);
            }
        }

        foreach (var (instrument, state) in order)
        {
            if (state.LastOperation < 0 || state.LastShutdown > state.LastOperation) continue;
            var name = string.IsNullOrWhiteSpace(instrument.Name) ? instrument.GetType().Name : instrument.Name;
            findings.Add(Error(Codes.UnsafeShutdownOrder,
                $"Enabled device '{name}' needs an enabled Safe Shutdown after its final operation, with every shutdown ancestor enabled."));
        }
    }

    private static bool HasSerialAncestors(ITestStep step)
    {
        for (var parent = step.Parent; parent is ITestStep ancestor; parent = ancestor.Parent)
        {
            if (ancestor is not (TestGroupStep or RepeatLoopStep { Count: > 0 })) return false;
        }
        return true;
    }

    private static void AnalyzeReferenceAcceptance(TestPlan plan, ProgramSidecar? sidecar, List<PlanContractFinding> findings)
    {
        var steps = OpenTapStepTree.Flatten(plan).ToArray();
        var guards = steps.OfType<RequireOperatorReferenceAcceptanceStep>().ToArray();
        var rules = sidecar?.ReferenceRules ?? [];
        if (rules.Count == 0)
        {
            if (guards.Length > 0)
            {
                findings.Add(Error(Codes.ReferenceGuard,
                    "The compiled plan requires operator reference acceptance, but its supported sidecar declares no reference criteria. Restore the complete pair or recompile the intended saved program."));
            }

            return;
        }
        if (guards.Length != 1 || !guards[0].Enabled
            || steps.Any(step => !step.Enabled && OpenTapStepTree.IsAncestorOf(step, guards[0])))
        {
            findings.Add(Error(Codes.ReferenceGuard,
                "Reference-dependent programs need one enabled operator acceptance guard. Recompile with the current authoring app; copying only a changed sidecar is insufficient."));
        }

        foreach (var rule in rules)
        {
            if (rule is null) continue;
            var producer = steps.Where(step => step.Id == rule.ProducerStepId).ToArray();
            if (producer.Length != 1 || !producer[0].Enabled
                || steps.Any(step => !step.Enabled && OpenTapStepTree.IsAncestorOf(step, producer[0])))
            {
                findings.Add(Error(Codes.ReferenceRules,
                    $"Reference rule '{rule.RuleId}' has no unique enabled producer in this compiled plan. Restore its metric selection and compile again."));
                continue;
            }
            var hints = OpenTapPresentation.TryReadMixin(producer[0]);
            if (hints is null || !string.Equals(hints.ChannelKey, rule.MetricKey, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(hints.YUnit, rule.Unit, StringComparison.Ordinal))
            {
                findings.Add(new PlanContractFinding(PlanContractSeverity.Error, Codes.ReferenceRules,
                    $"Reference rule '{rule.RuleId}' metric or unit does not match its compiled producer. Restore the declared metric/unit and compile the complete pair again.")
                { Target = new(CompiledStepId: producer[0].Id, Section: "Configure", Field: "ReferenceTolerance") });
            }
        }
    }

    private static int MaxGroupDepth(ITestStepParent parent, int groupDepth)
    {
        var max = groupDepth;
        foreach (var child in parent.ChildTestSteps)
        {
            if (child.ChildTestSteps.Count > 0)
            {
                max = Math.Max(max, MaxGroupDepth(child, groupDepth + 1));
            }
        }

        return max;
    }

    private static bool LooksLikeDialogStep(ITestStep step)
    {
        var type = step.GetType();
        var name = type.Name;
        var full = type.FullName ?? string.Empty;
        if (name.Equals("DialogStep", StringComparison.OrdinalIgnoreCase)
            || name.Contains("MessageBox", StringComparison.OrdinalIgnoreCase)
            || full.Contains("System.Windows.Forms", StringComparison.OrdinalIgnoreCase)
            || full.Contains("System.Windows.MessageBox", StringComparison.OrdinalIgnoreCase)
            || full.Contains("OpenTap.Wpf", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static IEnumerable<OpenTapStepNode> Flatten(IEnumerable<OpenTapStepNode> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            foreach (var child in Flatten(node.Children))
            {
                yield return child;
            }
        }
    }

    private static PlanContractFinding Error(string code, string message, string? path = null)
        => new(PlanContractSeverity.Error, code, message, path);

    private static PlanContractFinding Warning(string code, string message, string? path = null)
        => new(PlanContractSeverity.Warning, code, message, path);
}

/// Shared stdout runner for HardwareTest --validate-plan and HardwareTest.PlanValidate.
public static class PlanContractCli
{
    public const int UsageExitCode = 2;

    public static int Run(
        IReadOnlyList<string> targets,
        AppSettings? settings,
        TextWriter output,
        bool trustConfiguredPluginDirectories = false)
        => Run(
            targets,
            output,
            new PlanContractOptions
            {
                Settings = settings,
                TrustConfiguredPluginDirectories = trustConfiguredPluginDirectories,
            });

    public static int Run(IReadOnlyList<string> targets, TextWriter output, PlanContractOptions options)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(options);
        if (targets.Count == 0 || targets.All(string.IsNullOrWhiteSpace))
        {
            output.WriteLine("Usage: pass a .TapPlan file or a directory of .TapPlan files.");
            output.WriteLine("HardwareTest --validate-plan <path>");
            output.WriteLine("HardwareTest.PlanValidate <path> [<path>...] [--strict] [--format text|json|sarif] [--opentap-plugin-dirs <dir>]");
            return UsageExitCode;
        }

        var batch = PlanContractValidator.Validate(
            targets.Where(t => !string.IsNullOrWhiteSpace(t)).ToList(),
            options);
        output.Write(PlanContractFormatWriter.Write(batch, options.Format));
        return PlanContractValidator.ExitCode(batch);
    }
}
