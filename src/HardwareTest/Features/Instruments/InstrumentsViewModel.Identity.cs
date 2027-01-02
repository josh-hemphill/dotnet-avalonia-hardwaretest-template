using System.Threading;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.Instruments;

public partial class InstrumentsViewModel
{
    private static readonly TimeSpan IdnTimeout = TimeSpan.FromSeconds(5);

    public string IdentityAction => _inventory?.NativeRoute(
        SelectedVisa?.Resource ?? SelectedOpenTap?.Address ?? SelectedSlot?.EffectiveResource ?? string.Empty) is null
        ? "Query *IDN?" : "Query identity";

    private bool MatchesIdentity(StationIdnRecord record, ProgramCatalogEntry program, string address)
    {
        if (record.Resource != address || record.NativeRoute != _inventory?.NativeRoute(address)) return false;
        return record.NativeRoute is null || (record.NativePlanSha256 == program.PlanSha256
            && record.NativeSidecarSha256 == program.SidecarSha256
            && record.SimulationDigest == _inventory?.SimulationDigest(program.Id));
    }

    private string FindIdentity(SlotOverrideItemViewModel slot, IReadOnlyList<StationIdnRecord> identities)
    {
        if (slot.IsStationSerial || slot.Program is not { } program
            || slot.ConfigurationIssue.Length > 0 || slot.ConfigurationWarning.Length > 0)
        {
            return string.Empty;
        }
        var identity = identities.FirstOrDefault(record => string.Equals(record.PlanId, slot.PlanId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(record.SlotName, slot.SlotName, StringComparison.OrdinalIgnoreCase));
        return identity?.UseMockVisa == slot.UseMockVisa && MatchesIdentity(identity, program, slot.EffectiveResource)
            ? identity.IdnSummary : string.Empty;
    }

    // The slots keep their unsaved edits when settings are saved elsewhere, but not an identity
    // that was read through a route those settings no longer have.
    private void ForgetReroutedIdentities()
    {
        if (!SlotOverrides.Any(slot => slot.HasLastIdn)) return;
        StationSlotInventory? saved = null;
        try
        {
            saved = new(_settingsStore.AppSettings, _visaModeController?.EffectiveUseMockVisa ?? _settingsStore.AppSettings.UseMockVisa);
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException) { /* No route is known to be the same. */ }
        foreach (var slot in SlotOverrides.Where(slot => slot.HasLastIdn))
        {
            if (saved is null || saved.NativeRoute(slot.EffectiveResource) != _inventory?.NativeRoute(slot.EffectiveResource))
                slot.LastIdnSummary = string.Empty;
        }
    }

    private async Task QueryNativeIdentityAsync(StationSlotInventory inventory, NativeGpibEndpoint route)
    {
        const string manual = "Verify the model and asset label manually.";
        const string changed = "The selected slot, program or station connection changed. Refresh slots and query again.";
        var slot = SelectedSlot;
        bool Unambiguous()
        {
            return slot is not null && SlotOverrides.Contains(slot) && SlotsSharing(slot, route.Address).Length == 0;
        }

        if (slot?.EffectiveResource == route.Address && SlotsSharing(slot, route.Address) is { Length: > 0 } sharing)
        {
            Status = $"{slot.SlotName} shares {route.Address} with {string.Join(", ", sharing.Select(item => item.SlotName).Distinct())}. "
                + "Bind each slot to its own address to query it. " + manual;
            return;
        }

        if (_hostCatalog is not IOpenTapStationIdentity worker
            || slot?.Program is not { LoadKind: ProgramLoadKind.TapPlanFile, PlanSha256: { } hash } program
            || !Unambiguous() || slot.EffectiveResource != route.Address || slot.SupportsIdentityQuery != true)
        {
            Status = "Select one registered program slot with a supported native identity query. " + manual;
            return;
        }

        var target = new StationIdentityTarget(program.Id, program.Path, new(hash, program.SidecarSha256),
            slot.SlotName, slot.SavedOverride, slot.OverrideResource.Trim(), route, slot.UseMockVisa, inventory.SimulationDigest(program.Id));
        var version = slot.BindingVersion;
        var visa = SelectedVisa;
        var openTap = SelectedOpenTap;
        var session = _operatorSession;
        var sessionId = session?.SessionId;
        var fields = program.Requirements.SessionFields;
        bool MatchingSession()
        {
            return session is { CanRun: true } && session.ProgramId == program.Id
                && session.ProgramPath == program.Path && session.SessionId == sessionId
                && fields.SequenceEqual(session.Requirements.SessionFields);
        }

        // A script may require typed inputs even when its exchange needs no DUT identity.
        // Never borrow inputs from another program or infer a DUT serial from a station field.
        var useSession = !slot.UseMockVisa || fields.Any(field => field.Required) || (fields.Count > 0 && MatchingSession());
        var dut = useSession ? session?.ToDutIdentity() : new DutIdentity("");
        bool CurrentSession()
        {
            return !useSession || (MatchingSession() && session?.ToDutIdentity() == dut
                && (slot.UseMockVisa || (!string.IsNullOrWhiteSpace(dut?.Serial) && !string.IsNullOrWhiteSpace(dut.OperatorName))));
        }

        if (dut is null || !CurrentSession())
        {
            Status = slot.UseMockVisa
                ? "Select this program in Run and confirm the required program inputs first. " + manual
                : "Select this program in Run and confirm DUT serial, operator and required program inputs first. " + manual;
            return;
        }

        void RequireCurrent()
        {
            var settings = _settingsStore.AppSettings;
            if (!ReferenceEquals(inventory, _inventory) || !ReferenceEquals(SelectedSlot, slot) || !SlotOverrides.Contains(slot)
                || !ReferenceEquals(visa, SelectedVisa) || !ReferenceEquals(openTap, SelectedOpenTap)
                || slot.BindingVersion != version || slot.SupportsIdentityQuery != true || slot.EffectiveResource != route.Address
                || !Unambiguous() || !CurrentSession() || !settings.NativeGpibEndpoints.Contains(route)
                || (_visaModeController?.EffectiveUseMockVisa ?? settings.UseMockVisa) != slot.UseMockVisa)
            {
                throw new InvalidOperationException(changed);
            }
        }

        try
        {
            IsBusy = true;
            IsQueryingIdentity = true;
            Status = $"Querying {slot.SlotName} through its native driver…";
            RequireCurrent();
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            // The Worker client checks the program and its files again before it publishes.
            await worker.QueryStationIdentityAsync(target, dut,
                (reply, stop) => RunOnUiAsync(() => Record(reply, stop)), deadline.Token).ConfigureAwait(false);

            void Record(StationIdentityReply reply, CancellationToken stop)
            {
                RequireCurrent();
                // Covers the deadline and Stop, which can arrive while the files are read.
                stop.ThrowIfCancellationRequested();
                if (reply.Target != target) throw new InvalidOperationException(changed);
                var (_, _, _, _, summary) = VisaResourceParser.FormatIdn(reply.Identity);
                if (string.IsNullOrWhiteSpace(summary)) throw new InvalidOperationException("The instrument returned no identity.");
                var recorded = PersistIdn(slot, route.Address, reply.Identity, summary, target);
                Status = recorded ? $"Recorded {summary} for {slot.PlanDisplayName} / {slot.SlotName} at {route.Address}."
                    : $"Identity {summary} at {route.Address}. No station record was saved.";
                RefreshCommission();
            }
        }
        catch (OperationCanceledException)
        {
            await RunOnUiAsync(() => Status = $"Identity query stopped for {route.Address}. {manual}").ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await RunOnUiAsync(() => Status = $"Identity query unavailable. {error.Message} {manual}").ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() => { IsQueryingIdentity = false; IsBusy = false; }).ConfigureAwait(false);
        }
    }

