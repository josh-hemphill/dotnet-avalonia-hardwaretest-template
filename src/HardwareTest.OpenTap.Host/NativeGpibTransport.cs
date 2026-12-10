using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Plugins.Instruments;
using InstrumentComponents.Drivers;
using InstrumentComponents.OpenTap.Visa;
using InstrumentComponents.Runtime;
using InstrumentComponents.Scpi;
using InstrumentComponents.Visa;
using Ivi.Visa;

namespace HardwareTest.OpenTap.Host;

/// Composes the upstream EOI connector with station commissioning and a process-wide board owner.
internal sealed class NativeGpibTransport
{
    private static readonly BusCoordinator Coordinator = new();
    private static readonly HashSet<BusKey> RegisteredBoards = [];
    private readonly FrozenDictionary<string, Route> _routes;
    private readonly StationDeviceContext _bindingContext;
    private readonly IReadOnlyDictionary<string, string> _approvedAliases;
    private readonly Func<string, AccessModes, int, Ivi.Visa.IVisaSession> _open;
    private readonly NativeGpibSimulation? _simulation;

    private sealed record Route(NativeGpibEndpoint Settings, BusKey Bus, BusDeviceAddress Device);

    public NativeGpibTransport(IEnumerable<NativeGpibEndpoint> endpoints,
        Func<string, AccessModes, int, Ivi.Visa.IVisaSession>? open = null, NativeGpibSimulation? simulation = null)
    {
        _simulation = simulation;
        _open = simulation is null ? open ?? GlobalResourceManager.Open : (address, _, _) => simulation.Open(address);
        var settings = endpoints.ToArray();
        if (NativeGpibEndpoint.ValidationError(settings) is { } error) throw new InvalidDataException(error);
        var routes = new Dictionary<string, Route>(StringComparer.Ordinal);
        foreach (var setting in settings)
        {
            _ = NativeGpibEndpoint.TryParseAddress(setting.Address, out var board, out var primary, out var secondary);
            routes.Add(setting.Address, new(setting, new("HardwareTest.Visa", board), new(primary, secondary)));
        }
        _routes = routes.ToFrozenDictionary(StringComparer.Ordinal);
        _approvedAliases = HostBusOwnership.SealApprovedAliases();
        _bindingContext = new StationDeviceContext("native-route", _routes.Values.Select(route => route.Settings), approvedAliases: _approvedAliases);
        HostBusOwnership.DeclareNativeBoards(_routes.Values.Select(route => route.Bus.Board));
        if (_routes.Count > 0) NativeGpibAdapters.EnsureConnector();
        if (simulation is not null) return;
        lock (RegisteredBoards)
        {
            foreach (var route in _routes.Values)
                if (RegisteredBoards.Add(route.Bus)) Coordinator.RegisterBus(route.Bus);
        }
    }

    internal StationDeviceContext CreateContext(string planId, IReadOnlyDictionary<string, string> slotAddresses)
        => new(planId, _routes.Values.Select(route => route.Settings), slotAddresses, _approvedAliases);
    internal DeviceBinding ResolveBinding(DeviceBinding plan) => _bindingContext.Resolve("native-route", "direct-open", plan);
    private static DeviceBinding StationBinding(NativeGpibEndpoint station)
        => new(station.DriverId, station.Address, station.Channels ?? "", station.Outputs ?? "", station.Commissioning ?? "",
            SweepTimeoutMilliseconds: station.SweepTimeoutMilliseconds, UngatedZeroSpanNormalModeConfirmed: station.UngatedZeroSpanNormalModeConfirmed);

    public MessageCapabilities? Capabilities(string address) => _routes.TryGetValue(HostBusOwnership.ResolveOpenAddress(address), out var route)
        ? new(route.Settings.MaxMessageBytes, EndOfMessage: true, RawMessages: true, StatusByte: true,
            AddressedClear: true, BoundedQueries: true, ExclusiveSession: true)
        : null;

    public IScpiConnector RouteConnector(IVisaBroker managed, TimeSpan timeout)
        => new RoutingConnector(this, new BrokerDeviceConnector(managed, timeout), timeout);

