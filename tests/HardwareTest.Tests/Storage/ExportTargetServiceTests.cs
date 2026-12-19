using HardwareTest.Core.Settings;
using HardwareTest.Core.Storage;
using HardwareTest.Tests.Fixtures;
using Xunit;

namespace HardwareTest.Tests.Storage;

public sealed partial class ExportTargetServiceTests
{
    [Fact]
    public void Revoked_authorization_after_first_copy_leaves_no_staging_or_package()
    {
        using var temp = new TempDataDirectory();
        var source = Path.Combine(temp.Path, "source");
        var targetRoot = Path.Combine(temp.Path, "export");
        _ = Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "first.txt"), "first");
        File.WriteAllText(Path.Combine(source, "second.txt"), "second");
        var target = Target(targetRoot);
        var service = new ExportTargetService(new AppSettings(), temp.Path, removableRoots: () => []);
        var authorization = new ExportPublicationAuthorization(() => true);
        ExportTargetService.StagedFileForTesting = copied =>
        {
            if (copied == 1) authorization.Revoke();
        };
        try
        {
            _ = Assert.Throws<UnauthorizedAccessException>(() => service.ExportPackage(target, "run",
                [(Path.Combine(source, "first.txt"), "first.txt"),
                 (Path.Combine(source, "second.txt"), "second.txt")], authorization));
        }
        finally { ExportTargetService.StagedFileForTesting = null; }

        Assert.Empty(Directory.EnumerateFileSystemEntries(targetRoot));
    }

    [Fact]
    public void Revoked_authorization_at_publication_move_never_makes_package_visible()
    {
        using var temp = new TempDataDirectory();
        var source = Path.Combine(temp.Path, "source.txt");
        var targetRoot = Path.Combine(temp.Path, "export");
        File.WriteAllText(source, "captured bytes");
        var target = Target(targetRoot);
        var service = new ExportTargetService(new AppSettings(), temp.Path, removableRoots: () => []);
        var authorization = new ExportPublicationAuthorization(() => true);
        ExportTargetService.BeforePublicationForTesting = _ => authorization.Revoke();
        try
        {
            _ = Assert.Throws<UnauthorizedAccessException>(() =>
                service.ExportPackage(target, "run", [(source, "evidence.txt")], authorization));
        }
        finally { ExportTargetService.BeforePublicationForTesting = null; }

        Assert.Empty(Directory.EnumerateFileSystemEntries(targetRoot));
    }

    [Fact]
    public void Authorization_publishes_once_and_replay_cannot_create_another_package()
    {
        using var temp = new TempDataDirectory();
        var source = Path.Combine(temp.Path, "source.txt");
        var targetRoot = Path.Combine(temp.Path, "export");
        File.WriteAllText(source, "stable bytes");
        var target = Target(targetRoot);
        var service = new ExportTargetService(new AppSettings(), temp.Path, removableRoots: () => []);
        var authorization = new ExportPublicationAuthorization(() => true);

        var published = service.ExportPackage(target, "run", [(source, "evidence.txt")], authorization);
        _ = Assert.Throws<UnauthorizedAccessException>(() =>
            service.ExportPackage(target, "run", [(source, "evidence.txt")], authorization));

        Assert.Equal("stable bytes", File.ReadAllText(Path.Combine(published, "evidence.txt")));
        Assert.Equal(published, Assert.Single(Directory.GetDirectories(targetRoot)));
    }

    [Fact]
    public void Racing_collision_consumes_authorization_and_requires_a_fresh_action()
    {
        using var temp = new TempDataDirectory();
        var source = Path.Combine(temp.Path, "source.txt");
        var targetRoot = Path.Combine(temp.Path, "export");
        File.WriteAllText(source, "new evidence");
        var target = Target(targetRoot);
        var service = new ExportTargetService(new AppSettings(), temp.Path, removableRoots: () => []);
        var consumed = new ExportPublicationAuthorization(() => true);
        ExportTargetService.BeforePublicationForTesting = destination =>
        {
            _ = Directory.CreateDirectory(destination);
            File.WriteAllText(Path.Combine(destination, "owner.txt"), "concurrent owner");
        };
        try
        {
            _ = Assert.Throws<IOException>(() =>
                service.ExportPackage(target, "run", [(source, "evidence.txt")], consumed));
        }
        finally { ExportTargetService.BeforePublicationForTesting = null; }

        _ = Assert.Throws<UnauthorizedAccessException>(() =>
            service.ExportPackage(target, "run", [(source, "evidence.txt")], consumed));
        var published = service.ExportPackage(target, "run", [(source, "evidence.txt")],
            new ExportPublicationAuthorization(() => true));

        Assert.Equal(Path.Combine(targetRoot, "run-2"), published);
        Assert.Equal("concurrent owner", File.ReadAllText(Path.Combine(targetRoot, "run", "owner.txt")));
        Assert.Equal("new evidence", File.ReadAllText(Path.Combine(published, "evidence.txt")));
    }

    private static ExportTarget Target(string root) => new()
    {
        Id = "test",
        DisplayName = "Test export",
        RootPath = root,
        AvailableBytes = long.MaxValue,
    };
}
