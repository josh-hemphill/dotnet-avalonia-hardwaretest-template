namespace HardwareTest.Authoring;

/// A prospective session whose file-backed presentation has loaded before replacement.
public sealed class PreparedAuthoringWorkspace
{
    internal PreparedAuthoringWorkspace(DraftWorkspace draft, WorkspacePackPreview packPreview, IReadOnlyList<RunDataset> datasets)
    {
        Draft = draft;
        PackPreview = packPreview;
        Datasets = datasets;
        ImportedPlanHashes = draft.Files.TapPlanPaths.ToDictionary(path => Path.GetFileNameWithoutExtension(path),
            path => draft.LoadedCompiledInputs.TryGetValue(Path.GetFullPath(path), out var loaded) ? loaded.Plan
                : AuthoringDocumentStore.ComputeHash(path), StringComparer.OrdinalIgnoreCase);
        SourceState = AuthoringWorkspaceViewModel.PrepareSourceState(draft.Files, draft.Programs, draft.MeasureSectionMigrations,
            draft.LoadedCompiledInputs);
        foreach (var (path, initial) in draft.LoadedCompiledInputs)
        {
            if (!initial.Matches(CompiledAuthoringInputs.Capture(path, draft.Files.Manifest)))
                throw new AuthoringWorkspaceException($"Compiled inputs for '{Path.GetFileNameWithoutExtension(path)}' changed while the workspace was loading. Reopen the workspace to load the current inputs.");
        }
        CatalogVersions = new AuthoringDocumentStore(draft.Files.Root).CatalogVersions();
        if (draft.LoadedCatalogVersions is { } loaded && loaded != CatalogVersions)
            throw new AuthoringWorkspaceException("The workspace catalog changed while it was loading. Reopen the workspace to load the current catalog.");
        // Loading and metadata assessment are separate file reads. Never publish an
        // earlier draft paired with a newer source revision or saved baseline.
        foreach (var program in draft.Programs)
        {
            if ((draft.LoadedSourceHashes.TryGetValue(program.PlanId, out var loadedHash)
                    && loadedHash != SourceState.SourceHashes.GetValueOrDefault(program.PlanId))
                || (SourceState.Sources.TryGetValue(program.PlanId, out var source)
                    && !AuthoringDocumentSnapshot.Capture(program).ContentEquals(AuthoringDocumentSnapshot.Capture(source.ToDraft()))))
            {
                throw new AuthoringWorkspaceException($"Authoring source for '{program.PlanId}' changed while the workspace was loading. Reopen the workspace to load the current source; the existing session is unchanged.");
            }
        }
        Documents = draft.Programs.Select(program => new AuthoringDocumentSession(program,
            isSaved: true, isReadOnly: draft.Files.IsReadOnly,
            revision: SourceState.Sources.GetValueOrDefault(program.PlanId)?.Revision ?? 0)).ToArray();
        Programs = Documents.Select(document => document.Draft).ToArray();
    }
    internal (string? Manifest, string? Source) CatalogVersions { get; }

    private int _consumed;
    internal void Consume()
    {
        if (Interlocked.Exchange(ref _consumed, 1) != 0)
            throw new AuthoringWorkspaceException("This prepared workspace has already been opened. Prepare it again before opening another session.");
    }
    internal AuthoringWorkspaceViewModel.PreparedSourceState SourceState { get; }
    internal IReadOnlyDictionary<string, string?> ImportedPlanHashes { get; }
    internal IReadOnlyList<AuthoringDocumentSession> Documents { get; }
    internal IReadOnlyList<ProgramDraft> Programs { get; }
    internal DraftWorkspace Draft { get; }
    internal WorkspacePackPreview PackPreview { get; }
    internal IReadOnlyList<RunDataset> Datasets { get; }
}

public sealed record DirtyProgramSummary(string PlanId, bool PlanDirty, bool SidecarDirty);
public sealed record ProgramSaveFailure(string PlanId, string Message);
public sealed record SaveAllResult(IReadOnlyList<string> SavedProgramIds, IReadOnlyList<ProgramSaveFailure> Failures)
{
    public bool Succeeded => Failures.Count == 0 && WorkspaceCatalogFailure is null && !HasUnsavedChanges;
    public bool WorkspaceCatalogSaved { get; init; }
    public string? WorkspaceCatalogFailure { get; init; }
    public bool HasUnsavedChanges { get; init; }
}

