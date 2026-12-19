namespace HardwareTest.Authoring;

/// Loads saved authoring sources before importing compiled-only programs.
public static class AuthoringSourceWorkspaceLoader
{
    internal static DraftWorkspace LoadForEditing(string root, string? homeOverride, IPlanCompiler? compiler = null)
    {
        var files = AuthoringWorkspaceLoader.Load(root);
        using var discoveryLease = files.WorkspaceLease;
        OpenTapHome? home = WorkspacePackPlan.TryResolveHomePath(files, homeOverride, out var path, out _)
            ? new(path!) : null;
        compiler ??= new PlanCompiler(libraryHomeProvider: () => home);
        if (home is not null) _ = AuthoringInstrumentCatalog.Discover(home);
        return Load(root, compiler);
    }

    public static DraftWorkspace Load(string root, IPlanCompiler? compiler = null)
    {
        compiler ??= new PlanCompiler();
        var store = new AuthoringDocumentStore(root);
        var catalogVersions = store.CatalogVersions();
        var files = AuthoringWorkspaceLoader.Load(root);
        try
        {
            return LoadSources(files, compiler, store, catalogVersions);
        }
        catch
        {
            files.WorkspaceLease?.Dispose();
            throw;
        }
    }

    private static DraftWorkspace LoadSources(AuthoringWorkspace files, IPlanCompiler compiler,
        AuthoringDocumentStore store, (string? Manifest, string? Source) catalogVersions)
    {
        // Filenames establish source ownership and inclusion before any source is read.
        var sourceIds = store.ListDocumentIds().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var imports = files with
        {
            TapPlanPaths = files.TapPlanPaths.Where(path =>
            !sourceIds.Contains(Path.GetFileNameWithoutExtension(path))).ToArray()
        };
        var compiledInputs = imports.TapPlanPaths.ToDictionary(Path.GetFullPath,
            path => CompiledAuthoringInputs.Capture(path, files.Manifest), StringComparer.Ordinal);
        var loaded = compiler.LoadAll(imports);
        var migrations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var programs = loaded.Programs.Select(program =>
        {
            var path = imports.TapPlanPaths.FirstOrDefault(file => string.Equals(Path.GetFileNameWithoutExtension(file), program.PlanId, StringComparison.OrdinalIgnoreCase));
            if (path is not null) program = ProcedureAssetFiles.Load(program, files.Manifest, path);
            var normalized = path is not null && AuthoringMeasureSections.HasCompiledLayout(path)
                ? program : AuthoringMeasureSections.Initialize(program);
            if (!ReferenceEquals(program, normalized)) _ = migrations.Add(program.PlanId);
            return normalized;
        }).ToArray();
        loaded = loaded with { Programs = programs, MeasureSectionMigrations = migrations };
        return OverlaySources(loaded with
        {
            Files = files with { IsReadOnly = files.IsReadOnly || loaded.Files.IsReadOnly },
            LoadedCatalogVersions = catalogVersions,
            LoadedCompiledInputs = compiledInputs,
        });
    }

    private static DraftWorkspace OverlaySources(DraftWorkspace loaded)
    {
        var store = new AuthoringDocumentStore(loaded.Files.Root);
        var programs = loaded.Programs.ToDictionary(p => p.PlanId, StringComparer.OrdinalIgnoreCase);
        var loadedSourceHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var workspaceSource = store.LoadWorkspace();
        if (workspaceSource.Error is { } workspaceError) throw new AuthoringWorkspaceException(workspaceError);
        var readOnly = loaded.Files.IsReadOnly || workspaceSource.IsReadOnly;
        if (workspaceSource.Document is { } workspaceDocument)
        {
            if (!readOnly && !AuthoringSourceExportGuard.WorkspaceCatalogMatches(loaded.Files.Manifest, workspaceDocument.Manifest))
                throw new AuthoringWorkspaceException($"Workspace catalog conflict: authoring.json and {store.GetWorkspacePath()} differ. A partial Save All or external edit requires recovery. Review both files and any available .bak files, restore the intended catalog consistently, then reopen; neither file was overwritten.");
            loaded = loaded with { Files = loaded.Files with { Manifest = workspaceDocument.Manifest } };
        }
        foreach (var id in store.ListDocumentIds())
        {
            var included = AuthoringBuildInclusion.Includes(loaded.Files.Manifest, id);
            var result = AuthoringMeasureSections.Normalize(store.Load(id));
            // Supported excluded sources remain authoritative for editing. Unsupported
            // excluded sources are unavailable individually, never a compiled fallback.
            if (result.Error is { } error)
            {
                if (included) throw new AuthoringWorkspaceException(error);
                continue;
            }
            if (result.IsReadOnly) { if (included) readOnly = true; continue; }
            if (result.Document is { } document)
            {
                programs[id] = document.ToDraft();
                loadedSourceHashes[id] = AuthoringDocumentStore.Fingerprint(result.OriginalBytes);
            }
        }
        return loaded with
        {
            Files = loaded.Files with { IsReadOnly = readOnly },
            LoadedSourceHashes = loadedSourceHashes,
            Programs = programs.Values.OrderBy(program => program.PlanId, StringComparer.OrdinalIgnoreCase).ToArray(),
        };
    }

}
