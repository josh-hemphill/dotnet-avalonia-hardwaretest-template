using System.Runtime.InteropServices;
using System.Text.Json;
using HardwareTest.Core.Settings;

namespace HardwareTest.Deployment;

/// Composes an immutable release payload. Station data and smoke evidence have independent lifetimes.
public sealed partial class StationDeployment(string recipePath)
{
    public const string ReceiptName = "station-receipt.json";
    private const string SmokeReceiptName = "smoke-receipt.json";
    private readonly string _recipePath = Path.GetFullPath(recipePath);

    public static string CurrentRid => RuntimeInformation.ProcessArchitecture == Architecture.X64
        ? OperatingSystem.IsWindows() ? "win-x64" : OperatingSystem.IsLinux() ? "linux-x64" : throw UnsupportedPlatform()
        : throw UnsupportedPlatform();

    private static PlatformNotSupportedException UnsupportedPlatform() => new("Stage or install on a Windows or Linux x64 build host.");

    public Task<StationReceipt> AssembleAsync(string destination, CancellationToken cancellationToken = default)
        => AssembleCoreAsync(destination, null, cancellationToken);

    /// <summary>Stages the archive pinned by a local build. The archive is kept beside its lock.</summary>
    public Task<StationReceipt> AssembleFromLocalReleaseAsync(string destination, string releaseLock, CancellationToken cancellationToken = default)
        => AssembleCoreAsync(destination, Path.GetFullPath(releaseLock), cancellationToken);

