using System.Collections.Frozen;
using System.Globalization;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Plugins.Instruments;
using InstrumentComponents.Scpi;

namespace HardwareTest.OpenTap.Host;

/// <summary>Immutable declarations for one plan at one station. Construction and inspection
/// never initialize a provider or open hardware. Resolution uses only the owned alias snapshot.</summary>
public sealed class StationDeviceContext
{
    public const int MaximumEntries = 1024;
    public static bool ValidStationNameOrAddress(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= 1024 && value == value.Trim();

    public string PlanId { get; }
    private readonly FrozenDictionary<string, NativeGpibEndpoint> _native;
    internal NativeGpibEndpoint? NativeRoute(string address) => _native.GetValueOrDefault(_aliases.GetValueOrDefault(address, address));
    private readonly FrozenDictionary<string, string> _slots;
    private readonly FrozenDictionary<string, string> _aliases;
    private readonly FrozenSet<uint> _boards;
    public StationDeviceContext(string planId, IEnumerable<NativeGpibEndpoint> nativeEndpoints,
        IReadOnlyDictionary<string, string>? slotAddresses = null, IReadOnlyDictionary<string, string>? approvedAliases = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(planId);
        ArgumentNullException.ThrowIfNull(nativeEndpoints);
        if (planId.Length > 1024) throw new ArgumentException("Plan identifier exceeds 1024 characters.", nameof(planId));
        PlanId = planId;
        var routes = nativeEndpoints.Take(257).ToArray();
        if (NativeGpibEndpoint.ValidationError(routes) is { } error) throw new ArgumentException(error, nameof(nativeEndpoints));

        _native = routes.ToDictionary(route => route.Address, StringComparer.Ordinal).ToFrozenDictionary(StringComparer.Ordinal);
        _boards = routes.Select(route => { _ = NativeGpibAddress.TryParse(route.Address, out var board, out _, out _); return board; }).ToFrozenSet();
        _slots = CopyNames(slotAddresses, StringComparer.OrdinalIgnoreCase);
        _aliases = CopyNames(approvedAliases, StringComparer.OrdinalIgnoreCase);
        foreach (var alias in _aliases)
        {
            if (alias.Key.StartsWith("GPIB", StringComparison.OrdinalIgnoreCase) || HostBusOwnership.IsClassifiedDeclaredAddress(alias.Key)
                || !HostBusOwnership.IsClassifiedDeclaredAddress(alias.Value) || (alias.Value.StartsWith("GPIB", StringComparison.OrdinalIgnoreCase)
                && !NativeGpibAddress.TryParse(alias.Value, out _, out _, out _)))
            {
                throw new ArgumentException("Aliases cannot shadow GPIB addresses or select noncanonical native routes.");
            }
        }
    }

    // Routes and aliases are immutable and already checked. Another program or slot
    // edit changes only the assigned addresses.
    private StationDeviceContext(StationDeviceContext station, string planId, IReadOnlyDictionary<string, string> slotAddresses)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(planId);
        if (planId.Length > 1024) throw new ArgumentException("Plan identifier exceeds 1024 characters.", nameof(planId));
        PlanId = planId;
        _native = station._native;
        _boards = station._boards;
        _aliases = station._aliases;
        _slots = CopyNames(slotAddresses, StringComparer.OrdinalIgnoreCase);
    }

