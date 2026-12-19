using System.Security.Cryptography;
using HardwareTest.MachinePolicy;

namespace HardwareTest.OpenTap.Host;

/// <summary>Machine-policy approval and owned snapshots for executable OpenTAP package intake.</summary>
public static class ExecutablePackageTrust
{
    public const string UnsignedDevelopmentMarker = ".hardwaretest-unsigned-development-home";
    public const long MaximumPackageBytes = OfflineBenchArchive.MaximumFileBytes;
    public const long MaximumPackageClosureBytes = OfflineBenchArchive.MaximumFileBytes * 2L;

    internal static MachineOfflineBundlePin RequireOfflineBundleManifest(byte[] manifestBytes)
    {
        var digest = OfflineBenchPaths.HashBytes(manifestBytes);
        return MachinePolicyStore.LoadRequired().RequireOfflineBundle(digest);
    }

    internal static MachineOfflineBundlePin RequireOfflineBundleManifest(byte[] manifestBytes, MachinePolicySnapshot policy)
        => policy.RequireOfflineBundle(OfflineBenchPaths.HashBytes(manifestBytes));

    internal static AuthoringArchiveSnapshot Capture(string path, CancellationToken cancellationToken = default,
        ExecutablePackageReadBudget? budget = null)
    {
        path = Path.GetFullPath(path);
        OfflineBenchPaths.RejectLinks(path);
        var information = new FileInfo(path);
        if (!information.Exists) throw new InvalidDataException($"OpenTAP package archive was not found: {path}");
        if (information.Length > MaximumPackageBytes) throw new InvalidDataException("OpenTAP package archive exceeds the supported size.");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.SequentialScan);
        var snapshot = Capture(input, cancellationToken, budget);
        OfflineBenchPaths.RejectLinks(path);
        var after = new FileInfo(path);
        if (!after.Exists || after.Length != snapshot.Bytes.LongLength
            || !snapshot.Sha256.Equals(OfflineBenchPaths.Hash(path), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("OpenTAP package archive changed while its owned snapshot was captured.");
        }
        return snapshot;
    }

    internal static AuthoringArchiveSnapshot Capture(Stream input, CancellationToken cancellationToken = default,
        ExecutablePackageReadBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        var bytes = OfflineBenchReadBudget.Read(input, MaximumPackageBytes, cancellationToken);
        var sha256 = OfflineBenchPaths.HashBytes(bytes);
        budget?.Consume(sha256, bytes.LongLength);
        return new(bytes, sha256);
    }

    internal static MachinePackagePin? RequirePackageArchive(AuthoringArchiveSnapshot snapshot,
        string? embeddedReleaseSha256 = null, string? home = null, bool allowUnsignedDevelopment = false,
        MachinePolicySnapshot? approvalPolicy = null)
    {
        if (embeddedReleaseSha256 is not null)
        {
            if (!OfflineBenchPaths.IsHash(embeddedReleaseSha256)
                || !MachinePolicySnapshot.SameHash(snapshot.Sha256, embeddedReleaseSha256))
            {
                throw new InvalidDataException("The embedded OpenTAP package does not match its release-pinned SHA-256 digest.");
            }
            return null;
        }

        var policy = approvalPolicy ?? MachinePolicyStore.LoadRequired();
        try { return policy.RequirePackage(snapshot.Sha256); }
        catch (InvalidDataException) when (home is not null && allowUnsignedDevelopment)
        {
            MarkUnsignedDevelopmentHome(home, policy, allowUnsignedDevelopment);
            return null;
        }
    }

    internal static MachinePackagePin RequirePackageArchive(AuthoringArchiveSnapshot snapshot, MachinePolicySnapshot policy)
        => policy.RequirePackage(snapshot.Sha256);

    internal static void RequireUnpackedDevelopmentPackage(string home, bool allowUnsignedDevelopment,
        MachinePolicySnapshot? approvalPolicy = null)
        => MarkUnsignedDevelopmentHome(home, approvalPolicy ?? MachinePolicyStore.LoadRequired(), allowUnsignedDevelopment);

    internal static void RequireProductionHome(string home, MachinePolicySnapshot? approvalPolicy = null,
        CancellationToken cancellationToken = default)
    {
        home = Path.GetFullPath(home);
        var marker = Path.Combine(home, UnsignedDevelopmentMarker);
        OfflineBenchPaths.RejectLinks(marker);
        if (File.Exists(marker) || Directory.Exists(marker) || new FileInfo(marker).LinkTarget is not null)
        {
            throw new InvalidDataException("This OpenTAP home is permanently labeled for unsigned authoring development and cannot be loaded, exported, promoted or installed on a production route.");
        }
        var policy = approvalPolicy ?? MachinePolicyStore.LoadRequired(cancellationToken);
        _ = policy.RequireProductionHome(MachinePolicyInventory.HashHome(home, cancellationToken));
    }

