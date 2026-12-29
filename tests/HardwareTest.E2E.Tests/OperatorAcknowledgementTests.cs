using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HardwareTest.Features.RunTest;
using HardwareTest.OpenTap.Plugins.Basic;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class OperatorAcknowledgementTests
{
    [AvaloniaTheory]
    [InlineData(OperatorPromptSeverity.Normal, false)]
    [InlineData(OperatorPromptSeverity.Normal, true)]
    [InlineData(OperatorPromptSeverity.Caution, false)]
    [InlineData(OperatorPromptSeverity.Caution, true)]
    [InlineData(OperatorPromptSeverity.Safety, false)]
    [InlineData(OperatorPromptSeverity.Safety, true)]
    public async Task Enter_submits_normal_and_caution_but_never_safety(OperatorPromptSeverity severity, bool hasField)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var run = shown.Main.RunTest;
        var host = new InteractionHostView { DataContext = run };
        var window = new Window { Width = 900, Height = 600, Content = host };
        // This rendered request has no Worker. Any command invocation reaches
        // the stale-request check, an observable boundary even for a synchronous command.
        const string changed = "The prompt changed. Review the current request before continuing.";
        try
        {
            window.Show();
            run.Interaction.IsAwaitingOperator = true;
            var previous = OperatorInteractionRequest.ConfirmOnly("Previous");
            run.Interaction.Apply(previous, null);
            run.Interaction.SubmittedId = previous.Id; // Answered, so the next prompt follows it and does not cover it.
            await Settle();
            var button = host.FindControl<Button>("ContinueButton")!;
            Assert.True(button.IsDefault);
            Assert.True(button.Focus());
            var request = OperatorInteractionRequest.ConfirmOnly("Verify the fixture before continuing.") with
            {
                Severity = severity,
                Fields = hasField ? [new() { Id = "code", Label = "Fixture code", Required = true }] : [],
            };
            run.Interaction.Apply(request, null);
            await Settle();
            var normal = severity is OperatorPromptSeverity.Normal or OperatorPromptSeverity.Caution;
            Assert.Equal(normal, button.IsDefault);
            Assert.Equal(normal && !hasField, button.IsFocused);
            if (hasField)
            {
                var input = host.GetVisualDescendants().OfType<TextBox>().Single(box => box.IsEffectivelyVisible);
                Assert.True(input.IsFocused);
                window.KeyTextInput("FIXTURE-123");
                Assert.Equal("FIXTURE-123", input.Text);
            }
            else if (!normal)
            {
                Assert.True(host.FindControl<TextBlock>("PromptTitle")!.IsFocused);
            }

            OperatorWorkflowUiTests.Inside(button, window);
            await Press(Key.Enter, PhysicalKey.Enter, "\r");
            Assert.Equal(normal ? changed : null, run.Interaction.InteractionValidationError);
            if (normal) return;

            Assert.True(button.Focus());
            await Press(Key.Enter, PhysicalKey.Enter, null);
            Assert.Null(run.Interaction.InteractionValidationError);
            await Press(Key.Space, PhysicalKey.Space, " ");
            Assert.Equal(changed, run.Interaction.InteractionValidationError);
        }
        finally
        {
            run.Interaction.Clear();
            run.Interaction.IsAwaitingOperator = false;
            window.Close();
        }

        async Task Press(Key key, PhysicalKey physical, string? text)
        {
            window.KeyPress(key, RawInputModifiers.None, physical, text);
            window.KeyRelease(key, RawInputModifiers.None, physical, text);
            await Settle();
        }

        async Task Settle()
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Dispatcher.UIThread.RunJobs();
        }
    }
}
