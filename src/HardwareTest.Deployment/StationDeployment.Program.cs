using System.IO.Compression;

namespace HardwareTest.Deployment;

public sealed partial class StationDeployment
{
    private static void StageProgram(StationRecipe recipe, string input, string app)
    {
        var source = Resolve(input, recipe.ProgramDirectory!);
        var destination = Path.Combine(app, "Programs", recipe.ProgramId);
        foreach (var relative in new[] { recipe.ProgramId + ".TapPlan", recipe.ProgramId + ".program.json" }.Concat(recipe.ProgramAssets))
            DeploymentFiles.Copy(DeploymentFiles.Under(source, relative), DeploymentFiles.Under(destination, relative));
    }

    private static string[] StagePlugins(StationRecipe recipe, string input, string stage, string rid)
    {
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in recipe.PluginFiles.Where(file => file.Rid is null || file.Rid == rid))
        {
            var relative = "plugins/" + file.Destination;
            DeploymentFiles.Copy(Resolve(input, file.Source), DeploymentFiles.Under(Path.Combine(stage, "seed"), relative));
            _ = directories.Add(relative[..relative.LastIndexOf('/')]);
        }
        return [.. directories.Order(StringComparer.Ordinal)];
    }

    private static async Task PackWorkspaceAsync(StationRecipe recipe, string input, string app, string stage, CancellationToken token)
    {
        var workspace = Resolve(input, recipe.Workspace!);
        var author = Executable(Path.Combine(app, "authoring"), "HardwareTest.Authoring");
        var scratch = Directory.CreateTempSubdirectory("hardwaretest-station-pack-");
        try
        {
            var home = Path.Combine(scratch.FullName, "home");
            var dist = Path.Combine(scratch.FullName, "dist");
            if (recipe.AuthoringHome is not null) DeploymentFiles.CopyTree(Resolve(input, recipe.AuthoringHome), home, token);
            _ = await DeploymentProcess.RunAsync(author, ["--bootstrap", workspace, "--offline", "--opentap-home", home], stage, token).ConfigureAwait(false);
            _ = await DeploymentProcess.RunAsync(author, ["--validate", workspace, "--strict", "--opentap-home", home], stage, token).ConfigureAwait(false);
            _ = await DeploymentProcess.RunAsync(author, ["--pack", workspace, "--offline", "--out", dist, "--opentap-home", home], stage, token).ConfigureAwait(false);
            var packed = DeploymentFiles.Read(Path.Combine(dist, "ship-manifest.json"), DeploymentInputJson.Default.PackedWorkspace);
            var packages = packed.Files.Where(file => file.EndsWith(".TapPackage", StringComparison.OrdinalIgnoreCase))
                .Select(file => DeploymentFiles.Under(dist, file)).ToArray();
            if (packages.Length == 0) throw new InvalidDataException("The saved workspace did not produce a program TapPackage.");
            // The Authoring home contains the exact package metadata used for validation.
            // Keep the Operator's released bytes wherever the payload overlaps.
            await CopyPreparedPackagesAsync(home, app, token).ConfigureAwait(false);
            var repository = Directory.CreateDirectory(Path.Combine(scratch.FullName, "local-repository")).FullName;
            _ = await DeploymentProcess.RunAsync(Executable(app, "tap"), ["package", "install", "--non-interactive", "--unpack-only", "--no-cache",
                "--repository", repository, "--target", app, .. packages], scratch.FullName, token).ConfigureAwait(false);
            // Authoring program packs place plans and tables relative to the OpenTAP root.
            // Place that same relative tree under the Operator program catalog as well.
            using var programPack = ZipFile.OpenRead(packages[0]);
            var programDestination = Path.Combine(app, "Programs", recipe.ProgramId);
            foreach (var entry in programPack.Entries.Where(entry => entry.Name.Length > 0
                         && !entry.FullName.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)))
            {
                token.ThrowIfCancellationRequested();
                DeploymentFiles.Copy(DeploymentFiles.Under(app, entry.FullName), DeploymentFiles.Under(programDestination, entry.FullName));
            }
            foreach (var item in packed.Files.Where(file => file.StartsWith("shell-apps/", StringComparison.Ordinal)
                         && !file.EndsWith(" (bake-time)", StringComparison.Ordinal)))
            {
                DeploymentFiles.CopyTree(DeploymentFiles.Under(dist, item), DeploymentFiles.Under(Path.Combine(stage, "seed"), item), token);
            }
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task CopyPreparedPackagesAsync(string home, string app, CancellationToken token)
    {
        var source = Path.Combine(home, "Packages");
        var destination = Path.Combine(app, "Packages");
        foreach (var file in DeploymentFiles.Tree(source))
        {
            token.ThrowIfCancellationRequested();
            var relative = DeploymentFiles.Relative(source, file);
            var target = DeploymentFiles.Under(destination, relative);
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

    private static string FindProgram(string app, string programId)
    {
        var programs = Path.Combine(app, "Programs");
        return DeploymentFiles.Tree(programs).SingleOrDefault(path => Path.GetFileName(path) == programId + ".TapPlan")
            ?? throw new InvalidDataException($"Staged release does not contain program '{programId}'.");
    }

    private static async Task ValidatePlanAsync(string app, string plan, string[] plugins, CancellationToken token)
    {
        if (!File.Exists(Path.ChangeExtension(plan, ".program.json"))) throw new InvalidDataException("The program is missing its settings sidecar.");
        var seed = Path.Combine(Path.GetDirectoryName(app)!, "seed");
        var folders = plugins.Select(path => DeploymentFiles.Under(seed, path));
        _ = await DeploymentProcess.RunAsync(Executable(app, "HardwareTest"), ["--deployment-validate", plan, .. folders],
            app, token).ConfigureAwait(false);
    }
}
