using System.Reflection;

namespace HardwareTest.OpenTap.Host;

/// <summary>The pinned device-library package bundled with the tools.</summary>
public static class PublishedInstrumentComponents
{
    public const string PackageName = "InstrumentComponents.OpenTap";
    public const string Version = "0.4.0-alpha.5";
    public const string AssemblyVersion = "0.4.0.0";
    public const string ArchiveName = "InstrumentComponents.OpenTap.0.4.0-alpha.5.TapPackage";
    public const string Origin = "https://github.com/josh-hemphill/instrument-components/releases/download/v0.4.0-alpha.5/InstrumentComponents.OpenTap.0.4.0-alpha.5.TapPackage";
    public const string Sha256 = "bacb2502d2d52d742ed061ea8acffe50dd68a99923c5939869bf2e85403d8442";

    public static string BundledSha256 { get; } = typeof(PublishedInstrumentComponents).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .SingleOrDefault(attribute => attribute.Key == "ApprovedInstrumentComponentsArchiveSha256")?.Value?.ToLowerInvariant() ?? Sha256;

    /// <summary>The public release version or an explicitly approved bundle version.</summary>
    public static string BundledVersion { get; } = typeof(PublishedInstrumentComponents).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .SingleOrDefault(attribute => attribute.Key == "ApprovedInstrumentComponentsBundleVersion")?.Value ?? Version;

    public static string BundledArchiveName => "InstrumentComponents.OpenTap." + BundledVersion + ".TapPackage";

    public static string BundledOrigin => BundledSha256 == Sha256 ? Origin : "Caller-approved candidate. See the package cohort or source-build receipt in the application distribution.";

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
