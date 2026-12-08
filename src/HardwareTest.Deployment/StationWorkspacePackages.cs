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
            staged.Add(destination);
        }

        return [.. staged];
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
