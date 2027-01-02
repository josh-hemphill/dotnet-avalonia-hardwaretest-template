using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HardwareTest.Features.RunTest;
using HardwareTest.Features.Shell;
using HardwareTest.OpenTap.Plugins.Basic;
using HardwareTest.Widgets.Presentation;
using Xunit;

namespace HardwareTest.E2E.Tests;

[Collection("E2E")]
public sealed class OperatorPromptViewTests
{
    [AvaloniaTheory]
    [InlineData(900, 600, OperatorPromptSeverity.Safety)]
    [InlineData(1920, 1080, OperatorPromptSeverity.Normal)]
    public void Diagram_uses_the_same_bitmap_scrolls_and_restores_focus_without_continuing(int width, int height, OperatorPromptSeverity severity)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        window.Width = width;
        window.Height = height;
        shown.Main.NavigateToPageId("RunTest");
        var interaction = shown.Main.RunTest.Interaction;
        interaction.IsAwaitingOperator = true;
        var request = OperatorInteractionRequest.ConfirmOnly("Inspect J9") with { Severity = severity };
        interaction.Apply(request, null);
        interaction.Diagram = new WriteableBitmap(new PixelSize(2048, 1536), new Vector(192, 192), PixelFormat.Bgra8888, AlphaFormat.Premul);
        interaction.DiagramDescription = "Connector diagram";
        try
        {
            Render(window);
            var host = Assert.Single(window.GetVisualDescendants().OfType<InteractionHostView>(), view => view.IsEffectivelyVisible);
            var open = host.FindControl<Button>("DiagramButton")!;
            var confirm = host.FindControl<Button>("ContinueButton")!;
            Tap(window, open);
            Render(window);
            var zoom = Assert.Single(window.GetVisualDescendants().OfType<DiagramZoomView>());
            var image = zoom.FindControl<Image>("FullDiagram")!;
            var scroller = zoom.FindControl<ScrollViewer>("DiagramScroller")!;
            var close = zoom.FindControl<Button>("CloseButton")!;
            Assert.Same(interaction.Diagram, image.Source);
            Assert.Equal(2048, image.Bounds.Width);
            Assert.Equal(1536, image.Bounds.Height);
            Assert.True(scroller.Viewport.Height > 200);
            Assert.True(scroller.Viewport.Width > 400);
            OperatorWorkflowUiTests.Inside(close, window);
            Assert.True(close.IsFocused, $"Focused {window.FocusManager?.GetFocusedElement()}, close enabled {close.IsEffectivelyEnabled}.");
            Assert.False(confirm.IsEffectivelyEnabled);
            Press(window, Key.Right, PhysicalKey.ArrowRight);
            Press(window, Key.PageDown, PhysicalKey.PageDown);
            Assert.True(scroller.Offset.X > 0 && scroller.Offset.Y > 0);
            Press(window, Key.Escape, PhysicalKey.Escape);
            Assert.True(open.IsFocused);
            Assert.Empty(window.GetVisualDescendants().OfType<DiagramZoomView>());
            Press(window, Key.Enter, PhysicalKey.Enter);
            Render(window);
            zoom = Assert.Single(window.GetVisualDescendants().OfType<DiagramZoomView>());
            OperatorWorkflowUiTests.Click(zoom.FindControl<Button>("CloseButton")!);
            Assert.True(open.IsFocused);
            Assert.Null(interaction.InteractionValidationError);
            Assert.True(confirm.IsEffectivelyEnabled);
            Press(window, Key.Space, PhysicalKey.Space);
            Render(window);
            Assert.True(interaction.IsDiagramExpanded);
            interaction.Apply(OperatorInteractionRequest.ConfirmOnly("Next request"), null);
            Assert.Empty(window.GetVisualDescendants().OfType<DiagramZoomView>());
            Assert.False(interaction.IsDiagramExpanded);
        }
        finally
        {
            interaction.Clear();
            interaction.IsAwaitingOperator = false;
        }
    }

    [AvaloniaFact]
    public void Radios_are_independent_keyboard_and_pointer_targets_and_large_lists_remain_selectors()
    {
        using var shown = E2EHarness.ShowMainWindow();
        var host = new InteractionHostView { DataContext = shown.Main.RunTest };
        var window = new Window { Width = 900, Height = 600, Content = host };
        var interaction = shown.Main.RunTest.Interaction;
        var request = OperatorInteractionRequest.ConfirmOnly("Check LEDs") with
        {
            Severity = OperatorPromptSeverity.Safety,
            Readout = new("Meter", "V") { Target = 1, LimitLow = 0.995, LimitHigh = 1.005, Format = "F3", RequireInRange = true },
            Fields =
            [
                new() { Id = "a", Label = "A", Choices = ["Off", "Solid"], Required = true },
                new() { Id = "b", Label = "B", Choices = ["Off", "Solid", "Flashing"], DefaultValue = "Solid" },
                new() { Id = "c", Label = "C", Choices = ["Red", "Orange", "Yellow", "Green"], Required = true },
            ],
        };
        try
        {
            window.Show();
            interaction.IsAwaitingOperator = true;
            interaction.Apply(request, null);
            Render(window);
            var buttons = host.GetVisualDescendants().OfType<RadioButton>().Where(b => b.IsEffectivelyVisible).ToArray();
            Assert.Equal(5, buttons.Length);
            Assert.All(buttons, button => Assert.True(button.Bounds.Height >= OperatorTouchDensity.OperatorControlMinHeight));
            Assert.True(buttons[0].IsFocused);
            Assert.Null(interaction.InteractionFields[0].SelectedChoice);
            Assert.True(buttons[3].IsChecked);
            var confirm = host.FindControl<Button>("ContinueButton")!;
            Assert.False(confirm.IsEffectivelyEnabled);
            var sample = request with { ReadoutSequence = 1, Readout = request.Readout with { Value = 1.005 } };
            interaction.Apply(sample, null);
            Render(window);
            var gauge = Assert.Single(host.GetVisualDescendants().OfType<LimitReadoutView>());
            Assert.True(gauge.IsEffectivelyVisible);
            Assert.Equal("1.005 V", gauge.Reading!.Value);
            Assert.True(confirm.IsEffectivelyEnabled);
            Assert.False(interaction.TryCollectResponse(sample, out _));
            Render(window);
            Assert.True(buttons[0].IsFocused);
            Press(window, Key.Space, PhysicalKey.Space);
            Assert.True(buttons[0].IsChecked);
            Press(window, Key.Down, PhysicalKey.ArrowDown);
            Assert.True(buttons[1].IsChecked);
            Assert.True(buttons[1].IsFocused);
            Assert.True(buttons[3].IsChecked);
            Tap(window, buttons[4]);
            Assert.True(buttons[1].IsChecked);
            Assert.True(buttons[4].IsChecked);
            Assert.False(buttons[3].IsChecked);
            var selector = Assert.Single(host.GetVisualDescendants().OfType<ComboBox>(), box => box.IsEffectivelyVisible);
            selector.SelectedIndex = 3;
            Render(window);
            Press(window, Key.Enter, PhysicalKey.Enter);
            Assert.Null(interaction.InteractionValidationError);
            Assert.True(interaction.TryCollectResponse(sample, out var values));
            Assert.Equal("Solid", values["a"]);
            Assert.Equal("Flashing", values["b"]);
            Assert.Equal("Green", values["c"]);
        }
        finally
        {
            interaction.Clear();
            interaction.IsAwaitingOperator = false;
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(900, 600)]
    [InlineData(1920, 1080)]
    public void Keyboard_choices_survive_diagram_navigation_and_Enter_does_not_confirm(int width, int height)
    {
        using var shown = E2EHarness.ShowMainWindow();
        var window = shown.Window;
        window.Width = width;
        window.Height = height;
        shown.Main.NavigateToPageId("RunTest");
        var prompt = shown.Main.RunTest.Interaction;
        var request = OperatorInteractionRequest.ConfirmOnly("Check the indicators against the diagram.") with
        {
            Severity = OperatorPromptSeverity.Safety,
            Fields =
            [
                new() { Id = "a", Label = "A", Choices = ["Off", "Solid"], Required = true },
                new() { Id = "b", Label = "B", Choices = ["Off", "Solid", "Flashing"], Required = true },
                new() { Id = "color", Label = "Color", Choices = ["Red", "Orange", "Yellow", "Green"], Required = true },
            ],
        };
        try
        {
            prompt.IsAwaitingOperator = true;
            prompt.Apply(request, null);
            prompt.Diagram = new WriteableBitmap(new PixelSize(2048, 1536), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            Render(window);
            Assert.Equal(new Size(width, height), window.ClientSize);
            var host = Assert.Single(window.GetVisualDescendants().OfType<InteractionHostView>(), view => view.IsEffectivelyVisible);
            var radios = host.GetVisualDescendants().OfType<RadioButton>().Where(button => button.IsEffectivelyVisible).ToArray();
            var selector = Assert.Single(host.GetVisualDescendants().OfType<ComboBox>(), box => box.IsEffectivelyVisible);
            var open = host.FindControl<Button>("DiagramButton")!;
            var confirm = host.FindControl<Button>("ContinueButton")!;
            var clicks = 0;
            confirm.Click += (_, _) => clicks++;

            Assert.Equal(5, radios.Length);
            Assert.True(radios[0].IsFocused);
            Press(window, Key.Left, PhysicalKey.ArrowLeft);
            Assert.True(radios[1].IsFocused);
            Assert.True(radios[1].IsChecked);
            Tap(window, radios[4]);
            Assert.True(radios[4].IsChecked);
            Assert.True(radios[1].IsChecked);
            selector.BringIntoView();
            Render(window);
            Assert.True(selector.Focus());
            Press(window, Key.Down, PhysicalKey.ArrowDown);
            Press(window, Key.Down, PhysicalKey.ArrowDown);
            Assert.Equal("Orange", selector.SelectedItem);
            OperatorWorkflowUiTests.Inside(selector, window);

            Tap(window, open);
            Render(window);
            var zoom = Assert.Single(window.GetVisualDescendants().OfType<DiagramZoomView>());
            Assert.True(zoom.FindControl<Button>("CloseButton")!.IsFocused);
            Assert.False(confirm.IsEffectivelyEnabled);
            Press(window, Key.Right, PhysicalKey.ArrowRight);
            var scroller = zoom.FindControl<ScrollViewer>("DiagramScroller")!;
            Assert.True(scroller.Offset.X > 0);
            Press(window, Key.Escape, PhysicalKey.Escape);
            Render(window);
            Assert.True(open.IsFocused);
            Press(window, Key.Tab, PhysicalKey.Tab);
            Assert.True(radios[0].IsFocused || radios[1].IsFocused);
            Assert.True(prompt.TryCollectResponse(request, out var values));
            Assert.Equal("Solid", values["a"]);
            Assert.Equal("Flashing", values["b"]);
            Assert.Equal("Orange", values["color"]);

            OperatorWorkflowUiTests.Inside(confirm, window);
            Assert.True(confirm.IsEffectivelyEnabled && confirm.Focus());
            Press(window, Key.Enter, PhysicalKey.Enter);
            Assert.Equal(0, clicks);
            Assert.Null(prompt.InteractionValidationError);
            TestContext.Current.TestOutputHelper?.WriteLine($"Client {window.ClientSize}, zoom viewport {scroller.Viewport}, horizontal offset {scroller.Offset.X}, acknowledgements {clicks}.");
        }
        finally
        {
            prompt.Clear();
            prompt.IsAwaitingOperator = false;
        }
    }

    private static void Tap(Window window, Control control)
    {
        control.BringIntoView();
        Render(window);
        var point = Assert.NotNull(control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window));
        using var pointer = new Pointer(1, PointerType.Touch, true);
        control.RaiseEvent(new PointerPressedEventArgs(control, pointer, window, point, 1,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 1));
        control.RaiseEvent(new PointerReleasedEventArgs(control, pointer, window, point, 2,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
        Dispatcher.UIThread.RunJobs();
    }

    private static void Render(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Press(Window window, Key key, PhysicalKey physical)
    {
        window.KeyPress(key, RawInputModifiers.None, physical, null);
        window.KeyRelease(key, RawInputModifiers.None, physical, null);
        Dispatcher.UIThread.RunJobs();
    }
}
