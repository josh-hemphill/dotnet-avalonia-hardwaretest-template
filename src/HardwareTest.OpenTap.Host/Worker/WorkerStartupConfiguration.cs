using System.Security.Cryptography;
using System.Text.Json;
using HardwareTest.Core.Settings;
using HardwareTest.MachinePolicy;
using HardwareTest.OpenTap.Plugins.Instruments;

namespace HardwareTest.OpenTap.Host.Worker;

/// <summary>One owned initialization value, prepared before retiring a previous
/// process. Comparison and the actual Init payload derive from this same value.</summary>
internal sealed class WorkerStartupConfiguration
{
    internal JsonElement InitPayload { get; }
    internal string Identity { get; }
    internal bool UseMockVisa { get; }
    internal string? SimulationDigest { get; }
    internal NativeGpibScenario? Selection { get; }
    internal bool InterfaceClearEnabled { get; }
    internal PhysicalPolicySnapshot? MachinePolicy { get; }
    private WorkerStartupConfiguration(AppSettings settings, PhysicalPolicySnapshot? machinePolicy)
    {
        var routes = CanonicalRoutes(settings.NativeGpibEndpoints);
        if (settings.NativeGpibSimulation is { } profile)
        {
            if (!settings.UseMockVisa || routes.Length == 0 || routes.Any(route => route.EnableInterfaceClearOnSafetyStop))
                throw new InvalidDataException("Scripted native GPIB requires mock VISA and explicit native routes without physical interface clear.");
            if (profile.IsMapped)
            {
                if (profile.Scenarios is not [{ } single])
                    throw new InvalidDataException("Select exactly one approved native GPIB program before Worker startup.");
                Selection = profile.Select(single.ProgramId);
            }
            else
            {
                settings.NativeGpibSimulation = profile.Resolve(settings.DataDirectory);
            }
        }
        MachinePolicy = machinePolicy;
        var nativeIdentity = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new WorkerNativeConfiguration(settings.UseMockVisa, routes, settings.NativeGpibSimulation,
                CanonicalSerialMappings(settings), Selection?.TranscriptPath(settings.DataDirectory)),
            WorkerJsonContext.Default.WorkerNativeConfiguration)));
        // Diagnostic admission uses the mode captured by Init. A mode change
        // therefore requires a fresh idle generation and a new plan load.
        if (settings.IsEngineerDebugMode) nativeIdentity += ":engineer";
        Identity = machinePolicy is null ? nativeIdentity : nativeIdentity + ":" + machinePolicy.Digest;
        SimulationDigest = Selection?.Sha256 ?? settings.NativeGpibSimulation?.Sha256;
        UseMockVisa = settings.UseMockVisa;
        InterfaceClearEnabled = !UseMockVisa && routes.Any(route => route.EnableInterfaceClearOnSafetyStop);
        InitPayload = WorkerProtocol.SerializePayload(new WorkerInitRequest
        {
            Settings = settings,
            MachinePolicyIdentity = string.IsNullOrWhiteSpace(settings.MachinePolicyIdentity)
                ? null
                : settings.MachinePolicyIdentity,
            MachinePolicyDigest = machinePolicy?.Digest,
            MachinePolicyGeneration = machinePolicy?.Policy.Generation,
            MachineStationId = machinePolicy?.Policy.StationId,
        }, WorkerJsonContext.Default.WorkerInitRequest);
    }
    internal static WorkerStartupConfiguration PrepareForPlan(AppSettings settings, PhysicalPolicySnapshot? policy,
        string? planPath, bool verifyFile)
    {
        if (settings.NativeGpibSimulation is not { IsMapped: true }) return Prepare(settings, policy);
        var owned = CloneSettings(settings);
        var profile = owned.NativeGpibSimulation!;
        if (string.IsNullOrWhiteSpace(planPath))
            throw new InvalidDataException("Load a program with an approved native GPIB scenario first.");
        var selected = profile.Select(Path.GetFileNameWithoutExtension(planPath));
        if (verifyFile)
        {
            var raw = PlanExecutionAdmission.ReadSidecar(planPath);
            _ = ProgramSidecar.RequireSupportedJson(raw);
            if (JsonSerializer.Deserialize(raw, ProgramCatalogJsonContext.Default.ProgramSidecar)?.NativeGpibSimulationScenario != selected.Scenario)
                throw new InvalidDataException($"Program '{selected.ProgramId}' must declare native GPIB scenario '{selected.Scenario}'.");
            // Also check reused generations. The Worker hashes the exact bytes it parses.
            using var file = File.OpenRead(selected.TranscriptPath(owned.DataDirectory));
            if (file.Length is <= 0 or > NativeGpibSimulationContract.MaximumScenarioBytes
                || !string.Equals(Convert.ToHexString(SHA256.HashData(file)), selected.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The native GPIB scenario size or digest differs from the approved transcript.");
            }
        }
        owned.NativeGpibSimulation = profile with { Scenarios = [selected] };
        return PrepareOwned(owned, policy);
    }

    internal static WorkerStartupConfiguration Prepare(AppSettings settings, PhysicalPolicySnapshot? policy = null)
        => PrepareOwned(CloneSettings(settings), policy);

    private static WorkerStartupConfiguration PrepareOwned(AppSettings owned, PhysicalPolicySnapshot? policy)
    {
        NativeGpibSimulationProfile.ValidateStation(owned);
        if (PlanExecutionAdmission.RequiresPhysicalAdmission(owned))
            policy ??= HardwareTest.MachinePolicy.PhysicalAdmissionPolicy.LoadInstalled(AppContext.BaseDirectory);
        else if (policy is not null)
            throw new InvalidDataException("Mock-only Worker startup cannot carry a physical machine-policy identity.");
        return new(owned, policy);
    }
    internal void RequireSimulationEvidence(Core.Runs.RunSimulationEvidence? evidence, string? confirmedScenario = null)
    {
        if (SimulationDigest is not null && (evidence is not { Mode: "native-gpib", Scenario.Length: > 0 }
            || !string.Equals(evidence.Digest, SimulationDigest, StringComparison.OrdinalIgnoreCase)
            || (Selection is not null && evidence.Scenario != Selection.Scenario)
            || (confirmedScenario is not null && evidence.Scenario != confirmedScenario)))
        {
            throw new InvalidOperationException("The Worker did not return verified native GPIB simulation evidence.");
        }
    }

    internal static AppSettings CloneSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(settings, WorkerJsonContext.Default.AppSettings);
        var owned = JsonSerializer.Deserialize(bytes, WorkerJsonContext.Default.AppSettings) ?? throw new InvalidDataException("Worker settings are missing.");
        owned.MachinePolicyIdentity = settings.MachinePolicyIdentity;
        owned.MachinePolicyGeneration = settings.MachinePolicyGeneration;
        owned.MachinePolicyInstallationPath = settings.MachinePolicyInstallationPath;
        return owned;
    }
    internal AppSettings CopySettings() => WorkerProtocol.ReadPayload(new WorkerEnvelope { Payload = InitPayload }, WorkerJsonContext.Default.WorkerInitRequest)?.Settings
        ?? throw new InvalidDataException("Prepared Worker settings are missing.");
    internal static NativeGpibEndpoint[] CanonicalRoutes(IEnumerable<NativeGpibEndpoint> source)
    {
        ArgumentNullException.ThrowIfNull(source); var routes = source.Take(257).ToArray();
        if (NativeGpibEndpoint.ValidationError(routes) is { } error) throw new InvalidDataException(error);
        foreach (var route in routes)
        {
            DeviceBindingSettings.Validate(StationDeviceContext.RouteBinding(route));
        }
        return [.. routes.OrderBy(route => route.Address, StringComparer.Ordinal)];
    }

    private static bool SameSimulation(AppSettings left, AppSettings right)
    {
        if (left.NativeGpibSimulation is not { IsMapped: true } profile)
            return left.NativeGpibSimulation == right.NativeGpibSimulation;

        // JSON cloning allocates a new array. Compare the selected value and
        // its root, never the array reference or only the digest.
        return right.NativeGpibSimulation is { IsMapped: true, Scenarios: [{ } incoming] } candidate
            && profile.Scenarios is [{ } current] && left.DataDirectory == right.DataDirectory
            && profile.Select(current.ProgramId) == candidate.Select(incoming.ProgramId);
    }

    internal static bool SameRoutes(AppSettings left, AppSettings right) => SameSimulation(left, right)
        && CanonicalSerialMappings(left).SequenceEqual(CanonicalSerialMappings(right))
        && CanonicalRoutes(left.NativeGpibEndpoints).SequenceEqual(CanonicalRoutes(right.NativeGpibEndpoints));

    private static StationSerialEndpoint[] CanonicalSerialMappings(AppSettings settings)
        => StationSerialEndpoint.Canonicalize(settings.SerialEndpoints, allowMock: settings.UseMockVisa && settings.NativeGpibSimulation is not null);

}
public sealed record WorkerNativeConfiguration(
    bool UseMockVisa,
    NativeGpibEndpoint[] Routes,
    NativeGpibSimulationProfile? Simulation = null,
    StationSerialEndpoint[]? SerialEndpoints = null,
    string? ScenarioPath = null);
