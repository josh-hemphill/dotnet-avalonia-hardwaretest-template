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

    internal static void ValidateStation(AppSettings settings)
    {
        if (settings.NativeGpibSimulation is { IsMapped: true } profile)
        {
            profile.ValidateMap();
            if (!settings.UseMockVisa || settings.NativeGpibEndpoints is not { Count: > 0 }
                || settings.NativeGpibEndpoints.Any(route => route is null || route.EnableInterfaceClearOnSafetyStop)
                || settings.SerialEndpoints is null || settings.SerialEndpoints.Any(item => item is null || !StationSerialEndpoint.IsMockAddress(item.Address)))
            {
                throw new InvalidDataException("Native GPIB scenarios require mock VISA and mock-only endpoints without interface clear.");
            }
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
