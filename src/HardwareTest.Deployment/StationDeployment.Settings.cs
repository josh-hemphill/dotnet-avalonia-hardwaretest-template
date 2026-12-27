using System.Text.Json;
using System.Text.Json.Nodes;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;

namespace HardwareTest.Deployment;

public sealed partial class StationDeployment
{
    private const int StationSettingsSchemaVersion = 1;
    private static string StagedSettingsPath(string stage) => Path.Combine(stage, "seed", "settings.json");

    private static bool ValidateStagedNativeGpibRoutes(string stage)
    {
        var path = StagedSettingsPath(stage);
        if (!File.Exists(path)) return false;
        using var stream = File.OpenRead(path);
        return JsonNode.Parse(stream) is JsonObject settings && ValidateNativeGpibRoutes(stage, settings);
    }

    private static bool ValidateNativeGpibRoutes(string stage, JsonObject settings)
    {
        if (settings["nativeGpibEndpoints"] is not JsonArray { Count: > 0 } routes) return false;
        if (routes.Any(route => route is JsonObject endpoint && endpoint["ioTimeoutMilliseconds"] is not null))
        {
            const string capability = "native-gpib-io-timeout-v1";
            var path = Path.Combine(stage, "app", "station-capabilities.json");
            if (!File.Exists(path) || !DeploymentFiles.Read(path, DeploymentInputJson.Default.StringArray).Contains(capability, StringComparer.Ordinal))
                throw new InvalidDataException($"Station ioTimeoutMilliseconds requires a pinned release with {capability}. Upgrade the Operator and Worker together.");
        }
        return true;
    }

    // Finds them by name at any depth, as Operator does.
    private static IEnumerable<JsonNode?> ScriptEntries(string? name, JsonNode? value)
        => name?.StartsWith("nativeGpibSimul", StringComparison.OrdinalIgnoreCase) == true ? [value] : value switch
        {
            JsonObject entry => entry.SelectMany(item => ScriptEntries(item.Key, item.Value)),
            JsonArray list => list.SelectMany(item => ScriptEntries(null, item)),
            _ => [],
        };

