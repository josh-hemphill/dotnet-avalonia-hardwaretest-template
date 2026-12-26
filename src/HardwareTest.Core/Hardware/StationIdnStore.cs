using System.Text.Json;
using HardwareTest.Core.Serialization;
using Serilog;

namespace HardwareTest.Core.Hardware;

/// Last successful instrument identity for a plan slot on this station (not AppSettings).
public sealed class StationIdnRecord
{
    public string PlanId { get; set; } = string.Empty;
    public string SlotName { get; set; } = string.Empty;
    public string Resource { get; set; } = string.Empty;
    /// Null on older records, which lack evidence of the station connection mode.
    public bool? UseMockVisa { get; set; }
    public Settings.NativeGpibEndpoint? NativeRoute { get; set; }
    public string? NativePlanSha256 { get; set; }
    public string? NativeSidecarSha256 { get; set; }
    public string? SimulationDigest { get; set; }
    public string IdnRaw { get; set; } = string.Empty;
    public string IdnSummary { get; set; } = string.Empty;
    public DateTimeOffset QueriedAt { get; set; }
}

/// Sidecar document under the data directory (`station-idn.json`).
public sealed class StationIdnDocument
{
    public List<StationIdnRecord> Records { get; set; } = [];
}

public interface IStationIdnStore
{
    IReadOnlyList<StationIdnRecord> List();
    StationIdnRecord? Find(string planId, string slotName);
    void Upsert(StationIdnRecord record);
    void Remove(string planId, string slotName);
}

public static class StationIdnRecords
{
    /// A saved change of address, driver or connection settings can mean another instrument.
    /// Restoring the earlier settings must not bring its identity back. Returns why the
    /// records could not be changed, which must not stop Operator or a settings save.
    public static string? ForgetChangedRoutes(this IStationIdnStore store, IReadOnlyCollection<Settings.NativeGpibEndpoint> routes)
    {
        try
        {
            foreach (var record in store.List())
            {
                // A physical connection can also move from the ordinary VISA path to a native route.
                var changed = record.NativeRoute is { } route ? !routes.Contains(route)
                    : record.UseMockVisa != true && routes.Any(item => item.Address == record.Resource);
                if (changed) store.Remove(record.PlanId, record.SlotName);
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return error.Message; }
    }
}

/// Persists queried identities beside settings, without bumping AppSettings schema.
public sealed class FileStationIdnStore(string dataDirectory, ILogger? log = null) : IStationIdnStore
{
    public const string FileName = "station-idn.json";

    private readonly string _path = Path.Combine(dataDirectory, FileName);
    private readonly ILogger? _log = log;
    private readonly object _gate = new();

    public IReadOnlyList<StationIdnRecord> List() => Load().Records.ToList();

    public StationIdnRecord? Find(string planId, string slotName)
        => Load().Records.FirstOrDefault(r =>
            string.Equals(r.PlanId, planId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(r.SlotName, slotName, StringComparison.OrdinalIgnoreCase));

    public void Upsert(StationIdnRecord record) => Replace(record.PlanId, record.SlotName, record);

    public void Remove(string planId, string slotName) => Replace(planId, slotName, null);

    private void Replace(string planId, string slotName, StationIdnRecord? record)
    {
        lock (_gate)
        {
            var doc = LoadUnlocked();
            var removed = doc.Records.RemoveAll(r =>
                string.Equals(r.PlanId, planId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.SlotName, slotName, StringComparison.OrdinalIgnoreCase));
            if (record is not null) doc.Records.Add(record);
            else if (removed == 0) return;
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                _ = Directory.CreateDirectory(dir);
            }

            using var stream = File.Create(_path);
            JsonSerializer.Serialize(stream, doc, AppJsonContext.Default.StationIdnDocument);
        }
    }

    private StationIdnDocument Load()
    {
        lock (_gate)
        {
            return LoadUnlocked();
        }
    }

    private StationIdnDocument LoadUnlocked()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return new StationIdnDocument();
            }

            using var stream = File.OpenRead(_path);
            return JsonSerializer.Deserialize(stream, AppJsonContext.Default.StationIdnDocument)
                   ?? new StationIdnDocument();
        }
        catch (Exception ex)
        {
            _log?.Warning(ex, "Could not read station IDN sidecar {Path}", _path);
            return new StationIdnDocument();
        }
    }
}
