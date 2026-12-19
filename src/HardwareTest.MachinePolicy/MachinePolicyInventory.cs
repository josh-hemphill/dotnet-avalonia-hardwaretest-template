using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace HardwareTest.MachinePolicy;

/// <summary>Bounded canonical digests for protected executable files and OpenTAP home inventories.</summary>
public static class MachinePolicyInventory
{
    public const long MaximumInventoryBytes = 512L * 1024 * 1024;
    public const int MaximumInventoryEntries = 10_000;

    public static string HashFile(string path, CancellationToken cancellationToken = default)
    {
        path = Path.GetFullPath(path);
        RejectLinks(path);
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < 0 || info.Length > MaximumInventoryBytes)
            throw new InvalidDataException($"Protected executable is missing or exceeds its size limit: {path}");
        return HashRegular(path, info.Length, cancellationToken);
    }

    public static string HashHome(string root, CancellationToken cancellationToken = default)
        => HashTree(root, MaximumInventoryBytes, false, cancellationToken);

    public static string HashStage(string root, CancellationToken cancellationToken = default)
        => HashTree(root, 4L * 1024 * 1024 * 1024, true, cancellationToken);

    private static string HashTree(string root, long byteLimit, bool stage, CancellationToken cancellationToken)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        RejectLinks(root);
        if (File.Exists(root)) throw new InvalidDataException("An OpenTAP home must be a directory.");
        if (!Directory.Exists(root)) return Convert.ToHexString(SHA256.HashData(Array.Empty<byte>()));

        var entries = new List<(string Relative, string Path, bool Directory)>();
        var portable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Walk(root);
        if (entries.Count > MaximumInventoryEntries)
            throw new InvalidDataException("OpenTAP home inventory exceeds the supported entry limit.");

        using var inventory = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long remaining = byteLimit;
        foreach (var entry in entries.OrderBy(item => item.Relative, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Append(inventory, entry.Directory ? (byte)'D' : (byte)'F');
            Append(inventory, Encoding.UTF8.GetBytes(entry.Relative));
            if (entry.Directory) continue;
            var info = new FileInfo(entry.Path);
            if (!info.Exists || info.Length < 0 || info.Length > remaining)
                throw new InvalidDataException("OpenTAP home inventory exceeds the supported aggregate size.");
            remaining -= info.Length;
            Append(inventory, info.Length);
            Append(inventory, Convert.FromHexString(HashRegular(entry.Path, info.Length, cancellationToken)));
            var mode = OperatingSystem.IsWindows() ? 0 : (int)File.GetUnixFileMode(entry.Path) & 0x1FF;
            Append(inventory, mode);
        }
        return Convert.ToHexString(inventory.GetHashAndReset());

        void Walk(string directory)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                RejectLinks(path);
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                RequirePortable(relative);
                if (!portable.Add(relative))
                    throw new InvalidDataException("OpenTAP home contains case-colliding paths.");
                var isDirectory = Directory.Exists(path);
                if (portable.Count > MaximumInventoryEntries)
                    throw new InvalidDataException("Too many staged entries.");
                // OpenTAP emits plain session logs beside its entry point during pack.
                // Traverse these directories and still hash every non-log file inside.
                if (stage && (relative is "SessionLogs" or "authoring/SessionLogs") && isDirectory)
                {
                    Walk(path);
                    continue;
                }
                if (stage && !isDirectory && relative is ".opentap_recent_logs" or "authoring/.opentap_recent_logs")
                    continue;
                if (stage && !isDirectory && relative.EndsWith(".txt", StringComparison.Ordinal)
                    && relative[..(relative.LastIndexOf('/') + 1)] is "SessionLogs/" or "authoring/SessionLogs/")
                    continue;
                entries.Add((relative, path, isDirectory));
                if (entries.Count > MaximumInventoryEntries)
                    throw new InvalidDataException("OpenTAP home inventory exceeds the supported entry limit.");
                if (isDirectory) Walk(path);
            }
        }
    }

    private static string HashRegular(string path, long expectedLength, CancellationToken cancellationToken)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long length = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = input.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            length = checked(length + read);
            if (length > expectedLength) throw new InvalidDataException("OpenTAP home file changed while its inventory was read.");
            hash.AppendData(buffer, 0, read);
        }
        RejectLinks(path);
        var after = new FileInfo(path);
        if (length != expectedLength || !after.Exists || after.Length != expectedLength)
            throw new InvalidDataException("OpenTAP home file changed while its inventory was read.");
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void Append(IncrementalHash hash, byte value) => hash.AppendData([value]);

    private static void Append(IncrementalHash hash, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        hash.AppendData(bytes);
    }

    private static void Append(IncrementalHash hash, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        hash.AppendData(bytes);
    }

    private static void Append(IncrementalHash hash, byte[] value)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, value.Length);
        hash.AppendData(length);
        hash.AppendData(value);
    }

    private static void RequirePortable(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || path.Contains(':')
            || path.Split('/').Any(part => part is "" or "." or ".." || part != part.TrimEnd('.', ' ')
                || part.Any(character => character < 32)))
        {
            throw new InvalidDataException("OpenTAP home inventory contains a non-portable path.");
        }
    }

    private static void RejectLinks(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            if (new FileInfo(current).LinkTarget is not null || new DirectoryInfo(current).LinkTarget is not null
                || ((File.Exists(current) || Directory.Exists(current))
                    && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0))
            {
                throw new InvalidDataException("Protected executable and home paths cannot traverse links or reparse points.");
            }
            if (Path.GetPathRoot(current) == current) break;
        }
    }
}
