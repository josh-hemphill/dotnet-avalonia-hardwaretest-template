using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;

namespace HardwareTest.Core.Reporting;

public sealed record ReportTemplateIdentity(string Source, string Path, string Sha256);

/// Freezes explicitly selected Typst entry points and their virtual libraries beside the run.
public static class ReportTemplateSnapshot
{
    public const string DirectoryName = "report-assets";
    private const string EntryName = "source.typ";
    private const int MaxBundleBytes = 32 * 1024 * 1024;

    public static bool IsKindId(string? id)
        => id is { Length: > 0 and <= 64 } && char.IsAsciiLetterOrDigit(id[0])
            && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_') && !IsReservedName(id);

    public static bool IsTemplatePath(string? path)
        => IsAssetPath(path) && path!.EndsWith(".typ", StringComparison.OrdinalIgnoreCase);

    public static Dictionary<string, ReportTemplateIdentity> Capture(string runDirectory, IReadOnlyList<string> kinds,
        IReadOnlyDictionary<string, string> programTemplates, string? programPath, AppSettings settings, CancellationToken token = default)
    {
        var resolved = new Dictionary<string, ReportTemplateIdentity>(StringComparer.OrdinalIgnoreCase);
        var bundles = new Dictionary<string, TypstReportAssets>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in kinds)
        {
            token.ThrowIfCancellationRequested();
            var kind = raw.Trim().ToLowerInvariant();
            if (!IsKindId(kind)) throw new InvalidDataException($"Invalid report kind '{raw}'.");
            if (bundles.ContainsKey(kind)) continue;
            var program = FindPath(programTemplates, kind);
            var station = FindPath(settings.ReportTemplates, kind);
            var path = program ?? station;
            if (path is null)
            {
                if (kind is not (ReportKinds.Status or ReportKinds.Certification))
                    throw new InvalidDataException($"Report kind '{kind}' requires a registered Typst template.");
                continue;
            }
            if (!IsTemplatePath(path) || (program is not null && !path.StartsWith("reports/", StringComparison.Ordinal)))
                throw new InvalidDataException($"Invalid Typst template path '{path}' for '{kind}'.");
            var root = program is null ? settings.DataDirectory : Path.GetDirectoryName(programPath);
            if (string.IsNullOrWhiteSpace(root)) throw new InvalidDataException($"Report kind '{kind}' has no configured asset directory.");
            if (program is null) root = Path.Combine(root, "reports");
            var template = RequireRegular(root, path);
            var assetRoot = Path.GetDirectoryName(template)!;
            var budget = MaxBundleBytes;
            var source = TypstReportAssets.DecodeSource(ReadBounded(template, ref budget));
            var libraries = TypstReportAssets.BundledLibraries();
            budget -= libraries.Values.Sum(bytes => bytes.Length);
            if (budget < 0) throw new InvalidDataException("Typst report assets exceed the 32 MiB bundle limit.");
            ReadLibraries(assetRoot, libraries, ref budget, token);
            var assets = new TypstReportAssets(source, libraries);
            resolved.Add(kind, new(program is null ? "station" : "program", path, Hash(assets)));
            bundles.Add(kind, assets);
        }

