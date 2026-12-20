using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using HardwareTest.OpenTap.Host;
using Xunit;

namespace HardwareTest.Authoring.UI.Tests;

public sealed class AuthoringPlanInitializationTests
{
    [AvaloniaTheory]
    [InlineData("hidden", false, false)]
    [InlineData("replaced", false, false)]
    [InlineData("session", false, false)]
    [InlineData("hidden", true, false)]
    [InlineData("replaced", true, false)]
    [InlineData("session", true, false)]
    [InlineData("hidden", true, true)]
    [InlineData("replaced", true, true)]
    [InlineData("session", true, true)]
    public void Pending_initialization_cannot_publish_or_skip_after_initiating_owner_changes(string boundary, bool guided, bool skip)
    {
        using var fixture = Loaded(); var owner = fixture.Window!;
        AuthoringUiFixture.Click(fixture.Control<Button>(guided ? "Start guided voltage test" : "New test plan"));
        var dialog = AuthoringInitializationFixture.AdvancedPlan(fixture);
        fixture.Control<TextBox>("Stable plan ID", dialog).Text = "stale-owner"; AuthoringUiFixture.Drain();
        if (!skip)
        {
            for (var stage = 0; stage < 5; stage++)
            {
                AuthoringUiFixture.Click(fixture.Control<Button>("Next", dialog));
                Assert.Equal("", fixture.Control<TextBlock>("Initialization error", dialog).Text);
            }
        }

        var button = fixture.Control<Button>(skip ? "Skip optional guidance" : "Create test plan", dialog);
        Assert.True(button.IsEffectivelyVisible); Assert.True(button.IsEnabled);
        var bytes = Directory.EnumerateFiles(fixture.WorkspaceRoot, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
        var preferences = File.ReadAllBytes(fixture.Preferences.FilePath);
        var plans = fixture.ViewModel.Programs.Select(program => program.PlanId).ToArray();
        if (boundary == "hidden") owner.Hide();
        else if (boundary == "replaced") owner.DataContext = new AuthoringWorkspaceViewModel();
        else fixture.ViewModel.CommitOpen(fixture.ViewModel.PrepareOpen(fixture.WorkspaceRoot), discardUnsavedChanges: true);
        // Deliver the pending action from the previously shown form after its owner changes.
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); AuthoringUiFixture.Drain();
        Assert.Equal(plans, fixture.ViewModel.Programs.Select(program => program.PlanId));
        Assert.False(new AuthoringDocumentStore(fixture.WorkspaceRoot).Load("stale-owner").Exists);
        Assert.False(fixture.ViewModel.SkipGuidance); Assert.False(dialog.SkipGuidanceRequested);
        Assert.Equal(preferences, File.ReadAllBytes(fixture.Preferences.FilePath));
        Assert.Equal(bytes.Keys.Order(), Directory.EnumerateFiles(fixture.WorkspaceRoot, "*", SearchOption.AllDirectories).Order());
        foreach (var file in bytes) Assert.Equal(file.Value, File.ReadAllBytes(file.Key));
        dialog.Close(false); owner.DataContext = fixture.ViewModel;
        if (boundary == "hidden") owner.Show();
    }

