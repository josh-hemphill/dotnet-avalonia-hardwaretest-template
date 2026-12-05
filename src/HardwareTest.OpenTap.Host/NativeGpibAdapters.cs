using System.IO.Compression;
using System.Reflection;

namespace HardwareTest.OpenTap.Host;

/// Load the pinned adapters only in execution processes with commissioned GPIB.
internal static class NativeGpibAdapters
{
    private static readonly Lazy<DirectoryInfo> Stage = new(CreateStage);
    private static readonly Lazy<Assembly> Connector = new(() => Load("InstrumentComponents.Visa.dll"));
    private static readonly Lazy<Assembly> OpenTapProvider = new(() => Load("InstrumentComponents.OpenTap.Visa.dll"));

    public static void EnsureConnector() => _ = Connector.Value;

    public static void EnsureOpenTapProvider()
    {
        EnsureConnector();
        _ = OpenTapProvider.Value;
    }

    private static Assembly Load(string fileName)
    {
        using var archive = StandaloneVisaPackage.OpenArchive();
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read);
        using var source = (zip.GetEntry(fileName)
            ?? throw new InvalidDataException($"The embedded VISA package is missing '{fileName}'.")).Open();
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        var bytes = buffer.ToArray();
        var path = Path.Combine(Stage.Value.FullName, fileName);
        File.WriteAllBytes(path, bytes);
        return OwnedInstrumentLibrary.Load(bytes, path);
    }

    private static DirectoryInfo CreateStage()
    {
        var directory = Directory.CreateTempSubdirectory("ht-native-gpib-");
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { directory.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        };
        return directory;
    }
}
