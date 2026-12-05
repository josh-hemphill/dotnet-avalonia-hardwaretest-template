using HardwareTest.Core.Hardware;
using HardwareTest.Core.IO;
using HardwareTest.Core.Settings;
using Serilog;
using ILogger = Serilog.ILogger;

namespace HardwareTest.OpenTap.Host;

/// Plugin search, package catalog, and device discovery — kept off the run type.
public sealed class OpenTapHostCatalog(
    AppSettings settings,
    ILogger logger,
    IVisaBroker? visaBroker = null,
    bool trustConfiguredPluginDirectories = false,
    bool enablePhysicalExecution = false) : IOpenTapHostCatalog
{
    private readonly AppSettings _settings = settings;
    private readonly ILogger _logger = logger;
    private readonly IVisaBroker? _visaBroker = visaBroker;
    private readonly bool _trustConfiguredPluginDirectories = trustConfiguredPluginDirectories;
    private readonly bool _enablePhysicalExecution = enablePhysicalExecution;
    private bool _pluginSearchDone;
    internal NativeGpibTransport? NativeGpib { get; } = enablePhysicalExecution && visaBroker is not null
        && !settings.UseMockVisa && settings.NativeGpibEndpoints is { Count: > 0 } endpoints
        ? new NativeGpibTransport(endpoints) : null;

    public void EnsurePlugins()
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
        OpenTapPluginSearch.SearchSerialized(extras, _visaBroker, _enablePhysicalExecution, NativeGpib);
        _pluginSearchDone = true;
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
