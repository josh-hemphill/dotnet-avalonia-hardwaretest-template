using HardwareTest.Core.Settings;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

/// Builds instrument slot metadata from a plan without binding the live OpenTAP session.
public static class InstrumentSlotCollector
{
    public static IReadOnlyList<OpenTapInstrumentSlot> FromPlan(TestPlan plan, StationDeviceContext? stationContext = null, string? planId = null)
        => FromPlan(plan, stationContext, planId, null, false);

    public static IReadOnlyList<OpenTapInstrumentSlot> FromPlan(TestPlan plan, StationDeviceContext? stationContext, string? planId,
        IReadOnlyDictionary<string, StationSerialEndpoint>? serialEndpoints, bool scriptedNativeGpib)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (stationContext is not null) ArgumentException.ThrowIfNullOrWhiteSpace(planId);
        var resources = Collect(plan, serialEndpoints is not null, out var enabled);
        var slots = resources.Select(resource =>
            Describe(resource, stationContext, planId, serialEndpoints, scriptedNativeGpib, enabled.Contains(resource))).ToArray();
        UpdateSharedTimeoutWarnings(slots);
        return slots;
    }

    // Compare resolved budgets for one program. A selected run may use just one
    // of these slots, so only the execution overlay can reject the selection.
    public static void UpdateSharedTimeoutWarnings(IEnumerable<OpenTapInstrumentSlot> slots)
    {
        foreach (var group in slots.Where(slot => slot.RegisteredIoTimeoutMilliseconds.HasValue)
            .GroupBy(slot => slot.ResourceName, StringComparer.Ordinal))
        {
            var conflict = HasTimeoutConflict(group.First(), group);
            foreach (var slot in group) slot.SharedTimeoutConflict = conflict;
        }
    }

    internal static bool HasTimeoutConflict(OpenTapInstrumentSlot slot, IEnumerable<OpenTapInstrumentSlot> peers)
        => slot.RegisteredIoTimeoutMilliseconds is { } timeout && peers.Any(other =>
            other.ResourceName == slot.ResourceName && other.RegisteredIoTimeoutMilliseconds is { } value && value != timeout);

    internal static IReadOnlyList<Instrument> Collect(TestPlan plan, bool enabledSerialOnly, out HashSet<Instrument> enabled)
    {
        enabled = new HashSet<Instrument>(InstrumentResourceAccess.CollectFromSteps(
            OpenTapStepTree.Flatten(plan).Where(PlanDeviceOverlay.IsEnabled)), ReferenceEqualityComparer.Instance);
        var resources = new List<Instrument>(); var named = new Dictionary<string, Plugins.Instruments.RegisteredInstrument>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in InstrumentResourceAccess.CollectFromPlan(plan))
        {
            if (enabledSerialOnly && resource is IStationSerialResource && !enabled.Contains(resource)) continue;
            if (resource is Plugins.Instruments.RegisteredInstrument registered)
            {
                if (named.TryGetValue(resource.Name, out var previous))
                {
                    if (previous.Binding != registered.Binding || previous.ExecutionPolicy != registered.ExecutionPolicy)
                        throw new InvalidOperationException($"Instrument slot '{resource.Name}' has conflicting saved declarations.");
                    if (enabled.Contains(registered)) _ = enabled.Add(previous);
                    continue;
                }
                named.Add(resource.Name, registered);
            }
            resources.Add(resource);
        }
        return resources;
    }

    internal static OpenTapInstrumentSlot Describe(Instrument resource, StationDeviceContext? context, string? planId,
        IReadOnlyDictionary<string, StationSerialEndpoint>? serialEndpoints, bool scriptedNativeGpib, bool enabled)
    {
        int? timeout = null;
        var name = string.IsNullOrWhiteSpace(resource.Name) ? resource.GetType().Name : resource.Name;
        var issue = string.Empty; var warning = string.Empty; bool? identity = null;
        var rawAddress = InstrumentResourceAccess.GetResource(resource);
        var address = context?.ResolveIndependentAddress(name, rawAddress) ?? rawAddress;
        var driver = (resource as Plugins.Instruments.RegisteredInstrument)?.DriverId;
        if (resource is Plugins.Instruments.RegisteredInstrument registered)
        {
            try
            {
                var binding = context?.ResolvePortable(planId!, name, registered.Binding) ?? registered.Binding;
                driver = binding.DriverId; address = binding.Address;
                var configured = Plugins.Instruments.DeviceDriverCatalog.InspectConfiguredOperations(binding);
                if (configured is null)
                {
                    warning = "Station inventory or commissioning remains unresolved.";
                }
                else
                {
                    var operations = context?.Capabilities(binding.Address) is { } capabilities
                        ? Plugins.Instruments.DeviceDriverCatalog.TransportOperations(binding, capabilities)
                        : Plugins.Instruments.DeviceDriverCatalog.ManagedTextOperations(binding);
                    identity = !string.IsNullOrWhiteSpace(address) && operations?.Contains("QueryIdentity", StringComparer.Ordinal) == true;
                    if (enabled && context is not null && !string.IsNullOrWhiteSpace(address)) timeout = binding.TimeoutMilliseconds;
                }
            }
            catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or InstrumentComponents.Drivers.DriverException)
            { issue = error.Message; }
        }
        if (serialEndpoints is not null && resource is IStationSerialResource { StationSerialSlot.Length: > 0 } serial)
        {
            if (serialEndpoints.TryGetValue(serial.StationSerialSlot!, out var endpoint))
            {
                address = endpoint.Address;
                issue = PlanDeviceOverlay.SerialMappingIssue(serial, endpoint, scriptedNativeGpib, context?.IndependentAddressOverride(name)) ?? string.Empty;
            }
            else
            {
                address = string.Empty;
                issue = $"Configure the serial station slot '{serial.StationSerialSlot}' before running.";
            }
        }
        else if (resource is not Plugins.Instruments.RegisteredInstrument && context is not null)
        {
            try
            {
                if (InstrumentResourceAccess.UsesVisaAddress(resource) && !string.IsNullOrWhiteSpace(address))
                    address = context.ResolveVisaAddress(planId!, name, resource, rawAddress);
                if (address != rawAddress && !InstrumentResourceAccess.HasWritableResourceProperty(resource))
                    issue = "The selected address is read-only and cannot be rebound safely.";
            }
            catch (ArgumentException error) { issue = error.Message; }
        }
        var model = driver is null ? null : Plugins.Instruments.DeviceDriverCatalog.All.FirstOrDefault(info => info.Id == driver);
        return new()
        {
            Name = name,
            TypeName = driver is null ? resource.GetType().Name : (model?.Summary ?? driver) + " · " + PublishedInstrumentComponents.BundledVersion,
            RoleHint = model?.Families ?? GuessRole(name),
            ResourceName = address,
            ConfigurationIssue = issue,
            ConfigurationWarning = warning,
            RegisteredIoTimeoutMilliseconds = timeout,
            SupportsIdentityQuery = resource is IStationSerialResource ? false : identity,
            StationSerialSlot = (resource as IStationSerialResource)?.StationSerialSlot
        };
    }

    /// Materializes a catalog entry as an in-memory plan (no session mutation).
    public static TestPlan CreatePlan(ProgramCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        OpenTapPluginSearch.SearchSerialized();

        return entry.LoadKind switch
        {
            ProgramLoadKind.FactorySample => SampleProgramFactory.Create(),
            ProgramLoadKind.FactoryBoardDemo => BoardDemoProgramFactory.Create(),
            ProgramLoadKind.FactorySweepDemo => SweepDemoProgramFactory.Create(),
            ProgramLoadKind.FactoryTimingDemo => TimingDemoProgramFactory.Create(),
            ProgramLoadKind.FactoryEnvelopeSweepDemo => EnvelopeSweepDemoProgramFactory.Create(),
            ProgramLoadKind.FactoryStationHealthDemo => StationHealthDemoProgramFactory.Create(),
            ProgramLoadKind.TapPlanFile => LoadTapPlanFile(entry.Path),
            _ => throw new ArgumentOutOfRangeException(nameof(entry), entry.LoadKind, "Unknown program load kind."),
        };
    }

    private static TestPlan LoadTapPlanFile(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Test plan not found.", path);
        }

        var plan = TestPlan.Load(path);
        LogicalInstrumentBindings.Canonicalize(plan, path);
        return plan;
    }

    private static string GuessRole(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "dmm";
        }

        var n = name.Trim().ToLowerInvariant();
        if (n.Contains("scope", StringComparison.Ordinal))
        {
            return "scope";
        }

        if (n.Contains("supply", StringComparison.Ordinal) || n.Contains("psu", StringComparison.Ordinal))
        {
            return "psu";
        }

        return "dmm";
    }
}
