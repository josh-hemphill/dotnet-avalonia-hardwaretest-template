using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace HardwareTest.Features.RunTest;

public partial class DiagramZoomView : UserControl
{
    private Action? _close;

    public DiagramZoomView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnZoomKeyDown, RoutingStrategies.Tunnel);
    }

    internal void ShowDiagram(Bitmap bitmap, string? description, Action close)
    {
        _close = close;
        FullDiagram.Source = bitmap;
        FullDiagram.Width = bitmap.PixelSize.Width;
        FullDiagram.Height = bitmap.PixelSize.Height;
        AutomationProperties.SetName(FullDiagram, description ?? "Operator diagram");
        Dispatcher.UIThread.Post(() =>
        {
            if (TopLevel.GetTopLevel(this) is not null) _ = CloseButton.Focus(NavigationMethod.Tab);
        }, DispatcherPriority.Loaded);
    }

    private void Close(object? sender, RoutedEventArgs e) => _close?.Invoke();

    private void OnZoomKeyDown(object? sender, KeyEventArgs e)
    {
        var scroll = DiagramScroller;
        switch (e.Key)
        {
            case Key.Escape:
            case Key.Enter:
                _close?.Invoke();
                break;
            case Key.Left: scroll.LineLeft(); break;
            case Key.Right: scroll.LineRight(); break;
            case Key.Up: scroll.LineUp(); break;
            case Key.Down: scroll.LineDown(); break;
            case Key.PageUp: scroll.PageUp(); break;
            case Key.PageDown: scroll.PageDown(); break;
            default: return;
        }
        e.Handled = true;
    }
}
