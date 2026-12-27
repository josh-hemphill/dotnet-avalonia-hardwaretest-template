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
        plan.ChildTestSteps.Add(new TimedWaitStep { Name = "Settle supply", Message = "The supply output is settling.", DurationSeconds = 3 });
        plan.ChildTestSteps.Add(new TimedWaitStep { Name = "Cool down", Message = "Let the unit cool before the next measurement.", DurationSeconds = 5, Pause = WaitPausePolicy.AfterWait });
        plan.ChildTestSteps.Add(new PublishBandScalarStep { Name = "Measure" });
        plan.Save(path);
        File.WriteAllText(sidecar, """{"displayName":"Timed wait (simulated)","requireSerial":true,"requireOperator":false}""");
        try
        {
            using var shown = E2EHarness.ShowMainWindow();
            var window = shown.Window;
            window.Width = 900; window.Height = 600;
            shown.Main.NavigateToPageId("RunTest");
            var run = E2EHarness.RunTestVm(shown.Main);
            await run.ProgramSelection.RefreshProgramsCommand.ExecuteAsync();
            run.ProgramSelection.SelectedProgram = run.ProgramSelection.Programs.Single(item => item.Id == "timed-wait");
            await E2EHarness.WaitUntilAsync(() => run.StepTree.FullHierarchy.Any(node => node.Name == "Settle supply"), failureMessage: run.Status);
            run.SessionPanel.DutSerialInput = "WAIT-001";
            run.SessionPanel.OperatorInput = "Wait QA";
            await run.SessionPanel.ConfirmSessionCommand.ExecuteAsync();
            await E2EHarness.WaitUntilAsync(() => run.CanStartRun, TimeSpan.FromSeconds(10), $"Run stayed blocked: {run.Status}");
            await E2EHarness.PumpUiAsync();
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
            await E2EHarness.WaitUntilAsync(() => run.Interaction.CanPauseWait, failureMessage: "The required wait did not end by itself.");
            await E2EHarness.PumpUiAsync();
            Assert.Equal("Pause", shown.Main.PauseResumeLabel);
            await PressWhenReadyAsync(window, "Pause after wait");
            await E2EHarness.PumpUiAsync();
            Assert.Equal("Don't pause", FocusedName(window));
            // The wait card and the transport bar offer the same way back.
            Assert.Equal(2, window.GetVisualDescendants().OfType<Button>().Count(button => button.IsEffectivelyVisible
                && AutomationProperties.GetName(button) == "Don't pause"));
            Capture(window, "wait-pause-requested");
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
            Assert.Equal([("Skipped", 95d), ("Completed", 3d), ("Completed", 5d)], waits.Select(wait => (wait.Outcome, wait.PlannedSeconds)));
            Assert.InRange(waits[0].WaitedSeconds, 0.9, 94);
            Assert.All(waits[1..], wait => Assert.InRange(wait.WaitedSeconds, wait.PlannedSeconds, wait.PlannedSeconds + 2));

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
    [InlineData(900, 600)]
    [InlineData(1280, 800)]
    public async Task Double_click_on_a_wait_action_never_answers_the_next_card(int width, int height)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        (window.Width, window.Height) = (width, height);
        shown.Main.NavigateToPageId("RunTest");
        var card = shown.Main.RunTest.Interaction;
        card.IsAwaitingOperator = true;
        var offer = OperatorInteractionRequest.ForWait("Let the oven reach temperature.", "Warm up", 95, canSkip: true, running: false);
        card.Apply(offer, null);
        await E2EHarness.PumpUiAsync();
        Assert.False(Find(window, "Start wait").IsEffectivelyEnabled);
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
        await E2EHarness.WaitUntilAsync(() => card.ActionsReady);
        await E2EHarness.PumpUiAsync();
        Assert.True(Find(window, "Skip wait").IsEffectivelyEnabled);
        card.Clear();
        card.IsAwaitingOperator = false;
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

    /// Wait actions stay off for a moment after their card changes.
    private static async Task PressWhenReadyAsync(Window window, string name)
    {
        await E2EHarness.WaitUntilAsync(() => Find(window, name).IsEffectivelyEnabled, failureMessage: $"{name} stayed off.");
        Press(window, Find(window, name));
    }

    private static string? FocusedName(Window window)
        => window.FocusManager?.GetFocusedElement() is Control focused ? AutomationProperties.GetName(focused) : null;

    private static Button Find(Window window, string name)
        => window.GetVisualDescendants().OfType<Button>().Single(button => button.IsEffectivelyVisible && AutomationProperties.GetName(button) == name);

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