    private Task<StationReceipt> AssembleCoreAsync(string destination, string? localReleaseLock, CancellationToken cancellationToken)
    {
        var (version, programs) = ReadPrograms(_recipePath);
        var recipe = programs[0];
        var input = Path.GetDirectoryName(_recipePath)!;
        var rid = CurrentRid;
        var release = DeploymentFiles.Read(localReleaseLock ?? Resolve(input, recipe.ReleaseLock), DeploymentInputJson.Default.ReleasePin);
        var asset = release.Assets.SingleOrDefault(asset => asset.Rid == rid)
            ?? throw new InvalidDataException($"The release pin has no {rid} artifact.");
        if (asset.File != Path.GetFileName(asset.File) || string.IsNullOrWhiteSpace(asset.File)) throw new InvalidDataException("Invalid pinned archive filename.");
        var archiveDirectory = localReleaseLock is null ? Resolve(input, recipe.ArchiveDirectory) : Path.GetDirectoryName(localReleaseLock)!;
        var archive = DeploymentFiles.Under(archiveDirectory, asset.File);
        return DeploymentFiles.PublishAsync(destination, async stage =>
        {
            var app = Path.Combine(stage, "app");
            await DeploymentFiles.ExtractReleaseAsync(archive, asset, app, cancellationToken).ConfigureAwait(false);
            var buildDigest = programs.Any(item => item.Workspace is not null) || HardwareTest.MachinePolicy.MachinePolicyStore.IsProvisioned()
                ? asset.Sha256 : null;
            if (buildDigest is not null)
            {
                HardwareTest.MachinePolicy.MachinePolicyStore.LoadRequired(cancellationToken)
                    .RequireBuildStage(buildDigest, app, cancellationToken);
            }

            await ValidateReleaseAsync(app, release, rid, buildDigest, cancellationToken).ConfigureAwait(false);
            // Only the pinned release can advertise station capabilities. Check before unpacking workspace packages.
            await StageSettingsAsync(recipe, input, stage, cancellationToken).ConfigureAwait(false);
            // OpenTAP may create runtime files during a pack or inspection. Never reuse
            // that image for the next protected build step, even within one station.
            async Task WithFreshImageAsync(Func<string, Task> action)
            {
                var validator = Path.Combine(stage, ".validator");
                await DeploymentFiles.ExtractReleaseAsync(archive, asset, validator, cancellationToken).ConfigureAwait(false);
                HardwareTest.MachinePolicy.MachinePolicyStore.LoadRequired(cancellationToken)
                    .RequireBuildStage(asset.Sha256, validator, cancellationToken);
                await action(validator).ConfigureAwait(false);
                Directory.Delete(validator, recursive: true);
            }

            foreach (var entry in programs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.Workspace is null)
                {
                    StageProgram(entry, input, app);
                }
                else if (version == 1)
                {
                    await PackWorkspaceAsync(entry, input, app, stage, rid, asset.Sha256, app, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await WithFreshImageAsync(image => PackWorkspaceAsync(entry, input, app, stage, rid, asset.Sha256,
                        image, cancellationToken)).ConfigureAwait(false);
                }
            }

            var plugins = StagePlugins(recipe, input, stage, rid);
            var plans = new List<string>();
            foreach (var entry in programs)
                plans.Add(await PrepareProgramAsync(app, entry.ProgramId, cancellationToken).ConfigureAwait(false));
            var inspectNative = ValidateStagedNativeGpibRoutes(stage);
            foreach (var (entry, plan) in programs.Zip(plans))
            {
                Task InspectAsync(string image)
                {
                    return ValidatePlanAsync(image, plan, plugins, inspectNative, buildDigest, entry.SimulationApproval, cancellationToken);
                }

                if (buildDigest is null) await InspectAsync(app).ConfigureAwait(false);
                else await WithFreshImageAsync(InspectAsync).ConfigureAwait(false);
            }
            foreach (var relative in recipe.ReportAssets)
            {
                DeploymentFiles.Copy(DeploymentFiles.Under(Path.Combine(input, "reports"), relative),
                    DeploymentFiles.Under(Path.Combine(stage, "seed", "reports"), relative));
            }

            var files = await InventoryAsync(stage, cancellationToken).ConfigureAwait(false);
            var entries = programs.Select((program, index) => PinProgram(program.ProgramId, program.Smoke,
                DeploymentFiles.Relative(stage, plans[index]), files) with
            { Simulation = program.SimulationApproval }).ToArray();
            var first = entries[0];
            var receipt = new StationReceipt(version, rid, release.AppVersion, asset.Sha256.ToLowerInvariant(),
                first.Plan, plugins, first.Smoke, first.Program, files);
            if (version == 2) receipt = receipt with { Programs = entries };
            var receiptPath = Path.Combine(stage, ReceiptName);
            DeploymentFiles.Write(receiptPath, receipt, StationDeploymentJson.Default.StationReceipt);
            if (new FileInfo(receiptPath).Length > MaximumDocumentBytes)
                throw new InvalidDataException("The assembled station receipt exceeds 4 MiB. Reduce the station inventory or smoke inputs.");
            return version == 1 ? receipt : await VerifyAsync(stage, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public static Task<StationReceipt> InstallAsync(string payload, string destination, CancellationToken cancellationToken = default)
    {
        payload = Path.GetFullPath(payload);
        RequireSeparateOutput(payload, destination);
        return DeploymentFiles.PublishAsync(destination, async staging =>
        {
            var receipt = await VerifyAsync(payload, cancellationToken).ConfigureAwait(false);
            foreach (var file in receipt.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DeploymentFiles.Copy(DeploymentFiles.Under(payload, file.Path), DeploymentFiles.Under(staging, file.Path));
            }
            DeploymentFiles.Copy(Path.Combine(payload, ReceiptName), Path.Combine(staging, ReceiptName));
            _ = await VerifyAsync(staging, cancellationToken).ConfigureAwait(false);
            var data = Directory.CreateDirectory(Path.Combine(staging, "data")).FullName;
            var seed = Path.Combine(staging, "seed");
            if (Directory.Exists(seed)) DeploymentFiles.CopyTree(seed, data, cancellationToken);
            await VerifyScenariosAsync(staging, receipt, cancellationToken).ConfigureAwait(false);
            return receipt;
        }, cancellationToken);
    }

    public static async Task<StationReceipt> VerifyAsync(string payload, CancellationToken cancellationToken = default)
    {
        payload = Path.GetFullPath(payload);
        StationReceipt receipt;
        using (var stream = ReadStationDocument(Path.Combine(payload, ReceiptName)))
        {
            receipt = JsonSerializer.Deserialize(stream, StationDeploymentJson.Default.StationReceipt)
                ?? throw new InvalidDataException("Missing station receipt.");
        }
        if (receipt.Rid != CurrentRid)
            throw new InvalidDataException($"Station receipt targets '{receipt.Rid}'. Use a payload built for '{CurrentRid}'.");
        var actual = await InventoryAsync(payload, cancellationToken).ConfigureAwait(false);
        if (!actual.SequenceEqual(receipt.Files)) throw new InvalidDataException("Staged application or seed files differ from the station receipt.");
        _ = ValidateStagedNativeGpibRoutes(payload);
        await VerifyProgramsAsync(payload, receipt, cancellationToken).ConfigureAwait(false);
        await VerifyScenariosAsync(payload, receipt, cancellationToken).ConfigureAwait(false);
        var data = Path.Combine(payload, "data");
        foreach (var plugin in receipt.PluginDirectories)
        {
            _ = DeploymentFiles.Under(Path.Combine(payload, "seed"), plugin);
            if (!Directory.Exists(data)) continue;
            var installed = DeploymentFiles.Under(data, plugin);
            var files = receipt.Files.Where(file => file.Path.StartsWith($"seed/{plugin}/", StringComparison.Ordinal)).ToArray();
            var installedFiles = DeploymentFiles.Tree(installed).ToArray();
            if (installedFiles.Length != files.Length) throw new InvalidDataException($"Installed plugin inventory differs: {plugin}");
            foreach (var file in files)
            {
                var path = DeploymentFiles.Under(data, file.Path["seed/".Length..]);
                if (await DeploymentFiles.HashAsync(path, cancellationToken).ConfigureAwait(false) != file.Sha256)
                    throw new InvalidDataException($"Installed plugin differs: {path}");
                if (!OperatingSystem.IsWindows() && ((int)File.GetUnixFileMode(path) & 0x1FF) != file.UnixMode)
                    throw new InvalidDataException($"Installed plugin permissions differ: {path}");
            }
        }
        return receipt;
    }

    private static async Task<StationFile[]> InventoryAsync(string root, CancellationToken token)
    {
        var files = new List<StationFile>();
        foreach (var directory in new[] { "app", "seed" })
        {
            var tree = Path.Combine(root, directory);
            if (directory == "seed" && !Directory.Exists(tree)) continue;
            foreach (var file in DeploymentFiles.Tree(tree))
            {
                var relative = DeploymentFiles.Relative(root, file);
                if (directory == "app" && DeploymentFiles.IsOpenTapLog(relative)) continue;
                var mode = OperatingSystem.IsWindows() ? (int?)null : (int)File.GetUnixFileMode(file) & 0x1FF;
                files.Add(new(relative, await DeploymentFiles.HashAsync(file, token).ConfigureAwait(false), mode));
            }
        }
        return [.. files.OrderBy(file => file.Path, StringComparer.Ordinal)];
    }

    private static async Task ValidateReleaseAsync(string app, ReleasePin release, string rid, string? buildDigest, CancellationToken token)
    {
        var embedded = DeploymentFiles.Read(Path.Combine(app, "release.json"), DeploymentInputJson.Default.ReleaseIdentity);
        if (embedded != new ReleaseIdentity(release.Tag, release.Commit, release.AppVersion, release.Repository, rid))
            throw new InvalidDataException("The archive release identity differs from its pin.");
        if (!File.Exists(Executable(app, "HardwareTest.OpenTap.Worker"))) throw new InvalidDataException("The platform archive has no matching Worker.");
        var version = await DeploymentProcess.RunAsync(Executable(app, "HardwareTest"), buildDigest is null ? ["--version"] : ["--inspect-workspace-build", buildDigest, "--version"], app, token).ConfigureAwait(false);
        if (version.Trim() != release.AppVersion) throw new InvalidDataException("The Operator binary does not match the pinned release.");
    }

    private static void ValidateRecipe(StationRecipe recipe)
    {
        if (recipe.SchemaVersion != 1 || string.IsNullOrWhiteSpace(recipe.ProgramId) || recipe.ProgramId.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')))
            throw new InvalidDataException("Use station recipe schema 1 and a portable program ID.");
        if (string.IsNullOrWhiteSpace(recipe.Workspace) == string.IsNullOrWhiteSpace(recipe.ProgramDirectory))
            throw new InvalidDataException("Supply one workspace or programDirectory.");
        if (recipe.Workspace is not null && recipe.ProgramAssets.Length > 0)
            throw new InvalidDataException("Declare workspace program assets in Authoring.");
        var packageInputs = (recipe.AuthoringHome is null ? 0 : 1) + (recipe.WorkspacePackages.Length == 0 ? 0 : 1)
            + (recipe.WorkspacePackageLocks.Count == 0 ? 0 : 1);
        if (recipe.Workspace is null && packageInputs != 0)
            throw new InvalidDataException("Authoring package inputs require a workspace.");
        if (packageInputs > 1)
            throw new InvalidDataException("Choose one of authoringHome, workspacePackages, or workspacePackageLocks for deployment.");
        if (recipe.NativeGpibEndpoints is { } endpoints && Core.Settings.NativeGpibAddress.ValidationError(
            endpoints.Select(endpoint => (endpoint?.Address, endpoint?.MaxMessageBytes ?? 0,
                endpoint?.SweepTimeoutMilliseconds, endpoint?.IoTimeoutMilliseconds))) is { } error)
        {
            throw new InvalidDataException(error);
        }
        if (recipe.NativeGpibEndpoints is { } routes && Core.Settings.NativeGpibAddress.InterfaceClearPolicyError(
            routes.Select(endpoint => (endpoint.Address, endpoint.EnableInterfaceClearOnSafetyStop))) is { } policyError)
        {
            throw new InvalidDataException(policyError);
        }
        if (recipe.ScenarioSources is { } scenarios && (recipe.Smoke is not { UseApprovedNativeGpibSimulation: true }
            || !scenarios.Any(item => item.ProgramId == recipe.ProgramId) || recipe.NativeGpibEndpoints is not { Length: > 0 }
            || recipe.NativeGpibEndpoints.Any(route => route.EnableInterfaceClearOnSafetyStop)))
        {
            throw new InvalidDataException($"Program '{recipe.ProgramId}' needs an approved scenario, scripted smoke and routes without interface clear.");
        }
        if (recipe.Smoke is { UseApprovedNativeGpibSimulation: true } && recipe.NativeGpibSimulation is null && recipe.ScenarioSources is null)
            throw new InvalidDataException("Stage an approved native GPIB transcript before opting into scripted station smoke.");
        if (recipe.Smoke is { TimeoutSeconds: < 1 or > 1800 }) throw new InvalidDataException("Smoke timeout must be between 1 and 1800 seconds.");
    }

    private static void RequireSeparateOutput(string input, string output)
    {
        var relative = Path.GetRelativePath(input, Path.GetFullPath(output));
        if (relative == "." || (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            throw new IOException("Use a new output directory outside the input tree.");
    }

    private static string Resolve(string root, string path) => Path.GetFullPath(path, root);
    private static string Executable(string directory, string name) => Path.Combine(directory, name + (OperatingSystem.IsWindows() ? ".exe" : ""));
}
