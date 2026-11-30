using HardwareTest.Features.Results;
using HardwareTest.Features.Shell;
using Xunit;

namespace HardwareTest.ViewModels.Tests;

/// Phase 18 — Operator touch density floor: tips without hover + documented constants.
public sealed class Phase18TouchDensityTests
{
    [Fact]
    public void OperatorTouchDensity_floor_constants_match_phase_plan()
    {
        Assert.True(OperatorTouchDensity.OperatorControlMinHeight >= 40);
        Assert.Equal(48, OperatorTouchDensity.CompactNavTargetSize);
        Assert.Equal(200, OperatorTouchDensity.OverviewSidebarWidth);
        Assert.InRange(OperatorTouchDensity.OperationalFontSize, 12, 13);
    }

    [Fact]
    public void App_axaml_binds_operator_MinHeight_to_density_constants()
    {
        var axaml = File.ReadAllText(FindRepoFile("src/HardwareTest/App/App.axaml"));
        Assert.Contains("OperatorTouchDensity.OperatorControlMinHeight", axaml, StringComparison.Ordinal);
        Assert.Contains("ToggleButton.filter-chip", axaml, StringComparison.Ordinal);
        Assert.Contains("ListBox.operator-list ListBoxItem", axaml, StringComparison.Ordinal);
        Assert.Contains("Selector=\"ComboBox\"", axaml, StringComparison.Ordinal);
        Assert.Contains("Selector=\"TextBox\"", axaml, StringComparison.Ordinal);
        Assert.Contains("VerticalContentAlignment", axaml, StringComparison.Ordinal);
        var comboStart = axaml.IndexOf("<Style Selector=\"ComboBox\">", StringComparison.Ordinal);
        Assert.True(comboStart >= 0);
        var comboEnd = axaml.IndexOf("</Style>", comboStart, StringComparison.Ordinal);
        var comboStyle = axaml[comboStart..comboEnd];
        Assert.Contains("VerticalContentAlignment", comboStyle, StringComparison.Ordinal);
        Assert.DoesNotContain("VerticalAlignment", comboStyle, StringComparison.Ordinal);
        Assert.DoesNotContain("MinHeight\" Value=\"28\"", axaml, StringComparison.Ordinal);
    }

    [Fact]
    public void MainWindow_compact_nav_binds_density_constants()
    {
        var axaml = File.ReadAllText(FindRepoFile("src/HardwareTest/App/MainWindow.axaml"));
        Assert.Contains("OperatorTouchDensity.CompactNavTargetSize", axaml, StringComparison.Ordinal);
        Assert.Contains("OperatorTouchDensity.OperatorControlMinHeight", axaml, StringComparison.Ordinal);
        Assert.Contains("ShellNotificationBrushConverter", axaml, StringComparison.Ordinal);
    }

