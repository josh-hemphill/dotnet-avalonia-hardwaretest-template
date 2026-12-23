using System.IO.Compression;

namespace HardwareTest.Deployment;

public sealed partial class StationDeployment
{
    internal static void StageProgram(StationRecipe recipe, string input, string app)
    {
        var source = Resolve(input, recipe.ProgramDirectory!);
        var destination = Path.Combine(app, "Programs", recipe.ProgramId);
        // An existing Authoring receipt is part of the input. Never silently reissue it.
        DeploymentFiles.RequireRegular(Path.Combine(source, HandoffName));
        if (File.Exists(Path.Combine(source, HandoffName)) && !recipe.ProgramAssets.Contains(HandoffName, StringComparer.Ordinal))
            DeploymentFiles.Copy(Path.Combine(source, HandoffName), Path.Combine(destination, HandoffName));
        foreach (var relative in new[] { recipe.ProgramId + ".TapPlan", recipe.ProgramId + ".program.json" }.Concat(recipe.ProgramAssets))
            DeploymentFiles.Copy(DeploymentFiles.Under(source, relative), DeploymentFiles.Under(destination, relative));
    }

    private static string[] StagePlugins(StationRecipe recipe, string input, string stage, string rid)
    {
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (recipe.ProductPlugin is { } plugin)
        {
            foreach (var file in StationProductPluginFiles.Capture(input, recipe, plugin, rid))
            {
                var relative = "plugins/" + file.Destination;
                var destination = DeploymentFiles.Under(Path.Combine(stage, "seed"), relative);
                _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using (var output = new FileStream(destination, FileMode.CreateNew)) output.Write(file.Bytes);
                if (!OperatingSystem.IsWindows() && file.Mode is { } mode) File.SetUnixFileMode(destination, mode);
                _ = directories.Add(relative[..relative.LastIndexOf('/')]);
            }
            return [.. directories.Order(StringComparer.Ordinal)];
        }
        foreach (var file in recipe.PluginFiles.Where(file => file.Rid is null || file.Rid == rid))
        {
            var relative = "plugins/" + file.Destination;
            DeploymentFiles.Copy(Resolve(input, file.Source), DeploymentFiles.Under(Path.Combine(stage, "seed"), relative));
            _ = directories.Add(relative[..relative.LastIndexOf('/')]);
        }
        return [.. directories.Order(StringComparer.Ordinal)];
    }

