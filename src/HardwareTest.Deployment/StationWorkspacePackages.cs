using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace HardwareTest.Deployment;

/// Stages verified copies from a workspace package lock so imports use the exact checked bytes.
public static class StationWorkspacePackages
{
    public const string LockFileName = "opentap-packages.lock.json";

    public static async Task<string[]> StageLockedAsync(string lockPath, string scratch, string rid, CancellationToken token = default)
    {
        lockPath = Path.GetFullPath(lockPath);
        var root = Path.GetDirectoryName(lockPath)!;
        var packageLock = DeploymentFiles.Read(lockPath, StationDeploymentJson.Default.StationWorkspacePackageLock);
        if (packageLock.SchemaVersion != 1 || packageLock.Rid != rid || packageLock.Packages is null)
            throw new InvalidDataException($"Expected an OpenTAP package lock with schema 1 for {rid}: {lockPath}");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var staged = new List<string>();
        foreach (var package in packageLock.Packages)
        {
            token.ThrowIfCancellationRequested();
            if (package is null || string.IsNullOrWhiteSpace(package.Name) || string.IsNullOrWhiteSpace(package.Version) || !names.Add(package.Name)
                || string.IsNullOrWhiteSpace(package.Source) || !paths.Add(package.Source))
            {
                throw new InvalidDataException($"Invalid or duplicate package in {lockPath}.");
            }

            var destination = Path.Combine(scratch, $"dependency-{staged.Count}.TapPackage");
            await StageAsync(DeploymentFiles.Under(root, package.Source), destination, package.Sha256, token).ConfigureAwait(false);
            VerifyIdentity(destination, package);
            staged.Add(destination);
        }

        return [.. staged];
    }

    private static void VerifyIdentity(string archivePath, StationLockedWorkspacePackage package)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var metadata = archive.Entries.Where(entry => Path.GetFileName(entry.FullName).Equals("package.xml", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (metadata.Length != 1)
            throw new InvalidDataException($"Expected one package.xml for workspace dependency: {package.Source}");

        using var stream = metadata[0].Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 8 * 1024 * 1024,
        });
        var identity = XDocument.Load(reader).Root;
        if (identity?.Name.LocalName != "Package" || ((string?)identity.Attribute("Name"))?.Trim() != package.Name
            || ((string?)identity.Attribute("Version"))?.Trim() != package.Version)
        {
            throw new InvalidDataException($"Workspace package identity differs from its pin '{package.Name}' {package.Version}: {package.Source}");
        }
        if (metadata[0].FullName != "package.xml" && metadata[0].FullName != $"Packages/{package.Name}/package.xml")
            throw new InvalidDataException($"Package metadata must be at package.xml or Packages/{package.Name}/package.xml: {package.Source}");
    }

    internal static async Task StageAsync(string source, string destination, string sha256, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.GetExtension(source).Equals(".TapPackage", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Expected a .TapPackage for workspace dependency: {source}");
        if (sha256 is null || sha256.Length != 64 || !sha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException($"Expected a SHA-256 pin for workspace dependency: {source}");
        DeploymentFiles.RequireRegular(destination);
        DeploymentFiles.Copy(source, destination);
        if (!string.Equals(sha256, await DeploymentFiles.HashAsync(destination, token).ConfigureAwait(false), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Workspace package SHA-256 differs from its pin: {source}");
    }
}
