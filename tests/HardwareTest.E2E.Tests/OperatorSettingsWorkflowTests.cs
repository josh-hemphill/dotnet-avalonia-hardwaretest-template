using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.Core.StationHealth;
using HardwareTest.Core.Time;
using HardwareTest.Features;
using HardwareTest.Features.Home;
using HardwareTest.Features.Settings;
using HardwareTest.OpenTap.Host;
using HardwareTest.Tests;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class OperatorSettingsWorkflowTests
{
    [AvaloniaTheory]
    [InlineData(14)]
    [InlineData(20)]
    public async Task Station_can_restore_per_program_plot_limits_from_Settings(int font)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        window.Width = 900;
        window.Height = 600;
        window.FontSize = font;
        shown.Main.IsNavPaneOpen = false;
        shown.Main.NavigateToPageId("Settings");
        await E2EHarness.PumpUiAsync();
        var view = Assert.Single(window.GetVisualDescendants().OfType<SettingsView>());
        var settings = Assert.IsType<SettingsViewModel>(view.DataContext);
        var store = E2EHarness.RequireApp().Services.GetRequiredService<ISettingsStore>();
        await ExpandAsync(view, "Report plot settings");
        var cap = Field(view, "Report plot limit");
        var inherit = Assert.Single(view.GetVisualDescendants().OfType<CheckBox>(),
            box => Avalonia.Automation.AutomationProperties.GetName(box) == "Use program plot limit");
        inherit.BringIntoView();
        await E2EHarness.PumpUiAsync();
        Assert.True(inherit.Focus());
        Assert.True(inherit.IsChecked);
        Assert.False(cap.IsEffectivelyEnabled);
        inherit.IsChecked = false;
        Assert.True(cap.Focus());
        cap.Text = "2";
        await settings.SaveCommand.ExecuteAsync();
        Assert.Equal(2, store.AppSettings.PlotOverrides.TypedCap);

        inherit.IsChecked = true;
        Assert.False(cap.IsEffectivelyEnabled);
        await settings.SaveCommand.ExecuteAsync();
        var reopened = new SettingsStore(store.RootDirectory, store.SettingsPath);
        await reopened.LoadAsync();
        Assert.Null(reopened.AppSettings.PlotOverrides.TypedCap);
        Assert.Equal(8, ReportPlotPolicy.FromSettings(reopened.AppSettings, new(TypedCap: 8)).TypedCap);
    }

    [AvaloniaFact]
    public async Task Actual_async_settings_save_publishes_engineer_navigation_and_feedback_on_the_UI_thread()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var main = shown.Main;
        main.NavigateToPageId("Home");
        var home = Assert.IsType<HomeViewModel>(main.CurrentPage);
        main.NavigateToPageId("Settings");
        var settings = Assert.IsType<SettingsViewModel>(main.CurrentPage);
        var original = settings.IsEngineerDebugMode;
        var offThread = 0;
        void Observe(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (!Dispatcher.UIThread.CheckAccess()) _ = Interlocked.Increment(ref offThread);
        }
        settings.PropertyChanged += Observe;
        home.PropertyChanged += Observe;
        main.RunTest.PropertyChanged += Observe;
        void navigationChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
        {
            if (!Dispatcher.UIThread.CheckAccess()) _ = Interlocked.Increment(ref offThread);
        }
        main.NavigationItems.CollectionChanged += navigationChanged;
        try
        {
            settings.IsEngineerDebugMode = true;
            await settings.SaveCommand.ExecuteAsync();
            await E2EHarness.PumpUiAsync();
            Assert.False(settings.IsBusy);
            Assert.Contains("Saved at", settings.Status);
            Assert.True(home.IsEngineerMode);
            Assert.True(main.RunTest.IsEngineerDebugMode);
            Assert.Contains(main.NavigationItems, item => item.Id == "Instruments");
            Assert.Equal(0, offThread);
        }
        finally
        {
            settings.PropertyChanged -= Observe;
            home.PropertyChanged -= Observe;
            main.RunTest.PropertyChanged -= Observe;
            main.NavigationItems.CollectionChanged -= navigationChanged;
            settings.IsEngineerDebugMode = original;
            await settings.SaveCommand.ExecuteAsync();
            await E2EHarness.PumpUiAsync();
        }
    }

    [AvaloniaFact]
    public async Task Commissioning_editor_scrolls_and_saves_the_full_station_inventory()
    {
        using var shown = E2EHarness.ShowMainWindow();
        shown.Window.Width = 960;
        shown.Window.Height = 600;
        shown.Main.NavigateToPageId("Settings");
        await E2EHarness.PumpUiAsync();
        var settings = Assert.IsType<SettingsViewModel>(shown.Main.CurrentPage);
        var view = Assert.Single(shown.Window.GetVisualDescendants().OfType<SettingsView>());
        settings.IsEngineerDebugMode = true;
        await WaitForEndpointEditingAsync(shown.Main);
        await ExpandAsync(view, "Engineer settings");
        await ExpandAsync(view, "Native GPIB endpoints");
        await settings.AddNativeGpibEndpointCommand.ExecuteAsync();
        await E2EHarness.PumpUiAsync();
        await ExpandAsync(view, "Station driver defaults (optional)");
        Field(view, "Native GPIB address").Text = "GPIB0::7::INSTR";
        Field(view, "Native GPIB catalog driver ID").Text = "keysight.34980a";
        var inventory = CommissioningEditorChecks.Inventory();
        await CommissioningEditorChecks.PasteAndScrollAsync(Field(view, "Native GPIB commissioning"), inventory);
        var sweep = Field(view, "Native GPIB sweep timeout");
        sweep.BringIntoView();
        await E2EHarness.PumpUiAsync();
        Assert.True(sweep.Focus());
        Assert.True(sweep.IsFocused);
        await settings.SaveCommand.ExecuteAsync();
        Assert.Contains("Restart Operator", settings.Status);
        var store = E2EHarness.RequireApp().Services.GetRequiredService<ISettingsStore>();
        var reopened = new SettingsStore(store.RootDirectory, store.SettingsPath);
        await reopened.LoadAsync();
        Assert.Equal(inventory, Assert.Single(reopened.AppSettings.NativeGpibEndpoints).Commissioning);
    }

    [AvaloniaFact]
    public async Task Operator_stages_station_settings_invalidates_bad_plot_input_and_saves_the_corrected_draft()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var main = shown.Main;
        main.NavigateToPageId("Settings");
        await E2EHarness.PumpUiAsync();
        var settings = Assert.IsType<SettingsViewModel>(main.CurrentPage);
        var view = Assert.Single(shown.Window.GetVisualDescendants().OfType<SettingsView>());

        await ExpandAsync(view, "Report plot settings");
        await ExpandAsync(view, "Engineer settings");
        var engineerMode = Assert.Single(view.GetVisualDescendants().OfType<CheckBox>(),
            control => Equals(control.Content, "Engineer / debug mode"));
        engineerMode.IsChecked = true;
        await WaitForEndpointEditingAsync(main);
        await ExpandAsync(view, "Native GPIB endpoints");
        Field(view, "Native preset VISA address").Text = "GPIB0::18::INSTR";
        await E2EHarness.PumpUiAsync();
        Press("Stage HP 3585B preset");
        Assert.Equal("GPIB0::18::INSTR", Assert.Single(settings.NativeGpibEndpoints).Address);
        await E2EHarness.PumpUiAsync();
        Field(view, "Native GPIB I/O timeout").Text = "30000";

        await ExpandAsync(view, "Station serial ports");
        Press("Add serial mapping");
        await E2EHarness.PumpUiAsync();
        Field(view, "Serial station slot").Text = "Fixture serial";
        Field(view, "Serial port address").Text = "COM3";
        var cap = Field(view, "Report plot limit");
        cap.Text = "65";
        await E2EHarness.PumpUiAsync();
        Press("Save all settings");
        await E2EHarness.WaitUntilAsync(() => settings.Status.Contains("between 0 and 64", StringComparison.Ordinal));
        _ = Assert.Single(settings.NativeGpibEndpoints);

        cap.Text = "8";
        await E2EHarness.PumpUiAsync();
        Press("Save all settings");
        await E2EHarness.WaitUntilAsync(() => settings.Status.Contains("Restart Operator", StringComparison.Ordinal));

        var store = E2EHarness.RequireApp().Services.GetRequiredService<ISettingsStore>();
        var reopened = new SettingsStore(store.RootDirectory, store.SettingsPath);
        await reopened.LoadAsync();
        Assert.Equal(30_000, Assert.Single(reopened.AppSettings.NativeGpibEndpoints).IoTimeoutMilliseconds);

        void Press(string label)
        {
            var button = Assert.Single(view.GetVisualDescendants().OfType<Button>(), control => Equals(control.Content, label));
            Assert.True(button.IsEffectivelyEnabled);
            button.Command!.Execute(button.CommandParameter);
        }
    }

    // Changing Engineer mode schedules a save that temporarily disables endpoint editing.
    // Wait for the saved mode to reach the Run page and the endpoint controls to re-enable.
    private static Task WaitForEndpointEditingAsync(MainWindowViewModel main)
        => E2EHarness.WaitUntilAsync(() => main.RunTest.IsEngineerDebugMode
            && main.CurrentPage is SettingsViewModel { CanEditNativeGpibEndpoints: true });

    private static async Task ExpandAsync(SettingsView view, string label)
    {
        var expander = Assert.Single(view.GetVisualDescendants().OfType<Expander>(),
            control => Equals(control.Header, label) || Avalonia.Automation.AutomationProperties.GetName(control) == label);
        expander.IsExpanded = true;
        await E2EHarness.PumpUiAsync();
    }

    private static TextBox Field(SettingsView view, string name)
        => Assert.Single(view.GetVisualDescendants().OfType<TextBox>(),
            control => Avalonia.Automation.AutomationProperties.GetName(control) == name);

    [AvaloniaTheory]
    [InlineData(14)]
    [InlineData(20)]
    public async Task Compact_settings_exposes_readiness_action_before_secondary_configuration_and_preserves_the_plan(int font)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var main = shown.Main;
        var window = shown.Window;
        window.Width = 900; window.Height = 600; window.FontSize = font;
        main.IsNavPaneOpen = false;
        var selected = main.RunTest.ProgramSelection.SelectedProgram;
        main.NavigateToPageId("Settings");
        await E2EHarness.PumpUiAsync();
        var view = Assert.Single(window.GetVisualDescendants().OfType<SettingsView>());
        var engineer = view.GetVisualDescendants().OfType<Expander>()
            .Single(control => Avalonia.Automation.AutomationProperties.GetName(control) == "Engineer settings");
        Assert.False(engineer.IsExpanded);
        var open = view.GetVisualDescendants().OfType<Button>()
            .Single(control => Avalonia.Automation.AutomationProperties.GetName(control) == "Open station readiness on Run");
        Assert.True(open.IsEffectivelyVisible);
        var position = open.TranslatePoint(default, window);
        _ = Assert.NotNull(position);
        Assert.True(new Rect(window.ClientSize).Contains(new Rect(position.Value, open.Bounds.Size)));
        open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await E2EHarness.PumpUiAsync();
        Assert.Same(main.RunTest, main.CurrentPage);
        Assert.Same(selected, main.RunTest.ProgramSelection.SelectedProgram);
        Assert.False(main.RunTest.IsRunning);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Settings_inspects_an_unmapped_serial_fence_and_requires_an_approved_supervisor(bool approved)
    {
        using var shown = E2EHarness.ShowMainWindow();
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Fixture supervisor", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var services = E2EHarness.RequireApp().Services;
        var store = services.GetRequiredService<ISettingsStore>();
        var directory = store.AppSettings.DataDirectory;
        var owner = StationSerialClaim.Begin(directory, "COM127", Guid.NewGuid());
        StationSerialFence? released = null;
        try
        {
            shown.Main.NavigateToPageId("Settings");
            await E2EHarness.PumpUiAsync();
            var view = Assert.Single(shown.Window.GetVisualDescendants().OfType<SettingsView>());
            if (approved)
            {
                var controller = new SerialFenceRecovery(new SupervisorBadge(certificate, key),
                    [Convert.ToHexStringLower(SHA256.HashData(certificate.RawData))],
                    services.GetRequiredService<IBenchOperationCoordinator>(), SystemClock.Instance);
                view.DataContext = new SettingsViewModel(store, services.GetRequiredService<IOpenTapHostCatalog>(), serialRecovery: controller);
            }
            var recovery = Assert.Single(view.GetVisualDescendants().OfType<Expander>(),
                control => Equals(control.Header, "Station serial fence recovery"));
            recovery.IsExpanded = true;
            await E2EHarness.PumpUiAsync();
            var refresh = Assert.Single(recovery.GetVisualDescendants().OfType<Button>(),
                control => Equals(control.Content, "Refresh serial fences"));
            var list = Assert.Single(recovery.GetVisualDescendants().OfType<ListBox>());
            var clear = Assert.Single(recovery.GetVisualDescendants().OfType<Button>(),
                control => Equals(control.Content, "Sign recovery and clear fence"));
            refresh.Command!.Execute(refresh.CommandParameter);
            var live = Assert.Single(list.Items.OfType<StationSerialFence>(), fence => fence.Address == "COM127");
            Assert.Equal(StationSerialFenceState.ActiveOrUnavailable, live.State);

            owner.RetainFenceAfterRelease();
            refresh.Command.Execute(refresh.CommandParameter);
            released = Assert.Single(list.Items.OfType<StationSerialFence>(), fence => fence.Address == "COM127");
            Assert.Equal(StationSerialFenceState.Released, released.State);
            list.SelectedItem = released;
            await E2EHarness.PumpUiAsync();
            var settings = Assert.IsType<SettingsViewModel>(view.DataContext);
            Assert.Contains(released.Generation!.Value.ToString("D"), settings.SerialFenceDetail);
            Assert.False(clear.IsEffectivelyEnabled);
            if (!approved)
            {
                Assert.Contains("approved physical supervisor", settings.SerialRecoveryStatus);
                return;
            }

            Assert.Single(recovery.GetVisualDescendants().OfType<CheckBox>()).IsChecked = true;
            var fields = recovery.GetVisualDescendants().OfType<TextBox>().ToArray();
            Assert.Single(fields, field => Avalonia.Automation.AutomationProperties.GetName(field) == "Serial recovery reason").Text = "Reconnected and verified fixture";
            Assert.Single(fields, field => Avalonia.Automation.AutomationProperties.GetName(field) == "Serial recovery badge PIN").Text = "4291";
            await E2EHarness.PumpUiAsync();
            Assert.True(clear.IsEffectivelyEnabled);
            clear.Command!.Execute(clear.CommandParameter);
            await E2EHarness.WaitUntilAsync(() => settings.SerialRecoveryStatus.Contains("Cleared COM127", StringComparison.Ordinal));
            Assert.Empty(StationSerialClaim.Inspect(directory));
            Assert.Empty(settings.SerialRecoveryPin);
            var receipt = Assert.Single(Directory.GetFiles(Path.Combine(directory, "serial-recovery-audit"), "*.receipt"));
            Assert.Contains(released.Generation!.Value.ToString("D"), await File.ReadAllTextAsync(receipt), StringComparison.Ordinal);
            released = null;
        }
        finally
        {
            if (released is not null) StationSerialClaim.ClearReleased(directory, released, () => { });
            else owner.CloseCleanly();
        }
    }

    [AvaloniaFact]
    public async Task Settings_recovers_an_interrupted_handoff_with_a_signed_routine_waiver()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var services = E2EHarness.RequireApp().Services;
        var store = services.GetRequiredService<ISettingsStore>();
        var directory = store.AppSettings.DataDirectory;
        new OpenTapHostCatalog(store.AppSettings, Serilog.Log.Logger).EnsurePlugins();
        var plan = new global::OpenTap.TestPlan();
        plan.ChildTestSteps.Add(new OpenTap.Plugins.Basic.PhysicalInterventionStep
        {
            Name = "Move plug",
            Message = "Connect test plug",
            RestorationActionId = "j9",
            RestorationInstructions = "Restore J9 cover",
        });
        var path = Path.Combine(directory, "restore.TapPlan");
        plan.Save(path);
        using (var worker = new OpenTap.Host.Worker.OpenTapWorkerClient(store.AppSettings))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await worker.LoadPlanAsync(path, timeout.Token);
            var run = worker.RunAsync(cancellationToken: timeout.Token);
            await E2EHarness.WaitUntilAsync(() => worker.PendingInteraction is not null, TimeSpan.FromSeconds(30));
            shown.Main.NavigateToPageId("Settings");
            await E2EHarness.PumpUiAsync();
            var activeView = Assert.Single(shown.Window.GetVisualDescendants().OfType<SettingsView>());
            var pending = Assert.IsType<SettingsViewModel>(activeView.DataContext);
            Assert.True(pending.ShowRestoration);
            Assert.Null(pending.SelectedRestoration);
            Assert.False(pending.CanSignRestoration);
            Assert.Contains("Finish the active run", pending.RestorationStatus);
            worker.Abort();
            _ = await run;
            pending.RefreshRestorations();
            Assert.False(pending.PhysicallyRestored);
        }

        var duty = Assert.Single(RestorationRecovery.Inspect(directory));
        shown.Main.NavigateToPageId("Settings");
        await E2EHarness.PumpUiAsync();
        var view = Assert.Single(shown.Window.GetVisualDescendants().OfType<SettingsView>());
        var recovery = view.FindControl<Border>("RestorationCard")!;
        Assert.True(recovery.IsEffectivelyVisible);
        Assert.Equal(duty, Assert.IsType<SettingsViewModel>(view.DataContext).SelectedRestoration);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Fixture operator", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var action = RestorationRecovery.ActionKey(duty);
        var controller = new RestorationRecovery(new SupervisorBadge(cert, key),
            services.GetRequiredService<IBenchOperationCoordinator>(), SystemClock.Instance,
            [], [Convert.ToHexStringLower(SHA256.HashData(cert.RawData))], [action], [action]);
        var settings = new SettingsViewModel(store, services.GetRequiredService<IOpenTapHostCatalog>(), restorationRecovery: controller);
        view.DataContext = settings;
        settings.RefreshRestorations();
        await E2EHarness.PumpUiAsync();
        var clear = Assert.Single(recovery.GetVisualDescendants().OfType<Button>(),
            control => Equals(control.Content, "Sign and clear selected action"));
        Assert.Contains("Restore J9 cover", settings.RestorationDetail);
        Assert.Contains("optional", settings.ReasonPrompt);
        Assert.False(clear.IsEffectivelyEnabled);
        Assert.Single(recovery.GetVisualDescendants().OfType<CheckBox>()).IsChecked = true;
        Assert.Single(recovery.GetVisualDescendants().OfType<TextBox>(),
            field => Avalonia.Automation.AutomationProperties.GetName(field) == "Restoration badge PIN").Text = "4291";
        await E2EHarness.PumpUiAsync();
        Assert.True(clear.IsEffectivelyEnabled);
        clear.Command!.Execute(clear.CommandParameter);
        await E2EHarness.WaitUntilAsync(() => settings.Status.Contains("Restoration recorded", StringComparison.Ordinal));
        Assert.Empty(RestorationRecovery.Inspect(directory));
        Assert.Empty(settings.RestorationPin);
        Assert.False(settings.ShowRestoration);
        _ = Assert.Single(Directory.GetFiles(Path.Combine(directory, "physical-restoration-audit"), "*.receipt"));
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Electrical_checklist_refreshes_readiness_in_place_and_never_saves_the_pin(bool training, bool partialFailure)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var services = E2EHarness.RequireApp().Services;
        var directory = services.GetRequiredService<ISettingsStore>().AppSettings.DataDirectory;
        // Select the displayed health store without changing the app's mock instruments.
        var store = new SettingsStore(directory);
        store.AppSettings.UseMockVisa = training;
        var health = services.GetRequiredService<IStationHealthStore>();
        var prior = new StationHealthRecord { MeasuredAt = DateTimeOffset.UtcNow, Verdict = StationHealthVerdicts.Pass };
        await health.WriteAsync(prior);
        if (training) await health.Training!.WriteAsync(prior);
        var station = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var stationId = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            OperatingSystem.IsWindows() ? station.ToUpperInvariant() : station)));
        var duty = new ElectricalDuty(stationId, Guid.NewGuid(), "run-17", new string('a', 64), DateTimeOffset.UtcNow,
            [new("GPIB0::1::INSTR", "test.supply", "disable", "Check output independently.")]);
        var data = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(duty, HardwareTest.Core.Serialization.AppJsonContext.Default.ElectricalDuty);
        var folder = Directory.CreateDirectory(Path.Combine(directory, "physical-restoration"));
        var path = Path.Combine(folder.FullName, "electrical-v1-" + Convert.ToHexStringLower(SHA256.HashData(data)) + ".duty");
        await File.WriteAllBytesAsync(path, data);
        if (training)
        {
            var audit = Directory.CreateDirectory(Path.Combine(directory, "electrical-shutdown-audit", duty.AttemptId.ToString("N")));
            await File.WriteAllTextAsync(Path.Combine(audit.FullName, $"{new string('a', 64)}.observation.pending-{Guid.NewGuid():N}"), "{");
        }
        shown.Main.NavigateToPageId("Settings");
        await E2EHarness.PumpUiAsync();
        var view = Assert.Single(shown.Window.GetVisualDescendants().OfType<SettingsView>());
        var card = Assert.Single(view.GetVisualDescendants().OfType<Border>(), control => control.Name == "ElectricalCard");
        Assert.True(card.IsEffectivelyVisible);
        var initial = Assert.IsType<SettingsViewModel>(view.DataContext).ElectricalShutdown;
        Assert.False(initial.CanSign);
        Assert.Contains("GPIB0::1::INSTR", initial.Checklist);
        Assert.Contains(duty.AttemptId.ToString("D"), initial.Checklist);
        Assert.Contains("No result recorded", initial.Checklist);
        Assert.Equal(training, initial.Checklist.Contains("Result recording was interrupted", StringComparison.Ordinal));

        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Electrical test supervisor", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var controller = new ElectricalRecovery(new SupervisorBadge(cert, key),
            services.GetRequiredService<IBenchOperationCoordinator>(), SystemClock.Instance,
            [Convert.ToHexStringLower(SHA256.HashData(cert.RawData))]);
        var vm = new SettingsViewModel(store, services.GetRequiredService<IOpenTapHostCatalog>(),
            stationHealthStore: health, electricalRecovery: controller);
        view.DataContext = vm;
        var panel = vm.ElectricalShutdown;
        panel.Refresh();
        await E2EHarness.PumpUiAsync();
        TextBlock ReadinessText(string name)
        {
            return Assert.Single(view.GetVisualDescendants().OfType<TextBlock>(),
                item => Avalonia.Automation.AutomationProperties.GetName(item) == name);
        }

        var summary = ReadinessText("Station health summary");
        var nextAction = ReadinessText("Station readiness next action");
        Assert.Contains("Pass", summary.Text);
        Assert.Contains("meets the selected test", nextAction.Text);
        var sign = Assert.Single(card.GetVisualDescendants().OfType<Button>(), item => Equals(item.Content, "Sign electrical inspection"));
        Assert.False(sign.IsEffectivelyEnabled);
        Assert.Single(card.GetVisualDescendants().OfType<CheckBox>()).IsChecked = true;
        var fields = card.GetVisualDescendants().OfType<TextBox>().ToArray();
        string SettingsSnapshot()
        {
            return System.Text.Json.JsonSerializer.Serialize(store.AppSettings, HardwareTest.Core.Serialization.AppJsonContext.Default.AppSettings);
        }

        var beforeSigning = SettingsSnapshot();
        Assert.Single(fields, item => item.PasswordChar == '*').Text = "4291";
        Assert.Single(fields, item => item.MaxLength == 500).Text = "All outputs independently checked.";
        await E2EHarness.PumpUiAsync();
        Assert.True(sign.IsEffectivelyEnabled);
        // Encoded profiles are retired after the default profile. Hold one busy to fail mid-clearance.
        using var busy = partialFailure ? StationHealthRecorder.Begin(health, "other/line") : null;
        sign.Command!.Execute(null);
        await E2EHarness.WaitUntilAsync(() => !panel.Busy && !panel.CanSign);
        Assert.Contains(partialFailure ? "clearance refused" : "inspection recorded", panel.Status);
        Assert.Null(health.ReadForAdmission(prior.ProfileId));
        Assert.Contains(training ? "Pass" : "No station-health result", summary.Text);
        Assert.Contains(training ? "meets the selected test" : "Choose the station-health program", nextAction.Text);
        Assert.Empty(panel.Pin);
        Assert.False(panel.Inspected);
        Assert.False(panel.CanSign);
        Assert.Equal(partialFailure, File.Exists(path));
        var receipt = Assert.Single(Directory.GetFiles(Path.Combine(directory, "electrical-shutdown-audit"), "*.receipt"));
        Assert.Contains("All outputs independently checked.", File.ReadAllText(receipt));
        Assert.Equal(beforeSigning, SettingsSnapshot());
    }

    private sealed class SupervisorBadge(X509Certificate2 certificate, RSA key) : IOperatorCredentialBroker
    {
        public bool IsMock => false;
        public bool CanSign => true;
        public string SigningAlgorithm => AttestationAlgorithm.PivRsaPkcs1Sha256;
        public string StatusText => "Fixture supervisor badge";

        public Task<CredentialCaptureResult> WaitForPresenceAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
            => Task.FromResult(new CredentialCaptureResult { Credential = new OperatorCredential { Thumbprint = certificate.Thumbprint } });

        public Task<CredentialSignResult> TrySignPayloadAsync(byte[] payload, OperatorCredential credential,
            string? pin = null, CancellationToken cancellationToken = default)
            => Task.FromResult(pin == "4291"
                ? CredentialSignResult.Signed(key.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
                    SigningAlgorithm, certificate.RawData, certificate.Thumbprint, credential)
                : CredentialSignResult.Failed("Unexpected fixture PIN."));
    }
}
