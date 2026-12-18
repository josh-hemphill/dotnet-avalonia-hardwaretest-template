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
        _runsDirectory = runsDirectory;
        _ = Directory.CreateDirectory(_runsDirectory);
    }

    public string GetSuiteRunDirectory(string suiteRunId)
    {
        var dir = PathContainment.CombineUnderRoot(_runsDirectory, "suites", Sanitize(suiteRunId));
        _ = Directory.CreateDirectory(dir);
        return dir;
    }

    // The aggregate can be absent until the first PDF. Ordinary run writers
    // and report callers must respect the suite already saved under this ID.
    internal static async Task RequireCompatibleAggregateAsync(TestRunRecord run, IRunStore store, CancellationToken token)
    {
        if (run.IsDiagnosticSelection) return;
        var root = Path.GetDirectoryName(store.GetRunDirectory(run.RunId))!;
        var path = PathContainment.CombineUnderRoot(root, "suites", Sanitize(run.RunId), "suite-run.json");
        if (!File.Exists(path)) return;
        var saved = await new FileSuiteRunStore(store, root).LoadAsync(run.RunId, token).ConfigureAwait(false);
        if (saved is null || saved.PlanRuns.Any(member => member.IsDiagnosticSelection))
            throw new InvalidOperationException("Cannot use a saved diagnostic suite ID for an ordinary run or report.");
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
        var aggregateDirectory = _runStore.GetRunDirectory(candidate.SuiteRunId);
        using var members = await ReportRevisions.LockAllAsync(candidate.PlanRuns.Select(r => _runStore.GetRunDirectory(r.RunId))
            .Append(aggregateDirectory), cancellationToken).ConfigureAwait(false);
        // Exclude a competing direct SaveAsync before the first aggregate exists.
        // A renderer takes its own write lease and checks its publication baseline.
        using var reservation = render is null
            ? await ReportRevisions.LockWriteAsync(aggregateDirectory, cancellationToken).ConfigureAwait(false) : null;
        var aggregate = await _runStore.LoadAsync(candidate.SuiteRunId, cancellationToken).ConfigureAwait(false);
        var diagnostic = candidate.PlanRuns.Any(run => run.IsDiagnosticSelection);
        if ((aggregate is not null && aggregate.IsDiagnosticSelection != diagnostic)
            || (diagnostic && committed is not null && (!persistSuite || !string.IsNullOrEmpty(committed.ReportPdfPath))
                && !committed.PlanRuns.Any(run => run.IsDiagnosticSelection)))
            throw new InvalidOperationException("This change would reclassify an existing suite report. Start a new suite instead.");
        if (diagnostic && render is null && !string.IsNullOrWhiteSpace(candidate.ReportPdfPath)
            && (aggregate is null || !aggregate.Reports.Any(report => report.PdfPath == candidate.ReportPdfPath)))
            throw new InvalidOperationException("The suite report is not part of the saved diagnostic evidence.");
        var path = Path.Combine(dir, "suite-run.json");
        DocumentSchemaGate.RequireWritable(SchemaDocumentTypes.SuiteRunRecord, candidate.SchemaVersion, SchemaVersions.SuiteRunRecord, path);
        await CurrentDocumentFile.ValidateWriteDestinationAsync(path, AppJsonContext.Default.SuiteRunRecord,
            SchemaDocumentTypes.SuiteRunRecord, SchemaVersions.SuiteRunRecord, cancellationToken).ConfigureAwait(false);
        // Validate the whole batch before saving any child.
        foreach (var child in candidate.PlanRuns)
        {
            if (child.IsSchemaReadOnly)
            {
                throw new SchemaReadOnlyException(DocumentSchemaGate.Evaluate(
                SchemaDocumentTypes.TestRunRecord, child.StoredSchemaVersion, SchemaVersions.TestRunRecord, child.AppVersion));
            }

            DocumentSchemaGate.RequireWritable(SchemaDocumentTypes.TestRunRecord, child.SchemaVersion, SchemaVersions.TestRunRecord,
                Path.Combine(_runStore.GetRunDirectory(child.RunId), "run.json"), child.AppVersion);
            await CurrentDocumentFile.ValidateWriteDestinationAsync(Path.Combine(_runStore.GetRunDirectory(child.RunId), "run.json"),
                AppJsonContext.Default.TestRunRecord, SchemaDocumentTypes.TestRunRecord, SchemaVersions.TestRunRecord,
                cancellationToken).ConfigureAwait(false);
            await RequireCompatibleAggregateAsync(child, _runStore, cancellationToken).ConfigureAwait(false);
            if (render is not null) ReportEvidenceWriteGuard.RequireReportWritable(child, _runStore.GetRunDirectory(child.RunId));
            RunExecutionScopes.RequireConsistentEvidence(child);
            StationHealthEvidence.Validate(child, seal: true);
            _ = CommissioningKey.Resolve(child);
            await ReportRevisions.RefreshHistoryAsync(child, _runStore, cancellationToken).ConfigureAwait(false);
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
        }
        foreach (var planRun in candidate.PlanRuns)
        {
            await _runStore.SaveAsync(planRun, cancellationToken).ConfigureAwait(false);
        }

        await CurrentDocumentFile.WriteAsync(
                path,
                candidate,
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
        var (suite, status) = await CurrentDocumentFile.ReadAsync(path, AppJsonContext.Default.SuiteRunRecord,
            SchemaDocumentTypes.SuiteRunRecord, SchemaVersions.SuiteRunRecord, cancellationToken).ConfigureAwait(false);
        if (suite is null) return null;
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
        }

        return suite;
    }

    private static string Sanitize(string id) => HardwareTest.Core.IO.PortableFileNames.Sanitize(id);
}
