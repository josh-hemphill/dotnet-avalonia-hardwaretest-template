using HardwareTest.OpenTap.Host;
using Xunit;

namespace HardwareTest.Authoring.Tests;

/// Only for tests that start with an existing valid installation. The seed is never
/// returned to a test. Each copy owns its files, including DLLs the case may corrupt.
public sealed class BundledHomeFixture : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ht-bundled-seed-" + Guid.NewGuid().ToString("N"));
    private OpenTapHome? _seed;

    public OpenTapHome CopyTo(string workspaceRoot)
    {
        // AuthoringOpenTap is serial. Avoid preparing anything for unrelated cold-start tests.
        _seed ??= new OpenTapHomeBootstrapper().Bootstrap(new AuthoringWorkspace(_root, new AuthoringManifest
        {
            Dependencies = [new() { Package = PublishedInstrumentComponents.PackageName, Version = PublishedInstrumentComponents.BundledVersion }]
        }, []), new() { HomeDirectory = Path.Combine(_root, "home"), Offline = true });

        var destination = Path.Combine(workspaceRoot, "home");
        Assert.False(Directory.Exists(destination));
        CopyTree(_seed.Root, destination);
        return new OpenTapHome(destination);
    }

    private static void CopyTree(string source, string destination)
    {
        _ = Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (var child in Directory.EnumerateDirectories(source))
            CopyTree(child, Path.Combine(destination, Path.GetFileName(child)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
