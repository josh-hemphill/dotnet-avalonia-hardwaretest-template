using System.Text.Json;
using System.Text.Json.Nodes;
using HardwareTest.Core.Settings;

namespace HardwareTest.Deployment;

public sealed partial class StationDeployment
{
    private const int StationSettingsSchemaVersion = 1;

    private static async Task StageSettingsAsync(StationRecipe recipe, string input, string stage, CancellationToken cancellationToken)
    {
        var destination = Path.Combine(stage, "seed", "settings.json");
        var source = recipe.StationSettings is { } seed ? Resolve(input, seed) : null;
        if (recipe.NativeGpibEndpoints is null && recipe.NativeGpibSimulation is null)
        {
            if (source is not null) DeploymentFiles.Copy(source, destination);
            return;
        }

        var settings = new JsonObject { ["schemaVersion"] = StationSettingsSchemaVersion };
        if (source is not null)
        {
            DeploymentFiles.RequireRegular(source);
            using var stream = File.OpenRead(source);
            settings = JsonNode.Parse(stream) as JsonObject
                ?? throw new InvalidDataException("Station settings must be a JSON object.");
            if (settings["schemaVersion"] is not JsonValue schema || !schema.TryGetValue<int>(out var version)
                || version != StationSettingsSchemaVersion)
            {
                throw new InvalidDataException($"Native GPIB endpoint staging requires station settings schema {StationSettingsSchemaVersion}.");
            }
        }
        if (recipe.NativeGpibEndpoints is { } endpoints)
            settings["nativeGpibEndpoints"] = JsonSerializer.SerializeToNode(endpoints, StationDeploymentJson.Default.StationNativeGpibEndpointArray);

        if (recipe.NativeGpibSimulation is { } simulation)
        {
            if (recipe.NativeGpibEndpoints is not { Length: > 0 } || settings["nativeGpibSimulation"] is not null
                || (settings["useMockVisa"] is { } configuredMode
                    && (configuredMode is not JsonValue mode || !mode.TryGetValue<bool>(out var useMock) || !useMock)))
            {
                throw new InvalidDataException("A station simulation seed requires mock VISA, declared native routes and one approved profile.");
            }

            var sourcePath = Resolve(input, simulation.Source);
            DeploymentFiles.RequireRegular(sourcePath);
            if (new FileInfo(sourcePath).Length is <= 0 or > NativeGpibSimulationContract.MaximumTranscriptBytes)
                throw new InvalidDataException("Invalid station simulation transcript size.");
            if (!NativeGpibSimulationContract.IsDigest(simulation.Sha256))
                throw new InvalidDataException("The station simulation seed requires an approved SHA-256.");
            var staged = Path.Combine(stage, "seed", NativeGpibSimulationContract.StagedFileName);
            DeploymentFiles.Copy(sourcePath, staged);
            if (new FileInfo(staged).Length > NativeGpibSimulationContract.MaximumTranscriptBytes
                || !string.Equals(await DeploymentFiles.HashAsync(staged, cancellationToken).ConfigureAwait(false),
                    simulation.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The staged native GPIB transcript differs from its approved digest.");
            }

            settings["useMockVisa"] = true;
            settings["nativeGpibSimulation"] = new JsonObject { ["path"] = NativeGpibSimulationContract.StagedFileName, ["sha256"] = simulation.Sha256.ToLowerInvariant() };
        }
        _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var output = File.Open(destination, FileMode.CreateNew, FileAccess.Write);
        using var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true });
        settings.WriteTo(writer);
    }
}
