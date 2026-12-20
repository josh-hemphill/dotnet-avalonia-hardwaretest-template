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
    public string? IoTimeoutMilliseconds { get; set; } = endpoint.IoTimeoutMilliseconds?.ToString(CultureInfo.InvariantCulture);
    public string? SweepTimeoutMilliseconds { get; set; } = endpoint.SweepTimeoutMilliseconds?.ToString(CultureInfo.InvariantCulture);
    public bool? UngatedZeroSpanNormalModeConfirmed { get; set; } = endpoint.UngatedZeroSpanNormalModeConfirmed;
    public bool InterfaceClearCommissioned { get; } = endpoint.EnableInterfaceClearOnSafetyStop;
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> RemoveCommand
        => field ??= ReactiveCommand.Create(() => remove(this));

    internal NativeGpibEndpoint ToEndpoint() => new(InterfaceClearCommissioned ? endpoint.Address : Address?.Trim() ?? string.Empty,
        AppendLineFeed, RequireTrailingLineFeed,
        int.TryParse(MaxMessageBytes, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) ? bytes : 0,
        DriverId?.Trim() ?? string.Empty, Channels?.Trim() ?? string.Empty, Outputs?.Trim() ?? string.Empty,
        Commissioning?.Trim() ?? string.Empty,
        OptionalTimeout(SweepTimeoutMilliseconds), UngatedZeroSpanNormalModeConfirmed, endpoint.Preset,
        IoTimeoutMilliseconds: OptionalTimeout(IoTimeoutMilliseconds))
    { EnableInterfaceClearOnSafetyStop = InterfaceClearCommissioned };

    // Keep malformed input distinguishable from a blank field for endpoint validation.
    private static int? OptionalTimeout(string? value) => string.IsNullOrWhiteSpace(value) ? null
        : int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var timeout) ? timeout : 0;
}

public partial class SettingsViewModel
{
    public string NativeGpibPresetAddress { get; set; } = string.Empty;

    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> StageHp3585PresetCommand
        => field ??= ReactiveCommand.Create(StageHp3585Preset);

    private void StageHp3585Preset()
    {
        if (!CanEditNativeGpibEndpoints) return;
        var preset = new NativeGpibEndpoint(NativeGpibPresetAddress?.Trim() ?? string.Empty,
            MaxMessageBytes: 65_536, DriverId: "keysight.hp3585b", Preset: "hp3585b-v1");
        try
        {
            OpenTap.Host.OpenTapHostCatalog.ValidateNativeGpibEndpoints(
                NativeGpibEndpoints.Select(row => row.ToEndpoint()).Append(preset));
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException)
        {
            Status = error.Message;
            return;
        }

        AddNativeGpibDraft(preset);
        Status = $"Staged HP 3585B at {preset.Address}. Review the new row, then save and restart to apply. Commissioning is required before use.";
    }

    public ObservableCollection<NativeGpibEndpointDraft> NativeGpibEndpoints { get; } = [];

    public bool HasApprovedNativeGpibSimulation => _settingsStore.AppSettings.NativeGpibSimulation is not null;

    public bool CanEditNativeGpibEndpoints => _settingsStore.SettingsSchemaWarning is null
        && !HasApprovedNativeGpibSimulation && !_settingsStore.IsOverridden(nameof(AppSettings.NativeGpibEndpoints)) && !IsBusy;

    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> AddNativeGpibEndpointCommand
        => field ??= ReactiveCommand.Create(() =>
        {
            if (CanEditNativeGpibEndpoints) AddNativeGpibDraft(new(string.Empty));
        });

    private void AddNativeGpibDraft(NativeGpibEndpoint endpoint)
        => NativeGpibEndpoints.Add(new(endpoint, row =>
        {
            if (CanEditNativeGpibEndpoints) _ = NativeGpibEndpoints.Remove(row);
        }));
}
