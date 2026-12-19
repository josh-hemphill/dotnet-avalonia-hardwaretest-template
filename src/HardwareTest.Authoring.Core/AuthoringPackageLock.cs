using System.Text.Json;
using HardwareTest.Deployment;
using HardwareTest.MachinePolicy;
using HardwareTest.OpenTap.Host;

namespace HardwareTest.Authoring;

internal static class AuthoringPackageLock
{
    internal static string Create(string workspaceRoot, string outputDirectory, string? packageFolder, string? repository,
        Action<string>? progress, MachinePolicySnapshot? approvalPolicy = null,
        AuthoringArchiveLimits? archiveLimits = null, Action<string>? beforeParse = null)
    {
        var rid = StationDeployment.CurrentRid;
        if (repository is not null) _ = AuthoringPackageDownloads.RepositoryUri(repository);
        var destination = Path.GetFullPath(outputDirectory);
        OfflineBenchPackageInventory.RequireRegular(destination);
        if (Path.Exists(destination)) throw new AuthoringWorkspaceException("Choose a new output directory for the OpenTAP package lock.");
        var policy = approvalPolicy ?? MachinePolicyStore.LoadRequired();
        var packageBudget = new ExecutablePackageReadBudget();

        var parent = Directory.CreateDirectory(Path.GetDirectoryName(destination)!).FullName;
        var inputs = Directory.CreateTempSubdirectory("ht-package-lock-");
        var stage = Path.Combine(parent, ".opentap-lock-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = new OfflineBenchExportOptions(OfflineBenchBundle.CurrentOS, OfflineBenchBundle.CurrentArchitecture,
                DownloadMissing: repository is not null, RepositoryUrl: repository ?? AuthoringPackageDownloads.DefaultRepository)
            { Progress = progress };
            var inventory = new OfflineBenchPackageInventory(inputs.FullName, options, CancellationToken.None,
                approvalPolicy: policy, packageBudget: packageBudget, archiveLimits: archiveLimits, beforeParse: beforeParse);
            var manifestPath = Path.Combine(Path.GetFullPath(workspaceRoot), AuthoringWorkspaceLoader.ManifestFileName);
            var captured = inventory.Capture(manifestPath);
            var workspace = AuthoringWorkspaceLoader.Load(workspaceRoot);
            if (workspace.IsReadOnly) throw new AuthoringWorkspaceException("Use a supported workspace manifest to prepare the OpenTAP package lock.");
            using var capturedManifest = new StreamReader(new MemoryStream(captured));
            var manifest = JsonSerializer.Deserialize(capturedManifest.ReadToEnd(), AuthoringJsonContext.Default.AuthoringManifest);
            if (JsonSerializer.Serialize(manifest, AuthoringJsonContext.Default.AuthoringManifest)
                != JsonSerializer.Serialize(workspace.Manifest, AuthoringJsonContext.Default.AuthoringManifest))
            {
                throw new AuthoringWorkspaceException("The workspace manifest changed during preparation. Save it and retry.");
            }

            // The release and any declared instrument adapters establish the baseline for this host RID.
            var baseline = new AuthoringManifest
            {
                Dependencies = [.. workspace.Manifest.Dependencies.Where(item => OfflineBenchBundle.IsRuntimeProvidedPackage(item.Package))],
                InstrumentComponentsPackage = workspace.Manifest.InstrumentComponentsPackage,
            };
            var home = new OpenTapHomeBootstrapper().BootstrapOwned(workspace with { Manifest = baseline }, new BootstrapOptions
            {
                HomeDirectory = Path.Combine(inputs.FullName, "home"),
                Offline = true,
            });
            inventory.AddReleaseBaseline(home);
            if (!string.IsNullOrWhiteSpace(packageFolder)) inventory.AddFolder(packageFolder, 0);
            foreach (var plugin in workspace.Manifest.PluginProjects)
                inventory.AddArchive(Path.GetFullPath(plugin, workspace.Root), 0);

            var dependencies = new OfflineBenchPackageResolver(inventory, inputs.FullName, options, CancellationToken.None, useReleaseBaseline: true)
                .Resolve(workspace.Manifest).Where(dependency => dependency.Archive.Length != 0).ToArray();
            _ = Directory.CreateDirectory(Path.Combine(stage, "packages"));
            var packages = new List<StationLockedWorkspacePackage>();
            var archives = new List<string>();
            foreach (var dependency in dependencies)
            {
                var sha256 = dependency.ArchiveSha256;
                var relative = $"packages/{sha256}.TapPackage";
                var path = Path.Combine(stage, relative);
                File.Copy(dependency.Archive, path);
                packages.Add(new(dependency.Name, dependency.ArchiveVersion, relative, sha256));
                archives.Add(path);
            }

            AuthoringLocalPackages.Install(archives, home, budget: packageBudget, approvalPolicy: policy,
                archiveLimits: archiveLimits, beforeParse: beforeParse);
            var packageLock = new StationWorkspacePackageLock(1, rid, [.. packages]);
            using (var output = File.Open(Path.Combine(stage, StationWorkspacePackages.LockFileName), FileMode.CreateNew, FileAccess.Write))
                JsonSerializer.Serialize(output, packageLock, StationDeploymentJson.Default.StationWorkspacePackageLock);
            inventory.Recheck();
            Directory.Move(stage, destination);
            return Path.Combine(destination, StationWorkspacePackages.LockFileName);
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
            inputs.Delete(recursive: true);
        }
    }
}
