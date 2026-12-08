using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace HardwareTest.Authoring;

// Zero is deliberately the safe result when a modal is closed without choosing.
public enum UnsavedChangesChoice { Cancel = 0, SaveAll, Discard }
public interface IAuthoringLifecycleInteraction
{
    Task<UnsavedChangesChoice> ChooseAsync(IReadOnlyList<DirtyProgramSummary> dirtyPrograms);
    Task<UnsavedChangesChoice> ChooseAsync(IReadOnlyList<DirtyProgramSummary> dirtyPrograms, bool workspaceCatalogDirty)
        => ChooseAsync(dirtyPrograms);
}
public interface IAuthoringWorkspacePicker
{
    Task<string?> PickAsync();
}

public partial class MainWindow
{
    private IAuthoringLifecycleInteraction _lifecycleInteraction = null!;
    private IAuthoringWorkspacePicker _workspacePicker = null!;
    private bool _transitionInFlight;
    private bool _closeApproved;
    private bool _closeAfterImportCancellation;

    private void InitializeLifecycle(IAuthoringLifecycleInteraction? interaction, IAuthoringWorkspacePicker? picker)
    {
        _lifecycleInteraction = interaction ?? new AuthoringLifecycleInteraction(this);
        _workspacePicker = picker ?? new AuthoringWorkspacePicker(this);
        Closing += OnLifecycleClosing;
        Closed += (_, _) => _ownerClosed = true;
    }

    private void CommitFocusedEditor() => this.FindControl<Button>("LifecycleFocusTarget")?.Focus();

    private Func<bool> OwnerContext()
    {
        var vm = _viewModel;
        var session = vm.WorkspaceSessionId;
        return () => !_ownerClosed && IsVisible && ReferenceEquals(DataContext, vm)
            && session == vm.WorkspaceSessionId;
    }

    public async Task<bool> OpenWorkspaceAsync(string? path = null)
    {
        if (_transitionInFlight || _destructiveInFlight || _ownerClosed || !IsVisible) return false;
        if (ReturnToPendingProcedure()) return false;
        _transitionInFlight = true;
        var current = OwnerContext();
        try
        {
            path ??= await _workspacePicker.PickAsync();
            if (string.IsNullOrWhiteSpace(path) || !current()) return false;
            CommitFocusedEditor();
            var decision = await ChooseTransitionAsync(contextIsCurrent: current);
            if (decision == UnsavedChangesChoice.Cancel || !current()) return false;
            return await _viewModel.OpenAsync(path,
                discardUnsavedChanges: decision == UnsavedChangesChoice.Discard, ownerIsCurrent: current);
        }
        catch (Exception ex) { if (current()) _viewModel.ReportError(ex.Message); return false; }
        finally
        {
            _transitionInFlight = false;
            if (_closeAfterImportCancellation)
            {
                _closeAfterImportCancellation = false;
                if (current() && !_viewModel.OperationCleanupPending)
                    Dispatcher.UIThread.Post(Close);
            }
        }
    }