    /// A physical query asserts the station's enable, so the shell Stop must reach it.
    [Reactive] private bool _isQueryingIdentity;

    public void StopIdentityQuery()
    {
        if (!IsQueryingIdentity || _hostCatalog is not IOpenTapStationIdentity worker) return;
        Status = "Stopping the identity query…";
        worker.StopStationIdentity();
    }

    // What an earlier refresh or save still has to forget knows only the addresses of that time,
    // and would also remove an identity recorded now for an edited one. A query waits for it, and
    // opens nothing if somebody chose another target meanwhile.
    private async Task<bool> IdentitiesForgottenAsync()
    {
        if (_forgetting.IsCompleted) return true;
        object?[] Target()
        {
            return [_inventory, SelectedVisa, SelectedOpenTap, SelectedSlot, SelectedSlot?.BindingVersion];
        }

        var target = Target();
        IsBusy = true;
        Status = "Updating the recorded identities before the query…";
        while (!_forgetting.IsCompleted)
            await _forgetting.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        IsBusy = false;
        // Discovery that a mode change asked for can start right away.
        if (!IsBusy && target.SequenceEqual(Target())) return true;
        Status = "The selection changed before the query began. Check it and query again.";
        return false;
    }

    private async Task QuerySelectedIdnAsync()
    {
        if (IsBusy || !await IdentitiesForgottenAsync()) return;
        var queriedVisa = SelectedVisa;
        var queriedOpenTap = SelectedOpenTap;
        var address = queriedVisa?.Resource ?? queriedOpenTap?.Address;
        var supports = queriedVisa?.SupportsMessageQuery ?? queriedOpenTap?.SupportsMessageQuery ?? false;
        if (string.IsNullOrWhiteSpace(address) && SelectedSlot is not null)
        {
            if (SelectedSlot.IsStationSerial)
            {
                Status = SelectedSlot.StationSerialHint;
                return;
            }
            address = SelectedSlot.EffectiveResource;
            supports = VisaResourceParser.Parse(address).SupportsMessageQuery;
        }

        if (string.IsNullOrWhiteSpace(address))
        {
            Status = "Select a VISA or OpenTAP resource, or a bound slot, to query.";
            return;
        }

        // An alias says nothing about its interface, so look at the device it stands for.
        var inventory = _inventory;
        var route = inventory?.NativeRoute(address);
        var target = inventory?.ResolveManagedQueryAddress(address);
        if (!supports && route is null && target is null)
        {
            Status = $"Skipping *IDN? for '{address}' (interface not typically message-based). Verify the model and asset label manually.";
            return;
        }

        // An explicitly selected matching slot identifies the diagnostic target.
        // Discovery alone must account for every matching declaration, rather
        // than depend on the display ordering of shared-address slots.
        var boundSlots = SlotsForIdentityQuery(address, route?.Address ?? target, out var queriedSlot);
        if (boundSlots.Any(slot => !string.IsNullOrWhiteSpace(slot.ConfigurationIssue)
            || !string.IsNullOrWhiteSpace(slot.ConfigurationWarning)))
        {
            Status = "Resolve device configuration and station commissioning for the matching plan slot(s) before querying identity: "
                + string.Join(", ", boundSlots.Where(slot => !string.IsNullOrWhiteSpace(slot.ConfigurationIssue)
                    || !string.IsNullOrWhiteSpace(slot.ConfigurationWarning)).Select(slot => slot.PlanId + "/" + slot.SlotName))
                + ". Verify the model and asset label manually.";
            return;
        }
        if (route is not null)
        {
            await QueryNativeIdentityAsync(inventory!, route).ConfigureAwait(false);
            return;
        }

        bool CurrentConnection()
        {
            return ReferenceEquals(_inventory, inventory)
                && inventory?.StillAllowsManagedQuery(address, _settingsStore.AppSettings,
                    _visaModeController?.EffectiveUseMockVisa ?? _settingsStore.AppSettings.UseMockVisa) == true;
        }
        if (target is null || boundSlots.Any(slot => slot.SupportsIdentityQuery == false) || !CurrentConnection())
        {
            Status = "Identity query is unavailable for this device on the station connection. Verify the model and asset label manually.";
            return;
        }

        IDisposable? lease = null;
        if (_bench is not null && !_bench.TryEnter(BenchOperation.IdQuery, out lease, out var busy))
        {
            Status = busy;
            return;
        }

        try
        {
            Status = $"Querying *IDN? on {address}…";
            using var cts = new CancellationTokenSource(IdnTimeout);
            try
            {
                await RunOnUiAsync(() => IsBusy = true).ConfigureAwait(false);
                await using var session = await _visaSessions.OpenAsync(target, cts.Token).ConfigureAwait(false);
                var raw = await session.QueryAsync("*IDN?", cts.Token).ConfigureAwait(false);
                var (_, _, _, _, summary) = VisaResourceParser.FormatIdn(raw);
                await RunOnUiAsync(() =>
                {
                    if (!CurrentConnection())
                    {
                        Status = "The station connection changed. Refresh slots and query again.";
                        return;
                    }
                    if (queriedVisa is not null)
                    {
                        queriedVisa.IdnRaw = raw;
                        queriedVisa.IdnSummary = summary;
                        queriedVisa.RaisePropertyChanged(nameof(DiscoveredResourceItem.HasIdn));
                    }
                    else if (queriedOpenTap is not null)
                    {
                        queriedOpenTap.IdnRaw = raw;
                        queriedOpenTap.IdnSummary = summary;
                        queriedOpenTap.RaisePropertyChanged(nameof(OpenTapDiscoveredResourceItem.HasIdn));
                    }

                    var recorded = PersistIdn(queriedSlot, target, raw, summary);
                    Status = string.IsNullOrWhiteSpace(summary)
                        ? $"*IDN? returned empty for {address}."
                        : recorded
                            ? $"IDN {address}: {summary}. Recorded for {queriedSlot!.PlanDisplayName} / {queriedSlot.SlotName}."
                            : $"IDN {address}: {summary}. Not recorded to a program slot; select its bound slot and query again.";
                    RefreshCommission();
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await RunOnUiAsync(() => Status = $"*IDN? timed out for {address}.").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await RunOnUiAsync(() => Status = $"*IDN? failed for {address}: {ex.Message}").ConfigureAwait(false);
            }
            finally
            {
                await RunOnUiAsync(() => IsBusy = false).ConfigureAwait(false);
            }
        }
        finally
        {
            lease?.Dispose();
        }
    }
}
