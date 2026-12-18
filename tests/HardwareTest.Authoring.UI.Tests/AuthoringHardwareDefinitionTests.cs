using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using HardwareTest.Tests;
using Xunit;

namespace HardwareTest.Authoring.UI.Tests;

public sealed class AuthoringHardwareDefinitionTests
{
    [AvaloniaFact]
    public async Task Commissioning_editors_scroll_and_preserve_a_large_inventory_when_reopened()
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        var window = fixture.Show(960, 600);
        fixture.OpenRememberedWorkspace();
        await fixture.WaitForReadinessAsync();
        CurrentHardwareUiFixture.Prepare(fixture);
        await fixture.WaitForReadinessAsync();
        fixture.NavigateTask(1);
        var vm = fixture.ViewModel;
        var inventory = CommissioningEditorChecks.Inventory();
        Click(fixture, "Open add instrument");
        vm.NewDeviceDriver = vm.DeviceDriverChoices.Single(driver => driver.Id == "keysight.34980a");
        AuthoringUiFixture.Drain();
        fixture.Type(fixture.Control<TextBox>("Add instrument slot"), "Mux");
        fixture.Type(fixture.Control<TextBox>("New slot VISA"), "GPIB0::7::INSTR");
        await CommissioningEditorChecks.PasteAndScrollAsync(fixture.Control<TextBox>("New device commissioning"), inventory);
        Click(fixture, "Add instrument slot");
        Assert.Equal(inventory, vm.SelectedInstrument!.Settings["Commissioning"]);

