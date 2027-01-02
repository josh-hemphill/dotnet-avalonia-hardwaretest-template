using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HardwareTest.Core.Settings;

/// Station-approved data-only native GPIB simulation transcript. The v2 map
/// occupies the same settings key so legacy readers refuse its absent digest.
public sealed partial record NativeGpibSimulationProfile(string Path = "", string Sha256 = "")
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

    internal const string Repeated = "Its nativeGpibSimulation entry, or a part of it, is there more than once.";
    internal const string Unusable = "Its nativeGpibSimulation entry is misspelled, misplaced, repeated or empty.";

    /// Refuses settings whose script was lost while they were read, for example to a misspelled
    /// or repeated entry. They would otherwise look like an ordinary station, or use only the
    /// last of two approved scripts.
    public static void RequireScript(ReadOnlySpan<byte> saved, AppSettings? settings)
    {
        var declared = IsDeclared(saved, out var repeated);
        if (repeated) throw new JsonException(Repeated);
        if (declared && settings?.NativeGpibSimulation is null)
            throw new JsonException(Unusable);
    }

    /// Whether a settings file means to describe a scripted station, even when the rest of it
    /// cannot be read. Such a file must never be replaced by defaults or an ordinary backup.
    internal static bool IsDeclared(ReadOnlySpan<byte> settings, out bool repeated)
    {
        repeated = false;
        try
        {
            var reader = new Utf8JsonReader(settings.StartsWith("\uFEFF"u8) ? settings[3..] : settings);
            using var document = JsonDocument.ParseValue(ref reader);
            _ = reader.Read(); // Refuses anything that follows, which could be the script.
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                var entries = Scripts(document.RootElement).ToArray();
                if (entries.All(item => item.ValueKind == JsonValueKind.Null)) return false;
                // Reading them as settings would keep only the last one.
                repeated = entries.Length > 1 || HasRepeatedName(entries[0]);
                return true;
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { /* A name can also be unreadable. */ }

        // Not a settings object. Windows PowerShell saves UTF-16, which has a zero byte beside each
        // of these letters, and JSON can also spell a letter by its number. The damage can be in
        // the name itself or in its quotes, so the middle of it, the staged file or a name that
        // only a script entry has inside is enough.
        var text = AsciiEscape().Replace(Encoding.UTF8.GetString(settings).Replace("\0", "", StringComparison.Ordinal),
            match => ((char)Convert.ToInt32(match.Groups[1].Value, 16)).ToString());
        return text.Contains("gpib-simulation.json", StringComparison.OrdinalIgnoreCase)
            || ScriptTrace().IsMatch(TextValue().Replace(text, ":"));
    }

    // The beginning is enough, because a station recipe spells the same entry with an s.
    private const string ScriptKey = "nativeGpibSimul";

    [GeneratedRegex(@"\\u00([0-7][0-9A-Fa-f])", RegexOptions.CultureInvariant)]
    private static partial Regex AsciiEscape();

    // What an entry holds says nothing: an ordinary station can have a program with any name. Only
    // a whole text counts as one, or the last one of a file that was cut short. A text that has
    // quotes inside can be a wrapped settings file.
    [GeneratedRegex(@":\s*""(?:[^""\\\r\n]|\\[^""\r\n])*(?:""\s*(?=[,}\]]|$)|$)", RegexOptions.CultureInvariant)]
    private static partial Regex TextValue();

    // Program names are also entry names, for report templates. So the less specific names need
    // their colon or the end of a file that was cut short there. A quote around them can be lost.
    [GeneratedRegex(@"nativegpibsimul|(gpibsimulations?|(?<![\w-])(scenarios?|sha256))""?\s*(:|$)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ScriptTrace();

    // At any depth, because an export can wrap the settings in another object. Also inside an
    // entry, where reading it as settings would drop a second one without a word.
    private static IEnumerable<JsonElement> Scripts(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().SelectMany(item =>
            item.Name.StartsWith(ScriptKey, StringComparison.OrdinalIgnoreCase) ? Scripts(item.Value).Prepend(item.Value) : Scripts(item.Value)),
        JsonValueKind.Array => value.EnumerateArray().SelectMany(Scripts),
        _ => [],
    };

    private static bool HasRepeatedName(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().GroupBy(item => item.Name, StringComparer.Ordinal).Any(group => group.Skip(1).Any())
            || value.EnumerateObject().Any(item => HasRepeatedName(item.Value)),
        JsonValueKind.Array => value.EnumerateArray().Any(HasRepeatedName),
        _ => false,
    };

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
