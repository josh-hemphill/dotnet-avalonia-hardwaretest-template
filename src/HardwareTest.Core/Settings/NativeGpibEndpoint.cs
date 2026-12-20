namespace HardwareTest.Core.Settings;

/// Opt-in station binding for one canonical VISA GPIB INSTR address.
public sealed record NativeGpibEndpoint(string Address, bool AppendLineFeed = false,
    bool RequireTrailingLineFeed = false, int MaxMessageBytes = 65_536,
    string DriverId = "", string Channels = "", string Outputs = "", string Commissioning = "",
    int? SweepTimeoutMilliseconds = null, bool? UngatedZeroSpanNormalModeConfirmed = null, string? Preset = null,
    int? IoTimeoutMilliseconds = null)
{
    public bool EnableInterfaceClearOnSafetyStop { get; init; }

    public static string? ValidationError(IEnumerable<NativeGpibEndpoint> endpoints)
    {
        var routes = endpoints.Take(257).ToArray();
        return NativeGpibAddress.ValidationError(routes.Select(endpoint =>
            (endpoint?.Address, endpoint?.MaxMessageBytes ?? 0, endpoint?.SweepTimeoutMilliseconds, endpoint?.IoTimeoutMilliseconds)))
            ?? NativeGpibAddress.InterfaceClearPolicyError(routes.Select(endpoint => (endpoint.Address, endpoint.EnableInterfaceClearOnSafetyStop)));
    }

    public static bool TryParseAddress(string? address, out uint board, out byte primary, out byte? secondary)
        => NativeGpibAddress.TryParse(address, out board, out primary, out secondary);
}
