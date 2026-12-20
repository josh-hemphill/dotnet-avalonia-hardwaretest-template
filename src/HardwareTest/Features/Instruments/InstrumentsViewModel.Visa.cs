using HardwareTest.Core.Hardware;
using ReactiveUI;
using ReactiveUI.Primitives;

namespace HardwareTest.Features.Instruments;

public partial class InstrumentsViewModel
{
    public ReactiveCommand<RxVoid, RxVoid> CheckVisaRuntimeCommand { get; }
    internal Func<string[], VisaRuntimeResult> CheckRuntime { get; init; } = VisaPreflightCommand.RunIsolated;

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
                var result = await Task.Run(() => CheckRuntime(controllers)).ConfigureAwait(false);
                await RunOnUiAsync(() =>
                {
                    var current = _settingsStore.AppSettings;
                    Status = VisaRuntimeInventory.CheckMode(current, _visaModeController?.EffectiveUseMockVisa) is not null
                        || !controllers.SequenceEqual(VisaRuntimeInventory.Controllers(current))
                        ? VisaRuntimeResult.Unverified("Station configuration changed. Refresh settings and retry.").Message
                        : result.Message;
                }).ConfigureAwait(false);
            }
            finally { await RunOnUiAsync(() => IsBusy = false).ConfigureAwait(false); }
        }
    }
}