    internal static void RequireHomeMode(string home, bool allowUnsignedDevelopment,
        MachinePolicySnapshot? approvalPolicy = null)
    {
        var marker = Path.Combine(Path.GetFullPath(home), UnsignedDevelopmentMarker);
        OfflineBenchPaths.RejectLinks(marker);
        if (!File.Exists(marker))
        {
            if (Directory.Exists(marker) || new FileInfo(marker).LinkTarget is not null)
                throw new InvalidDataException("Unsigned development home label is not a regular file.");
            return;
        }
        if (!allowUnsignedDevelopment) RequireProductionHome(home, approvalPolicy);
        var policy = approvalPolicy ?? MachinePolicyStore.LoadRequired();
        _ = policy.RequireUnsignedDevelopmentHome(home, allowUnsignedDevelopment);
        if (!MachinePolicySnapshot.SameHash(File.ReadAllText(marker).Trim(), policy.Sha256))
            throw new InvalidDataException("Unsigned development home belongs to another or revoked machine policy snapshot.");
    }

    internal static void RequirePackageIdentity(MachinePackagePin? pin, string name, string version)
    {
        if (pin is null) return;
        if (!pin.Name.Equals(name, StringComparison.Ordinal)
            || !pin.Version.Equals(version, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The authenticated package identity differs from its machine-policy pin.");
        }
    }

    private static void MarkUnsignedDevelopmentHome(string home, MachinePolicySnapshot policy, bool optedIn)
    {
        home = Path.GetFullPath(home);
        _ = policy.RequireUnsignedDevelopmentHome(home, optedIn);
        _ = Directory.CreateDirectory(home);
        var marker = Path.Combine(home, UnsignedDevelopmentMarker);
        OfflineBenchPaths.RejectLinks(marker);
        if (File.Exists(marker))
        {
            var existing = File.ReadAllText(marker).Trim();
            if (!MachinePolicySnapshot.SameHash(existing, policy.Sha256))
                throw new InvalidDataException("Unsigned development home belongs to another or revoked machine policy snapshot.");
            return;
        }
        if (Directory.Exists(marker) || new FileInfo(marker).LinkTarget is not null)
            throw new InvalidDataException("Unsigned development home label is not a regular file.");
        using var output = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        output.Write(System.Text.Encoding.ASCII.GetBytes(policy.Sha256 + "\n"));
    }
}

internal sealed record AuthoringArchiveSnapshot(byte[] Bytes, string Sha256);

internal sealed class ExecutablePackageReadBudget(long maximumBytes = ExecutablePackageTrust.MaximumPackageClosureBytes,
    int maximumEntries = 10_000)
{
    private readonly object _gate = new();
    private readonly HashSet<string> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expandedEntries = new(StringComparer.Ordinal);
    private long _remaining = maximumBytes;
    private int _remainingEntries = maximumEntries;

    internal void Consume(string sha256, long bytes)
    {
        if (!OfflineBenchPaths.IsHash(sha256) || bytes < 0)
            throw new InvalidDataException("OpenTAP package snapshot has an invalid aggregate-budget identity.");
        lock (_gate)
        {
            if (_snapshots.Contains(sha256)) return;
            if (bytes > _remaining)
                throw new InvalidDataException("OpenTAP package closure exceeds the supported aggregate size.");
            _ = _snapshots.Add(sha256);
            _remaining -= bytes;
        }
    }

    internal void ReserveExpanded(string sha256, string entry, long bytes)
    {
        if (!OfflineBenchPaths.IsHash(sha256) || string.IsNullOrEmpty(entry) || bytes < 0)
            throw new InvalidDataException("OpenTAP package entry has an invalid aggregate-budget identity.");
        lock (_gate)
        {
            var key = sha256 + "\n" + entry;
            if (_expandedEntries.Contains(key)) return;
            if (bytes > _remaining || _remainingEntries == 0)
                throw new InvalidDataException("OpenTAP package closure exceeds the supported aggregate expanded-payload or entry limit.");
            _ = _expandedEntries.Add(key);
            _remaining -= bytes;
            _remainingEntries--;
        }
    }
}
