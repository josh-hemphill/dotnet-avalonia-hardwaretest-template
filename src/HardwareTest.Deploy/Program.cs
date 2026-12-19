using HardwareTest.Deployment;

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) => { args.Cancel = true; cancel.Cancel(); };
return await DeploymentCli.RunAsync(args, Console.Out, Console.Error, cancel.Token);

internal static class DeploymentCli
{
    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken token = default)
    {
        try
        {
            switch (args)
            {
                case ["assemble", var recipe, var payload, "--release-lock", var releaseLock]:
                    await AssembleAsync(recipe, payload, releaseLock, output, token);
                    return 0;
                case ["assemble", var recipe, var payload]:
                    await AssembleAsync(recipe, payload, null, output, token);
                    return 0;
                case ["install", var payload, var destination]:
                    _ = await StationDeployment.InstallAsync(payload, destination, token);
                    output.WriteLine($"Installed station in {Path.GetFullPath(destination)}");
                    return 0;
                case ["verify", var installation]:
                    var verified = await StationDeployment.VerifyAsync(installation, token);
                    output.WriteLine($"Verified {verified.Files.Length} files from {verified.Release}");
                    return 0;
                case ["smoke", var installation, var evidence]:
                    var smoke = await StationDeployment.SmokeAsync(installation, evidence, token);
                    output.WriteLine($"{smoke.Result} · {smoke.RunId} · {smoke.Samples} samples · {smoke.EvaluatedRows} evaluated rows");
                    return 0;
                case ["artifact", var recipe, var name, var payload, var destination]:
                    var artifact = await new StationDeployment(recipe).BuildArtifactAsync(name, payload, destination, token);
                    output.WriteLine($"Verified {artifact.Kind} {artifact.File} · SHA-256 {artifact.Sha256}");
                    return 0;
                case ["verify-artifact", var recipe, var name, var payload, var directory, var approvedSha256]:
                    var checkedArtifact = await new StationDeployment(recipe).VerifyArtifactAsync(
                        name, payload, directory, approvedSha256, token);
                    output.WriteLine($"Verified {checkedArtifact.Kind} {checkedArtifact.File} · SHA-256 {checkedArtifact.Sha256}");
                    return 0;
                case ["launch", var installation]:
                    await StationDeployment.LaunchAsync(installation, token);
                    return 0;
                default:
                    output.WriteLine("""
                        HardwareTest.Deploy
                          assemble <recipe.json> <new-payload> [--release-lock <local-kit-lock>]
                          install <payload> <new-station>
                          verify <payload-or-installed-station>
                          smoke <installed-station> <new-evidence-directory>
                          artifact <recipe.json> <name> <payload> <new-artifact-directory>
                          verify-artifact <recipe.json> <name> <payload> <artifact-directory> <approved-sha256>
                          launch <installed-station>
                        """);
                    return args is ["--help"] ? 0 : 2;
            }
        }
        catch (OperationCanceledException)
        {
            error.WriteLine("Deployment cancelled or timed out.");
            return 1;
        }
        catch (Exception exception)
        {
            error.WriteLine(exception.Message);
            return 1;
        }
    }

    private static async Task AssembleAsync(string recipe, string payload, string? releaseLock, TextWriter output,
        CancellationToken token)
    {
        var deployment = new StationDeployment(recipe);
        var staged = releaseLock is null
            ? await deployment.AssembleAsync(payload, token)
            : await deployment.AssembleFromLocalReleaseAsync(payload, releaseLock, token);
        output.WriteLine($"Staged {staged.Plan} from {staged.Release} in {Path.GetFullPath(payload)}");
    }
}
