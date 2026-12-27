using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HardwareTest.Features.Shell;

namespace HardwareTest.Features.RunTest;

public partial class InteractionHostView : UserControl
{
    private RunTestViewModel? _subscribed;
    private DiagramZoomView? _zoom;

    public InteractionHostView()
    {
        InitializeComponent();
        // Consume scanner suffixes even when the acknowledgement itself has keyboard focus.
        foreach (var button in new[] { ContinueButton, SkipWaitButton, PauseWaitButton })
        {
            button.AddHandler(KeyDownEvent, (_, e) =>
            {
                if (e.Key == Key.Enter && _subscribed?.Interaction.RequiresDeliberateConfirmation == true)
                    e.Handled = true;
            }, RoutingStrategies.Tunnel);
        }

        RepeatedClicks.Ignore(PauseWaitButton);
        AddHandler(KeyDownEvent, OnChoiceKeyDown, RoutingStrategies.Tunnel);
        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += (_, _) => OnDataContextChanged(this, EventArgs.Empty);
        DetachedFromVisualTree += (_, _) => Unsubscribe();
        SizeChanged += (_, _) => KeepFocusedFieldVisible();
        PromptBodyScroller.SizeChanged += (_, _) => KeepFocusedFieldVisible();
        PropertyChanged += (_, change) =>
        {
            if (change.Property == FontSizeProperty) KeepFocusedFieldVisible();
            if (change.Property == IsVisibleProperty && !IsVisible) CloseDiagram();
        };
    }

    /// Not a bound command: it would disable the button while it runs, which drops keyboard focus.
    private void OnPauseWait(object? sender, RoutedEventArgs e)
    {
        if (_subscribed is not { } vm) return;
        ((ICommand)vm.PauseWaitCommand).Execute(null);
        // The button goes away if a late pause on a wait without pause is withdrawn.
        RestoreLostFocus();
    }

    private void OpenDiagram(object? sender, RoutedEventArgs e)
    {
        if (_zoom is not null || _subscribed?.Interaction is not { Diagram: { } bitmap } prompt
            || AdornerLayer.GetAdornerLayer(this) is not { } layer)
        {
            return;
        }
        // Leave the station controls outside the Run page available, especially Stop.
        var surface = (Control?)this.FindAncestorOfType<RunTestView>() ?? this;
        _zoom = new DiagramZoomView { DataContext = prompt };
        AdornerLayer.SetAdornedElement(_zoom, surface);
        layer.Children.Add(_zoom);
        prompt.IsDiagramExpanded = true;
        PromptCard.IsEnabled = false;
        _zoom.ShowDiagram(bitmap, prompt.DiagramDescription, () => CloseDiagram(returnFocus: true));
    }

    private void CloseDiagram(bool returnFocus = false)
    {
        if (_zoom is null) return;
        if (_zoom.GetVisualParent() is AdornerLayer layer) _ = layer.Children.Remove(_zoom);
        _zoom = null;
        if (_subscribed is { } owner) owner.Interaction.IsDiagramExpanded = false;
        PromptCard.IsEnabled = true;
        if (!returnFocus || !DiagramButton.IsEffectivelyVisible) return;
        DiagramButton.BringIntoView();
        _ = DiagramButton.Focus(NavigationMethod.Tab);
    }

