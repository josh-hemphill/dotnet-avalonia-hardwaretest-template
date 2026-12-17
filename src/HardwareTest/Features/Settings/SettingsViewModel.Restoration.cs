using System.Collections.ObjectModel;
using System.Security.Cryptography;
using HardwareTest.Core.Hardware;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.Settings;

public partial class SettingsViewModel
{
    private readonly RestorationRecovery? _restorationRecovery;
    public ObservableCollection<RestorationNotice> Restorations { get; } = [];

    [Reactive] private bool _showRestoration;
    [Reactive] private bool _physicallyRestored;
    [Reactive] private bool _restorationBusy;
    [Reactive] private string _restorationStatus = string.Empty;
    [Reactive] private string _restorationPin = string.Empty;
    [Reactive] private string _restorationReason = string.Empty;

    public RestorationNotice? SelectedRestoration
    {
        get;
        set
        {
            if (field == value) return;
            ResetRestorationInputs();
            _ = this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanSignRestoration));
            this.RaisePropertyChanged(nameof(RestorationDetail));
            this.RaisePropertyChanged(nameof(RestorationKey));
            this.RaisePropertyChanged(nameof(ReasonPrompt));
        }
    }

    public bool CanSignRestoration => SelectedRestoration is { } notice && _restorationRecovery?.CanSign(notice) == true;
    public string ReasonPrompt => SelectedRestoration is { } notice && _restorationRecovery?.RequiresReason(notice) == false
        ? "Reason optional for this approved routine" : "Restoration reason required";

    public string RestorationDetail => SelectedRestoration is { } notice
        ? $"{notice.Instructions}\nAttempt {notice.AttemptId:D} · step {notice.StepId:D}\n"
            + (CanSignRestoration ? ReasonPrompt : "Configure an approved physical restoration badge to clear this action.")
        : "Select an outstanding action.";
    public string RestorationKey => SelectedRestoration is { } notice ? $"Policy key {RestorationRecovery.ActionKey(notice)}" : string.Empty;

    public ReactiveCommand<RxVoid, RxVoid> RefreshRestorationsCommand => field ??= ReactiveCommand.Create(RefreshRestorations);
    public ReactiveCommand<RxVoid, RxVoid> SignRestorationCommand => field ??= ReactiveCommand.CreateFromTask(SignRestorationAsync);

    internal void RefreshRestorations()
    {
        if (RestorationBusy || _restorationRecovery is null) return;
        ResetRestorationInputs();
        SelectedRestoration = null;
        Restorations.Clear();
        try
        {
            foreach (var notice in RestorationRecovery.ReadyForClearance(_settingsStore.AppSettings.DataDirectory))
                Restorations.Add(notice);
            SelectedRestoration = Restorations.FirstOrDefault();
            ShowRestoration = Restorations.Count > 0;
            RestorationStatus = ShowRestoration ? "New runs are blocked until all actions are cleared." : string.Empty;
        }
        catch (Exception error) when (RestorationFailure(error))
        {
            ShowRestoration = true;
            RestorationStatus = $"Cannot read the station checklist. {error.Message}";
        }
    }

    private async Task SignRestorationAsync()
    {
        if (RestorationBusy || SelectedRestoration is not { } notice || _restorationRecovery is null) return;
        var directory = _settingsStore.AppSettings.DataDirectory;
        var reason = RestorationReason;
        var pin = RestorationPin;
        var verified = PhysicallyRestored;
        RestorationBusy = true;
        RestorationPin = string.Empty;
        RestorationStatus = "Present an approved badge to sign this restoration.";
        try
        {
            await Task.Run(() => _restorationRecovery.ClearAsync(directory, notice, verified, reason, pin));
        }
        catch (Exception error) when (RestorationFailure(error))
        {
            RestorationStatus = error.Message;
            return;
        }
        finally
        {
            RestorationBusy = false;
            PhysicallyRestored = false;
        }

        RefreshRestorations();
        Status = $"Restoration recorded for {notice.ActionId}.";
    }

    private void ResetRestorationInputs()
    {
        PhysicallyRestored = false;
        RestorationReason = string.Empty;
        RestorationPin = string.Empty;
    }

    private static bool RestorationFailure(Exception error)
        => error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException
            or InvalidDataException or CryptographicException or OperationCanceledException or System.Text.Json.JsonException;
}
