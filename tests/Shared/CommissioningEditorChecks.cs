using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace HardwareTest.Tests;

internal static class CommissioningEditorChecks
{
    // Two lines per channel, five 60-channel cards and a digital input module.
    public static string Inventory()
    {
        var switches = Enumerable.Range(1, 300).Select(channel =>
            $$"""{"channel":{{channel}},"slot":{{1 + ((channel - 1) / 60)}},""" + "\n" +
            $$"""  "local":{{1 + ((channel - 1) % 60)}},"module":"Hp34922A"}""");
        var rows = string.Join(",\n", switches);
        return $$"""{"commissioning":"NoAutonomousActionsConfirmed","switches":[{{rows}}],"ports":[{"port":1,"slot":6,"local":101,"direction":"Input"}],"clocks":[],"counters":[],"chassisOpenAllAuthorized":false}""";
    }

    public static async Task PasteAndScrollAsync(TextBox editor, string inventory)
    {
        editor.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        Assert.True(editor.Focus());
        var clipboard = TopLevel.GetTopLevel(editor)!.Clipboard!;
        await clipboard.SetTextAsync(inventory);
        editor.SelectAll();
        editor.Paste();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(inventory, editor.Text);
        Assert.True(editor.AcceptsReturn);
        Assert.Equal(600, inventory.Split('\n').Length);
        Assert.InRange(editor.Bounds.Height, 1, 220);
        Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetVerticalScrollBarVisibility(editor));
        var scroll = Assert.Single(editor.GetVisualDescendants().OfType<ScrollViewer>());
        Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
        scroll.ScrollToHome();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, scroll.Offset.Y);
        scroll.ScrollToEnd();
        Dispatcher.UIThread.RunJobs();
        Assert.True(scroll.Offset.Y > 0);
        Assert.Equal(inventory, editor.Text);
    }
}
