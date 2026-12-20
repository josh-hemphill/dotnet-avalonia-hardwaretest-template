using System.Runtime.InteropServices;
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
        var recipe = DeploymentFiles.Read(_recipePath, StationDeploymentJson.Default.StationRecipe);
        var input = Path.GetDirectoryName(_recipePath)!;
        var rid = CurrentRid;
        ValidateRecipe(recipe);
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
            var buildDigest = recipe.Workspace is not null || HardwareTest.MachinePolicy.MachinePolicyStore.IsProvisioned()
                ? asset.Sha256 : null;
            if (buildDigest is not null)
            {
                HardwareTest.MachinePolicy.MachinePolicyStore.LoadRequired(cancellationToken)
                    .RequireBuildStage(buildDigest, app, cancellationToken);
            }

            await ValidateReleaseAsync(app, release, rid, buildDigest, cancellationToken).ConfigureAwait(false);
            // Only the pinned release can advertise station capabilities. Check before unpacking workspace packages.
            await StageSettingsAsync(recipe, input, stage, cancellationToken).ConfigureAwait(false);
            if (recipe.Workspace is not null)
            {
                await PackWorkspaceAsync(recipe, input, app, stage, rid,
                    asset.Sha256, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                StageProgram(recipe, input, app);
            }

            var plugins = StagePlugins(recipe, input, stage, rid);
            var plan = await PrepareProgramAsync(app, recipe.ProgramId, cancellationToken).ConfigureAwait(false);
            // Validate using a second pristine release, never the mutated package output as executable code.
            var validator = app;
            if (buildDigest is not null)
            {
                validator = Path.Combine(stage, ".validator");
                await DeploymentFiles.ExtractReleaseAsync(archive, asset, validator, cancellationToken).ConfigureAwait(false);
                HardwareTest.MachinePolicy.MachinePolicyStore.LoadRequired(cancellationToken)
                    .RequireBuildStage(buildDigest, validator, cancellationToken);
            }
            await ValidatePlanAsync(validator, plan, plugins, ValidateStagedNativeGpibRoutes(stage), buildDigest, cancellationToken).ConfigureAwait(false);
            if (buildDigest is not null) Directory.Delete(validator, recursive: true);
            foreach (var relative in recipe.ReportAssets)
            {
                DeploymentFiles.Copy(DeploymentFiles.Under(Path.Combine(input, "reports"), relative),
                    DeploymentFiles.Under(Path.Combine(stage, "seed", "reports"), relative));
            }

            var planPath = DeploymentFiles.Relative(stage, plan);
            var sidecarPath = DeploymentFiles.Relative(stage, Path.ChangeExtension(plan, ".program.json"));
            var handoffPath = DeploymentFiles.Relative(stage, Path.Combine(Path.GetDirectoryName(plan)!, HandoffName));
            var files = await InventoryAsync(stage, cancellationToken).ConfigureAwait(false);
            StationFile Pinned(string path)
            {
                return files.Single(file => file.Path == path);
            }

            var program = new StationProgramApproval(recipe.ProgramId,
                planPath, Pinned(planPath).Sha256,
                sidecarPath, Pinned(sidecarPath).Sha256,
                handoffPath, Pinned(handoffPath).Sha256);
            var receipt = new StationReceipt(1, rid, release.AppVersion, asset.Sha256.ToLowerInvariant(),
                planPath, plugins, recipe.Smoke, program, files);
            DeploymentFiles.Write(Path.Combine(stage, ReceiptName), receipt, StationDeploymentJson.Default.StationReceipt);
            return receipt;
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
            return receipt;
        }, cancellationToken);
    }

    public static async Task<StationReceipt> VerifyAsync(string payload, CancellationToken cancellationToken = default)
    {
        payload = Path.GetFullPath(payload);
        var receipt = DeploymentFiles.Read(Path.Combine(payload, ReceiptName), StationDeploymentJson.Default.StationReceipt);
        if (receipt.SchemaVersion != 1 || receipt.Rid != CurrentRid) throw new InvalidDataException("Station receipt schema or platform differs from this host.");
        var actual = await InventoryAsync(payload, cancellationToken).ConfigureAwait(false);
        if (!actual.SequenceEqual(receipt.Files)) throw new InvalidDataException("Staged application or seed files differ from the station receipt.");
        _ = ValidateStagedNativeGpibRoutes(payload);
        if (!receipt.Plan.StartsWith("app/Programs/", StringComparison.Ordinal) || !File.Exists(DeploymentFiles.Under(payload, receipt.Plan)))
            throw new InvalidDataException("Station receipt does not name a deployed program.");
        var program = receipt.Program ?? throw new InvalidDataException("Station receipt has no independently pinned program approval.");
        if (program.ProgramId != Path.GetFileNameWithoutExtension(receipt.Plan)
            || program.PlanPath != receipt.Plan
            || program.SidecarPath != Path.ChangeExtension(receipt.Plan, ".program.json").Replace('\\', '/')
            || program.HandoffPath != Path.Combine(Path.GetDirectoryName(receipt.Plan)!, HandoffName).Replace('\\', '/'))
        {
            throw new InvalidDataException("Station receipt program ID and installation-relative artifact paths disagree.");
        }
        foreach (var pin in new[]
                 {
                     (program.PlanPath, program.PlanSha256),
                     (program.SidecarPath, program.SidecarSha256),
                     (program.HandoffPath, program.HandoffSha256),
                 })
        {
            var entry = receipt.Files.SingleOrDefault(file => file.Path == pin.Item1)
                ?? throw new InvalidDataException($"Station receipt inventory is missing approved program artifact '{pin.Item1}'.");
            if (!string.Equals(entry.Sha256, pin.Item2, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Station receipt approval and inventory disagree for '{pin.Item1}'.");
        }
        var plan = DeploymentFiles.Under(payload, receipt.Plan);
        var handoff = Path.Combine(Path.GetDirectoryName(plan)!, HandoffName);
        await CheckHandoffAsync(plan, handoff, create: false, cancellationToken).ConfigureAwait(false);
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

    public static async Task<StationSmokeReceipt> SmokeAsync(string installation, string evidenceDirectory, CancellationToken cancellationToken = default)
    {
        installation = Path.GetFullPath(installation);
        evidenceDirectory = Path.GetFullPath(evidenceDirectory);
        RequireSeparateOutput(installation, evidenceDirectory);
        var receipt = await VerifyAsync(installation, cancellationToken).ConfigureAwait(false);
        var smoke = receipt.Smoke ?? throw new InvalidDataException("The station recipe has no smoke test.");
        var app = Path.Combine(installation, "app");
        var data = Path.Combine(installation, "data");
        if (!Directory.Exists(data)) throw new DirectoryNotFoundException("Install the station payload before smoke testing.");
        if (smoke.UseApprovedNativeGpibSimulation)
        {
            foreach (var name in new[] { "settings.json", NativeGpibSimulationContract.StagedFileName })
            {
                var expected = receipt.Files.SingleOrDefault(file => file.Path == "seed/" + name)
                    ?? throw new InvalidDataException($"The station receipt does not contain the approved smoke input '{name}'.");
                var installed = DeploymentFiles.Under(data, name);
                if (await DeploymentFiles.HashAsync(installed, cancellationToken).ConfigureAwait(false) != expected.Sha256)
                    throw new InvalidDataException($"Installed smoke input '{name}' differs from its approved seed.");
            }
        }
        var evidence = Path.GetDirectoryName(evidenceDirectory) ?? throw new IOException("Choose a new evidence directory below a parent directory.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(smoke.TimeoutSeconds + 15));
        var request = new StationSmokeRequest(DeploymentFiles.Under(installation, receipt.Plan), evidenceDirectory,
            [.. receipt.PluginDirectories.Select(path => DeploymentFiles.Under(data, path))], smoke);
        DeploymentFiles.RequireRegular(evidenceDirectory);
        _ = Directory.CreateDirectory(evidence);
        var requestPath = Path.Combine(evidence, $".smoke-{Guid.NewGuid():N}.json");
        try
        {
            DeploymentFiles.Write(requestPath, request, StationDeploymentJson.Default.StationSmokeRequest);
            _ = await DeploymentProcess.RunAsync(Executable(app, "HardwareTest"), ["--deployment-smoke", requestPath], evidence, timeout.Token).ConfigureAwait(false);
            return DeploymentFiles.Read(Path.Combine(evidenceDirectory, SmokeReceiptName), StationDeploymentJson.Default.StationSmokeReceipt);
        }
        finally { File.Delete(requestPath); }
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
        if (recipe.Smoke is { UseApprovedNativeGpibSimulation: true } && recipe.NativeGpibSimulation is null)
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
