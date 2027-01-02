using HardwareTest.Core.Hardware;
using HardwareTest.Core.IO;
using HardwareTest.Core.Settings;
using Serilog;
using ILogger = Serilog.ILogger;

namespace HardwareTest.OpenTap.Host;

/// Plugin search, package catalog, and device discovery — kept off the run type.
public sealed class OpenTapHostCatalog : IOpenTapHostCatalog
{
    private readonly AppSettings _settings;
    private readonly ILogger _logger;
    private readonly IVisaBroker? _visaBroker;
    private readonly bool _trustConfiguredPluginDirectories;
    private readonly bool _enablePhysicalExecution;
    private bool _pluginSearchDone;
    internal NativeGpibTransport? NativeGpib { get; }
    internal NativeGpibSimulation? Simulation { get; }
    public OpenTapHostCatalog(AppSettings settings, ILogger logger, IVisaBroker? visaBroker = null,
        bool trustConfiguredPluginDirectories = false, bool enablePhysicalExecution = false)
        : this(settings, logger, visaBroker, trustConfiguredPluginDirectories, enablePhysicalExecution, null) { }
    internal OpenTapHostCatalog(AppSettings settings, ILogger logger, IVisaBroker? visaBroker,
        bool trustConfiguredPluginDirectories, bool enablePhysicalExecution,
        Func<string, Ivi.Visa.AccessModes, int, Ivi.Visa.IVisaSession>? nativeOpen)
    {
        _settings = settings; _logger = logger; _visaBroker = visaBroker;
        _trustConfiguredPluginDirectories = trustConfiguredPluginDirectories; _enablePhysicalExecution = enablePhysicalExecution;
        var routes = Worker.WorkerStartupConfiguration.CanonicalRoutes(settings.NativeGpibEndpoints);
        if (enablePhysicalExecution && visaBroker is not null && routes.Length > 0 && visaBroker is IVisaModeController)
        {
            if (visaBroker is not IStableVisaModeConfiguration stable)
                throw new InvalidOperationException("A mutable VISA controller must support stable mode before commissioning native routes.");
            stable.FreezeMode(settings.UseMockVisa);
        }
        if (!enablePhysicalExecution || visaBroker is null || routes.Length == 0) return;

        if (!settings.UseMockVisa)
        {
            if (settings.NativeGpibSimulation is not null)
                throw new InvalidDataException("Disable the native GPIB simulation profile before enabling physical VISA.");
            NativeGpib = new NativeGpibTransport(routes, nativeOpen, logger: _logger);
        }
        else if (settings.NativeGpibSimulation is { } profile)
        {
            if (nativeOpen is not null) throw new InvalidDataException("A scripted native profile cannot override a transport fixture.");
            Simulation = LoadSimulation(settings, profile, routes, _logger);
            _visaBroker = HostBusOwnership.RestrictToExplicitMock(visaBroker);
            NativeGpib = new NativeGpibTransport(routes, simulation: Simulation);
        }
    }

    internal static NativeGpibSimulation LoadSimulation(AppSettings settings, NativeGpibSimulationProfile profile,
        NativeGpibEndpoint[] routes, ILogger? logger = null)
    {
        if (!profile.IsMapped) return new NativeGpibSimulation(profile.Resolve(settings.DataDirectory), routes, logger);
        if (profile.Scenarios is not [{ } single] || PlanExecutionAdmission.RequiresPhysicalAdmission(settings)
            || routes.Length == 0 || routes.Any(route => route.EnableInterfaceClearOnSafetyStop))
        {
            throw new InvalidDataException("Select one scenario, mock-only endpoints and no physical interface clear.");
        }
        var selected = profile.Select(single.ProgramId);
        return new NativeGpibSimulation(new(selected.TranscriptPath(settings.DataDirectory), selected.Sha256), routes, logger, selected);
    }

    public static void ValidateNativeGpibEndpoints(IEnumerable<NativeGpibEndpoint> endpoints)
        => _ = Worker.WorkerStartupConfiguration.CanonicalRoutes(endpoints);

    public void EnsurePlugins() => EnsurePlugins(loadInstrumentLibrary: false);

    internal void EnsurePlugins(bool loadInstrumentLibrary)
    {
        if (_pluginSearchDone)
        {
            return;
        }

        var extras = new List<string>();
        foreach (var dir in _settings.OpenTapPluginDirectories)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            if (_trustConfiguredPluginDirectories
                || PluginDirectoryTrust.Allows(_settings.DataDirectory, dir, _settings.IsEngineerDebugMode))
            {
                extras.Add(dir);
                continue;
            }

            WarnUntrusted(dir);
        }

        foreach (var dir in CollectEnvironmentPluginDirectories())
        {
            if (PluginDirectoryTrust.Allows(_settings.DataDirectory, dir, _settings.IsEngineerDebugMode))
            {
                extras.Add(dir);
                continue;
            }

            WarnUntrusted(dir);
        }

        // Directory list mutations + Search share one gate (OpenTapPluginSearch.SearchSerialized).
        OpenTapPluginSearch.SearchSerialized(extras, _visaBroker, _enablePhysicalExecution, NativeGpib, bindTransport: false, loadInstrumentLibrary: loadInstrumentLibrary);
        _pluginSearchDone = true;
    }

    internal Action? ExecutionTransportInstaller => _enablePhysicalExecution && _visaBroker is not null ? InstallExecutionTransport : null;
    private void InstallExecutionTransport()
    {
        if (!InstrumentComponentsScpiIo.TryRegisterTransport(_visaBroker!, NativeGpib))
            throw new InvalidOperationException("The catalog's execution provider could not be installed in the run session.");
    }

    public IReadOnlyList<OpenTapPluginDirectoryInfo> ListPluginDirectories()
    {
        EnsurePlugins();
        return OpenTapPackageCatalog.ListPluginDirectories(_settings);
    }

    public IReadOnlyList<OpenTapPackageInfo> ListInstalledPackages()
    {
        EnsurePlugins();
        return OpenTapPackageCatalog.ListInstalledPackages(_settings, _logger);
    }

    public IReadOnlyList<OpenTapDiscoveredAddress> ListDiscoveredDeviceAddresses()
    {
        EnsurePlugins();
        return OpenTapDeviceDiscovery.ListVisaAddresses(_logger);
    }

    private void WarnUntrusted(string dir)
    {
        _logger.Warning(
            "Skipping OpenTAP plugin directory outside trusted root {Root}: {Dir}",
            PluginDirectoryTrust.TrustedRoot(_settings.DataDirectory),
            dir);
    }

    private static IEnumerable<string> CollectEnvironmentPluginDirectories()
    {
        var env = Environment.GetEnvironmentVariable("HARDWARETEST_OPEN_TAP_PLUGIN_DIRECTORIES");
        if (string.IsNullOrWhiteSpace(env))
        {
            yield break;
        }

        foreach (var part in env.Split(
                     [Path.PathSeparator, ';'],
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return part;
        }
    }
}
