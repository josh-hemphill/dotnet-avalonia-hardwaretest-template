using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HardwareTest.Core.Runs;
using HardwareTest.Features.Results;
using HardwareTest.Widgets.Presentation;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class OperatorResultsPagingTests
{
    [AvaloniaTheory]
    [InlineData(900, 600, 20)]
    [InlineData(1280, 800, 14)]
    public async Task Saved_measurements_page_by_keyboard_and_keep_rendered_rows_and_gauges_bounded(
        int width, int height, int font)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        window.Width = width;
        window.Height = height;
        window.FontSize = font;
        shown.Main.IsNavPaneOpen = width >= 1280;
        shown.Main.NavigateToPageId("Results");
        var store = E2EHarness.RequireApp().Services.GetRequiredService<IRunStore>();
        var vm = shown.Main.Results;
        await vm.RefreshCommand.ExecuteAsync();
        var view = Assert.Single(window.GetVisualDescendants().OfType<ResultsView>(), item => item.IsEffectivelyVisible);
        var rows = view.FindControl<ItemsControl>("EvaluatedRowItems")!;
        var gauges = view.FindControl<ItemsControl>("GaugeItems")!;
        var failedOnly = view.FindControl<CheckBox>("FailedMetricsOnly")!;
        var search = view.FindControl<TextBox>("EvaluatedSearchBox")!;
        var execution = Guid.NewGuid();

        await Open(800);
        CheckRendered(50, 12);
        Assert.True(failedOnly.IsChecked);
        Assert.Contains("51 failed of 800 evaluated", vm.EvaluatedSummary);
        Assert.True(failedOnly.Focus());
        Press(Key.Tab, PhysicalKey.Tab);
        var next = PagerButton("Next page of evaluated results");
        Assert.True(next.IsFocused);
        OperatorWorkflowUiTests.Inside(next, window);
        Press(Key.Enter, PhysicalKey.Enter);
        CheckRendered(1, 12);
        Assert.True(PagerButton("Previous page of evaluated results").IsFocused);
        Assert.False(next.IsEffectivelyEnabled);
        Assert.Contains(rows.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "metric-614");
        var trace = Assert.Single(rows.GetVisualDescendants().OfType<Expander>());
        trace.IsExpanded = true;
        CheckRendered(1, 12);
        Assert.Contains(execution.ToString("D"), Assert.Single(trace.GetVisualDescendants().OfType<SelectableTextBlock>()).Text);
        Activate("Previous page of evaluated results");
        CheckRendered(50, 12);
        Activate("Last page of evaluated results");
        CheckRendered(1, 12);

        Assert.True(failedOnly.Focus());
        Press(Key.Space, PhysicalKey.Space);
        CheckRendered(50, 12);
        Assert.False(failedOnly.IsChecked);
        Assert.Contains("Page 1 of 16", vm.EvaluatedSummary);
        Activate("Last page of evaluated results");
        CheckRendered(50, 12);
        Assert.Contains(rows.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "metric-800");
        Activate("Last page of gauges");
        CheckRendered(50, 8);
        Assert.Contains("793–800 of 800 gauges", vm.GaugeSummary);
        Assert.Contains(gauges.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "metric-800");
        Assert.True(PagerButton("Previous page of gauges").IsFocused);
        Activate("First page of gauges");
        CheckRendered(50, 12);
        Assert.Equal(16, vm.EvaluatedPager.Page);

        Search("no matches");
        CheckRendered(0, 12);
        Assert.True(search.IsEffectivelyVisible);
        Search("METRIC-614");
        CheckRendered(1, 12);
        Assert.Equal("metric-614", Assert.Single(vm.EvaluatedRows).Name);
        Search("metric");
        CheckRendered(50, 12);
        Assert.Equal(1, vm.EvaluatedPager.Page);
        Activate("Last page of evaluated results");
        Activate("Last page of gauges");
        await Open(13);
        CheckRendered(13, 12);
        Assert.Equal(string.Empty, search.Text);
        Assert.False(failedOnly.IsChecked);
        Assert.False(PagerButton("Next page of evaluated results").IsEffectivelyVisible);
        Activate("Next page of gauges");
        CheckRendered(13, 1);
        Assert.Contains(gauges.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "metric-013");
        await Open(12);
        CheckRendered(12, 12);
        Assert.False(PagerButton("Next page of gauges").IsEffectivelyVisible);
        await Open(0);
        CheckRendered(0, 0);
        Assert.False(rows.IsEffectivelyVisible);
        Assert.False(gauges.IsEffectivelyVisible);

        async Task Open(int count)
        {
            var run = new TestRunRecord
            {
                RunId = "paging-" + Guid.NewGuid().ToString("N"),
                PlanName = "Saved measurements",
                PlanId = "paging",
                StartedAt = DateTimeOffset.UtcNow,
                Result = count == 800 ? RunResult.Failed : RunResult.Passed,
                Samples = [.. Enumerable.Range(1, count).Select(i => new StoredSample
                {
                    MetricKey = $"metric-{i:D3}", DisplayRole = "scalar", Value = i, StepRunId = execution,
                    RowVerdict = count == 800 && (i <= 50 || i == 614) ? "Fail" : "Pass"
                })]
            };
            await store.SaveAsync(run);
            await vm.OpenRunByIdAsync(run.RunId);
            Assert.Equal(run.RunId, vm.OpenedRun?.RunId);
        }

        void CheckRendered(int rowCount, int gaugeCount)
        {
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Assert.Equal(rowCount, rows.GetVisualDescendants().OfType<Expander>().Count());
            Assert.Equal(rowCount, rows.GetVisualDescendants().OfType<LimitReadoutView>().Count());
            Assert.Equal(gaugeCount, view.GetVisualDescendants().OfType<MetricGaugeView>().Count());
        }

        Button PagerButton(string name)
        {
            return Assert.Single(view.GetVisualDescendants().OfType<Button>(),
                button => AutomationProperties.GetName(button) == name);
        }

        void Activate(string name)
        {
            var button = PagerButton(name);
            button.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            OperatorWorkflowUiTests.Inside(button, window);
            Assert.True(button.Focus(), name);
            Press(Key.Enter, PhysicalKey.Enter);
        }

        void Search(string query)
        {
            search.BringIntoView();
            Assert.True(search.Focus());
            search.SelectAll();
            window.KeyTextInput(query);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(query, search.Text);
        }

        void Press(Key key, PhysicalKey physical)
        {
            window.KeyPress(key, RawInputModifiers.None, physical, null);
            window.KeyRelease(key, RawInputModifiers.None, physical, null);
            Dispatcher.UIThread.RunJobs();
        }
    }
}
