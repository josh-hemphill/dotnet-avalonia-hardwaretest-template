using System.Globalization;
using System.Runtime.CompilerServices;
using HardwareTest.OpenTap.Plugins.Instruments;
using OpenTap;

namespace HardwareTest.Authoring;

public static partial class AuthoringInstrumentCatalog
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static AuthoringInstrumentAdapter RegisteredAdapter() => new(DeviceDriverCatalog.RegisteredTypeId,
        "Registered vendor device", LibraryPackage, "HardwareTest.OpenTap.Plugins.Instruments.dll", ["VisaAddress"],
        ["DriverId", "IoTimeoutMilliseconds", "Channels", "Outputs", "Commissioning", "ExecutionPolicy", "SweepTimeoutMilliseconds", "UngatedZeroSpanNormalModeConfirmed"],
        DeviceDriverCatalog.OperationNames.Select(operation => "Device." + operation).Concat(new[] { AuthoringFunctionIds.WorkflowScalarSeries, AuthoringFunctionIds.WorkflowDcPolling, AuthoringFunctionIds.WorkflowScopeCapture, AuthoringFunctionIds.WorkflowZeroSpan }).ToArray(),
        true, true, ConstructRegistered, SerializeRegistered)
    {
        Description = "Choose Keysight / Agilent / HP, Keithley, Rigol, Siglent or Tektronix. All capabilities of a multifunction device share one resource and connection. Software preview; hardware qualification is pending."
    };

    public static void EnsureCompatible(InstrumentRef instrument, string functionId, Func<DeviceBinding, DeviceBinding>? stationResolver = null)
    {
        EnsureCompatible(instrument.TypeId, functionId);
        if (instrument.TypeId != DeviceDriverCatalog.RegisteredTypeId) return;
        ValidateRegisteredCompatibility(instrument, functionId, stationResolver);
    }

    /// <summary>Pure model/configuration compatibility only. Does not grant plugin availability,
    /// opened support or physical authority. A supplied station resolver must be passive and return the presence-aware merged binding.</summary>
    public static void ValidateRegisteredCompatibility(InstrumentRef instrument, string functionId, Func<DeviceBinding, DeviceBinding>? stationResolver = null)
    {
        if (instrument.TypeId != DeviceDriverCatalog.RegisteredTypeId) throw new ArgumentException("Choose a registered device binding.");
        var operation = functionId switch
        {
            AuthoringFunctionIds.BasicIdentityCheck or AuthoringFunctionIds.IcIdentityQuery => "QueryIdentity",
            AuthoringFunctionIds.BasicSafeShutdown or AuthoringFunctionIds.IcSafeShutdown => "Shutdown",
            _ when functionId.StartsWith("Device.", StringComparison.Ordinal) => functionId[7..],
            _ => functionId
        };
        try
        {
            var resource = (RegisteredInstrument)ConstructRegistered(instrument);
            var raw = DeviceBindingFor(instrument);
            var binding = stationResolver?.Invoke(raw) ?? raw;
            DeviceBindingSettings.Validate(binding);
            if (functionId.StartsWith("Workflow.", StringComparison.Ordinal) && resource.ExecutionPolicy != DeviceExecutionPolicy.OwnedWorkflows)
                throw new AuthoringWorkspaceException("Owned composite steps require execution policy OwnedWorkflows; migrate this resource explicitly.");
            if (resource.ExecutionPolicy == DeviceExecutionPolicy.OwnedWorkflows && functionId.StartsWith("Device.", StringComparison.Ordinal)
                && InstrumentComponents.Workflows.CatalogLifecycles.Role(Enum.Parse<InstrumentComponents.Drivers.Catalog.CatalogOperation>(operation)) is not
                    (InstrumentComponents.Workflows.CatalogLifecycleRole.Atomic or InstrumentComponents.Workflows.CatalogLifecycleRole.Configuration or InstrumentComponents.Workflows.CatalogLifecycleRole.ExplicitRetirement))
            {
                throw new AuthoringWorkspaceException("This operation is session-managed; select a composite or use an explicit manual reservation.");
            }

            if (string.IsNullOrWhiteSpace(binding.DriverId)) return; // Model remains unresolved; lifecycle policy is already checked.
            var model = DeviceDriverCatalog.Find(binding.DriverId);
            var needsUngated = functionId == AuthoringFunctionIds.WorkflowZeroSpan || operation is "SpectrumAnalyzerCaptureTimeTrace" or "SpectrumAnalyzerFetchCompletedTimeTrace";
            if (needsUngated && binding.UngatedZeroSpanNormalModeConfirmed == false)
                throw new AuthoringWorkspaceException("Configured ungated zero-span authority is explicitly denied or unavailable at the selected station.");
            var configured = DeviceDriverCatalog.InspectConfiguredOperations(binding);
            var unresolvedUngated = stationResolver is null && raw.UngatedZeroSpanNormalModeConfirmed is null;
            bool AwaitingAuthority(string name)
            {
                return unresolvedUngated && model.Operations.Contains(name, StringComparer.Ordinal)
                && name is "SpectrumAnalyzerCaptureTimeTrace" or "SpectrumAnalyzerFetchCompletedTimeTrace";
            }

            if (functionId.StartsWith("Workflow.", StringComparison.Ordinal))
            {
                var required = functionId switch
                {
                    AuthoringFunctionIds.WorkflowScalarSeries => ScalarCandidates(model.Operations),
                    AuthoringFunctionIds.WorkflowDcPolling => [.. DeviceWorkflowOperations.DcPolling],
                    AuthoringFunctionIds.WorkflowScopeCapture => [.. DeviceWorkflowOperations.ScopeCapture],
                    AuthoringFunctionIds.WorkflowZeroSpan => [.. DeviceWorkflowOperations.ZeroSpan],
                    _ => throw new AuthoringWorkspaceException("Unknown workflow function."),
                };
                var absentFromModel = required.Except(model.Operations, StringComparer.Ordinal).ToArray();
                if (absentFromModel.Length != 0) throw new AuthoringWorkspaceException("Device model envelope lacks workflow operations: " + string.Join(", ", absentFromModel));
                var missing = required.Except(configured ?? required, StringComparer.Ordinal).Where(name => !AwaitingAuthority(name)).ToArray();
                if (missing.Length != 0) throw new AuthoringWorkspaceException("Configured device inventory or authority lacks workflow operations: " + string.Join(", ", missing));
                return;
            }
            if (!model.Operations.Contains(operation, StringComparer.Ordinal) || (configured is not null && !configured.Contains(operation, StringComparer.Ordinal) && !AwaitingAuthority(operation)))
                throw new AuthoringWorkspaceException($"{model.DisplayName} does not advertise {operation} for the configured inventory.");
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or InstrumentComponents.Drivers.DriverException)
        { throw new AuthoringWorkspaceException(error.Message); }
    }

    private static string[] ScalarCandidates(IReadOnlyList<string> modelOperations)
    {
        var eligible = modelOperations.Any(name =>
            Enum.TryParse<InstrumentComponents.Drivers.Catalog.CatalogOperation>(name, out var operation)
            && InstrumentComponents.Drivers.Catalog.OperationDescriptions.Describe(operation).Result == InstrumentComponents.Drivers.Catalog.ReplyKind.Quantity
            && InstrumentComponents.Workflows.CatalogLifecycles.Role(operation) == InstrumentComponents.Workflows.CatalogLifecycleRole.Atomic);
        if (!eligible) throw new AuthoringWorkspaceException("Device envelope has no atomic quantity operation for scalar-series sampling. Select the actual supported operation and physical unit in the step settings.");
        return [];
    }

    internal static DeviceBinding DeviceBindingFor(InstrumentRef instrument) => new(
        instrument.Settings.GetValueOrDefault("DriverId") ?? string.Empty, instrument.VisaAddress,
        instrument.Settings.GetValueOrDefault("Channels") ?? string.Empty, instrument.Settings.GetValueOrDefault("Outputs") ?? string.Empty,
        instrument.Settings.GetValueOrDefault("Commissioning") ?? string.Empty,
        TimeoutMilliseconds: instrument.Settings.TryGetValue("IoTimeoutMilliseconds", out var io) ? int.Parse(io, CultureInfo.InvariantCulture) : 5000,
        SweepTimeoutMilliseconds: NullableInt(instrument.Settings, "SweepTimeoutMilliseconds"),
        UngatedZeroSpanNormalModeConfirmed: NullableBool(instrument.Settings, "UngatedZeroSpanNormalModeConfirmed"));

    private static Instrument ConstructRegistered(InstrumentRef slot)
    {
        var raw = DeviceBindingFor(slot);
        DeviceBindingSettings.Validate(raw);
        var id = raw.DriverId;
        if (!string.IsNullOrWhiteSpace(id)) _ = DeviceDriverCatalog.Find(id);
        var timeout = raw.TimeoutMilliseconds;
        if (timeout is < 100 or > 120000) throw new FormatException("I/O timeout must be between 100 and 120000 milliseconds.");
        return new RegisteredInstrument
        {
            Name = slot.SlotName,
            DriverId = id,
            VisaAddress = slot.VisaAddress,
            IoTimeoutMilliseconds = timeout,
            SweepTimeoutMilliseconds = raw.SweepTimeoutMilliseconds,
            UngatedZeroSpanNormalModeConfirmed = raw.UngatedZeroSpanNormalModeConfirmed,
            Channels = slot.Settings.GetValueOrDefault("Channels") ?? string.Empty,
            Outputs = slot.Settings.GetValueOrDefault("Outputs") ?? string.Empty,
            Commissioning = slot.Settings.GetValueOrDefault("Commissioning") ?? string.Empty,
            ExecutionPolicy = slot.Settings.TryGetValue("ExecutionPolicy", out var policy)
                && Enum.TryParse<DeviceExecutionPolicy>(policy, ignoreCase: false, out var parsed) && Enum.IsDefined(parsed)
                ? parsed : !slot.Settings.ContainsKey("ExecutionPolicy") ? DeviceExecutionPolicy.LegacySeparateCalls
                : throw new FormatException("Unknown execution policy.")
        };
    }

    private static int? NullableInt(IReadOnlyDictionary<string, string> settings, string name)
        => !settings.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value) ? null : int.Parse(value, CultureInfo.InvariantCulture);
    private static bool? NullableBool(IReadOnlyDictionary<string, string> settings, string name)
        => !settings.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value) ? null : bool.Parse(value);

    private static InstrumentRef SerializeRegistered(Instrument resource)
    {
        var instrument = (RegisteredInstrument)resource;
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DriverId"] = instrument.DriverId,
            ["IoTimeoutMilliseconds"] = instrument.IoTimeoutMilliseconds.ToString(CultureInfo.InvariantCulture),
            ["Channels"] = instrument.Channels,
            ["Outputs"] = instrument.Outputs,
            ["Commissioning"] = instrument.Commissioning,
            ["ExecutionPolicy"] = instrument.ExecutionPolicy.ToString(),
        };
        if (instrument.SweepTimeoutMilliseconds is { } sweep) settings["SweepTimeoutMilliseconds"] = sweep.ToString(CultureInfo.InvariantCulture);
        if (instrument.UngatedZeroSpanNormalModeConfirmed is { } ungated) settings["UngatedZeroSpanNormalModeConfirmed"] = ungated.ToString();
        return new(instrument.Name, DeviceDriverCatalog.RegisteredTypeId, instrument.VisaAddress) { Settings = settings };
    }
}
