namespace HardwareTest.Authoring;

/// File-backed draft values are transferred without constructing OpenTAP objects in the desktop process.
internal sealed record AuthoringImportSnapshot(AuthoringWorkspace Workspace, AuthoringDocumentDto[] Programs,
    string[] MeasureSectionMigrations, string? ManifestHash, string? CatalogHash,
    IReadOnlyDictionary<string, CompiledAuthoringInputs> CompiledInputs, IReadOnlyDictionary<string, string> SourceHashes)
{
    internal static AuthoringImportSnapshot Capture(DraftWorkspace draft)
    {
        var (manifestHash, catalogHash) = draft.LoadedCatalogVersions
            ?? throw new InvalidDataException("Workspace import omitted its catalog identity.");
        return new(draft.Files, [.. draft.Programs.Select(program => AuthoringDocumentDto.FromDraft(program))],
            [.. draft.MeasureSectionMigrations], manifestHash, catalogHash, draft.LoadedCompiledInputs, draft.LoadedSourceHashes);
    }

    internal DraftWorkspace Restore()
    {
        var current = AuthoringWorkspaceLoader.Load(Workspace.Root);
        if (!current.TapPlanPaths.SequenceEqual(Workspace.TapPlanPaths, StringComparer.Ordinal))
            throw new AuthoringWorkspaceException("The test program inventory changed during import. Reopen the workspace to load the current programs.");

        return new(Workspace, Programs.Select(program => program.ToDraft()).ToArray())
        {
            MeasureSectionMigrations = MeasureSectionMigrations.ToHashSet(StringComparer.OrdinalIgnoreCase),
            LoadedCatalogVersions = (ManifestHash, CatalogHash),
            LoadedCompiledInputs = CompiledInputs,
            LoadedSourceHashes = new Dictionary<string, string>(SourceHashes, StringComparer.OrdinalIgnoreCase)
        };
    }
}
