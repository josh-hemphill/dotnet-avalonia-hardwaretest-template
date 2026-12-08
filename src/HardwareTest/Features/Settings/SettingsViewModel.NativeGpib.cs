using System.Collections.ObjectModel;
using System.Globalization;
using HardwareTest.Core.Settings;
using ReactiveUI;

namespace HardwareTest.Features.Settings;

public sealed class NativeGpibEndpointDraft(NativeGpibEndpoint endpoint, Action<NativeGpibEndpointDraft> remove)
{
    public string Address { get; set; } = endpoint.Address;
    public bool AppendLineFeed { get; set; } = endpoint.AppendLineFeed;
    public bool RequireTrailingLineFeed { get; set; } = endpoint.RequireTrailingLineFeed;
    public string MaxMessageBytes { get; set; } = endpoint.MaxMessageBytes.ToString(CultureInfo.InvariantCulture);
    public string DriverId { get; set; } = endpoint.DriverId;
    public string Channels { get; set; } = endpoint.Channels;
    public string Outputs { get; set; } = endpoint.Outputs;
    public string Commissioning { get; set; } = endpoint.Commissioning;
    public string? SweepTimeoutMilliseconds { get; set; } = endpoint.SweepTimeoutMilliseconds?.ToString(CultureInfo.InvariantCulture);
    public bool? UngatedZeroSpanNormalModeConfirmed { get; set; } = endpoint.UngatedZeroSpanNormalModeConfirmed;
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> RemoveCommand
        => field ??= ReactiveCommand.Create(() => remove(this));

    internal NativeGpibEndpoint ToEndpoint() => new(Address?.Trim() ?? string.Empty, AppendLineFeed, RequireTrailingLineFeed,
        int.TryParse(MaxMessageBytes, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) ? bytes : 0,
        DriverId?.Trim() ?? string.Empty, Channels?.Trim() ?? string.Empty, Outputs?.Trim() ?? string.Empty,
        Commissioning?.Trim() ?? string.Empty,
        string.IsNullOrWhiteSpace(SweepTimeoutMilliseconds) ? null
            : int.TryParse(SweepTimeoutMilliseconds, NumberStyles.None, CultureInfo.InvariantCulture, out var sweep) ? sweep : 0,
        UngatedZeroSpanNormalModeConfirmed);
}

public partial class SettingsViewModel
{
    public ObservableCollection<NativeGpibEndpointDraft> NativeGpibEndpoints { get; } = [];

    public bool CanEditNativeGpibEndpoints => _settingsStore.SettingsSchemaWarning is null
        && !_settingsStore.IsOverridden(nameof(AppSettings.NativeGpibEndpoints)) && !IsBusy;

    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> AddNativeGpibEndpointCommand
        => field ??= ReactiveCommand.Create(() => AddNativeGpibDraft(new(string.Empty)));

    private void AddNativeGpibDraft(NativeGpibEndpoint endpoint)
        => NativeGpibEndpoints.Add(new(endpoint, row => _ = NativeGpibEndpoints.Remove(row)));
}
