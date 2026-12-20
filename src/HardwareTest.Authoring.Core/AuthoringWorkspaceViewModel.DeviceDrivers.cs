using HardwareTest.OpenTap.Plugins.Instruments;

namespace HardwareTest.Authoring;

public sealed partial class AuthoringWorkspaceViewModel
{
    public IReadOnlyList<DeviceDriverInfo> DeviceDriverChoices => DeviceDriverCatalog.All;
    public IReadOnlyList<DeviceDriverInfo> FilteredDeviceDriverChoices => DeviceDriverChoices
        .Where(info => string.IsNullOrWhiteSpace(DeviceDriverSearch) || $"{info.Summary} {info.Id}".Contains(DeviceDriverSearch, StringComparison.OrdinalIgnoreCase)).ToArray();
    public string DeviceDriverSearch
    {
        get;
        set { if (SetField(ref field, value ?? string.Empty)) OnPropertyChanged(nameof(FilteredDeviceDriverChoices)); }
    } = string.Empty;
    public bool IsNewRegisteredDevice => NewInstrumentTypeId == DeviceDriverCatalog.RegisteredTypeId;
    public bool IsEditingRegisteredDevice => HardwareEditType?.TypeId == DeviceDriverCatalog.RegisteredTypeId;
    private static readonly DeviceCommissioningOption InheritCommissioning = new(string.Empty,
        "Inherit station commissioning", "Use the station declaration for the selected address.", []);

    public DeviceDriverInfo? NewDeviceDriver
    {
        get;
        set
        {
            if (!SetField(ref field, value)) return;
            if (value is not null) NewInstrumentTypeId = DeviceDriverCatalog.RegisteredTypeId;
            NewDeviceCommissioning = string.Empty;
            NewDeviceIoTimeoutMilliseconds = string.Empty;
            NewDeviceSweepTimeoutMilliseconds = null;
            NewDeviceUngatedZeroSpanNormalModeConfirmed = null;
            OnPropertyChanged(nameof(NewDeviceSweepBindingOptions));
            OnPropertyChanged(nameof(NewDeviceGuidance));
            OnPropertyChanged(nameof(NewDeviceConfigurationExample));
            OnPropertyChanged(nameof(NewDeviceCommissioningOptions));
            OnPropertyChanged(nameof(HasNewDeviceCommissioningOptions));
            OnPropertyChanged(nameof(NewDeviceCommissioningChoice));
            OnPropertyChanged(nameof(NewInstrumentAvailabilityText));
            OnPropertyChanged(nameof(CanAddInstrumentSlot));
        }
    }
    public DeviceDriverInfo? EditDeviceDriver
    {
        get;
        set
        {
            if (!SetField(ref field, value)) return;
            OnPropertyChanged(nameof(EditDeviceGuidance));
            OnPropertyChanged(nameof(EditDeviceConfigurationExample));
            OnPropertyChanged(nameof(EditDeviceCommissioningOptions));
            OnPropertyChanged(nameof(HasEditDeviceCommissioningOptions));
            OnPropertyChanged(nameof(EditDeviceCommissioningChoice));
        }
    }
    public string NewDeviceCommissioning
    {
        get;
        set
        {
            if (!SetField(ref field, value ?? string.Empty)) return;
            OnPropertyChanged(nameof(NewDeviceCommissioningChoice));
            OnPropertyChanged(nameof(NewInstrumentAvailabilityText));
            OnPropertyChanged(nameof(CanAddInstrumentSlot));
        }
    } = string.Empty;

    public string EditDeviceCommissioning
    {
        get;
        set
        {
            if (SetField(ref field, value ?? string.Empty)) OnPropertyChanged(nameof(EditDeviceCommissioningChoice));
        }
    } = string.Empty;

    public IReadOnlyList<DeviceCommissioningOption> NewDeviceCommissioningOptions => CommissioningChoices(NewDeviceDriver);
    public IReadOnlyList<DeviceCommissioningOption> EditDeviceCommissioningOptions => CommissioningChoices(EditDeviceDriver);

    private static IReadOnlyList<DeviceCommissioningOption> CommissioningChoices(DeviceDriverInfo? driver)
        => driver?.CommissioningOptions is { Count: > 0 } options ? [InheritCommissioning, .. options] : [];
    public bool HasNewDeviceCommissioningOptions => NewDeviceCommissioningOptions.Count > 0;
    public bool HasEditDeviceCommissioningOptions => EditDeviceCommissioningOptions.Count > 0;

    public DeviceCommissioningOption? NewDeviceCommissioningChoice
    {
        get => NewDeviceCommissioningOptions.FirstOrDefault(option => option.Value == NewDeviceCommissioning);
        set
        {
            if (value is not null) NewDeviceCommissioning = value.Value;
        }
    }

