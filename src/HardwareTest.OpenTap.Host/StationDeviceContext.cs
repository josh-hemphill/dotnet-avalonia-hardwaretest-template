using System.Collections.Frozen;
using System.Globalization;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Plugins.Instruments;
using InstrumentComponents.Scpi;

namespace HardwareTest.OpenTap.Host;

/// <summary>Immutable declarations for one plan at one station. Construction and inspection
/// never initialize a provider, consult mutable global aliases, or open hardware.</summary>
public sealed class StationDeviceContext
{
    public string PlanId { get; }
    private readonly FrozenDictionary<string, NativeGpibEndpoint> _native;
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
        if (routes.Length > 256 || routes.Any(route => route is null || !NativeGpibAddress.TryParse(route.Address, out _, out _, out _)
            || route.MaxMessageBytes is < 1 or > 1000000))
        {
            throw new ArgumentException("Declare at most 256 bounded canonical native routes.");
        }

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
    private static FrozenDictionary<string, string> CopyNames(IReadOnlyDictionary<string, string>? values, StringComparer comparer)
    {
        if (values is null) return FrozenDictionary<string, string>.Empty;
        if (values.Count > 1024 || values.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Length > 1024 || pair.Key != pair.Key.Trim()
            || string.IsNullOrWhiteSpace(pair.Value) || pair.Value.Length > 1024 || pair.Value != pair.Value.Trim()))
        {
            throw new ArgumentException("Station names and addresses must be bounded nonblank declarations.");
        }

        return values.ToDictionary(pair => pair.Key, pair => pair.Value, comparer).ToFrozenDictionary(comparer);
    }
    internal string ResolveIndependentAddress(string slotName, string rawAddress) => _slots.GetValueOrDefault(slotName, rawAddress);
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
            var station = new DeviceBinding(route.DriverId, address, route.Channels ?? "", route.Outputs ?? "", route.Commissioning ?? "",
                SweepTimeoutMilliseconds: route.SweepTimeoutMilliseconds, UngatedZeroSpanNormalModeConfirmed: route.UngatedZeroSpanNormalModeConfirmed);
            return DeviceBindingSettings.Merge(raw with { Address = address }, station);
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
    {
        board = 0; primary = 0; secondary = null;
        var parts = address?.Split("::", StringSplitOptions.None);
        if (parts is not { Length: 3 or 4 } || parts[^1] != "INSTR" || !parts[0].StartsWith("GPIB", StringComparison.Ordinal)
            || !uint.TryParse(parts[0].AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out board)
            || parts[0] != FormattableString.Invariant($"GPIB{board}") || !Device(parts[1], out primary))
        {
            return false;
        }

        if (parts.Length == 4) { if (!Device(parts[2], out var value)) return false; secondary = value; }
        return true;
    }
    private static bool Device(string text, out byte value) => byte.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value)
        && value <= 30 && text == value.ToString(CultureInfo.InvariantCulture);
}
