using HardwareTest.OpenTap.Host;

namespace HardwareTest.Authoring;

internal static class AuthoringLocalPackages
{
    internal static void Install(IReadOnlyList<string> paths, OpenTapHome home)
    {
        var dependencies = new List<AuthoringPackageDependency>();
        foreach (var path in paths)
        {
            var file = new FileInfo(path);
            if (!file.Exists) throw new AuthoringWorkspaceException($"Local OpenTAP package was not found: {path}");
            if (file.Length > OfflineBenchArchive.MaximumFileBytes) throw new AuthoringWorkspaceException($"Local OpenTAP package exceeds the supported size: {path}");
            var package = OfflineBenchArchive.Read(File.ReadAllBytes(path), OfflineBenchBundle.CurrentOS, OfflineBenchBundle.CurrentArchitecture, CancellationToken.None);
            if (OfflineBenchBundle.IsRuntimeProvidedPackage(package.Name))
                throw new AuthoringWorkspaceException($"Local OpenTAP package cannot replace a bundled dependency: {package.Name}");
            foreach (var (relative, bytes) in package.Payload)
            {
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
