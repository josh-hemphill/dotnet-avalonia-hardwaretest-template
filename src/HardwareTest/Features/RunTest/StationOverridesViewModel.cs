using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.RunTest;

/// Engineer/Debug station overrides: editable step parameters, saved overrides and the debug overlay.
public partial class StationOverridesViewModel : ReactiveObject
{
    private const int MaxDebugSampleCount = 4096;
    private const int MinDebugIntervalMs = 1;
    private const string StationSerialHint = "Manage mapped serial ports in Station Settings under Station serial ports.";

    private readonly IOpenTapPlanSession _plan;
    private readonly IOpenTapStationSession _station;
    private readonly AppSettings _settings;
    private readonly ISettingsStore? _settingsStore;
    private readonly Action<string> _setStatus;
    private readonly Func<bool> _isEngineerDebugMode;
    private readonly Func<bool> _isRunning;
    private readonly Func<HierarchyStepViewModel?> _getSelectedStep;
    private readonly Func<ProgramItemViewModel?> _getSelectedProgram;
    private readonly Action<string> _setConditionSummary;
    private readonly Action<string>? _requireReload;
    private readonly Func<bool> _isProgramReady;

    public StationOverridesViewModel(
        IOpenTapPlanSession plan,
        IOpenTapStationSession station,
        AppSettings settings,
        ISettingsStore? settingsStore,
        Action<string> setStatus,
        Func<bool>? isEngineerDebugMode = null,
        Func<bool>? isRunning = null,
        Func<HierarchyStepViewModel?>? getSelectedStep = null,
        Func<ProgramItemViewModel?>? getSelectedProgram = null,
        Action<string>? setConditionSummary = null,
        Action<string>? requireReload = null,
        Func<bool>? isProgramReady = null)
    {
        _plan = plan;
        _station = station;
        _settings = settings;
        _settingsStore = settingsStore;
        _setStatus = setStatus;
        _isEngineerDebugMode = isEngineerDebugMode ?? (() => false);
        _isRunning = isRunning ?? (() => false);
        _getSelectedStep = getSelectedStep ?? (() => null);
        _getSelectedProgram = getSelectedProgram ?? (() => null);
        _requireReload = requireReload;
        _isProgramReady = isProgramReady ?? (() => true);
        _setConditionSummary = setConditionSummary ?? (_ => { });

        ApplyDebugPatchCommand = ReactiveCommand.Create(ApplyDebugPatch);
        ApplyParametersCommand = ReactiveCommand.CreateFromTask(ApplyParametersAsync);
    }

