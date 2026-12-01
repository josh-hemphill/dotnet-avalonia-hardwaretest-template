using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Data;
using Avalonia.Media;
using FluentAvalonia.UI.Controls;
using Path = Avalonia.Controls.Shapes.Path;

namespace HardwareTest.Features.Shell;

/// The shell contains both navigation and a page, rather than being one selectable list.
public sealed class OperatorNavigationView : FANavigationView
{
    private static readonly Geometry CollapsePaneIcon = Geometry.Parse("M1,3 H19 V17 H1 Z M7,3 V17 M14,7 L11,10 L14,13");
    private static readonly Geometry ExpandPaneIcon = Geometry.Parse("M1,3 H19 V17 H1 Z M7,3 V17 M11,7 L14,10 L11,13");
    private Button? _toggle;
    private Path? _paneIcon;

    protected override Type StyleKeyOverride => typeof(FANavigationView);

    protected override AutomationPeer OnCreateAutomationPeer() => new WorkspacePeer(this);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _toggle?.TemplateApplied -= ApplyPaneIcon;
        _paneIcon = null;
        _toggle = e.NameScope.Find<Button>("TogglePaneButton");
        if (_toggle is null) return;
        _toggle.TemplateApplied += ApplyPaneIcon;
        AutomationProperties.SetName(_toggle, "Toggle navigation");
        UpdatePaneIcon();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsPaneOpenProperty) UpdatePaneIcon();
    }

    private void ApplyPaneIcon(object? sender, TemplateAppliedEventArgs e)
    {
        if (sender is not Button button || e.NameScope.Find<Viewbox>("IconHost") is not { } host) return;
        _paneIcon = new Path { StrokeThickness = 1.4, IsHitTestVisible = false };
        _ = _paneIcon.Bind(Shape.StrokeProperty, new Binding(nameof(Button.Foreground)) { Source = button });
        host.Child = _paneIcon;
        UpdatePaneIcon();
    }

    private void UpdatePaneIcon()
    {
        _ = _paneIcon?.Data = IsPaneOpen ? CollapsePaneIcon : ExpandPaneIcon;
        if (_toggle is null) return;
        var action = IsPaneOpen ? "Collapse navigation" : "Expand navigation";
        ToolTip.SetTip(_toggle, action);
        AutomationProperties.SetHelpText(_toggle, action);
    }

    private sealed class WorkspacePeer(OperatorNavigationView owner) : ControlAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
        protected override string GetNameCore() => "Operator workspace";
    }
}