        if (bundles.Count == 0) return resolved;
        var target = Path.Combine(runDirectory, DirectoryName);
        var pending = Path.Combine(runDirectory, $".report-assets-{Guid.NewGuid():N}");
        try
        {
            foreach (var (kind, assets) in bundles)
            {
                token.ThrowIfCancellationRequested();
                var destination = Directory.CreateDirectory(Path.Combine(pending, kind)).FullName;
                File.WriteAllText(Path.Combine(destination, EntryName), assets.Template);
                foreach (var (path, bytes) in assets.Libraries)
                {
                    token.ThrowIfCancellationRequested();
                    var file = Path.Combine(destination, path);
                    _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllBytes(file, bytes);
                }
            }
            Directory.Move(pending, target);
        }
        finally
        {
            if (Directory.Exists(pending)) Directory.Delete(pending, recursive: true);
        }
        return resolved;
    }

    internal static TypstReportAssets Read(string runDirectory, string kind, ReportTemplateIdentity identity, CancellationToken token)
    {
        if (!IsKindId(kind)) throw new InvalidDataException($"Invalid report kind '{kind}'.");
        var path = RequireRegular(runDirectory, $"{DirectoryName}/{kind}/{EntryName}");
        var budget = MaxBundleBytes;
        var template = TypstReportAssets.DecodeSource(ReadBounded(path, ref budget));
        var libraries = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        ReadLibraries(Path.GetDirectoryName(path)!, libraries, ref budget, token);
        var assets = new TypstReportAssets(template, libraries);
        if (!string.Equals(Hash(assets), identity.Sha256, StringComparison.Ordinal))
            throw new InvalidDataException($"The saved Typst assets for '{kind}' differ from the original run. Restore the report assets before regenerating.");
        return assets;
    }

    private static string? FindPath(IReadOnlyDictionary<string, string>? templates, string kind)
    {
        if (templates is null) return null;
        var paths = templates.Where(pair => string.Equals(pair.Key, kind, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (paths.Length > 1) throw new InvalidDataException($"Report kind '{kind}' has conflicting template declarations.");
        return paths.Length == 0 ? null : paths[0].Value ?? throw new InvalidDataException($"Report kind '{kind}' has no template path.");
    }

    private static bool IsAssetPath(string? path)
        => !string.IsNullOrEmpty(path) && path.Split('/').All(segment => segment.Length > 0
            && segment is not ("." or "..") && !segment.EndsWith('.') && !IsReservedName(segment)
            && segment.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.'));

    private static bool IsReservedName(string name)
    {
        var stem = name.Split('.', 2)[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL"
            || (stem.Length == 4 && stem[3] is >= '0' and <= '9' && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)));
    }

    private static string RequireRegular(string root, string relative)
    {
        if (!IsAssetPath(relative)) throw new InvalidDataException($"Invalid report asset path '{relative}'.");
        var path = Path.GetFullPath(root);
        _ = RejectLink(path);
        foreach (var segment in relative.Split('/'))
        {
            path = Path.Combine(path, segment);
            _ = RejectLink(path);
        }
        return path;
    }

    private static FileAttributes RejectLink(string path)
    {
        var attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException($"Report assets cannot use symbolic links: '{path}'.");
        return attributes;
    }

    private static byte[] ReadBounded(string path, ref int budget)
    {
        using var file = File.OpenRead(path);
        if (file.Length > budget) throw new InvalidDataException("Typst report assets exceed the 32 MiB bundle limit.");
        var data = new byte[(int)file.Length];
        file.ReadExactly(data);
        if (file.ReadByte() != -1) throw new InvalidDataException($"Report asset changed while reading '{path}'.");
        budget -= data.Length;
        return data;
    }

    private static void ReadLibraries(string root, SortedDictionary<string, byte[]> libraries, ref int budget, CancellationToken token)
    {
        var libraryRoot = Path.Combine(root, "lib");
        if (!Directory.Exists(libraryRoot) && !File.Exists(libraryRoot)) return;
        var pending = new Stack<string>();
        pending.Push(libraryRoot);
        var observed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryPop(out var directory))
        {
            _ = RejectLink(directory);
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                if (RejectLink(entry).HasFlag(FileAttributes.Directory))
                {
                    pending.Push(entry);
                    continue;
                }
                var relative = Path.GetRelativePath(root, entry).Replace(Path.DirectorySeparatorChar, '/');
                if (!IsAssetPath(relative) || !observed.Add(relative))
                    throw new InvalidDataException($"Invalid or case-conflicting report library asset '{relative}'.");
                if (!libraries.ContainsKey(relative) && libraries.Keys.Any(key => string.Equals(key, relative, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException($"Use the bundled library's file name casing for '{relative}'.");
                libraries[relative] = ReadBounded(entry, ref budget);
            }
        }
    }

    private static string Hash(TypstReportAssets assets)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(EntryName, Encoding.UTF8.GetBytes(assets.Template));
        foreach (var (name, bytes) in assets.Libraries) Append(name, bytes);
        return Convert.ToHexStringLower(hash.GetHashAndReset());

        void Append(string name, byte[] bytes)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(name + "\0" + bytes.Length.ToString(CultureInfo.InvariantCulture) + "\0"));
            hash.AppendData(bytes);
        }
    }
}
