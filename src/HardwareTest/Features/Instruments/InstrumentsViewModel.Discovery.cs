namespace HardwareTest.Features.Instruments;

public partial class InstrumentsViewModel
{
    private void OnVisaModeApplied(object? sender, EventArgs e)
    {
        DiscoveredVisa.Clear();
        DiscoveredOpenTap.Clear();
        _ = RefreshVisaDiscoverAsync();
        _ = RefreshSlotsAsync();
    }

    private async Task RefreshVisaDiscoverAsync()
    {
        _operatorSession?.TouchActivity();
        await RunOnUiAsync(() =>
        {
            IsBusy = true;
            DiscoveredVisa.Clear();
        }).ConfigureAwait(false);
        try
        {
            var found = await _discovery.FindAsync().ConfigureAwait(false);
            await RunOnUiAsync(() =>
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
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await RunOnUiAsync(() =>
            {
                HasDiscoveredVisa = false;
                Status = $"VISA discovery failed: {ex.Message}";
            }).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    private async Task RefreshOpenTapDiscoverAsync()
    {
        IsBusy = true;
        DiscoveredOpenTap.Clear();
        try
        {
            var found = _hostCatalog.ListDiscoveredDeviceAddresses();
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
        }
        catch (Exception ex)
        {
            HasDiscoveredOpenTap = false;
            Status = $"OpenTAP discovery failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }

        await Task.CompletedTask;
    }
}
