namespace HardwareTest.Authoring;

public sealed partial class AuthoringWorkspaceViewModel
{
    private readonly Dictionary<string, AuthoringDocumentSession> _documents = new(StringComparer.OrdinalIgnoreCase);
    private readonly AuthoringWorkspaceHistory _workspaceHistory = new();
    private string? _savedManifestIdentity;
    private bool _catalogTransaction;

    public AuthoringDocumentSession? SelectedDocument
        => SelectedProgram is { } draft && _documents.TryGetValue(draft.PlanId, out var session) ? session : null;
    public bool CanUndo => Workspace is { IsReadOnly: false } && SelectedDocument?.CanUndo == true && PresentedDocumentMatchesSession();
    public bool CanRedo => Workspace is { IsReadOnly: false } && SelectedDocument?.CanRedo == true && PresentedDocumentMatchesSession();
    public bool CanUndoWorkspace => Workspace is { IsReadOnly: false } && _workspaceHistory.HasUndo && _workspaceHistory.CanUndo(CaptureWorkspace());
    public bool CanRedoWorkspace => Workspace is { IsReadOnly: false } && _workspaceHistory.HasRedo && _workspaceHistory.CanRedo(CaptureWorkspace());
    public string WorkspaceHistoryHint => "Workspace Undo/Redo restores a catalog operation and its affected programs together. Intervening edits must be undone first.";
    public IReadOnlyList<AuthoringEditingIssue> EditingIssues
    {
        get
        {
            if (_editingIssueDispatch is not null) return field;
            var inspection = HardwareInspection;
            return Programs.SelectMany(draft => AuthoringIssueService.GetIssues(draft, inspection.Home, inspection.Error, Workspace?.Manifest.Dependencies.Select(d => d.Package).ToArray())).ToArray();
        }

        private set;
    } = [];

    public void Undo()
    {
        EnsureWritableWorkspace("undo a program edit");
        var session = SelectedDocument ?? throw new AuthoringWorkspaceException("Select a program before Undo.");
        EnsurePresentedHistoryCurrent();
        _ = session.Undo();
        PresentSession(session);
    }

    public void Redo()
    {
        EnsureWritableWorkspace("redo a program edit");
        var session = SelectedDocument ?? throw new AuthoringWorkspaceException("Select a program before Redo.");
        EnsurePresentedHistoryCurrent();
        _ = session.Redo();
        PresentSession(session);
    }

    public void UndoWorkspace()
    {
        EnsureWritableWorkspace("undo a workspace catalog operation");
        RestoreWorkspace(_workspaceHistory.Undo(CaptureWorkspace()));
    }

    public void RedoWorkspace()
    {
        EnsureWritableWorkspace("redo a workspace catalog operation");
        RestoreWorkspace(_workspaceHistory.Redo(CaptureWorkspace()));
    }

    private bool PresentedDocumentMatchesSession()
        => SelectedProgram is { } draft && SelectedDocument is { } session
            && session.Snapshot.ContentEquals(AuthoringDocumentSnapshot.Capture(draft));

    private void EnsurePresentedHistoryCurrent()
    {
        if (!PresentedDocumentMatchesSession())
            throw new AuthoringWorkspaceException("Program content changed outside its edit history; save or reopen it before restoring history.");
    }

    private void PresentSession(AuthoringDocumentSession session)
    {
        var draft = session.Draft;
        Programs = Programs.Select(p => string.Equals(p.PlanId, draft.PlanId, StringComparison.OrdinalIgnoreCase) ? draft : p).ToArray();
        _selectedProgram = draft;
        _selectedSequenceKey = null;
        OnPropertyChanged(nameof(SelectedProgram));
        RefreshMeasurePresentation();
        RestoreNodeSelection(session.SelectedNodeId);
        RaiseSidecarProperties();
        RecomputeDocumentDirty();
        InvalidateContractFindings();
    }

    private void RestoreNodeSelection(Guid? nodeId)
    {
        if (nodeId is null) return;
        var index = SequenceItems.ToList().FindIndex(row => row.NodeId == nodeId);
        if (index >= 0) SelectSequence(index);
    }

    private void RememberNodeSelection()
    {
        if (SelectedDocument is { } session) session.SelectedNodeId = SelectedSequence?.NodeId;
    }

    private (string? Manifest, string? Source) _catalogPublicationVersions;

    private void InitializeDocuments(PreparedAuthoringWorkspace prepared)
    {
        _catalogPublicationVersions = prepared.CatalogVersions;
        _importedPlanHashes.Clear();
        foreach (var pair in prepared.ImportedPlanHashes) _importedPlanHashes[pair.Key] = pair.Value;
        _documents.Clear();
        _workspaceHistory.Clear();
        for (var index = 0; index < prepared.Documents.Count; index++)
            _documents.Add(prepared.Programs[index].PlanId, prepared.Documents[index]);
        Programs = prepared.Programs;
        _savedManifestIdentity = ManifestIdentity();
    }

