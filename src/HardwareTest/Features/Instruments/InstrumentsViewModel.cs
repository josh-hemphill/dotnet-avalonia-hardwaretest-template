using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Threading.Tasks;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.UiThreading;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.Instruments;

public partial class InstrumentsViewModel : ReactiveObject
{

    private readonly ISettingsStore _settingsStore;
    private readonly IVisaResourceDiscovery _discovery;
    private readonly IOpenTapHostCatalog _hostCatalog;
    private readonly IVisaSessionFactory _visaSessions;
    private readonly OperatorSession? _operatorSession;
    private readonly IVisaModeController? _visaModeController;
    private readonly IBenchOperationCoordinator? _bench;
    private readonly IStationIdnStore? _idnStore;
    private readonly object _slotsGate = new();
    private readonly HashSet<SlotOverrideItemViewModel> _observedSlots = [];
    private bool _suppressSelectionSync;
    private StationSlotInventory? _inventory;

    public const string AllPlanFilter = "All programs";

    public InstrumentsViewModel(
        ISettingsStore settingsStore,
        IVisaResourceDiscovery discovery,
        IOpenTapHostCatalog hostCatalog,
        IVisaSessionFactory visaSessions,
        OperatorSession? operatorSession = null,
        IVisaModeController? visaModeController = null,
        IBenchOperationCoordinator? bench = null,
        IStationIdnStore? idnStore = null)
    {
        _settingsStore = settingsStore;
        _discovery = discovery;
        _hostCatalog = hostCatalog;
        _visaSessions = visaSessions;
        _operatorSession = operatorSession;
        _visaModeController = visaModeController;
        _bench = bench;
        _idnStore = idnStore;
        DiscoveredVisa = [];
        DiscoveredOpenTap = [];
        SlotOverrides = [];
        SlotOverrides.CollectionChanged += (_, _) => SyncSlotSubscriptions();
        VisibleSlots = [];
        PlanFilterOptions = [AllPlanFilter];
        PlanFilter = AllPlanFilter;
        Status = "Discover VISA or OpenTAP resources, then set per-plan OpenTAP slot overrides.";

        visaModeController?.ModeApplied += OnVisaModeApplied;
        settingsStore.AppSettingsSaved += OnInventorySettingsSaved;

        CheckVisaRuntimeCommand = ReactiveCommand.CreateFromTask(CheckVisaRuntimeAsync);
        RefreshVisaDiscoverCommand = ReactiveCommand.CreateFromTask(RefreshVisaDiscoverAsync);
        RefreshOpenTapDiscoverCommand = ReactiveCommand.CreateFromTask(RefreshOpenTapDiscoverAsync);
        RefreshSlotsCommand = ReactiveCommand.CreateFromTask(RefreshSlotsAsync);
        ApplySelectedResourceCommand = ReactiveCommand.Create(ApplySelectedResource);
        ClearOverrideCommand = ReactiveCommand.Create(ClearOverride);
        QuerySelectedIdnCommand = ReactiveCommand.CreateFromTask(QuerySelectedIdnAsync);
        SaveCommand = ReactiveCommand.CreateFromTask(() => SaveAsync(SaveAction.Edit));
        ResolveDuplicateCommand = ReactiveCommand.CreateFromTask(() => SaveAsync(SaveAction.KeepDuplicate));
        RemoveInvalidCommand = ReactiveCommand.CreateFromTask(() => SaveAsync(SaveAction.RemoveInvalid));
        NavigateToRunCommand = ReactiveCommand.Create(
            () => NavigateToRunRequested?.Invoke(this, EventArgs.Empty));

        PropertyChanged += (_, args) =>
        {
            if (_suppressSelectionSync)
            {
                return;
            }

            if (args.PropertyName is nameof(HasDiscoveredVisa) or nameof(HasDiscoveredOpenTap) or nameof(IsBusy))
            {
                this.RaisePropertyChanged(nameof(ShowDiscoverEmpty));
                this.RaisePropertyChanged(nameof(CanEditBindings));
                this.RaisePropertyChanged(nameof(CanEditSelectedOverride));
                RefreshCommission();
            }

            if (args.PropertyName == nameof(IsBusy) && !IsBusy && _rediscoverVisa)
            {
                _rediscoverVisa = false;
                _ = RefreshVisaDiscoverAsync();
            }

            if (args.PropertyName == nameof(SelectedSlot)) this.RaisePropertyChanged(nameof(CanEditSelectedOverride));

            if (args.PropertyName == nameof(PlanFilter))
            {
                ApplyPlanFilter();
            }

            if (args.PropertyName == nameof(SelectedVisa) && SelectedVisa is not null)
            {
                _suppressSelectionSync = true;
                SelectedOpenTap = null;
                _suppressSelectionSync = false;
            }
            else if (args.PropertyName == nameof(SelectedOpenTap) && SelectedOpenTap is not null)
            {
                _suppressSelectionSync = true;
                SelectedVisa = null;
                _suppressSelectionSync = false;
            }

            // Read the active address only after clearing the other discovery source.
            if (args.PropertyName is nameof(SelectedSlot) or nameof(SelectedVisa) or nameof(SelectedOpenTap))
                this.RaisePropertyChanged(nameof(IdentityAction));
        };

        _ = RefreshSlotsAsync();
    }

