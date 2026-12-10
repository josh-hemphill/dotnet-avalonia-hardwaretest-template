using System.Collections.ObjectModel;
using System.Security.Cryptography;
using HardwareTest.Core.Hardware;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.Settings;

public partial class SettingsViewModel
{
    private readonly SerialFenceRecovery? _serialRecovery;

    public ObservableCollection<StationSerialFence> SerialFences { get; } = [];
    public StationSerialFence? SelectedSerialFence
    {
        get;
        set
        {
            if (Equals(field, value)) return;
            _ = this.RaiseAndSetIfChanged(ref field, value);
            SerialPeerBoundaryConfirmed = false;
            this.RaisePropertyChanged(nameof(SerialFenceDetail));
            this.RaisePropertyChanged(nameof(CanAuthorizeSerialFenceRecovery));
        }
    }

    public string SerialFenceDetail => SelectedSerialFence switch
    {
        { Address: { } address, Generation: { } generation, StartedAt: { } started } =>
            $"{address} · generation {generation:D} · recorded {started.ToLocalTime():g}",
        { Marker: { } marker } => marker,
        _ => "Select a fence to inspect its generation.",
    };

    public bool CanAuthorizeSerialFenceRecovery => SelectedSerialFence is { State: StationSerialFenceState.Released }
        && _serialRecovery?.IsAuthorizedSetup == true;

    [Reactive] private bool _serialPeerBoundaryConfirmed;
    [Reactive] private bool _isSerialRecoveryBusy;
    [Reactive] private string _serialRecoveryReason = string.Empty;
    [Reactive] private string _serialRecoveryPin = string.Empty;
    [Reactive] private string _serialRecoveryStatus = "Refresh to inspect station serial fences.";

    public ReactiveCommand<RxVoid, RxVoid> RefreshSerialFencesCommand => field ??= ReactiveCommand.Create(RefreshSerialFences);
    public ReactiveCommand<RxVoid, RxVoid> ClearSerialFenceCommand => field ??= ReactiveCommand.CreateFromTask(ClearSerialFenceAsync);

    private string SerialFenceDirectory => _settingsStore.AppSettings.DataDirectory;

    private void RefreshSerialFences()
    {
        try
        {
            var fences = StationSerialClaim.Inspect(SerialFenceDirectory);
            var selected = SelectedSerialFence;
            SerialFences.Clear();
            foreach (var fence in fences) SerialFences.Add(fence);
            SelectedSerialFence = fences.FirstOrDefault(fence => fence == selected);
            this.RaisePropertyChanged(nameof(CanAuthorizeSerialFenceRecovery));
            SerialRecoveryStatus = fences.Count == 0 ? "No serial fences found." : $"{fences.Count} serial fence(s).";
            if (fences.Count != 0 && _serialRecovery?.IsAuthorizedSetup != true)
                SerialRecoveryStatus += " Clearing requires an approved physical supervisor certificate.";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            SerialFences.Clear();
            SelectedSerialFence = null;
            SerialRecoveryStatus = error.Message;
        }
    }

    private async Task ClearSerialFenceAsync()
    {
        if (IsSerialRecoveryBusy) return;
        if (_serialRecovery?.IsAuthorizedSetup != true)
        {
            SerialRecoveryStatus = "Configure an approved physical supervisor certificate to clear a serial fence.";
            return;
        }
        if (SelectedSerialFence is not { State: StationSerialFenceState.Released } fence || !SerialPeerBoundaryConfirmed)
        {
            SerialRecoveryStatus = "Select a released fence and confirm that the station procedure restored the serial peer boundary.";
            return;
        }

        IsSerialRecoveryBusy = true;
        var pin = SerialRecoveryPin;
        var reason = SerialRecoveryReason;
        var directory = SerialFenceDirectory;
        SerialRecoveryPin = string.Empty;
        SerialRecoveryStatus = "Present an approved supervisor badge to sign the recovery.";
        try
        {
            await Task.Run(() => _serialRecovery.ClearAsync(directory, fence, reason, pin));
            SerialRecoveryReason = string.Empty;
            RefreshSerialFences();
            SerialRecoveryStatus = $"Cleared {fence.Address}. Restart Operator before using the port.";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or CryptographicException or OperationCanceledException)
        {
            SerialRecoveryStatus = error.Message;
        }
        finally
        {
            SerialPeerBoundaryConfirmed = false;
            IsSerialRecoveryBusy = false;
        }
    }
}
