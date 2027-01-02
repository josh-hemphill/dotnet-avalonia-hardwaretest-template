using HardwareTest.MachinePolicy;

namespace HardwareTest.Deployment;

internal sealed record StationLaunchServices(
    Func<string, EffectiveMachinePolicy> LoadPolicy,
    Func<string, IEnumerable<string>, string, CancellationToken, IReadOnlyDictionary<string, string>?, Task<string>> Run,
    Func<CancellationToken, MachinePolicySnapshot> LoadPackages);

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
            await VerifyArtifactPayloadAsync(payload, cancellationToken).ConfigureAwait(false);
            var receiptPath = Path.Combine(payload, ReceiptName);
            var receiptHash = await DeploymentFiles.HashAsync(receiptPath, cancellationToken).ConfigureAwait(false);
            var file = DeploymentFiles.Under(stage, artifact.File);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var buildLog = await RunAdapterAsync(artifact.Build, payload, file, stage, cancellationToken).ConfigureAwait(false);
            var hash = await DeploymentFiles.HashAsync(file, cancellationToken).ConfigureAwait(false);
            var receipt = new StationArtifactReceipt(name, artifact.Kind, artifact.File, hash, receiptHash, DateTimeOffset.UtcNow);
            var verifyLog = await VerifyArtifactCoreAsync(artifact, receipt, receipt.Sha256, payload, file, stage, cancellationToken).ConfigureAwait(false);
            receipt = receipt with { VerifiedAt = DateTimeOffset.UtcNow };
            await File.WriteAllTextAsync(Path.Combine(stage, "build.log"), buildLog, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(stage, "verify.log"), verifyLog, cancellationToken).ConfigureAwait(false);
            DeploymentFiles.Write(Path.Combine(stage, ArtifactReceiptName), receipt, StationDeploymentJson.Default.StationArtifactReceipt);
            return receipt;
        }, cancellationToken);
    }

    /// <summary>Reverifies an artifact against a SHA-256 obtained outside the supplied artifact directory.</summary>
    public async Task<StationArtifactReceipt> VerifyArtifactAsync(string name, string payload, string artifactDirectory,
        string approvedSha256, CancellationToken cancellationToken = default)
    {
        if (approvedSha256 is null || approvedSha256.Length != 64 || !approvedSha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Supply an independently approved artifact SHA-256.");
        var artifact = FindArtifact(name);
        payload = Path.GetFullPath(payload);
        artifactDirectory = Path.GetFullPath(artifactDirectory);
        var receipt = DeploymentFiles.Read(Path.Combine(artifactDirectory, ArtifactReceiptName), StationDeploymentJson.Default.StationArtifactReceipt);
        if (receipt.Name != name || receipt.Kind != artifact.Kind || receipt.File != artifact.File)
            throw new InvalidDataException("The artifact receipt differs from the selected recipe output.");
        var workspace = Directory.CreateTempSubdirectory("hardwaretest-verify-artifact-");
        try
        {
            var suppliedFile = DeploymentFiles.Under(artifactDirectory, artifact.File);
            var file = DeploymentFiles.Under(workspace.FullName, artifact.File);
            DeploymentFiles.Copy(suppliedFile, file);
            _ = await VerifyArtifactCoreAsync(artifact, receipt, approvedSha256, payload, file, workspace.FullName, cancellationToken).ConfigureAwait(false);
            return receipt with { VerifiedAt = DateTimeOffset.UtcNow };
        }
        finally { workspace.Delete(recursive: true); }
    }

    private StationArtifact FindArtifact(string name)
    {
        var recipe = ReadPrograms(_recipePath).Programs[0];
        return recipe.Artifacts.SingleOrDefault(item => item.Name == name)
            ?? throw new InvalidDataException($"The recipe has no artifact named '{name}'.");
    }

    private async Task VerifyArtifactPayloadAsync(string payload, CancellationToken token)
    {
        var receipt = await VerifyAsync(payload, token).ConfigureAwait(false);
        var (version, programs) = ReadPrograms(_recipePath);
        if (receipt.SchemaVersion != version || (version == 2 && !programs.Select(item => item.ProgramId)
                .SequenceEqual(receipt.Programs.Select(item => item.Id), StringComparer.Ordinal))
            || !programs.Select(item => item.SimulationApproval).SequenceEqual(receipt.Programs.Select(item => item.Simulation)))
        {
            throw new InvalidDataException("The staged programs differ from the selected station recipe.");
        }
    }

    private async Task<string> VerifyArtifactCoreAsync(StationArtifact artifact, StationArtifactReceipt receipt, string approvedSha256,
        string payload, string file, string work, CancellationToken token)
    {
        var receiptPath = Path.Combine(payload, ReceiptName);
        async Task RequireDigestsAsync()
        {
            var artifactSha256 = await DeploymentFiles.HashAsync(file, token).ConfigureAwait(false);
            if (!artifactSha256.Equals(approvedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Artifact SHA-256 differs from the independently approved digest.");
            if (!artifactSha256.Equals(receipt.Sha256, StringComparison.OrdinalIgnoreCase)
                || !receipt.StationReceiptSha256.Equals(await DeploymentFiles.HashAsync(receiptPath, token).ConfigureAwait(false),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The artifact or station receipt differs from the verified inputs.");
            }
        }
        await RequireDigestsAsync().ConfigureAwait(false);
        await VerifyArtifactPayloadAsync(payload, token).ConfigureAwait(false);
        var output = await RunAdapterAsync(artifact.Verify, payload, file, work, token).ConfigureAwait(false);
        await RequireDigestsAsync().ConfigureAwait(false);
        await VerifyArtifactPayloadAsync(payload, token).ConfigureAwait(false);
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
        => await LaunchAsync(installation, new StationLaunchServices(
            MachinePolicyLoader.LoadForExecutable,
            (exe, args, cwd, token, env) => DeploymentProcess.RunAsync(exe, args, cwd, token, env, inheritEnvironment: false),
            MachinePolicyStore.LoadRequired), cancellationToken).ConfigureAwait(false);

    internal static async Task LaunchAsync(string installation, StationLaunchServices services,
        CancellationToken cancellationToken = default)
    {
        installation = Path.GetFullPath(installation);
        var policy = services.LoadPackages(cancellationToken);
        var receiptPath = Path.Combine(installation, ReceiptName);
        DeploymentFiles.RequireRegular(receiptPath);
        var receiptInfo = new FileInfo(receiptPath);
        if (!receiptInfo.Exists || receiptInfo.Length < 0 || receiptInfo.Length > MaximumDocumentBytes)
            throw new InvalidDataException("Station receipt is missing or exceeds the supported size.");
        var receiptBytes = await File.ReadAllBytesAsync(receiptPath, cancellationToken).ConfigureAwait(false);
        if (receiptBytes.Length > MaximumDocumentBytes) throw new InvalidDataException("Station receipt exceeds the supported size.");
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
        var executable = Executable(app, "HardwareTest");
        var signingPolicy = services.LoadPolicy(executable);
        if (!SamePath(signingPolicy.InstallationPath, installation) || signingPolicy.Mode is not ("production" or "isolated-nonproduction")
            || (signingPolicy.Mode == "isolated-nonproduction" && signingPolicy.SigningBackend != MachineSigningBackend.Disabled))
        {
            throw new InvalidDataException("Machine policy does not approve this production station installation.");
        }

        var plugins = string.Join(Path.PathSeparator, receipt.PluginDirectories.Select(path => DeploymentFiles.Under(data, path)));
        var environment = new Dictionary<string, string> { ["HARDWARETEST_OPEN_TAP_PLUGIN_DIRECTORIES"] = plugins };
        _ = await services.Run(executable, ["--data-directory", data], app, cancellationToken, environment).ConfigureAwait(false);
    }

    private static bool SamePath(string left, string right)
        => string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
