using HardwareTest.Deployment;

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) => { args.Cancel = true; cancel.Cancel(); };
var token = cancel.Token;
try
{
    switch (args)
    {
        case ["assemble", var recipe, var payload]:
            var staged = await new StationDeployment(recipe).AssembleAsync(payload, token);
            Console.WriteLine($"Staged {staged.Plan} from {staged.Release} in {Path.GetFullPath(payload)}");
            return 0;
        case ["install", var payload, var destination]:
            _ = await StationDeployment.InstallAsync(payload, destination, token);
            Console.WriteLine($"Installed station in {Path.GetFullPath(destination)}");
            return 0;
        case ["verify", var installation]:
            var verified = await StationDeployment.VerifyAsync(installation, token);
            Console.WriteLine($"Verified {verified.Files.Length} files from {verified.Release}");
            return 0;
        case ["smoke", var installation, var evidence]:
            var smoke = await StationDeployment.SmokeAsync(installation, evidence, token);
            Console.WriteLine($"{smoke.Result} · {smoke.RunId} · {smoke.Samples} samples · {smoke.EvaluatedRows} evaluated rows");
            return 0;
        case ["artifact", var recipe, var name, var payload, var output]:
            var artifact = await new StationDeployment(recipe).BuildArtifactAsync(name, payload, output, token);
            Console.WriteLine($"Verified {artifact.Kind} {artifact.File} · SHA-256 {artifact.Sha256}");
            return 0;
        case ["verify-artifact", var recipe, var name, var payload, var directory]:
            var checkedArtifact = await new StationDeployment(recipe).VerifyArtifactAsync(name, payload, directory, token);
            Console.WriteLine($"Verified {checkedArtifact.Kind} {checkedArtifact.File} · SHA-256 {checkedArtifact.Sha256}");
            return 0;
        case ["launch", var installation]:
            await StationDeployment.LaunchAsync(installation, token);
            return 0;
        default:
            Console.WriteLine("""
                HardwareTest.Deploy
                  assemble <recipe.json> <new-payload>
                  install <payload> <new-station>
                  verify <payload-or-installed-station>
                  smoke <installed-station> <new-evidence-directory>
                  artifact <recipe.json> <name> <payload> <new-artifact-directory>
                  verify-artifact <recipe.json> <name> <payload> <artifact-directory>
                  launch <installed-station>
                """);
            return args is ["--help"] ? 0 : 2;
    }
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Deployment cancelled or timed out.");
    return 1;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
