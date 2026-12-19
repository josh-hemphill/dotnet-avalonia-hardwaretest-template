namespace HardwareTest.Tests.Fixtures;

/// Creates and cleans a unique temp data directory for a test.
public sealed class TempDataDirectory : IDisposable
{
    public TempDataDirectory()
    {
        // macOS commonly returns /var/folders/... through the system /var link.
        // Create real test artifacts on the physical path, as required for plan admission.
        var root = System.IO.Path.GetTempPath();
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)
            && Directory.ResolveLinkTarget("/var", returnFinalTarget: true) is { } target)
        {
            root = target.FullName + root["/var".Length..];
        }

        Path = System.IO.Path.Combine(
            root,
            "HardwareTestTests",
            Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string RunsDirectory => System.IO.Path.Combine(Path, "runs");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch
        {
            // best effort cleanup
        }
    }
}
