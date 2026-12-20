using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using HardwareTest.OpenTap.Plugins.Instruments;

namespace HardwareTest.Authoring;

public sealed partial class PlanInitializationWindow
{
    private sealed record HardwareChoice(string Label, AuthoringInstrumentAdapter? Adapter = null, InstrumentRef? Resource = null, DeviceDriverInfo? Driver = null)
    {
        public override string ToString() => Label;
    }
    private readonly List<HardwareChoice> _hardwareChoices = [];
    private IReadOnlyList<DeviceCommissioningOption> _commissioningOptions = [];
    private HardwareChoice? SelectedHardware => _hardware.SelectedItem as HardwareChoice;
    private bool _refreshingHardwareChoices;
    private bool _hardwareRefreshQueued;

    private void ObserveHardwareChoices()
    {
        Opened += (_, _) =>
        {
            _vm.PropertyChanged += OnHardwareEnvironmentChanged;
            QueueHardwareChoicesRefresh();
        };
        Closed += (_, _) => _vm.PropertyChanged -= OnHardwareEnvironmentChanged;
    }

    private void OnHardwareEnvironmentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AuthoringWorkspaceViewModel.InstrumentTypeChoices)) QueueHardwareChoicesRefresh();
    }

    private void QueueHardwareChoicesRefresh()
    {
        if (_hardwareRefreshQueued || !HardwareChoiceOwnerCurrent()) return;
        _hardwareRefreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _hardwareRefreshQueued = false;
            if (!HardwareChoiceOwnerCurrent()) return;
            ShowHardwareChoices(preserveSelection: true);
            // Environment publication already contains readiness. Do not start
            // another package scan or construct a plan just to refresh this list.
            ShowHardware(assessPlan: false);
        });
    }

    private bool HardwareChoiceOwnerCurrent() => IsVisible && _ownerIsCurrent?.Invoke() != false
        && _workspaceSession == _vm.WorkspaceSessionId && ReferenceEquals(_workspace, _vm.Workspace);

    private void ShowHardwareChoices(bool preserveSelection = false)
    {
        var selected = preserveSelection ? SelectedHardware : null;
        _hardwareChoices.Clear();
        _hardwareChoices.Add(new("No hardware yet"));
        foreach (var adapter in _vm.InstrumentTypeChoices.Where(a => AuthoringInstrumentCatalog.IsLibrary(a.TypeId)))
        {
            if (adapter.TypeId == DeviceDriverCatalog.RegisteredTypeId)
                foreach (var driver in _vm.DeviceDriverChoices) _hardwareChoices.Add(new("Create " + driver.Summary, adapter, Driver: driver));
            else _hardwareChoices.Add(new($"Create {adapter.DisplayName} — Instrument Components", adapter));
        }
        var demo = AuthoringInstrumentCatalog.All.Single(a => a.DisplayName == "Mock DMM");
        _hardwareChoices.Add(new("Create Mock DMM — demo", demo));
        for (var index = 0; index < _reusable.Count; index++)
        {
            var resource = _reusable[index];
            _ = AuthoringInstrumentCatalog.TryGet(resource.TypeId, out var adapter);
            _hardwareChoices.Add(new($"{(index == _retainedResourceIndex ? "Retained original" : "Reuse")} {resource.SlotName} — {adapter?.DisplayName ?? resource.TypeId} ({resource.VisaAddress})"
                + (index == _retainedResourceIndex ? " — changed or removed from catalog" : " — " + _resourceOrigins[index])
                + " — settings: " + (resource.Settings.Count == 0 ? "defaults" : string.Join(", ", resource.Settings.Select(p => p.Key + "=" + p.Value))), adapter, resource));
        }
        var replacement = selected is null ? null : _hardwareChoices.FirstOrDefault(choice =>
            selected.Resource is { } resource ? choice.Resource is { } candidate && SameResource(resource, candidate)
                : choice.Resource is null && choice.Adapter?.TypeId == selected.Adapter?.TypeId && choice.Driver?.Id == selected.Driver?.Id);
        if (replacement is null && selected is not null)
        {
            replacement = selected;
            _hardwareChoices.Add(replacement);
        }
        _refreshingHardwareChoices = true;
        try
        {
            _hardware.ItemsSource = _hardwareChoices.ToArray();
            _hardware.SelectedItem = replacement ?? _hardwareChoices[0];
        }
        finally { _refreshingHardwareChoices = false; }
    }

    private void SelectHardwareType(string id)
    {
        var choice = _hardwareChoices.FirstOrDefault(c => c.Resource is null && c.Adapter?.TypeId == id);
        if (choice is null && AuthoringInstrumentCatalog.TryGet(id, out var adapter))
        {
            choice = new($"Retained {adapter.DisplayName} — unavailable in selected home", adapter);
            _hardwareChoices.Add(choice); _hardware.ItemsSource = _hardwareChoices.ToArray();
        }
        _hardware.SelectedItem = choice ?? _hardwareChoices[0];
    }

    private IReadOnlyList<InstrumentRef> SelectedResources()
    {
        if (SelectedHardware?.Resource is { } resource) return [CopyResource(resource) with { SlotName = _slot.Text ?? "" }];
        if (SelectedHardware?.Adapter is not { } adapter) return [];
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (adapter.ConfigurationFields.Contains("IoTimeoutMilliseconds") && !string.IsNullOrWhiteSpace(_timeout.Text))
            settings["IoTimeoutMilliseconds"] = AuthoringWorkspaceViewModel.NormalizeIoTimeout(_timeout.Text);
        if (SelectedHardware?.Driver is { } driver)
        {
            settings["DriverId"] = driver.Id;
            settings["ExecutionPolicy"] = nameof(global::HardwareTest.OpenTap.Plugins.Instruments.DeviceExecutionPolicy.OwnedWorkflows);
            settings["Commissioning"] = _commissioning.Text ?? string.Empty;
        }
        return [new InstrumentRef(_slot.Text ?? "", adapter.TypeId, _address.Text ?? "") { Settings = settings }];
    }

    private void ShowHardware(bool assessPlan = true)
    {
        if (_refreshingHardwareChoices) return;
        var choice = SelectedHardware;
        SuggestSlot(choice);
        var library = choice?.Adapter is { } selectedAdapter && AuthoringInstrumentCatalog.IsLibrary(selectedAdapter.TypeId);
        if (library && choice?.Resource is null && _automaticDemoAddress) { _address.Text = ""; _automaticDemoAddress = false; }
        _address.PlaceholderText = library ? "For example TCPIP0::192.0.2.1::inst0::INSTR" : "Instrument resource address";
        var commissioningOptions = choice?.Driver?.CommissioningOptions ?? [];
        if (!ReferenceEquals(_commissioningOptions, commissioningOptions))
        {
            _commissioningOptions = commissioningOptions;
            _commissioningMode.ItemsSource = commissioningOptions.Select(option => option.Label).ToArray();
        }
        _commissioningMode.IsVisible = commissioningOptions.Count > 0;
        _commissioningMode.SelectedItem = commissioningOptions.FirstOrDefault(option => option.Value == _commissioning.Text)?.Label;
        _commissioning.IsVisible = commissioningOptions.Count == 0 && choice?.Driver?.Commissioning.Length > 0;
        if (choice?.Driver is { } configured)
        {
            _identity.IsEnabled = configured.Operations.Contains("QueryIdentity");
            _shutdown.IsEnabled = configured.Operations.Contains("Shutdown");
            if (!_identity.IsEnabled) _identity.IsChecked = false;
            if (!_shutdown.IsEnabled) _shutdown.IsChecked = false;
        }
        else { _identity.IsEnabled = true; _shutdown.IsEnabled = true; }
        _timeout.PlaceholderText = InstrumentTimeoutLabelConverter.PlaceholderText(choice?.Adapter);
        if (choice?.Resource is { } reused) { _address.Text = reused.VisaAddress; _timeout.Text = reused.Settings.GetValueOrDefault("IoTimeoutMilliseconds") ?? string.Empty; }
        if (_guided) Title = library ? "First test plan — library lifecycle" : "First test plan";
        _measurement.Content = new TextBlock { Text = library ? "Include demo voltage measurement (Mock DMM only; clear for a device scaffold)" : "Include first measurement", TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        _criterion.Content = new TextBlock { Text = library ? "Include demo average criterion (Mock DMM only)" : _guided ? "Pass when average voltage reaches the threshold" : "Mean greater than or equal criterion", TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        _address.IsReadOnly = choice?.Resource is not null;
        _timeout.IsReadOnly = choice?.Resource is not null;
        _address.IsEnabled = choice?.Adapter is not null;
        _timeout.IsEnabled = choice?.Adapter?.ConfigurationFields.Contains("IoTimeoutMilliseconds") == true;
        try
        {
            var resources = SelectedResources();
            if (resources.Any(resource => !AuthoringInstrumentCatalog.TryGet(resource.TypeId, out _)))
            {
                _readiness.Text = string.Join("\n", resources.Select(resource => $"{resource.SlotName} · {resource.TypeId}\nThis retained resource type is unavailable. Its original address, configuration and source are preserved; review its package in Environment before creating supported actions."));
                _coverage.Text = "Cleanup capability is unknown for this retained resource; no supported action can be claimed.";
                return;
            }
            var result = assessPlan ? _vm.ReviewPlanInitialization(Request()) : null;
            _readiness.Text = resources.Count == 0
                ? _vm.LibraryEnvironmentReadinessText + "\nChoose an installed library device, reuse a binding, or save without hardware. If Instrument Components choices are missing, open Environment, declare the library dependency, then prepare/import its package. Your inputs are retained."
                : string.Join("\n", resources.Select(resource =>
                {
                    if (!AuthoringInstrumentCatalog.TryGet(resource.TypeId, out var adapter))
                        return $"{resource.SlotName} · {resource.TypeId}\nThis retained resource type is unavailable. Its original address, configuration and source are preserved; review its package in Environment before creating supported actions.";
                    var declared = _workspace.Manifest.Dependencies.Any(d => d.Package.Equals(adapter.RequiredPackage, StringComparison.OrdinalIgnoreCase));
                    return $"{adapter.DisplayName} · {adapter.Description}\n{adapter.RequiredPackage} · {(declared ? "dependency declared" : "dependency missing — declare in Environment")}\n"
                        + (AuthoringInstrumentCatalog.IsLibrary(resource.TypeId) ? (_vm.InstrumentTypeChoices.Any(a => a.TypeId == resource.TypeId) ? "Ready in selected home — compatible installed package reused.\n" : "Unavailable in selected home — open Environment.\n") + "Choose the device model and save a hardware scaffold, then add advertised Device operations in the sequence editor. Identity and shutdown are available only when the selected model and confirmed inventory advertise them. For commissioned models, enter the exact assertion shown in Hardware; TDS1002 also requires its communication module and both probe factors. This is a software preview without physical bench qualification." : "Explicit Mock DMM demo voltage tasks.");
                }));
            if (result is not null)
                _readiness.Text += "\n" + string.Join("\n", result.Issues.Where(i => i.Code.StartsWith("INSTRUMENT_", StringComparison.Ordinal) || i.Code == "INVALID_OPENTAP_HOME").Select(i => i.Message));
            if (choice?.Resource is { } retained && _retainedResourceIndex >= 0 && SameResource(retained, _reusable[_retainedResourceIndex]))
                _readiness.Text += "\nPreviously selected reusable instrument changed or was removed. Its original address and configuration are retained; review this retained choice or explicitly choose another instrument.";
            _coverage.Text = "Generated cleanup slots: " + (_shutdown.IsChecked == true ? string.Join(", ", result?.Draft.Cleanup.InstrumentSlots ?? resources.Select(resource => resource.SlotName).ToArray()) : "disabled")
                + ". These actions run on the bench after measurements; review model-specific safety. Package preparation belongs in Environment.";
        }
        catch (Exception error) { _readiness.Text = error.Message; }
    }
}
