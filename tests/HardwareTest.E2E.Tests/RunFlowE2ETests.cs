using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HardwareTest.Core.Runs;
using HardwareTest.Features.RunTest;
using HardwareTest.OpenTap.Host;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class RunFlowE2ETests
{
    private static async Task RunToCompletionAsync(RunTestViewModel runVm)
    {
        var runTask = runVm.Run.RunCommand.ExecuteAsync();
        await E2EHarness.WaitUntilAsync(
            () =>
            {
                if (runVm.Interaction.IsAwaitingOperator)
                {
                    FillInteractionFieldsIfNeeded(runVm);
                    runVm.ContinueOperatorAttention();
                }

                return !runVm.IsRunning && runTask.IsCompleted;
            },
            TimeSpan.FromMinutes(2),
            "Run did not finish (operator prompt may be stuck).");
        await runTask;
    }

    private static void FillInteractionFieldsIfNeeded(RunTestViewModel runVm)
    {
        foreach (var field in runVm.Interaction.InteractionFields)
        {
            if (field.IsBoolean)
            {
                if (field.Required)
                {
                    field.BoolValue = true;
                }

                continue;
            }

            if (!string.IsNullOrWhiteSpace(field.Value))
            {
                continue;
            }

            field.Value = field.IsNumber ? "0" : "e2e-fixture";
        }
    }

    [AvaloniaFact]
    public void Session_dut_serial_textbox_binds_two_way_without_assigning_viewmodel()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        var main = shown.Main;
        main.NavigateToPageId("RunTest");
        Dispatcher.UIThread.RunJobs();

        var box = window.GetVisualDescendants()
            .OfType<TextBox>()
            .FirstOrDefault(t => t.Name == "DutSerialBox");
        Assert.NotNull(box);

        box.Text = "E2E-TYPED-SN";
        Dispatcher.UIThread.RunJobs();

        var runVm = E2EHarness.RunTestVm(main);
        Assert.Equal("E2E-TYPED-SN", runVm.SessionPanel.DutSerialInput);
        Assert.True(runVm.Workspace.ShowPreparation);

        var host = window.GetVisualDescendants().OfType<InteractionHostView>().FirstOrDefault();
        Assert.NotNull(host);
        var continueButton = host.FindControl<Button>("ContinueButton");
        var scroller = host.FindControl<ScrollViewer>("PromptBodyScroller");
        Assert.NotNull(continueButton);
        Assert.NotNull(scroller);
        Assert.False(
            scroller.GetVisualDescendants().Contains(continueButton),
            "Continue must stay outside the prompt body scroller so it remains visible at 900×600.");
        var showStep = host.FindControl<Button>("ShowThisStepButton");
        Assert.NotNull(showStep);
        Assert.False(
            scroller.GetVisualDescendants().Contains(showStep),
            "Show this step must stay outside the prompt body scroller so it remains tappable at 900×600.");
    }

    [AvaloniaFact]
    public async Task Run_test_confirm_dut_start_finish_sets_last_run_id()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var main = shown.Main;
        main.NavigateToPageId("RunTest");
        var runVm = E2EHarness.RunTestVm(main);

        await runVm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        runVm.SessionPanel.DutSerialInput = "E2E-SN-1";
        runVm.SessionPanel.OperatorInput = "E2E-Tech";
        await runVm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.True(runVm.Workspace.ShowSteps);
        Assert.False(runVm.Workspace.CanOpenChart);

        await RunToCompletionAsync(runVm);

        Assert.False(runVm.IsRunning);
        Assert.False(string.IsNullOrWhiteSpace(runVm.LastRunId));
        Assert.Contains("finished", runVm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaFact]
    public async Task Run_selected_leaf_completes_with_attempt_status()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var main = shown.Main;
        main.NavigateToPageId("RunTest");
        var runVm = E2EHarness.RunTestVm(main);

        await runVm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        runVm.SessionPanel.DutSerialInput = "E2E-SN-SEL";
        runVm.SessionPanel.OperatorInput = "E2E-Tech";
        await runVm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();

        var leaf = runVm.StepTree.StepRows.FirstOrDefault()
            ?? Flatten(runVm.StepTree.Hierarchy).FirstOrDefault(s => s.Children.Count == 0);
        Assert.NotNull(leaf);
        runVm.StepTree.SelectedStep = leaf;

        var runTask = runVm.Run.RunSelectedCommand.ExecuteAsync();
        await E2EHarness.WaitUntilAsync(
            () =>
            {
                if (runVm.Interaction.IsAwaitingOperator)
                {
                    FillInteractionFieldsIfNeeded(runVm);
                    runVm.ContinueOperatorAttention();
                }

                return !runVm.IsRunning && runTask.IsCompleted;
            },
            TimeSpan.FromMinutes(2),
            "Run Selected did not finish.");
        await runTask;

        Assert.False(runVm.IsRunning);
        Assert.False(string.IsNullOrWhiteSpace(runVm.LastRunId));
        Assert.Contains("Attempt #", runVm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Results", runVm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Resource_change_does_not_restore_conflicting_station_values_on_Run_Selected(bool acquire) =>
        CheckResourceReplayAsync(acquire, refusal: null);

    [AvaloniaTheory]
    [InlineData(false, "resource")]
    [InlineData(false, "number")]
    [InlineData(true, "resource")]
    [InlineData(true, "number")]
    public Task Refused_overlay_keeps_the_live_measurement_for_a_corrected_retry(bool acquire, string refusal) =>
        CheckResourceReplayAsync(acquire, refusal);

    private static async Task CheckResourceReplayAsync(bool acquire, string? refusal)
    {
        var services = E2EHarness.RequireApp().Services;
        var settings = services.GetRequiredService<Core.Settings.ISettingsStore>().AppSettings;
        var host = new OpenTapSession(new Core.Settings.AppSettings { UseMockVisa = true, IsEngineerDebugMode = true });
        using var shown = E2EHarness.ShowMainWindowWithSession(host);
        shown.Main.NavigateToPageId("RunTest");
        var vm = E2EHarness.RunTestVm(shown.Main);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        vm.IsEngineerDebugMode = true;
        vm.SessionPanel.DutSerialInput = "SN-TEMP";
        vm.SessionPanel.OperatorInput = "E2E-Tech";
        await vm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
        var id = (acquire ? SampleProgramFactory.AcquireStepId : SampleProgramFactory.MeanGteStepId).ToString();
        var key = OpenTapParameterInfo.FormatStepMemberKey(id, acquire ? "SampleCount" : "Threshold");
        var step = Flatten(vm.StepTree.Hierarchy).Single(node => node.Id == id);
        vm.StepTree.SelectedStep = step;
        vm.Workspace.OpenDetails();
        vm.StepDetail.SelectedPane = StepDetailPane.Setup;
        var panel = vm.StationOverrides;
        await E2EHarness.WaitUntilAsync(() => panel.HasParameterFields && panel.ParameterFields.Any(field => field.Id == key));
        settings.IsEngineerDebugMode = true;
        var saved = acquire ? "24" : "100";
        panel.ParameterFields.Single(field => field.Id == key).Value = saved;
        await panel.ApplyParametersCommand.ExecuteAsync();
        Assert.True(vm.IsSelectedProgramReady, vm.Status);
        var details = Assert.Single(shown.Window.GetVisualDescendants().OfType<RunDetailsWorkspaceView>(), view => view.IsEffectivelyVisible);
        TextBox Field(string hint) => Assert.Single(details.GetVisualDescendants().OfType<TextBox>(), box => box.PlaceholderText == hint);
        panel.DebugSlotName = "DMM";
        Field("Resource").Text = "MOCK::FIRST";
        var control = Field(acquire ? "Sample count" : "Mean threshold");
        var temporary = acquire ? "7" : "-100";
        control.Text = temporary;
        if (acquire) Field("Interval (ms)").Text = "3";
        Dispatcher.UIThread.RunJobs();
        panel.ApplyDebugPatch();
        Assert.True(host.TryGetParameter(key, out var applied));
        Assert.Equal(temporary, applied);
        control.Text = string.Empty;
        if (acquire) Field("Interval (ms)").Text = string.Empty;
        if (refusal is not null)
        {
            var setup = vm.StepDetail.ConditionSummary;
            if (refusal == "resource") Field("Resource").Text = "  ";
            else control.Text = "bad";
            Dispatcher.UIThread.RunJobs();
            await vm.Run.RunSelectedCommand.ExecuteAsync();
            Assert.True(string.IsNullOrWhiteSpace(vm.LastRunId), vm.Status);
            Assert.True(vm.IsSelectedProgramReady, vm.Status);
            Assert.True(host.TryGetParameter(key, out var untouched));
            Assert.Equal(temporary, untouched);
            Assert.Equal(setup, vm.StepDetail.ConditionSummary);
            Assert.Equal("MOCK::FIRST", host.InstrumentSlots.Single(slot => slot.Name == "DMM").ResourceName);
            control.Text = string.Empty;
        }
        Field("Resource").Text = "MOCK::SECOND";
        Dispatcher.UIThread.RunJobs();
        await vm.Run.RunSelectedCommand.ExecuteAsync();
        Assert.False(string.IsNullOrWhiteSpace(vm.LastRunId), vm.Status);
        var record = Assert.IsType<TestRunRecord>(await services.GetRequiredService<Core.Runs.IRunStore>().LoadAsync(vm.LastRunId!));
        var readings = record.Samples.Count(sample => sample.MetricKey == "VDC");
        Assert.True(host.TryGetParameter(key, out var current));
        Assert.True(current == temporary && record.Result == RunResult.Passed && (!acquire || readings == 7),
            $"Saved={saved}, requested={temporary}, actual={current}, readings={readings}, verdict={record.Result}. {vm.Status}");
        if (acquire)
        {
            Assert.True(host.TryGetParameter(OpenTapParameterInfo.FormatStepMemberKey(id, "IntervalMs"), out var interval));
            Assert.Equal("3", interval);
        }
        Assert.True(host.TryGetStepConditionSummary(step.Path, out var summary));
        Assert.Equal(summary, vm.StepDetail.ConditionSummary);
        Assert.Equal("MOCK::SECOND", host.InstrumentSlots.Single(slot => slot.Name == "DMM").ResourceName);
        Assert.Equal(saved, settings.PlanParameterOverrides.Single(entry => entry.MemberKey == key).Value);
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Resource_only_overlay_preserves_live_measurement_settings(bool acquire, bool runSelected)
    {
        var host = new OpenTapSession(new Core.Settings.AppSettings { UseMockVisa = true, IsEngineerDebugMode = true });
        using var shown = E2EHarness.ShowMainWindowWithSession(host);
        shown.Main.NavigateToPageId("RunTest");
        var vm = E2EHarness.RunTestVm(shown.Main);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        vm.IsEngineerDebugMode = true;
        vm.SessionPanel.DutSerialInput = "E2E-MEASUREMENT";
        vm.SessionPanel.OperatorInput = "E2E-Tech";
        await vm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
        var id = (acquire ? SampleProgramFactory.AcquireStepId : SampleProgramFactory.MeanGteStepId).ToString();
        var key = OpenTapParameterInfo.FormatStepMemberKey(id, acquire ? "SampleCount" : "Threshold");
        var expected = acquire ? "7" : "1.25";
        Assert.True(host.TrySetParameter(key, expected));
        vm.StepTree.SelectedStep = Flatten(vm.StepTree.Hierarchy).Single(node => node.Id == id);
        vm.Workspace.OpenDetails();
        vm.StepDetail.SelectedPane = StepDetailPane.Setup;
        Dispatcher.UIThread.RunJobs();
        var details = Assert.Single(shown.Window.GetVisualDescendants().OfType<RunDetailsWorkspaceView>(), view => view.IsEffectivelyVisible);
        var picker = Assert.Single(details.GetVisualDescendants().OfType<ComboBox>(), box => box.PlaceholderText == "Select slot");
        picker.SelectedItem = "DMM";
        Assert.Equal("DMM", vm.StationOverrides.DebugSlotName);
        var resource = Assert.Single(details.GetVisualDescendants().OfType<TextBox>(), box => box.PlaceholderText == "Resource");
        resource.Text = "MOCK::BENCH";
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("MOCK::BENCH", vm.StationOverrides.DebugResource);
        if (runSelected)
        {
            await vm.Run.RunSelectedCommand.ExecuteAsync();
            Assert.False(string.IsNullOrWhiteSpace(vm.LastRunId), vm.Status);
        }
        else
        {
            var apply = Assert.Single(details.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "Apply"));
            Assert.True(apply.IsEffectivelyEnabled && apply.IsEffectivelyVisible);
            apply.Command!.Execute(null);
        }
        Assert.Equal("MOCK::BENCH", host.InstrumentSlots.Single(slot => slot.Name == "DMM").ResourceName);
        Assert.True(host.TryGetParameter(key, out var value));
        Assert.Equal(expected, value);
        Assert.True(host.TryGetStepConditionSummary(vm.StepTree.SelectedStep!.Path, out var applied));
        Assert.Equal(applied, vm.StepDetail.ConditionSummary);
    }

    [AvaloniaFact]
    public async Task Temporary_measurement_controls_follow_the_step_and_reject_invalid_text_before_edits()
    {
        var host = new OpenTapSession(new Core.Settings.AppSettings { UseMockVisa = true, IsEngineerDebugMode = true });
        using var shown = E2EHarness.ShowMainWindowWithSession(host);
        shown.Main.NavigateToPageId("RunTest");
        var vm = E2EHarness.RunTestVm(shown.Main);
        await vm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        vm.IsEngineerDebugMode = true;
        vm.SessionPanel.DutSerialInput = "E2E-MEASUREMENT";
        vm.SessionPanel.OperatorInput = "E2E-Tech";
        await vm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
        void Select(Guid id)
        {
            vm.StepTree.SelectedStep = Flatten(vm.StepTree.Hierarchy).Single(node => node.Id == id.ToString());
            vm.Workspace.OpenDetails();
            vm.StepDetail.SelectedPane = StepDetailPane.Setup;
            Dispatcher.UIThread.RunJobs();
        }
        Select(SampleProgramFactory.MeanGteStepId);
        var threshold = OpenTapParameterInfo.FormatStepMemberKey(SampleProgramFactory.MeanGteStepId.ToString(), "Threshold");
        // The incoming parameter fields can move Apply while the setup pane is laying out.
        await E2EHarness.WaitUntilAsync(() => vm.StationOverrides.HasParameterFields &&
            vm.StationOverrides.ParameterFields.Any(field => field.Id == threshold));
        var details = Assert.Single(shown.Window.GetVisualDescendants().OfType<RunDetailsWorkspaceView>(), view => view.IsEffectivelyVisible);
        TextBox Field(string hint) => Assert.Single(details.GetVisualDescendants().OfType<TextBox>(), box => box.PlaceholderText == hint);
        var apply = Assert.Single(details.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "Apply"));
        Assert.True(Field("Mean threshold").IsEffectivelyVisible);
        Assert.False(Field("Sample count").IsEffectivelyVisible);
        Assert.False(Field("Interval (ms)").IsEffectivelyVisible);
        vm.StationOverrides.DebugSlotName = "DMM";
        Field("Resource").Text = "MOCK::ALTERNATE";
        var original = host.InstrumentSlots.Single(slot => slot.Name == "DMM").ResourceName;
        foreach (var badInput in new[] { "NaN", "-Infinity", "1e999", "1.2.3" })
        {
            Field("Mean threshold").Text = badInput;
            Dispatcher.UIThread.RunJobs();
            apply.Command!.Execute(null);
            Assert.Contains("finite mean threshold", vm.Status);
            Assert.Equal(original, host.InstrumentSlots.Single(slot => slot.Name == "DMM").ResourceName);
            Assert.True(host.TryGetParameter(threshold, out var unchanged));
            Assert.Equal("0", unchanged);
        }
        Field("Mean threshold").Text = "-1.25";
        await E2EHarness.PumpUiAsync();
        Assert.Equal("-1.25", vm.StationOverrides.DebugThresholdText);
        var clicks = 0;
        apply.Click += (_, _) => clicks++;
        OperatorWorkflowUiTests.Click(apply);
        Assert.Equal(1, clicks);
        Assert.True(host.TryGetParameter(threshold, out var changed));
        Assert.Equal("-1.25", changed);

        void CheckSummary()
        {
            Dispatcher.UIThread.RunJobs();
            Assert.True(host.TryGetStepConditionSummary(vm.StepTree.SelectedStep!.Path, out var applied));
            Assert.False(string.IsNullOrWhiteSpace(applied));
            Assert.Equal(applied, vm.StepDetail.ConditionSummary);
            Assert.Contains(details.GetVisualDescendants().OfType<TextBlock>(),
                label => label.IsEffectivelyVisible && label.Text == applied);
        }
        CheckSummary();
        Select(SampleProgramFactory.AcquireStepId);
        Assert.False(Field("Mean threshold").IsEffectivelyVisible);
        Assert.True(Field("Sample count").IsEffectivelyVisible);
        Assert.True(Field("Interval (ms)").IsEffectivelyVisible);
        Field("Sample count").Text = "2.5";
        Dispatcher.UIThread.RunJobs();
        apply.Command!.Execute(null);
        Assert.Contains("whole numbers", vm.Status);
        Field("Sample count").Text = "12";
        Dispatcher.UIThread.RunJobs();
        apply.Command!.Execute(null);
        var count = OpenTapParameterInfo.FormatStepMemberKey(SampleProgramFactory.AcquireStepId.ToString(), "SampleCount");
        Assert.True(host.TryGetParameter(count, out var samples));
        Assert.Equal("12", samples);
        Assert.True(host.TryGetParameter(OpenTapParameterInfo.FormatStepMemberKey(SampleProgramFactory.AcquireStepId.ToString(), "IntervalMs"), out var interval));
        Assert.Equal("5", interval);
        CheckSummary();
        Select(SampleProgramFactory.MeanGteStepId);
        Assert.True(string.IsNullOrEmpty(Field("Mean threshold").Text));
        Assert.True(string.IsNullOrEmpty(Field("Sample count").Text));
    }

    [AvaloniaFact]
    public async Task Inspect_page_loads_hierarchy_tree()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var main = shown.Main;
        main.NavigateToPageId("RunTest");
        var runVm = E2EHarness.RunTestVm(main);
        await runVm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();

        main.NavigateToPageId("Inspect");
        Assert.Same(main.Inspect, main.CurrentPage);
        Assert.Contains(main.Inspect.Hierarchy, r => r.Children.Count > 0 || r.Name.Length > 0);
    }

    [AvaloniaFact]
    public async Task Inspect_OpenOnRun_selects_step_on_run_board()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var main = shown.Main;
        main.NavigateToPageId("RunTest");
        var runVm = E2EHarness.RunTestVm(main);
        await runVm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();

        main.NavigateToPageId("Inspect");
        main.Inspect.Refresh();
        var leaf = Flatten(main.Inspect.Hierarchy).First(s => s.Children.Count == 0);
        main.Inspect.SelectedStep = leaf;
        await main.Inspect.OpenOnRunCommand.ExecuteAsync();

        Assert.Equal("RunTest", main.SelectedItem?.Id);
        Assert.Equal(leaf.Path, runVm.StepTree.SelectedStep?.Path);
    }

    [AvaloniaFact]
    public async Task Board_demo_program_loads_and_Inspect_shows_nested_sections()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var main = shown.Main;
        main.NavigateToPageId("RunTest");
        var runVm = E2EHarness.RunTestVm(main);

        await runVm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        runVm.ProgramSelection.SelectedProgram = runVm.ProgramSelection.Programs.First(p =>
            string.Equals(p.Path, BoardDemoProgramFactory.EmbeddedName, StringComparison.OrdinalIgnoreCase));
        await E2EHarness.WaitUntilAsync(
            () => Flatten(runVm.StepTree.Hierarchy).Any(s => s.Path.Contains("Power Rails", StringComparison.OrdinalIgnoreCase)),
            TimeSpan.FromSeconds(30),
            "Board demo hierarchy did not load.");

        main.NavigateToPageId("Inspect");
        main.Inspect.Refresh();
        Assert.Contains(
            Flatten(main.Inspect.Hierarchy),
            s => s.Name.Contains("3V3", StringComparison.OrdinalIgnoreCase)
                 || s.Path.Contains("3V3", StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<HierarchyStepViewModel> Flatten(IEnumerable<HierarchyStepViewModel> roots)
    {
        foreach (var node in roots)
        {
            yield return node;
            foreach (var child in Flatten(node.Children))
            {
                yield return child;
            }
        }
    }

    [AvaloniaFact]
    public async Task Results_refresh_and_open_after_run()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var main = shown.Main;
        var runVm = E2EHarness.RunTestVm(main);

        await runVm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        runVm.SessionPanel.DutSerialInput = "E2E-SN-2";
        runVm.SessionPanel.OperatorInput = "E2E-Tech";
        await runVm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
        await RunToCompletionAsync(runVm);

        main.NavigateToPageId("Results");
        var results = E2EHarness.ResultsVm(main);
        await results.RefreshCommand.ExecuteAsync();
        Assert.True(results.Runs.Count >= 1);
        Assert.Equal("E2E-SN-2", results.Runs[0].DutSerial);

        results.SelectedRun = results.Runs[0];
        await results.OpenCommand.ExecuteAsync();
        Assert.NotNull(results.OpenedRun);
        Assert.Equal(RunResult.Passed, results.OpenedRun.Result);
        Assert.Equal("E2E-SN-2", results.OpenedRun.DutSerial);
        Assert.True(results.ShowDetail);
    }

    [AvaloniaFact]
    public async Task Report_preview_load_latest_renders_pages()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var main = shown.Main;
        var runVm = E2EHarness.RunTestVm(main);

        await runVm.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        runVm.SessionPanel.DutSerialInput = "E2E-SN-3";
        runVm.SessionPanel.OperatorInput = "E2E-Tech";
        await runVm.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
        await RunToCompletionAsync(runVm);
        await E2EHarness.WaitUntilAsync(
            () => !string.IsNullOrWhiteSpace(runVm.LastRunId),
            TimeSpan.FromSeconds(30));

        main.NavigateToPageId("ReportPreview");
        var preview = E2EHarness.ReportPreviewVm(main);
        await preview.LoadLatestCommand.ExecuteAsync();
        await E2EHarness.WaitUntilAsync(
            () => preview.Pages.Count >= 1 || preview.Status.Contains("failed", StringComparison.OrdinalIgnoreCase),
            TimeSpan.FromMinutes(2),
            "Report preview did not load pages.");

        Assert.True(preview.Pages.Count >= 1, preview.Status);
    }

    [AvaloniaFact]
    public async Task SetLimits_does_not_drop_the_next_live_sample()
    {
        var plot = new Widgets.MeasurementPlot.MeasurementPlotView();
        plot.UpdateTimeSeries([0], [1.0], 1, followLive: true, force: true);
        Assert.Equal(1, plot.LastRenderedPointCount);

        await Task.Delay(60);
        plot.SetLimits(0, 2);
        plot.UpdateTimeSeries([0, 1], [1.0, 2.0], 2, followLive: true, force: false);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(2, plot.LastRenderedPointCount);
    }

    [AvaloniaFact]
    public async Task Plot_renders_the_last_update_of_a_fast_capture()
    {
        var plot = new Widgets.MeasurementPlot.MeasurementPlotView();
        plot.UpdateTimeSeries([0], [0d], force: true);
        plot.UpdateTimeSeries([0, 0.001, 0.002], [0d, 1d, 0d]);

        await E2EHarness.WaitUntilAsync(() => plot.LastRenderedPointCount == 3, TimeSpan.FromSeconds(2));
    }

    [AvaloniaFact]
    public void Capture_axes_exclude_run_events_outside_the_waveform()
    {
        var plot = new Widgets.MeasurementPlot.MeasurementPlotView();
        plot.SetEvents([(0, "Started"), (12.002, "Trigger"), (80, "Completed")]);
        plot.UpdateTimeSeries([12, 12.002, 12.004], [0d, 2d, 0d], 3, followLive: true, force: true);

        var limits = Assert.IsType<ScottPlot.Avalonia.AvaPlot>(plot.Content).Plot.Axes.GetLimits();
        Assert.InRange(limits.Left, 11.99, 12.0);
        Assert.InRange(limits.Right, 12.004, 12.02);
    }

    [AvaloniaFact]
    public void SetCursor_snaps_and_clear_drops_the_line()
    {
        var plot = new Widgets.MeasurementPlot.MeasurementPlotView();
        plot.UpdateTimeSeries([0, 1], [1.0, 2.0], 2, followLive: true, force: true);
        Dispatcher.UIThread.RunJobs();

        plot.SetCursor(0.1, announce: false);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0.0, plot.CursorX);
        Assert.False(plot.FollowLive);

        plot.SetCursor(0.9, announce: false);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1.0, plot.CursorX);
        Assert.False(plot.FollowLive);

        plot.UpdateTimeSeries([0, 1, 2], [1.0, 2.0, 3.0], 3, followLive: true, force: true);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1.0, plot.CursorX);
        Assert.False(plot.FollowLive);

        plot.ClearCursor();
        Dispatcher.UIThread.RunJobs();
        Assert.Null(plot.CursorX);
        Assert.True(plot.FollowLive);
    }

    [AvaloniaFact]
    public void SetCursor_null_does_not_resume_follow_live_when_no_line_is_placed()
    {
        var plot = new Widgets.MeasurementPlot.MeasurementPlotView();
        plot.UpdateTimeSeries([0, 1], [1.0, 2.0], 2, followLive: true, force: true);
        Dispatcher.UIThread.RunJobs();
        plot.SetFollowLive(false);
        Assert.False(plot.FollowLive);

        plot.SetCursor(null, announce: false);
        Dispatcher.UIThread.RunJobs();
        Assert.Null(plot.CursorX);
        Assert.False(plot.FollowLive);

        plot.UpdateTimeSeries([0, 1, 2], [1.0, 2.0, 3.0], 3, followLive: false, force: true);
        plot.SetCursor(null, announce: false);
        Dispatcher.UIThread.RunJobs();
        Assert.False(plot.FollowLive);
    }

    [AvaloniaFact]
    public void SetCursor_resumes_follow_live_when_the_series_empties()
    {
        var plot = new Widgets.MeasurementPlot.MeasurementPlotView();
        plot.UpdateTimeSeries([0, 1], [1.0, 2.0], 2, followLive: true, force: true);
        Dispatcher.UIThread.RunJobs();
        plot.SetCursor(0.1, announce: false);
        Dispatcher.UIThread.RunJobs();
        Assert.False(plot.FollowLive);
        Assert.Equal(0.0, plot.CursorX);

        plot.UpdateTimeSeries([], [], 0, followLive: false, force: true);
        Dispatcher.UIThread.RunJobs();
        Assert.Null(plot.CursorX);
        Assert.True(plot.FollowLive);
    }

    [AvaloniaFact]
    public void SetCursor_resnaps_when_the_window_drops_the_point()
    {
        var plot = new Widgets.MeasurementPlot.MeasurementPlotView();
        plot.UpdateTimeSeries([0.0, 40.0], [1.0, 1.5], 2, followLive: true, force: true);
        Dispatcher.UIThread.RunJobs();
        plot.SetCursor(0.0, announce: false);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0.0, plot.CursorX);

        plot.UpdateTimeSeries([40.0], [1.5], 1, followLive: true, force: true);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(40.0, plot.CursorX);
        Assert.False(plot.FollowLive);
    }
}
