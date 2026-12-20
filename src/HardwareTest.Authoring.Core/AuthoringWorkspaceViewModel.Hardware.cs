using System.Collections.Frozen;
using System.Globalization;
using HardwareTest.Core.Hardware;

namespace HardwareTest.Authoring;

public sealed partial class AuthoringWorkspaceViewModel
{
    private Guid? _hardwareEditorSession;
    private string? _hardwareEditorPlanId;
    private string? _hardwareEditorSlot;
    private string? _hardwareEditorTemplate;
    private AuthoringHardwareDefinition? _selectedHardwareDefinition;

    public IReadOnlyList<AuthoringHardwareDefinition> HardwareDefinitions => Workspace?.Manifest.Catalogs?.Hardware ?? [];
    public AuthoringHardwareDefinition? SelectedHardwareDefinition
    {
        get => _selectedHardwareDefinition is { } selected ? HardwareDefinitions.FirstOrDefault(d => d.Id == selected.Id) : null;
        set => SetField(ref _selectedHardwareDefinition, value);
    }

    public IReadOnlyList<AuthoringHardwareRow> HardwareRows => Instruments.Select(instrument =>
    {
        var registered = AuthoringInstrumentCatalog.TryGet(instrument.TypeId, out var adapter);
        string package;
        string summary;
        try
        {
            var inspection = HardwareInspection;
            var availability = registered ? _environmentInspection.Availability.GetValueOrDefault(adapter.TypeId)
                ?? new AuthoringInstrumentAvailability(false, "Environment inspection required") : null;
            summary = EnvironmentInspectionPending ? "Checking package readiness…" : !registered ? "Unsupported authoring adapter"
                : inspection.Error is not null ? "Correct the authoring home"
                : availability!.Available ? $"{adapter.RequiredPackage}: available"
                : $"{adapter.RequiredPackage}: needs preparation";
            package = registered ? $"{adapter.RequiredPackage}: {inspection.Error ?? availability!.Reason ?? "available"}"
                : "Unregistered adapter; preserve imported binding";
        }
        catch (ArgumentException) { package = summary = "Invalid OpenTAP home path"; }
        var usage = SelectedProgram is null ? [] : AuthoringInstrumentUsage.DescribeSlotUsage(SelectedProgram, instrument.SlotName)
            .Where(node => node.StartsWith("Setup", StringComparison.Ordinal) || node.StartsWith("Measure", StringComparison.Ordinal)).ToArray();
        var opaque = AuthoringInstrumentUsage.HasOpaqueInstrumentRefs(SelectedProgram);
        var cleanup = SelectedProgram is { } program && program.Cleanup.IncludeSafeShutdown
            && AuthoringCleanup.ResolveSlots(program).Contains(instrument.SlotName, StringComparer.OrdinalIgnoreCase)
            ? "Safe shutdown covers this slot" : "No safe shutdown coverage";
        return new AuthoringHardwareRow(instrument.SlotName, instrument.TypeId, instrument.VisaAddress, package,
            string.Join("; ", usage) + (opaque ? "; unresolved imported usage" : usage.Length == 0 ? "Unused by steps" : ""), cleanup)
        { PackageSummary = summary };
    }).ToArray();

    public IReadOnlyList<AuthoringHardwareRow> SelectedHardwareRows
        => HardwareRows.Where(row => Same(row.SlotName, SelectedInstrumentSlot)).ToArray();

    private (OpenTapHome? Home, string? Error) HardwareInspection => (_environmentInspection.Home, _environmentInspection.Error);

    public AuthoringInstrumentAdapter? HardwareEditType
    {
        get;
        set
        {
            if (SetField(ref field, value)) { OnPropertyChanged(nameof(HardwareEditTypeGuidance)); OnPropertyChanged(nameof(IsEditingRegisteredDevice)); }
        }
    } = AuthoringInstrumentCatalog.All[0];
    public string HardwareEditTypeGuidance
    {
        get => HardwareEditType is null && field is { } type
        && !AuthoringInstrumentCatalog.TryGet(type, out _)
        ? $"Imported type '{type}' has no registered authoring adapter. Its source is preserved. Installing a package alone does not add editor support. Use the original editor, or deliberately choose a supported replacement and review compatibility; opaque bindings remain protected."
        : InstrumentTypeGuidance(HardwareEditType); private set;
    }
    public string NewInstrumentTypeGuidance => InstrumentTypeGuidance(SelectedNewInstrumentType);

