namespace HardwareTest.Authoring;

public sealed partial class AuthoringWorkspaceViewModel
{
    private sealed record RecordingChoice(Guid Session, string PlanId, string Path, string? RunId);
    private RecordingChoice? _selectedRecordingChoice;
    private bool _refreshingDatasets;
    private Guid _workspaceDatasetsSession;
    private IReadOnlyList<RunDataset> _workspaceDatasets = [];

    internal IReadOnlyList<RunDataset> CachedWorkspaceDatasets
        => _workspaceDatasetsSession == WorkspaceSessionId ? _workspaceDatasets : [];

    public bool HasRecordings => DatasetItems.Count > 0;
    public string PreviewDataSourceLabel => _previewDispatch is not null ? CachedPreview.SourceLabel
        : SelectedDataset is { } dataset ? $"Recording: {dataset.Run.RunId}" : "Example data (simulated)";
    public string PreviewSourceKind => PreviewBusy ? "Updating preview"
        : PreviewDataSourceLabel.StartsWith("Recording: ", StringComparison.Ordinal) ? "Recording"
        : PreviewDataSourceLabel == "Example data (simulated)" ? "Example data" : "Preview data";
    public string PreviewSourceName => PreviewBusy ? "Preparing the selected data source…"
        : PreviewDataSourceLabel.StartsWith("Recording: ", StringComparison.Ordinal)
            ? string.IsNullOrWhiteSpace(PreviewDataSourceLabel["Recording: ".Length..]) ? "Unnamed recording" : PreviewDataSourceLabel["Recording: ".Length..]
        : PreviewDataSourceLabel == "Example data (simulated)" ? "Simulated values" : PreviewDataSourceLabel;

    private bool MatchesRecordingChoice(RunDataset dataset)
        => _selectedRecordingChoice is { } choice && choice.Session == WorkspaceSessionId
            && string.Equals(choice.PlanId, SelectedProgram?.PlanId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(choice.PlanId, dataset.Run.PlanId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(choice.Path, dataset.Path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            && string.Equals(choice.RunId, dataset.Run.RunId, StringComparison.OrdinalIgnoreCase);

    public void SelectDataset(int index)
    {
        if (_refreshingDatasets) return;
        var count = Datasets.Count;
        var clamped = count == 0 || index < 0 ? -1 : Math.Clamp(index, 0, count - 1);
        _selectedRecordingChoice = clamped < 0 ? null : new RecordingChoice(
            WorkspaceSessionId, Datasets[clamped].Run.PlanId, Datasets[clamped].Path, Datasets[clamped].Run.RunId);
        if (!SetField(ref _selectedDatasetIndex, clamped, nameof(SelectedDatasetIndex)))
        {
            OnPropertyChanged(nameof(SelectedDataset));
            RaiseEditorProperties();
            return;
        }

        OnPropertyChanged(nameof(SelectedDataset));
        RaiseEditorProperties();
    }

    private void RefreshDatasets()
    {
        _refreshingDatasets = true;
        try
        {
            var all = _openingDatasets ?? (_previewDispatch is not null ? CachedWorkspaceDatasets
                : Workspace is null ? [] : RunDatasetCatalog.List(Workspace));
            _workspaceDatasets = all;
            _workspaceDatasetsSession = WorkspaceSessionId;
            var planId = SelectedProgram?.PlanId;
            Datasets = string.IsNullOrWhiteSpace(planId)
                ? []
                : all.Where(dataset =>
                        string.Equals(dataset.Run.PlanId, planId, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
            DatasetItems = Datasets.Select(FormatDataset).ToArray();
            _selectedDatasetIndex = Datasets.ToList().FindIndex(MatchesRecordingChoice);
            if (_selectedDatasetIndex < 0) _selectedRecordingChoice = null;
            OnPropertyChanged(nameof(Datasets));
            OnPropertyChanged(nameof(DatasetItems));
            OnPropertyChanged(nameof(HasRecordings));
            OnPropertyChanged(nameof(SelectedDatasetIndex));
            OnPropertyChanged(nameof(SelectedDataset));
        }
        finally { _refreshingDatasets = false; }
    }

    /// Explicitly reload external recording changes; ordinary selection and edits use
    /// the validated workspace cache instead of traversing and parsing every run.json.
    public async Task<bool> RefreshRecordingsAsync(Func<bool>? ownerIsCurrent = null)
    {
        if (LoadingBusy || Workspace is not { } workspace) return false;
        ownerIsCurrent ??= () => true;
        if (!ownerIsCurrent()) return false;
        var session = WorkspaceSessionId;
        var descriptor = RecordingWorkspaceDescriptor(workspace);
        LoadingStage = "Refreshing recordings…";
        LoadingBusy = true;
        try
        {
            var recordings = await Task.Run(() => RunDatasetCatalog.List(descriptor));
            if (!ownerIsCurrent() || session != WorkspaceSessionId) return false;
            _openingDatasets = recordings;
            try { RefreshDatasets(); }
            finally { _openingDatasets = null; }
            RaiseEditorProperties();
            return true;
        }
        finally { LoadingBusy = false; LoadingStage = null; }
    }

    private static AuthoringWorkspace RecordingWorkspaceDescriptor(AuthoringWorkspace workspace)
        => new(workspace.Root, new AuthoringManifest { RecordingsDirectory = workspace.Manifest.RecordingsDirectory }, []);

    private void AcceptImportedRecording(RunDataset imported)
    {
        _workspaceDatasets = CachedWorkspaceDatasets.Append(imported)
            .OrderBy(dataset => dataset.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        _workspaceDatasetsSession = WorkspaceSessionId;
        _openingDatasets = _workspaceDatasets;
        try { RefreshDatasets(); }
        finally { _openingDatasets = null; }
        SelectDataset(Datasets.ToList().FindIndex(dataset => dataset.Path == imported.Path));
    }

    private static string FormatDataset(RunDataset dataset)
    {
        var id = string.IsNullOrWhiteSpace(dataset.Run.RunId)
            ? Path.GetFileName(Path.GetDirectoryName(dataset.Path)) ?? "run"
            : dataset.Run.RunId;
        var label = string.IsNullOrWhiteSpace(dataset.Run.DutSerial)
            ? id
            : $"{id} ({dataset.Run.DutSerial})";
        if (dataset.Identity?.IsDiagnosticSelection == true) label += " · diagnostic selection";
        return label + (dataset.Run.IsSchemaReadOnly ? " · read-only" : string.Empty);
    }

}
