using HardwareTest.Core.Hardware;
using HardwareTest.OpenTap.Host;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.Instruments;

/// Program filter, Run deep-link focus, and the Discover → Bind → *IDN? → Save stepper.
public partial class InstrumentsViewModel
{
    [Reactive] private string _commissionTitle = "Commission this program";
    [Reactive] private string _commissionHint = "Discover resources, bind unbound slots, query *IDN?, then Save.";
    [Reactive] private string _readinessSummary = string.Empty;
    [Reactive] private bool _showCommissionStrip = true;
    [Reactive] private int _commissionStepIndex;
    private bool _hasBuiltPlanFilters;

    /// Applies a Run-board deep link (plan + first blocking slot).
    public void FocusProgram(string planId, string? slotName = null)
    {
        _programFocusVersion++;
        var programSlots = SlotOverrides.Where(slot =>
            string.Equals(slot.PlanId, planId, StringComparison.OrdinalIgnoreCase)).ToList();
        PlanFilter = programSlots.Count == 0 ? AllPlanFilter : PlanFilterLabel(programSlots[0]);
        ApplyPlanFilter();
        SelectedSlot = string.IsNullOrWhiteSpace(slotName)
            ? programSlots.FirstOrDefault()
            : programSlots.FirstOrDefault(slot => string.Equals(slot.SlotName, slotName, StringComparison.OrdinalIgnoreCase));
        Status = programSlots.Count == 0
            ? $"Program {planId} was not found. Refresh slots or choose another program; no binding target is selected."
            : SelectedSlot is null
                ? $"Slot {slotName} was not found in program {planId}. Refresh slots or choose a slot in this program; no binding target is selected."
                : string.IsNullOrWhiteSpace(slotName)
                ? $"Commission program {planId}."
                : $"Bind slot {slotName} for {planId}.";
        RefreshCommission();
    }

