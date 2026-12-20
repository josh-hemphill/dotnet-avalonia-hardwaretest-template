using HardwareTest.Core.Hardware;
using ReactiveUI;
using ReactiveUI.Primitives;

namespace HardwareTest.Features.Instruments;

public partial class InstrumentsViewModel
{
    public ReactiveCommand<RxVoid, RxVoid> CheckVisaRuntimeCommand { get; }
    internal Func<string[], VisaInventoryAttempt> CheckRuntime { get; init; } = VisaPreflightCommand.StartInventory;

    private async Task CheckVisaRuntimeAsync()
    {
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
            try
            {
                var attempt = await Task.Run(() => CheckRuntime(controllers)).ConfigureAwait(false);
                if (attempt.PendingExit is { } pending)
                {
                    try { await RunOnUiAsync(() => Status = attempt.Result.Message).ConfigureAwait(false); }
                    finally { await pending.ConfigureAwait(false); }

                    await RunOnUiAsync(() => Status = VisaRuntimeResult.Unverified(
                        "Inventory helper has exited. Check the vendor runtime before retrying.").Message).ConfigureAwait(false);
                    return;
                }

                await RunOnUiAsync(() =>
                {
                    var current = _settingsStore.AppSettings;
                    Status = VisaRuntimeInventory.CheckMode(current, _visaModeController?.EffectiveUseMockVisa) is not null
                        || !controllers.SequenceEqual(VisaRuntimeInventory.Controllers(current))
                        ? VisaRuntimeResult.Unverified("Station configuration changed. Refresh settings and retry.").Message
                        : attempt.Result.Message;
                }).ConfigureAwait(false);
            }
            finally { await RunOnUiAsync(() => IsBusy = false).ConfigureAwait(false); }
        }
    }
}
