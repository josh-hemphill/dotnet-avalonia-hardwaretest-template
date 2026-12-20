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
        var consumers = new Dictionary<Instrument, List<string>>(ReferenceEqualityComparer.Instance);
        var resources = Collect(plan, serialEndpoints is not null, out var enabled, consumers);
        var slots = resources.Select(resource =>
            Describe(resource, stationContext, planId, serialEndpoints, scriptedNativeGpib, enabled.Contains(resource), consumers[resource])).ToArray();
        UpdateSharedDeviceWarnings(slots);
        return slots;
    }

    // Compare resolved declarations for one program. A selected run may use just one
    // of these slots, so only the execution overlay can reject the selection.
    public static void UpdateSharedDeviceWarnings(IEnumerable<OpenTapInstrumentSlot> slots)
    {
        foreach (var group in slots.Where(slot => slot.SharingKey.HasValue)
            .GroupBy(slot => slot.ResourceName, StringComparer.Ordinal))
        {
            var warning = SharedDeviceWarning(group.First(), group);
            foreach (var slot in group) slot.SharedDeviceWarning = warning;
        }
    }

    internal static string SharedDeviceWarning(OpenTapInstrumentSlot slot, IEnumerable<OpenTapInstrumentSlot> peers)
    {
        if (slot.SharingKey is not { } key) return string.Empty;
        var conflict = false;
        foreach (var peer in peers)
        {
            if (peer.ResourceName != slot.ResourceName || peer.SharingKey is not { } other) continue;
            if (key.Binding.TimeoutMilliseconds != other.Binding.TimeoutMilliseconds)
                return $"Registered slots sharing {slot.ResourceName} have different I/O timeouts. Match the timeouts or assign separate devices.";
            conflict |= key != other;
        }
        return conflict
            ? $"Registered slots sharing {slot.ResourceName} have incompatible device declarations. Match the device settings and execution policy or assign separate devices."
            : string.Empty;
    }

    internal static IReadOnlyList<Instrument> Collect(TestPlan plan, bool enabledSerialOnly, out HashSet<Instrument> enabled,
        Dictionary<Instrument, List<string>>? consumers = null)
    {
        enabled = new(ReferenceEqualityComparer.Instance);
        var seen = new HashSet<Instrument>(ReferenceEqualityComparer.Instance);
        var resources = new List<Instrument>();
        var named = new Dictionary<string, Plugins.Instruments.RegisteredInstrument>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in OpenTapStepTree.Flatten(plan))
        {
            var active = PlanDeviceOverlay.IsEnabled(step);
            foreach (var resource in InstrumentResourceAccess.CollectFromStep(step))
            {
                if (enabledSerialOnly && resource is IStationSerialResource && !active) continue;
                var slot = resource;
                if (resource is Plugins.Instruments.RegisteredInstrument registered && !named.TryAdd(resource.Name, registered))
                {
                    var previous = named[resource.Name];
                    if (previous.Binding != registered.Binding || previous.ExecutionPolicy != registered.ExecutionPolicy)
                        throw new InvalidOperationException($"Instrument slot '{resource.Name}' has conflicting saved declarations.");
                    slot = previous;
                }
                if (active) _ = enabled.Add(slot);
                if (seen.Add(slot)) resources.Add(slot);
                if (consumers is null) continue;
                if (!consumers.TryGetValue(slot, out var ids)) consumers.Add(slot, ids = []);
                ids.Add(step.Id.ToString());
            }
        }
        return resources;
    }

    internal static OpenTapInstrumentSlot Describe(Instrument resource, StationDeviceContext? context, string? planId,
        IReadOnlyDictionary<string, StationSerialEndpoint>? serialEndpoints, bool scriptedNativeGpib, bool enabled,
        List<string>? consumers = null)
    {
        DeviceSharingKey? sharingKey = null;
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
                }
                if (enabled && context is not null && !string.IsNullOrWhiteSpace(address))
                    sharingKey = new(binding, registered.ExecutionPolicy);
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
            ProjectedOverride = context?.IndependentAddressOverride(name),
            ConfigurationIssue = issue,
            StationIssueStepIds = consumers is not null && issue.Length != 0 && context is not null
                && resource is not IStationSerialResource
                && Describe(resource, null, null, null, false, enabled).ConfigurationIssue.Length == 0
                ? [.. consumers] : null,
            ConfigurationWarning = warning,
            SharingKey = sharingKey,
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
