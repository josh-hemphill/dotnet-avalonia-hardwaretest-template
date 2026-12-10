using System.Globalization;

namespace HardwareTest.Core.Hardware;

internal static class SerialEndpointAddress
{
    internal const int MaximumMappings = 256;

    internal static string ValidateMapping(string? slot, string? address, int baud, int timeout,
        HashSet<string> slots, HashSet<string> addresses)
    {
        if (slot is not { Length: > 0 and <= 120 } || slot != slot.Trim() || slot.Any(char.IsControl)
            || !slots.Add(slot) || baud is < 1 or > 4_000_000 || timeout is < 1 or > 60_000)
        {
            throw new InvalidDataException("Serial mappings need unique slot names, valid baud rates and timeouts of 1–60000 ms.");
        }

        var canonical = Canonicalize(address ?? string.Empty);
        if (!addresses.Add(canonical)) throw new InvalidDataException($"Serial endpoint '{canonical}' is assigned to multiple slots.");
        return canonical;
    }

    internal static string Canonicalize(string address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        if (address.Length > 256) throw new ArgumentException("Serial endpoint exceeds 256 characters.", nameof(address));
        if (address.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
            && uint.TryParse(address.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0
            && address[3..] == n.ToString(CultureInfo.InvariantCulture))
        {
            return "COM" + n.ToString(CultureInfo.InvariantCulture);
        }

        if (address.StartsWith("/dev/tty", StringComparison.Ordinal) && address.Length > 8
            && address[8..].All(char.IsAsciiLetterOrDigit))
        {
            return address;
        }

        throw new ArgumentException("Use an explicit COM<n> or /dev/tty endpoint; unresolved physical aliases are not accepted.", nameof(address));
    }
}