    /// Test seam: routes UI work synchronously instead of through the Avalonia dispatcher.
    public Action<Action>? UiScheduler { get; set; }

    private Task RunOnUiAsync(Action action) => UiDispatch.RunAsync(action, UiScheduler);

    private void SyncSlotSubscriptions()
    {
        foreach (var removed in _observedSlots.Where(slot => !SlotOverrides.Contains(slot)).ToArray())
        {
            removed.PropertyChanged -= OnSlotBindingChanged;
            _ = _observedSlots.Remove(removed);
        }

        foreach (var added in SlotOverrides.Where(_observedSlots.Add))
        {
            added.PropertyChanged += OnSlotBindingChanged;
        }
    }

    private void OnSlotBindingChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SlotOverrideItemViewModel.OverrideResource) && sender is SlotOverrideItemViewModel edited)
        {
            SlotOverrideItemViewModel.UpdateSharedDeviceWarnings(SlotOverrides.Where(item =>
                string.Equals(item.PlanId, edited.PlanId, StringComparison.OrdinalIgnoreCase)));
        }
        if (args.PropertyName is nameof(SlotOverrideItemViewModel.OverrideResource)
            or nameof(SlotOverrideItemViewModel.LastIdnSummary))
        {
            this.RaisePropertyChanged(nameof(IdentityAction));
            RefreshCommission();
        }
    }

    public ObservableCollection<DiscoveredResourceItem> DiscoveredVisa { get; }
    public ObservableCollection<OpenTapDiscoveredResourceItem> DiscoveredOpenTap { get; }
    public ObservableCollection<SlotOverrideItemViewModel> SlotOverrides { get; }
    public ObservableCollection<SlotOverrideItemViewModel> VisibleSlots { get; }
    public ObservableCollection<string> PlanFilterOptions { get; }

    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> RefreshVisaDiscoverCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> RefreshOpenTapDiscoverCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> RefreshSlotsCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> ApplySelectedResourceCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> ClearOverrideCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> QuerySelectedIdnCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> SaveCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> ResolveDuplicateCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> RemoveInvalidCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> NavigateToRunCommand { get; }

    [Reactive] private DiscoveredResourceItem? _selectedVisa;
    [Reactive] private OpenTapDiscoveredResourceItem? _selectedOpenTap;
    [Reactive] private SlotOverrideItemViewModel? _selectedSlot;
    private string _status = string.Empty;
    public string Status
    {
        get => _status;
        set
        {
            // Navigation and slot refreshes must leave the helper exit instructions visible.
            if (_waitingForInventoryExit) return;
            _displayedControllers = null;
            _ = this.RaiseAndSetIfChanged(ref _status, value);
        }
    }

    [Reactive] private bool _isBusy;
    [Reactive] private bool _hasDiscoveredVisa;
    [Reactive] private bool _hasDiscoveredOpenTap;
    [Reactive] private string _planFilter = AllPlanFilter;

    public bool ShowDiscoverEmpty => !HasDiscoveredVisa && !HasDiscoveredOpenTap && !IsBusy
        && (VisibleSlots.Count == 0 || VisibleSlots.Any(slot => slot.Readiness.Kind == StationSlotReadinessKind.Unbound));
    public bool BindingsReadOnly => _settingsStore.IsOverridden(nameof(AppSettings.PlanSlotOverrides))
        || AppSettingsEnvironmentBinder.IsListOverridden(_settingsStore.Provenance, nameof(AppSettings.PlanSlotOverrides));
    public bool CanEditBindings => !IsBusy && !BindingsReadOnly;
    public bool CanEditSelectedOverride => CanEditBindings && SelectedSlot is { IsStationSerial: false };
    public string BindingOwnershipHint => BindingsReadOnly
        ? "Deployment controls these bindings. Update the environment or command-line configuration to change them."
        : string.Empty;

    private bool TryEditBindings()
    {
        if (!BindingsReadOnly) return true;
        Status = BindingOwnershipHint;
        return false;
    }

    public event EventHandler? NavigateToRunRequested;

    // The environment, the command line or an edited file can change an address as well. Another
    // VISA mode can resolve the same binding differently, so only the current one counts here.
    private Task RefreshSlotsAsync()
    {
        var (identities, useMockVisa) = ReloadSlots();
        var rebound = FindRebound();
        bool Outdated(StationIdnRecord record)
        {
            return record.UseMockVisa == useMockVisa && rebound(record);
        }

        if (identities.Count == 0) return ForgetHiddenIdentitiesAsync(Outdated);
        return identities.Any(Outdated) ? ForgetIdentitiesAsync(Outdated) : _forgetting;
    }

    // The page also has no identities when another program held the file through every attempt.
    private Task ForgetHiddenIdentitiesAsync(Func<StationIdnRecord, bool> outdated)
        => _forgetting = ShowIdentitiesAsync(ForgetIdentitiesAsync(outdated), _inventory);

    private async Task ShowIdentitiesAsync(Task<bool> forgotten, StationSlotInventory? inventory)
    {
        // A file that is still held would only make a waiting query wait longer.
        if (!await forgotten.ConfigureAwait(false) || _idnStore is null) return;
        var identities = await Task.Run(_idnStore.List).ConfigureAwait(false);
        if (identities.Count == 0) return;
        await RunOnUiAsync(() =>
        {
            // A later refresh reads them itself.
            if (_inventory != inventory) return;
            foreach (var slot in SlotOverrides.Where(slot => !slot.HasLastIdn))
                slot.LastIdnSummary = FindIdentity(slot, identities);
            // Settings can have saved another route since the file was read.
            ForgetReroutedIdentities();
        }).ConfigureAwait(false);
    }

    private (IReadOnlyList<StationIdnRecord> Identities, bool UseMockVisa) ReloadSlots()
    {
        lock (_slotsGate)
        {
            this.RaisePropertyChanged(nameof(BindingsReadOnly));
            this.RaisePropertyChanged(nameof(CanEditBindings));
            this.RaisePropertyChanged(nameof(BindingOwnershipHint));
            var selectedPlan = SelectedSlot?.PlanId;
            var selectedSlot = SelectedSlot?.SlotName;
            SlotOverrides.Clear();
            var saved = _settingsStore.AppSettings.PlanSlotOverrides;
            ReviewSavedEntries(saved);
            var useMockVisa = _visaModeController?.EffectiveUseMockVisa ?? _settingsStore.AppSettings.UseMockVisa;
            // The page needs these to open. When another program holds the file, the window waits
            // here for 150 ms and four attempts to read it at most, or until an update of the file that is under way ends.
            var identities = _idnStore?.List() ?? [];
            var failures = 0;
            string? firstFailure = null;
            try
            {
                _inventory = null;
                _inventory = new StationSlotInventory(_settingsStore.AppSettings, useMockVisa);
                foreach (var entry in ProgramCatalog.Enumerate())
                {
                    try
                    {
                        AddSlotsFromPlan(entry, _inventory.Describe(entry, saved), useMockVisa, identities);
                    }
                    catch (Exception ex)
                    {
                        failures++;
                        var cause = ex.GetBaseException();
                        firstFailure ??= $"Plan '{entry.DisplayName}': {cause.GetType().Name}: {cause.Message}";
                        System.Diagnostics.Trace.TraceError($"Plan '{entry.Id}' slots skipped: {ex}");
                    }
                }

                Status = SlotOverrides.Count == 0
                    ? failures > 0
                        ? $"No OpenTAP instrument slots found ({failures} plan load error(s)). {firstFailure}"
                        : "No OpenTAP instrument slots found in available plans."
                    : failures == 0
                        ? $"Loaded {SlotOverrides.Count} slot(s) from available plans."
                        : $"Loaded {SlotOverrides.Count} slot(s); {failures} plan(s) failed. {firstFailure}";
            }
            catch (Exception ex)
            {
                Status = $"Failed to load plan slots: {ex.Message}";
            }

            RebuildPlanFilters();
            ApplyPlanFilter();
            SelectedSlot = VisibleSlots.FirstOrDefault(slot =>
                string.Equals(slot.PlanId, selectedPlan, StringComparison.OrdinalIgnoreCase)
                && string.Equals(slot.SlotName, selectedSlot, StringComparison.OrdinalIgnoreCase))
                ?? VisibleSlots.FirstOrDefault();
            return (identities, useMockVisa);
        }
    }

    private void AddSlotsFromPlan(
        ProgramCatalogEntry program,
        IReadOnlyList<EditableInstrumentSlot> slots,
        bool useMockVisa,
        IReadOnlyList<StationIdnRecord> identities)
    {
        // Serialized steps can hold separate instances of the same logical binding.
        // Show identical metadata once; retain entries whose binding values differ.
        foreach (var entry in slots.DistinctBy(item => (item.Effective.Name, item.Effective.TypeName, item.PlanDefaultResource, item.Effective.RoleHint)))
        {
            var slot = entry.Effective;
            var item = new SlotOverrideItemViewModel(
                program.Id,
                program.DisplayName,
                slot,
                entry.OverrideResource,
                useMockVisa,
                planDefaultResource: entry.PlanDefaultResource,
                preview: entry.Preview)
            { Program = program };
            item.LastIdnSummary = FindIdentity(item, identities);
            SlotOverrides.Add(item);
        }
    }

    private void ApplySelectedResource()
    {
        if (!TryEditBindings()) return;
        if (SelectedSlot is null)
        {
            Status = "Select a plan slot.";
            return;
        }

        if (SelectedSlot.IsStationSerial)
        {
            Status = SelectedSlot.StationSerialHint;
            return;
        }

        var resource = SelectedVisa?.Resource ?? SelectedOpenTap?.Address;
        var source = SelectedVisa is not null ? "VISA" : SelectedOpenTap is not null ? "OpenTAP" : null;
        if (string.IsNullOrWhiteSpace(resource) || source is null)
        {
            Status = "Select a VISA or OpenTAP discovered resource.";
            return;
        }

        var effectiveMock = _visaModeController?.EffectiveUseMockVisa ?? _settingsStore.AppSettings.UseMockVisa;
        if (!effectiveMock && MockResourceGuard.LooksLikeMockResource(resource))
        {
            Status = $"Cannot bind mock resource '{resource}' while Use mock VISA is off.";
            return;
        }

        SelectedSlot.OverrideResource = resource;
        Status = $"Override {SelectedSlot.SlotName} → {resource} ({source}; save to persist).";
        RefreshCommission();
    }

    private void ClearOverride()
    {
        if (!TryEditBindings()) return;
        if (SelectedSlot is null)
        {
            Status = "Select a slot override to clear.";
            return;
        }

        SelectedSlot.OverrideResource = string.Empty;
        Status = $"Cleared override for {SelectedSlot.SlotName}.";
        RefreshCommission();
    }

    private List<PlanSlotOverride> EditedOverrides(List<PlanSlotOverride> saved)
    {
        // A failed plan load cannot authorize discarding declarations while saving an unrelated edit.
        var untouched = saved.Where(item => !SlotOverrides.Any(slot =>
            StringComparer.OrdinalIgnoreCase.Equals(slot.PlanId, item.PlanId)
            && StringComparer.OrdinalIgnoreCase.Equals(slot.SlotName, item.SlotName)));
        return [.. untouched, .. SlotOverrides
            .Where(s => !string.IsNullOrWhiteSpace(s.OverrideResource))
            .Select(s => new PlanSlotOverride
            {
                PlanId = s.PlanId,
                SlotName = s.SlotName,
                RoleHint = s.RoleHint,
                Resource = s.OverrideResource.Trim(),
            })];
    }

    private async Task SaveAsync(SaveAction action)
    {
        List<PlanSlotOverride>? previousOverrides = null;
        await RunOnUiAsync(() =>
        {
            if (IsBusy || !TryEditBindings()) return;
            var saved = _settingsStore.AppSettings.PlanSlotOverrides;
            if (!_savedEntries.SequenceEqual(Snapshot(saved)))
            {
                Status = "Saved overrides changed. Refresh slots and review the current entries before saving.";
                return;
            }
            var changes = PrepareSave(saved, action);
            if (changes is null) return;

            _operatorSession?.TouchActivity();
            previousOverrides = saved;
            IsBusy = true;
            _settingsStore.AppSettings.PlanSlotOverrides = changes;
        }).ConfigureAwait(false);
        if (previousOverrides is null) return;

        var persisted = false;
        try
        {
            await _settingsStore.SaveAppSettingsAsync().ConfigureAwait(false);
            if (!_settingsStore.IsSettingsWritable || !string.IsNullOrWhiteSpace(_settingsStore.LastPersistenceError))
            {
                throw new IOException(_settingsStore.LastPersistenceError ?? _settingsStore.SettingsSchemaWarning
                    ?? "The station settings file is read-only.");
            }
            persisted = true;
            var forgetting = Task.CompletedTask;
            await RunOnUiAsync(() =>
            {
                if (action != SaveAction.Edit)
                {
                    var hidden = ReloadSlots().Identities.Count == 0;
                    Status = (action == SaveAction.RemoveInvalid ? "Removed the selected entry. " : "Saved the selected entry. ") + Status;
                    forgetting = hidden ? ForgetHiddenIdentitiesAsync(FindRebound()) : ForgetIdentitiesAsync(FindRebound());
                    return;
                }
                ReviewSavedEntries(_settingsStore.AppSettings.PlanSlotOverrides);
                foreach (var slot in SlotOverrides)
                    slot.SavedOverride = slot.IsOverridden ? slot.OverrideResource.Trim() : null;
                Status = $"Saved {_settingsStore.AppSettings.PlanSlotOverrides.Count} slot override(s)."
                    + (HasDuplicateOverrides ? " Repeated entries remain unchanged." : string.Empty);
                RefreshCommission();
                forgetting = ForgetIdentitiesAsync(FindRebound());
            }).ConfigureAwait(false);
            await forgetting.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await RunOnUiAsync(() =>
            {
                if (persisted)
                {
                    Status = $"Saved overrides. Refresh slots to reload them. {ex.Message}";
                    return;
                }
                _settingsStore.AppSettings.PlanSlotOverrides = previousOverrides;
                Status = action != SaveAction.Edit
                    ? $"Could not update the selected entry. {ex.Message} Fix the storage problem and retry."
                    : $"Could not save overrides: {ex.Message}. Your edits are retained; fix the storage problem and retry Save.";
            }).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }
}
