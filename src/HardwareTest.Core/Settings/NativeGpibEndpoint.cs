namespace HardwareTest.Core.Settings;

/// Opt-in station binding for one canonical VISA GPIB INSTR address.
public sealed record NativeGpibEndpoint(string Address, bool AppendLineFeed = false,
    bool RequireTrailingLineFeed = false, int MaxMessageBytes = 65_536,
    string DriverId = "", string Channels = "", string Outputs = "", string Commissioning = "",
    int? SweepTimeoutMilliseconds = null, bool? UngatedZeroSpanNormalModeConfirmed = null);
