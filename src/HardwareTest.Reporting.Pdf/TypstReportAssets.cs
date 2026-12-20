using System.Text;
using TypstInterop.Abstractions;

namespace HardwareTest.Reporting.Pdf;

/// Resolves the main source and its virtual lib tree for one Typst compilation.
public sealed record TypstReportAssets(string Template, IReadOnlyDictionary<string, byte[]> Libraries)
{
    private const string ResourcePrefix = "HardwareTest.ReportTemplates/";
    private const string LibraryPrefix = "lib/";
    private static readonly Lazy<IReadOnlyDictionary<string, byte[]>> Bundled = new(ReadBundled);

    /// True only when the entry point and all its libraries came from embedded resources.
    public bool IsBundled { get; private init; }

    public static TypstReportAssets Load(string templateName, string? dataDirectory, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (templateName.Length == 0 || templateName is "." or ".." || templateName.IndexOfAny(['/', '\\', ':']) >= 0)
            throw new InvalidOperationException($"Invalid report template name '{templateName}'.");

        var root = string.IsNullOrWhiteSpace(dataDirectory) ? null : Path.Combine(dataDirectory, "reports");
        var template = LoadTemplate(templateName, root, out var bundled);
        var libraries = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (path, bytes) in Bundled.Value)
        {
            if (!path.StartsWith(LibraryPrefix, StringComparison.Ordinal)) continue;
            cancellationToken.ThrowIfCancellationRequested();
            var name = path[LibraryPrefix.Length..];
            // Existing stations can override a bundled top-level helper beside the template.
            var legacy = root is not null && !name.Contains('/') ? Path.Combine(root, name) : null;
            if (File.Exists(legacy))
            {
                bundled = false;
                libraries.Add(path, File.ReadAllBytes(legacy));
            }
            else
            {
                libraries.Add(path, [.. bytes]);
            }
        }

        if (root is not null)
        {
            var libraryRoot = Path.Combine(root, "lib");
            if (Directory.Exists(libraryRoot))
            {
                var enumeration = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var file in Directory.EnumerateFiles(libraryRoot, "*", enumeration))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var path = Path.GetRelativePath(libraryRoot, file).Replace(Path.DirectorySeparatorChar, '/');
                    bundled = false;
                    libraries[LibraryPrefix + path] = File.ReadAllBytes(file);
                }
            }
        }

        return new(template, libraries) { IsBundled = bundled };
    }

    private static string LoadTemplate(string name, string? root, out bool bundled)
    {
        bundled = false;
        if (root is not null)
        {
            var template = Path.Combine(root, name);
            if (File.Exists(template)) return File.ReadAllText(template, Encoding.UTF8);
            var legacy = Path.Combine(root, "lib", name);
            if (File.Exists(legacy)) return File.ReadAllText(legacy, Encoding.UTF8);
        }

        bundled = true;
        return DecodeSource(Bundled.Value.TryGetValue(name, out var bytes) || Bundled.Value.TryGetValue(LibraryPrefix + name, out bytes)
            ? bytes : throw new InvalidOperationException($"Embedded Typst resource '{name}' was not found."));
    }

    /// Returns independent copies of the bundled Typst library files, including their virtual paths.
    public static SortedDictionary<string, byte[]> BundledLibraries()
    {
        var libraries = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (path, bytes) in Bundled.Value)
            if (path.StartsWith(LibraryPrefix, StringComparison.Ordinal)) libraries.Add(path, [.. bytes]);
        return libraries;
    }

    public static string DecodeSource(byte[] bytes)
    {
        using var source = new MemoryStream(bytes);
        using var reader = new StreamReader(source, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    internal ITypstConfigurator RegisterLibraries(ITypstConfigurator builder, CancellationToken cancellationToken)
    {
        foreach (var (path, bytes) in Libraries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The text overload registers importable Typst source.
            if (path.EndsWith(".typ", StringComparison.OrdinalIgnoreCase))
                builder = builder.WithFile(path, DecodeSource(bytes), Encoding.UTF8);
            builder = builder.WithFile(path, bytes);
        }
        return builder;
    }

    private static Dictionary<string, byte[]> ReadBundled()
    {
        var assembly = typeof(TypstReportAssets).Assembly;
        var assets = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            if (!resource.StartsWith(ResourcePrefix, StringComparison.Ordinal)) continue;
            var path = resource[ResourcePrefix.Length..].Replace('\\', '/');
            using var stream = assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidOperationException($"Unable to open embedded resource '{resource}'.");
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            assets.Add(path, bytes.ToArray());
        }

        return assets;
    }
}
