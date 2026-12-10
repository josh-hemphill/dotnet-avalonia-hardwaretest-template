using Avalonia.Controls;
using Avalonia.Interactivity;

namespace HardwareTest.Authoring;

public partial class SpectrumEnvelopesView : UserControl
{
    public SpectrumEnvelopesView() => InitializeComponent();

    private void OnOpenEnvelope(object? sender, RoutedEventArgs e)
        => (DataContext as AuthoringWorkspaceViewModel)?.BeginSpectrumEnvelope(create: false);

    private void OnAddEnvelope(object? sender, RoutedEventArgs e)
        => (DataContext as AuthoringWorkspaceViewModel)?.BeginSpectrumEnvelope(create: true);

    private void OnPreviewSpectrumFrequency(object? sender, RoutedEventArgs e)
        => (DataContext as AuthoringWorkspaceViewModel)?.PreviewSpectrumFrequency();

    private void OnApplyEnvelope(object? sender, RoutedEventArgs e)
        => (DataContext as AuthoringWorkspaceViewModel)?.ApplySpectrumEnvelope();

    private void OnCloseEnvelope(object? sender, RoutedEventArgs e)
        => (DataContext as AuthoringWorkspaceViewModel)?.CancelSpectrumEnvelope();

    private async void OnRemoveEnvelope(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AuthoringWorkspaceViewModel { SelectedSpectrumEnvelope: { } envelope } vm
            || TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        var confirm = new AuthoringDestructiveInteraction(owner);
        if (await confirm.ConfirmAsync("Remove spectrum envelope",
                $"Remove '{envelope.Id}' from the selected program. Its capture will no longer be scored by this envelope. Save all to persist the change.",
                "Remove envelope"))
        {
            vm.RemoveSpectrumEnvelope(envelope);
        }
    }
}
