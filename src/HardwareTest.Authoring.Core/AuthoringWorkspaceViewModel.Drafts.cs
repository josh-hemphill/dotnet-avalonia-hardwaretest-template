namespace HardwareTest.Authoring;

public sealed record AuthoringFirstSaveBaseline(string? PlanHash, string? SidecarHash);

public sealed partial class AuthoringWorkspaceViewModel
{
    // Preserved across build/validation reads. This is the last source accepted by the editor.
    private readonly Dictionary<string, string?> _publicationBaselines = new(StringComparer.OrdinalIgnoreCase);

    private void RequireCurrentSource(AuthoringDocumentStore store, string planId, bool restoreRetainedSource = false)
    {
        var committed = AuthoringDocumentStore.ComputeHash(store.GetDocumentPath(planId));
        if (committed is null && restoreRetainedSource) return;
        if (committed != _publicationBaselines.GetValueOrDefault(planId))
            throw new AuthoringWorkspaceException($"The saved authoring source for '{planId}' changed since it was opened. Reopen the workspace to reconcile the source. Your draft is still open.");
    }

    private void PublishSource(AuthoringDocumentStore store, AuthoringDocumentDto document)
        => _publicationBaselines[document.PlanId] = store.SaveVersion(document);

    private readonly Dictionary<string, AuthoringDocumentDto> _compiledOnlyBaselines = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expectedAuthoringSources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AuthoringDocumentDto> _sourceDocuments = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AuthoringDocumentDto> _recoverableDocuments = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _compiledConflicts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _measureSectionMigrations = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _uncompiledDocuments = new(StringComparer.OrdinalIgnoreCase);
    private AuthoringRecoveryCheckpointService? _recovery;
    private Func<bool>? _resumeRecoveryOwner;
    private readonly List<AuthoringRecoveryCheckpointService> _retiredRecovery = [];
    private long _recoveryGeneration;
    private Action<Action> _recoveryDispatch = action => action();
    public string? SelectedRecoveryPlanId { get; set; }
    public IReadOnlyList<string> RecoverableProgramIds => _recoverableDocuments.Keys.ToArray();
    public IReadOnlyList<string> CompiledConflictProgramIds => _compiledConflicts.ToArray();
    public bool HasUncompiledSources => _uncompiledDocuments.Count > 0;
    public string DraftStateSummary => string.Join("; ",
        (Workspace?.IsReadOnly == true ? new[] { "Workspace is read-only; future source bytes are preserved." } : [])
        .Concat(_recoverableDocuments.Count > 0 ? new[] { $"Recovery available: {string.Join(", ", RecoverableProgramIds)}" } : [])
        .Concat(_compiledConflicts.Count > 0 ? [$"External compiled changes: {string.Join(", ", CompiledConflictProgramIds)}"] : [])
        .Concat(HasUncompiledSources ? ["Saved drafts require compilation before validation or packing."] : []));

    public AuthoringFirstSaveBaseline? SelectedFirstAuthoringSaveBaseline => SelectedProgram is { } draft
        && !_expectedAuthoringSources.Contains(draft.PlanId) && !_sourceDocuments.ContainsKey(draft.PlanId)
        && _compiledOnlyBaselines.TryGetValue(draft.PlanId, out var baseline)
            ? new(baseline.CompiledPlanHash, baseline.CompiledSidecarHash) : null;

    public void ConfigureRecoveryDispatch(Action<Action> dispatch) => _recoveryDispatch = dispatch;
    public void StopRecovery()
    {
        _resumeRecoveryOwner = null;
        _recoveryGeneration++;
        if (_recovery is not { } service) return;
        service.Dispose();
        lock (_retiredRecovery) _retiredRecovery.Add(service);
        _recovery = null;
    }
    public async Task StopRecoveryAsync()
    {
        StopRecovery();
        AuthoringRecoveryCheckpointService[] owned;
        lock (_retiredRecovery) owned = [.. _retiredRecovery];
        await Task.WhenAll(owned.Select(service => service.StopAsync())).ConfigureAwait(false);
        lock (_retiredRecovery)
            foreach (var service in owned) _ = _retiredRecovery.Remove(service);
    }

