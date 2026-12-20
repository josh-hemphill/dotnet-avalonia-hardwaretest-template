using System.Collections.Frozen;
using System.Reflection;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Plugins.Instruments;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

// Timeout provenance belongs to each logical slot. All other effective
// binding fields and the execution policy must match for a shared owner.
internal readonly record struct DeviceSharingKey
{
    internal DeviceSharingKey(DeviceBinding binding, DeviceExecutionPolicy policy)
    {
        Binding = binding with { IoTimeoutSource = BindingSettingSource.Unspecified };
        Policy = policy;
    }

    internal DeviceBinding Binding { get; }
    internal DeviceExecutionPolicy Policy { get; }
}

/// <summary>A validated, temporary execution view. Disposal belongs to the actual
/// engine owner after result consumers and resource close, never a canceled waiter.</summary>
internal sealed class PlanDeviceOverlay : IDisposable
{
    private readonly List<Action> _restore = [];
    internal IReadOnlyList<RegisteredInstrument> RegisteredOwners { get; private init; } = [];
    internal Guid Owner { get; } = Guid.NewGuid();
    internal IReadOnlyDictionary<Guid, string> AuthoredSlots { get; }
    private PlanDeviceOverlay(IReadOnlyDictionary<Guid, string> slots) => AuthoredSlots = slots;
    internal static PlanDeviceOverlay Apply(TestPlan plan, StationDeviceContext context,
        IReadOnlyDictionary<string, StationSerialEndpoint>? serialEndpoints = null, bool scriptedNativeGpib = false, string? stationDataDirectory = null)
        => Prepare(plan, context, serialEndpoints, scriptedNativeGpib, stationDataDirectory, inspectOnly: false);

    // Reuse ownership, address and override checks for custom steps and legacy VISA
    // resources without applying any overlays, setting properties or opening devices.
    internal static void ValidateVisaBindings(TestPlan plan, StationDeviceContext context)
    {
        using var inspection = Prepare(plan, context, null, false, null, inspectOnly: true);
    }

