using System.Text;
using System.Text.Json;

namespace HardwareTest.Authoring;

internal sealed record SharedProcedurePeer(ProgramDraft CompiledDraft, string SourcePath,
    AuthoringDocumentDto? Source, string? PreviousSourceHash, byte[]? SourceBytes,
    IReadOnlyDictionary<string, string> ChangedAssets);

public sealed partial class AuthoringWorkspaceViewModel
{
    private void SaveSharedProcedure(PlanCompiler compiler, AuthoringDocumentStore store, AuthoringWorkspace workspace,
        ProgramDraft draft, string path, AuthoringDocumentDto? baseline)
    {
        SharedProcedurePeer[] peers = [];
        compiler.Save(draft, path, () =>
        {
            if (baseline is not null && CompiledChanged(baseline))
                throw new AuthoringWorkspaceException("External compiled edits require reconciliation before export.");
            peers = CaptureSharedPeers(store, workspace, draft, path);
            return peers;
        });

        foreach (var peer in peers)
        {
            var id = peer.CompiledDraft.PlanId;
            if (peer.Source is { } source) _sourceDocuments[id] = source;
            if (!_documents.TryGetValue(id, out var session) || session.IsDirty
                || _publicationBaselines.GetValueOrDefault(id) != peer.PreviousSourceHash)
            {
                continue;
            }

            var current = session.Draft;
            var assets = new Dictionary<string, string>(current.ImportedData, StringComparer.Ordinal);
            foreach (var (name, contents) in peer.ChangedAssets) assets[name] = contents;
            session.AcceptSavedContent(current with { ImportedData = assets });
            _publicationBaselines[id] = peer.SourceBytes is { } bytes ? AuthoringDocumentStore.Fingerprint(bytes) : null;
            if (_compiledOnlyBaselines.TryGetValue(id, out var compiledBaseline))
            {
                var hashes = compiledBaseline.CompiledAssetHashes ??= new(StringComparer.Ordinal);
                foreach (var (name, contents) in peer.ChangedAssets)
                    hashes[name] = AuthoringDocumentStore.Fingerprint(Encoding.UTF8.GetBytes(contents));
            }
            PresentSession(session);
        }
    }

    private static void RequireCurrentSharedTables(AuthoringWorkspace workspace, AuthoringDocumentDto? baseline, string plan)
    {
        if (baseline?.CompiledAssetHashes is not { Count: > 0 } hashes) return;
        var directory = Path.GetDirectoryName(Path.GetFullPath(plan))!;
        var declared = AuthoringProgramAssets.ForPlan(workspace.Manifest, baseline.PlanId).ToHashSet(StringComparer.Ordinal);
        var otherOwners = workspace.TapPlanPaths
            .Where(path => !AuthoringDocumentStore.SamePath(path, plan, isDirectory: false)
                && AuthoringDocumentStore.SamePath(Path.GetDirectoryName(path)!, directory, isDirectory: true))
            .SelectMany(path => AuthoringProgramAssets.ForPlan(workspace.Manifest, Path.GetFileNameWithoutExtension(path)))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var (name, expected) in hashes)
        {
            if (declared.Contains(name) && otherOwners.Contains(name)
                && AuthoringDocumentStore.ComputeHash(AuthoringProgramAssets.ResolvePath(directory, name)) != expected)
            {
                throw new AuthoringWorkspaceException($"Shared table '{name}' changed after opening '{baseline.PlanId}'. Reopen the workspace before saving this draft.");
            }
        }
    }

    private static SharedProcedurePeer[] CaptureSharedPeers(AuthoringDocumentStore store, AuthoringWorkspace workspace,
        ProgramDraft draft, string plan)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(plan))!;
        var changed = new Dictionary<string, (string? Original, string Updated)>(StringComparer.Ordinal);
        foreach (var (name, contents) in draft.ImportedData)
        {
            var assetPath = AuthoringProgramAssets.ResolvePath(directory, name);
            var original = File.Exists(assetPath) ? File.ReadAllText(assetPath) : null;
            if (original != contents) changed.Add(name, (original, contents));
        }

        if (changed.Count == 0) return [];
        var peers = new List<SharedProcedurePeer>();
        foreach (var peerPath in workspace.TapPlanPaths)
        {
            var id = Path.GetFileNameWithoutExtension(peerPath);
            if (id.Equals(draft.PlanId, StringComparison.OrdinalIgnoreCase) ||
                !AuthoringDocumentStore.SamePath(Path.GetDirectoryName(peerPath)!, directory, isDirectory: true))
            {
                continue;
            }

            var shared = AuthoringProgramAssets.ForPlan(workspace.Manifest, id).Where(changed.ContainsKey)
                .ToDictionary(name => name, name => changed[name].Updated, StringComparer.Ordinal);
            if (shared.Count == 0 || PlanCompiler.TryLoadImported(peerPath) is not { } imported) continue;
            var compiled = ProcedureAssetFiles.Load(imported, workspace.Manifest, peerPath);
            var compiledAssets = new Dictionary<string, string>(compiled.ImportedData, StringComparer.Ordinal);
            var loaded = store.Load(id);
            if (loaded is { Exists: true, IsSuccess: false })
                throw new AuthoringWorkspaceException($"Cannot update a table shared by '{id}' until its saved source can be read.");
            var source = loaded.Document;
            if (source is { ImportedPlanXml: null })
                throw new AuthoringWorkspaceException($"Cannot update a table shared by '{id}' while its saved source is being redesigned.");
            foreach (var (name, contents) in shared)
            {
                compiledAssets[name] = contents;
                if (source is null) continue;
                var original = changed[name].Original;
                var assetHash = AuthoringDocumentStore.ComputeHash(AuthoringProgramAssets.ResolvePath(directory, name));
                if ((source.ImportedData?.TryGetValue(name, out var authored) == true && authored != original && authored != contents)
                    || (source.CompiledAssetHashes?.TryGetValue(name, out var expected) == true && expected != assetHash))
                {
                    throw new AuthoringWorkspaceException($"Shared table '{name}' has a conflicting saved value in '{id}'. Reconcile it before publishing.");
                }

                (source.ImportedData ??= new(StringComparer.Ordinal))[name] = contents;
                (source.CompiledAssetHashes ??= new(StringComparer.Ordinal))[name] = AuthoringDocumentStore.Fingerprint(Encoding.UTF8.GetBytes(contents));
            }

            var bytes = source is null ? null : JsonSerializer.SerializeToUtf8Bytes(source, AuthoringDocumentJsonContext.Default.AuthoringDocumentDto);
            peers.Add(new(compiled with { ImportedData = compiledAssets }, store.GetDocumentPath(id), source,
                loaded.Exists ? AuthoringDocumentStore.Fingerprint(loaded.OriginalBytes) : null, bytes, shared));
        }

        return [.. peers];
    }
}