    private static async Task PackWorkspaceAsync(StationRecipe recipe, string input, string app, string stage,
        string rid, string releaseSha256, string buildImage, CancellationToken token)
    {
        var workspace = Resolve(input, recipe.Workspace!);
        var author = Executable(Path.Combine(buildImage, "authoring"), "HardwareTest.Authoring");
        var scratch = Directory.CreateTempSubdirectory("hardwaretest-station-pack-");
        try
        {
            var home = Path.Combine(scratch.FullName, "home");
            var dist = Path.Combine(scratch.FullName, "dist");
            if (recipe.AuthoringHome is not null) DeploymentFiles.CopyTree(Resolve(input, recipe.AuthoringHome), home, token);
            var localPackages = await StageWorkspacePackagesAsync(recipe, input, scratch.FullName, rid, token).ConfigureAwait(false);
            var packageArguments = localPackages.SelectMany(path => new[] { "--local-package", path });
            var buildHost = ResolveBuildHost();
            var runtime = Path.Combine(buildImage, "tap.dll");
            var policy = HardwareTest.MachinePolicy.MachinePolicyStore.LoadRequired(token);
            RequireStage();
            var stageArguments = new[] { "--deployment-release-sha256", releaseSha256,
                "--deployment-runtime-identifier", rid, "--deployment-build-host", buildHost,
                "--deployment-runtime", runtime };
            _ = await DeploymentProcess.RunAsync(author, ["--bootstrap", workspace, "--offline", "--opentap-home", home,
                .. packageArguments, .. stageArguments], stage, token).ConfigureAwait(false);
            // Packing runs strict validation on the plans included in the shipping manifest.
            RequireStage();
            _ = await DeploymentProcess.RunAsync(author, ["--pack", workspace, "--offline", "--out", dist,
                "--opentap-home", home, .. stageArguments], stage, token).ConfigureAwait(false);
            RequireStage();
            var packed = DeploymentFiles.Read(Path.Combine(dist, "ship-manifest.json"), DeploymentInputJson.Default.PackedWorkspace);
            var packages = packed.Files.Where(file => file.EndsWith(".TapPackage", StringComparison.OrdinalIgnoreCase))
                .Select(file => DeploymentFiles.Under(dist, file)).ToArray();
            if (packages.Length == 0) throw new InvalidDataException("The saved workspace did not produce a program TapPackage.");
            var prior = buildImage == app ? null : await InventoryAsync(stage, token).ConfigureAwait(false);
            // The Authoring home contains the exact package metadata used for validation.
            // Keep the Operator's released bytes wherever the payload overlaps.
            await CopyPreparedPackagesAsync(home, app, localPackages, token).ConfigureAwait(false);
            var target = app;
            Dictionary<string, string>? packedFiles = null;
            if (prior is not null)
            {
                packedFiles = await CheckPackedFilesAsync(app, packages, token).ConfigureAwait(false);
                target = Path.Combine(scratch.FullName, "installed");
                await CopyPreparedPackagesAsync(home, target, localPackages, token).ConfigureAwait(false);
            }
            var repository = Directory.CreateDirectory(Path.Combine(scratch.FullName, "local-repository")).FullName;
            // Use the build host's .NET installation, as Authoring does for package creation.
            // The Windows tap.exe apphost can bind to the Operator's colocated self-contained runtime.
            _ = await DeploymentProcess.RunAsync(buildHost, [Path.Combine(buildImage, "tap.dll"), "package", "install", "--non-interactive",
                "--unpack-only", "--no-cache", "--repository", repository, "--target", target, .. packages], scratch.FullName, token).ConfigureAwait(false);
            if (packedFiles is not null)
                await PublishPackedFilesAsync(target, app, packedFiles, token).ConfigureAwait(false);
            await StagePackedProgramAsync(app, recipe.ProgramId, (packed.PackageName, packed.Version), packages, token,
                singlePair: prior is not null).ConfigureAwait(false);
            foreach (var item in packed.Files.Where(file => file.StartsWith("shell-apps/", StringComparison.Ordinal)
                         && !file.EndsWith(" (bake-time)", StringComparison.Ordinal)))
            {
                StageShellApp(dist, Path.Combine(stage, "seed"), item, token);
            }

            if (prior is not null) await CheckSharedFilesAsync(stage, prior, token).ConfigureAwait(false);

            void RequireStage()
            {
                _ = HardwareTest.MachinePolicy.MachinePolicyAuthoring.Require(releaseSha256, rid,
                                buildHost, author, runtime, home, token, policy);
            }
        }
        finally { scratch.Delete(recursive: true); }
    }

    // Each baked app belongs to one workspace. Never merge two publication directories.
    internal static void StageShellApp(string dist, string seed, string item, CancellationToken token)
    {
        var target = DeploymentFiles.Under(seed, item);
        var directory = Path.GetDirectoryName(target)!;
        if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory)
            .Any(path => string.Equals(Path.GetFileName(path), Path.GetFileName(target), StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException($"Duplicate shell app '{item}'. Assign a unique shell app ID to each station workspace.");
        }

        DeploymentFiles.CopyTree(DeploymentFiles.Under(dist, item), target, token);
    }

