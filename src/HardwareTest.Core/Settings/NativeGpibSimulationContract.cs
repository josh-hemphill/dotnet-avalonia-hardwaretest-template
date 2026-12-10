namespace HardwareTest.Core.Settings;

internal static class NativeGpibSimulationContract
{
    internal const string StagedFileName = "native-gpib-simulation.json";
    internal const int MaximumTranscriptBytes = 2_000_000;

    internal static bool IsDigest(string? value)
        => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
