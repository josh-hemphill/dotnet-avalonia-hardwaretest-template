using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HardwareTest.Core.Settings;

/// Station-approved data-only native GPIB simulation transcript. The v2 map
/// occupies the same settings key so legacy readers refuse its absent digest.
public sealed record NativeGpibSimulationProfile(string Path = "", string Sha256 = "")
{
    public const string StagedFileName = NativeGpibSimulationContract.StagedFileName;
    public const int MaximumTranscriptBytes = NativeGpibSimulationContract.MaximumTranscriptBytes;
    public int? Version { get; init; }
    public NativeGpibScenario[]? Scenarios { get; init; }

    [JsonIgnore]
    public bool IsMapped => Version is not null || Scenarios is not null;

    /// A scripted station, in either format, never reaches physical equipment.
    internal static void ValidateStation(AppSettings settings)
    {
        if (settings.NativeGpibSimulation is not { } profile) return;
        if (profile.IsMapped) profile.ValidateMap();
        if (!settings.UseMockVisa || (profile.IsMapped && settings.NativeGpibEndpoints is not { Count: > 0 })
            || settings.NativeGpibEndpoints?.Any(route => route is null || route.EnableInterfaceClearOnSafetyStop) == true
            || (profile.IsMapped && settings.SerialEndpoints is null)
            || settings.SerialEndpoints?.Any(item => item is null || !StationSerialEndpoint.IsMockAddress(item.Address)) == true)
        {
            throw new InvalidDataException("Native GPIB scenarios require mock VISA and mock-only endpoints without interface clear.");
        }
    }

    /// Refuses settings whose script was lost while they were read, for example to a misspelled
    /// or repeated entry. They would otherwise look like an ordinary station.
    public static void RequireScript(ReadOnlySpan<byte> saved, AppSettings? settings)
    {
        if (settings?.NativeGpibSimulation is null && IsDeclared(saved))
            throw new JsonException("Its nativeGpibSimulation entry is misspelled, repeated or empty.");
    }

    /// Whether a settings file means to describe a scripted station, even when the rest of it
    /// cannot be read. Such a file must never be replaced by defaults or an ordinary backup.
    internal static bool IsDeclared(ReadOnlySpan<byte> settings)
    {
        // The beginning is enough, because a station recipe spells the same entry with an s.
        const string key = "nativeGpibSimul";
        try
        {
            var reader = new Utf8JsonReader(settings.StartsWith("\uFEFF"u8) ? settings[3..] : settings);
            using var document = JsonDocument.ParseValue(ref reader);
            _ = reader.Read(); // Refuses anything that follows, which could be the script.
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.EnumerateObject()
                .Any(item => item.Name.StartsWith(key, StringComparison.OrdinalIgnoreCase) && item.Value.ValueKind != JsonValueKind.Null);
        }
        catch (JsonException)
        {
            return Encoding.UTF8.GetString(settings).Contains('"' + key, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void ValidateMap()
    {
        if (Version != 2 || !string.IsNullOrEmpty(Path) || !string.IsNullOrEmpty(Sha256)
            || Scenarios is null || Scenarios.Any(item => item is null))
        {
            throw new InvalidDataException("Use either a single native GPIB profile or a version 2 scenario map.");
        }
        NativeGpibSimulationContract.ValidateMappings(Scenarios.Select(item => (item.ProgramId, item.Scenario, item.Sha256)));
    }

    public NativeGpibScenario Select(string programId)
    {
        ValidateMap();
        return Scenarios!.SingleOrDefault(item => item.ProgramId == programId)
            ?? throw new InvalidDataException($"No approved native GPIB scenario for program '{programId}'.");
    }

    public NativeGpibSimulationProfile Resolve(string stationDirectory)
    {
        if (IsMapped) throw new InvalidDataException("Select the approved native GPIB scenario for this program.");
        if (!NativeGpibSimulationContract.IsDigest(Sha256))
            throw new InvalidDataException("Native GPIB simulation requires an approved SHA-256 digest.");
        if (Path == StagedFileName && System.IO.Path.IsPathFullyQualified(stationDirectory))
            return this with { Path = System.IO.Path.Combine(stationDirectory, Path) };
        if (!System.IO.Path.IsPathFullyQualified(Path))
            throw new InvalidDataException($"Use an absolute transcript path or the installed '{StagedFileName}'.");

        return this;
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NativeGpibScenario(string ProgramId, string Scenario, string Sha256)
{
    public string TranscriptPath(string directory)
    {
        if (!Path.IsPathFullyQualified(directory))
            throw new InvalidDataException("Use an absolute station data directory for native GPIB scenarios.");
        var file = Path.Combine(Path.GetFullPath(directory), NativeGpibSimulationContract.ScenarioFileName(Sha256));
        for (var current = file; current is not null; current = Path.GetDirectoryName(current))
        {
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Native GPIB scenario paths cannot contain links.");
        }
        return file;
    }
}
