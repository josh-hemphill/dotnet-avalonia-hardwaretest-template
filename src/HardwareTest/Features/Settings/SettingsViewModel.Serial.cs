using System.Collections.ObjectModel;
using System.Globalization;
using HardwareTest.Core.Settings;
using ReactiveUI;

namespace HardwareTest.Features.Settings;

public sealed class StationSerialDraft(StationSerialEndpoint endpoint, Action<StationSerialDraft> remove)
{
    public string Slot { get; set; } = endpoint.Slot;
    public string Address { get; set; } = endpoint.Address;
    public string BaudRate { get; set; } = endpoint.BaudRate.ToString(CultureInfo.InvariantCulture);
    public string TimeoutMilliseconds { get; set; } = endpoint.TimeoutMilliseconds.ToString(CultureInfo.InvariantCulture);
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> RemoveCommand
        => field ??= ReactiveCommand.Create(() => remove(this));

    internal StationSerialEndpoint ToEndpoint() => new(Slot?.Trim() ?? string.Empty, Address?.Trim() ?? string.Empty,
        int.TryParse(BaudRate, NumberStyles.None, CultureInfo.InvariantCulture, out var baud) ? baud : 0,
        int.TryParse(TimeoutMilliseconds, NumberStyles.None, CultureInfo.InvariantCulture, out var timeout) ? timeout : 0);
}

public partial class SettingsViewModel
{
    public ObservableCollection<StationSerialDraft> SerialEndpoints { get; } = [];
    public ObservableCollection<string> DiscoveredSerialPorts { get; } = [];
    public bool CanEditSerialEndpoints => _settingsStore.SettingsSchemaWarning is null
        && !_settingsStore.IsOverridden(nameof(AppSettings.SerialEndpoints)) && !IsBusy;
    public string? SelectedDiscoveredSerialPort { get; set; }

    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> DiscoverSerialPortsCommand
        => field ??= ReactiveCommand.Create(DiscoverSerialPorts);
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> AddSerialEndpointCommand
        => field ??= ReactiveCommand.Create(() =>
        {
            if (CanEditSerialEndpoints) AddSerialDraft(new(string.Empty, SelectedDiscoveredSerialPort ?? string.Empty));
        });

    private void DiscoverSerialPorts()
    {
        SelectedDiscoveredSerialPort = null;
        DiscoveredSerialPorts.Clear();
        try
        {
            foreach (var address in StationSerialDiscovery.Enumerate()) DiscoveredSerialPorts.Add(address);
            var missing = SerialEndpoints.Select(row => row.Address).Where(address => !string.IsNullOrWhiteSpace(address))
                .Distinct(StringComparer.Ordinal).Except(DiscoveredSerialPorts).ToArray();
            Status = missing.Length > 0
                ? $"Serial ports found: {DiscoveredSerialPorts.Count}. Configured but undetected: {string.Join(", ", missing)}."
                : $"Serial ports found: {DiscoveredSerialPorts.Count}. You can also enter an address manually.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Status = $"Serial discovery unavailable. Enter an address manually. {error.Message}";
        }
    }

    private void AddSerialDraft(StationSerialEndpoint endpoint)
        => SerialEndpoints.Add(new(endpoint, row =>
        {
            if (CanEditSerialEndpoints) _ = SerialEndpoints.Remove(row);
        }));
}
