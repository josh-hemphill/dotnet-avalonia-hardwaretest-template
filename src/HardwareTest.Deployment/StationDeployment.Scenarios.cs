using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;

namespace HardwareTest.Deployment;

// Read only the settings that control scenario admission. Other station
// preferences are mutable and are not part of the scenario map.
internal sealed record ScenarioSettings(bool UseMockVisa, ScenarioMap? NativeGpibSimulation,
    StationNativeGpibEndpoint[]? NativeGpibEndpoints, StationSerialEndpointMapping[]? SerialEndpoints);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ScenarioMap(int Version, StationScenario[] Scenarios, string? Path = null, string? Sha256 = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, AllowDuplicateProperties = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ScenarioSettings))]
internal partial class ScenarioSettingsJson : JsonSerializerContext;

public sealed partial class StationDeployment
{
    internal static async Task VerifyScenariosAsync(string root, StationReceipt receipt, CancellationToken token)
    {
        if (receipt.SchemaVersion != 2) return;
        var entries = receipt.Programs;
        var files = receipt.Files.Where(file => file.Path.StartsWith("seed/native-gpib-", StringComparison.Ordinal)
            && file.Path != "seed/" + NativeGpibSimulationContract.StagedFileName).ToDictionary(file => file.Path["seed/".Length..]);
        if (files.Count == 0 && entries.All(entry => entry.Simulation is null)) return;
        if (files.Count != entries.Length || entries.Any(entry => entry.Simulation is null)
            || receipt.Files.Any(file => file.Path == "seed/" + NativeGpibSimulationContract.StagedFileName))
        {
            throw new InvalidDataException("Missing native GPIB scenario approvals or unexpected files.");
        }

        var mappings = ReadScenarioSettings(StagedSettingsPath(root));
        var data = Path.Combine(root, "data");
        var installed = Directory.Exists(data);
        if (mappings.Length != entries.Length || (installed &&
            !mappings.SequenceEqual(ReadScenarioSettings(Path.Combine(data, "settings.json")))))
        {
            throw new InvalidDataException("Installed native GPIB scenario mappings differ from the approved seed.");
        }
        foreach (var entry in entries)
        {
            var approval = entry.Simulation!;
            if (approval.ProgramId != entry.Id || entry.Smoke?.UseApprovedNativeGpibSimulation != true
                || !mappings.Contains(approval) || !files.TryGetValue(approval.FileName, out var file) || file.Sha256 != approval.Sha256)
            {
                throw new InvalidDataException($"Station scenario for '{entry.Id}' disagrees with its approval or inventory.");
            }
            using var sidecar = JsonDocument.Parse(File.ReadAllText(DeploymentFiles.Under(root, entry.Program.SidecarPath)),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (!sidecar.RootElement.TryGetProperty("nativeGpibSimulationScenario", out var scenario)
                || scenario.GetString() != approval.Scenario)
            {
                throw new InvalidDataException($"Program '{entry.Id}' must declare approved scenario '{approval.Scenario}'.");
            }
            if (installed && await DeploymentFiles.HashAsync(Path.Combine(data, approval.FileName), token).ConfigureAwait(false) != file.Sha256)
                throw new InvalidDataException($"Installed native GPIB scenario for '{entry.Id}' differs from its seed.");
        }
    }

    private static StationScenario[] ReadScenarioSettings(string path)
    {
        var settings = DeploymentFiles.Read(path, ScenarioSettingsJson.Default.ScenarioSettings);
        if (!settings.UseMockVisa || settings.NativeGpibEndpoints is not { Length: > 0 } routes
            || routes.Any(route => route is null || route.EnableInterfaceClearOnSafetyStop)
            || settings.SerialEndpoints?.Any(item => item is null || !SerialEndpointAddress.IsMock(item.Address)) == true)
        {
            throw new InvalidDataException("The station needs mock-only endpoints without physical interface clear.");
        }
        if (settings.NativeGpibSimulation is not { Version: 2, Scenarios: { } mappings } map
            || !string.IsNullOrEmpty(map.Path) || !string.IsNullOrEmpty(map.Sha256) || mappings.Any(item => item is null))
        {
            throw new InvalidDataException("The station needs one native GPIB v2 scenario per program.");
        }
        NativeGpibSimulationContract.ValidateMappings(mappings.Select(item => (item.ProgramId, item.Scenario, item.Sha256)));
        return mappings;
    }
}