    private void OnPromptChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(InteractionHostViewModel.Diagram) or nameof(InteractionHostViewModel.IsAwaitingOperator))
            CloseDiagram();
        if (e.PropertyName is nameof(InteractionHostViewModel.IsAwaitingOperator) && _subscribed?.Interaction.IsAwaitingOperator == false)
            RestoreLostFocus();
    }

    /// Keyboard and screen reader users keep their place. A closed card hands focus to the step
    /// name in the header, which has no action that a stray key could start.
    private void RestoreLostFocus() => Dispatcher.UIThread.Post(() =>
    {
        if (TopLevel.GetTopLevel(this) is not { } top || (top.FocusManager?.GetFocusedElement() is { } focused && focused != top)) return;
        var target = PauseWaitButton is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } ? PauseWaitButton
            : this.FindAncestorOfType<RunTestView>()?.GetVisualDescendants().OfType<RunHeaderView>().FirstOrDefault()?.FindControl<Control>("HeroStepNameText");
        if (target is { IsEffectivelyVisible: true }) _ = target.Focus(NavigationMethod.Tab);
    }, DispatcherPriority.Loaded);

    private void OnChoiceKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is not RadioButton { DataContext: InteractionChoiceViewModel option } || e.KeyModifiers != KeyModifiers.None)
            return;
        var options = option.Field.RadioChoices;
        var delta = e.Key switch { Key.Left or Key.Up => -1, Key.Right or Key.Down => 1, _ => 0 };
        if (delta == 0) return;
        var index = options.ToList().IndexOf(option);
        var next = options[(index + delta + options.Count) % options.Count];
        next.Selected = true;
        var button = this.GetVisualDescendants().OfType<RadioButton>().First(control => ReferenceEquals(control.DataContext, next));
        button.BringIntoView();
        _ = button.Focus(NavigationMethod.Directional);
        e.Handled = true;
    }

    private bool _focusLayoutQueued;

    private void KeepFocusedFieldVisible()
    {
        if (_focusLayoutQueued) return;
        _focusLayoutQueued = true;
        var owner = _subscribed;
        Dispatcher.UIThread.Post(() =>
        {
            _focusLayoutQueued = false;
            if (owner is null || !ReferenceEquals(owner, _subscribed) || !IsEffectivelyVisible) return;
            var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
            if (focused?.DataContext is InteractionFieldViewModel or InteractionChoiceViewModel
                && focused.GetVisualAncestors().Contains(this))
            {
                focused.BringIntoView();
            }
        }, DispatcherPriority.Loaded);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        Unsubscribe();
        if (DataContext is not RunTestViewModel vm)
        {
            return;
        }

        _subscribed = vm;
        vm.Interaction.PropertyChanged += OnPromptChanged;
        vm.Interaction.RequestFocusFirstField += OnRequestFocusFirstField;
        vm.Interaction.RequestFocusField += OnRequestFocusField;
        if (vm.Interaction.IsAwaitingOperator)
        {
            ScheduleFocusFirstField();
        }
    }

    private void Unsubscribe()
    {
        if (_subscribed is null)
        {
            return;
        }

        CloseDiagram();
        _subscribed.Interaction.PropertyChanged -= OnPromptChanged;
        _subscribed.Interaction.RequestFocusFirstField -= OnRequestFocusFirstField;
        _subscribed.Interaction.RequestFocusField -= OnRequestFocusField;
        _subscribed = null;
    }

    private void OnRequestFocusFirstField(object? sender, EventArgs e) => ScheduleFocusFirstField();

    private void OnRequestFocusField(string id)
    {
        var owner = _subscribed;
        Dispatcher.UIThread.Post(() =>
        {
            if (owner is null || !ReferenceEquals(owner, _subscribed)) return;
            var field = this.GetVisualDescendants().OfType<Control>().FirstOrDefault(control =>
                control.IsEffectivelyVisible && control.IsEffectivelyEnabled
                && ((control.DataContext is InteractionFieldViewModel model && model.Id == id
                    && control is TextBox or ComboBox or CheckBox)
                    || (control is RadioButton { DataContext: InteractionChoiceViewModel option } && option.Field.Id == id)));
            field?.BringIntoView();
            _ = (field?.Focus());
        }, DispatcherPriority.Loaded);
    }

    private void ScheduleFocusFirstField()
    {
        var owner = _subscribed;
        var requestId = owner?.Interaction.RequestId;
        void FocusFirst()
        {
            if (owner is null || !ReferenceEquals(owner, _subscribed) || !owner.Interaction.IsAwaitingOperator
                || owner.Interaction.RequestId != requestId || !IsEffectivelyVisible || _zoom is not null)
            {
                return;
            }

            var field = this.GetVisualDescendants()
                .OfType<Control>()
                .FirstOrDefault(control => control is TextBox or ComboBox or CheckBox or RadioButton
                    && control.IsEffectivelyVisible && control.IsEffectivelyEnabled
                    && (control.DataContext is not InteractionChoiceViewModel option || option.Field.SelectedChoice is null || option.Selected));
            if (field is not null)
            {
                field.BringIntoView();
                _ = field.Focus(NavigationMethod.Tab);
                return;
            }

            if (owner.Interaction.RequiresDeliberateConfirmation || !owner.Interaction.ReadoutReady)
                _ = PromptTitle.Focus(NavigationMethod.Tab);
            else
                _ = ContinueButton.Focus(NavigationMethod.Tab);
        }

        Dispatcher.UIThread.Post(FocusFirst, DispatcherPriority.Loaded);
    }

    private void OnInteractionFieldKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None || _subscribed is null)
        {
            return;
        }

        if (_subscribed.Interaction.RequiresDeliberateConfirmation)
        {
            e.Handled = true;
            return;
        }

        var continueCommand = (ICommand)_subscribed.ContinueOperatorCommand;
        if (!continueCommand.CanExecute(null))
        {
            return;
        }

        continueCommand.Execute(null);
        e.Handled = true;
    }
}
