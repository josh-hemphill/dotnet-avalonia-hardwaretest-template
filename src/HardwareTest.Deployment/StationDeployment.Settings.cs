using System.Text.Json;
using System.Text.Json.Nodes;

namespace HardwareTest.Deployment;

public sealed partial class StationDeployment
{
    private const int StationSettingsSchemaVersion = 1;

    private static void StageSettings(StationRecipe recipe, string input, string stage)
    {
        var destination = Path.Combine(stage, "seed", "settings.json");
        var source = recipe.StationSettings is { } seed ? Resolve(input, seed) : null;
        if (recipe.NativeGpibEndpoints is not { } endpoints)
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
        settings["nativeGpibEndpoints"] = JsonSerializer.SerializeToNode(endpoints, StationDeploymentJson.Default.StationNativeGpibEndpointArray);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var output = File.Open(destination, FileMode.CreateNew, FileAccess.Write);
        using var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true });
        settings.WriteTo(writer);
    }
}
