namespace HardwareTest.Deployment;

public sealed partial class StationDeployment
{
    private const string ArtifactReceiptName = "artifact-receipt.json";

    /// Builders and verifiers are executable adapters supplied by the trusted station project.
    public Task<StationArtifactReceipt> BuildArtifactAsync(string name, string payload, string destination, CancellationToken cancellationToken = default)
    {
        var artifact = FindArtifact(name);
        payload = Path.GetFullPath(payload);
        RequireSeparateOutput(payload, destination);
        return DeploymentFiles.PublishAsync(destination, async stage =>
        {
            _ = await VerifyAsync(payload, cancellationToken).ConfigureAwait(false);
            var receiptPath = Path.Combine(payload, ReceiptName);
            var receiptHash = await DeploymentFiles.HashAsync(receiptPath, cancellationToken).ConfigureAwait(false);
            var file = DeploymentFiles.Under(stage, artifact.File);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var buildLog = await RunAdapterAsync(artifact.Build, payload, file, stage, cancellationToken).ConfigureAwait(false);
            var hash = await DeploymentFiles.HashAsync(file, cancellationToken).ConfigureAwait(false);
            var receipt = new StationArtifactReceipt(name, artifact.Kind, artifact.File, hash, receiptHash, DateTimeOffset.UtcNow);
            var verifyLog = await VerifyArtifactCoreAsync(artifact, receipt, payload, file, stage, cancellationToken).ConfigureAwait(false);
            receipt = receipt with { VerifiedAt = DateTimeOffset.UtcNow };
            await File.WriteAllTextAsync(Path.Combine(stage, "build.log"), buildLog, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(stage, "verify.log"), verifyLog, cancellationToken).ConfigureAwait(false);
            DeploymentFiles.Write(Path.Combine(stage, ArtifactReceiptName), receipt, StationDeploymentJson.Default.StationArtifactReceipt);
            return receipt;
        }, cancellationToken);
    }

    public async Task<StationArtifactReceipt> VerifyArtifactAsync(string name, string payload, string artifactDirectory,
        CancellationToken cancellationToken = default)
    {
        var artifact = FindArtifact(name);
        payload = Path.GetFullPath(payload);
        artifactDirectory = Path.GetFullPath(artifactDirectory);
        var receipt = DeploymentFiles.Read(Path.Combine(artifactDirectory, ArtifactReceiptName), StationDeploymentJson.Default.StationArtifactReceipt);
        if (receipt.Name != name || receipt.Kind != artifact.Kind || receipt.File != artifact.File)
            throw new InvalidDataException("The artifact receipt differs from the selected recipe output.");
        var workspace = Directory.CreateTempSubdirectory("hardwaretest-verify-artifact-");
        try
        {
            var file = DeploymentFiles.Under(artifactDirectory, artifact.File);
            _ = await VerifyArtifactCoreAsync(artifact, receipt, payload, file, workspace.FullName, cancellationToken).ConfigureAwait(false);
            return receipt with { VerifiedAt = DateTimeOffset.UtcNow };
        }
        finally { workspace.Delete(recursive: true); }
    }

    private StationArtifact FindArtifact(string name)
    {
        var recipe = DeploymentFiles.Read(_recipePath, StationDeploymentJson.Default.StationRecipe);
        return recipe.Artifacts.SingleOrDefault(item => item.Name == name)
            ?? throw new InvalidDataException($"The recipe has no artifact named '{name}'.");
    }

    private async Task<string> VerifyArtifactCoreAsync(StationArtifact artifact, StationArtifactReceipt receipt, string payload,
        string file, string work, CancellationToken token)
    {
        var receiptPath = Path.Combine(payload, ReceiptName);
        async Task RequireDigestsAsync()
        {
            if (receipt.Sha256 != await DeploymentFiles.HashAsync(file, token).ConfigureAwait(false)
                || receipt.StationReceiptSha256 != await DeploymentFiles.HashAsync(receiptPath, token).ConfigureAwait(false))
            {
                throw new InvalidDataException("The artifact or station receipt differs from the verified inputs.");
            }
        }
        await RequireDigestsAsync().ConfigureAwait(false);
        _ = await VerifyAsync(payload, token).ConfigureAwait(false);
        var output = await RunAdapterAsync(artifact.Verify, payload, file, work, token).ConfigureAwait(false);
        await RequireDigestsAsync().ConfigureAwait(false);
        _ = await VerifyAsync(payload, token).ConfigureAwait(false);
        return output;
    }

    private Task<string> RunAdapterAsync(StationCommand command, string payload, string artifact, string work, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(_recipePath)!;
        var executable = command.Executable.StartsWith("./", StringComparison.Ordinal) ? Resolve(directory, command.Executable) : command.Executable;
        var arguments = command.Arguments.Select(argument => argument.Replace("{payload}", payload, StringComparison.Ordinal)
            .Replace("{artifact}", artifact, StringComparison.Ordinal).Replace("{work}", work, StringComparison.Ordinal));
        return DeploymentProcess.RunAsync(executable, arguments, directory, token);
    }

    public static async Task LaunchAsync(string installation, CancellationToken cancellationToken = default)
    {
        installation = Path.GetFullPath(installation);
        var policy = HardwareTest.MachinePolicy.MachinePolicyStore.LoadRequired(cancellationToken);
        var receiptPath = Path.Combine(installation, ReceiptName);
        DeploymentFiles.RequireRegular(receiptPath);
        var receiptInfo = new FileInfo(receiptPath);
        if (!receiptInfo.Exists || receiptInfo.Length < 0 || receiptInfo.Length > 4 * 1024 * 1024)
            throw new InvalidDataException("Station receipt is missing or exceeds the supported size.");
        var receiptBytes = await File.ReadAllBytesAsync(receiptPath, cancellationToken).ConfigureAwait(false);
        if (receiptBytes.Length > 4 * 1024 * 1024) throw new InvalidDataException("Station receipt exceeds the supported size.");
        var receiptDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(receiptBytes));
        var releaseApproval = policy.RequireReceipt(receiptDigest);
        var receipt = await VerifyAsync(installation, cancellationToken).ConfigureAwait(false);
        policy.RequireProductionInstallation(installation, receiptDigest, receipt.ReleaseSha256, receipt.Rid);
        if (!HardwareTest.MachinePolicy.MachinePolicySnapshot.SameHash(releaseApproval.ReleaseSha256, receipt.ReleaseSha256)
            || releaseApproval.RuntimeIdentifier != receipt.Rid
            || !HardwareTest.MachinePolicy.MachinePolicySnapshot.SameHash(receiptDigest,
                await DeploymentFiles.HashAsync(receiptPath, cancellationToken).ConfigureAwait(false)))
        {
            throw new InvalidDataException("The station receipt changed or disagrees with its protected machine-policy release approval.");
        }
        var data = Path.Combine(installation, "data");
        DeploymentFiles.RequireRegular(data);
        if (!Directory.Exists(data)) throw new DirectoryNotFoundException("Install the station payload before launching Operator.");
        var app = Path.Combine(installation, "app");
        var plugins = string.Join(Path.PathSeparator, receipt.PluginDirectories.Select(path => DeploymentFiles.Under(data, path)));
        var environment = new Dictionary<string, string> { ["HARDWARETEST_OPEN_TAP_PLUGIN_DIRECTORIES"] = plugins };
        _ = await DeploymentProcess.RunAsync(Executable(app, "HardwareTest"), ["--data-directory", data], app,
            cancellationToken, environment, inheritEnvironment: false).ConfigureAwait(false);
    }
}