        Click(fixture, "Load selected binding");
        var edit = fixture.Control<TextBox>("Edit device commissioning");
        Assert.Equal(inventory, edit.Text);
        var revised = inventory.Replace(",\n", ",\n  ", StringComparison.Ordinal);
        await CommissioningEditorChecks.PasteAndScrollAsync(edit, revised);
        Click(fixture, "Review binding change");
        AuthoringUiFixture.Click(fixture.Control<Button>("Apply reviewed binding", Assert.Single(window.OwnedWindows)));
        Assert.Equal(revised, vm.SelectedInstrument!.Settings["Commissioning"]);
        Assert.True(vm.SaveAll().Succeeded, vm.Error);
        var reopened = new AuthoringWorkspaceViewModel(preferences: fixture.Preferences) { OpenTapHomeOverride = vm.OpenTapHomeOverride };
        reopened.Open(fixture.WorkspaceRoot);
        reopened.SelectProgram(vm.SelectedProgram!.PlanId);
        Assert.Equal(revised, reopened.Instruments.Single(slot => slot.SlotName == "Mux").Settings["Commissioning"]);
    }

    [AvaloniaFact]
    public async Task Visible_adapter_binding_review_cancel_apply_history_and_save_reopen_preserve_type_address_and_step_ids()
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        var window = fixture.Show(); fixture.OpenRememberedWorkspace();
        await fixture.ViewModel.WaitForEnvironmentInspectionAsync();
        AuthoringUiFixture.Drain();
        var vm = fixture.ViewModel;
        vm.CreateDemoProgram("binding"); vm.InsertRecipeAtSectionEnd(AuthoringRecipeIds.Acquire);
        await vm.WaitForEnvironmentInspectionAsync();
        AuthoringUiFixture.Drain();
        var ids = vm.SelectedProgram!.Measure.Select(n => n.NodeId).ToArray();
        window.FindControl<TabControl>("WorkspaceTabs")!.SelectedIndex = 1; AuthoringUiFixture.Drain();
        Click(fixture, "Load selected binding");
        var adapter = fixture.Control<ComboBox>("Hardware adapter type");
        Assert.Equal(vm.SelectedInstrument!.TypeId, Assert.IsType<AuthoringInstrumentAdapter>(adapter.SelectedItem).TypeId);
        fixture.Type(fixture.Control<TextBox>("Hardware adapter address"), "MOCK::BENCH");
        Click(fixture, "Review binding change");
        var dialog = Assert.Single(window.OwnedWindows);
        Assert.Equal("MOCK::BENCH", fixture.Control<TextBlock>("Reviewed binding address", dialog).Text);
        Assert.Equal(AuthoringInstrumentCatalog.All.Single(item => item.TypeId == vm.SelectedInstrument.TypeId).DisplayName,
            fixture.Control<TextBlock>("Reviewed binding adapter", dialog).Text);
        var receipt = fixture.Control<Expander>("Reviewed binding details", dialog);
        Assert.False(receipt.IsExpanded);
        receipt.IsExpanded = true; AuthoringUiFixture.Drain();
        var details = string.Join("\n", dialog.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
        Assert.Contains("MOCK::BENCH", details); Assert.Contains("Measure[0]", details);
        AuthoringUiFixture.Click(fixture.Control<Button>("Cancel destructive operation", dialog));
        Assert.NotEqual("MOCK::BENCH", vm.SelectedInstrument.VisaAddress);
        Click(fixture, "Review binding change"); dialog = Assert.Single(window.OwnedWindows);
        AuthoringUiFixture.Click(fixture.Control<Button>("Apply reviewed binding", dialog));
        Assert.Equal("MOCK::BENCH", vm.SelectedInstrument.VisaAddress);
        vm.Undo(); Assert.NotEqual("MOCK::BENCH", vm.SelectedInstrument.VisaAddress);
        vm.Redo(); Assert.Equal("MOCK::BENCH", vm.SelectedInstrument.VisaAddress);
        Assert.Equal(ids, vm.SelectedProgram!.Measure.Select(n => n.NodeId));
        Assert.True(vm.SaveAll().Succeeded);
        var reopened = new AuthoringWorkspaceViewModel(preferences: fixture.Preferences); reopened.Open(fixture.WorkspaceRoot); reopened.SelectProgram("binding");
        Assert.Equal(vm.SelectedInstrument.TypeId, reopened.SelectedInstrument!.TypeId);
        Assert.Equal("MOCK::BENCH", reopened.SelectedInstrument.VisaAddress);
        Assert.Equal(ids, reopened.SelectedProgram!.Measure.Select(n => n.NodeId));
        var table = Assert.Single(reopened.HardwareRows);
        Assert.Contains("Measure[0]", table.Usage); Assert.Contains("HardwareTest Basic", table.PackageStatus); Assert.Contains("Safe shutdown", table.Cleanup);
    }

    [AvaloniaFact]
    public async Task Global_definition_roundtrip_stable_identity_explicit_membership_isolation_and_reviewed_removal_history()
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        var window = fixture.Show(); fixture.OpenRememberedWorkspace();
        await fixture.ViewModel.WaitForEnvironmentInspectionAsync();
        AuthoringUiFixture.Drain(); var vm = fixture.ViewModel;
        vm.CreateDemoProgram("one"); vm.CreateDemoProgram("two"); vm.SelectProgram("one");
        window.FindControl<TabControl>("WorkspaceTabs")!.SelectedIndex = 6; AuthoringUiFixture.Drain();
        fixture.Type(fixture.Control<TextBox>("New hardware definition name"), "BENCH");
        fixture.Type(fixture.Control<TextBox>("Hardware adapter address"), "MOCK::GLOBAL");
        Click(fixture, "Add workspace hardware definition");
        var definition = Assert.Single(vm.HardwareDefinitions); Assert.NotEqual(Guid.Empty, definition.Id);
        Assert.DoesNotContain(vm.Programs.SelectMany(p => p.Instruments), i => i.SlotName == "BENCH");
        Click(fixture, "Include definition in selected program");
        Assert.Contains(vm.SelectedProgram!.Instruments, i => i.SlotName == "BENCH" && i.VisaAddress == "MOCK::GLOBAL");
        Assert.DoesNotContain(vm.Programs.Single(p => p.PlanId == "two").Instruments, i => i.SlotName == "BENCH");
        Click(fixture, "Load workspace hardware definition");
        fixture.Type(fixture.Control<TextBox>("Hardware adapter address"), "MOCK::UPDATED");
        Click(fixture, "Update workspace hardware definition");
        Assert.Equal(definition.Id, Assert.Single(vm.HardwareDefinitions).Id);
        Assert.Equal("MOCK::GLOBAL", vm.SelectedInstrument!.VisaAddress);
        vm.UndoWorkspace(); Assert.Equal("MOCK::GLOBAL", Assert.Single(vm.HardwareDefinitions).Address);
        vm.RedoWorkspace(); Assert.Equal("MOCK::UPDATED", Assert.Single(vm.HardwareDefinitions).Address);
        Click(fixture, "Review definition removal"); var dialog = Assert.Single(window.OwnedWindows);
        Assert.Contains("one", string.Join("\n", dialog.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text)));
        AuthoringUiFixture.Click(fixture.Control<Button>("Remove hardware definition", dialog));
        Assert.Empty(vm.HardwareDefinitions); Assert.Contains(vm.SelectedProgram.Instruments, i => i.SlotName == "BENCH");
        vm.UndoWorkspace(); Assert.Equal(definition.Id, Assert.Single(vm.HardwareDefinitions).Id);
        Assert.True(vm.SaveAll().Succeeded);
        var reopened = new AuthoringWorkspaceViewModel(preferences: fixture.Preferences); reopened.Open(fixture.WorkspaceRoot);
        Assert.Equal(definition.Id, Assert.Single(reopened.HardwareDefinitions).Id);
        Assert.Equal("MOCK::UPDATED", Assert.Single(reopened.HardwareDefinitions).Address);
        Assert.Contains(reopened.Programs.Single(p => p.PlanId == "one").Instruments, i => i.SlotName == "BENCH" && i.VisaAddress == "MOCK::GLOBAL");
        Assert.DoesNotContain(reopened.Programs.Single(p => p.PlanId == "two").Instruments, i => i.SlotName == "BENCH");
    }

    [AvaloniaFact]
    public async Task Adapter_configuration_rejection_and_workspace_catalog_creation_do_not_change_program_membership()
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true); var window = fixture.Show(); fixture.OpenRememberedWorkspace();
        await fixture.ViewModel.WaitForEnvironmentInspectionAsync();
        AuthoringUiFixture.Drain(); var vm = fixture.ViewModel;
        window.FindControl<TabControl>("WorkspaceTabs")!.SelectedIndex = 6; AuthoringUiFixture.Drain();
        var before = vm.SelectedProgram;
        fixture.Type(fixture.Control<TextBox>("New required field"), "fixtureId"); Click(fixture, "Add required field");
        Assert.Same(before, vm.SelectedProgram); Assert.Contains("fixtureId", vm.RequiredFieldOptions);
        fixture.Type(fixture.Control<TextBox>("New hardware definition name"), "BAD");
        fixture.Type(fixture.Control<TextBox>("Hardware adapter address"), "MOCK::BAD");
        fixture.Type(fixture.Control<TextBox>("Hardware adapter timeout"), "100");
        Click(fixture, "Add workspace hardware definition");
        Assert.Contains("does not support", vm.Error); Assert.Empty(vm.HardwareDefinitions); Assert.Same(before, vm.SelectedProgram);
    }

    [AvaloniaFact]
    public async Task Changing_visible_adapter_to_current_library_roundtrips_lifecycle_type_address_and_configuration()
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        var manifest = AuthoringWorkspaceLoader.Load(fixture.WorkspaceRoot).Manifest;
        manifest.Dependencies.Add(new AuthoringPackageDependency { Package = AuthoringInstrumentCatalog.LibraryPackage, Version = HardwareTest.OpenTap.Host.PublishedInstrumentComponents.BundledVersion });
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, "authoring.json"),
            System.Text.Json.JsonSerializer.Serialize(manifest, AuthoringJsonContext.Default.AuthoringManifest));
        var window = fixture.Show(); fixture.OpenRememberedWorkspace();
        await fixture.ViewModel.WaitForEnvironmentInspectionAsync();
        AuthoringUiFixture.Drain(); var vm = fixture.ViewModel;
        CurrentHardwareUiFixture.Prepare(fixture);
        await fixture.ViewModel.WaitForEnvironmentInspectionAsync();
        AuthoringUiFixture.Drain();
        _ = vm.InitializePlan(new("physical") { Instruments = [new("DMM", typeof(OpenTap.Plugins.Basic.MockDmmInstrument).FullName!, "MOCK::0")], IdentityInstrumentSlot = "DMM" });
        await vm.WaitForEnvironmentInspectionAsync();
        AuthoringUiFixture.Drain();
        window.FindControl<TabControl>("WorkspaceTabs")!.SelectedIndex = 1; AuthoringUiFixture.Drain();
        Click(fixture, "Load selected binding");
        var selected = AuthoringInstrumentCatalog.All.Single(a => a.TypeId == global::HardwareTest.OpenTap.Plugins.Instruments.DeviceDriverCatalog.RegisteredTypeId);
        fixture.Control<ComboBox>("Hardware adapter type").SelectedItem = selected; AuthoringUiFixture.Drain();
        fixture.Control<ComboBox>("Edit device model").SelectedItem = vm.DeviceDriverChoices.Single(driver => driver.Id == "keysight.34461a");
        fixture.Type(fixture.Control<TextBox>("Confirmed device outputs"), "none");
        fixture.Type(fixture.Control<TextBox>("Hardware adapter address"), "TCPIP::192.0.2.1::INSTR");
        fixture.Type(fixture.Control<TextBox>("Hardware adapter timeout"), "1234");
        Click(fixture, "Review binding change"); var dialog = Assert.Single(window.OwnedWindows);
        AuthoringUiFixture.Click(fixture.Control<Button>("Apply reviewed binding", dialog));
        Assert.Equal(selected.TypeId, vm.SelectedInstrument!.TypeId);
        Assert.Equal("1234", vm.SelectedInstrument.Settings["IoTimeoutMilliseconds"]);
        Assert.True(vm.SaveAll().Succeeded);
        var reopened = new AuthoringWorkspaceViewModel(preferences: fixture.Preferences); reopened.Open(fixture.WorkspaceRoot); reopened.OpenTapHomeOverride = vm.OpenTapHomeOverride; reopened.SelectProgram("physical");
        Assert.Equal(selected.TypeId, reopened.SelectedInstrument!.TypeId);
        Assert.Equal("TCPIP::192.0.2.1::INSTR", reopened.SelectedInstrument.VisaAddress);
        Assert.Equal("1234", reopened.SelectedInstrument.Settings["IoTimeoutMilliseconds"]);
        Assert.Equal("keysight.34461a", reopened.SelectedInstrument.Settings["DriverId"]);
        Assert.Equal("none", reopened.SelectedInstrument.Settings["Outputs"]);
        Assert.Equal("DMM", reopened.InstrumentSlots.Single());
    }

    [AvaloniaFact]
    public async Task Bound_hardware_package_status_refreshes_with_selected_home_and_same_home_is_noop()
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        WritePackagePayload(Path.Combine(fixture.WorkspaceRoot, OpenTapHomeBootstrapper.DefaultHomeRelativePath),
            AuthoringInstrumentCatalog.All.Single(a => a.RequiredPackage == "HardwareTest Basic"), includePayload: true);
        var window = fixture.Show(); fixture.OpenRememberedWorkspace();
        await fixture.ViewModel.WaitForEnvironmentInspectionAsync();
        AuthoringUiFixture.Drain();
        window.FindControl<TabControl>("WorkspaceTabs")!.SelectedIndex = 1; AuthoringUiFixture.Drain();
        var vm = fixture.ViewModel;
        var program = vm.SelectedProgram;
        var table = fixture.Control<ItemsControl>("Hardware binding table");
        var availableRows = table.ItemsSource;
        Assert.Contains(table.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "HardwareTest Basic: available");

        var missingHome = Path.Combine(fixture.WorkspaceRoot, "missing-home");
        vm.OpenTapHomeOverride = missingHome; AuthoringUiFixture.Drain();
        await fixture.ViewModel.WaitForEnvironmentInspectionAsync();
        AuthoringUiFixture.Drain();
        var missingRows = table.ItemsSource;
        Assert.NotSame(availableRows, missingRows);
        ExpandPackageDetails(table);
        Assert.Contains(table.GetVisualDescendants().OfType<TextBlock>(), text => text.Text?.Contains("package metadata", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(table.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "HardwareTest Basic: available");

        vm.OpenTapHomeOverride = " " + missingHome + " "; AuthoringUiFixture.Drain();
        await fixture.ViewModel.WaitForEnvironmentInspectionAsync();
        AuthoringUiFixture.Drain();
        Assert.Same(missingRows, table.ItemsSource);
        vm.OpenTapHomeOverride = string.Empty; AuthoringUiFixture.Drain();
        await fixture.ViewModel.WaitForEnvironmentInspectionAsync();
        AuthoringUiFixture.Drain();
        Assert.NotSame(missingRows, table.ItemsSource);
        Assert.Contains(table.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "HardwareTest Basic: available");
        Assert.Same(program, vm.SelectedProgram);
        Assert.False(vm.HasUnsavedChanges);
    }

    [AvaloniaTheory]
    [InlineData("HardwareTest Basic", "missing metadata")]
    [InlineData("HardwareTest Basic", "missing payload")]
    [InlineData("HardwareTest Basic", "valid")]
    [InlineData("InstrumentComponents.OpenTap", "missing metadata")]
    [InlineData("InstrumentComponents.OpenTap", "missing payload")]
    [InlineData("InstrumentComponents.OpenTap", "valid")]
    public async Task Bound_hardware_table_inspects_workspace_default_home_when_override_is_empty(string package, string state)
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        if (package == AuthoringInstrumentCatalog.LibraryPackage) CurrentHardwareUiFixture.Discover(fixture);
        var adapter = AuthoringInstrumentCatalog.All.Single(a => package == AuthoringInstrumentCatalog.LibraryPackage ? a.TypeId == CurrentHardwareUiFixture.TypeId : a.RequiredPackage == package);
        var defaultHome = Path.Combine(fixture.WorkspaceRoot, OpenTapHomeBootstrapper.DefaultHomeRelativePath);
        if (state != "missing metadata") WritePackagePayload(defaultHome, adapter, includePayload: state == "valid");
        if (package == AuthoringInstrumentCatalog.LibraryPackage)
        {
            var manifest = AuthoringWorkspaceLoader.Load(fixture.WorkspaceRoot).Manifest;
            manifest.Dependencies.Add(new AuthoringPackageDependency { Package = package, Version = HardwareTest.OpenTap.Host.PublishedInstrumentComponents.BundledVersion });
            File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, "authoring.json"),
                System.Text.Json.JsonSerializer.Serialize(manifest, AuthoringJsonContext.Default.AuthoringManifest));
        }
        var window = fixture.Show(); fixture.OpenRememberedWorkspace();
        await fixture.ViewModel.WaitForEnvironmentInspectionAsync();
        AuthoringUiFixture.Drain();
        var vm = fixture.ViewModel;
        if (package == AuthoringInstrumentCatalog.LibraryPackage)
        {
            // A discovered library adapter remains visible while this home reports missing payloads.
            vm.NewInstrumentSlot = "SUPPLY"; vm.SelectedNewInstrumentType = adapter; vm.NewInstrumentVisa = "TCPIP::192.0.2.1::INSTR";
            vm.ReplaceSelected(vm.SelectedProgram! with { Instruments = [new("SUPPLY", adapter.TypeId, "TCPIP::192.0.2.1::INSTR")] });
        }
        window.FindControl<TabControl>("WorkspaceTabs")!.SelectedIndex = 1; AuthoringUiFixture.Drain();
        Assert.Equal(string.Empty, vm.OpenTapHomeOverride);
        var table = fixture.Control<ItemsControl>("Hardware binding table");
        var row = Assert.IsType<AuthoringHardwareRow>(Assert.Single(table.Items));
        Assert.Contains(table.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == row.PackageSummary);
        var status = row.PackageStatus;
        if (row.HasPackageDetails)
        {
            ExpandPackageDetails(table);
            Assert.Contains(table.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == status);
        }
        if (state == "valid")
        {
            Assert.Equal(package + ": available", status);
        }
        else
        {
            Assert.Contains(Path.GetFullPath(defaultHome), status);
            Assert.Contains(state == "missing metadata" ? "package metadata is missing" : "missing", status);
            Assert.NotEqual(package + ": available", status);
        }
    }

    [AvaloniaFact]
    public async Task Bound_hardware_table_prefers_valid_override_to_missing_workspace_default_home()
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        var adapter = AuthoringInstrumentCatalog.All.Single(a => a.RequiredPackage == "HardwareTest Basic");
        var overrideHome = Path.Combine(fixture.WorkspaceRoot, "selected-home");
        WritePackagePayload(overrideHome, adapter, includePayload: true);
        var window = fixture.Show(); fixture.OpenRememberedWorkspace();
        await fixture.ViewModel.WaitForEnvironmentInspectionAsync();
        AuthoringUiFixture.Drain();
        window.FindControl<TabControl>("WorkspaceTabs")!.SelectedIndex = 1; AuthoringUiFixture.Drain();
        var table = fixture.Control<ItemsControl>("Hardware binding table");
        ExpandPackageDetails(table);
        Assert.Contains(table.GetVisualDescendants().OfType<TextBlock>(), text => text.Text?.Contains("package metadata is missing", StringComparison.Ordinal) == true);
        fixture.ViewModel.OpenTapHomeOverride = overrideHome; AuthoringUiFixture.Drain();
        await fixture.ViewModel.WaitForEnvironmentInspectionAsync();
        AuthoringUiFixture.Drain();
        Assert.Contains(table.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "HardwareTest Basic: available");
        fixture.ViewModel.OpenTapHomeOverride = string.Empty; AuthoringUiFixture.Drain();
        await fixture.ViewModel.WaitForEnvironmentInspectionAsync();
        AuthoringUiFixture.Drain();
        ExpandPackageDetails(table);
        Assert.Contains(table.GetVisualDescendants().OfType<TextBlock>(), text => text.Text?.Contains("package metadata is missing", StringComparison.Ordinal) == true);
    }

    private static void ExpandPackageDetails(ItemsControl table)
    {
        var details = Assert.Single(table.GetVisualDescendants().OfType<Expander>(), item => Equals(item.Header, "Package details"));
        details.IsExpanded = true;
        AuthoringUiFixture.Drain();
    }

    private static void WritePackagePayload(string home, AuthoringInstrumentAdapter adapter, bool includePayload)
    {
        if (AuthoringInstrumentCatalog.IsLibrary(adapter.TypeId))
        {
            CurrentHardwareUiFixture.WritePackage(home, includePayload);
            return;
        }
        var directory = Path.Combine(home, "Packages", adapter.RequiredPackage);
        _ = Directory.CreateDirectory(directory);
        var files = new[] { adapter.AssemblyFile }.Concat(adapter.RequiredPayloadFiles).Distinct().ToArray();
        new System.Xml.Linq.XElement("Package", new System.Xml.Linq.XAttribute("Name", adapter.RequiredPackage),
            new System.Xml.Linq.XElement("Files", files.Select(file => new System.Xml.Linq.XElement("File", new System.Xml.Linq.XAttribute("Path", file)))))
            .Save(Path.Combine(directory, "package.xml"));
        if (includePayload)
            foreach (var file in files) File.Copy(Path.Combine(AppContext.BaseDirectory, file), Path.Combine(directory, file));
    }

    private static void Click(AuthoringUiFixture fixture, string name)
    {
        var button = fixture.Control<Button>(name); button.BringIntoView(); AuthoringUiFixture.Drain(); AuthoringUiFixture.Click(button);
    }
}