    public void ResumeRecoveryAfterAbortedClose(Func<bool> ownerRetainsSession)
    {
        ArgumentNullException.ThrowIfNull(ownerRetainsSession);
        if (_recovery is not null || Workspace is not { IsReadOnly: false }) return;
        _resumeRecoveryOwner = ownerRetainsSession;
        if (!ownerRetainsSession()) return;
        var generation = _recoveryGeneration;
        var session = WorkspaceSessionId;
        AuthoringRecoveryCheckpointService[] owned;
        lock (_retiredRecovery) owned = [.. _retiredRecovery];
        _ = ResumeAfterDrainAsync();
        async Task ResumeAfterDrainAsync()
        {
            try
            {
                // A timed-out stop retains its writers. Resume only after those exact writers release ownership.
                await Task.WhenAll(owned.Select(service => service.DrainStoppedWritersAsync())).ConfigureAwait(false);
                lock (_retiredRecovery) foreach (var service in owned) _ = _retiredRecovery.Remove(service);
                _recoveryDispatch(() =>
                {
                    if (!ownerRetainsSession() || generation != _recoveryGeneration || session != WorkspaceSessionId || _recovery is not null
                        || Workspace is not { IsReadOnly: false })
                    {
                        return;
                    }

                    StartRecovery();
                    ScheduleRecovery();
                });
            }
            catch (Exception error)
            {
                _recoveryDispatch(() =>
                {
                    if (ownerRetainsSession() && generation == _recoveryGeneration && session == WorkspaceSessionId)
                        ReportError($"Recovery could not resume after closing was cancelled: {error.Message}");
                });
            }
        }
    }

    private DraftWorkspace LoadWithSources(string root, string? homeOverride)
    {
        var files = AuthoringWorkspaceLoader.Load(root);
        OpenTapHome? candidateHome = WorkspacePackPlan.TryResolveHomePath(files, homeOverride, out var path, out _)
            ? new(path!) : null;
        // Snapshot candidate context without mutating the current workspace/home on failed open.
        var compiler = _usesDefaultCompiler ? new PlanCompiler(libraryHomeProvider: () => candidateHome) : _compiler;
        if (candidateHome is not null) _ = AuthoringInstrumentCatalog.Discover(candidateHome);
        return AuthoringSourceWorkspaceLoader.Load(root, compiler);
    }