    private sealed class RoutingConnector(NativeGpibTransport native, IScpiConnector managed, TimeSpan timeout) : IScpiConnector
    {
        public IMessageIo Open(DriverOpenContext context) => native._routes.TryGetValue(HostBusOwnership.ResolveOpenAddress(context.Candidate.Endpoint.Address), out var route)
            ? native.Open(context, route, timeout) : managed.Open(context);
    }

    // Keep compilation of this method behind the native route and adapter load.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal DeviceHandle? OpenUpstreamDevice(string address, TimeSpan timeout, DriverSelection selection)
    {
        if (!_routes.TryGetValue(HostBusOwnership.ResolveOpenAddress(address), out var route)) return null;
        var station = route.Settings;
        var driverId = string.IsNullOrWhiteSpace(selection.DriverId) ? station.DriverId : selection.DriverId;
        if (string.IsNullOrWhiteSpace(driverId))
            throw new InvalidOperationException($"Select an OpenTAP driver or commission a driver for '{address}' in the station settings.");
        if (!string.IsNullOrWhiteSpace(station.DriverId) && driverId != station.DriverId)
            throw new InvalidOperationException($"'{address}' is commissioned for driver '{station.DriverId}'.");
        var duration = BoundTimeout(timeout);
        var binding = DeviceBindingSettings.Merge(new(driverId, station.Address, TimeoutMilliseconds: (int)duration.TotalMilliseconds), StationBinding(station));
        var endpoint = new Endpoint(DeviceDriverCatalog.Find(driverId).EndpointScheme, station.Address);
        var provider = new OpenTapGpibDeviceProvider(
            connector => [DeviceDriverCatalog.CreateFactory(binding,
                _simulation is null ? new ClaimingNativeConnector(connector) : connector)],
            (resource, remaining) => OpenVisa(resource, BoundTimeout(remaining)), CoordinatorForOpen,
            [new(new(endpoint, route.Bus, route.Device), new(), station.MaxMessageBytes,
                WriteTerminator(station), ReadTermination(station))]);
        return provider.Open(station.Address, duration, selection with { DriverId = driverId });
    }

    private static TimeSpan BoundTimeout(TimeSpan timeout)
        => TimeSpan.FromMilliseconds(Math.Clamp(Math.Ceiling(timeout.TotalMilliseconds),
            IviVisaSessionFactory.MinIoTimeoutMilliseconds, IviVisaSessionFactory.MaxIoTimeoutMilliseconds));

    private static string WriteTerminator(NativeGpibEndpoint station) => station.AppendLineFeed ? "\n" : "";

    private static TextTermination ReadTermination(NativeGpibEndpoint station)
        => station.RequireTrailingLineFeed ? TextTermination.LineFeed : TextTermination.EndOfMessage;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private IMessageIo Open(DriverOpenContext context, Route route, TimeSpan timeout)
    {
        if (context.Ownership != ConnectionOwnership.Owned) throw new ArgumentException("The native host requires owned sessions.");
        var endpoint = context.Candidate.Endpoint with { Address = route.Settings.Address };
        var duration = BoundTimeout(timeout);
        var connector = new GpibMessageConnector(address => OpenVisa(address, duration), CoordinatorForOpen,
            [new(endpoint, route.Bus, route.Device)], duration, route.Settings.MaxMessageBytes,
            WriteTerminator(route.Settings), ReadTermination(route.Settings));
        var request = context with { Candidate = context.Candidate with { Endpoint = endpoint } };
        return _simulation is null
            ? ClaimedNativeMessage.Open(endpoint.Address, () => connector.Open(request))
            : connector.Open(request);
    }

    private BusCoordinator CoordinatorForOpen => _simulation?.Coordinator ?? Coordinator;

    private IGpibSession OpenVisa(string address, TimeSpan timeout)
    {
        var cancellation = BrokerDeviceConnector.RunCancellation;
        cancellation.ThrowIfCancellationRequested();
        var session = _open(address, AccessModes.ExclusiveLock, (int)timeout.TotalMilliseconds);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            return session as IGpibSession
                ?? throw new InvalidOperationException($"Vendor VISA did not open '{address}' as a native GPIB instrument session.");
        }
        catch (Exception setupFailure)
        {
            try { session.Dispose(); }
            catch (Exception releaseFailure) { throw new ResourceSetupException(setupFailure, releaseFailure); }
            throw;
        }
    }
}
