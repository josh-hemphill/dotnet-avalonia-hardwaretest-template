using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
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
public sealed class OperatorResultsFilteredKeyboardTests
{
    [AvaloniaFact]
    public async Task Keyboard_reaches_last_filtered_failure_and_its_trace_at_compact_size()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        window.Width = 900;
        window.Height = 600;
        window.FontSize = 20;
        shown.Main.IsNavPaneOpen = false;
        shown.Main.NavigateToPageId("Results");
        var store = E2EHarness.RequireApp().Services.GetRequiredService<IRunStore>();
        var vm = shown.Main.Results;
        await vm.RefreshCommand.ExecuteAsync();
        await vm.CloseDetailCommand.ExecuteAsync();
        Settle();
        var view = Assert.Single(window.GetVisualDescendants().OfType<ResultsView>(), v => v.IsEffectivelyVisible);
        var rows = view.FindControl<ItemsControl>("EvaluatedRowItems")!;
        var search = view.FindControl<TextBox>("EvaluatedSearchBox")!;
        var failed = view.FindControl<CheckBox>("FailedMetricsOnly")!;
        var execution = Guid.NewGuid();
        var other = Guid.NewGuid();
        var run = new TestRunRecord
        {
            RunId = "filtered-keys-" + Guid.NewGuid().ToString("N"),
            PlanId = "filtered-keys",
            PlanName = "Receiver test",
            StartedAt = DateTimeOffset.UtcNow,
            Result = RunResult.Failed,
            Samples = [.. Enumerable.Range(1, 800).Select(i => new StoredSample
            {
                MetricKey = $"metric-{i:D3}",
                DisplayRole = "scalar",
                Value = i,
                StepRunId = i == 614 ? execution : other,
                StepPath = i is <= 102 or 614 or 800 ? "RF / Receiver" : "DC / Supply",
                RowVerdict = i is <= 102 or 614 or 700 ? "Fail" : "Pass",
            })],
        };
        await store.SaveAsync(run);
        var document = Path.Combine(store.GetRunDirectory(run.RunId), "run.json");
        var original = File.ReadAllBytes(document);
        await vm.OpenRunByIdAsync(run.RunId);
        Settle();

        // From normal detail focus onwards, only the keyboard can move focus or scroll.
        Assert.Equal(run.RunId, vm.OpenedRun?.RunId);
        var close = view.FindControl<Button>("ResultsCloseButton")!;
        await E2EHarness.WaitUntilAsync(() => close.IsFocused, TimeSpan.FromSeconds(3));
        Assert.True(failed.IsChecked);
        Assert.Equal(104, vm.EvaluatedPager.Total);
        TabTo(search);
        window.KeyTextInput("RECEIVER");
        Settle();
        TabTo(failed);
        Assert.Equal(103, vm.EvaluatedPager.Total); // 700 fails outside the search, 800 matches but passes.
        Assert.Equal(3, vm.EvaluatedPager.PageCount);
        Assert.Equal(1, vm.EvaluatedPager.Page);
        Assert.Contains("104 failed of 800 evaluated", vm.EvaluatedSummary);
        var last = Pager("Last");
        TabTo(last);
        Press(Key.Enter, PhysicalKey.Enter);
        Assert.Equal(3, vm.EvaluatedPager.Page);
        Assert.Equal("RECEIVER", search.Text);
        Assert.True(failed.IsChecked);
        Assert.True(Pager("Previous").IsFocused);
        Assert.False(last.IsEffectivelyEnabled);
        Assert.Equal(new[] { "metric-101", "metric-102", "metric-614" }, vm.EvaluatedRows.Select(row => row.Name));
        Assert.Equal(3, rows.GetVisualDescendants().OfType<Expander>().Count());
        Assert.Equal(12, view.GetVisualDescendants().OfType<MetricGaugeView>().Count());

        var item = Assert.IsAssignableFrom<Control>(rows.ContainerFromIndex(2));
        var trace = Assert.Single(item.GetVisualDescendants().OfType<Expander>());
        TabTo(trace);
        var labels = item.GetVisualDescendants().OfType<TextBlock>().Where(label => label.IsEffectivelyVisible).ToArray();
        OperatorWorkflowUiTests.Inside(Assert.Single(labels, t => t.Text == "metric-614"), window);
        OperatorWorkflowUiTests.Inside(Assert.Single(labels, t => t.Text == "Fail"), window);
        Assert.False(trace.IsExpanded);
        Press(Key.Space, PhysicalKey.Space);
        Assert.True(trace.IsExpanded);
        var body = Assert.Single(trace.GetVisualDescendants().OfType<SelectableTextBlock>());
        await E2EHarness.WaitUntilAsync(() => body.IsEffectivelyVisible && body.Bounds.Height > 0, TimeSpan.FromSeconds(3));
        Settle();
        Assert.Contains("Metric metric-614", body.Text);
        Assert.Contains("RF / Receiver", body.Text);
        Assert.Contains(execution.ToString("D"), body.Text);
        Assert.DoesNotContain(other.ToString("D"), body.Text);

        // A body just below the viewport can need a further keyboard scroll.
        if (!InViewport(body))
        {
            Press(Key.Tab, PhysicalKey.Tab);
            if (!Within(trace)) Press(Key.Tab, PhysicalKey.Tab, RawInputModifiers.Shift);
        }
        for (var i = 0; i < 8 && !InViewport(body); i++) Press(Key.Down, PhysicalKey.ArrowDown);
        OperatorWorkflowUiTests.Inside(body, window);
        TabTo(search, backwards: true);
        Press(Key.A, PhysicalKey.A, RawInputModifiers.Control);
        window.KeyTextInput("metric-614");
        Settle();
        Assert.Equal(1, vm.EvaluatedPager.Page);
        Assert.Equal("metric-614", Assert.Single(vm.EvaluatedRows).Name);
        Assert.False(Pager("Last").IsEffectivelyVisible);
        Assert.Equal(original, File.ReadAllBytes(document));

        bool Within(Control target)
        {
            var focused = window.FocusManager!.GetFocusedElement() as Control;
            return ReferenceEquals(focused, target) || focused?.GetVisualAncestors().Contains(target) == true;
        }

        static bool InViewport(Control target)
        {
            return target.GetVisualAncestors().OfType<ScrollContentPresenter>().All(viewport =>
                target.TranslatePoint(default, viewport) is { } point &&
                new Rect(viewport.Bounds.Size).Inflate(1).Contains(new Rect(point, target.Bounds.Size)));
        }

        Button Pager(string name)
        {
            return Assert.Single(view.GetVisualDescendants().OfType<Button>(),
                button => AutomationProperties.GetName(button) == name + " page of evaluated results");
        }

        void TabTo(Control target, bool backwards = false)
        {
            for (var i = 0; i < 12 && !Within(target); i++)
                Press(Key.Tab, PhysicalKey.Tab, backwards ? RawInputModifiers.Shift : RawInputModifiers.None);
            Assert.True(Within(target), $"Could not reach {target.Name ?? target.GetType().Name} by keyboard");
            OperatorWorkflowUiTests.Inside(target, window);
        }

        void Press(Key key, PhysicalKey physical, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            window.KeyPress(key, modifiers, physical, null);
            window.KeyRelease(key, modifiers, physical, null);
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
