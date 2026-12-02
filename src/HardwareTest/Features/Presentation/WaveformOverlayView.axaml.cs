using Avalonia.Controls;
using Avalonia.Interactivity;

namespace HardwareTest.Features.Presentation;

public partial class WaveformOverlayView : UserControl
{
    public WaveformOverlayView()
    {
        InitializeComponent();
        if (OverlayButton.Flyout is Flyout { Content: ContentControl content } flyout)
            flyout.Opened += (_, _) => content.FontSize = FontSize;
    }

    private void OnClearFirst(object? sender, RoutedEventArgs e)
    {
        if (DataContext is WaveformOverlayViewModel model) model.First = null;
    }

    private void OnClearSecond(object? sender, RoutedEventArgs e)
    {
        if (DataContext is WaveformOverlayViewModel model) model.Second = null;
    }

    private void OnClearRun(object? sender, RoutedEventArgs e)
    {
        if (DataContext is WaveformOverlayViewModel model) model.SelectedReferenceRun = null;
    }

    private void OnTraceLabelFocused(object? sender, RoutedEventArgs e)
    {
        if (sender is Control label) ToolTip.SetIsOpen(label, true);
    }

    private void OnTraceLabelBlurred(object? sender, RoutedEventArgs e)
    {
        if (sender is Control label) ToolTip.SetIsOpen(label, false);
    }
}