    private static PlanDeviceOverlay Prepare(TestPlan plan, StationDeviceContext context,
        IReadOnlyDictionary<string, StationSerialEndpoint>? serialEndpoints, bool scriptedNativeGpib,
        string? stationDataDirectory, bool inspectOnly)
    {
        var references = new List<(ITestStep Step, PropertyInfo Property, Instrument Resource, string Slot, DeviceBinding? Binding)>();
        var serial = new Dictionary<IStationSerialResource, StationSerialEndpoint?>(ReferenceEqualityComparer.Instance);
        var claimedSerial = new Dictionary<string, IStationSerialResource>(StringComparer.Ordinal);
        var legacy = new Dictionary<Instrument, string>(ReferenceEqualityComparer.Instance);
        var legacyVisa = new Dictionary<string, Instrument>(StringComparer.Ordinal);
        var logical = new Dictionary<Guid, string>();
        foreach (var step in OpenTapStepTree.Flatten(plan).Where(IsEnabled))
        {
            foreach (var property in step.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(property => typeof(Instrument).IsAssignableFrom(property.PropertyType) && property.CanRead && property.GetIndexParameters().Length == 0))
            {
                if (property.GetValue(step) is not Instrument resource) continue;
                var addressProperty = InstrumentResourceAccess.ResourceProperty(resource);
                if (addressProperty is null && resource is not IStationSerialResource) continue;
                if (inspectOnly && (resource is IStationSerialResource || !InstrumentResourceAccess.UsesVisaAddress(resource))) continue;
                var slot = string.IsNullOrWhiteSpace(resource.Name) ? resource.GetType().Name : resource.Name;
                if (resource.IsConnected) throw new InvalidOperationException($"Slot '{slot}' is already open outside this run.");
                if (resource is IStationSerialResource serialResource)
                {
                    var raw = InstrumentResourceAccess.GetResource(resource);
                    var address = context.ResolveIndependentAddress(slot, raw);
                    if (serialResource.StationSerialSlot is { Length: > 0 } serialSlot)
                    {
                        if (serialEndpoints is null || !serialEndpoints.TryGetValue(serialSlot, out var endpoint))
                            throw new InvalidOperationException($"Configure the serial station slot '{serialSlot}' before running.");
                        if (SerialMappingIssue(serialResource, endpoint, scriptedNativeGpib, context.IndependentAddressOverride(slot)) is { } issue)
                            throw new InvalidOperationException(issue);
                        ClaimSerial(endpoint.Address, serialResource);
                        serial[serialResource] = endpoint;
                        continue;
                    }
                    if (scriptedNativeGpib && !address.StartsWith("MOCK::", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Serial resource '{slot}' needs an explicit mock address for scripted native GPIB.");
                    if (addressProperty is null) continue;
                    if (scriptedNativeGpib && StationSerialEndpoint.IsMockAddress(address))
                        ClaimSerial(address.ToUpperInvariant(), serialResource);
                    if (stationDataDirectory is not null) serial[serialResource] = null;
                }
                if (resource is RegisteredInstrument registered)
                {
                    var binding = context.Resolve(context.PlanId, slot, registered.Binding);
                    if (inspectOnly && (step is not IRegisteredDeviceValidationStep typed || !ReferenceEquals(typed.Instrument, registered)))
                    {
                        if (DeviceDriverCatalog.InspectConfiguredOperations(binding) is null)
                        {
                            throw new ArgumentException($"Slot '{slot}' needs a driver and its required commissioning.");
                        }
                        RegisteredInstrument.ValidatePresentation(binding, registered.ExecutionPolicy, slot);
                    }
                    references.Add((step, property, resource, slot, binding));
                    if (step is IRegisteredDeviceStep) logical[step.Id] = slot;
                }
                else
                {
                    var raw = InstrumentResourceAccess.GetResource(resource);
                    var address = InstrumentResourceAccess.UsesVisaAddress(resource)
                        ? context.ResolveVisaAddress(context.PlanId, slot, resource, raw) : context.ResolveIndependentAddress(slot, raw);
                    if (legacy.TryGetValue(resource, out var previous) && previous != address) throw new InvalidOperationException($"Slot '{slot}' has conflicting overrides.");
                    if (address != raw && !InstrumentResourceAccess.HasWritableResourceProperty(resource))
                        throw new InvalidOperationException($"Slot '{slot}' has a read-only selected address and cannot be rebound safely.");
                    legacy[resource] = address;
                    if (InstrumentResourceAccess.UsesVisaAddress(resource))
                    {
                        if (legacyVisa.TryGetValue(address, out var duplicate) && !ReferenceEquals(duplicate, resource))
                            throw new InvalidOperationException("Distinct legacy VISA resources cannot share a physical endpoint; use one registered owner.");
                        legacyVisa[address] = resource;
                    }
                }
            }
        }

        void ClaimSerial(string address, IStationSerialResource resource)
        {
            if (claimedSerial.TryGetValue(address, out var other) && !ReferenceEquals(other, resource))
                throw new InvalidOperationException($"Distinct serial resources cannot share endpoint '{address}'.");
            claimedSerial[address] = resource;
        }

        var replacements = new List<(object Target, PropertyInfo Property, Instrument Original, Instrument Replacement)>();
        var existingOwners = new List<(RegisteredInstrument Owner, DeviceBinding Binding,
            FrozenDictionary<string, BindingSettingSource> TimeoutSources)>();
        foreach (var group in references.GroupBy(item => item.Binding!.Address, StringComparer.Ordinal))
        {
            var first = group.First();
            var key = new DeviceSharingKey(first.Binding!, ((RegisteredInstrument)first.Resource).ExecutionPolicy);
            var sources = new Dictionary<string, BindingSettingSource>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in group)
            {
                var binding = item.Binding!;
                if (new DeviceSharingKey(binding, ((RegisteredInstrument)item.Resource).ExecutionPolicy) != key
                    || (sources.TryGetValue(item.Slot, out var previous) && previous != binding.IoTimeoutSource))
                {
                    throw new InvalidOperationException($"Effective endpoint '{group.Key}' has incompatible per-slot device declarations.");
                }
                sources[item.Slot] = binding.IoTimeoutSource;
            }
            if (legacyVisa.ContainsKey(group.Key)) throw new InvalidOperationException("An endpoint cannot mix registered and legacy owners.");
            var fixedResources = group.Where(item => !item.Property.CanWrite).Select(item => item.Resource).Distinct<Instrument>(ReferenceEqualityComparer.Instance).ToArray();
            if (fixedResources.Length > 1) throw new InvalidOperationException("Two distinct read-only instrument references cannot share one physical owner. Expose a rebindable slot.");
            if (inspectOnly) continue;
            var owner = fixedResources.Length == 1 ? (RegisteredInstrument)fixedResources[0] : ((RegisteredInstrument)first.Resource).CreateRunOwner(first.Binding!);
            var ownerBinding = fixedResources.Length == 1
                ? group.First(item => ReferenceEquals(item.Resource, owner)).Binding!
                : first.Binding!;
            existingOwners.Add((owner, ownerBinding, sources.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)));
            foreach (var item in group.Where(item => item.Property.CanWrite)) replacements.Add((item.Step, item.Property, item.Resource, owner));
        }
        var overlay = new PlanDeviceOverlay(logical.ToFrozenDictionary())
        {
            RegisteredOwners = existingOwners.Select(item => item.Owner).ToArray()
        };
        if (inspectOnly) return overlay;
        try
        {
            foreach (var (resource, endpoint) in serial)
            {
                overlay._restore.Add(resource.ApplyStationSerialEndpoint(endpoint, stationDataDirectory
                    ?? throw new InvalidOperationException("A serial station binding requires a station data directory.")).Dispose);
            }
            foreach (var item in existingOwners) overlay._restore.Add(item.Owner.ComposeExistingRunOwner(item.Binding, overlay.Owner, item.TimeoutSources));
            foreach (var (Target, Property, Original, Replacement) in replacements)
            {
                overlay._restore.Add(() => Property.SetValue(Target, Original));
                Property.SetValue(Target, Replacement);
            }
            foreach (var item in legacy)
            {
                var original = InstrumentResourceAccess.GetResource(item.Key);
                if (original == item.Value) continue;
                overlay._restore.Add(() => { if (!InstrumentResourceAccess.TrySetResource(item.Key, original)) throw new InvalidOperationException("Cannot restore the original resource address."); });
                if (!InstrumentResourceAccess.TrySetResource(item.Key, item.Value)) throw new InvalidOperationException("Cannot apply the station address to this resource.");
            }
            return overlay;
        }
        catch (Exception primary)
        {
            try { overlay.Dispose(); }
            catch (Exception cleanup) { throw new PlanBindingRestoreException("Run binding failed and restoration also failed.", new AggregateException(primary, cleanup)); }
            throw;
        }
    }
    internal static bool IsEnabled(ITestStep step)
    {
        if (!step.Enabled) return false;
        for (var parent = step.Parent; parent is ITestStep ancestor; parent = ancestor.Parent)
            if (!ancestor.Enabled) return false;
        return true;
    }