    [AvaloniaFact]
    public void Compact_command_entry_label_fits_and_actual_click_opens_palette_at_large_text_scale()
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        var window = fixture.Show(960, 600); window.FontSize = 20; window.SetRenderScaling(1.5);
        fixture.OpenRememberedWorkspace(); AuthoringUiFixture.Drain();
        var command = fixture.Control<Button>("Command palette");
        ResponsiveActionLabelTests.LabelFits(command, window); Assert.True(command.Bounds.Height >= 32);
        var center = command.TranslatePoint(new Point(command.Bounds.Width / 2, command.Bounds.Height / 2), window)!.Value;
        window.MouseDown(center, MouseButton.Left); window.MouseUp(center, MouseButton.Left); AuthoringUiFixture.Drain();
        var palette = Assert.Single(window.OwnedWindows); Assert.True(fixture.Control<ListBox>("Authoring commands", palette).ItemCount > 0);
        AuthoringUiFixture.Click(Assert.Single(palette.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "Cancel")));
        Assert.Empty(window.OwnedWindows);
        Assert.False(fixture.ViewModel.HasUnsavedChanges);
    }

    [AvaloniaFact]
    public void Windows_case_alias_destination_in_actual_wizard_creates_saves_and_reopens()
    {
        if (!OperatingSystem.IsWindows()) return; // Actual Windows filesystem semantics run in Windows CI.
        using var fixture = Loaded();
        AuthoringUiFixture.Click(fixture.Control<Button>("New test plan"));
        var dialog = AuthoringInitializationFixture.AdvancedPlan(fixture);
        Type(fixture, dialog, "Stable plan ID", "case-alias");
        var path = fixture.Control<TextBox>("Draft destination", dialog).Text!;
        var alias = (char.IsUpper(path[0]) ? char.ToLowerInvariant(path[0]) : char.ToUpperInvariant(path[0])) + path[1..];
        Assert.NotEqual(path, alias); Type(fixture, dialog, "Draft destination", alias);
        Next(fixture, dialog, "Starting point"); Next(fixture, dialog, "Hardware"); Next(fixture, dialog, "Setup and cleanup");
        Next(fixture, dialog, "First measurement and criterion"); Next(fixture, dialog, "Review and create");
        AuthoringUiFixture.Click(fixture.Control<Button>("Create test plan", dialog));
        Assert.Empty(fixture.Window!.OwnedWindows); Assert.Equal("case-alias", fixture.ViewModel.SelectedProgram!.PlanId);
        Assert.True(File.Exists(path)); Assert.False(fixture.ViewModel.HasUnsavedChanges);
        fixture.ViewModel.SaveProgram("case-alias"); fixture.ViewModel.Open(fixture.WorkspaceRoot); fixture.ViewModel.SelectProgram("case-alias"); AuthoringUiFixture.Drain();
        Assert.Equal("case-alias", fixture.ViewModel.SelectedProgram!.PlanId); Assert.False(fixture.ViewModel.HasUnsavedChanges);
    }

    [AvaloniaFact]
    public async Task Programs_entry_walks_all_six_stages_preserves_incomplete_text_and_opens_normal_document()
    {
        using var fixture = Loaded();
        AuthoringUiFixture.Click(fixture.Control<Button>("New test plan"));
        var dialog = AuthoringInitializationFixture.AdvancedPlan(fixture);
        Type(fixture, dialog, "Plan display name", "Rail checks");
        Type(fixture, dialog, "Stable plan ID", "rail-checks");
        Type(fixture, dialog, "Device family", "board-x");
        Assert.Contains("rail-checks.authoring.json", fixture.Control<TextBox>("Draft destination", dialog).Text);
        Next(fixture, dialog, "Starting point");
        Assert.True(fixture.Control<ComboBox>("Starting point", dialog).IsFocused);
        fixture.Control<ComboBox>("Starting point", dialog).SelectedIndex = 1;
        Next(fixture, dialog, "Hardware");
        Assert.Equal(0, fixture.Control<ComboBox>("Hardware choice", dialog).SelectedIndex);
        Next(fixture, dialog, "Setup and cleanup");
        Type(fixture, dialog, "Required operator fields", "fixtureId");
        Type(fixture, dialog, "Fixture confirmation", "Fixture seated?");
        Type(fixture, dialog, "Fixture input field", "fixtureId");
        Next(fixture, dialog, "First measurement and criterion");
        Type(fixture, dialog, "Output channel", "rail.voltage");
        Type(fixture, dialog, "Sample count", "pending");
        Next(fixture, dialog, "Review and create");
        var review = fixture.Control<TextBlock>("Initialization review", dialog).Text;
        Assert.Contains("board-x", review); Assert.Contains("fixtureId", review); Assert.Contains("pending", review);
        Assert.False(new AuthoringDocumentStore(fixture.WorkspaceRoot).Load("rail-checks").Exists);
        AuthoringUiFixture.Click(fixture.Control<Button>("Create test plan", dialog));
        Assert.Empty(fixture.Window!.OwnedWindows); Assert.Equal("rail-checks", fixture.ViewModel.SelectedProgram!.PlanId);
        Assert.Empty(fixture.ViewModel.SelectedProgram.Instruments); _ = Assert.NotNull(fixture.ViewModel.SelectedSequence?.NodeId);
        Assert.False(fixture.ViewModel.HasUnsavedChanges, $"Dirty: {string.Join(", ", fixture.ViewModel.DirtyPrograms)}; catalog: {fixture.ViewModel.WorkspaceCatalogDirty}"); Assert.True(fixture.ViewModel.HasUncompiledSources);
        await fixture.WaitForReadinessAsync(); Assert.Contains(fixture.ViewModel.EditingIssues, issue => issue.Code == "MISSING_INSTRUMENT_BINDING");
        var id = fixture.ViewModel.SelectedSequence!.NodeId;
        fixture.ViewModel.DisplayName = "Edited"; Assert.True(fixture.ViewModel.CanUndo); fixture.ViewModel.Undo(); Assert.False(fixture.ViewModel.HasUnsavedChanges);
        fixture.ViewModel.Open(fixture.WorkspaceRoot); fixture.ViewModel.SelectProgram("rail-checks");
        Assert.Equal(id, Assert.Single(fixture.ViewModel.SelectedProgram!.Measure).NodeId);
        Assert.Contains("pending", fixture.ViewModel.SelectedProgram.AuthoringState.IncompleteNumericText.Values);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Command_entry_and_cancel_never_publish_or_mutate_programs(bool reviewFirst)
    {
        using var fixture = Loaded(); var before = fixture.ViewModel.Programs.ToArray();
        AuthoringUiFixture.Click(fixture.Control<Button>("Command palette"));
        var palette = Assert.Single(fixture.Window!.OwnedWindows);
        fixture.Control<TextBox>("Search commands", palette).Text = "New test plan"; AuthoringUiFixture.Drain();
        AuthoringUiFixture.Click(palette.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Run command")));
        var dialog = AuthoringInitializationFixture.AdvancedPlan(fixture);
        if (reviewFirst) for (var stage = 0; stage < 5; stage++) AuthoringUiFixture.Click(fixture.Control<Button>("Next", dialog));
        AuthoringUiFixture.Click(fixture.Control<Button>("Cancel", dialog));
        Assert.Empty(fixture.Window!.OwnedWindows); Assert.Equal(before, fixture.ViewModel.Programs);
        Assert.Empty(new AuthoringDocumentStore(fixture.WorkspaceRoot).ListDocumentIds());
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shutdown_checkbox_review_and_created_compiled_plan_keep_the_same_policy(bool enabled)
    {
        using var fixture = Loaded(); AuthoringUiFixture.Click(fixture.Control<Button>("New test plan"));
        var dialog = AuthoringInitializationFixture.AdvancedPlan(fixture);
        Type(fixture, dialog, "Stable plan ID", "shutdown-choice"); Next(fixture, dialog, "Starting point");
        fixture.Control<ComboBox>("Starting point", dialog).SelectedIndex = 2; Next(fixture, dialog, "Hardware");
        Next(fixture, dialog, "Setup and cleanup"); fixture.Control<CheckBox>("Check instrument identity", dialog).IsChecked = true;
        fixture.Control<CheckBox>("Safe shutdown selected resources", dialog).IsChecked = enabled;
        Assert.StartsWith(enabled ? "Generated cleanup slots: DMM" : "Generated cleanup slots: disabled", fixture.Control<TextBlock>("Shutdown coverage", dialog).Text);
        Next(fixture, dialog, "First measurement and criterion"); Next(fixture, dialog, "Review and create");
        var shutdown = fixture.Control<TextBlock>("Initialization review", dialog).Text!.Split('\n').Single(line => line.Contains("shutdown:", StringComparison.Ordinal));
        AuthoringUiFixture.Click(fixture.Control<Button>("Create test plan", dialog));
        var vm = fixture.ViewModel; Assert.Equal(enabled, vm.SelectedProgram!.Cleanup.IncludeSafeShutdown);
        Assert.Equal(["DMM"], vm.SelectedProgram.Cleanup.InstrumentSlots); Assert.Equal(enabled ? true : null, vm.SelectedProgram.Sidecar.IncludeSafeShutdown);
        vm.Apply(); var path = vm.Workspace!.TapPlanPaths.Single(path => Path.GetFileNameWithoutExtension(path) == "shutdown-choice");
        Assert.Equal(enabled, XDocument.Load(path).Descendants("TestStep").Any(step => ((string?)step.Attribute("type"))?.Contains("SafeShutdownStep", StringComparison.Ordinal) == true));
        vm.Open(fixture.WorkspaceRoot); vm.SelectProgram("shutdown-choice"); Assert.Equal(enabled, vm.SelectedProgram!.Cleanup.IncludeSafeShutdown);
        Assert.Equal(["DMM"], vm.SelectedProgram.Cleanup.InstrumentSlots);
        if (enabled)
        {
            Assert.Contains("DMM", shutdown);
        }
        else { Assert.Contains("shutdown: disabled", shutdown); Assert.DoesNotContain("DMM", shutdown); }
    }

    [AvaloniaFact]
    public void Explicit_demo_and_criterion_review_shows_mock_shutdown_and_valid_criterion_choices()
    {
        using var fixture = Loaded(); AuthoringUiFixture.Click(fixture.Control<Button>("New test plan"));
        var dialog = AuthoringInitializationFixture.AdvancedPlan(fixture);
        Type(fixture, dialog, "Stable plan ID", "demo-task");
        Next(fixture, dialog, "Starting point"); fixture.Control<ComboBox>("Starting point", dialog).SelectedIndex = 2;
        Next(fixture, dialog, "Hardware"); Assert.Contains("Mock DMM", fixture.Control<ComboBox>("Hardware choice", dialog).SelectedItem!.ToString());
        Assert.Contains("Mock DMM", fixture.Control<TextBlock>("Hardware readiness", dialog).Text);
        Next(fixture, dialog, "Setup and cleanup"); fixture.Control<CheckBox>("Check instrument identity", dialog).IsChecked = true;
        Assert.Contains("DMM", fixture.Control<TextBlock>("Shutdown coverage", dialog).Text);
        Next(fixture, dialog, "First measurement and criterion"); fixture.Control<CheckBox>("Mean greater than or equal criterion", dialog).IsChecked = true;
        Type(fixture, dialog, "Pass threshold", "1.25"); Type(fixture, dialog, "Output channel", "rail.mean");
        Next(fixture, dialog, "Review and create"); Assert.Contains("Mock DMM", fixture.Control<TextBlock>("Initialization review", dialog).Text);
        Assert.Contains("DemoVoltageTask", fixture.Control<TextBlock>("Initialization review", dialog).Text);
        Assert.Contains("rail.mean", fixture.Control<TextBlock>("Initialization review", dialog).Text); Assert.Contains("1.25", fixture.Control<TextBlock>("Initialization review", dialog).Text);
        AuthoringUiFixture.Click(fixture.Control<Button>("Create test plan", dialog));
        var draft = fixture.ViewModel.SelectedProgram!; Assert.Equal("DMM", Assert.Single(draft.Instruments).SlotName);
        _ = Assert.Single(draft.Setup.OfType<IdentitySetup>()); Assert.Equal(["DMM"], draft.Cleanup.InstrumentSlots);
        var section = Assert.IsType<SectionNode>(Assert.Single(draft.Measure));
        Assert.Equal("Measure", section.Name);
        var metric = Assert.IsType<MetricNode>(Assert.Single(section.Children)); Assert.Equal("rail.mean", metric.Metric.ChannelKey); Assert.Equal(1.25, metric.Metric.Limits!.Threshold);
        Assert.False(File.Exists(Path.Combine(fixture.WorkspaceRoot, "demo-task.TapPlan")));
    }

    [AvaloniaFact]
    public void Keyboard_command_and_optional_task_measurement_can_be_cancelled_or_saved_without_mock()
    {
        using var fixture = Loaded();
        fixture.Window!.KeyPress(Key.P, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.P, null); AuthoringUiFixture.Drain();
        var palette = Assert.Single(fixture.Window!.OwnedWindows);
        fixture.Control<TextBox>("Search commands", palette).Text = "New test plan"; AuthoringUiFixture.Drain();
        AuthoringUiFixture.Click(palette.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Run command")));
        var dialog = AuthoringInitializationFixture.AdvancedPlan(fixture);
        Type(fixture, dialog, "Stable plan ID", "optional-task"); Next(fixture, dialog, "Starting point");
        fixture.Control<ComboBox>("Starting point", dialog).SelectedIndex = 1;
        Next(fixture, dialog, "Hardware"); Next(fixture, dialog, "Setup and cleanup"); Next(fixture, dialog, "First measurement and criterion");
        fixture.Control<CheckBox>("Include first measurement", dialog).IsChecked = false;
        Next(fixture, dialog, "Review and create"); Assert.Contains("VoltageTask", fixture.Control<TextBlock>("Initialization review", dialog).Text);
        AuthoringUiFixture.Click(fixture.Control<Button>("Create test plan", dialog));
        var section = Assert.IsType<SectionNode>(Assert.Single(fixture.ViewModel.SelectedProgram!.Measure));
        Assert.Equal("Measure", section.Name); Assert.Empty(section.Children);
        Assert.Empty(fixture.ViewModel.SelectedProgram.Instruments); Assert.False(fixture.ViewModel.HasUnsavedChanges);
        AuthoringUiFixture.Click(fixture.Control<Button>("New test plan")); dialog = AuthoringInitializationFixture.AdvancedPlan(fixture);
        dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); AuthoringUiFixture.Drain();
        Assert.Empty(fixture.Window!.OwnedWindows); Assert.Equal(["optional-task"], new AuthoringDocumentStore(fixture.WorkspaceRoot).ListDocumentIds());
    }

    [AvaloniaTheory]
    [InlineData(null, " +5000 ", "5000")]
    [InlineData(null, "  ", null)]
    [InlineData("99", "+100", "100")]
    [InlineData("120001", "120000 ", "120000")]
    public async Task New_plan_timeout_rejects_invalid_limits_and_saves_only_explicit_normalized_values(
        string? invalid, string input, string? expected)
    {
        using var fixture = Loaded();
        await fixture.WaitForReadinessAsync();
        CurrentHardwareUiFixture.Prepare(fixture);
        await fixture.WaitForReadinessAsync();
        AuthoringUiFixture.Click(fixture.Control<Button>("New test plan"));
        var dialog = AuthoringInitializationFixture.AdvancedPlan(fixture);
        Type(fixture, dialog, "Stable plan ID", "plan-timeout");
        Next(fixture, dialog, "Starting point");
        Next(fixture, dialog, "Hardware");
        var hardware = fixture.Control<ComboBox>("Hardware choice", dialog);
        hardware.SelectedItem = hardware.Items.Single(item => item!.ToString()!.StartsWith("Create Rigol Technologies DP832", StringComparison.Ordinal));
        Type(fixture, dialog, "Instrument address", "TCPIP::192.0.2.9::INSTR");
        var store = new AuthoringDocumentStore(fixture.WorkspaceRoot);
        const string field = "Instrument I/O timeout ms";
        if (invalid is not null)
        {
            Type(fixture, dialog, field, invalid);
            Type(fixture, dialog, "Instrument slot", "Supply");
            AuthoringUiFixture.Click(fixture.Control<Button>("Next", dialog));
            Assert.Contains("between 100 and 120000 milliseconds", fixture.Control<TextBlock>("Initialization error", dialog).Text);
            Assert.Equal(invalid, fixture.Control<TextBox>(field, dialog).Text);
            Assert.True(fixture.Control<TextBox>(field, dialog).IsFocused);
            Assert.False(store.Load("plan-timeout").Exists);
        }

        Type(fixture, dialog, field, input);
        Next(fixture, dialog, "Setup and cleanup");
        Next(fixture, dialog, "First measurement and criterion");
        Next(fixture, dialog, "Review and create");
        AuthoringUiFixture.Click(fixture.Control<Button>("Create test plan", dialog));
        Assert.Empty(fixture.Window!.OwnedWindows);
        var saved = Assert.Single(store.Load("plan-timeout").Document!.ToDraft().Instruments);
        Assert.Equal(expected, saved.Settings.GetValueOrDefault("IoTimeoutMilliseconds"));
    }

    [AvaloniaFact]
    public async Task Missing_mock_package_remains_visible_in_review_and_saved_reopened_draft()
    {
        using var fixture = Loaded();
        fixture.ViewModel.OpenTapHomeOverride = Path.Combine(fixture.WorkspaceRoot, "missing-home");
        AuthoringUiFixture.Click(fixture.Control<Button>("New test plan"));
        var dialog = AuthoringInitializationFixture.AdvancedPlan(fixture);
        Type(fixture, dialog, "Stable plan ID", "mock-voltage"); Next(fixture, dialog, "Starting point");
        fixture.Control<ComboBox>("Starting point", dialog).SelectedIndex = 1;
        Next(fixture, dialog, "Hardware"); fixture.Control<ComboBox>("Hardware choice", dialog).SelectedItem = fixture.Control<ComboBox>("Hardware choice", dialog).Items.Single(item => item!.ToString()!.Contains("Create Mock DMM", StringComparison.Ordinal));
        Type(fixture, dialog, "Instrument address", "MOCK::BENCH");
        Assert.Contains("Mock DMM", fixture.Control<TextBlock>("Hardware readiness", dialog).Text);
        Next(fixture, dialog, "Setup and cleanup"); fixture.Control<CheckBox>("Check instrument identity", dialog).IsChecked = true;
        Next(fixture, dialog, "First measurement and criterion"); Next(fixture, dialog, "Review and create");
        Assert.Contains("'HardwareTest Basic' is unavailable", fixture.Control<TextBlock>("Initialization review", dialog).Text);
        AuthoringUiFixture.Click(fixture.Control<Button>("Create test plan", dialog));
        var instrument = Assert.Single(fixture.ViewModel.SelectedProgram!.Instruments);
        Assert.Equal("MOCK::BENCH", instrument.VisaAddress);
        Assert.Equal("Mock DMM", AuthoringInstrumentCatalog.All.Single(adapter => adapter.TypeId == instrument.TypeId).DisplayName);
        await fixture.WaitForReadinessAsync(); Assert.Contains(fixture.ViewModel.EditingIssues, issue => issue.Code == "INSTRUMENT_UNAVAILABLE");
        Assert.False(fixture.ViewModel.HasUnsavedChanges);
        fixture.ViewModel.Open(fixture.WorkspaceRoot); fixture.ViewModel.SelectProgram("mock-voltage");
        await fixture.WaitForReadinessAsync(); Assert.Contains(fixture.ViewModel.EditingIssues, issue => issue.Code == "INSTRUMENT_UNAVAILABLE");
        var reopened = Assert.Single(fixture.ViewModel.SelectedProgram!.Instruments);
        Assert.Equal(instrument.TypeId, reopened.TypeId); Assert.Equal(instrument.SlotName, reopened.SlotName);
        Assert.Equal(instrument.VisaAddress, reopened.VisaAddress); Assert.Equal(instrument.Settings, reopened.Settings);
    }

    [AvaloniaFact]
    public async Task Invalid_home_is_visible_in_shown_review_and_does_not_block_empty_creation_save_or_reopen()
    {
        using var fixture = Loaded(); var vm = fixture.ViewModel;
        vm.OpenTapHomeOverride = "invalid\0home"; await fixture.WaitForReadinessAsync(); AuthoringUiFixture.Drain();
        AuthoringUiFixture.Click(fixture.Control<Button>("New test plan"));
        var dialog = AuthoringInitializationFixture.AdvancedPlan(fixture);
        Type(fixture, dialog, "Stable plan ID", "invalid-home-empty");
        Next(fixture, dialog, "Starting point"); Next(fixture, dialog, "Hardware");
        Assert.Contains(vm.EnvironmentPathError!, fixture.Control<TextBlock>("Hardware readiness", dialog).Text);
        Next(fixture, dialog, "Setup and cleanup"); Next(fixture, dialog, "First measurement and criterion"); Next(fixture, dialog, "Review and create");
        Assert.Contains(vm.EnvironmentPathError!, fixture.Control<TextBlock>("Initialization review", dialog).Text);
        AuthoringUiFixture.Click(fixture.Control<Button>("Create test plan", dialog));
        Assert.Empty(fixture.Window!.OwnedWindows); Assert.False(vm.HasUnsavedChanges);
        Assert.Empty(vm.SelectedProgram!.Instruments);
        var section = Assert.IsType<SectionNode>(Assert.Single(vm.SelectedProgram.Measure));
        Assert.Equal("Measure", section.Name); Assert.Empty(section.Children);
        await fixture.WaitForReadinessAsync(); Assert.Contains(vm.EditingIssues, issue => issue.PlanId == "invalid-home-empty" && issue.Code == "INVALID_OPENTAP_HOME");
        Assert.NotEmpty(vm.IssuesSummary);
        vm.SaveProgram("invalid-home-empty"); vm.Open(fixture.WorkspaceRoot); vm.SelectProgram("invalid-home-empty"); AuthoringUiFixture.Drain();
        await fixture.WaitForReadinessAsync(); Assert.Contains(vm.EditingIssues, issue => issue.PlanId == "invalid-home-empty" && issue.Code == "INVALID_OPENTAP_HOME");
        _ = vm.InitializePlan(new("invalid-home-unsaved") { Instruments = [] }); vm.DisplayName = "Edited incomplete plan"; AuthoringUiFixture.Drain();
        Assert.True(vm.HasUnsavedChanges); await fixture.WaitForReadinessAsync(); Assert.Contains(vm.EditingIssues, issue => issue.PlanId == "invalid-home-unsaved" && issue.Code == "INVALID_OPENTAP_HOME");
        vm.OpenTapHomeOverride = ""; AuthoringUiFixture.Drain();
        await fixture.WaitForReadinessAsync(); Assert.DoesNotContain(vm.EditingIssues, issue => issue.Code == "INVALID_OPENTAP_HOME");
    }

    [AvaloniaFact]
    public async Task Default_home_declared_mock_payload_is_visible_in_hardware_review_and_saved_reopened_issues()
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        var workspace = AuthoringWorkspaceLoader.Load(fixture.WorkspaceRoot);
        // The fixture already declares the explicit Mock package dependency.
        AuthoringWorkspaceLoader.SaveManifest(fixture.WorkspaceRoot, workspace.Manifest);
        _ = fixture.Show(); fixture.OpenRememberedWorkspace();
        var vm = fixture.ViewModel;
        Assert.False(vm.HasUnsavedChanges); Assert.Empty(vm.OpenTapHomeOverride);
        var home = Path.GetFullPath(Path.Combine(fixture.WorkspaceRoot, OpenTapHomeBootstrapper.DefaultHomeRelativePath));
        AuthoringUiFixture.Click(fixture.Control<Button>("New test plan"));
        var dialog = AuthoringInitializationFixture.AdvancedPlan(fixture);
        Type(fixture, dialog, "Stable plan ID", "default-mock"); Next(fixture, dialog, "Starting point");
        fixture.Control<ComboBox>("Starting point", dialog).SelectedIndex = 1;
        Next(fixture, dialog, "Hardware"); fixture.Control<ComboBox>("Hardware choice", dialog).SelectedItem = fixture.Control<ComboBox>("Hardware choice", dialog).Items.Single(item => item!.ToString()!.Contains("Create Mock DMM", StringComparison.Ordinal));
        Type(fixture, dialog, "Instrument address", "MOCK::BENCH");
        var readiness = fixture.Control<TextBlock>("Hardware readiness", dialog).Text!;
        Assert.Contains("dependency declared", readiness); Assert.Contains("'HardwareTest Basic' is unavailable", readiness); Assert.Contains(home, readiness);
        Next(fixture, dialog, "Setup and cleanup"); fixture.Control<CheckBox>("Check instrument identity", dialog).IsChecked = true;
        Next(fixture, dialog, "First measurement and criterion"); Next(fixture, dialog, "Review and create");
        Assert.Contains(home, fixture.Control<TextBlock>("Initialization review", dialog).Text);
        Assert.Contains("'HardwareTest Basic' is unavailable", fixture.Control<TextBlock>("Initialization review", dialog).Text);
        AuthoringUiFixture.Click(fixture.Control<Button>("Create test plan", dialog));
        await fixture.WaitForReadinessAsync(); Assert.Contains(vm.EditingIssues, issue => issue.PlanId == "default-mock" && issue.Code == "INSTRUMENT_UNAVAILABLE");
        Assert.Contains(home, Assert.Single(vm.HardwareRows).PackageStatus);
        Assert.False(vm.HasUnsavedChanges); Assert.Empty(fixture.Window!.OwnedWindows);
        vm.SaveProgram("default-mock"); vm.Open(fixture.WorkspaceRoot); vm.SelectProgram("default-mock"); AuthoringUiFixture.Drain();
        await fixture.WaitForReadinessAsync(); Assert.Contains(vm.EditingIssues, issue => issue.PlanId == "default-mock" && issue.Code == "INSTRUMENT_UNAVAILABLE");
        Assert.Equal("MOCK::BENCH", Assert.Single(vm.SelectedProgram!.Instruments).VisaAddress);
        Assert.False(vm.HasUnsavedChanges);
        vm.OpenTapHomeOverride = Path.Combine(fixture.WorkspaceRoot, "other-missing-home"); AuthoringUiFixture.Drain();
        await fixture.WaitForReadinessAsync(); Assert.Contains(vm.EditingIssues, issue => issue.PlanId == "default-mock" && issue.Code == "INSTRUMENT_UNAVAILABLE" && issue.Message.Contains("other-missing-home", StringComparison.Ordinal));
        vm.OpenTapHomeOverride = ""; AuthoringUiFixture.Drain();
        await fixture.WaitForReadinessAsync(); Assert.Contains(vm.EditingIssues, issue => issue.PlanId == "default-mock" && issue.Code == "INSTRUMENT_UNAVAILABLE" && issue.Message.Contains(home, StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public void Opening_saved_task_preserves_implicit_enum_default_but_actual_choice_commits_and_undo_redo_restore_it()
    {
        using var fixture = Loaded();
        _ = fixture.ViewModel.InitializePlan(new PlanInitializationRequest("enum-task") { StartingPoint = PlanStartingPoint.DemoVoltageTask });
        var sequence = fixture.Control<ListBox>("Program sequence");
        sequence.SelectedIndex = fixture.ViewModel.SequenceItems.ToList().FindIndex(row => row.Kind == SequenceRowKind.Metric);
        AuthoringUiFixture.Drain();
        Assert.False(fixture.ViewModel.HasUnsavedChanges); Assert.False(fixture.ViewModel.CanUndo);
        var settings = fixture.Control<ItemsControl>("Recipe settings");
        var choice = Assert.Single(settings.GetVisualDescendants().OfType<ComboBox>(), control => control.DataContext is AuthoringSettingRow { Key: "SeriesCompliance" } && control.IsEffectivelyVisible);
        var source = Assert.IsType<MeasureSource>(fixture.ViewModel.SelectedMetric!.Source); Assert.False(source.Settings.ContainsKey("SeriesCompliance"));
        choice.BringIntoView(); AuthoringUiFixture.Drain(); Assert.True(choice.Focus());
        Assert.True(fixture.Control<Button>("Save all").Focus()); AuthoringUiFixture.Drain(); Assert.False(fixture.ViewModel.HasUnsavedChanges);
        choice.SelectedItem = "allSamples"; AuthoringUiFixture.Drain();
        Assert.Equal("allSamples", Assert.IsType<MeasureSource>(fixture.ViewModel.SelectedMetric!.Source).Settings["SeriesCompliance"]);
        Assert.True(fixture.ViewModel.HasUnsavedChanges); Assert.True(fixture.ViewModel.CanUndo);
        fixture.ViewModel.Undo(); AuthoringUiFixture.Drain(); Assert.False(fixture.ViewModel.HasUnsavedChanges);
        Assert.False(Assert.IsType<MeasureSource>(fixture.ViewModel.SelectedMetric!.Source).Settings.ContainsKey("SeriesCompliance"));
        fixture.ViewModel.Redo(); AuthoringUiFixture.Drain(); Assert.Equal("allSamples", Assert.IsType<MeasureSource>(fixture.ViewModel.SelectedMetric!.Source).Settings["SeriesCompliance"]);
    }

    [AvaloniaFact]
    public void External_collision_at_Create_retains_dialog_and_existing_bytes()
    {
        using var fixture = Loaded(); AuthoringUiFixture.Click(fixture.Control<Button>("New test plan"));
        var dialog = AuthoringInitializationFixture.AdvancedPlan(fixture);
        Type(fixture, dialog, "Stable plan ID", "collision");
        for (var stage = 0; stage < 5; stage++) AuthoringUiFixture.Click(fixture.Control<Button>("Next", dialog));
        var path = new AuthoringDocumentStore(fixture.WorkspaceRoot).GetDocumentPath("collision"); _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "external");
        AuthoringUiFixture.Click(fixture.Control<Button>("Create test plan", dialog));
        Assert.Same(dialog, Assert.Single(fixture.Window!.OwnedWindows)); Assert.Equal("external", File.ReadAllText(path));
        Assert.Contains("already exists", fixture.Control<TextBlock>("Initialization error", dialog).Text);
        Assert.DoesNotContain(fixture.ViewModel.Programs, draft => draft.PlanId == "collision");
        AuthoringUiFixture.Click(fixture.Control<Button>("Cancel", dialog));
    }

    [AvaloniaTheory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Removing_last_nested_measurement_through_shown_editor_preserves_history_and_blocks_saved_build(int loopDepth)
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        var workspace = AuthoringWorkspaceLoader.Load(fixture.WorkspaceRoot); workspace.Manifest.Package.Name = "Nested source readiness";
        AuthoringWorkspaceLoader.SaveManifest(fixture.WorkspaceRoot, workspace.Manifest);
        _ = fixture.Show(960, 600); fixture.OpenRememberedWorkspace(); var vm = fixture.ViewModel;
        _ = vm.InitializePlan(new PlanInitializationRequest("nested-task")
        {
            StartingPoint = PlanStartingPoint.DemoVoltageTask,
            IdentityInstrumentSlot = "DMM",
            Measurement = new(AuthoringRecipeIds.MeanGte, "DMM")
        });
        var sequence = fixture.Control<ListBox>("Program sequence");
        sequence.SelectedIndex = vm.SequenceItems.ToList().FindIndex(row => row.Kind == SequenceRowKind.Metric);
        AuthoringUiFixture.Drain();
        vm.InsertRecipeAtSectionEnd(AuthoringRecipeIds.Repeat);
        for (var level = 1; level < loopDepth; level++)
            vm.ReplaceSelected(vm.SelectedProgram! with { Measure = [new RepeatNode(2, vm.SelectedProgram!.Measure)] });
        Assert.True(vm.SaveAll().Succeeded); await fixture.WaitForReadinessAsync(); Assert.True(vm.CanPack); AuthoringUiFixture.Drain();
        sequence.SelectedIndex = vm.SequenceItems.ToList().FindIndex(row => row.Kind == SequenceRowKind.Metric); AuthoringUiFixture.Drain();
        var id = vm.SelectedSequence!.NodeId;
        var remove = fixture.Control<Button>("Remove selected"); remove.BringIntoView(); AuthoringUiFixture.Drain(); Assert.True(remove.Focus());
        AuthoringUiFixture.Click(remove); AuthoringUiFixture.Drain();
        Assert.Empty(AuthoringRecipeCatalog.EnumerateMetrics(vm.SelectedProgram!.Measure));
        await fixture.WaitForReadinessAsync(); Assert.Contains(vm.EditingIssues, issue => issue.Code == "EMPTY_MEASURE" && issue.PlanId == "nested-task");
        AuthoringUiFixture.Click(fixture.Control<Button>("Undo selected program")); AuthoringUiFixture.Drain();
        Assert.Equal(id, vm.SequenceItems.Single(row => row.Kind == SequenceRowKind.Metric).NodeId);
        await fixture.WaitForReadinessAsync(); Assert.DoesNotContain(vm.EditingIssues, issue => issue.Code == "EMPTY_MEASURE" && issue.PlanId == "nested-task");
        AuthoringUiFixture.Click(fixture.Control<Button>("Redo selected program")); AuthoringUiFixture.Drain();
        AuthoringUiFixture.Click(fixture.Control<Button>("Save all")); Assert.True(vm.LastSaveAllResult!.Succeeded); Assert.False(vm.HasUnsavedChanges); Assert.False(vm.CanPack);
        vm.Apply(); Assert.False(vm.CanPack);
        vm.Open(fixture.WorkspaceRoot); vm.SelectProgram("nested-task"); AuthoringUiFixture.Drain();
        Assert.Equal(loopDepth, vm.SequenceItems.Count(row => row.Kind == SequenceRowKind.Repeat)); Assert.False(vm.CanPack);
        fixture.Window!.FindControl<TabControl>("WorkspaceTabs")!.SelectedIndex = 4; AuthoringUiFixture.Drain();
        Assert.False(fixture.Control<Button>("Pack workspace").IsEffectivelyEnabled);
        await fixture.WaitForReadinessAsync(); Assert.Contains(vm.EditingIssues, issue => issue.Code == "EMPTY_MEASURE" && issue.PlanId == "nested-task");
    }

    private static AuthoringUiFixture Loaded()
    {
        var fixture = new AuthoringUiFixture(rememberWorkspace: true); _ = fixture.Show(); fixture.OpenRememberedWorkspace(); return fixture;
    }
    private static void Type(AuthoringUiFixture fixture, Window dialog, string field, string text)
    {
        var box = fixture.Control<TextBox>(field, dialog); box.BringIntoView(); AuthoringUiFixture.Drain();
        Assert.True(box.Focus()); box.SelectAll(); dialog.KeyTextInput(text); AuthoringUiFixture.Drain(); Assert.Equal(text, box.Text);
    }
    private static void Next(AuthoringUiFixture fixture, Window dialog, string stage)
    {
        AuthoringUiFixture.Click(fixture.Control<Button>("Next", dialog));
        Assert.Contains(stage, fixture.Control<TextBlock>("Initialization stage", dialog).Text); Assert.True(string.IsNullOrEmpty(fixture.Control<TextBlock>("Initialization error", dialog).Text));
    }
}