public sealed partial class AuthoringWorkspaceViewModel
{
    public IReadOnlyList<DirtyProgramSummary> DirtyPrograms => DirtyProgramIds
        .Select(id => new DirtyProgramSummary(id, _dirtyPlans.Contains(id), _dirtySidecars.Contains(id))).ToArray();
    internal Action<string, string>? WorkspaceManifestReplacement { get; set; }
    internal Action<string, string>? WorkspaceSourceReplacement { get; set; }
    private bool _workspaceCatalogDirty;

    public bool WorkspaceCatalogDirty
    {
        get => _workspaceCatalogDirty;
        private set => SetField(ref _workspaceCatalogDirty, value);
    }
    public string? WorkspaceCatalogSaveFailure
    {
        get;
        private set => SetField(ref field, value);
    }
    public IReadOnlyList<string> UnsavedChangesSummary => DirtyPrograms
        .Select(p => $"Program '{p.PlanId}' ({(p.PlanDirty ? "plan and sidecar" : "sidecar")})")
        .Concat(WorkspaceCatalogDirty ? ["Workspace catalog changes (Save All required)"] : []).ToArray();

    private readonly Dictionary<string, string> _saveCompilationWarnings = new(StringComparer.OrdinalIgnoreCase);
    private string? _saveEnvironmentPreviewWarning;
    private bool _savePreviewHasHomePathWarning;
    private bool _savePreviewAwaitingInspection;
    private void RefreshDeferredSavePreviewWarning()
    {
        if (!_savePreviewAwaitingInspection) { ClearResolvedHomePreviewWarning(); return; }
        _savePreviewAwaitingInspection = false;
        var previous = _saveEnvironmentPreviewWarning;
        _savePreviewHasHomePathWarning = EnvironmentPathError is not null;
        _saveEnvironmentPreviewWarning = EnvironmentPathError is { } pathError
            ? $"Packaging preview could not refresh because the OpenTAP home setting is invalid: {pathError}" : null;
        UpdateSavePreviewWarning();
        if (previous is not null && Error is { } current)
        {
            Error = current == previous ? null : current.Replace(Environment.NewLine + previous, string.Empty, StringComparison.Ordinal)
                .Replace(previous + Environment.NewLine, string.Empty, StringComparison.Ordinal);
        }

        if (_saveEnvironmentPreviewWarning is { } warning && Error?.Contains(warning, StringComparison.Ordinal) != true)
            Error = string.IsNullOrEmpty(Error) ? warning : Error + Environment.NewLine + warning;
    }
    private void ClearResolvedHomePreviewWarning()
    {
        if (EnvironmentInspectionPending || !_savePreviewHasHomePathWarning || EnvironmentPathError is not null) return;
        var previous = _saveEnvironmentPreviewWarning;
        _saveEnvironmentPreviewWarning = null; _savePreviewHasHomePathWarning = false;
        UpdateSavePreviewWarning();
        if (previous is not null && Error is { } error)
        {
            Error = error == previous ? null : error.Replace(Environment.NewLine + previous, string.Empty, StringComparison.Ordinal)
                .Replace(previous + Environment.NewLine, string.Empty, StringComparison.Ordinal);
        }
    }
    private void UpdateSavePreviewWarning()
    {
        foreach (var id in _saveCompilationWarnings.Keys.ToArray())
        {
            if (!_sourceDocuments.TryGetValue(id, out var source) || !source.RequiresCompilation)
                _ = _saveCompilationWarnings.Remove(id);
        }

        var warnings = _saveCompilationWarnings.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => $"{pair.Key}: {pair.Value}")
            .Concat(_saveEnvironmentPreviewWarning is { } environmentWarning ? [environmentWarning] : []).Distinct().ToArray();
        SavePreviewWarning = warnings.Length == 0 ? null : string.Join(Environment.NewLine, warnings);
    }
    private void ResetSavePreviewWarnings()
    {
        _savePreviewAwaitingInspection = false;
        _saveCompilationWarnings.Clear(); _saveEnvironmentPreviewWarning = null; _savePreviewHasHomePathWarning = false; SavePreviewWarning = null;
    }
    public string? SavePreviewWarning
    {
        get;
        private set => SetField(ref field, value);
    }
    public SaveAllResult? LastSaveAllResult { get; private set; }
    public IReadOnlyList<string> SaveAllResults => LastSaveAllResult is { } result
        ? result.SavedProgramIds.Select(id => $"Saved {id}")
            .Concat(result.Failures.Select(failure => $"{failure.PlanId}: {failure.Message}"))
            .Concat(result.WorkspaceCatalogSaved ? ["Saved workspace catalog"] : [])
            .Concat(result.WorkspaceCatalogFailure is { } catalogFailure ? [$"Workspace catalog: {catalogFailure}"] : []).ToArray() : [];

    public static string PersistenceError(Exception error)
    {
        var message = error.Message;
        if (error.Data["AuthoringRecoveryBackups"] is string[] backups)
            message += $" Recovery backups: {string.Join(", ", backups)}. {error.Data["AuthoringRecoveryAction"]}";
        return message;
    }

    public void SaveProgram(string planId) => SaveProgramWithPreview(planId, forcePlan: false, sidecarOnly: false);

    public SaveAllResult SaveAll()
    {
        var saved = new List<string>();
        var failures = new List<ProgramSaveFailure>();
        var verificationWarnings = new List<string>();
        var procedureExports = _uncompiledDocuments.Where(id => !_compiledConflicts.Contains(id)
            && _sourceDocuments.GetValueOrDefault(id)?.ImportedPlanXml is not null);
        var dirtyPrograms = DirtyProgramIds.Concat(_measureSectionMigrations).Concat(procedureExports)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var canPublish = true;
        WorkspaceCatalogSaveFailure = null;
        if (dirtyPrograms.Length > 0 || WorkspaceCatalogDirty || HasCurrentFindingCheck)
        {
            try { VerifySavedInputsForSave(dirtyPrograms); }
            catch (Exception ex)
            {
                canPublish = false;
                foreach (var id in dirtyPrograms) failures.Add(new(id, PersistenceError(ex)));
                if (WorkspaceCatalogDirty) WorkspaceCatalogSaveFailure = $"Workspace catalog could not be saved; retry Save All: {PersistenceError(ex)}";
                else if (dirtyPrograms.Length == 0) failures.Add(new("Workspace", PersistenceError(ex)));
            }
        }
        foreach (var id in canPublish ? dirtyPrograms : [])
        {
            try
            {
                var verificationWarning = SaveProgramCore(id, forcePlan: false, sidecarOnly: false);
                saved.Add(id);
                if (verificationWarning is not null) verificationWarnings.Add($"{id}: {verificationWarning}");
            }
            catch (Exception ex) { failures.Add(new(id, PersistenceError(ex))); }
        }
        var catalogSaved = false;
        if (canPublish && WorkspaceCatalogDirty && failures.Count == 0 && DirtyProgramIds.Count == 0)
        {
            try
            {
                EnsureWritableWorkspace("save the workspace catalog");
                var beforeManifestSave = CaptureWorkspace();
                string? publishedManifest = null;
                string? publishedSource = null;
                var store = new AuthoringDocumentStore(Workspace!.Root, new AuthoringAtomicWriter((temporary, destination) =>
                    ReplaceCatalogFile(temporary, destination, _catalogPublicationVersions.Source, ref publishedSource, WorkspaceSourceReplacement)));
                using var publication = store.AcquirePublicationLease();
                if (store.CatalogVersions() != _catalogPublicationVersions)
                    throw new AuthoringWorkspaceException("The saved workspace catalog changed since it was opened. Reopen the workspace to reconcile the catalog. Your edits remain open.");
                var manifestPath = Path.Combine(Workspace.Root, AuthoringWorkspaceLoader.ManifestFileName);
                var sourcePath = store.GetWorkspacePath();
                var manifestBefore = File.ReadAllBytes(manifestPath);
                var sourceBefore = File.Exists(sourcePath) ? File.ReadAllBytes(sourcePath) : null;
                try
                {
                    AuthoringWorkspaceLoader.SaveManifest(Workspace.Root, Workspace.Manifest, (temporary, destination) =>
                        ReplaceCatalogFile(temporary, destination, _catalogPublicationVersions.Manifest, ref publishedManifest, WorkspaceManifestReplacement));
                    store.SaveWorkspace(Workspace.Manifest);
                    if (store.CatalogVersions() != (publishedManifest, publishedSource))
                        throw new AuthoringWorkspaceException("The saved workspace catalog changed during publication.");
                }
                catch (Exception publicationError)
                {
                    bool sourceReconciled;
                    bool manifestReconciled;
                    try
                    {
                        sourceReconciled = RollBackCatalogFile(sourcePath, sourceBefore, _catalogPublicationVersions.Source, publishedSource);
                        manifestReconciled = RollBackCatalogFile(manifestPath, manifestBefore, _catalogPublicationVersions.Manifest, publishedManifest);
                    }
                    catch (Exception rollbackError)
                    {
                        throw new AuthoringWorkspaceException($"Catalog rollback failed after publication failed. Preserve the catalog backups. {rollbackError.Message}", publicationError);
                    }
                    if (!sourceReconciled || !manifestReconciled)
                        throw new AuthoringWorkspaceException("The saved workspace catalog changed during publication. Newer files were retained. Reopen the workspace to reconcile the catalog. Your edits remain open.", publicationError);
                    throw;
                }
                _catalogPublicationVersions = (publishedManifest, publishedSource);
                _workspaceHistory.RebaseCurrent(beforeManifestSave, CaptureWorkspace());
                _savedManifestIdentity = ManifestIdentity();
                WorkspaceCatalogDirty = false;
                catalogSaved = true;
            }
            catch (Exception ex) { WorkspaceCatalogSaveFailure = $"Workspace catalog could not be saved; retry Save All: {ex.Message}"; }
        }
        RefreshDirtyState();
        RefreshSavePreview();
        var result = new SaveAllResult(saved.ToArray(), failures.ToArray())
        {
            HasUnsavedChanges = HasUnsavedChanges,
            WorkspaceCatalogSaved = catalogSaved,
            WorkspaceCatalogFailure = WorkspaceCatalogSaveFailure,
        };
        LastSaveAllResult = result;
        OnPropertyChanged(nameof(LastSaveAllResult));
        OnPropertyChanged(nameof(SaveAllResults));
        Status = $"Saved {saved.Count} program(s){(catalogSaved ? " and workspace catalog" : "")}; {failures.Count + (WorkspaceCatalogSaveFailure is null ? 0 : 1)} failure(s)";
        var messages = failures.Select(f => $"{f.PlanId}: {f.Message}")
            .Concat(WorkspaceCatalogSaveFailure is { } catalogFailure ? [catalogFailure] : [])
            .Concat(SavePreviewWarning is { } warning ? [warning] : [])
            .Concat(verificationWarnings).ToArray();
        Error = messages.Length == 0 ? null : string.Join(Environment.NewLine, messages);
        return result;
    }

    public void Apply() => SaveProgramWithPreview(SelectedProgram?.PlanId
        ?? throw new AuthoringWorkspaceException("Select a program before applying."), forcePlan: true, sidecarOnly: false);

    public void SaveSidecar() => SaveProgramWithPreview(SelectedProgram?.PlanId
        ?? throw new AuthoringWorkspaceException("Select a program before saving."), forcePlan: false, sidecarOnly: true);

    private void SaveProgramWithPreview(string planId, bool forcePlan, bool sidecarOnly)
    {
        var verificationWarning = SaveProgramCore(planId, forcePlan, sidecarOnly);
        RefreshSavePreview();
        var warnings = new[] { SavePreviewWarning, verificationWarning }.OfType<string>().ToArray();
        Error = warnings.Length == 0 ? null : string.Join(Environment.NewLine, warnings);
    }

    private void RefreshSavePreview()
    {
        try
        {
            RefreshPackPreview();
            if (EnvironmentInspectionPending)
            {
                _savePreviewAwaitingInspection = true;
                UpdateSavePreviewWarning();
                return;
            }
            _savePreviewHasHomePathWarning = EnvironmentPathError is not null;
            _saveEnvironmentPreviewWarning = EnvironmentPathError is { } pathError ? $"Packaging preview could not refresh because the OpenTAP home setting is invalid: {pathError}" : null;
        }
        catch (Exception ex)
        {
            _savePreviewHasHomePathWarning = false;
            _saveEnvironmentPreviewWarning = $"Packaging preview could not refresh. Check the OpenTAP home setting and workspace paths, then retry: {ex.Message}";
        }
        UpdateSavePreviewWarning();
    }

    private string? SaveProgramCore(string planId, bool forcePlan, bool sidecarOnly)
    {
        VerifySavedInputsForSave([planId]);
        string? verificationWarning;
        try { PublishProgramCore(planId, forcePlan, sidecarOnly); }
        finally { verificationWarning = InvalidateFindingsAfterSave(); }
        return verificationWarning;
    }

    private void PublishProgramCore(string planId, bool forcePlan, bool sidecarOnly)
    {
        var workspace = Workspace ?? throw new AuthoringWorkspaceException("Open a workspace before saving.");
        if (workspace.IsReadOnly) throw new AuthoringWorkspaceException("Workspace is read-only; cannot save.");
        var draft = Programs.FirstOrDefault(p => string.Equals(p.PlanId, planId, StringComparison.OrdinalIgnoreCase))
            ?? throw new AuthoringWorkspaceException($"Unknown program '{planId}'.");
        var existing = TryExistingTapPlanPath(planId);
        var path = existing ?? ResolveTapPlanPath(planId);
        var (PlanDirty, SidecarDirty) = _documents[planId].GetDirtyState(draft);
        var baseline = _sourceDocuments.GetValueOrDefault(planId) ?? _compiledOnlyBaselines.GetValueOrDefault(planId);
        var savePlan = !sidecarOnly && (forcePlan || PlanDirty || existing is null || baseline?.RequiresCompilation == true);
        if (sidecarOnly && existing is null) throw new AuthoringWorkspaceException($"No TapPlan path for '{planId}'.");
        var store = new AuthoringDocumentStore(workspace.Root);
        using var publication = store.AcquirePublicationLease();
        RequireCurrentSource(store, planId, restoreRetainedSource: existing is not null
            && baseline?.RequiresCompilation == true && _uncompiledDocuments.Contains(planId));
        RequireCurrentSharedTables(workspace, baseline, path);
        _ = store.ValidatePath(path);
        _ = store.ValidatePath(PlanCompiler.SidecarPath(path));
        if (baseline is not null && CompiledChanged(baseline)) _ = _compiledConflicts.Add(planId);
        // Publish authoring content independently of deployment readiness.
        var document = AuthoringDocumentDto.FromDraft(draft, _documents[planId].Revision,
            compiledPlanHash: baseline?.CompiledPlanHash ?? AuthoringDocumentStore.ComputeHash(existing),
            compiledSidecarHash: baseline?.CompiledSidecarHash ?? AuthoringDocumentStore.ComputeHash(existing is null ? null : PlanCompiler.SidecarPath(existing)));
        document.CompiledAssetHashes = baseline?.CompiledAssetHashes ?? ProcedureAssetFiles.Hashes(draft.ImportedData.Keys, existing);
        document.RequiresCompilation = savePlan || sidecarOnly || PlanDirty || SidecarDirty || baseline?.RequiresCompilation == true;
        PublishSource(store, document);
        _ = _expectedAuthoringSources.Add(planId);
        _ = _measureSectionMigrations.Remove(planId);
        if (document.RequiresCompilation) _ = _uncompiledDocuments.Add(planId);
        _sourceDocuments[planId] = document;
        _recovery?.Cancel(workspace.Root, planId);
        store.DeleteRecovery(planId);
        string? compilationFailure = null;
        string? savedCompilationDiagnostic = null;
        if (_compiledConflicts.Contains(planId))
        {
            compilationFailure = "External compiled edits require reconciliation before export.";
        }
        else if (AuthoringFormulaDeployment.Project(draft).AuthoringState.IncompleteNumericText.Count > 0)
        {
            compilationFailure = "Incomplete numeric input was saved as an authoring draft.";
        }
        else
        {
            try
            {
                if (savePlan)
                {
                    AuthoringRecipeCatalog.EnsureScalarLimits(AuthoringFormulaDeployment.Project(draft));
                    ProcedureAssetFiles.CheckDeclaration(draft, workspace.Manifest);
                    if (draft.ImportedPlanXml is not null && _compiler is PlanCompiler compiler)
                        SaveSharedProcedure(compiler, store, workspace, draft, path, baseline);
                    else _compiler.Save(draft, path);
                    if (existing is null) Workspace = workspace with { TapPlanPaths = [.. workspace.TapPlanPaths, path] };
                }
                else if (sidecarOnly || SidecarDirty)
                {
                    _compiler.SaveSidecar(path, PlanCompiler.CloneSidecar(draft.Sidecar));
                }

                document = AuthoringDocumentDto.FromDraft(draft, _documents[planId].Revision,
                    compiledPlanHash: AuthoringDocumentStore.ComputeHash(path),
                    compiledSidecarHash: AuthoringDocumentStore.ComputeHash(PlanCompiler.SidecarPath(path)));
                document.CompiledAssetHashes = ProcedureAssetFiles.Hashes(draft.ImportedData.Keys, path);
                _sourceDocuments[planId] = document;
                document.RequiresCompilation = !savePlan && (PlanDirty || baseline?.RequiresCompilation == true);
                PublishSource(store, document);
                _ = document.RequiresCompilation ? _uncompiledDocuments.Add(planId) : _uncompiledDocuments.Remove(planId);
            }
            catch (Exception ex) when (ex is not IOException and not UnauthorizedAccessException)
            {
                compilationFailure = PersistenceError(ex);
                savedCompilationDiagnostic = compilationFailure;
            }
        }
        if (compilationFailure is not null)
        {
            document.RequiresCompilation = true;
            PublishSource(store, document);
            _ = _uncompiledDocuments.Add(planId);
        }
        RecordSavedCompilationDiagnostic(planId, savedCompilationDiagnostic, store);
        _documents[planId].AcceptSavedContent(draft, plan: !sidecarOnly, sidecar: true);
        RaiseDraftState();
        RecomputeDocumentDirty();
        Status = compilationFailure is null ? $"Saved {Path.GetFileName(savePlan ? path : PlanCompiler.SidecarPath(path))} and authoring source" : $"Saved authoring draft {planId}; compilation requires attention";
        if (compilationFailure is not null) _saveCompilationWarnings[planId] = compilationFailure;
        else if (!document.RequiresCompilation) _ = _saveCompilationWarnings.Remove(planId);
        UpdateSavePreviewWarning();
        Error = compilationFailure;
    }

    private static void ReplaceCatalogFile(string temporary, string destination, string? expectedVersion, ref string? publishedVersion,
        Action<string, string>? replace)
    {
        if (AuthoringDocumentStore.ComputeHash(destination) != expectedVersion)
            throw new AuthoringWorkspaceException("The saved workspace catalog changed during publication.");
        publishedVersion = AuthoringDocumentStore.ComputeHash(temporary);
        if (replace is null) File.Move(temporary, destination, overwrite: true);
        else replace(temporary, destination);
    }

    private static bool RollBackCatalogFile(string path, byte[]? before, string? expectedVersion, string? publishedVersion)
    {
        var current = AuthoringDocumentStore.ComputeHash(path);
        if (current == expectedVersion) return true;
        if (publishedVersion is null || current != publishedVersion) return false;
        AuthoringAtomicWriter.Restore(path, before);
        return true;
    }
}
