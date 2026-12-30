using HardwareTest.Core.Hardware;
using HardwareTest.UiThreading;
using ReactiveUI;
using ReactiveUI.Primitives;

namespace HardwareTest.Features.Instruments;

public partial class InstrumentsViewModel
{
    private bool _waitingForInventoryExit;
    private string[]? _displayedControllers;
    private int _programFocusVersion;

    public ReactiveCommand<RxVoid, RxVoid> CheckVisaRuntimeCommand { get; }
    internal Func<string[], VisaInventoryAttempt> CheckRuntime { get; init; } = VisaPreflightCommand.StartInventory;

    private bool IsCurrentInventory(string[] controllers)
    {
        var current = _settingsStore.AppSettings;
        return VisaRuntimeInventory.CheckMode(current, _visaModeController?.EffectiveUseMockVisa) is null
            && controllers.SequenceEqual(VisaRuntimeInventory.Controllers(current));
    }

    private static string InventoryChanged => VisaRuntimeResult.Unverified(
        "Station configuration changed. Refresh settings and retry.").Message;

    private void OnInventorySettingsSaved(object? sender, EventArgs args) => UiDispatch.Post(() =>
    {
        if (_displayedControllers is { } controllers && !IsCurrentInventory(controllers))
            Status = InventoryChanged;
        ForgetReroutedIdentities();
    }, UiScheduler);

    private async Task CheckVisaRuntimeAsync()
    {
        if (IsBusy) return;
        _operatorSession?.TouchActivity();
        if (_bench is null)
        {
            Status = VisaRuntimeResult.Unverified("Restart Operator to restore bench coordination.").Message;
            return;
        }
        if (!_bench.TryEnter(BenchOperation.VisaPreflight, out var lease, out var busy))
        {
            Status = busy;
            return;
        }

        using (lease)
        {
            var settings = _settingsStore.AppSettings;
            if (VisaRuntimeInventory.CheckMode(settings, _visaModeController?.EffectiveUseMockVisa) is { } refused)
            {
                Status = refused.Message;
                return;
            }

            var controllers = VisaRuntimeInventory.Controllers(settings);
            IsBusy = true;
            Status = "Checking the Windows x64 VISA runtime…";
            var focus = _programFocusVersion;
            try
            {
                var attempt = await Task.Run(() => CheckRuntime(controllers)).ConfigureAwait(false);
                if (attempt.PendingExit is { } pending)
                {
                    try
                    {
                        await RunOnUiAsync(() =>
                        {
                            _waitingForInventoryExit = true;
                            _ = this.RaiseAndSetIfChanged(ref _status, attempt.Result.Message, nameof(Status));
                        }).ConfigureAwait(false);
                    }
                    finally { await pending.ConfigureAwait(false); }

                    await RunOnUiAsync(() =>
                    {
                        _waitingForInventoryExit = false;
                        Status = VisaRuntimeResult.Unverified(
                            "Inventory helper has exited. Check the vendor runtime before retrying.").Message;
                    }).ConfigureAwait(false);
                    return;
                }

                await RunOnUiAsync(() =>
                {
                    // A Run link opened during the check has newer binding guidance.
                    if (focus != _programFocusVersion) return;
                    if (!IsCurrentInventory(controllers))
                    {
                        Status = InventoryChanged;
                        return;
                    }
                    _displayedControllers = controllers;
                    _ = this.RaiseAndSetIfChanged(ref _status, attempt.Result.Message, nameof(Status));
                }).ConfigureAwait(false);
            }
            finally { await RunOnUiAsync(() => IsBusy = false).ConfigureAwait(false); }
        }
    }
}
