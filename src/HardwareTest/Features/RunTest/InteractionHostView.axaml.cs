using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace HardwareTest.Features.RunTest;

public partial class InteractionHostView : UserControl
{
    private RunTestViewModel? _subscribed;

    public InteractionHostView()
    {
        InitializeComponent();
        // Consume scanner suffixes even when the acknowledgement itself has keyboard focus.
        ContinueButton.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && _subscribed?.Interaction.RequiresDeliberateConfirmation == true)
                e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += (_, _) => OnDataContextChanged(this, EventArgs.Empty);
        DetachedFromVisualTree += (_, _) => Unsubscribe();
        SizeChanged += (_, _) => KeepFocusedFieldVisible();
        PromptBodyScroller.SizeChanged += (_, _) => KeepFocusedFieldVisible();
        PropertyChanged += (_, change) =>
        {
            if (change.Property == FontSizeProperty) KeepFocusedFieldVisible();
        };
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
            if (focused?.DataContext is InteractionFieldViewModel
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
                && control.DataContext is InteractionFieldViewModel model && model.Id == id
                && control is TextBox or ComboBox or CheckBox);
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
                || owner.Interaction.RequestId != requestId || !IsEffectivelyVisible)
            {
                return;
            }

            var field = this.GetVisualDescendants()
                .OfType<Control>()
                .FirstOrDefault(control => control is TextBox or ComboBox or CheckBox
                    && control.IsEffectivelyVisible && control.IsEnabled);
            if (field is not null)
            {
                field.BringIntoView();
                _ = field.Focus(NavigationMethod.Tab);
                return;
            }

            if (owner.Interaction.RequiresDeliberateConfirmation)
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
