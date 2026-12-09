namespace HardwareTest.Core.Settings;

/// Opt-in station binding for one canonical VISA GPIB INSTR address.
public sealed record NativeGpibEndpoint(string Address, bool AppendLineFeed = false,
    bool RequireTrailingLineFeed = false, int MaxMessageBytes = 65_536,
    string DriverId = "", string Channels = "", string Outputs = "", string Commissioning = "",
    int? SweepTimeoutMilliseconds = null, bool? UngatedZeroSpanNormalModeConfirmed = null, string? Preset = null)
{
    public static string? ValidationError(IEnumerable<NativeGpibEndpoint> endpoints)
        => NativeGpibAddress.ValidationError(endpoints.Select(endpoint => (endpoint?.Address, endpoint?.MaxMessageBytes ?? 0, endpoint?.SweepTimeoutMilliseconds)));

    public static bool TryParseAddress(string? address, out uint board, out byte primary, out byte? secondary)
        => NativeGpibAddress.TryParse(address, out board, out primary, out secondary);
}
