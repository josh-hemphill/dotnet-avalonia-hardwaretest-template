using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace HardwareTest.Core.Hardware;

public enum StationSerialFenceState { ActiveOrUnavailable, Released, Legacy, Unreadable }

public sealed record StationSerialFence(string Marker, string? Address, Guid? Generation, DateTimeOffset? StartedAt,
    StationSerialFenceState State)
{
    public string Summary => $"{Address ?? Marker} · {State switch
    {
        StationSerialFenceState.ActiveOrUnavailable => "Owner active or lease unavailable",
        StationSerialFenceState.Released => "Owner lease released",
        StationSerialFenceState.Legacy => "Legacy fence",
        _ => "Unreadable fence",
    }}";
}

/// Station-owned fence for a serial endpoint. The operating system releases the
/// lease after a process loss, while the durable marker continues to block entry.
public sealed class StationSerialClaim
{
    private const string LeaseMarker = "owner-lease-v1";
    private static readonly ConcurrentDictionary<string, StationSerialClaim> Live = new(StringComparer.Ordinal);
    private readonly string _path;
    private readonly Guid _generation;
    private readonly FileStream _lease;
    private readonly object _gate = new();
    private bool _retired;

    private StationSerialClaim(string path, Guid generation, FileStream lease)
    {
        _path = path;
        _generation = generation;
        _lease = lease;
    }

    public static StationSerialClaim Begin(string dataDirectory, string address, Guid generation)
    {
        if (generation == Guid.Empty) throw new ArgumentException("A serial station claim requires an owner generation.", nameof(generation));
        var endpoint = SerialEndpointAddress.Canonicalize(address);
        var root = Directory.CreateDirectory(ClaimDirectory(dataDirectory)).FullName;
        RequireOrdinaryDirectory(root);
        var path = ClaimPath(root, endpoint);
        FileStream? lease = null;
        try
        {
            lease = OpenOwnerLease(path);
            lease.Flush(flushToDisk: true);
            using (var stream = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                var evidence = FormattableString.Invariant($"{endpoint}\n{generation:D}\n{DateTimeOffset.UtcNow:O}\n{LeaseMarker}\n");
                stream.Write(Encoding.UTF8.GetBytes(evidence));
                stream.Flush(flushToDisk: true);
            }
            if (OperatingSystem.IsLinux())
            {
                SerialRecoveryReceipt.FlushLinuxDirectory(root);
                SerialRecoveryReceipt.FlushLinuxDirectory(dataDirectory);
            }
            var owner = new StationSerialClaim(path, generation, lease);
            if (!Live.TryAdd(path, owner)) throw new InvalidOperationException("A serial station owner is already registered.");
            lease = null;
            return owner;
        }
        catch (IOException error) when (File.Exists(path))
        {
            throw new InvalidOperationException($"Serial port '{endpoint}' has an active or unresolved station claim. Open Settings to inspect the fence.", error);
        }
        catch (IOException error) when (IsWindowsLeaseContention(error))
        {
            throw new InvalidOperationException($"Serial port '{endpoint}' has a busy station owner lease. Wait for the current owner to release it and retry.", error);
        }
        finally { lease?.Dispose(); }
    }

