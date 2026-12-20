using System.Globalization;

namespace HardwareTest.Core.Settings;

internal static class NativeGpibAddress
{
    internal static string? InterfaceClearPolicyError(IEnumerable<(string Address, bool Enabled)> endpoints)
    {
        var boards = new Dictionary<uint, bool>();
        foreach (var (address, enabled) in endpoints)
        {
            if (!TryParse(address, out var board, out _, out _)) continue;
            if (boards.TryGetValue(board, out var prior) && prior != enabled)
                return $"All declared endpoints on GPIB board {board} must agree on safety-stop interface clear.";
            boards[board] = enabled;
        }
        return null;
    }

    public static string? ValidationError(IEnumerable<(string? Address, int MaxMessageBytes, int? SweepTimeoutMilliseconds, int? IoTimeoutMilliseconds)> endpoints)
    {
        var addresses = new HashSet<string>(StringComparer.Ordinal);
        var row = 0;
        foreach (var (address, maxMessageBytes, sweepTimeoutMilliseconds, ioTimeoutMilliseconds) in endpoints)
        {
            if (++row > 256) return "At most 256 native GPIB endpoints may be commissioned.";
            if (!TryParse(address, out _, out _, out _))
                return $"Native GPIB endpoint {row} needs a canonical GPIB<n>::<primary>[::<secondary>]::INSTR address (device addresses 0–30).";
            if (!addresses.Add(address!))
                return $"Native GPIB address '{address}' is configured more than once.";
            if (maxMessageBytes is < 1 or > 1_000_000)
                return $"Native GPIB address '{address}' needs a message bound of 1–1,000,000 bytes.";
            if (ioTimeoutMilliseconds is < 100 or > 120_000)
                return $"Native GPIB address '{address}' needs an I/O timeout of 100–120,000 milliseconds when specified.";
            if (sweepTimeoutMilliseconds is <= 0 or > 600_000)
                return $"Native GPIB address '{address}' needs a sweep timeout of 1–600,000 milliseconds when specified.";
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
