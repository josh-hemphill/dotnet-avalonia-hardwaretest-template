using System.IO.Compression;
using System.Xml.Linq;
using HardwareTest.OpenTap.Host;
using OpenTap;
using OpenTap.Package;

namespace HardwareTest.Authoring;

/// Validates an incoming package against its own bytes before merging into a selected home.
internal static partial class AuthoringPackageImport
{
    internal static void Install(string path, string home, AuthoringManifest manifest, Action<string, string> copy,
        string? embeddedReleaseSha256 = null, bool allowUnsignedDevelopment = false,
        CancellationToken cancellationToken = default, ExecutablePackageReadBudget? budget = null,
        HardwareTest.MachinePolicy.MachinePolicySnapshot? approvalPolicy = null)
    {
        if (Directory.Exists(path))
        {
            RequireAuthenticity(() => ExecutablePackageTrust.RequireUnpackedDevelopmentPackage(home,
                allowUnsignedDevelopment, approvalPolicy));
            // Validate and publish the same owned bytes, even if the unpacked source changes later.
            var captured = AuthoringBuildService.CaptureTree(path, "import", true);
            if (captured.Files.Any(file => file.Target != file.Path)) throw new AuthoringWorkspaceException("Offline package cannot contain links.");
            var ownedFolder = Path.Combine(Path.GetTempPath(), "ht-import-folder-" + Guid.NewGuid().ToString("N"));
            _ = Directory.CreateDirectory(ownedFolder);
            try
            {
                foreach (var file in captured.Files)
                {
                    var destination = Path.Combine(ownedFolder, file.RelativePath);
                    AuthoringBuildService.EnsureContained(ownedFolder, destination);
                    _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    AuthoringBuildService.Materialize(file, destination);
                }
                var package = Validate(ownedFolder, Path.Combine(ownedFolder, "package.xml"), manifest, cancellationToken);
                PublishLayout(ownedFolder, "package.xml", package, home, (src, dest, token) => copy(src, dest), cancellationToken);
            }
            finally { Directory.Delete(ownedFolder, recursive: true); }
            return;
        }
        if (!path.EndsWith(".TapPackage", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new AuthoringWorkspaceException("Use a .TapPackage, .zip or unpacked package folder.");
        HardwareTest.OpenTap.Host.AuthoringArchiveSnapshot snapshot;
        try { snapshot = ExecutablePackageTrust.Capture(path, cancellationToken, budget); }
        catch (InvalidDataException error) { throw new AuthoringWorkspaceException(error.Message, error); }
        Install(snapshot, home, manifest, copy, embeddedReleaseSha256, allowUnsignedDevelopment,
            cancellationToken, approvalPolicy, budget);
    }

    internal static void Install(HardwareTest.OpenTap.Host.AuthoringArchiveSnapshot snapshot, string home, AuthoringManifest manifest,
        Action<string, string> copy, string? embeddedReleaseSha256 = null, bool allowUnsignedDevelopment = false,
        CancellationToken cancellationToken = default,
        HardwareTest.MachinePolicy.MachinePolicySnapshot? approvalPolicy = null,
        ExecutablePackageReadBudget? budget = null)
    {
        HardwareTest.MachinePolicy.MachinePackagePin? approval = null;
        RequireAuthenticity(() => approval = ExecutablePackageTrust.RequirePackageArchive(snapshot,
            embeddedReleaseSha256, home, allowUnsignedDevelopment, approvalPolicy));
        InstallAuthenticated(snapshot, approval, home, manifest, copy, cancellationToken, budget);
    }

    internal static void Install(HardwareTest.OpenTap.Host.AuthoringArchiveSnapshot snapshot, HardwareTest.MachinePolicy.MachinePolicySnapshot policy,
        string home, AuthoringManifest manifest, Action<string, string> copy,
        CancellationToken cancellationToken = default, ExecutablePackageReadBudget? budget = null)
    {
        HardwareTest.MachinePolicy.MachinePackagePin? approval = null;
        RequireAuthenticity(() => approval = ExecutablePackageTrust.RequirePackageArchive(snapshot, policy));
        InstallAuthenticated(snapshot, approval, home, manifest, copy, cancellationToken, budget);
    }

    internal static void InstallAuthenticated(HardwareTest.OpenTap.Host.AuthoringArchiveSnapshot snapshot,
        HardwareTest.MachinePolicy.MachinePackagePin? approval, string home, AuthoringManifest manifest,
        Action<string, string> copy, CancellationToken cancellationToken, ExecutablePackageReadBudget? budget,
        Action<string>? afterWrite = null, Action<string>? beforeParse = null, Action? beforeInspection = null)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ht-approved-" + Guid.NewGuid().ToString("N") + ".TapPackage");
        try
        {
            using var source = new MemoryStream(snapshot.Bytes, writable: false);
            var bounded = CaptureArchive(source, temp, cancellationToken, authorize: (digest, _) =>
            {
                if (!HardwareTest.MachinePolicy.MachinePolicySnapshot.SameHash(digest, snapshot.Sha256))
                    throw new AuthoringWorkspaceException("The approved archive changed.");
            }, beforeInspection: beforeInspection);
            Install(bounded, home, manifest, (src, dest, token) => copy(src, dest),
                cancellationToken, afterWrite, beforeParse, approval, budget);
        }
        finally { File.Delete(temp); }
    }

    private static void RequireAuthenticity(Action check)
    {
        try { check(); }
        catch (InvalidDataException error) { throw new AuthoringWorkspaceException(error.Message, error); }
    }
}
