using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HardwareTest.Core.Hardware;
using HardwareTest.Core.Settings;
using HardwareTest.Features.Home;
using HardwareTest.Features.Settings;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class OperatorSettingsWorkflowTests
{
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
    public async Task Operator_stages_station_settings_invalidates_bad_plot_input_and_saves_the_corrected_draft()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var main = shown.Main;
        main.NavigateToPageId("Settings");
        await E2EHarness.PumpUiAsync();
        var settings = Assert.IsType<SettingsViewModel>(main.CurrentPage);
        var view = Assert.Single(shown.Window.GetVisualDescendants().OfType<SettingsView>());

        await ExpandAsync("Report plot settings");
        await ExpandAsync("Engineer settings");
        var engineerMode = Assert.Single(view.GetVisualDescendants().OfType<CheckBox>(),
            control => Equals(control.Content, "Engineer / debug mode"));
        engineerMode.IsChecked = true;
        await E2EHarness.PumpUiAsync();
        await ExpandAsync("Native GPIB endpoints");
        Field("Native preset VISA address").Text = "GPIB0::18::INSTR";
        await E2EHarness.PumpUiAsync();
        Press("Stage HP 3585B preset");
        Assert.Equal("GPIB0::18::INSTR", Assert.Single(settings.NativeGpibEndpoints).Address);

        await ExpandAsync("Station serial ports");
        Press("Add serial mapping");
        await E2EHarness.PumpUiAsync();
        Field("Serial station slot").Text = "Fixture serial";
        Field("Serial port address").Text = "COM3";
        var cap = Field("Report plot limit");
        cap.Text = "65";
        await E2EHarness.PumpUiAsync();
        Press("Save all settings");
        await E2EHarness.WaitUntilAsync(() => settings.Status.Contains("between 0 and 64", StringComparison.Ordinal));
        _ = Assert.Single(settings.NativeGpibEndpoints);

        cap.Text = "8";
        await E2EHarness.PumpUiAsync();
        Press("Save all settings");
        await E2EHarness.WaitUntilAsync(() => settings.Status.Contains("Restart Operator", StringComparison.Ordinal));

        async Task ExpandAsync(string label)
        {
            var expander = Assert.Single(view.GetVisualDescendants().OfType<Expander>(), control => Equals(control.Header, label) || Avalonia.Automation.AutomationProperties.GetName(control) == label);
            expander.IsExpanded = true;
            await E2EHarness.PumpUiAsync();
        }

        TextBox Field(string name)
        {
            return Assert.Single(view.GetVisualDescendants().OfType<TextBox>(),
                control => Avalonia.Automation.AutomationProperties.GetName(control) == name);
        }

        void Press(string label)
        {
            var button = Assert.Single(view.GetVisualDescendants().OfType<Button>(), control => Equals(control.Content, label));
            Assert.True(button.IsEffectivelyEnabled);
            button.Command!.Execute(button.CommandParameter);
        }
    }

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

    [AvaloniaFact]
    public async Task Settings_inspects_an_unmapped_serial_fence_and_requires_an_approved_supervisor()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var directory = E2EHarness.RequireApp().Services.GetRequiredService<ISettingsStore>().AppSettings.DataDirectory;
        var owner = StationSerialClaim.Begin(directory, "COM127", Guid.NewGuid());
        StationSerialFence? released = null;
        try
        {
            shown.Main.NavigateToPageId("Settings");
            await E2EHarness.PumpUiAsync();
            var view = Assert.Single(shown.Window.GetVisualDescendants().OfType<SettingsView>());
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
            var settings = Assert.IsType<SettingsViewModel>(shown.Main.CurrentPage);
            Assert.Contains(released.Generation!.Value.ToString("D"), settings.SerialFenceDetail);
            Assert.False(clear.IsEffectivelyEnabled);
            Assert.Contains("approved physical supervisor", settings.SerialRecoveryStatus);
        }
        finally
        {
            if (released is not null) StationSerialClaim.ClearReleased(directory, released, () => { });
            else owner.CloseCleanly();
        }
    }
}
