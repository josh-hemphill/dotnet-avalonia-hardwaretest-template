using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HardwareTest.Core.IO;
using HardwareTest.Core.Serialization;
using Serilog;

namespace HardwareTest.Core.StationHealth;

/// JSON files under `{dataDirectory}/station-health/{profileId}.json`.
public sealed class FileStationHealthStore : IStationHealthStore
{
    public const string DirectoryName = "station-health";
    public const string DefaultProfileId = "default";

    internal const string CommitSuffix = ".qualification";
    private readonly string _rootDirectory;
    private readonly Lazy<FileStationHealthStore> _training;

    public IStationHealthStore Training => _training.Value;

    public FileStationHealthStore(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _rootDirectory = PathContainment.CombineUnderRoot(dataDirectory, DirectoryName);
        _ = Directory.CreateDirectory(_rootDirectory);
        _training = new(() => new FileStationHealthStore(Path.Combine(_rootDirectory, "training")));
    }

    public StationHealthRecord? TryRead(string profileId) => Read(profileId, admission: false);

    public StationHealthRecord? ReadForAdmission(string profileId) => Read(profileId, admission: true);

    private StationHealthRecord? Read(string profileId, bool admission)
    {
        var path = PathFor(profileId);
        if (!File.Exists(path) && !File.Exists(path + ".bak"))
        {
            return null;
        }

        try
        {
            // A recovered backup is useful for inspection, but cannot revive a superseded pass.
            using var lease = admission
                ? new FileStream(path + CommitSuffix, FileMode.Open, FileAccess.Read, FileShare.Read)
                : null;
            var (record, status, bytes) = CurrentDocumentFile.ReadWithBytesAsync(
                path, AppJsonContext.Default.StationHealthRecord,
                "StationHealthRecord", SchemaVersions.StationHealthRecord, CancellationToken.None).GetAwaiter().GetResult();
            if (record is null || !string.Equals(record.ProfileId, Normalize(profileId), StringComparison.OrdinalIgnoreCase))
                return null;
            if (lease is not null)
            {
                if (status.IsReadOnly || bytes is null || lease.Length != SHA256.HashSizeInBytes) return null;
                Span<byte> expected = stackalloc byte[SHA256.HashSizeInBytes];
                lease.ReadExactly(expected);
                if (!expected.SequenceEqual(SHA256.HashData(bytes))) return null;
            }
            if (status.IsReadOnly)
            {
                Log.Warning("{Warning} Path={Path}", status.FormatOperatorWarning(), path);
            }

            return record;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or UnsupportedDocumentSchemaException or SchemaReadOnlyException)
        {
            Log.Warning(ex, "Skipping unreadable station health record at {Path}", path);
            return null;
        }
    }

    public async Task WriteAsync(StationHealthRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        DocumentSchemaGate.RequireWritable(
            "StationHealthRecord", record.SchemaVersion, SchemaVersions.StationHealthRecord);
        record.ProfileId = Normalize(record.ProfileId);
        using var attempt = new StationHealthAttempt(this, record.ProfileId);
        await attempt.CommitAsync(record, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<byte[]> WriteRecordAsync(StationHealthRecord record, CancellationToken cancellationToken)
    {
        var path = PathFor(record.ProfileId);
        await CurrentDocumentFile.WriteAsync(
                path,
                record,
                AppJsonContext.Default.StationHealthRecord,
                "StationHealthRecord", record.SchemaVersion, SchemaVersions.StationHealthRecord,
                cancellationToken)
            .ConfigureAwait(false);
        return Digest(record);
    }

    internal static byte[] Digest(StationHealthRecord record)
        => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(record, AppJsonContext.Default.StationHealthRecord));

    private static string Normalize(string profileId) => string.IsNullOrWhiteSpace(profileId) ? DefaultProfileId : profileId.Trim();

    public string PathFor(string profileId)
    {
        var key = Normalize(profileId);
        if (PortableFileNames.Sanitize(key) != key)
        {
            var folder = PathContainment.CombineUnderRoot(_rootDirectory, "encoded");
            _ = Directory.CreateDirectory(folder);
            return Path.Combine(folder, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
        }
        return PathContainment.CombineUnderRoot(_rootDirectory, key + ".json");
    }
}