    internal static async Task StageSettingsAsync(StationRecipe recipe, string input, string stage, CancellationToken cancellationToken)
    {
        var destination = StagedSettingsPath(stage);
        var source = recipe.StationSettings is { } seed ? Resolve(input, seed) : null;
        var overrides = recipe.NativeGpibEndpoints is not null || recipe.NativeGpibSimulation is not null || recipe.ScenarioSources is not null
            || recipe.SerialEndpoints is not null || recipe.ReportPlotPolicy is not null;
        if (source is null && !overrides) return;

        var settings = new JsonObject { ["schemaVersion"] = StationSettingsSchemaVersion };
        if (source is not null)
        {
            DeploymentFiles.RequireRegular(source);
            using var stream = File.OpenRead(source);
            settings = JsonNode.Parse(stream, documentOptions: new() { AllowDuplicateProperties = false }) as JsonObject
                ?? throw new InvalidDataException("Station settings must be a JSON object.");
            if (overrides && (settings["schemaVersion"] is not JsonValue schema || !schema.TryGetValue<int>(out var version)
                || version != StationSettingsSchemaVersion))
            {
                throw new InvalidDataException($"Recipe settings overrides require station settings schema {StationSettingsSchemaVersion}.");
            }
        }
        // Beside a script, also the recipe's own, even an empty entry in other letters is a repeat,
        // which Operator refuses.
        var script = settings["nativeGpibSimulation"];
        var scripted = script is not null || recipe.NativeGpibSimulation is not null || recipe.ScenarioSources is not null;
        if (settings.Where(item => item.Key != "nativeGpibSimulation").SelectMany(item => ScriptEntries(item.Key, item.Value))
                .Any(entry => entry is not null || scripted)
            || (script is JsonObject profile && (profile.ContainsKey("scenarios") || profile.ContainsKey("version"))))
        {
            throw new InvalidDataException("Supply native GPIB scenarios in the version 2 station recipe.");
        }
        var serial = recipe.SerialEndpoints
            ?? settings["serialEndpoints"]?.Deserialize(StationDeploymentJson.Default.StationSerialEndpointMappingArray);
        // Operator uses mock VISA when the settings do not say.
        var mockVisa = !settings.TryGetPropertyValue("useMockVisa", out var visa) || JsonNode.DeepEquals(visa, JsonValue.Create(true));
        var allowMock = recipe.NativeGpibSimulation is not null || recipe.ScenarioSources is not null
            || (settings["nativeGpibSimulation"] is not null && mockVisa);
        var canonical = serial is null ? null : ValidateSerialMappings(serial, allowMock);
        if (recipe.NativeGpibEndpoints is { } endpoints)
            settings["nativeGpibEndpoints"] = JsonSerializer.SerializeToNode(endpoints, StationDeploymentJson.Default.StationNativeGpibEndpointArray);
        _ = ValidateNativeGpibRoutes(stage, settings);
        // Operator refuses this mix, so do not stage it. A recipe with its own script is checked below.
        if (settings["nativeGpibSimulation"] is not null
            && (!mockVisa
                || canonical?.Any(item => !SerialEndpointAddress.IsMock(item.Address)) == true
                || (settings["nativeGpibEndpoints"] as JsonArray)?.Any(route => route is JsonObject endpoint
                    && JsonNode.DeepEquals(endpoint["enableInterfaceClearOnSafetyStop"], JsonValue.Create(true))) == true))
        {
            throw new InvalidDataException("The scripted station settings require mock VISA and mock-only endpoints without interface clear.");
        }
        if (!overrides)
        {
            DeploymentFiles.Copy(source!, destination);
            return;
        }

        if (recipe.SerialEndpoints is not null)
            settings["serialEndpoints"] = JsonSerializer.SerializeToNode(canonical, StationDeploymentJson.Default.StationSerialEndpointMappingArray);

        if (recipe.ReportPlotPolicy is { } plot)
        {
            if (plot.TypedCap is < 0 or > 64) throw new InvalidDataException("The report plot limit must be between 0 and 64.");
            settings["embedPlotsInReport"] = plot.EmbedPlots;
            settings["reportTypedPlotCap"] = plot.TypedCap;
            settings["reportLogFrequency"] = plot.LogFrequency;
            settings["prioritizeAcceptanceReportPlots"] = plot.PrioritizeAcceptance;
        }

        if (recipe.ScenarioSources is { } scenarios)
        {
            if (recipe.NativeGpibSimulation is not null || settings["nativeGpibSimulation"] is not null
                || (settings["useMockVisa"] is { } mode && !JsonNode.DeepEquals(mode, JsonValue.Create(true)))
                || canonical?.Any(item => !SerialEndpointAddress.IsMock(item.Address)) == true
                || (settings["dataDirectory"] is JsonValue directory && directory.GetValue<string>().Length != 0))
            {
                throw new InvalidDataException("Native GPIB scenarios require station-local data, mock-only endpoints and no other profile.");
            }
            foreach (var item in scenarios)
            {
                var sourcePath = DeploymentFiles.Under(input, item.Source);
                var staged = Path.Combine(stage, "seed", item.Approval.FileName);
                DeploymentFiles.RequireRegular(sourcePath);
                if (new FileInfo(sourcePath).Length is <= 0 or > NativeGpibSimulationContract.MaximumScenarioBytes)
                    throw new InvalidDataException("Invalid native GPIB scenario size.");
                DeploymentFiles.Copy(sourcePath, staged);
                if (new FileInfo(staged).Length > NativeGpibSimulationContract.MaximumScenarioBytes
                    || await DeploymentFiles.HashAsync(staged, cancellationToken).ConfigureAwait(false) != item.Approval.Sha256)
                {
                    throw new InvalidDataException($"The staged native GPIB transcript for '{item.ProgramId}' differs from its digest.");
                }
            }
            settings["useMockVisa"] = true;
            settings["nativeGpibSimulation"] = JsonSerializer.SerializeToNode(
                new ScenarioMap(2, [.. scenarios.Select(item => item.Approval)]), ScenarioSettingsJson.Default.ScenarioMap);
        }
        else if (recipe.NativeGpibSimulation is { } simulation)
        {
            if (recipe.NativeGpibEndpoints is not { Length: > 0 } routes || routes.Any(endpoint => endpoint.EnableInterfaceClearOnSafetyStop)
                || canonical?.Any(item => !SerialEndpointAddress.IsMock(item.Address)) == true
                || settings["nativeGpibSimulation"] is not null
                || (settings["useMockVisa"] is { } configuredMode
                    && (configuredMode is not JsonValue mode || !mode.TryGetValue<bool>(out var useMock) || !useMock)))
            {
                throw new InvalidDataException("A station simulation seed requires mock VISA, mock serial endpoints, declared native routes without physical interface clear, and one approved profile.");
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

    private static StationSerialEndpointMapping[] ValidateSerialMappings(StationSerialEndpointMapping[] serial, bool allowMock)
    {
        if (serial.Length > SerialEndpointAddress.MaximumMappings) throw new InvalidDataException("A station can define up to 256 serial endpoints.");
        var slots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var addresses = new HashSet<string>(StringComparer.Ordinal);
        return [.. serial.Select(endpoint =>
        {
            if (endpoint is null) throw new InvalidDataException("A serial endpoint mapping is empty.");
            var address = SerialEndpointAddress.ValidateMapping(endpoint.Slot, endpoint.Address, endpoint.BaudRate,
                endpoint.TimeoutMilliseconds, slots, addresses, allowMock);
            return endpoint with { Address = address };
        })];
    }
}
