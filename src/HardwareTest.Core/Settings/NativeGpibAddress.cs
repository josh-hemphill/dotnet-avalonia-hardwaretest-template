using System.Globalization;

namespace HardwareTest.Core.Settings;

internal static class NativeGpibAddress
{
    public static string? ValidationError(IEnumerable<(string? Address, int MaxMessageBytes)> endpoints)
    {
        var addresses = new HashSet<string>(StringComparer.Ordinal);
        var row = 0;
        foreach (var (address, maxMessageBytes) in endpoints)
        {
            row++;
            if (!TryParse(address, out _, out _, out _))
                return $"Native GPIB endpoint {row} needs a canonical GPIB<n>::<primary>[::<secondary>]::INSTR address (device addresses 0–30).";
            if (!addresses.Add(address!))
                return $"Native GPIB address '{address}' is configured more than once.";
            if (maxMessageBytes is < 1 or > 1_000_000)
                return $"Native GPIB address '{address}' needs a message bound of 1–1,000,000 bytes.";
        }
        return null;
    }

    public static bool TryParse(string? address, out uint board, out byte primary, out byte? secondary)
    {
        board = 0;
        primary = 0;
        secondary = null;
        var parts = address?.Split("::", StringSplitOptions.None);
        if (parts is not { Length: 3 or 4 } || parts[^1] != "INSTR" || !parts[0].StartsWith("GPIB", StringComparison.Ordinal)
            || !uint.TryParse(parts[0].AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out board)
            || parts[0] != FormattableString.Invariant($"GPIB{board}") || !TryDeviceAddress(parts[1], out primary))
        {
            return false;
        }
        if (parts.Length == 4)
        {
            if (!TryDeviceAddress(parts[2], out var number)) return false;
            secondary = number;
        }
        return true;
    }

    private static bool TryDeviceAddress(string text, out byte address)
        => byte.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out address) && address <= 30
            && text == address.ToString(CultureInfo.InvariantCulture);
}
