using Avalonia.Interactivity;
using Avalonia.Threading;

namespace HardwareTest.Authoring;

public partial class MainWindow
{
    private const int SequenceRouteIndex = 0;
    private const string PendingProcedureMessage = "Apply to draft or discard the procedure edits before continuing.";
    private ProgramDraft? _procedureBase;
    private Guid _procedureWorkspaceId;
    private bool _procedureRefreshQueued;
    private bool _procedureReloadRequested;
    private ProcedureEditorView? ProcedureEditor => ProcedureEditorHost.Content as ProcedureEditorView;
    private string? ProcedureEditBlocker() => ProcedureEditor?.HasLocalEdits == true ? PendingProcedureMessage : null;

    private void InitializeProcedureEditor()
    {
        WorkspaceTabs.SelectionChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, WorkspaceTabs)) return;
            if (WorkspaceTabs.SelectedIndex == SequenceRouteIndex) QueueProcedureEditorRefresh(reload: true);
            else ProcedureEditor?.CancelSearch();
        };
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AuthoringWorkspaceViewModel.WorkspaceSessionId)
                or nameof(AuthoringWorkspaceViewModel.SelectedProgram)
                or nameof(AuthoringWorkspaceViewModel.LoadingBusy))
            {
                QueueProcedureEditorRefresh();
            }
            else if (e.PropertyName is nameof(AuthoringWorkspaceViewModel.SelectedDataset)
                     or nameof(AuthoringWorkspaceViewModel.OpenTapHomeOverride))
            {
                QueueProcedureEditorRefresh(reload: true);
            }
        };
        QueueProcedureEditorRefresh();
    }

    private void QueueProcedureEditorRefresh(bool reload = false)
    {
        _procedureReloadRequested |= reload;
        if (_procedureRefreshQueued) return;
        _procedureRefreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _procedureRefreshQueued = false;
            var reloadSession = _procedureReloadRequested;
            _procedureReloadRequested = false;
            TryRun(() => RefreshProcedureEditor(reload: reloadSession));
        }, DispatcherPriority.Loaded);
    }

    private void RefreshProcedureEditor(bool reset = false, bool reload = false)
    {
        if (_ownerClosed || _viewModel.LoadingBusy) return;
        var draft = _viewModel.SelectedProgram;
        if (_procedureWorkspaceId != _viewModel.WorkspaceSessionId || _procedureBase?.PlanId != draft?.PlanId
            || (ProcedureEditor is not null && draft?.ImportedPlanXml is null))
        {
            _procedureWorkspaceId = _viewModel.WorkspaceSessionId;
            _procedureBase = null;
            ProcedureEditorHost.Content = null;
        }

        if (WorkspaceTabs.SelectedIndex != SequenceRouteIndex || draft?.ImportedPlanXml is null) return;
        if (!reset && ProcedureEditor?.HasLocalEdits == true) return;
        if (!reset && !reload && ReferenceEquals(_procedureBase, draft)) return;

        var session = _viewModel.OpenProcedureEditor();
        var editor = ProcedureEditor ?? new ProcedureEditorView(ApplyInlineProcedure, () => RefreshProcedureEditor(reset: true));
        editor.LoadSession(session, _viewModel.SelectedDataset, _viewModel.CanEditProgramSettings);
        _procedureBase = draft;
        ProcedureEditorHost.Content = editor;
    }

    private void ApplyInlineProcedure(ProgramDraft edited)
    {
        if (_procedureBase is not { } original) return;
        _viewModel.ApplyProcedureEdit(original, edited);
        RefreshProcedureEditor(reset: true);
        ProcedureEditor?.ShowStatus("Procedure draft updated. Use Save all to write it to disk.");
    }

    private bool ReturnToPendingProcedure()
    {
        if (ProcedureEditBlocker() is not { } message) return false;
        WorkspaceTabs.SelectedIndex = SequenceRouteIndex;
        ProcedureEditor?.ShowStatus(message);
        return true;
    }

    private void OnShowProcedure(object? sender, RoutedEventArgs e)
    {
        CommitFocusedEditor();
        WorkspaceTabs.SelectedIndex = SequenceRouteIndex;
        Dispatcher.UIThread.Post(() =>
        {
            if (WorkspaceTabs.SelectedIndex == SequenceRouteIndex) ProcedureEditor?.FocusItems();
        }, DispatcherPriority.Loaded);
    }
}
