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

    private string SuiteDirectoryPath(string suiteRunId)
        => PathContainment.CombineUnderRoot(_runsDirectory, "suites", Sanitize(suiteRunId));

    public string GetSuiteRunDirectory(string suiteRunId)
    {
        RunEvidenceFiles.RequireOrdinaryDirectory(_runsDirectory);
        var dir = SuiteDirectoryPath(suiteRunId);
        _ = Directory.CreateDirectory(dir);
        RunEvidenceFiles.RequireOrdinaryDirectory(Path.GetDirectoryName(dir)!);
        RunEvidenceFiles.RequireOrdinaryDirectory(dir);
        return dir;
    }

    // The aggregate can be absent until the first PDF. Ordinary run writers
    // and report callers must respect the suite already saved under this ID.
    internal enum Publication { SingleRun, Member, Aggregate }

    internal static async Task RequireCompatibleAggregateAsync(TestRunRecord run, IRunStore store, CancellationToken token,
        Publication publication = Publication.SingleRun)
    {
        var directory = FileRunStore.DestinationPath(store, run.RunId);
        var root = Path.GetDirectoryName(directory)!;
        var firstRun = publication == Publication.SingleRun && !SuiteMembership.HasDocument(Path.Combine(directory, "run.json"));
        if (publication == Publication.SingleRun)
        {
            // A provisional run can already be a suite member. Check before
            // making it immutable, even when its standalone file still exists.
            await SuiteMembership.RequireAvailableAsync(store, root, [run], null,
                checkMembers: firstRun || run.HasWorkerLoss, token).ConfigureAwait(false);
        }
        var path = PathContainment.CombineUnderRoot(root, "suites", Sanitize(run.RunId), "suite-run.json");
        RequireSuiteDocument(path);
        if (!SuiteMembership.HasDocument(path)) return;
        if (firstRun)
            throw new InvalidOperationException("This ID is reserved for a saved suite. Generate its first report from the suite.");
        if (publication == Publication.Member)
            throw new InvalidDataException("A member run ID is reserved for a saved suite. Choose a unique run ID.");
        var saved = await new FileSuiteRunStore(store, root).LoadAsync(run.RunId, token).ConfigureAwait(false);
        // Only the coordinated suite writer can add a diagnostic member before
        // the first aggregate, while holding the suite and all member gates.
        if (saved is null || (saved.PlanRuns.Any(member => member.IsDiagnosticSelection) != run.IsDiagnosticSelection
            && !(publication == Publication.Aggregate && run.IsDiagnosticSelection)))
        {
            throw new InvalidOperationException("The requested scope differs from the saved suite. Reload the suite before reporting.");
        }
    }

    public Task SaveAsync(SuiteRunRecord suiteRun, CancellationToken cancellationToken = default)
        => SaveCoreAsync(suiteRun, null, persistSuite: true, reportFiles: null, cancellationToken);

    internal async Task<string> PublishReportAsync(SuiteRunRecord suite, IRunStore destination,
        Func<SuiteRunRecord, Task<string>> render, bool persistSuite, CancellationToken token)
    {
        if (!Path.GetFullPath(FileRunStore.DestinationPath(_runStore, suite.SuiteRunId)).Equals(
            Path.GetFullPath(FileRunStore.DestinationPath(destination, suite.SuiteRunId)), StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Use the same runs directory for the report service and the suite store.");
        }

        return (await SaveCoreAsync(suite, render, persistSuite, destination as FileRunStore, token).ConfigureAwait(false))!;
    }

    // Suite write gate first, then the aggregate and child report gates in
    // path order. Keep membership stable until the aggregate and suite agree.
    private async Task<string?> SaveCoreAsync(SuiteRunRecord suiteRun, Func<SuiteRunRecord, Task<string>>? render,
        bool persistSuite, FileRunStore? reportFiles, CancellationToken cancellationToken)
    {
        RequireSuiteIdentity(suiteRun, suiteRun.SuiteRunId);
        ReportEvidenceWriteGuard.RequireDistinctRunDirectories(suiteRun);
        if (suiteRun.PlanRuns.Any(child => child.HasWorkerLoss))
            throw new InvalidOperationException("Partial worker diagnostics cannot be used in a suite.");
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

        // MergeHistory preserves the committed version. Validate each submitted
        // header and its scope before a stored version can replace it.
        foreach (var child in suiteRun.PlanRuns)
        {
            if (child.IsSchemaReadOnly)
            {
                throw new SchemaReadOnlyException(DocumentSchemaGate.Evaluate(
                    SchemaDocumentTypes.TestRunRecord,
                    child.StoredSchemaVersion > 0 ? child.StoredSchemaVersion : child.SchemaVersion,
                    SchemaVersions.TestRunRecord, child.AppVersion));
            }

            DocumentSchemaGate.RequireWritable(SchemaDocumentTypes.TestRunRecord, child.SchemaVersion,
                SchemaVersions.TestRunRecord, writerAppVersion: child.AppVersion);
            RunExecutionScopes.RequireConsistentEvidence(child);
        }
        var children = suiteRun.PlanRuns.Select(ReportRevisions.Clone).ToList();
        var candidate = JsonSerializer.Deserialize(JsonSerializer.Serialize(suiteRun, AppJsonContext.Default.SuiteRunRecord),
            AppJsonContext.Default.SuiteRunRecord)!;
        candidate.PlanRuns = children;
        var dir = SuiteDirectoryPath(candidate.SuiteRunId);
        var path = Path.Combine(dir, "suite-run.json");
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
        var scripted = candidate.PlanRuns.Any(run => run.Simulation is not null);
        if (scripted && candidate.PlanRuns.Any(run => run.Simulation is null))
            throw new InvalidDataException("Save production and scripted runs in separate suites with distinct suite IDs.");
        var memberDirectories = RequireMemberMapping(candidate.PlanRuns, create: false);
        var aggregateDirectory = FileRunStore.DestinationPath(_runStore, candidate.SuiteRunId);
        using var members = await ReportRevisions.LockAllAsync(memberDirectories.Values
            .Append(aggregateDirectory), cancellationToken).ConfigureAwait(false);
        // File-backed rendering shares the aggregate write lease through
        // publication, including the interval before the first run.json exists.
        using var reservation = render is null || reportFiles is not null
            ? await ReportRevisions.LockWriteAsync(aggregateDirectory, cancellationToken).ConfigureAwait(false) : null;
        // A direct run save takes only the write gate. Keep it outside the
        // interval from member validation through publication of the suite.
        var files = _runStore as FileRunStore;
        using var memberWrites = files is null ? null
            : await ReportRevisions.LockAllAsync(memberDirectories.Values, cancellationToken, writes: true).ConfigureAwait(false);
        // Retention can remove run.json while an existing verdict remains in
        // this suite or another saved suite. Defer those updates until render succeeds.
        var existingMembers = committed?.PlanRuns.ToDictionary(member => member.RunId, member => member.SchemaVersion) ?? [];
        // A pre-upgrade suite ID may also be a member of another suite.
        // Recheck that claim even when this suite's own membership is unchanged.
        await SuiteMembership.RequireAvailableAsync(_runStore, _runsDirectory, candidate.PlanRuns, candidate.SuiteRunId,
            checkMembers: true, cancellationToken, existingMembers).ConfigureAwait(false);
        // All proposed spellings now have confirmed ownership under the same
        // ordered leases that cover publication. Only now materialize them.
        _ = GetSuiteRunDirectory(candidate.SuiteRunId);
        RequireSuiteDocument(path);
        if (files is not null)
        {
            _ = files.GetRunDirectory(candidate.SuiteRunId);
            foreach (var child in candidate.PlanRuns) _ = files.GetRunDirectory(child.RunId);
        }
        var aggregate = await _runStore.LoadAsync(candidate.SuiteRunId, cancellationToken).ConfigureAwait(false);
        if (render is not null)
        {
            // Check the destination under the aggregate reservation, before
            // registering any new child. Older readable reports can be read-only.
            var aggregatePath = Path.Combine(aggregateDirectory, "run.json");
            DocumentSchemaGate.RequireWritable(SchemaDocumentTypes.TestRunRecord,
                aggregate?.SchemaVersion ?? SchemaVersions.TestRunRecord, SchemaVersions.TestRunRecord,
                aggregatePath, aggregate?.AppVersion);
        }
        if (aggregate is not null)
            RunSimulationEvidence.RequireMode(aggregate, scripted);
        var diagnostic = candidate.PlanRuns.Any(run => run.IsDiagnosticSelection);
        if ((aggregate is not null && aggregate.IsDiagnosticSelection != diagnostic)
            || (diagnostic && committed is not null && (!persistSuite || !string.IsNullOrEmpty(committed.ReportPdfPath))
                && !committed.PlanRuns.Any(run => run.IsDiagnosticSelection)))
        {
            throw new InvalidOperationException("This change would reclassify an existing suite report. Start a new suite instead.");
        }

        if (committed is null && aggregate is not null && !SuiteMembership.IsAggregate(aggregate))
            throw new InvalidDataException("A standalone run already uses this suite ID. Choose a unique ID.");
        if (diagnostic && render is null && !string.IsNullOrWhiteSpace(candidate.ReportPdfPath)
            && (aggregate is null || !aggregate.Reports.Any(report => report.PdfPath == candidate.ReportPdfPath)))
        {
            throw new InvalidOperationException("The suite report is not part of the saved diagnostic evidence.");
        }

        DocumentSchemaGate.RequireWritable(SchemaDocumentTypes.SuiteRunRecord, candidate.SchemaVersion, SchemaVersions.SuiteRunRecord, path);
        await CurrentDocumentFile.ValidateWriteDestinationAsync(path, AppJsonContext.Default.SuiteRunRecord,
            SchemaDocumentTypes.SuiteRunRecord, SchemaVersions.SuiteRunRecord, cancellationToken).ConfigureAwait(false);

        // Bind every embedded record to its independently mapped run directory before history can be interpreted.
        foreach (var child in candidate.PlanRuns)
            RunEvidenceFiles.BindToRunDirectory(child, memberDirectories[child.RunId]);

        // Refresh all candidates before any child write. A later or embedded-only member can still veto the batch.
        foreach (var child in candidate.PlanRuns)
        {
            // A report service and its suite store can share a directory but
            // enforce different partitions. Check both before the first write.
            files?.RequireExecutionMode(child);
            if (reportFiles != files) reportFiles?.RequireExecutionMode(child);
            if (SuiteMembership.IsAggregate(child))
                throw new InvalidDataException("A suite aggregate cannot be used as a member run.");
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
            var stored = await _runStore.LoadAsync(child.RunId, cancellationToken).ConfigureAwait(false);
            if (existingMembers.TryGetValue(child.RunId, out var version))
                SuiteMembership.RequireMatchingSchema((stored ?? child).SchemaVersion, version);
            if (stored is not null)
            {
                if (reportFiles != files) reportFiles?.RequireExecutionMode(stored);
                if (SuiteMembership.IsAggregate(stored))
                    throw new InvalidDataException("A member run ID belongs to an existing suite report. Choose a unique ID.");
                ReportRevisions.MergeHistory(child, stored);
                existingMembers[child.RunId] = stored.SchemaVersion;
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

        Task SaveMemberAsync(TestRunRecord child)
        {
            return files is null
                ? _runStore.SaveAsync(child, cancellationToken)
                : files.SaveSuiteMemberAsync(child, cancellationToken);
        }

        // Establish new identities before the first PDF. Existing members are
        // locked and can retain their committed verdict if rendering fails.
        foreach (var child in candidate.PlanRuns)
        {
            if (render is null || !existingMembers.ContainsKey(child.RunId))
                await SaveMemberAsync(child).ConfigureAwait(false);
        }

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
            {
                if (existingMembers.ContainsKey(child.RunId))
                    await SaveMemberAsync(child).ConfigureAwait(false);
            }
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
        {
            if (candidate.PlanRuns.FirstOrDefault(r => r.RunId == member.RunId) is { } saved
                && saved.IsDiagnosticSelection == member.IsDiagnosticSelection)
            {
                ReportRevisions.PublishHistory(member, saved);
            }
        }

        return candidate.ReportPdfPath;
    }

    public async Task<SuiteRunRecord?> LoadAsync(string suiteRunId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = SuiteDirectoryPath(suiteRunId);
        var parent = Path.GetDirectoryName(directory)!;
        RunEvidenceFiles.RequireOrdinaryDirectory(_runsDirectory);
        if (!SuiteMembership.Exists(parent)) return null;
        RunEvidenceFiles.RequireOrdinaryDirectory(parent);
        if (!SuiteMembership.Exists(directory)) return null;
        RunEvidenceFiles.RequireOrdinaryDirectory(directory);
        var path = Path.Combine(directory, "suite-run.json");
        RequireSuiteDocument(path);
        var (suite, status, bytes) = await CurrentDocumentFile.ReadWithBytesAsync(path, AppJsonContext.Default.SuiteRunRecord,
            SchemaDocumentTypes.SuiteRunRecord, SchemaVersions.SuiteRunRecord, cancellationToken).ConfigureAwait(false);
        if (suite is null) return null;
        if (bytes is null
            || !RunEvidenceFiles.MatchesDocument(directory, path, bytes))
        {
            throw new InvalidDataException("Saved suite changed while its ownership record was being read.");
        }

        RequireSuiteIdentity(suite, suiteRunId);
        var memberDirectories = RequireMemberMapping(suite.PlanRuns, create: true);
        suite.StoredSchemaVersion = status.StoredVersion;
        suite.IsSchemaReadOnly = status.IsReadOnly;
        foreach (var child in suite.PlanRuns)
        {
            (_runStore as FileRunStore)?.RequireExecutionMode(child);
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

    private Dictionary<string, string> RequireMemberMapping(IReadOnlyList<TestRunRecord> members, bool create)
    {
        if (members is null || members.Any(member => member is null))
            throw new InvalidDataException("Saved suite has incomplete member records.");
        if (members.Any(member => member.HasWorkerLoss))
            throw new InvalidDataException("A saved suite cannot contain partial worker diagnostics.");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var directories = new HashSet<string>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var member in members)
        {
            if (string.IsNullOrWhiteSpace(member.RunId) || result.ContainsKey(member.RunId))
                throw new InvalidDataException("Saved suite has duplicate or empty member identities.");
            var directory = create ? _runStore.GetRunDirectory(member.RunId) : FileRunStore.DestinationPath(_runStore, member.RunId);
            result.Add(member.RunId, directory);
            if (create || _runStore is not FileRunStore) RunEvidenceFiles.RequireOrdinaryDirectory(directory);
            if (!directories.Add(Path.GetFullPath(directory))
                || !PathContainment.IsUnderRoot(_runsDirectory, directory))
            {
                throw new InvalidDataException("Saved suite members do not map unambiguously beneath the trusted run store.");
            }
        }
        return result;
    }

    private static void RequireSuiteIdentity(SuiteRunRecord suite, string expectedId)
    {
        if (string.IsNullOrWhiteSpace(suite.SuiteRunId)
            || !string.Equals(suite.SuiteRunId, expectedId, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Saved suite identity does not match its independently selected directory.");
        }
    }

    private static void RequireSuiteDocument(string path)
    {
        RunEvidenceFiles.RequireRunDocument(path);
        RunEvidenceFiles.RequireRunDocument(path + ".bak");
    }

    private static string Sanitize(string id) => HardwareTest.Core.IO.PortableFileNames.Sanitize(id);
}
