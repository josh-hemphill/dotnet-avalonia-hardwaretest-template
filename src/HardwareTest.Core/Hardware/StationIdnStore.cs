using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareTest.Core.IO;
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
    [JsonRequired]
    public List<StationIdnRecord> Records { get; set; } = [];
}

public interface IStationIdnStore
{
    IReadOnlyList<StationIdnRecord> List();
    StationIdnRecord? Find(string planId, string slotName);
    void Upsert(StationIdnRecord record);
    /// Removes each matching record. Throws when the records cannot be read or changed, and
    /// then never returns them again, so that an outdated identity cannot come back.
    void Forget(Func<StationIdnRecord, bool> outdated);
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
            // A physical connection can also move from the ordinary VISA path to a native route.
            store.Forget(record => record.NativeRoute is { } route ? !routes.Contains(route)
                : record.UseMockVisa != true && routes.Any(item => item.Address == record.Resource));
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
    private readonly string _outdatedPath = Path.Combine(dataDirectory, FileName + ".outdated");
    private readonly ILogger? _log = log;
    private readonly object _gate = new();
    private bool _outdated;

    /// How long a locked file gets before the next attempt. Tests replace it to free the file.
    internal Action Pause { get; init; } = () => Thread.Sleep(50);

    public IReadOnlyList<StationIdnRecord> List() => Load().Records.ToList();

    public StationIdnRecord? Find(string planId, string slotName)
        => Load().Records.FirstOrDefault(r =>
            string.Equals(r.PlanId, planId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(r.SlotName, slotName, StringComparison.OrdinalIgnoreCase));

    public void Upsert(StationIdnRecord record)
    {
        lock (_gate)
        {
            WhenFree(() =>
            {
                StationIdnDocument doc;
                try { doc = LoadUnlocked(); }
                catch (JsonException error)
                {
                    _log?.Warning(error, "Set aside a damaged station IDN sidecar {Path}", _path);
                    File.Move(_path, _path + ".damaged", overwrite: true);
                    doc = new();
                }
                _ = doc.Records.RemoveAll(r =>
                    string.Equals(r.PlanId, record.PlanId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(r.SlotName, record.SlotName, StringComparison.OrdinalIgnoreCase));
                doc.Records.Add(record);
                Save(doc);
            });
        }
    }

    // A backup or virus scanner holds the file only for a moment. It can block the reading, or
    // only the writing, which Windows can report as denied access. This waits for at most three
    // pauses and the time that four attempts take. Each one reads and writes a small file.
    private void WhenFree(Action change)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                change();
                return;
            }
            catch (Exception error) when (attempt < 4 && (error is IOException or UnauthorizedAccessException)) { Pause(); }
        }
    }

    public void Forget(Func<StationIdnRecord, bool> outdated)
    {
        lock (_gate)
        {
            try
            {
                WhenFree(() =>
                {
                    var doc = LoadUnlocked();
                    if (doc.Records.RemoveAll(record => outdated(record)) > 0) Save(doc);
                });
            }
            catch (JsonException error)
            {
                // Nothing in a damaged file is ever shown, so there is nothing to forget.
                _log?.Warning(error, "Could not read station IDN sidecar {Path}", _path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Remember this, also across a restart. The next successful access retires the file.
                _outdated = true;
                File.WriteAllText(_outdatedPath, string.Empty);
                throw;
            }
        }
    }

    // Replaces the file in one step, so a full disk or a power loss keeps the earlier records.
    // The caller can be the window thread, so no step of the write may need that thread.
    private void Save(StationIdnDocument doc)
        => Task.Run(() => AtomicFile.WriteJsonAsync(_path, doc, AppJsonContext.Default.StationIdnDocument)).GetAwaiter().GetResult();

    private StationIdnDocument Load()
    {
        lock (_gate)
        {
            try
            {
                var doc = new StationIdnDocument();
                WhenFree(() => doc = LoadUnlocked());
                return doc;
            }
            catch (Exception ex)
            {
                _log?.Warning(ex, "Could not read station IDN sidecar {Path}", _path);
                return new StationIdnDocument();
            }
        }
    }

    private StationIdnDocument LoadUnlocked()
    {
        if (_outdated || File.Exists(_outdatedPath))
        {
            if (File.Exists(_path)) File.Move(_path, _path + ".old", overwrite: true);
            File.Delete(_outdatedPath);
            _outdated = false;
        }
        if (!File.Exists(_path)) return new StationIdnDocument();
        using var stream = File.OpenRead(_path);
        var doc = JsonSerializer.Deserialize(stream, AppJsonContext.Default.StationIdnDocument);
        return doc?.Records is { } records && records.TrueForAll(record => record is not null
                && !new[] { record.PlanId, record.SlotName, record.Resource, record.IdnRaw, record.IdnSummary }.Any(string.IsNullOrWhiteSpace))
            ? doc : throw new JsonException("The identity file has no records or an incomplete record.");
    }
}