    private bool CommitDocument(ProgramDraft draft, string description = "Edit program", bool procedureEdit = false)
    {
        EnsureWritableWorkspace("edit a program");
        if (!_documents.TryGetValue(draft.PlanId, out var session))
            throw new AuthoringWorkspaceException($"Program '{draft.PlanId}' no longer exists in this session.");
        var proposed = AuthoringDocumentSnapshot.Capture(draft);
        if (session.Snapshot.ContentEquals(proposed)) return false;
        if (session.Draft.ImportedPlanXml is not null && !procedureEdit && session.Snapshot.PlanIdentity != proposed.PlanIdentity)
            throw new AuthoringWorkspaceException("Use the procedure editor to edit plugin-owned steps and their resources.");
        if (_catalogTransaction)
        {
            session.RestoreExternal(draft, session.SelectedNodeId);
            InvalidateContractFindings();
            return true;
        }
        var changed = session.ApplyEdit(description, _ => draft);
        if (changed) InvalidateContractFindings();
        return changed;
    }

    private void InvalidateContractFindings()
    {
        _findingRevision++;
        RequestBuildInspection();
        _lastFindingCheckStale = true;
        OnPropertyChanged(nameof(IssuesCheckState));
        Findings = [];
        FindingRows = FindingRows.Select(row => row with { IsStale = true }).ToArray();
        OnPropertyChanged(nameof(IssuesSummary));
    }

    private void RecomputeDocumentDirty()
    {
        ObserveContentDirty();
        OnPropertyChanged(nameof(WorkspaceCatalogDirty));
        RefreshDirtyState();
        RaiseHistoryProperties();
        OnPropertyChanged(nameof(EditingIssues));
        OnPropertyChanged(nameof(IssuesSummary));
        ScheduleRecovery();
    }

    private void ObserveContentDirty()
    {
        _dirtyPlans.Clear();
        _dirtySidecars.Clear();
        foreach (var draft in Programs)
        {
            if (!_documents.TryGetValue(draft.PlanId, out var session)) continue;
            var (PlanDirty, SidecarDirty) = session.GetDirtyState(draft);
            if (PlanDirty) _ = _dirtyPlans.Add(draft.PlanId);
            if (SidecarDirty) _ = _dirtySidecars.Add(draft.PlanId);
        }
        _workspaceCatalogDirty = Workspace is not null && ManifestIdentity() != _savedManifestIdentity;
    }

    private void RaiseHistoryProperties()
    {
        OnPropertyChanged(nameof(SelectedDocument));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(CanUndoWorkspace));
        OnPropertyChanged(nameof(CanRedoWorkspace));
    }

    private string? ManifestIdentity() => Workspace is null ? null : System.Text.Json.JsonSerializer.Serialize(
        Workspace.Manifest, AuthoringJsonContext.Default.AuthoringManifest);

    private AuthoringWorkspaceState CaptureWorkspace()
        => AuthoringWorkspaceState.Capture(Workspace!.Manifest, Programs);

    private void RestoreWorkspace(AuthoringWorkspaceState state)
    {
        InvalidateContractFindings();
        var selected = SelectedProgram?.PlanId;
        RememberNodeSelection();
        Workspace = Workspace! with { Manifest = state.Manifest };
        Programs = state.Drafts;
        foreach (var draft in Programs)
            _documents[draft.PlanId].RestoreExternal(draft, _documents[draft.PlanId].SelectedNodeId);
        _selectedProgram = Programs.FirstOrDefault(p => string.Equals(p.PlanId, selected, StringComparison.OrdinalIgnoreCase));
        OnPropertyChanged(nameof(SelectedProgram));
        RefreshMeasurePresentation();
        RestoreNodeSelection(SelectedDocument?.SelectedNodeId);
        RaiseSidecarProperties();
        RecomputeDocumentDirty();
        RefreshPackPreview();
    }

    private void RunCatalogEdit(string description, Action edit)
    {
        EnsureWritableWorkspace("edit workspace catalogs");
        var before = CaptureWorkspace();
        _catalogTransaction = true;
        try
        {
            edit();
            if (_workspaceHistory.Commit(description, before, CaptureWorkspace())) InvalidateContractFindings();
        }
        catch
        {
            if (!before.ContentEquals(CaptureWorkspace())) RestoreWorkspace(before);
            throw;
        }
        finally
        {
            _catalogTransaction = false;
            RecomputeDocumentDirty();
        }
    }
}
