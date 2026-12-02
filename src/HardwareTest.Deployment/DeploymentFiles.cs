using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace HardwareTest.Deployment;

internal static class DeploymentFiles
{
    public static string Under(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.IndexOfAny(['\\', ':', '\r', '\n']) >= 0
            || relative.Split('/').Any(part => part is "" or "." or ".." || part != part.TrimEnd('.', ' ')))
        {
            throw new InvalidDataException($"Expected a portable relative path, got '{relative}'.");
        }

        return Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
    }

    public static T Read<T>(string path, JsonTypeInfo<T> type)
    {
        RequireRegular(path);
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize(stream, type) ?? throw new InvalidDataException($"Empty document: {path}");
    }

    public static void Write<T>(string path, T value, JsonTypeInfo<T> type)
    {
        using var stream = File.Open(path, FileMode.CreateNew, FileAccess.Write);
        JsonSerializer.Serialize(stream, value, type);
    }

    public static void RequireRegular(string path)
    {
        var current = Path.GetFullPath(path);
        while (true)
        {
            var isLink = File.Exists(current) || Directory.Exists(current)
                ? File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)
                : new FileInfo(current).LinkTarget is not null;
            if (isLink)
            {
                throw new InvalidDataException($"Deployment paths must use regular files and directories: {current}");
            }

            var parent = Path.GetDirectoryName(current);
            if (parent is null) return;
            current = parent;
        }
    }

    public static IEnumerable<string> Tree(string directory)
    {
        RequireRegular(directory);
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal))
        {
            if (File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException($"Deployment payload contains a link: {entry}");
            if (Directory.Exists(entry))
            {
                foreach (var file in Tree(entry)) yield return file;
            }
            else
            {
                yield return entry;
            }
        }
    }

    public static string Relative(string directory, string path) => Path.GetRelativePath(directory, path).Replace(Path.DirectorySeparatorChar, '/');

    // OpenTAP may leave mutable log files in published trees or their nested tools.
    public static bool IsOpenTapLog(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        if (name.Equals(".opentap_recent_logs", StringComparison.OrdinalIgnoreCase)) return true;
        var parent = path[..(path.Length - name.Length)];
        return (parent.Equals("SessionLogs/", StringComparison.OrdinalIgnoreCase)
                || parent.EndsWith("/SessionLogs/", StringComparison.OrdinalIgnoreCase))
            && name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<string> HashAsync(string path, CancellationToken token)
    {
        RequireRegular(path);
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
    }

    public static void Copy(string source, string destination)
    {
        RequireRegular(source);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, overwrite: false);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(destination, File.GetUnixFileMode(source) & (UnixFileMode)0x1FF);
    }

    public static void CopyTree(string source, string destination, CancellationToken token)
    {
        foreach (var path in Tree(source))
        {
            token.ThrowIfCancellationRequested();
            Copy(path, Under(destination, Relative(source, path)));
        }
    }

    public static async Task ExtractReleaseAsync(string source, ReleaseAsset asset, string destination, CancellationToken token)
    {
        RequireRegular(source);
        using var stream = File.OpenRead(source);
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        if (!hash.Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Release archive SHA-256 differs from the pin.");
        stream.Position = 0;
        _ = Directory.CreateDirectory(destination);
        if (asset.Rid == "win-x64")
        {
            ExtractZip(stream, destination, token);
        }
        else
        {
            using var gzip = new GZipStream(stream, CompressionMode.Decompress);
            using var tar = new TarReader(gzip);
            while (tar.GetNextEntry() is { } entry)
            {
                token.ThrowIfCancellationRequested();
                var name = ArchiveName(entry.Name);
                if (name.Length == 0 && entry.EntryType == TarEntryType.Directory) continue;
                var path = Under(destination, name);
                if (IsOpenTapLog(name)) continue;
                if (entry.EntryType == TarEntryType.Directory)
                {
                    _ = Directory.CreateDirectory(path);
                }
                else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                {
                    _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var file = File.Open(path, FileMode.CreateNew, FileAccess.Write);
                    entry.DataStream?.CopyTo(file);
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, entry.Mode & (UnixFileMode)0x1FF);
                }
                else
                {
                    throw new InvalidDataException($"Unsupported release archive entry: {entry.Name}");
                }
            }
        }
    }

    private static void ExtractZip(Stream stream, string destination, CancellationToken token)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            var name = ArchiveName(entry.FullName);
            var directory = entry.FullName.EndsWith('/');
            if (directory && name.Length == 0) continue;
            var path = Under(destination, name);
            if (IsOpenTapLog(name)) continue;
            if (((entry.ExternalAttributes >> 16) & 0xF000) is not (0 or 0x4000 or 0x8000))
                throw new InvalidDataException($"Unsupported release archive entry: {entry.FullName}");
            if (directory)
            {
                _ = Directory.CreateDirectory(path);
            }
            else
            {
                _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                entry.ExtractToFile(path, overwrite: false);
            }
        }
    }

    private static string ArchiveName(string name) => (name.StartsWith("./", StringComparison.Ordinal) ? name[2..] : name).TrimEnd('/');

    public static async Task<TResult> PublishAsync<TResult>(string destination, Func<string, Task<TResult>> prepare, CancellationToken token)
    {
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        RequireRegular(destination);
        var parent = Path.GetDirectoryName(destination) ?? throw new IOException("Choose a new output directory below a parent directory.");
        if (Directory.Exists(destination) || File.Exists(destination)) throw new IOException($"Choose a new output directory: {destination}");
        _ = Directory.CreateDirectory(parent);
        // Allocate beside the final path so publication is a same-volume rename.
        var stage = Path.Combine(parent, $".hardwaretest-stage-{Guid.NewGuid():N}");
        _ = Directory.CreateDirectory(stage);
        try
        {
            var result = await prepare(stage).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Directory.Move(stage, destination);
            return result;
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }
}
