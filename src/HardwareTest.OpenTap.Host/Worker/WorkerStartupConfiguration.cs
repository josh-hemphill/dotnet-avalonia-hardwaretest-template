using System.Security.Cryptography;
using System.Text.Json;
using HardwareTest.Core.Settings;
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
    private WorkerStartupConfiguration(AppSettings settings)
    {
        var routes = CanonicalRoutes(settings.NativeGpibEndpoints);
        if (settings.NativeGpibSimulation is { } profile)
        {
            if (!settings.UseMockVisa || routes.Length == 0)
                throw new InvalidDataException("Scripted native GPIB requires mock VISA and explicit native routes.");
            settings.NativeGpibSimulation = profile.Resolve(settings.DataDirectory);
        }
        Identity = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new WorkerNativeConfiguration(settings.UseMockVisa, routes, settings.NativeGpibSimulation, StationSerialEndpoint.Canonicalize(settings.SerialEndpoints)),
            WorkerJsonContext.Default.WorkerNativeConfiguration)));
        SimulationDigest = settings.NativeGpibSimulation?.Sha256;
        UseMockVisa = settings.UseMockVisa;
        InitPayload = WorkerProtocol.SerializePayload(new WorkerInitRequest { Settings = settings }, WorkerJsonContext.Default.WorkerInitRequest);
    }
    internal static WorkerStartupConfiguration Prepare(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(settings, WorkerJsonContext.Default.AppSettings);
        var owned = JsonSerializer.Deserialize(bytes, WorkerJsonContext.Default.AppSettings) ?? throw new InvalidDataException("Worker settings are missing.");
        return new(owned);
    }
    internal AppSettings CopySettings() => WorkerProtocol.ReadPayload(new WorkerEnvelope { Payload = InitPayload }, WorkerJsonContext.Default.WorkerInitRequest)?.Settings
        ?? throw new InvalidDataException("Prepared Worker settings are missing.");
    internal static NativeGpibEndpoint[] CanonicalRoutes(IEnumerable<NativeGpibEndpoint> source)
    {
        ArgumentNullException.ThrowIfNull(source); var routes = source.Take(257).ToArray();
        if (routes.Length > 256) throw new InvalidDataException("At most 256 native routes may be commissioned.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var route in routes)
        {
            if (route is null || !NativeGpibAddress.TryParse(route.Address, out _, out _, out _) || route.MaxMessageBytes is < 1 or > 1000000 || !seen.Add(route.Address))
                throw new InvalidDataException("Native route declarations require unique canonical addresses and bounded message sizes.");
            DeviceBindingSettings.Validate(new(route.DriverId, route.Address, route.Channels, route.Outputs, route.Commissioning,
                SweepTimeoutMilliseconds: route.SweepTimeoutMilliseconds, UngatedZeroSpanNormalModeConfirmed: route.UngatedZeroSpanNormalModeConfirmed));
        }
        return [.. routes.OrderBy(route => route.Address, StringComparer.Ordinal)];
    }
    internal static bool SameRoutes(AppSettings left, AppSettings right) => left.NativeGpibSimulation == right.NativeGpibSimulation
        && StationSerialEndpoint.Canonicalize(left.SerialEndpoints).SequenceEqual(StationSerialEndpoint.Canonicalize(right.SerialEndpoints))
        && CanonicalRoutes(left.NativeGpibEndpoints).SequenceEqual(CanonicalRoutes(right.NativeGpibEndpoints));
}
public sealed record WorkerNativeConfiguration(bool UseMockVisa, NativeGpibEndpoint[] Routes, NativeGpibSimulationProfile? Simulation = null, StationSerialEndpoint[]? SerialEndpoints = null);
