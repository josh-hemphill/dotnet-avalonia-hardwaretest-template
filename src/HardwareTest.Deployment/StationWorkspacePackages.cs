using System.IO.Compression;
using System.Security.Cryptography;
using HardwareTest.MachinePolicy;
using System.Xml;
using System.Xml.Linq;

namespace HardwareTest.Deployment;

/// Stages verified copies from a workspace package lock so imports use the exact checked bytes.
public static class StationWorkspacePackages
{
    public const string LockFileName = "opentap-packages.lock.json";

    private const long MaximumBytes = 512L * 1024 * 1024;
    internal const long MaximumClosureBytes = 2 * MaximumBytes;

    public static Task<string[]> StageLockedAsync(string lockPath, string scratch, string rid, CancellationToken token = default)
        => StageLockedAsync(lockPath, scratch, rid, token, null);

    internal static async Task<string[]> StageLockedAsync(string lockPath, string scratch, string rid,
        CancellationToken token, MachinePolicySnapshot? approvalPolicy)
    {
        lockPath = Path.GetFullPath(lockPath);
        var root = Path.GetDirectoryName(lockPath)!;
        var packageLock = DeploymentFiles.Read(lockPath, StationDeploymentJson.Default.StationWorkspacePackageLock);
        if (packageLock.SchemaVersion != 1 || packageLock.Rid != rid || packageLock.Packages is null)
            throw new InvalidDataException($"Expected an OpenTAP package lock with schema 1 for {rid}: {lockPath}");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var staged = new List<string>();
        if (packageLock.Packages.Length > 10_000) throw new InvalidDataException("Too many workspace packages.");
        var remaining = MaximumClosureBytes;
        foreach (var package in packageLock.Packages)
        {
            token.ThrowIfCancellationRequested();
            if (package is null || string.IsNullOrWhiteSpace(package.Name) || string.IsNullOrWhiteSpace(package.Version) || !names.Add(package.Name)
                || string.IsNullOrWhiteSpace(package.Source) || !paths.Add(package.Source))
            {
                throw new InvalidDataException($"Invalid or duplicate package in {lockPath}.");
            }

            var destination = Path.Combine(scratch, $"dependency-{staged.Count}.TapPackage");
            // Never open a workspace ZIP to interpret a mutable lock. Bind its identity to
            // the external pin, then bootstrap checks the actual metadata after preflight.
            approvalPolicy ??= MachinePolicyStore.LoadRequired(token);
            var approved = approvalPolicy.RequirePackage(package.Sha256);
            if ((approved.Name, approved.Version) != (package.Name, package.Version))
                throw new InvalidDataException($"Workspace package identity differs from its pin '{package.Name}' {package.Version}: {package.Source}");
            remaining -= await StageAsync(DeploymentFiles.Under(root, package.Source), destination,
                package.Sha256, token, remaining).ConfigureAwait(false);
            staged.Add(destination);
        }

        return [.. staged];
    }

    internal static (string Name, string Version) ReadIdentity(string archivePath)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var metadata = archive.Entries.Where(entry => Path.GetFileName(entry.FullName).Equals("package.xml", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (metadata.Length != 1)
            throw new InvalidDataException($"Expected one package.xml in workspace package: {archivePath}");

        using var stream = metadata[0].Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 8 * 1024 * 1024,
        });
        var identity = XDocument.Load(reader).Root;
        var name = ((string?)identity?.Attribute("Name"))?.Trim();
        var version = ((string?)identity?.Attribute("Version"))?.Trim();
        if (identity?.Name.LocalName != "Package" || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(version))
            throw new InvalidDataException($"Missing workspace package identity: {archivePath}");
        if (metadata[0].FullName != "package.xml" && metadata[0].FullName != $"Packages/{name}/package.xml")
            throw new InvalidDataException($"Package metadata must be at package.xml or Packages/{name}/package.xml: {archivePath}");
        return (name, version);
    }

    internal static async Task<long> StageAsync(string source, string destination, string sha256,
        CancellationToken token, long remaining)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.GetExtension(source).Equals(".TapPackage", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Expected a .TapPackage for workspace dependency: {source}");
        if (sha256 is null || sha256.Length != 64 || !sha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException($"Expected a SHA-256 pin for workspace dependency: {source}");
        DeploymentFiles.RequireRegular(destination);
        DeploymentFiles.RequireRegular(source);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var input = File.OpenRead(source);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        var limit = Math.Min(MaximumBytes, remaining);
        long copied = 0;
        var output = File.Open(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            {
                while (true)
                {
                    var count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, limit - copied + 1)), token).ConfigureAwait(false);
                    if (count == 0) break;
                    if (count > limit - copied) throw new InvalidDataException("Workspace package exceeds its byte budget.");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    copied += count;
                }
                if (!string.Equals(sha256, Convert.ToHexString(hash.GetHashAndReset()), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Workspace package SHA-256 differs from its pin: {source}");
                return copied;
            }
        }
        catch
        {
            File.Delete(destination);
            throw;
        }
    }
}
