namespace HardwareTest.Core.Settings;

internal static class NativeGpibSimulationContract
{
    internal const string StagedFileName = "native-gpib-simulation.json";
    internal const int MaximumTranscriptBytes = 2_000_000;
    internal const int MaximumScenarioBytes = 32 * 1024 * 1024;
    internal const int MaximumScenarioOperations = 100_000;

    internal static bool IsDigest(string? value)
        => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    internal static bool IsScenario(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= 100 && !value.Any(char.IsControl);

    internal static string ScenarioFileName(string sha256)
        => IsDigest(sha256) ? $"native-gpib-{sha256.ToLowerInvariant()}.json"
            : throw new InvalidDataException("A native GPIB scenario requires an approved SHA-256 digest.");

    internal static void ValidateMappings(IEnumerable<(string ProgramId, string Scenario, string Sha256)> mappings)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scenarios = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, scenario, hash) in mappings)
        {
            if (string.IsNullOrEmpty(id) || !id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
                || !ids.Add(id) || !IsScenario(scenario)
                || !scenarios.Add(scenario) || !IsDigest(hash) || !hashes.Add(hash))
            {
                throw new InvalidDataException("Each native GPIB mapping needs a unique program, scenario and approved SHA-256.");
            }
        }
        if (ids.Count == 0) throw new InvalidDataException("An approved native GPIB scenario mapping cannot be empty.");
    }
}
