using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareTest.Core.Serialization;

namespace HardwareTest.Core.Hardware;

/// A persistent duty to restore one physical configuration, independent of electrical shutdown.
public sealed record RestorationNotice(string Station, string RunId, Guid AttemptId, Guid StepId, string ActionId,
    string PromptId, string Instructions, DateTimeOffset RecordedAt)
{
    public static bool ValidAction(string? actionId, string? instructions)
        => !string.IsNullOrWhiteSpace(actionId) && actionId.Length <= 64
            && actionId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            && !string.IsNullOrWhiteSpace(instructions) && instructions.Length <= 512 && !instructions.Any(char.IsControl);

    [JsonIgnore] public string Summary => $"{ActionId} · run {RunId} · {RecordedAt.ToLocalTime():g}";
}

/// One exclusive station lease for the complete attempt, including selected runs.
/// The OpenTAP host commits the receipt synchronously before exposing any actionable prompt.
/// Only the lease is transient. Normal completion, cancellation and process loss all leave receipts intact.
internal sealed partial class RestorationAttempt : IDisposable
{
    private const int Capacity = 32;
    private const string Folder = "physical-restoration";
    private const string Lease = "owner.lease";
    private readonly string _directory;
    private readonly FileStream _lease;
    private readonly Guid _attempt = Guid.NewGuid();
    private readonly Dictionary<string, RestorationNotice> _registered = new(StringComparer.Ordinal);
    private readonly object _sync = new();
    private bool _disposed;

    private RestorationAttempt(string directory)
    {
        _directory = directory;
        var root = EnsureRoot(directory);
        var path = Path.Combine(root, Lease);
        try
        {
            if (File.Exists(path)) RequireRegular(path);
            _lease = File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new IOException("Station in use or unavailable. Finish the active run before restoration.", error);
        }
    }

    internal static RestorationAttempt? Admit(string directory)
    {
        // Hosts without a station root cannot request a physical intervention.
        if (string.IsNullOrWhiteSpace(directory)) return null;
        var attempt = new RestorationAttempt(directory);
        try
        {
            if (InspectElectrical(directory) is not null)
                throw new InvalidOperationException("Electrical shutdown unverified. Keep the station isolated. Open Settings → Electrical shutdown.");
            if (Inspect(directory).Count != 0)
                throw new InvalidOperationException("Physical restoration pending. Open Settings → Physical restoration before starting another run.");
            return attempt;
        }
        catch
        {
            attempt.Dispose();
            throw;
        }
    }

    internal RestorationNotice Register(string runId, Guid stepId, string actionId, string promptId,
        string instructions, DateTimeOffset recordedAt)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var notice = new RestorationNotice(StationId(_directory), runId, _attempt, stepId, actionId, promptId, instructions, recordedAt);
            Validate(notice, _directory);
            if (_registered.TryGetValue(promptId, out var existing))
            {
                if (existing != notice with { RecordedAt = existing.RecordedAt })
                    throw new InvalidDataException("A restoration request ID cannot change its action.");
                return Confirm(existing);
            }
            if (_registered.Count >= Capacity)
                throw new InvalidOperationException("This run reached its limit of 32 physical restoration notices.");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(notice, AppJsonContext.Default.RestorationNotice);
            SerialRecoveryReceipt.PublishNew(_directory, Folder, FileName(bytes), bytes);
            _registered.Add(promptId, notice);
            return Confirm(notice);
        }
    }

    internal RestorationNotice Confirm(RestorationNotice expected)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (expected.AttemptId != _attempt || !Inspect(_directory).Contains(expected))
                throw new InvalidDataException("Could not confirm the station restoration receipt.");
            return expected;
        }
    }

    internal static IReadOnlyList<RestorationNotice> Inspect(string directory)
    {
        var root = EnsureRoot(directory);
        var notices = new List<RestorationNotice>();
        foreach (var path in Directory.EnumerateFileSystemEntries(root))
        {
            var name = Path.GetFileName(path);
            if (name == Lease) continue;
            RequireRegular(path);
            if (IsElectricalRecord(name))
            {
                // An active owner can also register an independent physical
                // intervention. No physical receipt may clear this marker.
                _ = ReadElectrical(directory, path);
                continue;
            }
            // A temporary file was never acknowledged. It cannot authorize an intervention.
            if (name.Length == 64 + ".json.pending-".Length + 32
                && name.AsSpan(64).StartsWith(".json.pending-", StringComparison.Ordinal)
                && name.Take(64).All(char.IsAsciiHexDigit) && Guid.TryParseExact(name.AsSpan(^32), "N", out _))
            {
                continue;
            }
            if (notices.Count >= Capacity) throw new InvalidDataException("Too many physical restoration records.");
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > 16384) throw new InvalidDataException("Invalid physical restoration record size.");
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            if (name != FileName(bytes)) throw new InvalidDataException("Physical restoration record is damaged. Contact station support.");
            var notice = JsonSerializer.Deserialize(bytes, AppJsonContext.Default.RestorationNotice)
                ?? throw new InvalidDataException("Missing physical restoration record.");
            Validate(notice, directory);
            notices.Add(notice);
        }
        return notices;
    }

    internal sealed partial class RecoveryLease(string directory) : IDisposable
    {
        private readonly RestorationAttempt _exclusive = new(directory);

        internal void Clear(RestorationNotice expected, byte[] receipt, Guid id)
        {
            ObjectDisposedException.ThrowIf(_exclusive._disposed, this);
            ClearPending(directory, expected, receipt, id);
        }

        public void Dispose() => _exclusive.Dispose();
    }

    private static void ClearPending(string directory, RestorationNotice expected, byte[] receipt, Guid id)
    {
        if (!Inspect(directory).Contains(expected))
            throw new InvalidOperationException("This restoration is no longer pending. Refresh the station checklist.");
        var name = FileName(JsonSerializer.SerializeToUtf8Bytes(expected, AppJsonContext.Default.RestorationNotice));
        var root = EnsureRoot(directory);
        var pending = Path.Combine(root, name);
        RequireRegular(pending);
        SerialRecoveryReceipt.PublishNew(directory, "physical-restoration-audit", id.ToString("N") + ".receipt", receipt);
        File.Delete(pending);
        if (OperatingSystem.IsLinux()) SerialRecoveryReceipt.FlushLinuxDirectory(root);
    }

    private static void Validate(RestorationNotice notice, string directory)
    {
        if (notice.Station != StationId(directory) || notice.AttemptId == Guid.Empty || notice.StepId == Guid.Empty
            || notice.RecordedAt == default || !RestorationNotice.ValidAction(notice.ActionId, notice.Instructions)
            || !Valid(notice.PromptId, 128) || !Valid(notice.RunId, 128))
        {
            throw new InvalidDataException("Invalid station restoration identity, action or instruction.");
        }
    }

    private static bool Valid(string value, int limit)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= limit && !value.Any(char.IsControl);

    private static string FileName(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes)) + ".json";

    private static string StationId(string directory)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path)));
    }

    private static string EnsureRoot(string directory)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new InvalidOperationException("Restoration requires an absolute station data directory.");
        var root = Directory.CreateDirectory(Path.Combine(directory, Folder)).FullName;
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Physical restoration requires an ordinary station directory.");
        return root;
    }

    private static void RequireRegular(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new InvalidDataException("Physical restoration requires regular station files.");
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _lease.Dispose();
        }
    }
}
