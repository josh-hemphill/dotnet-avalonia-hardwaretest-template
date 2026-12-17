using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HardwareTest.Core.StationHealth;

namespace HardwareTest.Features.RunTest;

public partial class RunTestView
{
    private async Task<StationHealthApproval?> RequestHealthApprovalAsync(StationHealthUse evidence, string? identity)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return null;

        var name = new TextBox { Text = identity?.Trim(), IsReadOnly = !string.IsNullOrWhiteSpace(identity), MaxLength = 128 };
        var reason = new TextBox { MaxLength = 512, TextWrapping = TextWrapping.Wrap };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Classes = { "operator" } };
        var approve = new Button { Content = "Use for this run", IsEnabled = false, Classes = { "danger" } };
        var dialog = new Window
        {
            Title = "Expired station health",
            Width = Math.Clamp(owner.ClientSize.Width - 32, 320, 540),
            MaxHeight = Math.Max(260, owner.ClientSize.Height - 32),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.Height,
            FontSize = owner.FontSize,
            Content = new ScrollViewer
            {
                Content = new StackPanel
                {
                    Margin = new Thickness(20),
                    Spacing = 12,
                    Children =
                    {
                        new TextBlock { Text = "The last passing station check has expired.", FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap },
                        new TextBlock { Text = evidence.Describe(), TextWrapping = TextWrapping.Wrap },
                        new TextBlock
                        {
                            Text = "Cancel to repeat the check. If you continue, the report will flag the expired result for engineering variance review. This approval applies to one run only.",
                            TextWrapping = TextWrapping.Wrap,
                        },
                        new TextBlock { Text = "Operator" }, name,
                        new TextBlock { Text = "Reason for using the expired result" }, reason,
                        new WrapPanel { Orientation = Orientation.Horizontal, Children = { cancel, approve } },
                    },
                },
            },
        };
        Avalonia.Automation.AutomationProperties.SetName(name, "Approving operator");
        Avalonia.Automation.AutomationProperties.SetName(reason, "Reason for using the expired result");
        name.TextChanged += Refresh;
        reason.TextChanged += Refresh;
        cancel.Click += (_, _) => dialog.Close();
        approve.Click += (_, _) => dialog.Close(new StationHealthApproval(name.Text!, reason.Text!));
        dialog.Opened += (_, _) => cancel.Focus();
        return await dialog.ShowDialog<StationHealthApproval?>(owner);

        void Refresh(object? sender, TextChangedEventArgs args)
        {
            approve.IsEnabled = !string.IsNullOrWhiteSpace(name.Text) && !string.IsNullOrWhiteSpace(reason.Text);
        }
    }
}