    private void RefreshSourceReadiness()
    {
        var store = new AuthoringDocumentStore(Workspace!.Root);
        var documents = new Dictionary<string, AuthoringDocumentDto>(StringComparer.OrdinalIgnoreCase);
        var uncompiled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var conflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in store.ListDocumentIds())
        {
            var source = AuthoringMeasureSections.Normalize(store.Load(id));
            if (source.Document is not { } document)
            {
                _ = uncompiled.Add(id);
                continue;
            }
            documents[id] = document;
            _ = _expectedAuthoringSources.Add(id);
            if (document.RequiresCompilation || document.CompiledPlanHash is null) _ = uncompiled.Add(id);
            if (CompiledChanged(document)) _ = conflicts.Add(id);
        }
        foreach (var previous in _sourceDocuments)
        {
            if ((previous.Value.RequiresCompilation || previous.Value.CompiledPlanHash is null)
                && _documents.ContainsKey(previous.Key) && !documents.ContainsKey(previous.Key))
            {
                documents[previous.Key] = previous.Value;
                _ = uncompiled.Add(previous.Key);
                if (CompiledChanged(previous.Value)) _ = conflicts.Add(previous.Key);
            }
        }
        foreach (var baseline in _compiledOnlyBaselines)
        {
            if (!documents.ContainsKey(baseline.Key) && _compiledConflicts.Contains(baseline.Key) && CompiledChanged(baseline.Value)) _ = conflicts.Add(baseline.Key);
            if (!documents.ContainsKey(baseline.Key) && baseline.Value.RequiresCompilation) _ = uncompiled.Add(baseline.Key);
        }
        _sourceDocuments.Clear();
        foreach (var document in documents) _sourceDocuments.Add(document.Key, document.Value);
        _uncompiledDocuments.Clear(); _uncompiledDocuments.UnionWith(uncompiled);
        _compiledConflicts.Clear(); _compiledConflicts.UnionWith(conflicts);
        RaiseDraftState();
    }

    internal sealed record PreparedSourceState(Dictionary<string, AuthoringDocumentDto> Baselines,
        Dictionary<string, AuthoringDocumentDto> Sources, Dictionary<string, AuthoringDocumentDto> Recoverable,
        Dictionary<string, string?> SourceHashes, HashSet<string> Conflicts, HashSet<string> Uncompiled, HashSet<string> MeasureSectionMigrations, string? Error);

    internal static PreparedSourceState PrepareSourceState(AuthoringWorkspace workspace, IReadOnlyList<ProgramDraft> programs,
        IReadOnlySet<string>? measureSectionMigrations = null, IReadOnlyDictionary<string, CompiledAuthoringInputs>? importedInputs = null)
    {
        var baselines = new Dictionary<string, AuthoringDocumentDto>(StringComparer.OrdinalIgnoreCase);
        var sources = new Dictionary<string, AuthoringDocumentDto>(StringComparer.OrdinalIgnoreCase);
        var sourceHashes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var recoverable = new Dictionary<string, AuthoringDocumentDto>(StringComparer.OrdinalIgnoreCase);
        var conflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uncompiled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var migrations = new HashSet<string>(measureSectionMigrations ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);
        string? errorText = null;
        string? PathFor(string id)
        {
            return workspace.TapPlanPaths.FirstOrDefault(path => string.Equals(Path.GetFileNameWithoutExtension(path), id, StringComparison.OrdinalIgnoreCase));
        }

        bool Changed(AuthoringDocumentDto document)
        {
            var path = PathFor(document.PlanId);
            return ProcedureAssetFiles.Changed(document, path) || document.CompiledPlanHash != AuthoringDocumentStore.ComputeHash(path)
                || document.CompiledSidecarHash != AuthoringDocumentStore.ComputeHash(path is null ? null : PlanCompiler.SidecarPath(path));
        }
        var store = new AuthoringDocumentStore(workspace.Root);
        foreach (var draft in programs)
        {
            var rawSource = store.Load(draft.PlanId);
            sourceHashes[draft.PlanId] = rawSource.Exists ? AuthoringDocumentStore.Fingerprint(rawSource.OriginalBytes) : null;
            if (rawSource is { IsReadOnly: false, Document: { HasConfigurableMeasureSections: false } legacy }
                && !legacy.Measure.Any(node => node.Kind == "section"))
            {
                _ = migrations.Add(draft.PlanId);
            }

            var document = AuthoringMeasureSections.Normalize(rawSource).Document;
            if (document is not null)
            {
                sources[draft.PlanId] = document;
                if (Changed(document)) _ = conflicts.Add(draft.PlanId);
                if (document.RequiresCompilation || document.CompiledPlanHash is null) _ = uncompiled.Add(draft.PlanId);
            }
            else
            {
                var path = PathFor(draft.PlanId);
                var imported = path is null ? null : importedInputs?.GetValueOrDefault(Path.GetFullPath(path));
                baselines[draft.PlanId] = AuthoringDocumentDto.FromDraft(draft,
                    compiledPlanHash: imported is null ? AuthoringDocumentStore.ComputeHash(path) : imported.Plan,
                    compiledSidecarHash: imported is not null ? imported.Sidecar
                        : AuthoringDocumentStore.ComputeHash(path is null ? null : PlanCompiler.SidecarPath(path)));
                baselines[draft.PlanId].CompiledAssetHashes = imported is not null && draft.ImportedData.Count > 0
                    ? draft.ImportedData.Keys.ToDictionary(name => name, name => imported.Assets.GetValueOrDefault(name), StringComparer.Ordinal)
                    : ProcedureAssetFiles.Hashes(draft.ImportedData.Keys, path);
                if (measureSectionMigrations?.Contains(draft.PlanId) == true)
                {
                    baselines[draft.PlanId].RequiresCompilation = true;
                    _ = uncompiled.Add(draft.PlanId);
                }
            }
            var recovered = AuthoringMeasureSections.Normalize(store.LoadAtPath(store.GetRecoveryPath(draft.PlanId)));
            if (recovered.Document is { } checkpoint && (document is null || checkpoint.SavedAtUtc > document.SavedAtUtc)
                && !AuthoringDocumentSnapshot.Capture(draft).ContentEquals(AuthoringDocumentSnapshot.Capture(checkpoint.ToDraft())))
            {
                recoverable[draft.PlanId] = checkpoint;
            }

            if (recovered.Error is { } error) errorText = $"Recovery could not load: {error}";
        }
        foreach (var id in store.ListRecoveryIds())
        {
            if (programs.Any(program => string.Equals(program.PlanId, id, StringComparison.OrdinalIgnoreCase))) continue;
            var recovered = AuthoringMeasureSections.Normalize(store.LoadAtPath(store.GetRecoveryPath(id)));
            if (recovered.Document is { } checkpoint) recoverable[id] = checkpoint;
            else if (recovered.Error is { } error) errorText = $"Recovery could not load: {error}";
        }
        // Unread excluded sources retain their bytes and become blockers immediately on inclusion.
        foreach (var id in store.ListDocumentIds())
            if (!AuthoringBuildInclusion.Includes(workspace.Manifest, id) && !sources.ContainsKey(id)) _ = uncompiled.Add(id);
        return new(baselines, sources, recoverable, sourceHashes, conflicts, uncompiled, migrations, errorText);
    }

    private void InitializeSourceState(PreparedSourceState state)
    {
        StopRecovery();
        _expectedAuthoringSources.Clear(); _expectedAuthoringSources.UnionWith(state.Sources.Keys);
        _compiledOnlyBaselines.Clear(); _sourceDocuments.Clear(); _recoverableDocuments.Clear();
        _publicationBaselines.Clear();
        foreach (var pair in state.SourceHashes) _publicationBaselines.Add(pair.Key, pair.Value);
        foreach (var pair in state.Baselines) _compiledOnlyBaselines.Add(pair.Key, pair.Value);
        foreach (var pair in state.Sources) _sourceDocuments.Add(pair.Key, pair.Value);
        foreach (var pair in state.Recoverable) _recoverableDocuments.Add(pair.Key, pair.Value);
        _compiledConflicts.Clear(); _compiledConflicts.UnionWith(state.Conflicts);
        _uncompiledDocuments.Clear(); _uncompiledDocuments.UnionWith(state.Uncompiled);
        _measureSectionMigrations.Clear(); _measureSectionMigrations.UnionWith(state.MeasureSectionMigrations);
        _savedCompilationDiagnostics.Clear();
        if (state.Error is not null) Error = state.Error;
        StartRecovery();
        RaiseDraftState();
    }

    private void StartRecovery()
    {
        _resumeRecoveryOwner = null;
        var generation = _recoveryGeneration;
        if (Workspace is { IsReadOnly: false })
        {
            _recovery = new AuthoringRecoveryCheckpointService(action => _recoveryDispatch(action), result =>
        {
            if (generation != _recoveryGeneration || !_documents.TryGetValue(result.PlanId, out var active) || !active.IsDirty) return;
            if (result.IsSuccess) Status = $"Recovery checkpoint saved for {result.PlanId}; source remains unsaved.";
            else ReportError($"Recovery checkpoint failed; your draft remains open: {result.Error}");
        });
        }
    }

    private bool CompiledChanged(AuthoringDocumentDto document)
    {
        var path = TryExistingTapPlanPath(document.PlanId);
        return ProcedureAssetFiles.Changed(document, path) || document.CompiledPlanHash != AuthoringDocumentStore.ComputeHash(path)
            || document.CompiledSidecarHash != AuthoringDocumentStore.ComputeHash(path is null ? null : PlanCompiler.SidecarPath(path));
    }

    private void ScheduleRecovery()
    {
        if (Workspace is null || Workspace.IsReadOnly) return;
        if (_recovery is null)
        {
            // A temporarily replaced owner may later return to this same editing session.
            if (_resumeRecoveryOwner is { } owner) ResumeRecoveryAfterAbortedClose(owner);
            return;
        }
        foreach (var draft in Programs)
        {
            if (!_documents.TryGetValue(draft.PlanId, out var session)) continue;
            var (PlanDirty, SidecarDirty) = session.GetDirtyState(draft);
            if (!PlanDirty && !SidecarDirty)
            {
                _recovery.Cancel(Workspace.Root, draft.PlanId);
                if (!_recoverableDocuments.ContainsKey(draft.PlanId))
                {
                    try { new AuthoringDocumentStore(Workspace.Root).DeleteRecovery(draft.PlanId); }
                    catch (Exception error) { ReportError($"Stale recovery checkpoint could not be removed: {error.Message}"); }
                }
                continue;
            }
            _ = _sourceDocuments.TryGetValue(draft.PlanId, out var baseline);
            _recovery.Schedule(Workspace.Root, AuthoringDocumentDto.FromDraft(draft, session.Revision,
                compiledPlanHash: baseline?.CompiledPlanHash, compiledSidecarHash: baseline?.CompiledSidecarHash) with
            { CompiledAssetHashes = baseline?.CompiledAssetHashes });
        }
    }

    public void AcceptRecovery(string planId)
    {
        EnsureWritableWorkspace("recover a draft");
        if (!_recoverableDocuments.Remove(planId, out var checkpoint)) return;
        if (!_documents.TryGetValue(planId, out var session))
        {
            session = new AuthoringDocumentSession(checkpoint.ToDraft(), isSaved: false, revision: checkpoint.Revision);
            _documents.Add(planId, session);
            Programs = [.. Programs, session.Draft];
            _ = _uncompiledDocuments.Add(planId);
        }
        else
        {
            _ = session.ApplyEdit("Recover checkpoint", _ => checkpoint.ToDraft());
        }

        PresentSession(_documents[planId]);
        RaiseDraftState();
    }

    public void DiscardRecovery(string planId)
    {
        EnsureWritableWorkspace("discard recovery");
        var store = new AuthoringDocumentStore(Workspace!.Root);
        store.DeleteRecovery(planId);
        _ = _recoverableDocuments.Remove(planId);
        RaiseDraftState();
    }

    public void ReconcileCompiled(string planId, bool useCompiledContent)
    {
        EnsureWritableWorkspace("reconcile external edits");
        if (!_compiledConflicts.Contains(planId)) return;
        var store = new AuthoringDocumentStore(Workspace!.Root);
        using var publication = store.AcquirePublicationLease();
        RequireCurrentSource(store, planId, restoreRetainedSource: !useCompiledContent && _uncompiledDocuments.Contains(planId));
        var path = TryExistingTapPlanPath(planId);
        if (useCompiledContent && path is null) throw new AuthoringWorkspaceException("Compiled plan was removed; retain the source to export it again.");
        var manifest = Workspace!.Manifest;
        var compiled = path is null ? null : CompiledAuthoringInputs.Capture(path, manifest);
        var importedNeedsCompilation = false;
        if (useCompiledContent)
        {
            var imported = ProcedureAssetFiles.Load(_compiler.Load(path!), manifest, path!);
            var normalized = AuthoringMeasureSections.HasCompiledLayout(path!) ? imported : AuthoringMeasureSections.Initialize(imported);
            if (!compiled!.Matches(CompiledAuthoringInputs.Capture(path!, manifest)))
                throw new AuthoringWorkspaceException($"Compiled inputs for '{planId}' changed during reconciliation. Retry with the current inputs.");
            importedNeedsCompilation = !ReferenceEquals(imported, normalized);
            _ = _documents[planId].ApplyEdit("Import external compiled changes", _ => normalized);
            PresentSession(_documents[planId]);
        }
        _sourceDocuments[planId] = AuthoringDocumentDto.FromDraft(_documents[planId].Draft, _documents[planId].Revision,
            compiledPlanHash: compiled?.Plan, compiledSidecarHash: compiled?.Sidecar);
        var assets = _documents[planId].Draft.ImportedData.Keys;
        _sourceDocuments[planId].CompiledAssetHashes = compiled is null || !assets.Any() ? null
            : assets.ToDictionary(name => name, name => compiled.Assets.GetValueOrDefault(name), StringComparer.Ordinal);
        if (importedNeedsCompilation)
        {
            _ = _measureSectionMigrations.Add(planId);
            _sourceDocuments[planId].RequiresCompilation = true;
            _ = _uncompiledDocuments.Add(planId);
        }
        if (!useCompiledContent)
        {
            _sourceDocuments[planId].RequiresCompilation = true;
            PublishSource(store, _sourceDocuments[planId]);
            _ = _measureSectionMigrations.Remove(planId);
            _ = _uncompiledDocuments.Add(planId);
        }
        InvalidateContractFindings();
        _ = _compiledConflicts.Remove(planId);
        RaiseDraftState();
    }

    private void RaiseDraftState()
    {
        RequestBuildInspection();
        if (SelectedRecoveryPlanId is null || !_recoverableDocuments.ContainsKey(SelectedRecoveryPlanId))
            SelectedRecoveryPlanId = _recoverableDocuments.Keys.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedRecoveryPlanId));
        OnPropertyChanged(nameof(RecoverableProgramIds)); OnPropertyChanged(nameof(CompiledConflictProgramIds));
        OnPropertyChanged(nameof(HasUncompiledSources)); OnPropertyChanged(nameof(DraftStateSummary));
        RaisePackGuardProperties();
    }
}