    internal static string? SerialMappingIssue(IStationSerialResource resource, StationSerialEndpoint endpoint, bool scriptedNativeGpib, string? addressOverride)
    {
        var comparison = endpoint.Address.StartsWith("/dev/", StringComparison.Ordinal) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (addressOverride is not null && !string.Equals(addressOverride, endpoint.Address, comparison))
            return $"Serial slot '{endpoint.Slot}' conflicts with the run's address override.";
        if (!StationSerialEndpoint.IsMockAddress(endpoint.Address))
            return scriptedNativeGpib ? $"Serial station slot '{endpoint.Slot}' needs a mock mapping for scripted native GPIB." : null;
        if (!scriptedNativeGpib) return $"Serial station slot '{endpoint.Slot}' needs an approved native GPIB simulation for mock mapping.";
        return resource.SupportsMockSerialEndpoint(endpoint.Address) ? null
            : $"The serial resource assigned to '{endpoint.Slot}' has no mock provider for '{endpoint.Address}'.";
    }
    public void Dispose()
    {
        List<Exception>? failures = null;
        for (var index = _restore.Count - 1; index >= 0; index--)
            try { _restore[index](); _restore.RemoveAt(index); } catch (Exception error) { (failures ??= []).Add(error); }
        if (failures is not null) throw new PlanBindingRestoreException("Run binding restoration failed.", new AggregateException(failures));
    }
}

internal sealed class PlanBindingRestoreException(string message, Exception inner) : Exception(message, inner);
