using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HardwareTest.OpenTap.Plugins.Basic;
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
            Press(window, Find(window, "Continue operator prompt"));

            await E2EHarness.WaitUntilAsync(() => run.Interaction.WaitRemainingText == "1:33 remaining", failureMessage: "The countdown did not advance.");
            await E2EHarness.PumpUiAsync();
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), button => button.IsEffectivelyVisible
                && AutomationProperties.GetName(button) == "Continue operator prompt");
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
                && AutomationProperties.GetName(button) is "Continue operator prompt" or "Skip wait");
            Capture(window, "wait-running-required");
            await E2EHarness.WaitUntilAsync(() => run.Interaction.CanPauseWait, failureMessage: "The required wait did not end by itself.");
            await E2EHarness.PumpUiAsync();
            Assert.Equal("Pause", shown.Main.PauseResumeLabel);
            Press(window, Find(window, "Pause after wait"));
            await E2EHarness.PumpUiAsync();
            // The wait card and the transport bar offer the same way back.
            Assert.Equal(2, window.GetVisualDescendants().OfType<Button>().Count(button => button.IsEffectivelyVisible
                && AutomationProperties.GetName(button) == "Don't pause"));
            Capture(window, "wait-pause-requested");
            await E2EHarness.WaitUntilAsync(() => !run.Interaction.IsAwaitingOperator, failureMessage: "The elapsed wait stayed open.");
            await Task.Delay(500);
            await E2EHarness.PumpUiAsync();
            Assert.True(run.IsRunning);
            Assert.Equal(("Resume", "Paused"), (shown.Main.PauseResumeLabel, shown.Main.ControlStatus));
            Assert.Equal("Pending", run.StepTree.FullHierarchy[^1].ChipText);
            Capture(window, "wait-paused-after");
            await shown.Main.PauseResumeCommand.ExecuteAsync();

            await E2EHarness.WaitUntilAsync(() => !run.IsRunning && !string.IsNullOrWhiteSpace(run.LastRunId));
            await E2EHarness.PumpUiAsync();
            Capture(window, "wait-finished");
            Assert.Equal(["Skipped", "Pass", "Pass", "Pass"], run.StepTree.FullHierarchy.Select(node => node.ChipText));
            Assert.Equal(0, run.StepTree.SuitePendingCount);
        }
        finally
        {
            File.Delete(path);
            File.Delete(sidecar);
        }
    }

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