    private static string ResolveBuildHost()
    {
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            var rooted = Executable(dotnetRoot, "dotnet");
            if (File.Exists(rooted)) return Path.GetFullPath(rooted);
        }
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Executable(directory, "dotnet");
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        throw new InvalidDataException("Production workspace packing requires an absolute approved dotnet build host.");
    }

    private static async Task<string[]> StageWorkspacePackagesAsync(StationRecipe recipe, string input, string scratch, string rid, CancellationToken token)
    {
        if (recipe.WorkspacePackageLocks.Count != 0)
        {
            if (!recipe.WorkspacePackageLocks.TryGetValue(rid, out var packageLock) || string.IsNullOrWhiteSpace(packageLock))
                throw new InvalidDataException($"workspacePackageLocks is missing a lock for {rid}.");
            return await StationWorkspacePackages.StageLockedAsync(Resolve(input, packageLock), scratch, rid, token).ConfigureAwait(false);
        }

        var stagedPackages = new List<string>();
        var remaining = StationWorkspacePackages.MaximumClosureBytes;
        foreach (var package in recipe.WorkspacePackages.Where(package => package.Rid is null || package.Rid == rid))
        {
            var staged = Path.Combine(scratch, $"dependency-{stagedPackages.Count}.TapPackage");
            remaining -= await StationWorkspacePackages.StageAsync(Resolve(input, package.Source), staged, package.Sha256, token, remaining).ConfigureAwait(false);
            stagedPackages.Add(staged);
        }
        return [.. stagedPackages];
    }

    internal static async Task CopyPreparedPackagesAsync(string home, string app, string[] localPackages, CancellationToken token)
    {
        var packageFiles = DeploymentFiles.Tree(Path.Combine(home, "Packages")).Select(file => DeploymentFiles.Relative(home, file));
        // The offline importer verifies every file in an approved archive. Copy its additional
        // root payloads from the prepared home without pulling in Authoring-only runtime files.
        var additionalFiles = localPackages.SelectMany(ApprovedRootPayload);
        foreach (var relative in packageFiles.Concat(additionalFiles))
        {
            token.ThrowIfCancellationRequested();
            if (DeploymentFiles.IsOpenTapLog(relative)) continue;
            var file = DeploymentFiles.Under(home, relative);
            var target = DeploymentFiles.Under(app, relative);
            if (!File.Exists(target))
            {
                DeploymentFiles.Copy(file, target);
            }
            else if (await DeploymentFiles.HashAsync(file, token).ConfigureAwait(false) != await DeploymentFiles.HashAsync(target, token).ConfigureAwait(false))
            {
                throw new InvalidDataException($"Prepared dependency differs from the pinned Operator package: {relative}");
            }
        }
    }

    private static string[] ApprovedRootPayload(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        return [.. archive.Entries.Where(entry => entry.Name.Length != 0 && entry.FullName != "package.xml"
            && !entry.FullName.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)).Select(entry => entry.FullName)];
    }

    private static async Task ValidatePlanAsync(string app, string plan, string[] plugins, bool inspectNative, string? buildDigest, StationScenario? approval, CancellationToken token)
    {
        if (!File.Exists(Path.ChangeExtension(plan, ".program.json"))) throw new InvalidDataException("The program is missing its settings sidecar.");
        var seed = Path.Combine(Path.GetDirectoryName(app)!, "seed");
        var folders = plugins.Select(path => DeploymentFiles.Under(seed, path));
        string[] prefix = buildDigest is null ? [] : ["--inspect-workspace-build", buildDigest];
        var output = await DeploymentProcess.RunAsync(Executable(app, "HardwareTest"), [.. prefix, inspectNative ? "--deployment-validate-native" : "--deployment-validate", plan, .. folders],
            app, token).ConfigureAwait(false);
        if (approval is not null) RequireScenarioSupport(output, approval);
    }

    internal static void RequireScenarioSupport(string output, StationScenario approval)
    {
        if (!output.Split(['\r', '\n']).Contains($"native-gpib-v2 {approval.ProgramId} {approval.Sha256}", StringComparer.Ordinal))
            throw new InvalidDataException($"Install a matching Operator with native GPIB v2 support for '{approval.ProgramId}'.");
    }
}
