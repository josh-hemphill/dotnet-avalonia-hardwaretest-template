using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HardwareTest.Features.RunTest;
using HardwareTest.OpenTap.Host.Worker;
using HardwareTest.OpenTap.Plugins.Basic;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class TimedWaitWorkflowTests
{
    [AvaloniaFact]
    public async Task Operator_starts_and_skips_an_optional_wait_then_a_required_wait_finishes_by_itself()
    {
        var programs = Path.Combine(AppContext.BaseDirectory, "Programs");
        _ = Directory.CreateDirectory(programs);
        var path = Path.Combine(programs, "timed-wait.TapPlan");
        var sidecar = Path.ChangeExtension(path, ".program.json");
        var plan = new global::OpenTap.TestPlan();
        plan.ChildTestSteps.Add(new TimedWaitStep { Name = "Warm up", Message = "Let the oven reach temperature.", DurationSeconds = 95, Skip = WaitSkipPolicy.BeforeStartOrWhileWaiting });
        plan.ChildTestSteps.Add(new TimedWaitStep { Name = "Settle supply", Message = "The supply output is settling.", DurationSeconds = 5 });
        plan.ChildTestSteps.Add(new TimedWaitStep { Name = "Cool down", Message = string.Join(" ", Enumerable.Repeat("Let the unit cool before the next measurement.", 8)), DurationSeconds = 10, Pause = WaitPausePolicy.AfterWait });
        plan.ChildTestSteps.Add(new PublishBandScalarStep { Name = "Measure" });
        plan.Save(path);
        File.WriteAllText(sidecar, """{"displayName":"Timed wait (simulated)","requireSerial":true,"requireOperator":false}""");
        try
        {
            using var shown = E2EHarness.ShowMainWindow();
            var window = shown.Window;
            window.Width = 900; window.Height = 600;
            var run = await LoadAsync(shown.Main, "timed-wait");
            var running = System.Diagnostics.Stopwatch.StartNew();
            Press(window, Find(window, "Run"));

            await E2EHarness.WaitUntilAsync(() => run.Interaction.CanSkipWait && !run.Interaction.IsWaitRunning);
            await E2EHarness.PumpUiAsync();
            Capture(window, "wait-offered");
            await PressWhenReadyAsync(window, "Start wait");

            await E2EHarness.WaitUntilAsync(() => run.Interaction is { IsWaitRunning: true, ActionsReady: true, WaitPercent: > 0 }, failureMessage: "The countdown did not advance.");
            await E2EHarness.PumpUiAsync();
            Assert.Matches(@"^1:[0-3]\d remaining$", run.Interaction.WaitRemainingText);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), button => button.IsEffectivelyVisible
                && AutomationProperties.GetName(button) is "Start wait" or "Continue operator prompt");
            Assert.Equal("Running", run.HeroChipText);
            var skip = Find(window, "Skip wait");
            OperatorWorkflowUiTests.Inside(skip, window);
            Capture(window, "wait-running-skippable");
            // A scanner suffix must not discard the wait.
            Assert.True(skip.Focus());
            Key(window, Avalonia.Input.Key.Enter, PhysicalKey.Enter);
            await E2EHarness.PumpUiAsync();
            Assert.True(run.Interaction.IsWaitRunning);
            Press(window, skip);

            await E2EHarness.WaitUntilAsync(() => run.Interaction.IsWaitRunning && !run.Interaction.CanSkipWait);
            await E2EHarness.PumpUiAsync();
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), button => button.IsEffectivelyVisible
                && AutomationProperties.GetName(button) is "Start wait" or "Continue operator prompt" or "Skip wait");
            Capture(window, "wait-running-required");
            AssertStepVisible(window, "Settle supply");
            await E2EHarness.WaitUntilAsync(() => run.Interaction.CanPauseWait, failureMessage: "The required wait did not end by itself.");
            await E2EHarness.PumpUiAsync();
            Assert.Equal("Pause after wait", shown.Main.PauseResumeLabel);
            await PressWhenReadyAsync(window, "Pause after wait");
            await E2EHarness.PumpUiAsync();
            Assert.Equal("Don't pause", FocusedName(window));
            // The wait card and the transport bar offer the same way back.
            Assert.Equal(2, window.GetVisualDescendants().OfType<Button>().Count(button => button.IsEffectivelyVisible
                && AutomationProperties.GetName(button) == "Don't pause"));
            Capture(window, "wait-pause-requested");
            AssertStepVisible(window, "Cool down");
            await E2EHarness.WaitUntilAsync(() => !run.Interaction.IsAwaitingOperator, failureMessage: "The elapsed wait stayed open.");
            // The finished wait shows its own outcome while the pause holds the program.
            await E2EHarness.WaitUntilAsync(() => run.StepTree.FullHierarchy[2].ChipText == "Pass", failureMessage: "The held wait kept looking unfinished.");
            await Task.Delay(500);
            await E2EHarness.PumpUiAsync();
            Assert.True(run.IsRunning);
            Assert.Equal("Paused", run.HeroChipText);
            Assert.Equal(("Resume", "Paused"), (shown.Main.PauseResumeLabel, shown.Main.ControlStatus));
            Assert.Equal("Pending", run.StepTree.FullHierarchy[^1].ChipText);
            // Focus moves to the step name, which says "Paused" and has no action to trigger.
            Assert.Equal("Cool down", FocusedName(window));
            Capture(window, "wait-paused-after");
            await shown.Main.PauseResumeCommand.ExecuteAsync();

            await E2EHarness.WaitUntilAsync(() => !run.IsRunning && !string.IsNullOrWhiteSpace(run.LastRunId));
            await E2EHarness.PumpUiAsync();
            Capture(window, "wait-finished");
            Assert.Equal(["Skipped", "Pass", "Pass", "Pass"], run.StepTree.FullHierarchy.Select(node => node.ChipText));
            Assert.Equal(0, run.StepTree.SuitePendingCount);

            var saved = await E2EHarness.RequireApp().Services.GetRequiredService<Core.Runs.IRunStore>().LoadAsync(run.LastRunId!);
            var waits = saved!.Steps.OrderBy(step => step.StartedAt).Select(step => step.TimedWait).OfType<Core.Runs.TimedWaitResult>().ToArray();
            Assert.Equal([("Skipped", 95d), ("Completed", 5d), ("Completed", 10d)], waits.Select(wait => (wait.Outcome, wait.PlannedSeconds)));
            Assert.InRange(waits[0].WaitedSeconds, 0.9, 94);
            Assert.All(waits[1..], wait => Assert.InRange(wait.WaitedSeconds, wait.PlannedSeconds, running.Elapsed.TotalSeconds));

            // Stop during a countdown keeps its time so far, and the status line reports the result.
            var finished = run.LastRunId;
            await PressWhenReadyAsync(window, "Run");
            await PressWhenReadyAsync(window, "Start wait");
            await E2EHarness.WaitUntilAsync(() => run.Interaction is { IsWaitRunning: true, WaitPercent: > 0 }, failureMessage: "The countdown did not start again.");
            Press(window, window.GetVisualDescendants().OfType<Button>().First(button => button.IsEffectivelyVisible && AutomationProperties.GetName(button) == "Stop Run"));
            await E2EHarness.WaitUntilAsync(() => !run.IsRunning && run.LastRunId != finished);
            await E2EHarness.PumpUiAsync();
            Assert.StartsWith("Suite finished: Cancelled.", run.Status, StringComparison.Ordinal);
            saved = await E2EHarness.RequireApp().Services.GetRequiredService<Core.Runs.IRunStore>().LoadAsync(run.LastRunId!);
            var stopped = saved!.Steps.Single(step => step.StepType == "Warm up");
            Assert.Equal(("Cancelled", "Stopped", 95d), (stopped.Message, stopped.TimedWait!.Outcome, stopped.TimedWait.PlannedSeconds));
            Assert.InRange(stopped.TimedWait.WaitedSeconds, 0.9, 94);
        }
        finally
        {
            File.Delete(path);
            File.Delete(sidecar);
        }
    }

    [AvaloniaTheory]
    [InlineData(WaitPausePolicy.FreezeCountdown, "Pause countdown", "Resume countdown")]
    [InlineData(WaitPausePolicy.AfterWait, "Pause after wait", "Don't pause")]
    public async Task Double_click_pauses_once_and_the_keyboard_keeps_its_place(WaitPausePolicy policy, string pause, string resume)
    {
        var programs = Path.Combine(AppContext.BaseDirectory, "Programs");
        _ = Directory.CreateDirectory(programs);
        var program = $"timed-wait-{policy}".ToLowerInvariant();
        var path = Path.Combine(programs, program + ".TapPlan");
        var sidecar = Path.ChangeExtension(path, ".program.json");
        var plan = new global::OpenTap.TestPlan();
        plan.ChildTestSteps.Add(new PublishBandScalarStep { Name = "Before" });
        plan.ChildTestSteps.Add(new TimedWaitStep { Name = "Soak", Message = string.Join("\n", Enumerable.Repeat("The unit is soaking.", 12)), DurationSeconds = 600, Skip = WaitSkipPolicy.WhileWaiting, Pause = policy });
        plan.ChildTestSteps.Add(new PublishBandScalarStep { Name = "Measure" });
        plan.Save(path);
        File.WriteAllText(sidecar, $$"""{"displayName":"{{program}}","requireSerial":true,"requireOperator":false}""");
        try
        {
            using var shown = E2EHarness.ShowMainWindow();
            var window = shown.Window;
            (window.Width, window.Height) = (900, 600);
            var run = await LoadAsync(shown.Main, program);
            Press(window, Find(window, "Run"));
            await E2EHarness.WaitUntilAsync(() => run.Interaction is { IsWaitRunning: true, ActionsReady: true });
            var card = Find(window, pause);
            var transport = window.GetVisualDescendants().OfType<Button>().Single(button => button is { Name: "PauseButton" or "CompactPauseButton", IsEffectivelyVisible: true });
            foreach (var button in new[] { card, transport })
            {
                await ClickAsync(window, button, 2);
                await E2EHarness.WaitUntilAsync(() => run.Interaction.PauseWaitLabel == resume, failureMessage: $"A double-click on {button.Name} did not pause.");
                await Task.Delay(200);
                await E2EHarness.PumpUiAsync();
                Assert.Equal(resume, run.Interaction.PauseWaitLabel);
                AssertStepVisible(window, "Soak");
                await Task.Delay(600); // Longer than a double-click, so the next click counts by itself.
                await ClickAsync(window, button, 1);
                await E2EHarness.WaitUntilAsync(() => run.Interaction.PauseWaitLabel == pause, failureMessage: $"A later click on {button.Name} did not resume.");
                await Task.Delay(600);
            }

            // The whole message can cover the list. Asking for the step brings it back.
            await ClickAsync(window, Find(window, "Read all"), 2);
            Assert.True(run.Interaction.IsMessageExpanded);
            Assert.False(IsStepVisible(window, "Soak"));
            Press(window, Find(window, "Show this step"));
            await E2EHarness.PumpUiAsync();
            Assert.False(run.Interaction.IsMessageExpanded);
            AssertStepVisible(window, "Soak");

            // A bound command would disable the button while it runs, and focus could be lost with it.
            Assert.Null(card.Command);
            for (var press = 0; press < 6; press++)
            {
                Press(window, card);
                await E2EHarness.PumpUiAsync();
                Assert.Equal(press % 2 == 0 ? resume : pause, run.Interaction.PauseWaitLabel);
                Assert.Same(card, window.FocusManager?.GetFocusedElement());
            }

            await shown.Main.SafetyStopCommand.ExecuteAsync();
            await E2EHarness.WaitUntilAsync(() => !run.IsRunning);
        }
        finally
        {
            File.Delete(path);
            File.Delete(sidecar);
        }
    }

    private static async Task ClickAsync(Window window, Button button, int count)
    {
        var point = await ReachAsync(window, button);
        for (var click = 1; click <= count; click++) ClickAt(window, point, click);
        await E2EHarness.PumpUiAsync();
    }

    private static Button? ButtonAt(Window window, Point point)
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1); // Hit testing follows the rendered frame.
        return (window.InputHitTest(point) as Visual)?.GetSelfAndVisualAncestors().OfType<Button>().FirstOrDefault();
    }

    /// The center of the button, once the layout has settled and a press there reaches it.
    private static async Task<Point> ReachAsync(Window window, Button button)
    {
        Point point = default;
        await E2EHarness.WaitUntilAsync(() =>
        {
            point = button.TranslatePoint(new(button.Bounds.Width / 2, button.Bounds.Height / 2), window) ?? default;
            return button.IsEffectivelyEnabled && ButtonAt(window, point) == button;
        }, failureMessage: $"A press does not reach {button.Name}.");
        return point;
    }

    /// Clicks the button that is at the point now. The caller says which click of a series it is,
    /// so the result does not depend on how fast the computer is.
    private static void ClickAt(Window window, Point point, int clickCount)
    {
        var button = Assert.IsAssignableFrom<Button>(ButtonAt(window, point));
        using var pointer = new Pointer(1, PointerType.Mouse, true);
        button.RaiseEvent(new PointerPressedEventArgs(button, pointer, window, point, 1,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, clickCount));
        button.RaiseEvent(new PointerReleasedEventArgs(button, pointer, window, point, 2,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
        Dispatcher.UIThread.RunJobs();
    }

    private static bool IsStepVisible(Window window, string name)
        => window.GetVisualDescendants().OfType<ListBoxItem>().Any(item => item.IsEffectivelyVisible && item.DataContext is StepListItemViewModel step && step.DisplayName == name
            && item.GetVisualAncestors().OfType<ScrollViewer>().First() is { } list && item.TranslatePoint(default, list) is { } top
            && top.Y >= 0 && top.Y + item.Bounds.Height <= list.Viewport.Height + 1);

    /// A small window must still show which step is waiting, whatever the card's message needs.
    private static void AssertStepVisible(Window window, string name)
    {
        var row = window.GetVisualDescendants().OfType<ListBoxItem>().Single(item => item.IsEffectivelyVisible && item.DataContext is StepListItemViewModel step && step.DisplayName == name);
        OperatorWorkflowUiTests.Inside(row, window);
    }

    [AvaloniaTheory]
    [InlineData(900, 600, true, true)]
    [InlineData(900, 600, false, false)]
    [InlineData(1280, 800, true, false)]
    public async Task Small_window_shows_that_a_message_goes_on_and_lets_the_keyboard_read_it(int width, int height, bool isLong, bool cut)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        (window.Width, window.Height) = (width, height);
        shown.Main.NavigateToPageId("RunTest");
        var card = shown.Main.RunTest.Interaction;
        card.IsAwaitingOperator = true;
        // The empty line does not take one of the two lines that a small window shows.
        var message = isLong ? "The unit is soaking.\n\nKeep the chamber door closed.\n\nTell the shift lead if the alarm sounds.\nDo not touch the leads." : "The unit is soaking.";
        var wait = OperatorInteractionRequest.ForWait(message, "Soak", 600, canSkip: true, running: true);
        card.Apply(wait, null);
        card.RequestAttention();
        await E2EHarness.PumpUiAsync();
        var scroller = window.GetVisualDescendants().OfType<ScrollViewer>().Single(item => item.Name == "PromptBodyScroller");
        var read = window.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().Single(item => item.Name == "ReadMessageButton");
        Assert.Equal(cut, read.IsEffectivelyVisible);
        var text = window.GetVisualDescendants().OfType<TextBlock>().Single(item => item.Name == "PromptMessage");
        Assert.Equal((cut ? message.Replace("\n\n", "\n", StringComparison.Ordinal) : message, message), (text.Text, AutomationProperties.GetName(text)));
        if (!cut) return;

        // Only whole lines show: two, or one when the text is large.
        foreach (var (size, lines) in new[] { (20, 1), (16, 2), (14, 2) })
        {
            window.FontSize = size;
            await E2EHarness.PumpUiAsync();
            Assert.Equal(scroller.Viewport.Height, text.TextLayout.TextLines.Take(lines).Sum(line => line.Height));
        }

        Capture(window, "wait-message-cut");
        Assert.Equal("PromptTitle", (window.FocusManager?.GetFocusedElement() as Control)?.Name);
        Key(window, Avalonia.Input.Key.PageDown, PhysicalKey.PageDown);
        await E2EHarness.PumpUiAsync();
        var place = scroller.Offset.Y;
        Assert.True(place > 0);

        // A tick keeps the reader's place. Another request with a message of the same length starts at its first line.
        card.Apply(wait with { Readout = new("Time remaining", "s", 599), ReadoutSequence = 1 }, null);
        await E2EHarness.PumpUiAsync();
        Assert.Equal(place, scroller.Offset.Y);
        card.Apply(OperatorInteractionRequest.ForWait(message, "Cool", 600, canSkip: true, running: true), null);
        await E2EHarness.PumpUiAsync();
        Assert.Equal(0, scroller.Offset.Y);

        Assert.True(read.Focus());
        Key(window, Avalonia.Input.Key.Space, PhysicalKey.Space);
        await E2EHarness.PumpUiAsync();
        Assert.True(scroller.Extent.Height <= scroller.Viewport.Height + 1);
        Assert.Equal(message, text.Text);
        Assert.True(read.IsEffectivelyVisible);
        OperatorWorkflowUiTests.Inside(Find(window, "Skip wait"), window);
        Capture(window, "wait-message-expanded");

        // The next card starts short again.
        card.Apply(OperatorInteractionRequest.ForWait("The unit is soaking.", "Soak", 600, canSkip: true, running: true), null);
        await E2EHarness.PumpUiAsync();
        Assert.False(card.IsMessageExpanded);
        Assert.False(read.IsEffectivelyVisible);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task List_keeps_the_selected_step_in_view_unless_it_was_scrolled_away(bool inView)
    {
        var programs = Path.Combine(AppContext.BaseDirectory, "Programs");
        _ = Directory.CreateDirectory(programs);
        var program = $"timed-wait-list-{inView}".ToLowerInvariant();
        var path = Path.Combine(programs, program + ".TapPlan");
        var plan = new global::OpenTap.TestPlan();
        for (var step = 1; step <= 12; step++) plan.ChildTestSteps.Add(new TimedWaitStep { Name = $"Wait {step}" });
        plan.ChildTestSteps.Add(new PublishBandScalarStep { Name = "Measure" });
        plan.Save(path);
        try
        {
            using var shown = E2EHarness.ShowMainWindow();
            var window = shown.Window;
            (window.Width, window.Height) = (900, 600);
            var run = await LoadAsync(shown.Main, program);
            var list = window.GetVisualDescendants().OfType<ListBox>().Single(item => item.Name == "StepList");
            // The list has scrolled to the step before the card opens.
            run.StepTree.SelectedStepListItem = run.StepTree.StepListItems.Single(item => item.DisplayName == "Wait 4");
            await E2EHarness.PumpUiAsync();
            if (!inView) list.ScrollIntoView(run.StepTree.StepListItems[^1]);
            await E2EHarness.PumpUiAsync();
            AssertStepVisible(window, inView ? "Wait 4" : "Measure");
            var offset = list.Scroll!.Offset;

            run.Interaction.IsAwaitingOperator = true;
            run.Interaction.Apply(OperatorInteractionRequest.ForWait("The unit is soaking.", "Wait 4", 600, canSkip: true, running: true), null);
            await E2EHarness.PumpUiAsync();
            if (inView) AssertStepVisible(window, "Wait 4");
            else Assert.Equal(offset, list.Scroll.Offset);

            // A finished step above gains a second line.
            run.StepTree.FullHierarchy[0].KeyValue = "Waited 30 of 30 s";
            run.StepTree.FullHierarchy[1].KeyValue = "Waited 30 of 30 s";
            await E2EHarness.PumpUiAsync();
            if (inView) AssertStepVisible(window, "Wait 4");
            else Assert.Equal(offset, list.Scroll.Offset);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaTheory]
    [InlineData(900, 600)]
    [InlineData(1280, 800)]
    public async Task Double_click_on_a_wait_action_never_answers_the_next_card(int width, int height)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        (window.Width, window.Height) = (width, height);
        shown.Main.NavigateToPageId("RunTest");
        var card = shown.Main.RunTest.Interaction;
        TaskCompletionSource? settle = null;
        card.SettleDelay = _ => (settle = new()).Task;
        card.IsAwaitingOperator = true;
        var offer = OperatorInteractionRequest.ForWait("Let the oven reach temperature.", "Warm up", 95, canSkip: true, running: false);
        card.Apply(offer, null);
        await E2EHarness.PumpUiAsync();
        Assert.False(Find(window, "Start wait").IsEffectivelyEnabled);
        settle!.SetResult();
        await E2EHarness.WaitUntilAsync(() => card.ActionsReady);
        await E2EHarness.PumpUiAsync();
        Assert.True(Find(window, "Start wait").IsEffectivelyEnabled);

        // The answer to the first click swaps the card under the pointer before the second one lands.
        var start = Find(window, "Start wait");
        var point = start.TranslatePoint(new(start.Bounds.Width / 2, start.Bounds.Height / 2), window)!.Value;
        card.Apply(OperatorInteractionRequest.ForWait("Let the oven reach temperature.", "Warm up", 95, canSkip: true, running: true), null);
        await E2EHarness.PumpUiAsync();
        var hit = (window.InputHitTest(point) as Visual)?.GetSelfAndVisualAncestors().OfType<Button>().FirstOrDefault();
        Assert.True(hit is null || !hit.IsEffectivelyEnabled, "A second click would reach an active button.");
        Assert.False(Find(window, "Skip wait").IsEffectivelyEnabled);
        settle!.SetResult();
        await E2EHarness.WaitUntilAsync(() => card.ActionsReady);
        await E2EHarness.PumpUiAsync();
        Assert.True(Find(window, "Skip wait").IsEffectivelyEnabled);
        card.Clear();
        card.IsAwaitingOperator = false;
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prompt_right_after_a_wait_takes_the_keyboard_while_its_buttons_are_off(bool settled)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        shown.Main.NavigateToPageId("RunTest");
        var card = shown.Main.RunTest.Interaction;
        card.SettleDelay = _ => Task.CompletedTask;
        card.IsAwaitingOperator = true;
        card.Apply(OperatorInteractionRequest.ForWait("Soaking.", "Soak", 5, canSkip: true, running: true), null);
        await E2EHarness.PumpUiAsync();
        // The focused button goes away with its card.
        Assert.True(Find(window, "Skip wait").Focus());
        var settle = new TaskCompletionSource();
        if (!settled) card.SettleDelay = _ => settle.Task;
        card.Apply(new OperatorInteractionRequest { Id = "cover", Title = "Cover", Message = "Remove the cover." }, null);
        await E2EHarness.PumpUiAsync();
        Assert.Equal(settled, card.ActionsReady);
        var focused = window.FocusManager?.GetFocusedElement() as Control;
        Assert.Equal(settled ? "ContinueButton" : "PromptTitle", focused?.Name);
        // It takes the place of Skip wait and stops the run.
        var cancel = Find(window, "Cancel prompt");
        Assert.Equal(settled, cancel.IsEffectivelyEnabled);
        settle.SetResult();
        await E2EHarness.WaitUntilAsync(() => card.ActionsReady);
        Assert.True(cancel.IsEffectivelyEnabled);
        card.Clear();
        card.IsAwaitingOperator = false;
    }

    [AvaloniaFact]
    public async Task Countdown_leaves_the_keyboard_with_the_control_in_use()
    {
        var programs = Path.Combine(AppContext.BaseDirectory, "Programs");
        _ = Directory.CreateDirectory(programs);
        var path = Path.Combine(programs, "timed-wait-keyboard.TapPlan");
        var plan = new global::OpenTap.TestPlan();
        plan.ChildTestSteps.Add(new PublishBandScalarStep { Name = "Measure" });
        plan.Save(path);
        try
        {
            using var shown = E2EHarness.ShowMainWindow();
            var window = shown.Window;
            (window.Width, window.Height) = (1280, 800);
            var card = (await LoadAsync(shown.Main, "timed-wait-keyboard")).Interaction;
            card.SettleDelay = _ => Task.CompletedTask;
            await E2EHarness.PumpUiAsync();
            string? Focused()
            {
                return (window.FocusManager?.GetFocusedElement() as Control)?.Name;
            }

            async Task OpenAsync(bool running)
            {
                card.IsAwaitingOperator = true;
                card.Apply(OperatorInteractionRequest.ForWait("Soaking.", "Soak", 90, canSkip: true, running), null);
                await E2EHarness.PumpUiAsync();
            }

            async Task CloseAsync()
            {
                card.Clear();
                card.IsAwaitingOperator = false;
                await E2EHarness.PumpUiAsync();
            }

            var search = window.GetVisualDescendants().OfType<TextBox>().Single(box => box is { Name: "StepSearchBox", IsEffectivelyVisible: true });
            Assert.True(search.Focus());
            await OpenAsync(running: true);
            Assert.Equal("StepSearchBox", Focused());
            // "View wait" asks for the card.
            card.RequestAttention();
            await E2EHarness.PumpUiAsync();
            Assert.Equal("PromptTitle", Focused());

            // The step name keeps the place between two waits, so the next countdown takes it from there.
            await CloseAsync();
            Assert.Equal("HeroStepNameText", Focused());
            await OpenAsync(running: true);
            Assert.Equal("PromptTitle", Focused());
            await CloseAsync();

            // In a small window the card hides the filters, so a focused one cannot keep the keyboard.
            (window.Width, window.Height) = (900, 600);
            await E2EHarness.PumpUiAsync();
            var filter = window.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().Single(chip => chip is { Content: "All", IsEffectivelyVisible: true });
            Assert.True(filter.Focus());
            await OpenAsync(running: true);
            Assert.False(filter.IsEffectivelyVisible);
            Assert.Equal("PromptTitle", Focused());
            await CloseAsync();
            (window.Width, window.Height) = (1280, 800);
            await E2EHarness.PumpUiAsync();

            // An offer needs an answer, like any prompt.
            Assert.True(search.Focus());
            await OpenAsync(running: false);
            Assert.Equal("PromptTitle", Focused());
            await CloseAsync();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaTheory]
    [InlineData(WaitPausePolicy.Never)]
    [InlineData(WaitPausePolicy.FreezeCountdown)]
    public async Task Unconfirmed_skip_gives_the_keyboard_back_to_the_card(WaitPausePolicy pause)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        shown.Main.NavigateToPageId("RunTest");
        var card = shown.Main.RunTest.Interaction;
        card.SettleDelay = _ => Task.CompletedTask;
        card.IsAwaitingOperator = true;
        card.Apply(OperatorInteractionRequest.ForWait("Soaking.", "Soak", 90, canSkip: true, running: true, pause), null);
        await E2EHarness.PumpUiAsync();
        var skip = Find(window, "Skip wait");
        Assert.True(skip.Focus());
        // As its command does while the answer is on its way.
        skip.IsEnabled = false;
        await E2EHarness.PumpUiAsync();
        Assert.Null(window.FocusManager?.GetFocusedElement());
        card.InteractionValidationError = "Skip wait was not confirmed. Select it again to retry.";
        await E2EHarness.PumpUiAsync();
        Assert.Equal("PromptTitle", (window.FocusManager?.GetFocusedElement() as Control)?.Name);
        card.Clear();
        card.IsAwaitingOperator = false;
    }

    [AvaloniaFact]
    public async Task Double_click_on_Start_does_not_skip_a_wait_that_is_shorter_than_the_click()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        (window.Width, window.Height) = (900, 600);
        shown.Main.NavigateToPageId("RunTest");
        var card = shown.Main.RunTest.Interaction;
        card.SettleDelay = _ => Task.CompletedTask;
        card.IsAwaitingOperator = true;
        card.Apply(OperatorInteractionRequest.ForWait("Let it settle.", "Settle", 0.5, canSkip: true, running: false), null);
        await E2EHarness.PumpUiAsync();
        var skips = 0;
        var startButton = Find(window, "Start wait");
        startButton.Command = null; // No program runs here that could answer. The test swaps the card itself.
        startButton.Click += (_, _) => skips = -100;
        window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "SkipWaitButton").Click += (_, _) => skips++;
        var point = await ReachAsync(window, startButton);
        ClickAt(window, point, 1);
        Assert.Equal(-100, skips);
        // The running card is already active when the second press lands on it, and Skip wait is where Start wait was.
        card.Apply(OperatorInteractionRequest.ForWait("Let it settle.", "Settle", 0.4, canSkip: true, running: true), null);
        await E2EHarness.WaitUntilAsync(() => ButtonAt(window, point) is { Name: "SkipWaitButton", IsEffectivelyEnabled: true },
            failureMessage: "Skip wait did not take the place of Start wait.");
        skips = 0;
        ClickAt(window, point, 2);
        Assert.Equal(0, skips);
        ClickAt(window, point, 1);
        Assert.Equal(1, skips);
        card.Clear();
        card.IsAwaitingOperator = false;
    }

    [AvaloniaFact]
    public async Task Double_click_on_Continue_does_not_answer_the_prompt_that_comes_back()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        (window.Width, window.Height) = (900, 600);
        shown.Main.NavigateToPageId("RunTest");
        var card = shown.Main.RunTest.Interaction;
        card.SettleDelay = _ => Task.CompletedTask;
        card.IsAwaitingOperator = true;
        OperatorInteractionRequest valve = OperatorInteractionRequest.ConfirmOnly("Open the valve.") with { Severity = OperatorPromptSeverity.Safety },
            door = OperatorInteractionRequest.ConfirmOnly("Close the door.") with { Severity = OperatorPromptSeverity.Safety };
        card.Apply(valve, null);
        await E2EHarness.PumpUiAsync();
        var answers = 0;
        var confirm = window.GetVisualDescendants().OfType<Button>().Single(button => button is { Name: "ContinueButton", IsEffectivelyVisible: true });
        confirm.Command = null; // No program runs here that could answer. The test swaps the card itself.
        confirm.Click += (_, _) => answers++;
        card.Apply(door, null);
        await E2EHarness.PumpUiAsync();
        Capture(window, "parallel-newest-prompt-900");
        var point = await ReachAsync(window, confirm);
        ClickAt(window, point, 1);
        Assert.Equal(1, answers);
        card.Submit(door.Id);
        card.Apply(valve, null);
        Assert.Equal(point, await ReachAsync(window, confirm));
        ClickAt(window, point, 2);
        Assert.Equal(1, answers);
        Capture(window, "parallel-covered-prompt-returns-900");
        ClickAt(window, point, 1);
        Assert.Equal(2, answers);
        card.Clear();
        card.IsAwaitingOperator = false;
    }

    [AvaloniaTheory]
    [InlineData(900, 600)]
    [InlineData(1280, 800)]
    public async Task Very_long_step_name_leaves_the_message_and_actions_in_view(int width, int height)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        (window.Width, window.Height) = (width, height);
        shown.Main.NavigateToPageId("RunTest");
        var card = shown.Main.RunTest.Interaction;
        card.IsAwaitingOperator = true;
        var name = string.Join(" ", Enumerable.Repeat("Thermal soak", 75));
        card.Apply(OperatorInteractionRequest.ForWait("Keep the door closed.", name, 600, canSkip: true, running: true, WaitPausePolicy.FreezeCountdown), null);
        await E2EHarness.PumpUiAsync();
        var host = window.GetVisualDescendants().OfType<InteractionHostView>().Single(view => view.IsEffectivelyVisible);
        var border = host.FindControl<Border>("PromptCard")!;
        foreach (var part in new[] { "PromptTitle", "PromptMessage", "WaitRemaining", "WaitNote", "SkipWaitButton", "PauseWaitButton" })
        {
            var control = host.FindControl<Control>(part)!;
            Assert.True(control.IsEffectivelyVisible, part);
            var top = control.TranslatePoint(default, border)!.Value.Y;
            Assert.InRange(top, 0, border.Bounds.Height);
            Assert.InRange(top + control.Bounds.Height, 0, border.Bounds.Height);
        }

        // Nothing is lost: the tip and the screen reader give the whole name.
        var title = host.FindControl<TextBlock>("PromptTitle")!;
        Assert.InRange(title.Bounds.Height, 20, 50);
        Assert.Equal(name, title.Text);
        Assert.Equal(name, ToolTip.GetTip(title));
        Capture(window, $"wait-long-name-{width}");
        card.Clear();
        card.IsAwaitingOperator = false;
    }

    [AvaloniaFact]
    public async Task Tab_goes_through_the_wait_card_from_top_to_bottom()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        (window.Width, window.Height) = (900, 600);
        shown.Main.NavigateToPageId("RunTest");
        var card = shown.Main.RunTest.Interaction;
        card.SettleDelay = _ => Task.CompletedTask;
        card.IsAwaitingOperator = true;
        var message = string.Join("\n", Enumerable.Range(1, 6).Select(line => $"Line {line}: keep the door closed."));
        card.Apply(OperatorInteractionRequest.ForWait(message, "Soak", 600, canSkip: true, running: true, WaitPausePolicy.FreezeCountdown), null);
        card.RequestAttention();
        await E2EHarness.PumpUiAsync();
        string? Focused()
        {
            return (window.FocusManager?.GetFocusedElement() as Control)?.Name;
        }

        Assert.Equal("PromptTitle", Focused());
        var seen = new List<string?>();
        for (var press = 0; press < 4; press++)
        {
            Key(window, Avalonia.Input.Key.Tab, PhysicalKey.Tab);
            seen.Add(Focused());
        }

        Assert.Equal(["ReadMessageButton", "ShowThisStepButton", "PauseWaitButton", "SkipWaitButton"], seen);
        card.Clear();
        card.IsAwaitingOperator = false;
    }

    [AvaloniaTheory]
    [InlineData(900, 600)]
    [InlineData(1280, 800)]
    public async Task Paused_reading_shows_how_to_resume(int width, int height)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var worker = E2EHarness.RequireApp().Services.GetRequiredService<OpenTapWorkerClient>();
        var window = shown.Window;
        (window.Width, window.Height) = (width, height);
        shown.Main.NavigateToPageId("RunTest");
        var card = shown.Main.RunTest.Interaction;
        using var cancellation = new CancellationTokenSource();
        shown.Main.RunControl.AttachRun(cancellation);
        shown.Main.RunControl.Pause();
        var request = OperatorInteractionRequest.ConfirmOnly("Adjust the fixture to 1.000 V.") with
        {
            Readout = new("Alignment", "V", 1) { Target = 1, LimitLow = 0.995, LimitHigh = 1.005, Format = "F3", RequireInRange = true },
        };
        worker.ApplyFromProgress(new() { Message = request.Message, AwaitingOperator = true, OperatorPromptMessage = request.Message, InteractionRequest = request });
        shown.Main.RunTest.RevealWaitingOperatorRequest();
        await E2EHarness.WaitUntilAsync(() => card.ActionsReady, TimeSpan.FromSeconds(10), "The paused reading never reached the card.");
        await E2EHarness.PumpUiAsync();
        var host = window.GetVisualDescendants().OfType<InteractionHostView>().Single(view => view.IsEffectivelyVisible);
        var border = host.FindControl<Border>("PromptCard")!;
        Button resume = host.FindControl<Button>("PauseWaitButton")!, confirm = host.FindControl<Button>("ContinueButton")!;
        foreach (var control in new Control[] { host.FindControl<TextBlock>("ReadoutNote")!, resume, confirm })
        {
            Assert.True(control.IsEffectivelyVisible, control.Name);
            Assert.InRange(control.TranslatePoint(default, border)!.Value.Y, 0, border.Bounds.Height - control.Bounds.Height);
        }

        Assert.Equal((true, false), (resume.IsEffectivelyEnabled, confirm.IsEffectivelyEnabled));
        Assert.Equal("Resume", AutomationProperties.GetName(resume));
        Capture(window, $"reading-paused-{width}");
        await ClickAsync(window, resume, 1);
        await E2EHarness.PumpUiAsync();
        Assert.False(shown.Main.RunControl.IsPaused);
        Assert.Equal(request.Id, worker.PendingInteraction?.Id);
        Assert.Equal("PromptTitle", (window.FocusManager?.GetFocusedElement() as Control)?.Name); // The used button is gone.
        Assert.False(resume.IsVisible || host.FindControl<TextBlock>("ReadoutNote")!.IsVisible);
        Assert.False(confirm.IsEffectivelyEnabled); // It still needs a reading from after the pause.
        card.Clear();
        card.IsAwaitingOperator = false;
        shown.Main.RunControl.DetachRun();
    }

    [AvaloniaTheory]
    [InlineData(900, 600)]
    [InlineData(1280, 800)]
    public async Task Long_message_leaves_the_countdown_and_actions_in_view(int width, int height)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        (window.Width, window.Height) = (width, height);
        shown.Main.NavigateToPageId("RunTest");
        var card = shown.Main.RunTest.Interaction;
        card.IsAwaitingOperator = true;
        card.Apply(OperatorInteractionRequest.ForWait(string.Join("\n", Enumerable.Range(1, 12).Select(line => $"Line {line}: check that the chamber door stays closed and the fan keeps running.")),
            "Soak at 85 °C", 600, canSkip: true, running: true, WaitPausePolicy.FreezeCountdown), null);
        await E2EHarness.WaitUntilAsync(() => card.ActionsReady);
        await E2EHarness.PumpUiAsync();
        var host = window.GetVisualDescendants().OfType<InteractionHostView>().Single(view => view.IsEffectivelyVisible);
        var border = host.FindControl<Border>("PromptCard")!;
        foreach (var name in new[] { "WaitRemaining", "WaitNote", "SkipWaitButton", "PauseWaitButton", "PromptMessage" })
        {
            var control = host.FindControl<Control>(name)!;
            Assert.True(control.IsEffectivelyVisible, name);
            var top = control.TranslatePoint(default, border)!.Value.Y;
            Assert.InRange(top, 0, border.Bounds.Height);
            if (name != "PromptMessage") Assert.InRange(top + control.Bounds.Height, 0, border.Bounds.Height);
        }

        var body = host.FindControl<ScrollViewer>("PromptBodyScroller")!;
        Assert.True(body.Viewport.Height >= 32, $"Only {body.Viewport.Height} px of the message is visible.");
        Assert.True(body.Extent.Height > body.Viewport.Height);
        // A live countdown would be read out every second.
        Assert.Equal(AutomationLiveSetting.Off, AutomationProperties.GetLiveSetting(border));
        Assert.Equal(AutomationLiveSetting.Off, AutomationProperties.GetLiveSetting(host.FindControl<Control>("WaitRemaining")!));
        Assert.Equal(AutomationLiveSetting.Assertive, AutomationProperties.GetLiveSetting(host.FindControl<Control>("PromptTitle")!));
        Capture(window, $"wait-long-message-{width}");
        card.Clear();
        card.IsAwaitingOperator = false;
    }

    private static async Task<RunTestViewModel> LoadAsync(Features.MainWindowViewModel main, string program)
    {
        main.NavigateToPageId("RunTest");
        var run = E2EHarness.RunTestVm(main);
        await run.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
        run.ProgramSelection.SelectedProgram = run.ProgramSelection.Programs.Single(item => item.Id == program);
        await E2EHarness.WaitUntilAsync(() => run.StepTree.FullHierarchy.Any(node => node.Name == "Measure"), failureMessage: run.Status);
        run.SessionPanel.DutSerialInput = "WAIT-001";
        run.SessionPanel.OperatorInput = "Wait QA";
        await run.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
        await E2EHarness.WaitUntilAsync(() => run.CanStartRun, TimeSpan.FromSeconds(10), $"Run stayed blocked: {run.Status}");
        await E2EHarness.PumpUiAsync();
        return run;
    }

    /// The card can take a moment to appear, and its actions stay off for a moment after it changes.
    private static async Task PressWhenReadyAsync(Window window, string name)
    {
        await E2EHarness.WaitUntilAsync(() => TryFind(window, name)?.IsEffectivelyEnabled == true, failureMessage: $"{name} did not appear or stayed off.");
        Press(window, Find(window, name));
    }

    private static string? FocusedName(Window window)
        => window.FocusManager?.GetFocusedElement() is Control focused ? AutomationProperties.GetName(focused) : null;

    /// The transport bar can offer an action of the card under the same name. The card's own button is meant then.
    private static Button Find(Window window, string name)
        => TryFind(window, name) ?? throw new InvalidOperationException($"There is no visible button '{name}'.");

    private static Button? TryFind(Window window, string name)
    {
        var buttons = window.GetVisualDescendants().OfType<Button>()
            .Where(button => button.IsEffectivelyVisible && AutomationProperties.GetName(button) == name).ToArray();
        return buttons.Length == 1 ? buttons[0] : buttons.SingleOrDefault(button => button.FindAncestorOfType<InteractionHostView>() is not null);
    }

    private static void Press(Window window, Button button)
    {
        Dispatcher.UIThread.RunJobs();
        Assert.True(button.IsEffectivelyEnabled);
        Assert.True(button.Focus());
        Key(window, Avalonia.Input.Key.Space, PhysicalKey.Space);
    }

    private static void Key(Window window, Key key, PhysicalKey physical)
    {
        window.KeyPress(key, RawInputModifiers.None, physical, null);
        window.KeyRelease(key, RawInputModifiers.None, physical, null);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaTheory]
    [InlineData(900, 600)]
    [InlineData(1280, 800)]
    public async Task Prompt_over_a_frozen_countdown_says_that_the_answer_resumes_it(int width, int height)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var worker = E2EHarness.RequireApp().Services.GetRequiredService<OpenTapWorkerClient>();
        var window = shown.Window;
        (window.Width, window.Height) = (width, height);
        shown.Main.NavigateToPageId("RunTest");
        var card = shown.Main.RunTest.Interaction;
        card.SettleDelay = _ => Task.CompletedTask;
        using var cancellation = new CancellationTokenSource();
        shown.Main.RunControl.AttachRun(cancellation);
        shown.Main.RunControl.Pause();
        var soak = OperatorInteractionRequest.ForWait("Let the unit warm up.", "Soak", 600, canSkip: false, running: true, WaitPausePolicy.FreezeCountdown) with { ProducerStepId = Guid.NewGuid() };
        var door = OperatorInteractionRequest.ConfirmOnly("Close the door.");
        foreach (var request in new[] { soak, door })
        {
            worker.ApplyFromProgress(new() { Message = request.Message, AwaitingOperator = true, OperatorPromptMessage = request.Message, InteractionRequest = request });
            shown.Main.RunTest.RevealWaitingOperatorRequest();
            await E2EHarness.WaitUntilAsync(() => card.OperatorPromptMessage == request.Message, TimeSpan.FromSeconds(10), "The request never reached the card.");
        }

        await E2EHarness.PumpUiAsync();
        var host = window.GetVisualDescendants().OfType<InteractionHostView>().Single(view => view.IsEffectivelyVisible);
        var border = host.FindControl<Border>("PromptCard")!;
        var note = host.FindControl<TextBlock>("PauseNote")!;
        Assert.Equal("A countdown is paused. Your answer also resumes it.", note.Text);
        foreach (var control in new Control[] { note, host.FindControl<Button>("ContinueButton")! })
        {
            Assert.True(control.IsEffectivelyVisible, control.Name);
            Assert.InRange(control.TranslatePoint(default, border)!.Value.Y, 0, border.Bounds.Height - control.Bounds.Height);
        }

        Capture(window, $"prompt-over-paused-countdown-{width}");
        card.Clear();
        card.IsAwaitingOperator = false;
        shown.Main.RunControl.DetachRun();
    }

    private static void Capture(Window window, string name)
    {
        var directory = Environment.GetEnvironmentVariable("HARDWARETEST_UI_EVIDENCE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(directory)) return;
        _ = Directory.CreateDirectory(directory);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(3);
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame.Save(Path.Combine(directory, name + ".png"), PngBitmapEncoderOptions.Default);
    }
}