    private string PlanFilterLabel(SlotOverrideItemViewModel slot)
        => SlotOverrides.Any(other =>
            !string.Equals(other.PlanId, slot.PlanId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(other.PlanDisplayName, slot.PlanDisplayName, StringComparison.OrdinalIgnoreCase))
                ? $"{slot.PlanDisplayName} (Plan ID: {slot.PlanId})"
                : slot.PlanDisplayName;

    private void RebuildPlanFilters()
    {
        var currentFilter = PlanFilter;
        var names = SlotOverrides
            .DistinctBy(s => s.PlanId, StringComparer.OrdinalIgnoreCase)
            .Select(PlanFilterLabel)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        PlanFilterOptions.Clear();
        PlanFilterOptions.Add(AllPlanFilter);
        foreach (var name in names)
        {
            PlanFilterOptions.Add(name);
        }

        // A refresh repairs the program being commissioned, even when the Run
        // session is still associated with a different program.
        var preserveFilter = _hasBuiltPlanFilters && PlanFilterOptions.Contains(currentFilter);
        _hasBuiltPlanFilters = true;
        if (preserveFilter)
        {
            PlanFilter = currentFilter;
            return;
        }

        var sessionPlan = _operatorSession?.ProgramId;
        if (!string.IsNullOrWhiteSpace(sessionPlan))
        {
            var preferred = SlotOverrides.FirstOrDefault(s =>
                string.Equals(s.PlanId, sessionPlan, StringComparison.OrdinalIgnoreCase));
            if (preferred is not null)
            {
                PlanFilter = PlanFilterLabel(preferred);
                return;
            }
        }

        if (!PlanFilterOptions.Contains(PlanFilter))
        {
            PlanFilter = names.Count == 1 ? names[0] : AllPlanFilter;
        }
    }

    private void ApplyPlanFilter()
    {
        VisibleSlots.Clear();
        foreach (var slot in SlotOverrides.Where(s =>
            string.Equals(PlanFilter, AllPlanFilter, StringComparison.Ordinal)
            || string.Equals(PlanFilterLabel(s), PlanFilter, StringComparison.OrdinalIgnoreCase)))
        {
            VisibleSlots.Add(slot);
        }

        if (SelectedSlot is not null && !VisibleSlots.Contains(SelectedSlot))
        {
            SelectedSlot = VisibleSlots.FirstOrDefault();
        }

        RefreshCommission();
    }

    private bool PersistIdn(SlotOverrideItemViewModel? slot, string resource, string raw, string summary, StationIdentityTarget? target = null)
    {
        // A shared address is not a plan/slot identity. Only stamp the target captured
        // when the query started, and only while that exact binding still exists.
        if (_idnStore is null || slot is null || string.IsNullOrWhiteSpace(summary)
            || !SlotOverrides.Contains(slot)
            || !string.Equals(slot.EffectiveResource, resource, StringComparison.Ordinal))
        {
            return false;
        }

        _idnStore.Upsert(new StationIdnRecord
        {
            PlanId = slot.PlanId,
            SlotName = slot.SlotName,
            Resource = resource,
            UseMockVisa = slot.UseMockVisa,
            NativeRoute = target?.Route,
            NativePlanSha256 = target?.Artifacts.PlanSha256,
            NativeSidecarSha256 = target?.Artifacts.ProgramSidecarSha256,
            SimulationDigest = target?.SimulationDigest,
            IdnRaw = raw,
            IdnSummary = summary,
            QueriedAt = DateTimeOffset.UtcNow,
        });
        slot.LastIdnSummary = summary;
        return true;
    }

    /// Tells which identities belong to another address than their slot has now. Such a slot must
    /// be queried again, even when a later change restores the first address: the instrument there
    /// may differ. Call this on the window thread, after a save or a refresh.
    private Func<StationIdnRecord, bool> FindRebound()
    {
        var bindings = SlotOverrides.ToLookup(slot => (slot.PlanId.ToUpperInvariant(), slot.SlotName.ToUpperInvariant()), slot => slot.EffectiveResource);
        return record =>
        {
            var bound = bindings[(record.PlanId.ToUpperInvariant(), record.SlotName.ToUpperInvariant())];
            // A program that failed to load says nothing about its bindings. The time of the record
            // does not count, because the station clock may have been set back since.
            return bound.Any() && !bound.Contains(record.Resource, StringComparer.Ordinal);
        };
    }

    private Task _forgetting = Task.CompletedTask;

    // The store waits when another program holds its file, so this must not run on the window
    // thread. A later refresh or save also waits for what an earlier one still has to forget.
    private Task<bool> ForgetIdentitiesAsync(Func<StationIdnRecord, bool> outdated)
    {
        var forgotten = ForgetIdentitiesAsync(outdated, _forgetting);
        _forgetting = forgotten;
        return forgotten;
    }

    /// Tells whether the file could be updated.
    private async Task<bool> ForgetIdentitiesAsync(Func<StationIdnRecord, bool> outdated, Task earlier)
    {
        await earlier.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (_idnStore is null) return true;
        var failure = await Task.Run(() =>
        {
            try { _idnStore.Forget(outdated); return null; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return error.Message; }
        }).ConfigureAwait(false);
        if (failure is null) return true;
        await RunOnUiAsync(() => Status += $" Recorded instrument identities could not be updated ({failure}). Query the instruments again.")
            .ConfigureAwait(false);
        return false;
    }

    private SlotOverrideItemViewModel[] SlotsSharing(SlotOverrideItemViewModel slot, string address)
    {
        var matches = SlotOverrides.Where(item => string.Equals(item.PlanId, slot.PlanId, StringComparison.OrdinalIgnoreCase)
            && (string.Equals(item.SlotName, slot.SlotName, StringComparison.OrdinalIgnoreCase)
                || item.EffectiveResource == address)).ToList();
        _ = matches.Remove(slot);
        return [.. matches];
    }

    private IReadOnlyList<SlotOverrideItemViewModel> SlotsForIdentityQuery(
        string address, string? target, out SlotOverrideItemViewModel? queriedSlot)
    {
        queriedSlot = SelectedSlot is { } selected && selected.EffectiveResource == target ? selected : null;
        if (queriedSlot is not null) return [queriedSlot];

        // Binding validation may fail before the saved alias or GPIB spelling
        // is resolved. Match that address separately without opening it.
        // The program filter changes the display, not the discovered resource.
        return SlotOverrides.Where(slot => string.Equals(slot.EffectiveResource, address, StringComparison.OrdinalIgnoreCase)
            || string.Equals(slot.EffectiveResource, target, StringComparison.OrdinalIgnoreCase)
            || (target is not null && slot.ConfigurationIssue.Length > 0
                && _inventory?.ResolveManagedQueryAddress(slot.EffectiveResource) == target)).ToArray();
    }

    private void RefreshCommission()
    {
        this.RaisePropertyChanged(nameof(ShowDiscoverEmpty));
        var snapshots = VisibleSlots.Select(s => new StationSlotSnapshot
        {
            SlotName = s.SlotName,
            PlanId = s.PlanId,
            RoleHint = s.RoleHint,
            TypeName = s.TypeName,
            ConfigurationIssue = s.ConfigurationIssue,
            ConfigurationWarning = s.ConfigurationWarning,
            EffectiveResource = s.EffectiveResource,
        }).ToList();
        var useMock = _visaModeController?.EffectiveUseMockVisa ?? _settingsStore.AppSettings.UseMockVisa;
        var report = StationReadinessEvaluator.Evaluate(snapshots, useMock);
        ReadinessSummary = report.OperatorSummary;

        var configuration = VisibleSlots.FirstOrDefault(slot => !string.IsNullOrWhiteSpace(slot.ConfigurationIssue));
        if (configuration is not null)
        {
            CommissionStepIndex = 1; CommissionTitle = "Review device configuration";
            CommissionHint = configuration.SlotName + ": " + configuration.ConfigurationIssue
                + (configuration.IsStationSerial ? string.Empty : " Correct the saved binding in Authoring, then refresh plan slots.");
            ShowCommissionStrip = true; return;
        }
        var pending = VisibleSlots.FirstOrDefault(slot => slot.Readiness.Kind == StationSlotReadinessKind.PendingStationConfiguration);
        var needsBinding = VisibleSlots.FirstOrDefault(slot => slot.Readiness.Kind == StationSlotReadinessKind.Unbound)
            ?? VisibleSlots.FirstOrDefault(slot => slot.Readiness.Kind == StationSlotReadinessKind.DemoOnly);
        if (pending is not null && needsBinding is null)
        {
            CommissionStepIndex = 1;
            CommissionTitle = "Station commissioning pending";
            CommissionHint = pending.SlotName + ": " + pending.ConfigurationWarning
                + " Review the station inventory and address binding. This saved plan awaits station composition; Run validates the effective bindings for its selected steps."
                + (BindingsReadOnly ? " " + BindingOwnershipHint : " Save any address changes.");
            ShowCommissionStrip = true;
            return;
        }
        bool AllowsQuery(SlotOverrideItemViewModel slot)
        {
            return slot.SupportsIdentityQuery != false
                && (_inventory?.AllowsManagedQuery(slot.EffectiveResource) == true
                    || (_hostCatalog is IOpenTapStationIdentity && slot.SupportsIdentityQuery == true
                        && _inventory?.NativeRoute(slot.EffectiveResource) is { } route && SlotsSharing(slot, route.Address).Length == 0));
        }
        // A script answers only the exchanges it contains, so its identity is optional.
        bool NeedsQuery(SlotOverrideItemViewModel slot)
        {
            return !slot.HasLastIdn && AllowsQuery(slot)
                && (!slot.UseMockVisa || _inventory?.NativeRoute(slot.EffectiveResource) is null);
        }
        const string manual = "Identity query is unavailable over the station connection for some devices. Verify their model and asset labels using the device procedure.";
        if (BindingsReadOnly)
        {
            CommissionStepIndex = report.CanRun ? 3 : 1;
            CommissionTitle = report.CanRun ? "Deployment bindings" : "Deployment bindings need attention";
            CommissionHint = report.CanRun
                ? VisibleSlots.Any(slot => !AllowsQuery(slot)) ? manual
                    : "Inspect the configured slots or query their identities. Go to Run when ready."
                : report.OperatorSummary + " " + BindingOwnershipHint;
            ShowCommissionStrip = true;
            return;
        }
        if (!HasDiscoveredVisa && !HasDiscoveredOpenTap && VisibleSlots.Any(slot => slot.Readiness.Kind == StationSlotReadinessKind.Unbound))
        {
            CommissionStepIndex = 0;
            CommissionTitle = "1 · Discover";
            CommissionHint = "Discover VISA (or OpenTAP) so you can bind plan slots.";
            ShowCommissionStrip = true;
            return;
        }

        var unbound = needsBinding;
        if (unbound is not null)
        {
            CommissionStepIndex = 1;
            CommissionTitle = "2 · Bind slot";
            CommissionHint = unbound.Readiness.Kind == StationSlotReadinessKind.DemoOnly
                ? $"{unbound.SlotName}: Use mock VISA is off. Select a real resource, then Apply selected resource."
                : $"{unbound.SlotName}: select a resource, then Apply selected resource.";
            ShowCommissionStrip = true;
            return;
        }

        var needsIdn = VisibleSlots.FirstOrDefault(NeedsQuery);
        if (needsIdn is not null)
        {
            CommissionStepIndex = 2;
            if (_inventory?.NativeRoute(needsIdn.EffectiveResource) is not null)
            {
                CommissionTitle = "3 · Query identity";
                CommissionHint = $"Select {needsIdn.SlotName} and query identity through its registered driver. Rebinding requires a new query.";
                ShowCommissionStrip = true;
                return;
            }
            CommissionTitle = "3 · Query *IDN?";
            CommissionHint = $"{needsIdn.SlotName} is bound — Query *IDN? to record identity for this address. Rebinding requires a new query.";
            ShowCommissionStrip = true;
            return;
        }

        CommissionStepIndex = 3;
        CommissionTitle = report.CanRun ? "4 · Save & ready" : "4 · Save overrides";
        CommissionHint = report.CanRun
            ? VisibleSlots.Any(slot => !AllowsQuery(slot))
                ? manual + " Then save overrides."
                : "Slots are ready. Save overrides if you changed any, then Go to Run."
            : report.OperatorSummary;
        ShowCommissionStrip = true;
    }
}
