using System.Text.Json;
using HardwareTest.Core.IO;
using HardwareTest.Core.Serialization;

namespace HardwareTest.Core.Runs;

public interface ISuiteRunStore
{
    Task SaveAsync(SuiteRunRecord suiteRun, CancellationToken cancellationToken = default);
    Task<SuiteRunRecord?> LoadAsync(string suiteRunId, CancellationToken cancellationToken = default);
    string GetSuiteRunDirectory(string suiteRunId);
}

public sealed class FileSuiteRunStore : ISuiteRunStore
{
    private readonly IRunStore _runStore;
    private readonly string _runsDirectory;

    public FileSuiteRunStore(IRunStore runStore, string runsDirectory)
    {
        _runStore = runStore;
        _runsDirectory = Path.GetFullPath(runsDirectory);
        _ = Directory.CreateDirectory(_runsDirectory);
        RunEvidenceFiles.RequireOrdinaryDirectory(_runsDirectory);
    }

    public string GetSuiteRunDirectory(string suiteRunId)
    {
        RunEvidenceFiles.RequireOrdinaryDirectory(_runsDirectory);
        var dir = PathContainment.CombineUnderRoot(_runsDirectory, "suites", Sanitize(suiteRunId));
        _ = Directory.CreateDirectory(dir);
        RunEvidenceFiles.RequireOrdinaryDirectory(Path.GetDirectoryName(dir)!);
        RunEvidenceFiles.RequireOrdinaryDirectory(dir);
        return dir;
    }

    // The aggregate can be absent until the first PDF. Ordinary run writers
    // and report callers must respect the suite already saved under this ID.
    internal enum Publication { SingleRun, Member, Aggregate }

