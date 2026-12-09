using HardwareTest.Core.Hardware;

namespace HardwareTest.Core.Settings;

/// Station defaults for a named serial instrument that explicitly opts in.
public sealed record StationSerialEndpoint(string Slot, string Address, int BaudRate = 115200, int TimeoutMilliseconds = 1000)
{
    public static StationSerialEndpoint[] Canonicalize(IEnumerable<StationSerialEndpoint>? source)
    {
        var slots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var addresses = new HashSet<string>(StringComparer.Ordinal);
        var endpoints = (source ?? []).Take(257).ToArray();
        if (endpoints.Length > 256) throw new InvalidDataException("A station can define up to 256 serial endpoints.");
        for (var index = 0; index < endpoints.Length; index++)
        {
            if (endpoints[index] is not { Slot.Length: > 0 and <= 120 } endpoint
                || endpoint.Slot != endpoint.Slot.Trim() || endpoint.Slot.Any(char.IsControl)
                || !slots.Add(endpoint.Slot) || endpoint.BaudRate is < 1 or > 4_000_000
                || endpoint.TimeoutMilliseconds is < 1 or > 60_000)
            {
                throw new InvalidDataException("Serial mappings need unique slot names, valid baud rates and timeouts of 1–60000 ms.");
            }

            var address = SerialEndpointOwnership.CanonicalEndpoint(endpoint.Address);
            if (!addresses.Add(address)) throw new InvalidDataException($"Serial endpoint '{address}' is assigned to multiple slots.");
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