    public static IReadOnlyList<StationSerialFence> Inspect(string dataDirectory)
    {
        var root = ClaimDirectory(dataDirectory);
        if (!Directory.Exists(root)) return [];
        RequireOrdinaryDirectory(root);
        var fences = new List<StationSerialFence>();
        foreach (var path in Directory.EnumerateFiles(root, "*.claim").Take(4096))
        {
            try
            {
                var fence = Read(path);
                if (fence.State == StationSerialFenceState.ActiveOrUnavailable)
                {
                    try
                    {
                        using var lease = OpenLease(path, FileMode.Open);
                        var current = Read(path);
                        fence = current == fence ? fence with { State = StationSerialFenceState.Released } : current;
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                fences.Add(fence);
            }
            catch (FileNotFoundException) { }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                fences.Add(new(Path.GetFileName(path), null, null, null, StationSerialFenceState.Unreadable));
            }
        }
        return [.. fences.OrderBy(fence => fence.Address ?? fence.Marker, StringComparer.Ordinal)];
    }

    /// The station must verify the peer boundary and persist authorized recovery evidence before removal.
    public static void ClearReleased(string dataDirectory, StationSerialFence expected, Action recordAuthorizedRecovery)
    {
        ArgumentNullException.ThrowIfNull(recordAuthorizedRecovery);
        if (expected is not { State: StationSerialFenceState.Released, Address: { }, Generation: not null })
            throw new InvalidOperationException("Select a serial fence with a released owner lease.");
        var root = ClaimDirectory(dataDirectory);
        RequireOrdinaryDirectory(root);
        var path = ClaimPath(root, SerialEndpointAddress.Canonicalize(expected.Address));
        using var lease = OpenLease(path, FileMode.Open);
        if (Read(path) != expected with { State = StationSerialFenceState.ActiveOrUnavailable })
            throw new InvalidOperationException("The serial fence changed. Refresh and review the current generation.");
        recordAuthorizedRecovery();
        File.Delete(path);
    }

    /// Called by the owner after actual resource close and known stable framing.
    public void CloseCleanly() => Retire(clear: true);

    /// Called only after actual resource close when peer framing remains uncertain.
    public void RetainFenceAfterRelease() => Retire(clear: false);

    private void Retire(bool clear)
    {
        lock (_gate)
        {
            if (_retired) return;
            try
            {
                if (clear)
                {
                    if (Read(_path).Generation != _generation) throw new InvalidDataException("The serial station claim generation changed.");
                    File.Delete(_path);
                }
            }
            finally
            {
                // Both callers have observed actual serial resource close. I/O failure leaves the marker fenced.
                _retired = true;
                _ = Live.TryRemove(_path, out _);
                _lease.Dispose();
            }
        }
    }

    private static StationSerialFence Read(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("A serial fence must be an ordinary file.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > 1024) throw new InvalidDataException("The serial fence is oversized.");
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        var endpoint = SerialEndpointAddress.Canonicalize(reader.ReadLine() ?? string.Empty);
        var marker = Path.GetFileName(path);
        if (Path.GetFileName(ClaimPath(string.Empty, endpoint)) != marker
            || !Guid.TryParseExact(reader.ReadLine(), "D", out var generation) || generation == Guid.Empty
            || !DateTimeOffset.TryParseExact(reader.ReadLine(), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var startedAt))
        {
            throw new InvalidDataException("The serial fence identity is invalid.");
        }
        var version = reader.ReadLine();
        if (version is not (null or LeaseMarker) || reader.ReadLine() is not null)
            throw new InvalidDataException("Unknown serial fence format.");
        return new(marker, endpoint, generation, startedAt, version is null ? StationSerialFenceState.Legacy : StationSerialFenceState.ActiveOrUnavailable);
    }

    private static string ClaimDirectory(string dataDirectory)
        => Path.IsPathFullyQualified(dataDirectory) ? Path.Combine(dataDirectory, "serial-claims")
            : throw new ArgumentException("A serial station claim requires an absolute station data directory.", nameof(dataDirectory));

    private static string ClaimPath(string directory, string endpoint)
        => Path.Combine(directory, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint))) + ".claim");

    private static void RequireOrdinaryDirectory(string directory)
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Serial station claims must use an ordinary directory.");
    }

    private static FileStream OpenLease(string path, FileMode mode)
    {
        var leasePath = Path.ChangeExtension(path, ".lease");
        if (File.Exists(leasePath) && (File.GetAttributes(leasePath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("A serial owner lease must be an ordinary file.");
        // Windows requires reciprocal sharing. Compatible read-only observers can
        // coexist, while every owner or recovery probe requests exclusive write access.
        // On Unix, FileShare.None is required for the .NET exclusive flock.
        return File.Open(leasePath, mode, FileAccess.ReadWrite, OperatingSystem.IsWindows() ? FileShare.Read : FileShare.None);
    }

    private static FileStream OpenOwnerLease(string path)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try { return OpenLease(path, FileMode.OpenOrCreate); }
            catch (IOException error) when (IsWindowsLeaseContention(error) && !File.Exists(path)
                && Stopwatch.GetElapsedTime(started) < TimeSpan.FromMilliseconds(250))
            {
                // A clean owner can remove the marker just before closing its handle.
                Thread.Sleep(10);
            }
        }
    }

    private static bool IsWindowsLeaseContention(IOException error)
        => OperatingSystem.IsWindows() && (error.HResult & 0xffff) is 32 or 33;
}
