namespace HardwareTest.OpenTap.Host;

/// <summary>HardwareTest-owned execution counterpart; the base remains the genuine TAP release.</summary>
public static class StandaloneVisaPackage
{
    public const string PackageName = "HardwareTest Standalone VISA";
    public const string Version = "0.2.2";
    public static string BaseVersion => PublishedInstrumentComponents.BundledVersion;
    public const string OpenTapVersion = "9.35.0";
    public const string ArchiveName = "HardwareTest.Standalone.VISA." + Version + ".TapPackage";
    public const string WrapperFileName = "HardwareTest.OpenTap.StandaloneVisa.dll";
    public static string BundledSha256 { get; } = ComputeBundledSha256();

    public static Stream OpenArchive() => typeof(StandaloneVisaPackage).Assembly.GetManifestResourceStream(
        "HardwareTest.OpenTap.Host.StandaloneVisa.TapPackage")
        ?? throw new InvalidOperationException("The standalone VISA counterpart archive is missing from the host.");

    private static string ComputeBundledSha256()
    {
        using var archive = OpenArchive();
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(archive));
    }
}