    private string InstrumentTypeGuidance(AuthoringInstrumentAdapter? adapter)
    {
        if (adapter is null)
            return "Choose a supported adapter. Imported types are preserved. Open Environment when a registered type requires package preparation.";
        var capability = AuthoringInstrumentCatalog.IsLibrary(adapter.TypeId)
            ? "Physical instrument. Enter the resource address supplied by your instrument or VISA discovery."
            : "Demo instrument. Uses mock data; it does not connect to physical hardware.";
        var compatibility = adapter.CompatibleFunctions.Contains(AuthoringFunctionIds.BasicAcquireVoltage, StringComparer.Ordinal)
            ? "Supports Basic voltage recipes."
            : "Choose Device operations for registered vendor hardware. Basic voltage recipes use Mock DMM demo data.";
        string recovery;
        try
        {
            var inspection = HardwareInspection;
            recovery = EnvironmentInspectionPending ? " Package readiness is being checked." : inspection.Error is not null ? " Correct the authoring home in Environment."
                : !(_environmentInspection.Availability.GetValueOrDefault(adapter.TypeId)?.Available ?? false) ? $" Open Environment to prepare or import {adapter.RequiredPackage} into the selected home." : string.Empty;
        }
        catch (ArgumentException) { recovery = " Correct the authoring home in Environment."; }
        return $"{capability} {compatibility} Required package: {adapter.RequiredPackage}.{recovery}";
    }
    public string HardwareEditAddress { get; set => SetField(ref field, value ?? string.Empty); } = string.Empty;
    public string HardwareEditTimeout { get; set => SetField(ref field, value ?? string.Empty); } = string.Empty;

    public bool CanReviewLoadedHardwareBinding => _hardwareEditorSession == WorkspaceSessionId
        && SelectedInstrument is not null && SelectedProgram?.PlanId == _hardwareEditorPlanId
        && Same(SelectedInstrumentSlot, _hardwareEditorSlot);

    public string HardwareEditorContext => _hardwareEditorTemplate is { } template
        ? $"Loaded workspace template: {template}. Load the selected program binding before reviewing a program change."
        : _hardwareEditorSlot is { } slot
            ? $"Editing loaded binding: {slot} · {_hardwareEditorPlanId}."
                + (CanReviewLoadedHardwareBinding ? string.Empty : " Selection or workspace changed. Load the selected binding to review it; your typed values remain below.")
            : "Load a program binding to start. Changes remain unapplied until you review and confirm them.";

    private void RaiseHardwareEditorContext()
    {
        OnPropertyChanged(nameof(CanReviewLoadedHardwareBinding));
        OnPropertyChanged(nameof(HardwareEditorContext));
    }

    public void LoadHardwareEditor()
    {
        var instrument = SelectedInstrument ?? throw new AuthoringWorkspaceException("Select an instrument before editing.");
        _hardwareEditorSession = WorkspaceSessionId;
        _hardwareEditorPlanId = SelectedProgram!.PlanId;
        _hardwareEditorSlot = instrument.SlotName;
        _hardwareEditorTemplate = null;
        HardwareEditTypeGuidance = instrument.TypeId;
        HardwareEditType = AuthoringInstrumentCatalog.TryGet(instrument.TypeId, out var adapter) ? adapter : null;
        HardwareEditAddress = instrument.VisaAddress;
        HardwareEditTimeout = instrument.Settings.GetValueOrDefault("IoTimeoutMilliseconds") ?? string.Empty;
        LoadDeviceEditorSettings(instrument.Settings);
        OnPropertyChanged(nameof(HardwareEditType));
        OnPropertyChanged(nameof(HardwareEditTypeGuidance));
        RaiseHardwareEditorContext();
    }

    public bool HasInvalidHardwareEditTimeout()
        => !string.IsNullOrWhiteSpace(HardwareEditTimeout)
            && HardwareEditType?.ConfigurationFields.Contains("IoTimeoutMilliseconds") == true
            && !TryParseIoTimeout(HardwareEditTimeout, out _);

