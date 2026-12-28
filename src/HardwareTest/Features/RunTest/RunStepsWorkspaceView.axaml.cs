using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace HardwareTest.Features.RunTest;

public partial class RunStepsWorkspaceView : UserControl
{
    private RunTestViewModel? _subscribed;
    private bool _followSelectedStep;

    public RunStepsWorkspaceView()
    {
        InitializeComponent();
        StepList.AddHandler(KeyDownEvent, OnStepKeyDown, RoutingStrategies.Tunnel);
        StepList.SelectionChanged += (_, _) => _followSelectedStep = true;
        StepList.AddHandler(ScrollViewer.ScrollChangedEvent, OnStepListScrolled);
        DiagnosticsButton.PropertyChanged += (_, change) =>
        {
            if (change.Property == IsVisibleProperty && !DiagnosticsButton.IsVisible)
                DiagnosticsButton.Flyout?.Hide();
        };
        DataContextChanged += OnDataContextChanged;
        DetachedFromVisualTree += (_, _) => Unsubscribe();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        Unsubscribe();
        if (DataContext is not RunTestViewModel vm)
        {
            return;
        }

        _subscribed = vm;
        vm.StepTree.RequestScrollToSelectedStep += OnRequestScrollToSelectedStep;
        vm.StepTree.RequestFocusStepSearch += OnRequestFocusStepSearch;
    }

    private void Unsubscribe()
    {
        if (_subscribed is null)
        {
            return;
        }

        _subscribed.StepTree.RequestScrollToSelectedStep -= OnRequestScrollToSelectedStep;
        _subscribed.StepTree.RequestFocusStepSearch -= OnRequestFocusStepSearch;
        _subscribed = null;
    }

    private void OnRequestFocusStepSearch(object? sender, EventArgs e) => StepSearchBox?.Focus();

    /// The list scrolls to a step when it starts. After that, a prompt card can take the list's space and a
    /// finished step above can gain a result line. The selected row stays in view until someone scrolls it away.
    private void OnStepListScrolled(object? sender, ScrollChangedEventArgs e)
    {
        if (e.OffsetDelta.Y != 0)
        {
            _followSelectedStep = StepList.SelectedItem is { } selected && StepList.ContainerFromItem(selected) is { } row
                && row.TranslatePoint(default, StepList) is { } top && top.Y < StepList.Bounds.Height && top.Y + row.Bounds.Height > 0;
        }
        else if (_followSelectedStep && (e.ExtentDelta.Y != 0 || e.ViewportDelta.Y < 0))
        {
            OnRequestScrollToSelectedStep(sender, e);
        }
    }

    private void OnRequestScrollToSelectedStep(object? sender, EventArgs e)
    {
        void Scroll()
        {
            if (StepList?.SelectedItem is null)
            {
                return;
            }

            StepList.ScrollIntoView(StepList.SelectedItem);
        }

        Dispatcher.UIThread.Post(Scroll, DispatcherPriority.Loaded);
    }

    // Button runs its bound command after Click. Keep the flyout attached until then.
    private void OnRunDiagnostics(object? sender, RoutedEventArgs e)
        => Dispatcher.UIThread.Post(() => DiagnosticsButton.Flyout?.Hide());

    private void OnOpenGroup(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: StepListItemViewModel { CanOpenGroup: true, Step: { } group } }) OpenGroup(group);
    }

    private void OnStepKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Left && _subscribed?.StepTree.ScopeAncestors.LastOrDefault() is { } parent)
        {
            OpenGroup(parent.Step);
            e.Handled = true;
        }
        else if (e.Key is Key.Right or Key.Enter && StepList.SelectedItem is StepListItemViewModel { CanOpenGroup: true, Step: { } group })
        {
            OpenGroup(group);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && StepList.SelectedItem is StepListItemViewModel { IsHeader: false })
        {
            _subscribed?.OpenSelectedStepDetail();
            e.Handled = true;
        }
    }

    private void OpenGroup(HierarchyStepViewModel? group)
    {
        _subscribed?.StepTree.OpenScope(group);
        Dispatcher.UIThread.Post(() =>
        {
            if (StepList.SelectedItem is not { } selected)
            {
                _ = StepList.Focus(NavigationMethod.Directional);
                return;
            }
            StepList.ScrollIntoView(selected);
            if (StepList.ContainerFromItem(selected)?.Focus(NavigationMethod.Directional) != true)
            {
                _ = StepList.Focus(NavigationMethod.Directional);
            }
        }, DispatcherPriority.Background);
    }

    private void OnHierarchyDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (StepList.SelectedItem is StepListItemViewModel { CanOpenGroup: true, Step: { } group }) OpenGroup(group);
        else _subscribed?.OpenSelectedStepDetail();
    }
}
