using System.Reflection;

namespace HardwareTest.OpenTap.Host;

/// <summary>The pinned device-library package bundled with the tools.</summary>
public static class PublishedInstrumentComponents
{
    public const string PackageName = "InstrumentComponents.OpenTap";
    public const string Version = "0.4.0-alpha.1";
    public const string AssemblyVersion = "0.4.0.0";
    public const string ArchiveName = "InstrumentComponents.OpenTap.0.4.0-alpha.1.TapPackage";
    public const string Origin = "https://github.com/josh-hemphill/instrument-components/releases/download/v0.4.0-alpha.1/InstrumentComponents.OpenTap.0.4.0-alpha.1.TapPackage";
    public const string Sha256 = "e83997bf6ec38e0977b27f268ff25f8564ddb7d6046cb003dfff99f9ded094e4";

    public static string BundledSha256 { get; } = typeof(PublishedInstrumentComponents).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .SingleOrDefault(attribute => attribute.Key == "ApprovedInstrumentComponentsArchiveSha256")?.Value?.ToLowerInvariant() ?? Sha256;

    public static string BundledOrigin => BundledSha256 == Sha256 ? Origin : "Local source build. See source-build.json in the application distribution.";

    /// <summary>Opens an independent, caller-owned stream of the verified release archive.</summary>
    public static Stream OpenArchive() => typeof(PublishedInstrumentComponents).Assembly.GetManifestResourceStream(
        "HardwareTest.OpenTap.Host.InstrumentComponents.OpenTap.TapPackage")
        ?? throw new InvalidOperationException("The published InstrumentComponents archive is missing from the host.");

    /// <summary>Writes the archive to a new caller-owned file; never overwrites an existing file.</summary>
    public static void MaterializeArchive(string path)
    {
        using var source = OpenArchive();
        using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        source.CopyTo(target);
    }
}
