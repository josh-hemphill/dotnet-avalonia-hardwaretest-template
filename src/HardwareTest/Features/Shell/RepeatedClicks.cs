using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace HardwareTest.Features.Shell;

/// Keeps the second click of a double-click from undoing the first on a button that toggles.
internal static class RepeatedClicks
{
    public static void Ignore(params Button[] buttons)
    {
        foreach (var button in buttons)
            button.AddHandler(InputElement.PointerPressedEvent, (_, e) => e.Handled |= e.ClickCount > 1, RoutingStrategies.Tunnel);
    }
}