    public ObservableCollection<InteractionFieldViewModel> ParameterFields { get; private set; } = [];

    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> ApplyDebugPatchCommand { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> ApplyParametersCommand { get; }

    [Reactive] private bool _hasParameterFields;
    [Reactive] private string? _debugSlotName;
    [Reactive] private string _debugResource = "MOCK::INSTR0";
    [Reactive] private string _debugSampleCountText = string.Empty;
    [Reactive] private string _debugIntervalText = string.Empty;
    [Reactive] private string _debugThresholdText = string.Empty;
    [Reactive] private bool _showAcquisitionSettings;
    [Reactive] private bool _showThresholdSetting;
    [Reactive] private bool _debugStepEnabled = true;
    [Reactive] private string _stationSlotSummary = "Station: (load program)";

    // Keep raw edits until Apply. An empty setting leaves the current
    // instrument value untouched, including a saved station override.
    public int? DebugSampleCount
    {
        get => ParseCount(DebugSampleCountText);
        set => DebugSampleCountText = Format(value);
    }

    public int? DebugIntervalMs
    {
        get => ParseCount(DebugIntervalText);
        set => DebugIntervalText = Format(value);
    }

    public double? DebugThreshold
    {
        get => double.TryParse(DebugThresholdText, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && double.IsFinite(value) ? value : null;
        set => DebugThresholdText = Format(value);
    }

    private static int? ParseCount(string text)
        => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static string Format(IFormattable? value) => value?.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty;

    private (ProgramItemViewModel? Program, string? Id)? _measurementOwner;

    private void RefreshMeasurementControls(ProgramItemViewModel? program, HierarchyStepViewModel? step)
    {
        if (!_isEngineerDebugMode() || (_measurementOwner is { } previous && previous != (program, step?.Id)))
            DebugSampleCountText = DebugIntervalText = DebugThresholdText = string.Empty;
        _measurementOwner = (program, step?.Id);
        var kind = _isEngineerDebugMode() ? ResolveLiveStep(step)?.MeasurementSettings : null;
        ShowAcquisitionSettings = kind == DebugMeasurementSettings.Acquisition;
        ShowThresholdSetting = kind == DebugMeasurementSettings.MeanThreshold;
    }

    internal string RequestedChanges(string? stepId, bool? enabled)
        => OpenTapRunAdmission.RequestedChanges(_plan.StepTree, stepId, enabled);

    public ObservableCollection<string> DebugSlotNames { get; } = [];
    private bool OnlyStationSerialSlots => _station.InstrumentSlots.Count > 0
        && _station.InstrumentSlots.All(slot => !string.IsNullOrEmpty(slot.StationSerialSlot));
    public bool AllowsTemporaryDebugOverlay => _isProgramReady() && _getSelectedProgram()?.ReferenceRules.Count is not > 0
        && !OnlyStationSerialSlots;
    private const string ReloadHint = "Load the selected program successfully before editing its settings.";
    public string TemporaryDebugOverlayHint => !_isProgramReady() ? ReloadHint
        : _getSelectedProgram()?.ReferenceRules.Count > 0
        ? "Reference tests use saved authored settings. Edit and recompile to change acquisition settings."
        : _station.InstrumentSlots.Any(slot => !string.IsNullOrEmpty(slot.StationSerialSlot)) ? StationSerialHint : string.Empty;

    // Different programs may reuse a logical name for unrelated devices.
    // Preparing an existing selection does not change the program.
    internal void ClearTemporaryBinding()
    {
        DebugSlotName = null;
        DebugResource = string.Empty;
    }

    public void RefreshStationSlotSummary()
    {
        var selectedSlot = DebugSlotName;
        DebugSlotNames.Clear();
        foreach (var slot in _station.InstrumentSlots)
        {
            if (string.IsNullOrEmpty(slot.StationSerialSlot)) DebugSlotNames.Add(slot.Name);
        }
        DebugSlotName = DebugSlotNames.FirstOrDefault(name => string.Equals(name, selectedSlot, StringComparison.OrdinalIgnoreCase));
        this.RaisePropertyChanged(nameof(TemporaryDebugOverlayHint));
        this.RaisePropertyChanged(nameof(AllowsTemporaryDebugOverlay));
        StationSlotSummary = _station.InstrumentSlots.Count == 0
            ? "Station: (no OpenTAP instruments)"
            : "Station: " + string.Join(", ", _station.InstrumentSlots.Select(s => $"{s.Name}→{s.ResourceName}"));
    }

    private readonly object _parameterPublication = new();
    private HashSet<string> _unsetNumbers = new(StringComparer.Ordinal);
    private long _parameterRefreshVersion;
    private HierarchyStepViewModel? _parameterOwner;
    private ProgramItemViewModel? _parameterProgram;

    private static bool HasOwner(string memberKey, HierarchyStepViewModel step)
        => OpenTapParameterInfo.TryParseMemberKey(memberKey, out var owner, out _) && owner == step.Id;

    public void RefreshParameterFields() => _ = RefreshParameterFieldsAsync();

    private async Task RefreshParameterFieldsAsync()
    {
        long version;
        lock (_parameterPublication)
        {
            version = Interlocked.Increment(ref _parameterRefreshVersion);
            _parameterOwner = null;
            _parameterProgram = null;
            _unsetNumbers = new(StringComparer.Ordinal);
            ParameterFields = [];
            HasParameterFields = false;
            this.RaisePropertyChanged(nameof(ParameterFields));
        }
        this.RaisePropertyChanged(nameof(AllowsTemporaryDebugOverlay));
        this.RaisePropertyChanged(nameof(TemporaryDebugOverlayHint));
        var step = _getSelectedStep();
        var program = _getSelectedProgram();
        RefreshMeasurementControls(program, step);
        if (!_isEngineerDebugMode() || step is null || step.IsReadOnlyEvidence || ResolveLiveStep(step) is null)
            return;

        IReadOnlyList<OpenTapParameterInfo> parameters;
        try
        {
            parameters = await _station.EnumerateParametersAsync(OpenTapParameterScope.Step, step.Path,
                includeReadOnly: true, listing: OpenTapParameterListing.StationOverrides).ConfigureAwait(true);
        }
        catch (Exception error)
        {
            if (Volatile.Read(ref _parameterRefreshVersion) == version) _setStatus($"Cannot read station parameters. {error.Message}");
            return;
        }

        if (Volatile.Read(ref _parameterRefreshVersion) != version || !ReferenceEquals(step, _getSelectedStep())
            || !ReferenceEquals(program, _getSelectedProgram()))
        {
            return;
        }

        if (ResolveLiveStep(step) is null || parameters.Any(parameter =>
                parameter.StepId != step.Id || parameter.StepPath != step.Path || !HasOwner(parameter.MemberKey, step)))
        {
            _setStatus("The step changed or its parameters belong to another step. Reload the plan and select the step again.");
            return;
        }
        // Build privately. Selection can change while field constructors or bindings run.
        var fields = new ObservableCollection<InteractionFieldViewModel>();
        var unset = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parameter in parameters)
        {
            if (parameter.Kind == OperatorInteractionFieldKind.Number && string.IsNullOrEmpty(parameter.Value))
                _ = unset.Add(parameter.MemberKey);
            fields.Add(new InteractionFieldViewModel(
                new OperatorInteractionField
                {
                    Id = parameter.MemberKey,
                    Label = string.IsNullOrWhiteSpace(parameter.Group)
                        ? parameter.DisplayName
                        : $"{parameter.Group}: {parameter.DisplayName}",
                    Kind = parameter.Kind,
                    DefaultValue = parameter.Value,
                },
                isReadOnly: parameter.IsReadOnly || _isRunning()));
        }

        lock (_parameterPublication)
        {
            if (version != _parameterRefreshVersion || !ReferenceEquals(step, _getSelectedStep())
                || !ReferenceEquals(program, _getSelectedProgram()) || ResolveLiveStep(step) is null)
            {
                return;
            }

            _parameterOwner = step;
            _parameterProgram = program;
            _unsetNumbers = unset;
            ParameterFields = fields;
            HasParameterFields = fields.Count > 0;
            this.RaisePropertyChanged(nameof(ParameterFields));
        }
    }

    /// Re-applies the persisted station overrides for the selected plan onto a freshly loaded plan.
    internal async Task ApplySavedParameterOverridesAsync(string planId, CancellationToken cancellationToken)
    {
        var overrides = _settings.PlanParameterOverrides.Where(o =>
                string.Equals(o.PlanId, planId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(o.MemberKey))
            .ToArray();
        if (overrides.Length == 0) return;
        var settingsPath = _settingsStore?.SettingsPath ?? "settings.json";
        var wasAuthored = RequestedChanges(null, null).Length == 0;
        foreach (var ov in overrides)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await _station.TrySetParameterAsync(ov.MemberKey, ov.Value ?? string.Empty, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"Saved parameter override '{ov.MemberKey}' could not be applied. Close Operator, then correct or remove the matching planParameterOverrides entry for plan '{planId}' in '{settingsPath}'. Reopen Operator and select the program again.");
            }
        }

        // Plan parameters can forward to several Enabled members. Check the
        // resulting selection, including aliases, after the entire replay.
        if (wasAuthored && !_isEngineerDebugMode() && RequestedChanges(null, null).Length != 0)
        {
            throw new InvalidOperationException($"Saved overrides change which steps run. Close Operator and check planParameterOverrides for plan '{planId}' in '{settingsPath}'. Correct or remove entries that change Enabled, including linked parameters, then reopen Operator.");
        }
    }

