using HardwareTest.Core.IO;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Settings;
using Serilog;
using System.Security.Cryptography;

namespace HardwareTest.Core.Storage;

public sealed class ExportTarget
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string RootPath { get; init; }
    public bool IsRemovable { get; init; }
    public long? AvailableBytes { get; init; }
}

public interface IExportTargetService
{
    IReadOnlyList<ExportTarget> ListTargets();
    /// Atomically write bytes under the target (temp → flush → rename).
    string WriteAtomic(ExportTarget target, string relativePath, byte[] content, long? minFreeBytes = null);
    /// Publishes a package folder under the target and returns its path. Re-exports use a new directory.
    string ExportPackage(ExportTarget target, string packageFolderName,
        IEnumerable<(string SourcePath, string RelativeName)> files,
        ExportPublicationAuthorization? authorization = null);
}

/// <summary>One publication decision that is rechecked and consumed immediately before package visibility.</summary>
public sealed class ExportPublicationAuthorization(Func<bool> policy, ReportActionAuthorization? report = null)
{
    private readonly object _gate = new();
    private int _state;

    public void Revoke()
    {
        lock (_gate)
        {
            if (_state == 0) _state = 2;
        }
    }

    public void ValidateAndConsume(string staging)
    {
        ValidateConsumeAndPublish(staging, () => { });
    }

    internal void ValidateConsumeAndPublish(string staging, Action publication)
    {
        ArgumentNullException.ThrowIfNull(publication);
        lock (_gate)
        {
            ValidateAndConsumeCore();
            if (report is not null)
            {
                if (report.Action != ReportActionKind.ExportPackage)
                    throw new InvalidOperationException("Report authorization does not match package export.");
                report.Consume(new ReportActionSubmission(staging, IsPackage: true));
            }
            publication();
        }
    }

    private void ValidateAndConsumeCore()
    {
        if (_state != 0 || !policy())
            throw new UnauthorizedAccessException("Export authorization is no longer valid; authorize a fresh export.");
        _state = 1;
    }
}