    // Look up aliases even on case-sensitive hosts. Empty folders are created
    // by ordinary lookups and do not reserve an ID. Scan once for a whole batch.
    private static void RequirePortableNames(string root, IEnumerable<string> ids, bool includeRuns, CancellationToken token)
    {
        var names = ids.Select(Sanitize).ToDictionary(name => name.TrimEnd('.', ' '), StringComparer.OrdinalIgnoreCase);
        Check(Path.Combine(root, "suites"), "suite-run.json");
        if (includeRuns) Check(root, "run.json");

        void Check(string parent, string document)
        {
            if (!Directory.Exists(parent)) return;
            RunEvidenceFiles.RequireOrdinaryDirectory(parent);
            foreach (var directory in Directory.EnumerateDirectories(parent))
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(directory);
                if (!names.TryGetValue(name.TrimEnd('.', ' '), out var requested) || name == requested) continue;
                var path = Path.Combine(directory, document);
                if (File.Exists(path) || File.Exists(path + ".bak"))
                    throw new InvalidDataException("A different saved run or suite already uses this portable directory name.");
            }
        }
    }

    internal static async Task RequireCompatibleAggregateAsync(TestRunRecord run, IRunStore store, CancellationToken token,
        Publication publication = Publication.SingleRun)
    {
        var root = Path.GetDirectoryName(store.GetRunDirectory(run.RunId))!;
        if (publication == Publication.SingleRun)
            RequirePortableNames(root, [run.RunId], includeRuns: false, token);
        var path = PathContainment.CombineUnderRoot(root, "suites", Sanitize(run.RunId), "suite-run.json");
        RequireSuiteDocument(path);
        if (!File.Exists(path) && !File.Exists(path + ".bak")) return;
        if (publication == Publication.Member)
            throw new InvalidDataException("A member run ID is reserved for a saved suite. Choose a unique run ID.");
        var saved = await new FileSuiteRunStore(store, root).LoadAsync(run.RunId, token).ConfigureAwait(false);
        // Only the coordinated suite writer can add a diagnostic member before
        // the first aggregate, while holding the suite and all member gates.
        if (saved is null || (saved.PlanRuns.Any(member => member.IsDiagnosticSelection) != run.IsDiagnosticSelection
            && !(publication == Publication.Aggregate && run.IsDiagnosticSelection)))
            throw new InvalidOperationException("The requested scope differs from the saved suite. Reload the suite before reporting.");
    }

    public Task SaveAsync(SuiteRunRecord suiteRun, CancellationToken cancellationToken = default)
        => SaveCoreAsync(suiteRun, null, persistSuite: true, cancellationToken);

    internal async Task<string> PublishReportAsync(SuiteRunRecord suite, IRunStore destination,
        Func<SuiteRunRecord, Task<string>> render, bool persistSuite, CancellationToken token)
    {
        if (!Path.GetFullPath(_runStore.GetRunDirectory(suite.SuiteRunId)).Equals(
            Path.GetFullPath(destination.GetRunDirectory(suite.SuiteRunId)), StringComparison.Ordinal))
            throw new InvalidOperationException("Use the same runs directory for the report service and the suite store.");
        return (await SaveCoreAsync(suite, render, persistSuite, token).ConfigureAwait(false))!;
    }

    // Suite write gate first, then the aggregate and child report gates in
    // path order. Keep membership stable until the aggregate and suite agree.
    private async Task<string?> SaveCoreAsync(SuiteRunRecord suiteRun, Func<SuiteRunRecord, Task<string>>? render,
        bool persistSuite, CancellationToken cancellationToken)
    {
        RequireSuiteIdentity(suiteRun, suiteRun.SuiteRunId);
        if (suiteRun.IsSchemaReadOnly)
        {
            var futureChild = suiteRun.PlanRuns.FirstOrDefault(child => child.IsSchemaReadOnly);
            throw new SchemaReadOnlyException(futureChild is null
                ? DocumentSchemaGate.Evaluate(SchemaDocumentTypes.SuiteRunRecord,
                    suiteRun.StoredSchemaVersion > 0 ? suiteRun.StoredSchemaVersion : suiteRun.SchemaVersion, SchemaVersions.SuiteRunRecord)
                : DocumentSchemaGate.Evaluate(SchemaDocumentTypes.TestRunRecord,
                    futureChild.StoredSchemaVersion > 0 ? futureChild.StoredSchemaVersion : futureChild.SchemaVersion,
                    SchemaVersions.TestRunRecord, futureChild.AppVersion));
        }

        var candidate = JsonSerializer.Deserialize(JsonSerializer.Serialize(suiteRun, AppJsonContext.Default.SuiteRunRecord),
            AppJsonContext.Default.SuiteRunRecord)!;
        candidate.PlanRuns = [.. suiteRun.PlanRuns.Select(ReportRevisions.Clone)];
        ReportEvidenceWriteGuard.RequireDistinctRunDirectories(candidate);
        var dir = GetSuiteRunDirectory(candidate.SuiteRunId);
        var path = Path.Combine(dir, "suite-run.json");
        RequireSuiteDocument(path);
        using var write = await ReportRevisions.LockWriteAsync(dir, cancellationToken).ConfigureAwait(false);
        var committed = await LoadAsync(candidate.SuiteRunId, cancellationToken).ConfigureAwait(false);
        if (committed?.IsSchemaReadOnly == true)
        {
            var future = committed.PlanRuns.FirstOrDefault(r => r.IsSchemaReadOnly);
            throw new SchemaReadOnlyException(DocumentSchemaGate.Evaluate(
                future is null ? SchemaDocumentTypes.SuiteRunRecord : SchemaDocumentTypes.TestRunRecord,
                future?.StoredSchemaVersion ?? committed.StoredSchemaVersion,
                future is null ? SchemaVersions.SuiteRunRecord : SchemaVersions.TestRunRecord));
        }
        if (committed is not null)
        {
            if (committed.SuiteRunId != candidate.SuiteRunId)
                throw new InvalidDataException("Suite ID collides with a different saved suite. Choose a unique ID.");
            foreach (var member in committed.PlanRuns)
            {
                var incoming = candidate.PlanRuns.FirstOrDefault(r => r.RunId == member.RunId);
                if (incoming is null && member.IsDiagnosticSelection && (render is not null || !string.IsNullOrWhiteSpace(candidate.ReportPdfPath)))
                    throw new InvalidOperationException("Suite report omits a saved diagnostic member. Reload the suite before reporting.");
                if (incoming is null) candidate.PlanRuns.Add(ReportRevisions.Clone(member));
                else ReportRevisions.MergeHistory(incoming, member);
            }
        }
        ReportEvidenceWriteGuard.RequireDistinctRunDirectories(candidate);
        var memberDirectories = RequireMemberMapping(candidate.PlanRuns);
        var aggregateDirectory = _runStore.GetRunDirectory(candidate.SuiteRunId);
        using var members = await ReportRevisions.LockAllAsync(memberDirectories.Values
            .Append(aggregateDirectory), cancellationToken).ConfigureAwait(false);
        // Exclude a competing direct SaveAsync before the first aggregate exists.
        // A renderer takes its own write lease and checks its publication baseline.
        using var reservation = render is null
            ? await ReportRevisions.LockWriteAsync(aggregateDirectory, cancellationToken).ConfigureAwait(false) : null;
        // A direct run save takes only the write gate. Keep it outside the
        // interval from member validation through publication of the suite.
        var files = _runStore as FileRunStore;
        using var memberWrites = files is null ? null
            : await ReportRevisions.LockAllAsync(memberDirectories.Values, cancellationToken, writes: true).ConfigureAwait(false);
        RequirePortableNames(_runsDirectory, memberDirectories.Keys.Prepend(candidate.SuiteRunId), includeRuns: true, cancellationToken);
        var aggregate = await _runStore.LoadAsync(candidate.SuiteRunId, cancellationToken).ConfigureAwait(false);
        var diagnostic = candidate.PlanRuns.Any(run => run.IsDiagnosticSelection);
        if ((aggregate is not null && aggregate.IsDiagnosticSelection != diagnostic)
            || (diagnostic && committed is not null && (!persistSuite || !string.IsNullOrEmpty(committed.ReportPdfPath))
                && !committed.PlanRuns.Any(run => run.IsDiagnosticSelection)))
            throw new InvalidOperationException("This change would reclassify an existing suite report. Start a new suite instead.");
        if (diagnostic && render is null && !string.IsNullOrWhiteSpace(candidate.ReportPdfPath)
            && (aggregate is null || !aggregate.Reports.Any(report => report.PdfPath == candidate.ReportPdfPath)))
            throw new InvalidOperationException("The suite report is not part of the saved diagnostic evidence.");
        DocumentSchemaGate.RequireWritable(SchemaDocumentTypes.SuiteRunRecord, candidate.SchemaVersion, SchemaVersions.SuiteRunRecord, path);
        await CurrentDocumentFile.ValidateWriteDestinationAsync(path, AppJsonContext.Default.SuiteRunRecord,
            SchemaDocumentTypes.SuiteRunRecord, SchemaVersions.SuiteRunRecord, cancellationToken).ConfigureAwait(false);

        // Bind every embedded record to its independently mapped run directory before history can be interpreted.
        var existingMembers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var child in candidate.PlanRuns)
            RunEvidenceFiles.BindToRunDirectory(child, memberDirectories[child.RunId]);

        // Refresh all candidates before any child write. A later or embedded-only member can still veto the batch.
        foreach (var child in candidate.PlanRuns)
        {
            if (child.IsSchemaReadOnly)
            {
                throw new SchemaReadOnlyException(DocumentSchemaGate.Evaluate(
                SchemaDocumentTypes.TestRunRecord, child.StoredSchemaVersion, SchemaVersions.TestRunRecord, child.AppVersion));
            }

            var childDirectory = memberDirectories[child.RunId];
            var childPath = Path.Combine(childDirectory, "run.json");
            RunEvidenceFiles.RequireRunDocument(childPath);
            RunEvidenceFiles.RequireRunDocument(childPath + ".bak");
            DocumentSchemaGate.RequireWritable(SchemaDocumentTypes.TestRunRecord, child.SchemaVersion, SchemaVersions.TestRunRecord,
                childPath, child.AppVersion);
            await CurrentDocumentFile.ValidateWriteDestinationAsync(childPath,
                AppJsonContext.Default.TestRunRecord, SchemaDocumentTypes.TestRunRecord, SchemaVersions.TestRunRecord,
                cancellationToken).ConfigureAwait(false);
            await RequireCompatibleAggregateAsync(child, _runStore, cancellationToken, Publication.Member).ConfigureAwait(false);
            if (render is not null) ReportEvidenceWriteGuard.RequireReportWritable(child, _runStore.GetRunDirectory(child.RunId));
            RunExecutionScopes.RequireConsistentEvidence(child);
            StationHealthEvidence.Validate(child, seal: true);
            _ = CommissioningKey.Resolve(child);
            if (await _runStore.LoadAsync(child.RunId, cancellationToken).ConfigureAwait(false) is { } stored)
            {
                ReportRevisions.MergeHistory(child, stored);
                existingMembers.Add(child.RunId);
            }
            RunEvidenceFiles.BindToRunDirectory(child, childDirectory);
        }

        // History refresh can add evidence that was absent from the incoming suite, so preflight the complete batch again.
        foreach (var child in candidate.PlanRuns)
        {
            var childDirectory = memberDirectories[child.RunId];
            RunEvidenceFiles.Validate(child, childDirectory);
            StationHealthEvidence.Validate(child, seal: true);
            _ = CommissioningKey.Resolve(child);
        }

        Task SaveMemberAsync(TestRunRecord child) => files is null
            ? _runStore.SaveAsync(child, cancellationToken)
            : files.SaveSuiteMemberAsync(child, cancellationToken);

        // Establish new identities before the first PDF. Existing members are
        // locked and can retain their committed verdict if rendering fails.
        foreach (var child in candidate.PlanRuns)
            if (render is null || !existingMembers.Contains(child.RunId))
                await SaveMemberAsync(child).ConfigureAwait(false);

        if (render is not null)
        {
            candidate.ReportPdfPath = await render(candidate).ConfigureAwait(false);
            if (!persistSuite)
            {
                if (suiteRun.SuiteRunId == candidate.SuiteRunId) suiteRun.ReportPdfPath = candidate.ReportPdfPath;
                return candidate.ReportPdfPath;
            }
            // Once the report is committed, finish publishing the suite link.
            cancellationToken = CancellationToken.None;
            foreach (var child in candidate.PlanRuns)
                if (existingMembers.Contains(child.RunId))
                    await SaveMemberAsync(child).ConfigureAwait(false);
        }

        var persisted = JsonSerializer.Deserialize(JsonSerializer.Serialize(candidate, AppJsonContext.Default.SuiteRunRecord),
            AppJsonContext.Default.SuiteRunRecord)!;
        persisted.PlanRuns = [.. candidate.PlanRuns.Select(child =>
            RunEvidenceFiles.CloneForPersistence(child, memberDirectories[child.RunId]))];
        await CurrentDocumentFile.WriteAsync(
                path,
                persisted,
                AppJsonContext.Default.SuiteRunRecord,
                SchemaDocumentTypes.SuiteRunRecord, candidate.SchemaVersion, SchemaVersions.SuiteRunRecord, cancellationToken)
            .ConfigureAwait(false);
        if (suiteRun.SuiteRunId != candidate.SuiteRunId) return candidate.ReportPdfPath;
        if (render is not null) suiteRun.ReportPdfPath = candidate.ReportPdfPath;
        foreach (var member in suiteRun.PlanRuns)
            if (candidate.PlanRuns.FirstOrDefault(r => r.RunId == member.RunId) is { } saved
                && saved.IsDiagnosticSelection == member.IsDiagnosticSelection)
                ReportRevisions.PublishHistory(member, saved);
        return candidate.ReportPdfPath;
    }

    public async Task<SuiteRunRecord?> LoadAsync(string suiteRunId, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(GetSuiteRunDirectory(suiteRunId), "suite-run.json");
        RequireSuiteDocument(path);
        var (suite, status, bytes) = await CurrentDocumentFile.ReadWithBytesAsync(path, AppJsonContext.Default.SuiteRunRecord,
            SchemaDocumentTypes.SuiteRunRecord, SchemaVersions.SuiteRunRecord, cancellationToken).ConfigureAwait(false);
        if (suite is null) return null;
        var directory = Path.GetDirectoryName(path)!;
        if (bytes is null
            || !RunEvidenceFiles.MatchesDocument(directory, path, bytes))
            throw new InvalidDataException("Saved suite changed while its ownership record was being read.");
        RequireSuiteIdentity(suite, suiteRunId);
        var memberDirectories = RequireMemberMapping(suite.PlanRuns);
        suite.StoredSchemaVersion = status.StoredVersion;
        suite.IsSchemaReadOnly = status.IsReadOnly;
        foreach (var child in suite.PlanRuns)
        {
            _ = CommissioningKey.Resolve(child);
            RunExecutionScopes.RequireConsistentEvidence(child);
            StationHealthEvidence.Validate(child);
            child.StoredSchemaVersion = child.SchemaVersion;
            child.IsSchemaReadOnly = DocumentSchemaGate.Evaluate(
                SchemaDocumentTypes.TestRunRecord, child.SchemaVersion, SchemaVersions.TestRunRecord, child.AppVersion).IsReadOnly;
            suite.IsSchemaReadOnly |= child.IsSchemaReadOnly;
            if (!child.IsSchemaReadOnly)
                RunEvidenceFiles.BindToRunDirectory(child, memberDirectories[child.RunId]);
        }

        return suite;
    }

    private Dictionary<string, string> RequireMemberMapping(IReadOnlyList<TestRunRecord> members)
    {
        if (members is null || members.Any(member => member is null))
            throw new InvalidDataException("Saved suite has incomplete member records.");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var directories = new HashSet<string>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var member in members)
        {
            if (string.IsNullOrWhiteSpace(member.RunId) || !result.TryAdd(member.RunId, _runStore.GetRunDirectory(member.RunId)))
                throw new InvalidDataException("Saved suite has duplicate or empty member identities.");
            var directory = result[member.RunId];
            RunEvidenceFiles.RequireOrdinaryDirectory(directory);
            if (!directories.Add(Path.GetFullPath(directory))
                || !PathContainment.IsUnderRoot(_runsDirectory, directory))
                throw new InvalidDataException("Saved suite members do not map unambiguously beneath the trusted run store.");
        }
        return result;
    }

    private static void RequireSuiteIdentity(SuiteRunRecord suite, string expectedId)
    {
        if (string.IsNullOrWhiteSpace(suite.SuiteRunId)
            || !string.Equals(suite.SuiteRunId, expectedId, StringComparison.Ordinal))
            throw new InvalidDataException("Saved suite identity does not match its independently selected directory.");
    }

    private static void RequireSuiteDocument(string path)
    {
        RunEvidenceFiles.RequireRunDocument(path);
        RunEvidenceFiles.RequireRunDocument(path + ".bak");
    }

    private static string Sanitize(string id) => HardwareTest.Core.IO.PortableFileNames.Sanitize(id);
}