    /// Explicit saved addresses only. Role hints are descriptive and cannot select hardware.
    public static IReadOnlyDictionary<string, string> SavedSlotAddresses(string planId, IEnumerable<PlanSlotOverride> overrides)
    {
        var slots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in overrides)
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(item.PlanId, planId) || string.IsNullOrWhiteSpace(item.Resource)
                || string.IsNullOrWhiteSpace(item.SlotName))
            {
                continue;
            }
            if (!slots.TryAdd(item.SlotName, item.Resource))
            {
                throw new ArgumentException($"Repeated station slot '{item.SlotName}' for program '{planId}'.");
            }
        }
        return CopyNames(slots, StringComparer.OrdinalIgnoreCase);
    }

    internal static StationDeviceContext ForStation(string planId, IEnumerable<NativeGpibEndpoint> routes,
        IReadOnlyDictionary<string, string> addresses)
        => new(planId, routes, addresses, HostBusOwnership.SnapshotApprovedAliases());

    internal StationDeviceContext ForPlan(string planId, IReadOnlyDictionary<string, string> addresses)
        => new(this, planId, addresses);

    internal StationDeviceContext WithAddress(string name, string? address)
    {
        var slots = new Dictionary<string, string>(_slots, StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(address)) _ = slots.Remove(name);
        else slots[name] = address.Trim();
        return ForPlan(PlanId, slots);
    }

    internal static StationDeviceContext ForDeployment(string planId, AppSettings settings)
    {
        var routes = settings.NativeGpibEndpoints;
        if (settings.PlanSlotOverrides.Any(item => StringComparer.OrdinalIgnoreCase.Equals(item.PlanId, planId)
            && !string.IsNullOrWhiteSpace(item.Resource) && string.IsNullOrWhiteSpace(item.SlotName)))
        {
            throw new ArgumentException($"A station override for program '{planId}' needs an explicit slot name.");
        }
        var context = ForStation(planId, routes, SavedSlotAddresses(planId, settings.PlanSlotOverrides));
        foreach (var route in routes)
        {
            try
            {
                var binding = RouteBinding(route);
                DeviceBindingSettings.Validate(binding);
                // A validated I/O timeout alone is a transport setting. The plan can supply the model.
                if (binding.DriverId.Length == 0 && binding.Commissioning.Length == 0
                    && binding.Channels.Length == 0 && binding.Outputs.Length == 0
                    && binding.SweepTimeoutMilliseconds is null && binding.UngatedZeroSpanNormalModeConfirmed is null)
                {
                    continue;
                }

                if (DeviceDriverCatalog.InspectConfiguredOperations(binding) is null)
                    throw new ArgumentException("Provide the driver and its required commissioning declaration.");
                RegisteredInstrument.ValidatePresentation(binding, DeviceExecutionPolicy.OwnedWorkflows, route.Address);
            }
            catch (Exception ex)
            {
                throw new ArgumentException($"Invalid native route {route.Address}. {ex.Message}", ex);
            }
        }
        return context;
    }

    // Published DeviceInstrument.Open always sends a concrete, clamped
    // budget, even if the plan omits its default. Other legacy VISA
    // instruments have no common timeout contract.
    internal string ResolveVisaAddress(string planId, string slot, global::OpenTap.Instrument instrument, string address)
    {
        int? timeout = null;
        for (var type = instrument.GetType(); type is not null; type = type.BaseType)
        {
            if (type.FullName != "InstrumentComponents.OpenTap.DeviceInstrument"
                || type.Assembly.GetName().Name != PublishedInstrumentComponents.PackageName)
            {
                continue;
            }

            if (type.GetProperty("IoTimeoutMilliseconds")?.GetValue(instrument) is not int requested)
            {
                throw new ArgumentException($"Slot '{slot}' does not expose its published I/O timeout.");
            }
            timeout = Math.Clamp(requested, IviVisaSessionFactory.MinIoTimeoutMilliseconds, IviVisaSessionFactory.MaxIoTimeoutMilliseconds);
            break;
        }

        var binding = Resolve(planId, slot, new("", address, TimeoutMilliseconds: timeout));
        if (timeout is null && binding.IoTimeoutSource == BindingSettingSource.Station)
        {
            throw new ArgumentException($"Slot '{slot}' cannot apply the station I/O timeout on {binding.Address}. "
                + "Clear ioTimeoutMilliseconds for this endpoint or use a registered or published instrument.");
        }
        return binding.Address;
    }

    internal static DeviceBinding RouteBinding(NativeGpibEndpoint route)
        => new(route.DriverId, route.Address, route.Channels, route.Outputs, route.Commissioning,
            TimeoutMilliseconds: route.IoTimeoutMilliseconds, SweepTimeoutMilliseconds: route.SweepTimeoutMilliseconds,
            UngatedZeroSpanNormalModeConfirmed: route.UngatedZeroSpanNormalModeConfirmed);

    private static FrozenDictionary<string, string> CopyNames(IReadOnlyDictionary<string, string>? values, StringComparer comparer)
    {
        if (values is null) return FrozenDictionary<string, string>.Empty;
        if (values.Count > MaximumEntries || values.Any(pair => !ValidStationNameOrAddress(pair.Key) || !ValidStationNameOrAddress(pair.Value)))
        {
            throw new ArgumentException("Station names and addresses must be nonblank, trimmed and at most 1024 characters. Use at most 1024 entries.");
        }

        return values.ToDictionary(pair => pair.Key, pair => pair.Value, comparer).ToFrozenDictionary(comparer);
    }
    internal string ResolveIndependentAddress(string slotName, string rawAddress) => _slots.GetValueOrDefault(slotName, rawAddress);
    internal string? IndependentAddressOverride(string slotName) => _slots.GetValueOrDefault(slotName);
    public DeviceBinding? ResolvePortable(string planId, string slotName, DeviceBinding raw)
    {
        if (!StringComparer.Ordinal.Equals(PlanId, planId)) throw new ArgumentException("Station context belongs to another plan.", nameof(planId));
        DeviceBindingSettings.Validate(raw);
        if (string.IsNullOrWhiteSpace(_slots.GetValueOrDefault(slotName, raw.Address))) return null;
        var effective = Resolve(planId, slotName, raw);
        return effective.UngatedZeroSpanSource == BindingSettingSource.Unspecified
            ? effective with { UngatedZeroSpanNormalModeConfirmed = null } : effective;
    }
    public DeviceBinding Resolve(string planId, string slotName, DeviceBinding raw)
    {
        if (!StringComparer.Ordinal.Equals(PlanId, planId)) throw new ArgumentException("Station context belongs to another plan.", nameof(planId));
        ArgumentException.ThrowIfNullOrWhiteSpace(slotName); DeviceBindingSettings.Validate(raw);
        var address = _slots.GetValueOrDefault(slotName, raw.Address);
        address = _aliases.GetValueOrDefault(address, address);
        if (string.IsNullOrWhiteSpace(address)) throw new ArgumentException($"Slot '{slotName}' needs a station address before running.");
        if (_native.TryGetValue(address, out var route))
        {
            return DeviceBindingSettings.Merge(raw with { Address = address }, RouteBinding(route));
        }
        // Validate each declared native route before any sharing. Normalization must
        // never turn a misspelled/unapproved route into another slot's approved route.
        var head = address.Split("::", 2)[0];
        if (head.StartsWith("GPIB", StringComparison.OrdinalIgnoreCase)
            && uint.TryParse(head.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out var board) && _boards.Contains(board))
        {
            throw new ArgumentException($"Slot '{slotName}' does not select an exact commissioned native GPIB route.");
        }

        if (_native.Count > 0 && !HostBusOwnership.IsClassifiedDeclaredAddress(address))
            throw new ArgumentException($"Slot '{slotName}' selects an unclassified address while native boards are declared.");
        var canonical = HostBusOwnership.CanonicalDeclaredEndpoint(address);
        return DeviceBindingSettings.Merge(raw with { Address = canonical }, new("", canonical));
    }
    public MessageCapabilities? Capabilities(string effectiveAddress) => _native.TryGetValue(effectiveAddress, out var route)
        ? new(route.MaxMessageBytes, EndOfMessage: true, RawMessages: true, StatusByte: true, AddressedClear: true, BoundedQueries: true, ExclusiveSession: true) : null;
}

internal static class NativeGpibAddress
{
    internal static bool TryParse(string? address, out uint board, out byte primary, out byte? secondary)
        => NativeGpibEndpoint.TryParseAddress(address, out board, out primary, out secondary);
}