/// Removable media + configured ExportDirectory targets with atomic writes.
public sealed class ExportTargetService(
    AppSettings settings,
    string dataDirectory,
    ILogger? log = null,
    Func<IEnumerable<ExportTarget>>? removableRoots = null) : IExportTargetService
{
    [ThreadStatic]
    internal static Action<int>? StagedFileForTesting;
    [ThreadStatic]
    internal static Action<string>? BeforePublicationForTesting;

    private readonly AppSettings _settings = settings;
    private readonly string _dataDirectory = dataDirectory;
    private readonly ILogger? _log = log;
    private readonly Func<IEnumerable<ExportTarget>>? _removableRoots = removableRoots;

    public IReadOnlyList<ExportTarget> ListTargets()
    {
        var list = new List<ExportTarget>();
        var removable = (_removableRoots?.Invoke() ?? DetectRemovableRoots()).ToList();
        var configured = string.IsNullOrWhiteSpace(_settings.ExportDirectory)
            ? null
            : new ExportTarget
            {
                Id = "configured",
                DisplayName = FormatDisplayName("Export directory", Path.GetFullPath(_settings.ExportDirectory.Trim())),
                RootPath = Path.GetFullPath(_settings.ExportDirectory.Trim()),
                IsRemovable = false,
                AvailableBytes = TryAvailable(_settings.ExportDirectory),
            };

        if (_settings.PreferRemovableExport)
        {
            list.AddRange(removable);
            if (configured is not null)
            {
                list.Add(configured);
            }
        }
        else
        {
            if (configured is not null)
            {
                list.Add(configured);
            }

            list.AddRange(removable);
        }

        // Local fallback under data/exports when nothing else is listed.
        if (list.Count == 0)
        {
            var local = Path.Combine(_dataDirectory, "exports");
            list.Add(new ExportTarget
            {
                Id = "local-exports",
                DisplayName = FormatDisplayName("Local exports", local),
                RootPath = local,
                IsRemovable = false,
                AvailableBytes = TryAvailable(_dataDirectory),
            });
        }

        return list;
    }

    public string WriteAtomic(ExportTarget target, string relativePath, byte[] content, long? minFreeBytes = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(content);
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ArgumentException("Relative path is required.", nameof(relativePath));
        }

        EnsureSpace(target, content.LongLength, minFreeBytes);
        var relative = SanitizeRelative(relativePath);
        var segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        var dest = PathContainment.CombineUnderRoot(target.RootPath, segments);
        var dir = Path.GetDirectoryName(dest) ?? NormalizeRootPath(target.RootPath);
        _ = Directory.CreateDirectory(dir);
        var temp = dest + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, content);
            using (var fs = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(dest))
            {
                File.Delete(dest);
            }

            File.Move(temp, dest);
            return dest;
        }
        finally
        {
            if (File.Exists(temp))
            {
                try
                {
                    File.Delete(temp);
                }
                catch
                {
                    // best effort
                }
            }
        }
    }

    public string ExportPackage(
        ExportTarget target,
        string packageFolderName,
        IEnumerable<(string SourcePath, string RelativeName)> files,
        ExportPublicationAuthorization? authorization = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        var safeName = Sanitize(packageFolderName);
        var packageRoot = PathContainment.CombineUnderRoot(target.RootPath, safeName);
        _ = Directory.CreateDirectory(NormalizeRootPath(target.RootPath));

        long total = 0;
        var fileList = files.ToList();
        foreach (var (source, _) in fileList)
        {
            if (File.Exists(source))
            {
                total += new FileInfo(source).Length;
            }
        }

        EnsureSpace(target, total, minFreeBytes: null);

        var destination = FirstAvailableDestination(packageRoot);
        var staging = packageRoot + ".tmp-" + Guid.NewGuid().ToString("N");
        _ = Directory.CreateDirectory(staging);
        try
        {
            var staged = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < fileList.Count; index++)
            {
                var (source, relative) = fileList[index];
                if (!File.Exists(source))
                {
                    _log?.Warning("Export source disappeared: {Path}", source);
                    throw new FileNotFoundException("An export source disappeared before it could be copied.", source);
                }

                var dest = PathContainment.CombineUnderRoot(
                    staging,
                    SanitizeRelative(relative).Split(
                        [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                        StringSplitOptions.RemoveEmptyEntries));
                _ = Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (!staged.TryAdd(dest, CopyAndHash(source, dest)))
                    throw new IOException($"An export package contains duplicate destination '{relative}'.");
                StagedFileForTesting?.Invoke(index + 1);
            }

            var observed = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).ToArray();
            if (observed.Length != staged.Count)
                throw new InvalidDataException("Export staging contains unexpected files.");
            foreach (var path in observed)
            {
                if (!staged.TryGetValue(path, out var expected)
                    || !SHA256.HashData(File.ReadAllBytes(path)).AsSpan().SequenceEqual(expected))
                    throw new InvalidDataException("Export staging changed before publication.");
            }

            BeforePublicationForTesting?.Invoke(destination);
            (authorization ?? new ExportPublicationAuthorization(() => true)).ValidateConsumeAndPublish(staging, () =>
            {
                try { Directory.Move(staging, destination); }
                catch (IOException error) when (Directory.Exists(destination) || File.Exists(destination))
                {
                    throw new IOException("The export destination was claimed during publication; authorize a fresh export.", error);
                }
            });
            return destination;
        }
        finally
        {
            authorization?.Revoke();
            if (Directory.Exists(staging))
            {
                try
                {
                    Directory.Delete(staging, recursive: true);
                }
                catch
                {
                    // best effort
                }
            }
        }
    }

    private static string FirstAvailableDestination(string packageRoot)
    {
        for (var index = 1; ; index++)
        {
            var destination = index == 1 ? packageRoot : FormattableString.Invariant($"{packageRoot}-{index}");
            if (!Directory.Exists(destination) && !File.Exists(destination)) return destination;
        }
    }

    private static byte[] CopyAndHash(string sourcePath, string destinationPath)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var destination = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[81920];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) != 0)
        {
            hash.AppendData(buffer, 0, read);
            destination.Write(buffer, 0, read);
        }
        destination.Flush(flushToDisk: true);
        return hash.GetHashAndReset();
    }

    private void EnsureSpace(ExportTarget target, long neededBytes, long? minFreeBytes)
    {
        var available = target.AvailableBytes ?? TryAvailable(target.RootPath);
        if (available is null)
        {
            return;
        }

        var required = Math.Max(neededBytes, minFreeBytes ?? 0);
        if (available.Value < required)
        {
            throw new IOException(
                $"Not enough free space on {target.DisplayName} ({StorageHealthService.FormatBytes(available.Value)} free, need {StorageHealthService.FormatBytes(required)}).");
        }
    }

    private static IEnumerable<ExportTarget> DetectRemovableRoots()
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Removable)
                {
                    continue;
                }

                yield return new ExportTarget
                {
                    Id = "removable:" + drive.Name.TrimEnd('\\', '/'),
                    DisplayName = FormatDisplayName("Removable", drive.RootDirectory.FullName),
                    RootPath = drive.RootDirectory.FullName,
                    IsRemovable = true,
                    AvailableBytes = drive.AvailableFreeSpace,
                };
            }

            yield break;
        }

        foreach (var mediaRoot in new[] { "/media", "/run/media" })
        {
            if (!Directory.Exists(mediaRoot))
            {
                continue;
            }

            foreach (var userDir in Directory.EnumerateDirectories(mediaRoot))
            {
                IEnumerable<string> mounts;
                try
                {
                    mounts = Directory.EnumerateDirectories(userDir);
                }
                catch
                {
                    continue;
                }

                foreach (var mount in mounts)
                {
                    yield return new ExportTarget
                    {
                        Id = "removable:" + mount,
                        DisplayName = FormatDisplayName($"Removable ({Path.GetFileName(mount)})", mount),
                        RootPath = mount,
                        IsRemovable = true,
                        AvailableBytes = TryAvailable(mount),
                    };
                }
            }
        }
    }

    internal static string FormatDisplayName(string kind, string path)
        => string.IsNullOrWhiteSpace(path) ? kind : $"{kind} — {path}";

    private static long? TryAvailable(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root))
            {
                return null;
            }

            var info = new DriveInfo(root);
            return info.IsReady ? info.AvailableFreeSpace : null;
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeRootPath(string root)
        => Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string Sanitize(string name)
    {
        var cleaned = PortableFileNames.Sanitize(name);
        return string.IsNullOrWhiteSpace(cleaned) || cleaned is "_" ? "export" : cleaned.Trim();
    }

    private static string SanitizeRelative(string relative)
    {
        var parts = relative.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => part is not "." and not "..")
            .Select(Sanitize)
            .Where(part => !string.IsNullOrWhiteSpace(part))
            .ToArray();
        if (parts.Length == 0)
        {
            throw new ArgumentException("Relative path is required.", nameof(relative));
        }

        return Path.Combine(parts);
    }
}
