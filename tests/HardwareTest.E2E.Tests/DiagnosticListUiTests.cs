using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HardwareTest.Core.Runs;
using HardwareTest.Features.RunTest;
using HardwareTest.OpenTap.Host;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class DiagnosticListUiTests
{
    [AvaloniaTheory]
    [InlineData(900, 600, 20, false)]
    [InlineData(900, 600, 20, true)]
    [InlineData(1280, 800, 14, false)]
    [InlineData(1280, 800, 14, true)]
    public async Task Engineer_can_pick_review_and_clear_a_list_without_losing_the_steps(int width, int height, int font, bool dark)
    {
        var host = new OpenTapSession(new Core.Settings.AppSettings { UseMockVisa = true, IsEngineerDebugMode = true });
        using var shown = E2EHarness.ShowMainWindowWithSession(host);
        var window = shown.Window;
        window.Width = width;
        window.Height = height;
        window.FontSize = font;
        var theme = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        window.RequestedThemeVariant = theme;
        var vm = E2EHarness.RunTestVm(shown.Main);
        var panel = await OpenStepsAsync(shown);
        var list = Assert.Single(panel.GetVisualDescendants().OfType<ListBox>(), box => box.Name == "StepList");
        var trigger = panel.FindControl<Button>("DiagnosticsButton")!;
        OperatorWorkflowUiTests.Inside(trigger, window);
        OperatorWorkflowUiTests.Inside(list, window);
        Assert.True(list.Bounds.Height >= 44, $"Only {list.Bounds.Height} logical pixels remain for choosing a step.");
        var row = vm.StepTree.StepListItems.First(item => item.Step is { IsReadOnlyEvidence: false });
        vm.StepTree.SelectedStepListItem = row;
        Settle(window);
        OperatorWorkflowUiTests.Click(trigger);
        Settle(window);
        var flyout = Assert.IsType<Flyout>(trigger.Flyout);
        var menu = Assert.IsType<ScrollViewer>(flyout.Content);
        Assert.Equal(theme, menu.ActualThemeVariant);
        var popup = Assert.IsAssignableFrom<TopLevel>(TopLevel.GetTopLevel(menu));
        var combo = Assert.Single(menu.GetVisualDescendants().OfType<ComboBox>(), box => box.PlaceholderText == "Diagnostic steps");
        var add = ButtonFor(menu, "Add to diagnostics");
        var remove = ButtonFor(menu, "Remove");
        var clear = ButtonFor(menu, "Clear list");
        var start = ButtonFor(menu, "Run diagnostics (0)");
        Assert.False(start.IsEffectivelyEnabled);
        foreach (var element in new Control[] { add, combo, remove, clear, start })
            OperatorWorkflowUiTests.Inside(element, popup);
        Select(add);
        flyout.Hide();
        Settle(window);
        OperatorWorkflowUiTests.Inside(list, window);
        OperatorWorkflowUiTests.Click(trigger);
        Settle(window);
        Assert.Equal(row.Step!.Path, Assert.Single(vm.DiagnosticPaths));
        Assert.Equal(row.Step.Path, combo.SelectedItem);
        Assert.Equal("Run diagnostics (1)", start.Content);
        Assert.True(start.IsEffectivelyEnabled, vm.DiagnosticRunTip);
        Select(remove);
        Assert.Empty(vm.DiagnosticPaths);
        Select(add);
        _ = Assert.Single(vm.DiagnosticPaths);
        Select(clear);
        Assert.Empty(vm.DiagnosticPaths);
        Assert.False(start.IsEffectivelyEnabled);
        Assert.True(flyout.IsOpen);
        vm.IsEngineerDebugMode = false;
        Settle(window);
        Assert.False(trigger.IsEffectivelyVisible);
        Assert.False(flyout.IsOpen);

        void Select(Button button)
        {
            Assert.True(button.IsEffectivelyEnabled);
            OperatorWorkflowUiTests.Click(button);
            Settle(window);
        }
    }

    [AvaloniaFact]
    public async Task Run_diagnostics_closes_the_flyout_and_saves_the_listed_step()
    {
        var host = new OpenTapSession(new Core.Settings.AppSettings { UseMockVisa = true, IsEngineerDebugMode = true });
        using var shown = E2EHarness.ShowMainWindowWithSession(host);
        var panel = await OpenStepsAsync(shown);
        var vm = E2EHarness.RunTestVm(shown.Main);
        var row = Assert.Single(vm.StepTree.StepListItems, item => item.Step?.Id == SampleProgramFactory.AcquireStepId.ToString());
        vm.StepTree.SelectedStepListItem = row;
        Settle(shown.Window);
        var trigger = panel.FindControl<Button>("DiagnosticsButton")!;
        OperatorWorkflowUiTests.Click(trigger);
        Settle(shown.Window);
        var flyout = Assert.IsType<Flyout>(trigger.Flyout);
        var menu = Assert.IsType<ScrollViewer>(flyout.Content);
        OperatorWorkflowUiTests.Click(ButtonFor(menu, "Add to diagnostics"));
        Settle(shown.Window);
        OperatorWorkflowUiTests.Click(ButtonFor(menu, "Run diagnostics (1)"));
        Assert.False(flyout.IsOpen);
        await E2EHarness.WaitUntilAsync(() => !vm.IsRunning);
        Assert.False(string.IsNullOrEmpty(vm.LastRunId), vm.Status);
        var store = E2EHarness.RequireApp().Services.GetRequiredService<IRunStore>();
        var record = Assert.IsType<TestRunRecord>(await store.LoadAsync(vm.LastRunId!));
        Assert.Equal(RunExecutionScopes.DiagnosticSelection, record.ExecutionScope);
        var roots = Assert.IsType<DiagnosticRoots>(record.Selection?.Roots);
        Assert.Equal(row.Step!.Path, Assert.Single(roots.Items).StepPath);
        Assert.Equal(RunResult.Passed, record.Result);
        Assert.NotEmpty(record.Samples);
        Assert.All(record.Samples, sample => Assert.Equal(row.Step.Path, sample.StepPath));
        Assert.Contains(record.Steps, step => step.StepId == row.Step.Id);
        Assert.DoesNotContain(record.Steps, step => step.StepId == SampleProgramFactory.MeanGteStepId.ToString());
    }

    private static async Task<RunStepsWorkspaceView> OpenStepsAsync(ShownMainWindow shown)
    {
        shown.Main.NavigateToPageId("RunTest");
        var vm = E2EHarness.RunTestVm(shown.Main);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        vm.IsEngineerDebugMode = true;
        vm.SessionPanel.DutSerialInput = "SIM-LIST";
        vm.SessionPanel.OperatorInput = "E2E-Tech";
        await vm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
        vm.Workspace.OpenSteps();
        Settle(shown.Window);
        return Assert.Single(shown.Window.GetVisualDescendants().OfType<RunStepsWorkspaceView>(), view => view.IsEffectivelyVisible);
    }

    private static Button ButtonFor(ScrollViewer menu, string label)
        => Assert.Single(menu.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, label));

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        Dispatcher.UIThread.RunJobs();
    }
}
