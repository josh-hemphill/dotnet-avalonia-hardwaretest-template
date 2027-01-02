using Avalonia.Controls;
using Avalonia.Interactivity;

namespace HardwareTest.Authoring;

public partial class SessionFieldsView : UserControl
{
    public SessionFieldsView() => InitializeComponent();

    private AuthoringWorkspaceViewModel? Vm => DataContext as AuthoringWorkspaceViewModel;

    private void OnAdd(object? sender, RoutedEventArgs e) => Vm?.BeginSessionField(create: true);
    private void OnEdit(object? sender, RoutedEventArgs e) => Vm?.BeginSessionField(create: false);
    private void OnCancel(object? sender, RoutedEventArgs e) => Vm?.CancelSessionField();
    private void OnPreview(object? sender, RoutedEventArgs e) => Vm?.ApplySessionField(preview: true);
    private void OnApply(object? sender, RoutedEventArgs e) => Vm?.ApplySessionField();

    private async void OnRemove(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { SelectedSessionField: { } field } vm || TopLevel.GetTopLevel(this) is not Window owner) return;
        var confirm = new AuthoringDestructiveInteraction(owner);
        if (await confirm.ConfirmAsync("Remove session field",
                $"Future sessions for this program will no longer collect '{field.Label}' ({field.Id}). Save all to persist the change.",
                "Remove field") && ReferenceEquals(Vm, vm))
        {
            vm.RemoveSessionField(field);
        }
    }
}