    public bool HasInvalidNewDeviceTimeout()
        => IsNewRegisteredDevice && !string.IsNullOrWhiteSpace(NewDeviceIoTimeoutMilliseconds)
            && !TryParseIoTimeout(NewDeviceIoTimeoutMilliseconds, out _);

    private static bool TryParseIoTimeout(string value, out int timeout)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out timeout)
            && timeout is >= IviVisaSessionFactory.MinIoTimeoutMilliseconds and <= IviVisaSessionFactory.MaxIoTimeoutMilliseconds;

    private static string NormalizeIoTimeout(string value)
        => TryParseIoTimeout(value, out var timeout)
            ? timeout.ToString(CultureInfo.InvariantCulture)
            : throw new AuthoringWorkspaceException("I/O timeout must be a whole number from 100 through 120000 milliseconds.");

    private InstrumentRef HardwareEditorBinding(string name)
    {
        var adapter = HardwareEditType ?? throw new AuthoringWorkspaceException("Choose a registered adapter.");
        if (string.IsNullOrWhiteSpace(HardwareEditAddress)) throw new AuthoringWorkspaceException("Enter the instrument address.");
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(HardwareEditTimeout))
        {
            if (!adapter.ConfigurationFields.Contains("IoTimeoutMilliseconds"))
                throw new AuthoringWorkspaceException("This adapter does not support I/O timeout configuration.");
            settings["IoTimeoutMilliseconds"] = NormalizeIoTimeout(HardwareEditTimeout);
        }
        if (IsEditingRegisteredDevice)
        {
            settings["DriverId"] = EditDeviceDriver?.Id ?? throw new AuthoringWorkspaceException("Choose the device vendor and model.");
            settings["Channels"] = EditDeviceChannels.Trim();
            settings["Outputs"] = EditDeviceOutputs.Trim();
            settings["Commissioning"] = EditDeviceCommissioning.Trim();
            settings["ExecutionPolicy"] = EditDeviceExecutionPolicy.ToString();
            if (EditDeviceSweepTimeoutMilliseconds is { } sweep) settings["SweepTimeoutMilliseconds"] = sweep.ToString(System.Globalization.CultureInfo.InvariantCulture); else _ = settings.Remove("SweepTimeoutMilliseconds");
            if (EditDeviceUngatedZeroSpanNormalModeConfirmed is { } ungated) settings["UngatedZeroSpanNormalModeConfirmed"] = ungated.ToString(); else _ = settings.Remove("UngatedZeroSpanNormalModeConfirmed");
        }
        var binding = new InstrumentRef(name, adapter.TypeId, HardwareEditAddress.Trim()) { Settings = settings.ToFrozenDictionary(StringComparer.Ordinal) };
        var resource = AuthoringInstrumentCatalog.Create(binding, InstrumentCreationHomeFor(binding.TypeId));
        if (resource is OpenTap.Plugins.Instruments.RegisteredInstrument registered)
        {
            try { _ = registered.AvailableOperations; }
            catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or InstrumentComponents.Drivers.DriverException)
            { throw new AuthoringWorkspaceException(error.Message); }
        }
        return binding;
    }

    public AuthoringHardwareEditImpact PrepareHardwareEdit()
    {
        EnsureWritableWorkspace("review a hardware binding edit");
        var program = SelectedProgram ?? throw new AuthoringWorkspaceException("Select a program.");
        var current = SelectedInstrument ?? throw new AuthoringWorkspaceException("Select an instrument.");
        if (!CanReviewLoadedHardwareBinding)
            throw new AuthoringWorkspaceException("Load the selected binding before reviewing a hardware edit; the retained editor values belong to another context.");
        if (current.OpaqueResourceXml is not null || AuthoringInstrumentUsage.HasOpaqueInstrumentRefs(program))
            throw new AuthoringWorkspaceException("Imported or unresolved hardware usage must be preserved until bindings are represented explicitly.");
        var replacement = HardwareEditorBinding(current.SlotName);
        if (!AuthoringInstrumentCatalog.CanReplace(program, current.SlotName, replacement))
            throw new AuthoringWorkspaceException("Selected adapter cannot satisfy the affected step and cleanup capabilities.");
        return new(WorkspaceSessionId, Workspace!.Root, program.PlanId, current.SlotName, ContentFingerprint(), replacement,
            AuthoringInstrumentUsage.DescribeSlotUsage(program, current.SlotName));
    }

    public void ApplyHardwareEdit(AuthoringHardwareEditImpact impact)
    {
        EnsureWritableWorkspace("edit hardware binding");
        RequireCurrentImpact(impact.Session, impact.WorkspaceRoot, impact.ContentFingerprint);
        if (SelectedProgram?.PlanId != impact.PlanId || !Same(SelectedInstrumentSlot, impact.SlotName))
            throw new AuthoringWorkspaceException("Selection changed; review the hardware edit again.");
        if (!Same(impact.Replacement.SlotName, impact.SlotName))
            throw new AuthoringWorkspaceException("A binding edit must preserve the logical slot; use explicit removal and replacement to retarget.");
        // Revalidate the reviewed value, never use editor text changed after review.
        _ = AuthoringInstrumentCatalog.Create(impact.Replacement, InstrumentCreationHomeFor(impact.Replacement.TypeId));
        if (!AuthoringInstrumentCatalog.CanReplace(SelectedProgram, impact.SlotName, impact.Replacement))
            throw new AuthoringWorkspaceException("The replacement does not support the affected steps.");
        ReplaceSelected(SelectedProgram with { Instruments = SelectedProgram.Instruments.Select(i => Same(i.SlotName, impact.SlotName) ? impact.Replacement : i).ToArray() });
        Status = $"Updated {impact.SlotName} binding in {impact.PlanId}; save the program";
    }

    public void AddHardwareDefinition() => RunCatalogEdit("Add workspace hardware definition", () =>
    {
        var name = AuthoringWorkspaceCatalog.Normalize(NewInstrumentSlot) ?? throw new AuthoringWorkspaceException("Enter a definition name.");
        if (HardwareDefinitions.Any(d => Same(d.Name, name))) throw new AuthoringWorkspaceException("A hardware definition with that name already exists.");
        var binding = HardwareEditorBinding(name);
        var definition = new AuthoringHardwareDefinition(Guid.NewGuid(), name, binding.TypeId, binding.VisaAddress, binding.Settings);
        RememberWorkspaceCatalog(c => c.Hardware.Add(definition));
        SelectedHardwareDefinition = definition;
        NewInstrumentSlot = string.Empty;
    });

    public void LoadHardwareDefinitionEditor()
    {
        var definition = SelectedHardwareDefinition ?? throw new AuthoringWorkspaceException("Select a workspace hardware definition.");
        _hardwareEditorSession = null;
        _hardwareEditorPlanId = null;
        _hardwareEditorSlot = null;
        _hardwareEditorTemplate = definition.Name;
        HardwareEditTypeGuidance = definition.TypeId;
        HardwareEditType = AuthoringInstrumentCatalog.TryGet(definition.TypeId, out var adapter) ? adapter : null;
        HardwareEditAddress = definition.Address;
        HardwareEditTimeout = definition.Settings.GetValueOrDefault("IoTimeoutMilliseconds") ?? string.Empty;
        LoadDeviceEditorSettings(definition.Settings);
        OnPropertyChanged(nameof(HardwareEditType));
        OnPropertyChanged(nameof(HardwareEditTypeGuidance));
        RaiseHardwareEditorContext();
    }

    public void UpdateHardwareDefinition() => RunCatalogEdit("Edit workspace hardware definition", () =>
    {
        var definition = SelectedHardwareDefinition ?? throw new AuthoringWorkspaceException("Select a workspace hardware definition.");
        var binding = HardwareEditorBinding(definition.Name);
        if (definition.TypeId == binding.TypeId && definition.Address == binding.VisaAddress
            && definition.Settings.Count == binding.Settings.Count
            && definition.Settings.All(p => binding.Settings.TryGetValue(p.Key, out var value) && p.Value == value))
        {
            return;
        }

        var next = definition with { TypeId = binding.TypeId, Address = binding.VisaAddress, Settings = binding.Settings };
        RememberWorkspaceCatalog(c => c.Hardware = [.. c.Hardware.Select(d => d.Id == definition.Id ? next : d)]);
        Status = $"Updated workspace definition {definition.Name}; existing program bindings remain unchanged. Include explicitly in another program.";
    });

    public void IncludeHardwareDefinition()
    {
        EnsureWritableWorkspace("include a hardware definition");
        var definition = SelectedHardwareDefinition ?? throw new AuthoringWorkspaceException("Select a workspace hardware definition.");
        var program = SelectedProgram ?? throw new AuthoringWorkspaceException("Select a program.");
        if (program.Instruments.Any(i => Same(i.SlotName, definition.Name)))
            throw new AuthoringWorkspaceException("This program already has that logical slot; review its binding separately.");
        var binding = new InstrumentRef(definition.Name, definition.TypeId, definition.Address) { Settings = new Dictionary<string, string>(definition.Settings) };
        _ = AuthoringInstrumentCatalog.Create(binding, InstrumentCreationHomeFor(binding.TypeId));
        ReplaceSelected(program with { Instruments = [.. program.Instruments, binding] });
        SelectedInstrumentSlot = binding.SlotName;
    }

    public AuthoringHardwareDefinitionImpact PrepareHardwareDefinitionRemoval()
    {
        EnsureWritableWorkspace("review a hardware definition removal");
        var definition = SelectedHardwareDefinition ?? throw new AuthoringWorkspaceException("Select a workspace hardware definition.");
        return new(WorkspaceSessionId, Workspace!.Root, ContentFingerprint(), definition.Id, definition.Name,
            Programs.Where(p => p.Instruments.Any(i => Same(i.SlotName, definition.Name)))
                .Select(p => $"{p.Sidecar.DisplayName ?? p.PlanId} ({p.PlanId}): existing '{definition.Name}' membership and binding remain; remove or replace explicitly in Hardware").ToArray());
    }

    public void ApplyHardwareDefinitionRemoval(AuthoringHardwareDefinitionImpact impact) => RunCatalogEdit("Remove workspace hardware definition", () =>
    {
        RequireCurrentImpact(impact.Session, impact.WorkspaceRoot, impact.ContentFingerprint);
        if (!HardwareDefinitions.Any(d => d.Id == impact.Id)) throw new AuthoringWorkspaceException("Definition no longer exists.");
        RememberWorkspaceCatalog(c => c.Hardware.RemoveAll(d => d.Id == impact.Id));
        SelectedHardwareDefinition = null;
    });

    public void AddWorkspaceRequiredField() => AddWorkspaceToken(CatalogDeletionKind.RequiredField, NewRequiredField);
    public void AddWorkspaceReportKind() => AddWorkspaceToken(CatalogDeletionKind.ReportKind, NewReportKind);
    public void AddWorkspaceProgramKind() => AddWorkspaceToken(CatalogDeletionKind.ProgramKind, NewProgramKind);

    private void AddWorkspaceToken(CatalogDeletionKind kind, string raw) => RunCatalogEdit("Add workspace definition", () =>
    {
        var token = AuthoringWorkspaceCatalog.Normalize(raw) ?? throw new AuthoringWorkspaceException("Enter a definition name.");
        RememberWorkspaceCatalog(c => AuthoringWorkspaceCatalog.Remember(kind switch
        {
            CatalogDeletionKind.RequiredField => c.RequiredFields,
            CatalogDeletionKind.ReportKind => c.ReportKinds,
            _ => c.ProgramKinds,
        }, token));
        NewRequiredField = NewReportKind = NewProgramKind = string.Empty;
    });

    private void RaiseHardwareProperties()
    {
        var selected = _selectedHardwareDefinition;
        RaiseHardwareEditorContext();
        OnPropertyChanged(nameof(HardwareRows));
        OnPropertyChanged(nameof(SelectedHardwareRows));
        OnPropertyChanged(nameof(HardwareEditType));
        OnPropertyChanged(nameof(HardwareEditTypeGuidance));
        OnPropertyChanged(nameof(NewInstrumentTypeGuidance));
        OnPropertyChanged(nameof(HardwareDefinitions));
        _selectedHardwareDefinition = selected;
        OnPropertyChanged(nameof(SelectedHardwareDefinition));
    }
}