    private void OnCancelWorkspaceImport(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.CancelWorkspaceImport();

    public Task<bool> ReopenWorkspaceAsync() => OpenWorkspaceAsync(_viewModel.Workspace?.Root);

    private async Task<UnsavedChangesChoice> ChooseTransitionAsync(CancellationToken cancellationToken = default, Func<bool>? contextIsCurrent = null)
    {
        contextIsCurrent ??= OwnerContext();
        cancellationToken.ThrowIfCancellationRequested();
        if (!contextIsCurrent()) return UnsavedChangesChoice.Cancel;
        if (ReturnToPendingProcedure()) return UnsavedChangesChoice.Cancel;
        if (!_viewModel.HasUnsavedChanges) return UnsavedChangesChoice.Discard;
        var choice = await _lifecycleInteraction.ChooseAsync(_viewModel.DirtyPrograms, _viewModel.WorkspaceCatalogDirty);
        // A closed initiating form must not apply a late choice, including Save all.
        cancellationToken.ThrowIfCancellationRequested();
        if (contextIsCurrent is not null && !contextIsCurrent()) return UnsavedChangesChoice.Cancel;
        if (choice == UnsavedChangesChoice.SaveAll && !_viewModel.SaveAll().Succeeded)
            return UnsavedChangesChoice.Cancel;
        return choice is UnsavedChangesChoice.SaveAll or UnsavedChangesChoice.Discard ? choice : UnsavedChangesChoice.Cancel;
    }

    private void OnLifecycleClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closeApproved) return;
        if (ReturnToPendingProcedure()) { e.Cancel = true; return; }
        CommitFocusedEditor();
        if (_transitionInFlight || _destructiveInFlight)
        {
            e.Cancel = true;
            if (_viewModel.CancelWorkspaceImport()) _closeAfterImportCancellation = true;
            return;
        }
        if (!_viewModel.HasUnsavedChanges && !_viewModel.OperationBusy && !_viewModel.OperationCleanupPending) return;
        e.Cancel = true;
        _transitionInFlight = true;
        _ = DecideCloseAsync();
    }

    private async Task DecideCloseAsync()
    {
        var current = OwnerContext();
        var session = _viewModel.WorkspaceSessionId;
        var closeScheduled = false;
        bool RetainedSession()
        {
            return !_ownerClosed && ReferenceEquals(DataContext, _viewModel) && session == _viewModel.WorkspaceSessionId;
        }

        void ResumeIfRetained()
        {
            if (!_ownerClosed && session == _viewModel.WorkspaceSessionId)
                _viewModel.ResumeRecoveryAfterAbortedClose(RetainedSession);
        }
        try
        {
            var decision = await ChooseTransitionAsync(contextIsCurrent: current);
            if (decision == UnsavedChangesChoice.Cancel) { _transitionInFlight = false; return; }
            await _viewModel.StopOperationsAsync();
            if (!current()) { _transitionInFlight = false; return; }
            await _viewModel.StopRecoveryAsync();
            if (!current()) { _transitionInFlight = false; return; }
            // Even completed injected choices must unwind the first Closing event.
            closeScheduled = true;
            Dispatcher.UIThread.Post(() =>
            {
                if (!current()) { _transitionInFlight = false; ResumeIfRetained(); return; }
                _closeApproved = true;
                try { Close(); }
                finally { _closeApproved = false; _transitionInFlight = false; ResumeIfRetained(); }
            });
        }
        catch (Exception ex) { if (current()) _viewModel.ReportError(ex.Message); _transitionInFlight = false; }
        finally { if (!closeScheduled) ResumeIfRetained(); }
    }
}

public sealed class AuthoringWorkspacePicker(Window owner) : IAuthoringWorkspacePicker
{
    public async Task<string?> PickAsync()
    {
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        { Title = "Open authoring workspace", AllowMultiple = false });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }
}

public sealed class AuthoringLifecycleInteraction(Window owner) : IAuthoringLifecycleInteraction
{
    public Task<UnsavedChangesChoice> ChooseAsync(IReadOnlyList<DirtyProgramSummary> dirtyPrograms)
        => ChooseAsync(dirtyPrograms, false);

    public Task<UnsavedChangesChoice> ChooseAsync(IReadOnlyList<DirtyProgramSummary> dirtyPrograms, bool workspaceCatalogDirty)
    {
        var dialog = new Window
        {
            Title = workspaceCatalogDirty ? "Unsaved programs and workspace catalog" : "Unsaved programs",
            Width = 480,
            MaxHeight = Math.Min(480, Math.Max(240, owner.ClientSize.Height - 80)),
            Height = Math.Min(480, Math.Max(240, owner.ClientSize.Height - 80)),
            FontSize = owner.FontSize,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var cancel = new Button { Content = "Cancel", IsDefault = true, IsCancel = true };
        var save = new Button { Content = "Save all" };
        var discard = new Button { Content = "Discard" };
        cancel.Click += (_, _) => dialog.Close(UnsavedChangesChoice.Cancel);
        save.Click += (_, _) => dialog.Close(UnsavedChangesChoice.SaveAll);
        discard.Click += (_, _) => dialog.Close(UnsavedChangesChoice.Discard);
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { dialog.Close(UnsavedChangesChoice.Cancel); e.Handled = true; }
        };
        var programList = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = new TextBlock { Text = string.Join(Environment.NewLine, (workspaceCatalogDirty ? new[] { "Workspace catalog changes (Save All required)" } : []).Concat(dirtyPrograms.Select(p => p.PlanId))), TextWrapping = TextWrapping.Wrap },
        };
        AutomationProperties.SetName(programList, "Unsaved program list");
        var heading = new TextBlock { Text = workspaceCatalogDirty ? "Save workspace catalog changes and edited programs before continuing? Use Save all to save both." : "Save edited programs before continuing?", TextWrapping = TextWrapping.Wrap };
        var buttons = AuthoringProtectionLayout.Decisions(cancel, discard, save);
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(20) };
        programList.Margin = new Thickness(0, 12);
        Grid.SetRow(programList, 1); Grid.SetRow(buttons, 2);
        layout.Children.Add(heading); layout.Children.Add(programList); layout.Children.Add(buttons);
        dialog.Content = layout;
        dialog.Opened += (_, _) => cancel.Focus();
        return dialog.ShowDialog<UnsavedChangesChoice>(owner);
    }
}