    public DeviceCommissioningOption? EditDeviceCommissioningChoice
    {
        get => EditDeviceCommissioningOptions.FirstOrDefault(option => option.Value == EditDeviceCommissioning);
        set
        {
            if (value is not null) EditDeviceCommissioning = value.Value;
        }
    }
    public string EditDeviceChannels { get; set => SetField(ref field, value ?? string.Empty); } = string.Empty;
    public DeviceSweepBindingOptions? NewDeviceSweepBindingOptions => NewDeviceDriver?.SweepBindingOptions;
    public string NewDeviceIoTimeoutMilliseconds { get; set => SetField(ref field, value ?? string.Empty); } = string.Empty;
    public int? NewDeviceSweepTimeoutMilliseconds { get; set => SetField(ref field, value); }
    public bool? NewDeviceUngatedZeroSpanNormalModeConfirmed { get; set => SetField(ref field, value); }
    public int? EditDeviceSweepTimeoutMilliseconds { get; set => SetField(ref field, value); }
    public bool? EditDeviceUngatedZeroSpanNormalModeConfirmed { get; set => SetField(ref field, value); }
    public DeviceExecutionPolicy EditDeviceExecutionPolicy { get; set => SetField(ref field, value); } = DeviceExecutionPolicy.LegacySeparateCalls;
    public IReadOnlyList<DeviceExecutionPolicy> DeviceExecutionPolicies { get; } = Enum.GetValues<DeviceExecutionPolicy>();
    public string EditDeviceOutputs { get; set => SetField(ref field, value ?? string.Empty); } = string.Empty;
    public string NewDeviceGuidance => DeviceGuidance(NewDeviceDriver);
    public string EditDeviceGuidance => DeviceGuidance(EditDeviceDriver);
    public string NewDeviceConfigurationExample => NewDeviceDriver?.ConfigurationExample ?? string.Empty;
    public string EditDeviceConfigurationExample => EditDeviceDriver?.ConfigurationExample ?? string.Empty;
    private static string DeviceGuidance(DeviceDriverInfo? info) => info is null ? "Choose a vendor and model. The core library has no bundled device drivers."
        : $"{info.Summary}. Package: {info.Package} {DeviceDriverCatalog.Version}. {info.Operations.Count} published operations. "
            + (info.CommissioningOptions.Count > 0 ? "Select the commissioning confirmed for this device. "
                : info.Commissioning.Length == 0 ? "No specialized commissioning assertion. " : $"Before running, confirm: {info.Commissioning}. ")
            + "Software preview; physical bench qualification is pending. Selecting a model does not probe the device.";

    public string SelectedDeviceArgumentHelp
    {
        get
        {
            if (!MetricFunctionId.StartsWith("Device.", StringComparison.Ordinal)) return string.Empty;
            var instrument = Instruments.FirstOrDefault(item => item.SlotName == MetricInstrumentSlot);
            if (instrument?.TypeId != DeviceDriverCatalog.RegisteredTypeId) return "Choose a registered device slot.";
            try { return DeviceDriverCatalog.ArgumentHelp(AuthoringInstrumentCatalog.DeviceBindingFor(instrument), MetricFunctionId[7..]); }
            catch (Exception error) when (error is ArgumentException or FormatException or InstrumentComponents.Drivers.DriverException) { return error.Message; }
        }
    }

    private IReadOnlyDictionary<string, string> NewDeviceSettings()
    {
        if (!IsNewRegisteredDevice) return new Dictionary<string, string>();
        var settings = new Dictionary<string, string>
        {
            ["DriverId"] = NewDeviceDriver?.Id ?? string.Empty,
            ["Commissioning"] = NewDeviceCommissioning.Trim(),
            ["ExecutionPolicy"] = nameof(DeviceExecutionPolicy.OwnedWorkflows)
        };
        if (!string.IsNullOrWhiteSpace(NewDeviceIoTimeoutMilliseconds))
            settings["IoTimeoutMilliseconds"] = NormalizeIoTimeout(NewDeviceIoTimeoutMilliseconds);
        if (NewDeviceSweepTimeoutMilliseconds is { } sweep)
            settings["SweepTimeoutMilliseconds"] = sweep.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (NewDeviceUngatedZeroSpanNormalModeConfirmed is { } ungated)
            settings["UngatedZeroSpanNormalModeConfirmed"] = ungated.ToString();
        return settings;
    }

    private void LoadDeviceEditorSettings(IReadOnlyDictionary<string, string> settings)
    {
        EditDeviceDriver = DeviceDriverChoices.FirstOrDefault(info => info.Id == settings.GetValueOrDefault("DriverId"));
        EditDeviceCommissioning = settings.GetValueOrDefault("Commissioning") ?? string.Empty;
        EditDeviceChannels = settings.GetValueOrDefault("Channels") ?? string.Empty;
        EditDeviceOutputs = settings.GetValueOrDefault("Outputs") ?? string.Empty;
        EditDeviceSweepTimeoutMilliseconds = !settings.TryGetValue("SweepTimeoutMilliseconds", out var sweep) || string.IsNullOrWhiteSpace(sweep) ? null : int.Parse(sweep, System.Globalization.CultureInfo.InvariantCulture);
        EditDeviceUngatedZeroSpanNormalModeConfirmed = !settings.TryGetValue("UngatedZeroSpanNormalModeConfirmed", out var ungated) || string.IsNullOrWhiteSpace(ungated) ? null : bool.Parse(ungated);
        EditDeviceExecutionPolicy = !settings.TryGetValue("ExecutionPolicy", out var policy) ? DeviceExecutionPolicy.LegacySeparateCalls
            : Enum.TryParse<DeviceExecutionPolicy>(policy, out var parsed) && Enum.IsDefined(parsed) ? parsed
            : throw new AuthoringWorkspaceException("Unknown execution policy.");
    }
}
