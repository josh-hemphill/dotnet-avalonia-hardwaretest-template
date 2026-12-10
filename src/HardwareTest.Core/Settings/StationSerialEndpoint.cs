using HardwareTest.Core.Hardware;

namespace HardwareTest.Core.Settings;

/// Station defaults for a named serial instrument that explicitly opts in.
public sealed record StationSerialEndpoint(string Slot, string Address, int BaudRate = 115200, int TimeoutMilliseconds = 1000)
{
    public static StationSerialEndpoint[] Canonicalize(IEnumerable<StationSerialEndpoint>? source)
    {
        var slots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var addresses = new HashSet<string>(StringComparer.Ordinal);
        var endpoints = (source ?? []).Take(SerialEndpointAddress.MaximumMappings + 1).ToArray();
        if (endpoints.Length > SerialEndpointAddress.MaximumMappings) throw new InvalidDataException("A station can define up to 256 serial endpoints.");
        for (var index = 0; index < endpoints.Length; index++)
        {
            var endpoint = endpoints[index] ?? throw new InvalidDataException("A serial endpoint mapping is empty.");
            var address = SerialEndpointAddress.ValidateMapping(endpoint.Slot, endpoint.Address, endpoint.BaudRate,
                endpoint.TimeoutMilliseconds, slots, addresses);
            endpoints[index] = endpoint with { Address = address };
        }
        return [.. endpoints.OrderBy(endpoint => endpoint.Slot, StringComparer.OrdinalIgnoreCase)];
    }
}

/// Optional plugin contract. The host applies temporary station settings before resource
/// open and disposes the returned binding only after execution and resource close.
public interface IStationSerialResource
{
    /// A null slot keeps the instrument's authored settings.
    string? StationSerialSlot { get; }
    IDisposable ApplyStationSerialEndpoint(StationSerialEndpoint? endpoint, string stationDataDirectory);
}
