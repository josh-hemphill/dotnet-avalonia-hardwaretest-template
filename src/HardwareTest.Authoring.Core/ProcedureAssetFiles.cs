namespace HardwareTest.Authoring;

internal sealed record CompiledAuthoringInputs(string? Plan, string? Sidecar, IReadOnlyDictionary<string, string?> Assets)
{
    internal static CompiledAuthoringInputs Capture(string path, AuthoringManifest manifest)
    {
        var names = AuthoringProgramAssets.ForPlan(manifest, Path.GetFileNameWithoutExtension(path))
            .Where(ProcedureAssetFiles.IsEditableData);
        return new(AuthoringDocumentStore.ComputeHash(path), AuthoringDocumentStore.ComputeHash(PlanCompiler.SidecarPath(path)),
            ProcedureAssetFiles.Hashes(names, path) ?? new(StringComparer.Ordinal));
    }

    internal bool Matches(CompiledAuthoringInputs other) => Plan == other.Plan && Sidecar == other.Sidecar
        && Assets.Count == other.Assets.Count && Assets.All(pair => other.Assets.TryGetValue(pair.Key, out var value) && value == pair.Value);
}

internal static class ProcedureAssetFiles
{
    // Report and prompt assets are packaged as files and may contain binary data.
    internal static bool IsEditableData(string relative)
        => !relative.StartsWith("reports/", StringComparison.Ordinal) && !relative.StartsWith("prompts/", StringComparison.Ordinal);

    internal static ProgramDraft Load(ProgramDraft draft, AuthoringManifest manifest, string path)
    {
        if (draft.ImportedPlanXml is null) return draft;
        var root = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var relative in AuthoringProgramAssets.ForPlan(manifest, draft.PlanId))
        {
            if (!IsEditableData(relative)) continue;
            var full = AuthoringProgramAssets.ResolvePath(root, relative);
            if (File.Exists(full)) files.Add(relative, File.ReadAllText(full));
        }
        return draft with { ImportedData = files };
    }

    internal static void CheckDeclaration(ProgramDraft draft, AuthoringManifest manifest)
    {
        var declared = AuthoringProgramAssets.ForPlan(manifest, draft.PlanId).ToHashSet(StringComparer.Ordinal);
        foreach (var path in draft.ImportedData.Keys)
            if (!declared.Contains(path)) throw new AuthoringWorkspaceException($"PROCEDURE_ASSET: Declare '{path}' for '{draft.PlanId}' in programAssets.");
    }

    internal static Dictionary<string, string?>? Hashes(IEnumerable<string> assets, string? plan)
    {
        if (plan is null) return null;
        var root = Path.GetDirectoryName(Path.GetFullPath(plan))!;
        var hashes = assets.ToDictionary(path => path,
            path => AuthoringDocumentStore.ComputeHash(AuthoringProgramAssets.ResolvePath(root, path)), StringComparer.Ordinal);
        return hashes.Count == 0 ? null : hashes;
    }

    internal static bool Changed(AuthoringDocumentDto document, string? plan)
    {
        if (document.CompiledAssetHashes is not { Count: > 0 } original) return false;
        var current = Hashes(original.Keys, plan);
        return current is null || original.Any(pair => current.GetValueOrDefault(pair.Key) != pair.Value);
    }
}
