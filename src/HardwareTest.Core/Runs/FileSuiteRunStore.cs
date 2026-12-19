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

    public async Task SaveAsync(SuiteRunRecord suiteRun, CancellationToken cancellationToken = default)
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

        var dir = GetSuiteRunDirectory(suiteRun.SuiteRunId);
        var path = Path.Combine(dir, "suite-run.json");
        RequireSuiteDocument(path);
        using var write = await ReportRevisions.LockWriteAsync(dir, cancellationToken).ConfigureAwait(false);
        var committed = await LoadAsync(suiteRun.SuiteRunId, cancellationToken).ConfigureAwait(false);
        if (committed?.IsSchemaReadOnly == true)
        {
            var future = committed.PlanRuns.FirstOrDefault(r => r.IsSchemaReadOnly);
            throw new SchemaReadOnlyException(DocumentSchemaGate.Evaluate(
                future is null ? SchemaDocumentTypes.SuiteRunRecord : SchemaDocumentTypes.TestRunRecord,
                future?.StoredSchemaVersion ?? committed.StoredSchemaVersion,
                future is null ? SchemaVersions.SuiteRunRecord : SchemaVersions.TestRunRecord));
        }
        var candidate = JsonSerializer.Deserialize(JsonSerializer.Serialize(suiteRun, AppJsonContext.Default.SuiteRunRecord),
            AppJsonContext.Default.SuiteRunRecord)!;
        candidate.PlanRuns = [.. suiteRun.PlanRuns.Select(ReportRevisions.Clone)];
        if (committed is not null)
        {
            foreach (var member in committed.PlanRuns)
            {
                var incoming = candidate.PlanRuns.FirstOrDefault(r => r.RunId == member.RunId);
                if (incoming is null) candidate.PlanRuns.Add(ReportRevisions.Clone(member));
                else ReportRevisions.MergeHistory(incoming, member);
            }
        }
        var memberDirectories = RequireMemberMapping(candidate.PlanRuns);
        using var members = await ReportRevisions.LockAllAsync(memberDirectories.Values,
            cancellationToken).ConfigureAwait(false);
        DocumentSchemaGate.RequireWritable(SchemaDocumentTypes.SuiteRunRecord, suiteRun.SchemaVersion, SchemaVersions.SuiteRunRecord, path);
        await CurrentDocumentFile.ValidateWriteDestinationAsync(path, AppJsonContext.Default.SuiteRunRecord,
            SchemaDocumentTypes.SuiteRunRecord, SchemaVersions.SuiteRunRecord, cancellationToken).ConfigureAwait(false);

        // Bind every embedded record to its independently mapped run directory before history can be interpreted.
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
            StationHealthEvidence.Validate(child, seal: true);
            _ = CommissioningKey.Resolve(child);
            await ReportRevisions.RefreshHistoryAsync(child, _runStore, cancellationToken).ConfigureAwait(false);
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

        foreach (var planRun in candidate.PlanRuns)
        {
            await _runStore.SaveAsync(planRun, cancellationToken).ConfigureAwait(false);
        }

        var persisted = JsonSerializer.Deserialize(JsonSerializer.Serialize(candidate, AppJsonContext.Default.SuiteRunRecord),
            AppJsonContext.Default.SuiteRunRecord)!;
        persisted.PlanRuns = [.. candidate.PlanRuns.Select(child =>
            RunEvidenceFiles.CloneForPersistence(child, memberDirectories[child.RunId]))];
        await CurrentDocumentFile.WriteAsync(
                path,
                persisted,
                AppJsonContext.Default.SuiteRunRecord,
                SchemaDocumentTypes.SuiteRunRecord, suiteRun.SchemaVersion, SchemaVersions.SuiteRunRecord, cancellationToken)
            .ConfigureAwait(false);
        foreach (var member in suiteRun.PlanRuns)
            ReportRevisions.PublishHistory(member, candidate.PlanRuns.First(r => r.RunId == member.RunId));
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
            || !RunEvidenceFiles.ReadAllBytes(directory, path, RunEvidenceLocation.RunRoot).AsSpan().SequenceEqual(bytes))
            throw new InvalidDataException("Saved suite changed while its ownership record was being read.");
        RequireSuiteIdentity(suite, suiteRunId);
        var memberDirectories = RequireMemberMapping(suite.PlanRuns);
        suite.StoredSchemaVersion = status.StoredVersion;
        suite.IsSchemaReadOnly = status.IsReadOnly;
        foreach (var child in suite.PlanRuns)
        {
            _ = CommissioningKey.Resolve(child);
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