    /// Resolves explicit per-plan slot resources for this station.
    public StationProfile BuildStationProfile()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var planId = _getSelectedProgram()?.Id ?? string.Empty;
        if (string.IsNullOrWhiteSpace(planId))
        {
            return new StationProfile(map);
        }

        foreach (var ov in _settings.PlanSlotOverrides.Where(o =>
                     string.Equals(o.PlanId, planId, StringComparison.OrdinalIgnoreCase)))
        {
            if (string.IsNullOrWhiteSpace(ov.Resource))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(ov.SlotName))
            {
                map[ov.SlotName] = ov.Resource;
            }
        }

        return new StationProfile(map);
    }

    public void ApplyDebugPatch() => ApplyDebugPatchCore(preparingRun: false);

    internal bool TryApplyDebugPatchForRunPreparation(IReadOnlyList<OpenTapParameterInfo>? preserved = null)
        => ApplyDebugPatchCore(preparingRun: true, preserved);

    internal OpenTapStepNode? ResolveLiveStep(HierarchyStepViewModel? step)
    {
        if (step is null || !_isProgramReady()) return null;
        var current = OpenTapStepNode.Resolve(_plan.StepTree, step.Path);
        return current is not null && current.Id == step.Id && current.Path == step.Path ? current : null;
    }

    internal string ConditionSummary(HierarchyStepViewModel? step)
        => _isEngineerDebugMode() && step is { IsReadOnlyEvidence: false } && ResolveLiveStep(step) is not null
           && _plan.TryGetStepConditionSummary(step.Path, out var summary) && !string.IsNullOrWhiteSpace(summary)
            ? summary
            : string.Empty;

    internal bool CanPrepareDebugPatch() => ValidateDebugPatch(preparingRun: true) is not null;

    private (HierarchyStepViewModel Step, OpenTapStepNode Current, string Slot, string Resource)? ValidateDebugPatch(bool preparingRun)
    {
        if (!AllowsTemporaryDebugOverlay)
        {
            _setStatus(TemporaryDebugOverlayHint);
            return null;
        }
        var step = _getSelectedStep();
        if (!_isEngineerDebugMode() || step is null)
        {
            _setStatus("Select a step in Engineer/Debug mode.");
            return null;
        }

        if (_isRunning() && !preparingRun)
        {
            _setStatus("Stop the run before applying the debug overlay.");
            return null;
        }

        var slot = _station.InstrumentSlots.FirstOrDefault(item => string.Equals(item.Name, DebugSlotName, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(slot?.StationSerialSlot))
        {
            _setStatus(StationSerialHint);
            return null;
        }

        if (string.IsNullOrWhiteSpace(DebugSlotName) || slot is null)
        {
            _setStatus("Select an existing instrument slot beside Resource before applying the debug overlay.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(DebugResource))
        {
            _setStatus("Enter a resource for the selected instrument slot before applying the debug overlay.");
            return null;
        }

        var current = ResolveLiveStep(step);
        if (current is null)
        {
            _setStatus("This step changed or its path is ambiguous. Refresh the selection and check the plan.");
            return null;
        }
        if (current.MeasurementSettings is not (DebugMeasurementSettings.None or DebugMeasurementSettings.Acquisition or DebugMeasurementSettings.MeanThreshold))
        {
            _setStatus("Cannot identify the step settings. Install matching Operator and Worker versions before applying a debug overlay.");
            return null;
        }
        if (current.MeasurementSettings == DebugMeasurementSettings.Acquisition
            && ((!string.IsNullOrWhiteSpace(DebugSampleCountText) && DebugSampleCount is null)
                || (!string.IsNullOrWhiteSpace(DebugIntervalText) && DebugIntervalMs is null)))
        {
            _setStatus("Enter whole numbers for sample count and interval or leave them blank.");
            return null;
        }
        if (current.MeasurementSettings == DebugMeasurementSettings.MeanThreshold
            && !string.IsNullOrWhiteSpace(DebugThresholdText) && DebugThreshold is null)
        {
            _setStatus("Enter a finite mean threshold before applying the debug overlay.");
            return null;
        }
        return (step, current, DebugSlotName, DebugResource);
    }

    private bool ApplyDebugPatchCore(bool preparingRun, IReadOnlyList<OpenTapParameterInfo>? preserved = null)
    {
        if (ValidateDebugPatch(preparingRun) is not { } validated) return false;
        var (step, current, slot, resource) = validated;
        // A timeout and a definitive refusal both return false. A late
        // Worker edit can still commit after that response, even if the
        // visible step looks unchanged. Never reuse this plan on failure.
        var enabled = current.Enabled;
        if (!_plan.TrySetStepEnabled(step.Path, DebugStepEnabled))
            return RefuseEdit("This step is protected or no longer available. Check the plan and refresh the selection.");
        if (!_station.TryBindSlotResource(slot, resource))
        {
            var restored = enabled == DebugStepEnabled || _plan.TrySetStepEnabled(step.Path, enabled);
            return RefuseEdit(restored ? "Check the resource for this instrument slot before applying the debug overlay."
                : "The worker could not restore the original step.");
        }
        if (preserved is not null)
        {
            foreach (var measurement in preserved)
            {
                if (measurement.StepId != step.Id || measurement.StepPath != step.Path
                    || !_station.TryGetParameter(measurement.MemberKey, out var actual)
                    || (actual != measurement.Value && !_station.TrySetParameter(measurement.MemberKey, measurement.Value)))
                {
                    return RefuseEdit($"Could not preserve {measurement.DisplayName} after applying the station settings.");
                }
            }
        }
        ClampDebugKnobs();
        if (current.MeasurementSettings == DebugMeasurementSettings.Acquisition
            && (DebugSampleCount.HasValue || DebugIntervalMs.HasValue)
            && !_station.TrySetAcquireSettings(step.Path, DebugSampleCount, DebugIntervalMs))
        {
            return RefuseEdit("The worker did not confirm the acquisition settings.");
        }

        if (current.MeasurementSettings == DebugMeasurementSettings.MeanThreshold
            && DebugThreshold is { } threshold && !_station.TrySetMeanGteThreshold(step.Path, threshold))
        {
            return RefuseEdit("The worker did not confirm the mean threshold.");
        }

        step.Enabled = DebugStepEnabled;
        if (ReferenceEquals(step, _getSelectedStep()))
            _setConditionSummary(ConditionSummary(step));
        RefreshParameterFields();
        _setStatus($"Applied debug overlay to {step.Name} (not saved to golden plan).");
        return true;
    }

    private bool RefuseEdit(string reason)
    {
        var message = $"{reason} Reload the plan before running.";
        _requireReload?.Invoke(message);
        _setStatus(message);
        return false;
    }

    private async Task ApplyParametersAsync()
    {
        if (!_isEngineerDebugMode())
        {
            _setStatus("Parameter overrides require Engineer/Debug mode.");
            return;
        }

        var program = _getSelectedProgram();
        if (program is null)
        {
            _setStatus("Select a program.");
            return;
        }

        if (!_isProgramReady())
        {
            _setStatus(ReloadHint);
            return;
        }

        if (ParameterFields.Count == 0)
        {
            _setStatus("Select a step with editable parameters.");
            return;
        }

        var step = _getSelectedStep();
        if (_isRunning() || step is null || !ReferenceEquals(step, _parameterOwner)
            || !ReferenceEquals(program, _parameterProgram) || ResolveLiveStep(step) is null
            || ParameterFields.Any(field => !HasOwner(field.Id, step)))
        {
            _setStatus("The program or step changed or is running. Stop, reload the plan and select the step again.");
            return;
        }

        // A lost Worker response can leave a partially edited live plan.
        // Publish station settings only after every write was confirmed.
        var version = Volatile.Read(ref _parameterRefreshVersion);
        var edits = ParameterFields.Where(field => !field.IsReadOnly)
            .Select(field => (field.Id, field.Label, Value: field.ToResponseValue()))
            // An unset optional limit is not an override. An emptied existing
            // limit still goes through the normal validation and refusal path.
            .Where(edit => edit.Value.Length != 0 || !_unsetNumbers.Contains(edit.Id)).ToArray();
        foreach (var (Id, Label, Value) in edits)
        {
            if (!_station.TrySetParameter(Id, Value))
            {
                var hint = Id.EndsWith("/SampleCount", StringComparison.Ordinal) ? " Enter at least one sample." : string.Empty;
                _ = RefuseEdit($"Could not set {Label}.{hint}");
                return;
            }
        }
        foreach (var (Id, Label, Value) in edits)
        {
            _ = _unsetNumbers.Remove(Id);
            UpsertParameterOverride(program.Id, Id, Value);
        }

        if (_settingsStore is not null)
        {
            await _settingsStore.SaveAppSettingsAsync().ConfigureAwait(true);
        }

        if (version != Volatile.Read(ref _parameterRefreshVersion) || !ReferenceEquals(program, _getSelectedProgram())
            || !ReferenceEquals(step, _getSelectedStep()) || !_isProgramReady())
        {
            return;
        }

        _setConditionSummary(ConditionSummary(step));

        _setStatus(edits.Length == 0
            ? "No writable parameters to apply."
            : $"Applied {edits.Length} parameter(s) for {program.DisplayName} (station override; TapPlan unchanged).");
    }

    private void UpsertParameterOverride(string planId, string memberKey, string value)
    {
        var existing = _settings.PlanParameterOverrides.FirstOrDefault(o =>
            string.Equals(o.PlanId, planId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(o.MemberKey, memberKey, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            _settings.PlanParameterOverrides.Add(new PlanParameterOverride
            {
                PlanId = planId,
                MemberKey = memberKey,
                Value = value,
            });
            return;
        }

        existing.Value = value;
    }

    private void ClampDebugKnobs()
    {
        if (DebugSampleCount is { } count) DebugSampleCount = Math.Clamp(count, 1, MaxDebugSampleCount);
        if (DebugIntervalMs is { } interval) DebugIntervalMs = Math.Clamp(interval, MinDebugIntervalMs, 60_000);
    }
}
