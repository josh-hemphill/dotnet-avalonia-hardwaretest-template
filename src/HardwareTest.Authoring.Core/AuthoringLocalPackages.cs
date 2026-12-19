using HardwareTest.OpenTap.Host;

namespace HardwareTest.Authoring;

internal static class AuthoringLocalPackages
{
    internal static void Install(IReadOnlyList<string> paths, OpenTapHome home, bool allowUnsignedDevelopment = false,
        CancellationToken cancellationToken = default, ExecutablePackageReadBudget? budget = null,
        HardwareTest.MachinePolicy.MachinePolicySnapshot? approvalPolicy = null,
        AuthoringArchiveLimits? archiveLimits = null, Action<string>? beforeParse = null)
    {
        var limits = archiveLimits ?? AuthoringArchiveLimits.Default;
        var operation = new AuthoringArchiveOperationBudget(limits);
        budget ??= new ExecutablePackageReadBudget();
        var dependencies = new List<AuthoringPackageDependency>();
        foreach (var path in paths)
        {
            HardwareTest.OpenTap.Host.AuthoringArchiveSnapshot snapshot;
            HardwareTest.MachinePolicy.MachinePackagePin? approval;
            try
            {
                snapshot = ExecutablePackageTrust.Capture(path, cancellationToken, budget);
                approval = ExecutablePackageTrust.RequirePackageArchive(snapshot, home: home.Root,
                    allowUnsignedDevelopment: allowUnsignedDevelopment, approvalPolicy: approvalPolicy);
            }
            catch (InvalidDataException error) { throw new AuthoringWorkspaceException(error.Message, error); }
            using (var input = new MemoryStream(snapshot.Bytes, writable: false))
                AuthoringPackageImport.PreflightPackage(input, limits, cancellationToken, operation);
            cancellationToken.ThrowIfCancellationRequested();
            beforeParse?.Invoke(path);
            var package = OfflineBenchArchive.Read(snapshot.Bytes, OfflineBenchBundle.CurrentOS,
                OfflineBenchBundle.CurrentArchitecture, cancellationToken, packageBudget: budget,
                packageSha256: snapshot.Sha256);
            try { ExecutablePackageTrust.RequirePackageIdentity(approval, package.Name, package.Version); }
            catch (InvalidDataException error) { throw new AuthoringWorkspaceException(error.Message, error); }
            if (OfflineBenchBundle.IsRuntimeProvidedPackage(package.Name))
                throw new AuthoringWorkspaceException($"Local OpenTAP package cannot replace a bundled dependency: {package.Name}");
            foreach (var (relative, bytes) in package.Payload)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = Path.Combine(home.Root, relative.Replace('/', Path.DirectorySeparatorChar));
                AuthoringBuildService.EnsureContained(home.Root, AuthoringBuildService.ResolvedPath(target));
                if (File.Exists(target)) throw new AuthoringWorkspaceException($"Local OpenTAP package conflicts with a prepared file: {relative}");
                _ = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using (var output = File.Open(target, FileMode.CreateNew)) output.Write(bytes);
                if (!OperatingSystem.IsWindows() && package.ExecutableModes.TryGetValue(relative, out var mode)) File.SetUnixFileMode(target, mode);
            }
            dependencies.AddRange(package.Dependencies.Select(dependency => new AuthoringPackageDependency
            {
                Package = dependency.Name,
                Version = dependency.VersionRange
            }));
        }

        var missing = AuthoringEnvironmentAssessment.Packages(new AuthoringManifest { Dependencies = dependencies }, home)
            .Where(requirement => !requirement.Satisfied).ToArray();
        if (missing.Length != 0)
            throw new AuthoringWorkspaceException("Local OpenTAP package dependencies are unavailable. " + string.Join("; ", missing.Select(requirement => requirement.DisplayText)));
    }
}
