namespace HardwareTest.Authoring;

public sealed partial class AuthoringWorkspaceViewModel
{
    private AuthoringOperationCoordinator? _workspaceImports;
    private CancellationTokenSource? _workspaceImportCancellation;
    public bool CanCancelWorkspaceImport => _workspaceImportCancellation is { IsCancellationRequested: false };

    public void ConfigureWorkspaceImport(AuthoringChildProcessRunner runner)
    {
        if (_workspaceImports is not null) throw new InvalidOperationException("Workspace import is already configured.");
        _workspaceImports = new AuthoringOperationCoordinator(runner);
    }

    public bool CancelWorkspaceImport()
    {
        if (_workspaceImportCancellation is not { } cancellation) return false;
        if (!cancellation.IsCancellationRequested)
        {
            cancellation.Cancel();
            LoadingStage = "Stopping workspace import…";
            OnPropertyChanged(nameof(CanCancelWorkspaceImport));
        }
        return true;
    }

    public bool LoadingBusy { get; private set => SetField(ref field, value); }
    public string? LoadingStage { get; private set => SetField(ref field, value); }

    public async Task<bool> SelectProgramAsync(string planId, Func<bool>? ownerIsCurrent = null)
    {
        if (LoadingBusy || Workspace is null ||
            string.Equals(SelectedProgram?.PlanId, planId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!Programs.Any(program => string.Equals(program.PlanId, planId, StringComparison.OrdinalIgnoreCase))) return false;
        ownerIsCurrent ??= () => true;
        if (!ownerIsCurrent()) return false;
        var session = WorkspaceSessionId;
        LoadingStage = $"Loading test program {planId}…";
        LoadingBusy = true;
        try
        {
            // Yield so the loading state is rendered before publishing selection. Recordings
            // belong to the workspace cache; switching programs must not reread their files.
            await Task.Yield();
            var datasets = CachedWorkspaceDatasets;
            if (!ownerIsCurrent() || session != WorkspaceSessionId) return false;
            _openingDatasets = datasets;
            try { SelectProgram(planId); }
            finally { _openingDatasets = null; }
            await Task.WhenAll(WaitForPreviewAsync(), WaitForMovementAvailabilityAsync(), WaitForRecipeAvailabilityAsync());
            return ownerIsCurrent() && session == WorkspaceSessionId;
        }
        finally
        {
            LoadingBusy = false;
            LoadingStage = null;
        }
    }

    /// Prepare detached drafts away from the UI thread, then publish them on the caller's context.
    /// A failed load or an obsolete owner leaves the current workspace and its edits intact.
    public async Task<bool> OpenAsync(string root, bool discardUnsavedChanges = false, Func<bool>? ownerIsCurrent = null)
    {
        if (LoadingBusy) return false;
        if (HasUnsavedChanges && !discardUnsavedChanges)
            throw new AuthoringWorkspaceException("Save edited programs before opening a workspace, or explicitly discard them.");
        ownerIsCurrent ??= () => true;
        if (!ownerIsCurrent()) return false;
        var session = WorkspaceSessionId;
        var home = Prefs.OpenTapHomeOverride;
        var coordinator = _workspaceImports;
        using var import = coordinator is null ? null : new CancellationTokenSource();
        var token = import?.Token ?? CancellationToken.None;
        _workspaceImportCancellation = import;
        LoadingStage = "Loading workspace and test programs…";
        LoadingBusy = true;
        OnPropertyChanged(nameof(CanCancelWorkspaceImport));
        try
        {
            PreparedAuthoringWorkspace prepared;
            if (coordinator is null)
            {
                prepared = await Task.Run(() => PrepareOpen(root, home));
            }
            else
            {
                if (coordinator.HasPendingCleanup) await coordinator.StopAsync();
                var result = await coordinator.RunAsync(AuthoringOperationKind.ImportWorkspace, root, home: home,
                    cancellationToken: token);
                var imported = result.ImportedWorkspace ?? throw new InvalidDataException("Workspace import did not return a draft.");
                prepared = await Task.Run(() => PrepareOpen(imported.Restore(), home), token);
            }
            token.ThrowIfCancellationRequested();
            if (!ownerIsCurrent() || session != WorkspaceSessionId || home != Prefs.OpenTapHomeOverride) return false;
            _workspaceImportCancellation = null;
            OnPropertyChanged(nameof(CanCancelWorkspaceImport));
            LoadingStage = "Preparing the test editor…";
            CommitOpen(prepared, discardUnsavedChanges);
            var openedSession = WorkspaceSessionId;
            do
            {
                await Task.WhenAll(WaitForPreviewAsync(), WaitForEnvironmentInspectionAsync(),
                    WaitForBuildInspectionAsync(), WaitForEditingIssuesAsync(),
                    WaitForMovementAvailabilityAsync(), WaitForRecipeAvailabilityAsync());
                if (openedSession != WorkspaceSessionId || _previewOwner?.Invoke() == false) return false;
                // Environment publication can invalidate preview and issue snapshots after
                // their previous idle tasks completed. Await the latest generation as well.
            } while (EnvironmentInspectionPending || BuildInspectionBusy || EditingIssuesBusy || PreviewBusy
                || !WaitForMovementAvailabilityAsync().IsCompleted || !WaitForRecipeAvailabilityAsync().IsCompleted);
            // The original owner predicate may intentionally include the previous session.
            // Commit replaced it; desktop pipeline ownership now guards the new session.
            return openedSession == WorkspaceSessionId && _previewOwner?.Invoke() != false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (ownerIsCurrent()) Status = "Workspace import cancelled.";
            return false;
        }
        finally
        {
            _workspaceImportCancellation = null;
            OnPropertyChanged(nameof(CanCancelWorkspaceImport));
            LoadingBusy = false;
            LoadingStage = null;
        }
    }
}
