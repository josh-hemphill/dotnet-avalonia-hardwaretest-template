using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HardwareTest.Core.Runs;
using HardwareTest.Features.Presentation;
using HardwareTest.Features.Results;
using HardwareTest.Features.RunTest;
using HardwareTest.OpenTap.Host;
using HardwareTest.Widgets.MeasurementPlot;
using HardwareTest.Widgets.Presentation;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class OperatorResultsLayoutTests
{
    [AvaloniaTheory]
    [InlineData(14, 1.0)]
    [InlineData(14, 1.5)]
    [InlineData(20, 1.25)]
    [InlineData(20, 1.5)]
    public async Task Compact_navigation_matches_toggle_insets_and_centers_icons(int font, double scale)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        window.FontSize = font;
        window.SetRenderScaling(scale);
        var nav = window.FindControl<Features.Shell.OperatorNavigationView>("NavView")!;
        var toggle = ByName<Button>(nav, "Toggle navigation");
        var shape = Assert.Single(toggle.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>());
        var expanded = shape.Data;
        OperatorWorkflowUiTests.Click(toggle);
        await E2EHarness.PumpUiAsync();
        Assert.False(shown.Main.IsNavPaneOpen);
        Assert.NotSame(expanded, shape.Data);

        var menu = Assert.Single(nav.GetVisualDescendants().OfType<ScrollViewer>(),
            scroll => scroll.Name == "MenuItemsScrollViewer");
        var toggleBackground = Assert.Single(toggle.GetVisualDescendants().OfType<Border>(), border => border.Name == "LayoutRoot");
        var itemBackgrounds = menu.GetVisualDescendants().OfType<Border>()
            .Where(border => border.Name == "LayoutRoot").ToArray();
        Assert.NotEmpty(itemBackgrounds);
        var toggleLeft = toggleBackground.TranslatePoint(default, nav)!.Value.X;
        var toggleRight = toggleLeft + toggleBackground.Bounds.Width;
        var center = shape.TranslatePoint(new Point(shape.Bounds.Width / 2, shape.Bounds.Height / 2), nav)!.Value.X;
        var tolerance = 1 / scale;
        foreach (var background in itemBackgrounds)
        {
            var left = background.TranslatePoint(default, nav)!.Value.X;
            var right = left + background.Bounds.Width;
            Assert.InRange(left, toggleLeft - tolerance, toggleLeft + tolerance);
            Assert.InRange(right, toggleRight - tolerance, toggleRight + tolerance);
            var icon = Assert.Single(background.GetVisualDescendants().OfType<Viewbox>(), viewbox => viewbox.Name == "IconBox");
            var iconCenter = icon.TranslatePoint(new Point(icon.Bounds.Width / 2, icon.Bounds.Height / 2), nav)!.Value.X;
            Assert.InRange(iconCenter, center - tolerance, center + tolerance);
        }

        OperatorWorkflowUiTests.Click(toggle);
        await E2EHarness.PumpUiAsync();
        Assert.True(shown.Main.IsNavPaneOpen);
        Assert.Same(expanded, shape.Data);
    }

    [AvaloniaTheory]
    [InlineData(14)]
    [InlineData(20)]
    public async Task Compact_results_use_full_width_and_close_reopens_the_same_selected_run_without_changing_evidence(int font)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window; window.Width = 900; window.Height = 600; window.FontSize = font;
        var main = shown.Main; main.IsNavPaneOpen = false;
        main.NavigateToPageId("Results");
        var vm = main.Results;
        await vm.RefreshCommand.ExecuteAsync();
        var view = window.GetVisualDescendants().OfType<ResultsView>().Single(control => control.IsEffectivelyVisible);
        var layout = view.FindControl<Grid>("ResultsLayout")!;
        var list = view.FindControl<ListBox>("RunResultsList")!;
        Assert.Equal(0, layout.ColumnDefinitions[1].Width.Value);
        var store = E2EHarness.RequireApp().Services.GetRequiredService<IRunStore>();
        var record = new TestRunRecord
        {
            RunId = "layout-" + Guid.NewGuid().ToString("N"),
            PlanId = "operator-layout",
            PlanName = "Controller acceptance",
            DutSerial = "DUT-UI-42",
            DutPartNumber = "PART-42",
            OperatorName = "Review operator",
            SessionId = "SESSION-UI-42",
            StartedAt = DateTimeOffset.UtcNow,
            Result = RunResult.Passed,
            Samples = [new StoredSample { Channel = "VDC", Value = 5, Unit = "V" }]
        };
        await store.SaveAsync(record);
        var storedPath = Path.Combine(store.GetRunDirectory(record.RunId), "run.json");
        var bytes = File.ReadAllBytes(storedPath);
        await vm.RefreshCommand.ExecuteAsync();
        vm.SearchText = record.RunId;
        await E2EHarness.PumpUiAsync();
        var summary = Assert.Single(vm.Runs);
        vm.SelectedRun = summary;
        await E2EHarness.WaitUntilAsync(() => vm.ShowDetail);
        Assert.False(view.FindControl<DockPanel>("ResultsListPane")!.IsEffectivelyVisible);
        var detail = view.FindControl<Border>("ResultsDetailPane")!;
        Assert.Equal(0, Grid.GetColumn(detail));
        Inside(detail, window);
        var close = view.FindControl<Button>("ResultsCloseButton")!;
        Inside(close, window);
        OperatorWorkflowUiTests.Click(close);
        Assert.False(vm.ShowDetail);
        Assert.Same(summary, vm.SelectedRun);
        var focused = Assert.IsAssignableFrom<Control>(window.FocusManager!.GetFocusedElement());
        Assert.True(ReferenceEquals(focused, list) || focused.GetVisualAncestors().Contains(list));
        Assert.True(list.Bounds.Width > 650);
        var row = Assert.IsAssignableFrom<Control>(list.ContainerFromIndex(0));
        var rowName = ControlAutomationPeer.CreatePeerForElement(row).GetName();
        Assert.Contains(summary.PlanName, rowName);
        Assert.Contains(summary.DutSerial!, rowName);
        Assert.Contains(summary.Result.ToString(), rowName);
        Inside(row, window);
        var click = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
        window.MouseDown(click, MouseButton.Left); window.MouseUp(click, MouseButton.Left);
        await E2EHarness.WaitUntilAsync(() => vm.ShowDetail);
        Assert.Equal(record.RunId, vm.OpenedRun!.RunId);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        await E2EHarness.WaitUntilAsync(() => !vm.ShowDetail
            && window.FocusManager!.GetFocusedElement() is Control restoredFocus
            && (ReferenceEquals(restoredFocus, list) || restoredFocus.GetVisualAncestors().Contains(list)),
            TimeSpan.FromSeconds(5), "Escape did not restore focus within the saved-run list.");
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        await E2EHarness.WaitUntilAsync(() => vm.ShowDetail && vm.OpenedRun?.RunId == record.RunId);
        OperatorWorkflowUiTests.Click(close);
        var search = view.FindControl<TextBox>("ResultsSearchBox")!;
        Assert.NotNull(AutomationProperties.GetLabeledBy(search));
        _ = search.Focus(); search.SelectAll(); window.KeyTextInput("no-matching-run-identifier");
        await E2EHarness.WaitUntilAsync(() => vm.Runs.Count == 0);
        Assert.Equal("No matching runs", vm.EmptyResultsTitle);
        var clear = ByName<Button>(view, "Clear unmatched results search and filters");
        Inside(clear, window);
        OperatorWorkflowUiTests.Click(clear);
        Assert.Contains(vm.Runs, run => run.RunId == record.RunId);
        Assert.False(vm.HasActiveFilters);
        var filters = ByName<Expander>(view, "Result filters"); filters.IsExpanded = true;
        Dispatcher.UIThread.RunJobs();
        foreach (var name in new[] { "result", "plan", "dut", "operator", "date" })
        {
            var field = ByName<ComboBox>(view, "Filter results by " + name);
            Assert.NotNull(AutomationProperties.GetLabeledBy(field));
            Inside(field, window);
        }
        Assert.Equal(bytes, File.ReadAllBytes(storedPath));
        Assert.False(main.RunTest.IsRunning);
    }

    [AvaloniaTheory]
    [InlineData(900, 600, 20, 120)]
    [InlineData(1280, 800, 14, 300)]
    public async Task Dedicated_chart_keeps_metric_options_and_a_real_plot_inside_the_workspace(int width, int height, int font, int minimumPlotHeight)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window; window.Width = width; window.Height = height; window.FontSize = font;
        var main = shown.Main; main.IsNavPaneOpen = width >= 1280;
        main.NavigateToPageId("RunTest");
        var run = main.RunTest;
        run.SessionPanel.DutSerialInput = "CHART-UI-42"; run.SessionPanel.DutPartInput = "PART-42";
        run.SessionPanel.DutRevisionInput = "B"; run.SessionPanel.OperatorInput = "Chart operator";
        await run.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
        Assert.False(run.SessionPanel.SessionBlocked);
        await E2EHarness.WaitUntilAsync(() => window.GetVisualDescendants().OfType<RunTestView>()
            .Any(view => view.IsEffectivelyVisible));
        var board = Assert.Single(window.GetVisualDescendants().OfType<RunTestView>(), view => view.IsEffectivelyVisible);
        var chartTab = Assert.IsType<ToggleButton>(board.FindControl<ToggleButton>("ChartWorkspaceTab"));
        Assert.False(chartTab.IsEffectivelyVisible);
        _ = run.Live.ApplySample(new MeasurementSampleEvent("VDC", 0, 5, DateTimeOffset.UtcNow, DisplayRole: "timeseries", Unit: "V"), "Review/Voltage", null, null);
        _ = run.Live.ApplySample(new MeasurementSampleEvent("VDC", 1, 5.1, DateTimeOffset.UtcNow.AddSeconds(1), DisplayRole: "timeseries", Unit: "V"), "Review/Voltage", null, null);
        run.Workspace.Refresh(); run.Workspace.OpenChart();
        await E2EHarness.PumpUiAsync();
        Assert.True(chartTab.IsEffectivelyVisible);
        var chart = window.GetVisualDescendants().OfType<RunChartWorkspaceView>().Single(control => control.IsEffectivelyVisible);
        Inside(ByName<ComboBox>(chart, "Metric"), window);
        Inside(ByName<ToggleButton>(board, "Steps"), window);
        var options = ByName<Button>(chart, "Chart options"); Inside(options, window);
        var plot = chart.FindControl<MeasurementPlotView>("Plot")!;
        Inside(plot, window);
        Assert.True(plot.Bounds.Height >= minimumPlotHeight, $"Chart plot height {plot.Bounds.Height} must remain useful.");
        Assert.True(plot.Bounds.Width >= 300);
        var popup = Assert.IsType<Flyout>(options.Flyout); popup.ShowAt(options);
        Dispatcher.UIThread.RunJobs();
        var menu = Assert.IsType<ScrollViewer>(popup.Content);
        Assert.True(ByName<ComboBox>(menu, "Sample window").IsEffectivelyVisible);
        Assert.True(ByName<Button>(menu, "Reset chart view").IsEffectivelyVisible);
        popup.Hide();
        Assert.Equal(2, run.Live.PlotYsLength);
        _ = run.Live.ApplySample(new MeasurementSampleEvent("IDC", 0, 0.4, DateTimeOffset.UtcNow,
            DisplayRole: "timeseries", Unit: "A"), "Review/Voltage", null, null);
        var compare = chart.GetVisualDescendants().OfType<CheckBox>().Single(box => Equals(box.Content, "Side by side"));
        Assert.True(compare.IsEffectivelyVisible);
        OperatorWorkflowUiTests.Click(compare);
        await E2EHarness.PumpUiAsync();
        var comparison = Assert.Single(chart.GetVisualDescendants().OfType<LiveComparisonPlot>(), item => item.IsEffectivelyVisible);
        Assert.Equal("V", comparison.Snapshot?.Unit);
        Assert.Equal(2, comparison.Snapshot?.Length);
        Assert.Equal("A", run.Live.PlotYLabel);
        Assert.False(run.IsRunning);
    }

    [AvaloniaFact]
    public async Task Saved_overlay_layers_two_compatible_sources_and_draws_unmodified_scoring_bounds()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        window.Width = 900;
        window.Height = 600;
        window.FontSize = 20;
        var main = shown.Main;
        main.IsNavPaneOpen = false;
        var store = E2EHarness.RequireApp().Services.GetRequiredService<IRunStore>();
        const string step = "Fixture/Differential";
        var now = DateTimeOffset.UtcNow;
        StoredSample Sample(string channel, string unit, int index, double value, double? low = null, double? high = null,
            double? elapsed = null, string? basis = "Review ladder")
        {
            return new()
            {
                Channel = channel,
                Unit = unit,
                DisplayRole = "timeseries",
                StepPath = step,
                Timestamp = now,
                SampleIndex = index,
                Value = value,
                LimitLow = low,
                LimitHigh = high,
                ElapsedMs = elapsed,
                CaptureCoordinateBasis = basis,
            };
        }
        var run = new TestRunRecord
        {
            RunId = "overlay-" + Guid.NewGuid().ToString("N"),
            PlanId = "overlay",
            PlanName = "Overlay fixture",
            StartedAt = now,
            Result = RunResult.Passed,
            Samples =
            [
                Sample("measured", "V", 0, 1.1, 0.8, 1.3), Sample("measured", "V", 2, 2.9, 2.4, 3.2),
                Sample("golden", "V", 0, 1), Sample("golden", "V", 2, 3),
                Sample("current", "A", 0, 2), Sample("current", "A", 2, 3),
                Sample("timed", "V", 0, 2, elapsed: 0), Sample("timed", "V", 2, 3, elapsed: 0.5),
                Sample("shifted", "V", 0, 1, basis: "Edited review ladder"),
                Sample("shifted", "V", 2, 3, basis: "Edited review ladder"),
                Sample("legacy-loaded", "V", 0, 2, elapsed: 0, basis: null),
                Sample("legacy-loaded", "V", 2, 3, elapsed: 0.5, basis: null),
                Sample("legacy-tracking", "V", 0, 2, elapsed: 0, basis: null),
                Sample("legacy-tracking", "V", 2, 2.5, elapsed: 0.5, basis: null),
            ],
        };
        var previous = new TestRunRecord
        {
            RunId = "reference-" + Guid.NewGuid().ToString("N"),
            PlanId = run.PlanId,
            PlanName = run.PlanName,
            StartedAt = now.AddDays(-1),
            Result = RunResult.Passed,
            Samples =
            [
                Sample("measured", "V", 0, 1.02), Sample("measured", "V", 2, 2.98),
                Sample("legacy-loaded", "V", 0, 2.1, elapsed: 0, basis: null),
                Sample("legacy-loaded", "V", 2, 3.1, elapsed: 0.5, basis: null),
            ],
        };
        await store.SaveAsync(previous);
        await store.SaveAsync(run);
        main.NavigateToPageId("Results");
        await main.Results.OpenRunByIdAsync(run.RunId);
        await E2EHarness.PumpUiAsync();
        E2EHarness.ClickSavedResultSection(window, "Waveforms");
        var results = main.Results;
        results.SelectedWaveform = Assert.Single(results.WaveformTiles, tile => tile.MetricKey == "measured");
        await E2EHarness.PumpUiAsync();
        Assert.Equal("golden (V)", Assert.Single(results.WaveformOverlay.Choices).Label);
        Assert.Equal([0d, 2d], results.SelectedWaveform.Xs);

        var button = ByName<Button>(window, "Overlay compatible traces");
        OperatorWorkflowUiTests.Click(button);
        var flyout = Assert.IsType<Flyout>(button.Flyout);
        var menu = Assert.IsType<ContentControl>(flyout.Content);
        var referencePicker = ByName<ComboBox>(menu, "Load comparison run");
        referencePicker.SelectedItem = Assert.Single(results.WaveformOverlay.ReferenceRuns);
        await E2EHarness.WaitUntilAsync(() => results.WaveformOverlay.First is not null);
        Assert.Equal(previous.RunId, results.WaveformOverlay.SelectedReferenceRun?.RunId);
        ByName<ComboBox>(menu, "Second overlay trace").SelectedItem = Assert.Single(results.WaveformOverlay.Choices, choice => choice.Label == "golden (V)");
        flyout.Hide();
        var chart = Assert.Single(window.GetVisualDescendants().OfType<ResultsChartHost>(), item => item.IsEffectivelyVisible);
        var plot = Assert.IsType<ScottPlot.Avalonia.AvaPlot>(Assert.Single(chart.GetVisualDescendants().OfType<MeasurementPlotView>()).Content).Plot;
        var lines = plot.GetPlottables<ScottPlot.Plottables.Scatter>().ToArray();
        Assert.Equal(5, lines.Length);
        Assert.Equal(ScottPlot.LinePattern.Dashed, lines[1].LinePattern);
        Assert.Equal(ScottPlot.LinePattern.Dotted, lines[2].LinePattern);
        Assert.Equal(0.8, lines[3].Data.GetScatterPoints().First().Y);
        Assert.Equal(3.2, lines[4].Data.GetScatterPoints().Last().Y);
        Assert.False(plot.Legend.IsVisible);
        var figure = Assert.IsType<Core.Reporting.WaveformFigure>(results.CreateWaveformFigure(false, true)?.Figure);
        Assert.Equal(3, figure.Traces.Length);
        Assert.Contains(run.RunId, figure.Traces[0].Source, StringComparison.Ordinal);
        Assert.Contains(previous.RunId, figure.Traces[1].Source, StringComparison.Ordinal);
        Assert.Equal(0.8, figure.Lower![0].Y);
        OperatorWorkflowUiTests.Click(button);
        var clear = ByName<Button>(menu, "Clear second overlay");
        Assert.True(clear.Focus());
        var popupRoot = Assert.IsAssignableFrom<TopLevel>(TopLevel.GetTopLevel(clear));
        popupRoot.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        popupRoot.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Dispatcher.UIThread.RunJobs();
        Assert.Null(results.WaveformOverlay.Second);
        Assert.NotNull(results.WaveformOverlay.First);
        flyout.Hide();
        results.SelectedWaveform = Assert.Single(results.WaveformTiles, tile => tile.MetricKey == "timed");
        Assert.False(results.WaveformOverlay.HasLayers);
        Assert.Contains("no captures compatible", results.WaveformOverlay.ReferenceStatus, StringComparison.Ordinal);
        results.SelectedWaveform = Assert.Single(results.WaveformTiles, tile => tile.MetricKey == "legacy-loaded");
        Assert.Contains("legacy-loaded", Assert.Single(results.WaveformOverlay.Choices).Label, StringComparison.Ordinal);
        Assert.Equal("Captures recorded by the comparison run.", results.WaveformOverlay.ReferenceStatus);
    }

    [AvaloniaFact]
    public void Saved_log_sweep_preserves_gaps_and_keyboard_selection()
    {
        var tile = new PresentationTileViewModel("Frequency sweep", PresentationTileKind.Timeseries, "timeseries", "V", "Review/Sweep")
        {
            IsCapture = true,
            PointLimits = new([1, 1, 1, 1], [4, 4, 4, 4]),
        };
        tile.SetSeries([100, 0, 10, 1000], [2, 30_000, 2, 5], new PlotAxis(PlotAxisKind.Numeric, "Hz"), []);
        var host = new ResultsChartHost { DataContext = tile };
        var window = new Window { Width = 700, Height = 500, Content = host };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var plot = Assert.Single(host.GetVisualDescendants().OfType<MeasurementPlotView>());
            var canvas = Assert.IsType<ScottPlot.Avalonia.AvaPlot>(plot.Content);
            var options = Assert.Single(host.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "Plot options"));
            OperatorWorkflowUiTests.Click(options);
            var flyout = Assert.IsType<Flyout>(options.Flyout);
            var menu = Assert.IsType<StackPanel>(flyout.Content);
            Assert.Single(menu.Children.OfType<CheckBox>(), check => Equals(check.Content, "Logarithmic X axis")).IsChecked = true;
            Assert.Single(menu.Children.OfType<CheckBox>(), check => Equals(check.Content, "Shade outside primary point limits")).IsChecked = true;
            Assert.Contains(menu.Children.OfType<TextBlock>(), label => label.IsVisible && label.Text!.Contains("1 nonpositive", StringComparison.Ordinal));
            Assert.NotEmpty(canvas.Plot.GetPlottables<ScottPlot.Plottables.Polygon>());
            Assert.True(canvas.Plot.Axes.GetLimits().Top < 100);
            flyout.Hide();
            var interaction = ByName<CheckBox>(host, "Interact with saved results chart");
            interaction.IsChecked = true;
            Assert.True(canvas.Focus());
            KeyPress(Key.Right, PhysicalKey.ArrowRight);
            Assert.Equal(0, plot.CursorIndex);
            KeyPress(Key.Right, PhysicalKey.ArrowRight);
            Assert.Equal(2, plot.CursorIndex);
            Assert.Contains(host.GetVisualDescendants().OfType<TextBlock>(), text => text.IsVisible && text.Text == "10 Hz");
            Assert.Contains(host.GetVisualDescendants().OfType<TextBlock>(), text => text.IsVisible && text.Text == "Lower 1 V");
            KeyPress(Key.Escape, PhysicalKey.Escape);
            Assert.Null(plot.CursorIndex);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }

        void KeyPress(Key key, PhysicalKey physical)
        {
            window.KeyPress(key, RawInputModifiers.None, physical, null);
            window.KeyRelease(key, RawInputModifiers.None, physical, null);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Saved_chart_does_not_capture_page_wheel_until_interaction_is_requested()
    {
        var tile = new PresentationTileViewModel("VDC", PresentationTileKind.Timeseries, "timeseries", "V", "Review/Voltage");
        tile.SetSeries([1, 2, 3]);
        var host = new ResultsChartHost { DataContext = tile };
        var content = new StackPanel { Children = { host, new Border { Height = 1000 } } };
        var scroll = new ScrollViewer { Content = content };
        var window = new Window { Width = 700, Height = 500, Content = scroll };
        window.Show(); Dispatcher.UIThread.RunJobs();
        try
        {
            var plot = host.GetVisualDescendants().OfType<MeasurementPlotView>().Single();
            var interaction = ByName<CheckBox>(host, "Interact with saved results chart");
            Assert.False(plot.IsHitTestVisible);
            var center = plot.TranslatePoint(new Point(plot.Bounds.Width / 2, plot.Bounds.Height / 2), window)!.Value;
            window.MouseWheel(center, new Vector(0, -1), RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.True(scroll.Offset.Y > 0);
            interaction.IsChecked = true; Dispatcher.UIThread.RunJobs();
            Assert.True(plot.IsHitTestVisible);
            plot.SetCursor(1);
            _ = Assert.NotNull(plot.CursorX);
            interaction.IsChecked = false; Dispatcher.UIThread.RunJobs();
            Assert.False(plot.IsHitTestVisible);
            Assert.Null(plot.CursorX);
        }
        finally { window.Close(); Dispatcher.UIThread.RunJobs(); }
    }

    private static T ByName<T>(Control root, string name) where T : Control
        => root.GetVisualDescendants().OfType<T>().Single(control => AutomationProperties.GetName(control) == name);

    private static void Inside(Control control, Window window) => OperatorWorkflowUiTests.Inside(control, window);
}
