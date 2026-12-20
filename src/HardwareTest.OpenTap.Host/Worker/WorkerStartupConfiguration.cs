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
    internal bool InterfaceClearEnabled { get; }
    internal PhysicalPolicySnapshot? MachinePolicy { get; }
    private WorkerStartupConfiguration(AppSettings settings, PhysicalPolicySnapshot? machinePolicy)
    {
        var routes = CanonicalRoutes(settings.NativeGpibEndpoints);
        if (settings.NativeGpibSimulation is { } profile)
        {
            if (!settings.UseMockVisa || routes.Length == 0 || routes.Any(route => route.EnableInterfaceClearOnSafetyStop))
                throw new InvalidDataException("Scripted native GPIB requires mock VISA and explicit native routes without physical interface clear.");
            settings.NativeGpibSimulation = profile.Resolve(settings.DataDirectory);
        }
        MachinePolicy = machinePolicy;
        var nativeIdentity = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new WorkerNativeConfiguration(settings.UseMockVisa, routes, settings.NativeGpibSimulation,
                CanonicalSerialMappings(settings)),
            WorkerJsonContext.Default.WorkerNativeConfiguration)));
        // Diagnostic admission uses the mode captured by Init. A mode change
        // therefore requires a fresh idle generation and a new plan load.
        if (settings.IsEngineerDebugMode) nativeIdentity += ":engineer";
        Identity = machinePolicy is null ? nativeIdentity : nativeIdentity + ":" + machinePolicy.Digest;
        SimulationDigest = settings.NativeGpibSimulation?.Sha256;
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
    internal static WorkerStartupConfiguration Prepare(AppSettings settings, PhysicalPolicySnapshot? policy = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var owned = CloneSettings(settings);
        if (PlanExecutionAdmission.RequiresPhysicalAdmission(owned))
            policy ??= HardwareTest.MachinePolicy.PhysicalAdmissionPolicy.LoadInstalled(AppContext.BaseDirectory);
        else if (policy is not null)
            throw new InvalidDataException("Mock-only Worker startup cannot carry a physical machine-policy identity.");
        return new(owned, policy);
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
            DeviceBindingSettings.Validate(new(route.DriverId, route.Address, route.Channels, route.Outputs, route.Commissioning,
                SweepTimeoutMilliseconds: route.SweepTimeoutMilliseconds, UngatedZeroSpanNormalModeConfirmed: route.UngatedZeroSpanNormalModeConfirmed));
        }
        return [.. routes.OrderBy(route => route.Address, StringComparer.Ordinal)];
    }
    internal static bool SameRoutes(AppSettings left, AppSettings right) => left.NativeGpibSimulation == right.NativeGpibSimulation
        && CanonicalSerialMappings(left).SequenceEqual(CanonicalSerialMappings(right))
        && CanonicalRoutes(left.NativeGpibEndpoints).SequenceEqual(CanonicalRoutes(right.NativeGpibEndpoints));

    private static StationSerialEndpoint[] CanonicalSerialMappings(AppSettings settings)
        => StationSerialEndpoint.Canonicalize(settings.SerialEndpoints, allowMock: settings.UseMockVisa && settings.NativeGpibSimulation is not null);

}
public sealed record WorkerNativeConfiguration(
    bool UseMockVisa,
    NativeGpibEndpoint[] Routes,
    NativeGpibSimulationProfile? Simulation = null,
    StationSerialEndpoint[]? SerialEndpoints = null);
