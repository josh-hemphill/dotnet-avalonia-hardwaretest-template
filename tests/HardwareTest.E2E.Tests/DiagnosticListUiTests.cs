using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HardwareTest.Features.RunTest;
using HardwareTest.OpenTap.Host;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class DiagnosticListUiTests
{
    [AvaloniaTheory]
    [InlineData(900, 600, 20)]
    [InlineData(1280, 800, 14)]
    public async Task Engineer_can_pick_review_and_clear_a_list_without_losing_the_steps(int width, int height, int font)
    {
        var host = new OpenTapSession(new Core.Settings.AppSettings { UseMockVisa = true, IsEngineerDebugMode = true });
        using var shown = E2EHarness.ShowMainWindowWithSession(host);
        var window = shown.Window;
        window.Width = width;
        window.Height = height;
        window.FontSize = font;
        shown.Main.NavigateToPageId("RunTest");
        var vm = E2EHarness.RunTestVm(shown.Main);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        vm.IsEngineerDebugMode = true;
        vm.SessionPanel.DutSerialInput = "SIM-LIST";
        vm.SessionPanel.OperatorInput = "E2E-Tech";
        await vm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
        vm.Workspace.OpenSteps();
        Settle();
        var panel = Assert.Single(window.GetVisualDescendants().OfType<RunStepsWorkspaceView>(), view => view.IsEffectivelyVisible);
        var list = Assert.Single(panel.GetVisualDescendants().OfType<ListBox>(), box => box.Name == "StepList");
        var trigger = panel.FindControl<Button>("DiagnosticsButton")!;
        OperatorWorkflowUiTests.Inside(trigger, window);
        OperatorWorkflowUiTests.Inside(list, window);
        Assert.True(list.Bounds.Height >= 44, $"Only {list.Bounds.Height} logical pixels remain for choosing a step.");
        var row = vm.StepTree.StepListItems.First(item => item.Step is { IsReadOnlyEvidence: false });
        vm.StepTree.SelectedStepListItem = row;
        Settle();
        OperatorWorkflowUiTests.Click(trigger);
        Settle();
        var flyout = Assert.IsType<Flyout>(trigger.Flyout);
        var menu = Assert.IsType<ScrollViewer>(flyout.Content);
        var popup = Assert.IsAssignableFrom<TopLevel>(TopLevel.GetTopLevel(menu));
        var combo = Assert.Single(menu.GetVisualDescendants().OfType<ComboBox>(), box => box.PlaceholderText == "Diagnostic steps");
        var add = ButtonFor("Add to diagnostics");
        var remove = ButtonFor("Remove");
        var clear = ButtonFor("Clear list");
        var start = ButtonFor("Run diagnostics (0)");
        Assert.False(start.IsEffectivelyEnabled);
        foreach (var element in new Control[] { add, combo, remove, clear, start })
            OperatorWorkflowUiTests.Inside(element, popup);
        Select(add);
        flyout.Hide();
        Settle();
        OperatorWorkflowUiTests.Inside(list, window);
        OperatorWorkflowUiTests.Click(trigger);
        Settle();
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
        vm.IsEngineerDebugMode = false;
        Settle();
        Assert.False(trigger.IsEffectivelyVisible);
        Assert.False(add.IsEffectivelyVisible);
        flyout.Hide();

        Button ButtonFor(string label)
        {
            return Assert.Single(menu.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, label));
        }

        void Select(Button button)
        {
            Assert.True(button.IsEffectivelyEnabled);
            OperatorWorkflowUiTests.Click(button);
            Settle();
        }
        void Settle()
        {
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Dispatcher.UIThread.RunJobs();
        }
    }
}
