namespace HardwareTest.Features.Instruments;

public partial class InstrumentsViewModel
{
    // The VISA mode changed while another command was busy, so its resources are out of date.
    private bool _rediscoverVisa;
    private int _visaModeVersion;

    private void OnVisaModeApplied(object? sender, EventArgs e)
    {
        _visaModeVersion++;
        SelectedVisa = null;
        SelectedOpenTap = null;
        DiscoveredVisa.Clear();
        DiscoveredOpenTap.Clear();
        HasDiscoveredVisa = HasDiscoveredOpenTap = false;
        _ = RefreshVisaDiscoverAsync(modeChanged: true);
        _ = RefreshSlotsAsync();
    }

    private Task RefreshVisaDiscoverAsync() => RefreshVisaDiscoverAsync(modeChanged: false);

    private Task RefreshVisaDiscoverAsync(bool modeChanged)
    {
        _operatorSession?.TouchActivity();
        return DiscoverAsync(DiscoveredVisa.Clear, async () =>
        {
            var found = await _discovery.FindAsync().ConfigureAwait(false);
            return () =>
            {
                foreach (var item in found)
                {
                    DiscoveredVisa.Add(new DiscoveredResourceItem
                    {
                        Resource = item.Resource,
                        Description = item.Description,
                        Interface = item.Interface,
                        Detail = item.Detail,
                        LooksLikeAlias = item.LooksLikeAlias,
                        SupportsMessageQuery = item.SupportsMessageQuery,
                    });
                }

                HasDiscoveredVisa = found.Count > 0;
                Status = found.Count == 0
                    ? "No VISA resources found (enable mock VISA or install a vendor runtime)."
                    : $"Found {found.Count} VISA resource(s).";
            };
        }, error =>
        {
            HasDiscoveredVisa = false;
            Status = $"VISA discovery failed: {error.Message}";
        }, busy: () => _rediscoverVisa |= modeChanged);
    }

    // Listing asks the Worker, which can take seconds to start.
    private Task RefreshOpenTapDiscoverAsync() => DiscoverAsync(DiscoveredOpenTap.Clear, async () =>
    {
        var found = await Task.Run(_hostCatalog.ListDiscoveredDeviceAddresses).ConfigureAwait(false);
        return () =>
        {
            foreach (var item in found)
            {
                DiscoveredOpenTap.Add(new OpenTapDiscoveredResourceItem
                {
                    Address = item.Address,
                    Source = item.Source,
                    Kind = item.Kind,
                    Interface = item.Interface,
                    Detail = item.Detail,
                    LooksLikeAlias = item.LooksLikeAlias,
                    SupportsMessageQuery = item.SupportsMessageQuery,
                });
            }

            HasDiscoveredOpenTap = found.Count > 0;
            Status = found.Count == 0
                ? "No OpenTAP device addresses found (IDeviceDiscovery / VisaAddress)."
                : $"Found {found.Count} OpenTAP device address(es).";
        };
    }, error =>
    {
        HasDiscoveredOpenTap = false;
        Status = $"OpenTAP discovery failed: {error.Message}";
    });

    // A check, query or save that is already running owns IsBusy until it ends.
    private async Task DiscoverAsync(Action clear, Func<Task<Action>> find, Action<Exception> failed, Action? busy = null)
    {
        var started = false;
        var mode = 0;
        await RunOnUiAsync(() =>
        {
            if (IsBusy)
            {
                busy?.Invoke();
                return;
            }
            started = IsBusy = true;
            mode = _visaModeVersion;
            clear();
        }).ConfigureAwait(false);
        if (!started) return;
        Action show;
        try { show = await find().ConfigureAwait(false); }
        catch (Exception error) { show = () => failed(error); }
        await RunOnUiAsync(() =>
        {
            // A search that began under another VISA mode found that mode's resources.
            try { if (mode == _visaModeVersion) show(); }
            finally { IsBusy = false; }
        }).ConfigureAwait(false);
    }
}