    [Fact]
    public void RunTestView_uses_workspace_tabs_and_optional_overview()
    {
        var run = File.ReadAllText(FindRepoFile("src/HardwareTest/Features/RunTest/RunTestView.axaml"));
        var header = File.ReadAllText(FindRepoFile("src/HardwareTest/Features/RunTest/RunHeaderView.axaml"));
        var steps = File.ReadAllText(FindRepoFile("src/HardwareTest/Features/RunTest/RunStepsWorkspaceView.axaml"));
        var chart = File.ReadAllText(FindRepoFile("src/HardwareTest/Features/RunTest/RunChartWorkspaceView.axaml"));
        var overview = File.ReadAllText(FindRepoFile("src/HardwareTest/Features/RunTest/RunOverviewSidebarView.axaml"));
        Assert.Contains("RunHeaderView", run, StringComparison.Ordinal);
        Assert.Contains("RunStepsWorkspaceView", run, StringComparison.Ordinal);
        Assert.Contains("RunDetailsWorkspaceView", run, StringComparison.Ordinal);
        Assert.Contains("RunChartWorkspaceView", run, StringComparison.Ordinal);
        Assert.Contains("RunOverviewSidebarView", run, StringComparison.Ordinal);
        Assert.Contains("Classes=\"workspace-tab\"", run, StringComparison.Ordinal);
        Assert.Contains("Content=\"Steps\"", run, StringComparison.Ordinal);
        Assert.Contains("Content=\"Details\"", run, StringComparison.Ordinal);
        Assert.Contains("Content=\"Chart\"", run, StringComparison.Ordinal);
        const string overviewToggleLabel = "Content=\"{Binding Workspace.OverviewToggleLabel}\"";
        Assert.Contains(overviewToggleLabel, run, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding Workspace.ToggleOverviewCommand}\"", run, StringComparison.Ordinal);
        Assert.DoesNotContain("Content=\"Steps\"", header, StringComparison.Ordinal);
        Assert.Contains("MinHeight=\"0\"", chart, StringComparison.Ordinal); // Real viewport bounds are covered by OperatorResultsLayoutTests.
        Assert.Contains("Sample window", chart, StringComparison.Ordinal);
        Assert.Contains("Text=\"Sample window\"", chart, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"Sample window\"", chart, StringComparison.Ordinal);
        Assert.Contains("Text=\"{x:Static vm:ChartTimeWindow.OperatorTip}\"", chart, StringComparison.Ordinal);
        Assert.Contains("ClearCursorCommand", chart, StringComparison.Ordinal);
        Assert.Contains("LivePresentationViewModel.CursorHint", chart, StringComparison.Ordinal);
        Assert.Contains("ColumnDefinitions=\"*,Auto\"", run, StringComparison.Ordinal);
        Assert.Contains("OperatorTouchDensity.OverviewSidebarWidth", run, StringComparison.Ordinal);
        Assert.True(
            run.IndexOf(overviewToggleLabel, StringComparison.Ordinal)
            < run.IndexOf("OperatorTouchDensity.OverviewSidebarWidth", StringComparison.Ordinal),
            "Overview rail must sit in the right column under the Overview toggle.");
        Assert.Contains("Plan overview", overview, StringComparison.Ordinal);
        Assert.Contains("IsFilterPass", overview, StringComparison.Ordinal);
        Assert.Contains("SetSuiteFilterCommand", overview, StringComparison.Ordinal);
        Assert.Contains("StepStatusFilter.Pass", overview, StringComparison.Ordinal);
        Assert.Contains("IsFilterAll", overview, StringComparison.Ordinal);
        Assert.Contains("All steps", overview, StringComparison.Ordinal);
        Assert.Contains("StatusFilterBannerText", steps, StringComparison.Ordinal);
        Assert.Contains("IsStatusFilterActive", steps, StringComparison.Ordinal);
        Assert.Contains("ClearStatusFilterCommand", steps, StringComparison.Ordinal);
        Assert.Contains("CanStartRunSelected", steps, StringComparison.Ordinal);
        Assert.Contains("ChipBrushConverter.BannerFill", steps, StringComparison.Ordinal);
        Assert.Contains("StepTree.StepStatusFilter, Converter={x:Static vm:ChipBrushConverter.Instance}", steps, StringComparison.Ordinal);
        Assert.DoesNotContain("Background=\"#FFCDD2\"", steps, StringComparison.Ordinal);
        Assert.Contains("ShowInlineStageChips", steps, StringComparison.Ordinal);
        Assert.DoesNotContain("Details +", run, StringComparison.Ordinal);
        Assert.DoesNotContain("Reset split", run, StringComparison.Ordinal);
        Assert.DoesNotContain("RunBoardStageRailView", run, StringComparison.Ordinal);
        Assert.DoesNotContain("GridSplitter", run, StringComparison.Ordinal);
        Assert.Contains("ShowStartBlockedTip", header, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(header, "ShowStartBlockedTip") + CountOccurrences(run, "ShowStartBlockedTip") + CountOccurrences(steps, "ShowStartBlockedTip"));
        Assert.Contains("ToggleButton.workspace-tab", File.ReadAllText(FindRepoFile("src/HardwareTest/App/App.axaml")), StringComparison.Ordinal);
    }

    [Fact]
    public void OperatorTouchDensity_includes_chart_plot_floor()
    {
        Assert.True(OperatorTouchDensity.ChartPlotMinHeight >= 300);
    }

    [Fact]
    public void ResultsView_has_explicit_Open_report_button()
    {
        var axaml = File.ReadAllText(FindRepoFile("src/HardwareTest/Features/Results/ResultsView.axaml"));
        Assert.Contains("Open report", axaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"Open report\"", axaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"Regenerate reports\"", axaml, StringComparison.Ordinal);
        Assert.Contains("OpenDefaultReportCommand", axaml, StringComparison.Ordinal);
        Assert.Contains("ResultsViewModel.RegenerateReportsTip", axaml, StringComparison.Ordinal);
        Assert.Contains("ResultsViewModel.ExportPackageHelp", axaml, StringComparison.Ordinal);
        Assert.Contains("full PDF generation", ResultsViewModel.RegenerateReportsTip, StringComparison.Ordinal);
        Assert.Contains("run.json", ResultsViewModel.RegenerateReportsTip, StringComparison.Ordinal);
        Assert.Contains("working Typst PDFs", ResultsViewModel.RegenerateReportsTip, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Issued signed copies stay in place", ResultsViewModel.RegenerateReportsTip, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("removable media", ResultsViewModel.ExportPackageHelp, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Export directory", ResultsViewModel.ExportPackageHelp, StringComparison.Ordinal);
        Assert.Contains("Local exports", ResultsViewModel.ExportPackageHelp, StringComparison.Ordinal);
        Assert.Contains("are listed only when neither", ResultsViewModel.ExportPackageHelp, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AutomationProperties.Name=\"Export destination\"", axaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip.Tip=\"{Binding DisplayName}\"", axaml, StringComparison.Ordinal);
        var settings = File.ReadAllText(FindRepoFile("src/HardwareTest/Features/Settings/SettingsView.axaml"));
        Assert.Contains("Prefer removable media for export", settings, StringComparison.Ordinal);
        Assert.Contains("are listed only when this path is empty and no removable media is present", settings, StringComparison.Ordinal);
        Assert.Contains("exporting or printing", settings, StringComparison.Ordinal);
        Assert.DoesNotContain("reprinting", settings, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowStartBlockedTip_true_when_session_blocked()
    {
        var vm = RunTestViewModelTestFactory.Create();
        Assert.False(vm.CanStartRun);
        Assert.True(vm.ShowStartBlockedTip);
        Assert.Contains("Confirm DUT", vm.CanStartRunTip, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ShowStartBlockedTip_false_after_session_confirm()
    {
        var vm = RunTestViewModelTestFactory.Create();
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        vm.SessionPanel.DutSerialInput = "SN-TOUCH";
        vm.SessionPanel.OperatorInput = "Tech";
        await vm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();

        Assert.True(vm.CanStartRun);
        Assert.False(vm.ShowStartBlockedTip);
    }

    [Fact]
    public async Task ShowStartBlockedTip_false_and_change_hidden_while_running()
    {
        var vm = RunTestViewModelTestFactory.Create();
        vm.SessionPanel.DutSerialInput = "SN-TOUCH-RUN";
        vm.SessionPanel.OperatorInput = "Tech";
        await vm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
        Assert.True(vm.ShowHeaderChangeSession);

        vm.IsRunning = true;
        Assert.False(vm.ShowStartBlockedTip);
        Assert.False(vm.ShowHeaderChangeSession);
        Assert.Contains("Stop", vm.CanStartRunTip, StringComparison.OrdinalIgnoreCase);
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        for (var i = 0; (i = haystack.IndexOf(needle, i, StringComparison.Ordinal)) >= 0; i += needle.Length)
        {
            count++;
        }

        return count;
    }

    private static string FindRepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Could not locate {relativePath} from {AppContext.BaseDirectory}");
    }
}
