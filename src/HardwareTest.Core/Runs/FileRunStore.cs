using System.Collections.Immutable;
using System.Text.Json;
using HardwareTest.Core.IO;
using HardwareTest.Core.Serialization;
using Serilog;

namespace HardwareTest.Core.Runs;

public interface IRunStore
{
    Task SaveAsync(TestRunRecord run, CancellationToken cancellationToken = default);
    Task PublishReportEvidenceAsync(TestRunRecord run, RunEvidenceSnapshot? baseline, IReadOnlyList<string> workingKinds,
        CancellationToken cancellationToken = default) => SaveAsync(run, cancellationToken);
    Task<TestRunRecord?> LoadAsync(string runId, CancellationToken cancellationToken = default);
    async Task<RunEvidenceSnapshot?> LoadEvidenceSnapshotAsync(string runId, CancellationToken cancellationToken = default)
    {
        var directory = GetRunDirectory(runId);
        using var lease = await ReportRevisions.LockWriteAsync(directory, cancellationToken).ConfigureAwait(false);
        var path = Path.Combine(directory, "run.json");
        if (!File.Exists(path)) return null;
        var run = await LoadAsync(runId, cancellationToken).ConfigureAwait(false);
        return run is null ? null : new RunEvidenceSnapshot(run, await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false));
    }
    Task<IReadOnlyList<TestRunSummary>> ListAsync(CancellationToken cancellationToken = default);
    string GetRunDirectory(string runId);
}

public sealed record RunEvidenceSnapshot(TestRunRecord Run, byte[] Json);

public sealed class TestRunSummary
{
    public required string RunId { get; init; }
    public required string PlanName { get; init; }
    public string PlanId { get; init; } = string.Empty;
    public string? ExecutionScope { get; init; }
    internal bool IsDiagnosticSelection => ExecutionScope == RunExecutionScopes.DiagnosticSelection;
    public string? SelectedStepPath { get; init; }
    public bool HasWorkerLoss { get; init; }
    public RunResult? WorkerDeliveryResult { get; init; }
    public string ExecutionScopeText => RunExecutionScopes.WorkerLabel(HasWorkerLoss, WorkerDeliveryResult) + (Simulation is null ? "" : "Simulation · ") + RunExecutionScopes.Describe(ExecutionScope, SelectedStepPath);
    public RunSimulationEvidence? Simulation { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required RunResult Result { get; init; }
    public string? DutSerial { get; init; }
    public string? DutPartNumber { get; init; }
    public string? SessionId { get; init; }
    public string? OperatorName { get; init; }
    public bool IsSchemaReadOnly { get; init; }
    public int SchemaVersion { get; init; }
}

public sealed class FileRunStore : IRunStore
{
    // A store is scoped to one absolute station root and execution mode. Each completed
    // scan publishes a new bounded snapshot, dropping removed and unreadable records.
    private const int SummaryCapacity = 512;
    private const int SummaryValidatorVersion = 1;
    private readonly record struct SummaryKey(string Path, bool? Scripted, int Schema, int Validator);
    private volatile ImmutableDictionary<SummaryKey, RunListEntry> _summaries = [];
    private readonly string _runsDirectory;
    private readonly bool? _scriptedRuns;
    internal RunEvidenceFiles.DocumentCache<SuiteMembership> Memberships { get; } = new(MembershipContext.Default.SuiteMembership);

    public FileRunStore(string runsDirectory) : this(runsDirectory, null) { }

    public FileRunStore(string runsDirectory, bool? scriptedRuns)
    {
        _scriptedRuns = scriptedRuns;
        _runsDirectory = Path.GetFullPath(runsDirectory);
        _ = Directory.CreateDirectory(_runsDirectory);
        RunEvidenceFiles.RequireOrdinaryDirectory(_runsDirectory);
    }

    private string RunDirectoryPath(string runId) => PathContainment.CombineUnderRoot(_runsDirectory, Sanitize(runId));

    public string GetRunDirectory(string runId) => EnsureRunDirectory(RunDirectoryPath(runId));

    // Reservation keys and ownership checks must not create a directory. A
    // rejected alias would otherwise choose its spelling for a retained run.
    internal static string DestinationPath(IRunStore store, string id)
        => store is FileRunStore files ? files.RunDirectoryPath(id) : store.GetRunDirectory(id);

    internal static async Task<string> PrepareReportDirectoryAsync(IRunStore store, TestRunRecord run, CancellationToken token)
    {
        if (store is not FileRunStore files) return store.GetRunDirectory(run.RunId);
        if (files.ExistingRunDirectory(run.RunId, token) is { } existing) return existing;

        var path = files.RunDirectoryPath(run.RunId);
        using var write = await ReportRevisions.LockWriteAsync(path, token).ConfigureAwait(false);
        await FileSuiteRunStore.RequireCompatibleAggregateAsync(run, store, token).ConfigureAwait(false);
        return files.EnsureRunDirectory(path);
    }

    private string? ExistingRunDirectory(string runId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var directory = RunDirectoryPath(runId);
        RunEvidenceFiles.RequireOrdinaryDirectory(_runsDirectory);
        if (!SuiteMembership.Exists(directory)) return null;
        RunEvidenceFiles.RequireOrdinaryDirectory(directory);
        return directory;
    }

    private string EnsureRunDirectory(string dir)
    {
        RunEvidenceFiles.RequireOrdinaryDirectory(_runsDirectory);
        _ = Directory.CreateDirectory(dir);
        RunEvidenceFiles.RequireOrdinaryDirectory(dir);
        return dir;
    }

    public Task SaveAsync(TestRunRecord run, CancellationToken cancellationToken = default)
        => SaveAsync(run, publication: null, cancellationToken);

    public Task PublishReportEvidenceAsync(TestRunRecord run, RunEvidenceSnapshot? baseline, IReadOnlyList<string> workingKinds,
        CancellationToken cancellationToken = default)
        => SaveAsync(run, new ReportPublication(baseline, workingKinds), cancellationToken);

    internal Task PublishSuiteAggregateAsync(TestRunRecord run, RunEvidenceSnapshot? baseline, IReadOnlyList<string> workingKinds,
        CancellationToken cancellationToken)
        => SaveAsync(run, new ReportPublication(baseline, workingKinds, FileSuiteRunStore.Publication.Aggregate), cancellationToken, writeHeld: true);

    private sealed record ReportPublication(RunEvidenceSnapshot? Baseline, IReadOnlyList<string> WorkingKinds,
        FileSuiteRunStore.Publication Source = FileSuiteRunStore.Publication.SingleRun);

    // FileSuiteRunStore holds the ordered batch of member write leases.
    internal Task SaveSuiteMemberAsync(TestRunRecord run, CancellationToken cancellationToken)
        => SaveAsync(run, publication: null, cancellationToken, writeHeld: true);

    private async Task SaveAsync(TestRunRecord run, ReportPublication? publication, CancellationToken cancellationToken,
        bool writeHeld = false)
    {
        if (run.IsSchemaReadOnly)
        {
            throw new SchemaReadOnlyException(
                DocumentSchemaGate.Evaluate(
                    SchemaDocumentTypes.TestRunRecord,
                    run.StoredSchemaVersion > 0 ? run.StoredSchemaVersion : run.SchemaVersion,
                    SchemaVersions.TestRunRecord,
                    run.AppVersion));
        }

        var candidate = ReportRevisions.Clone(run);
        // Windows may normalize a trailing dot when opening the directory.
        // Join an existing suite reservation before creating or inspecting it.
        var dir = RunDirectoryPath(candidate.RunId);
        using var write = writeHeld ? null : await ReportRevisions.LockWriteAsync(dir, cancellationToken).ConfigureAwait(false);
        var source = publication?.Source ?? (writeHeld ? FileSuiteRunStore.Publication.Member : FileSuiteRunStore.Publication.SingleRun);
        await FileSuiteRunStore.RequireCompatibleAggregateAsync(candidate, this, cancellationToken, source).ConfigureAwait(false);
        _ = EnsureRunDirectory(dir);
        RequireOwnedRunId(candidate, candidate.RunId, dir);
        RequireReadableEvidence(candidate, dir, bindEvidencePaths: false);
        RequireRunDocumentFiles(Path.Combine(dir, "run.json"));
        DocumentSchemaGate.RequireWritable(SchemaDocumentTypes.TestRunRecord, candidate.SchemaVersion,
            SchemaVersions.TestRunRecord, Path.Combine(dir, "run.json"), candidate.AppVersion);
        RunEvidenceFiles.BindToRunDirectory(candidate, dir);
        StationHealthEvidence.Validate(candidate, seal: true);
        if (publication is null)
        {
            await ReportRevisions.RefreshHistoryAsync(candidate, this, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var stored = await LoadEvidenceSnapshotAsync(candidate.RunId, cancellationToken).ConfigureAwait(false);
            var expected = publication.Baseline;
            if (stored is null ? expected is not null : expected is null || !stored.Json.AsSpan().SequenceEqual(expected.Json))
                throw new InvalidOperationException("The saved run changed while report evidence was being prepared. Reload the run and retry.");
            if (stored is not null)
            {
                ReportRevisions.MergeHistory(candidate, stored.Run, publication.WorkingKinds,
                    publishingAggregate: publication.Source == FileSuiteRunStore.Publication.Aggregate);
            }
        }
        RunEvidenceFiles.BindToRunDirectory(candidate, dir);
        var persisted = RunEvidenceFiles.CloneForPersistence(candidate, dir);
        var path = Path.Combine(dir, "run.json");
        await CurrentDocumentFile.WriteAsync(path, persisted, AppJsonContext.Default.TestRunRecord,
                SchemaDocumentTypes.TestRunRecord, candidate.SchemaVersion, SchemaVersions.TestRunRecord,
                preserveIdenticalPrimary: publication is null && !writeHeld, cancellationToken)
            .ConfigureAwait(false);
        if (run.RunId == candidate.RunId && run.IsDiagnosticSelection == candidate.IsDiagnosticSelection)
            ReportRevisions.PublishHistory(run, candidate);
    }

    public async Task<TestRunRecord?> LoadAsync(string runId, CancellationToken cancellationToken = default)
    {
        var directory = ExistingRunDirectory(runId, cancellationToken);
        if (directory is null) return null;
        var path = Path.Combine(directory, "run.json");
        RequireRunDocumentFiles(path);
        var (run, status, bytes) = await CurrentDocumentFile.ReadWithBytesAsync(path, AppJsonContext.Default.TestRunRecord,
            SchemaDocumentTypes.TestRunRecord, SchemaVersions.TestRunRecord, cancellationToken).ConfigureAwait(false);
        if (run is null) return null;
        RequireExactDocumentBytes(directory, path, bytes);
        RequireOwnedRunId(run, runId, directory);
        RequireReadableEvidence(run, directory, bindEvidencePaths: true);
        ApplySchemaStatus(run, status);
        return run;
    }

    public async Task<RunEvidenceSnapshot?> LoadEvidenceSnapshotAsync(string runId, CancellationToken cancellationToken = default)
    {
        var directory = ExistingRunDirectory(runId, cancellationToken);
        if (directory is null) return null;
        var path = Path.Combine(directory, "run.json");
        RequireRunDocumentFiles(path);
        var (run, status, bytes) = await CurrentDocumentFile.ReadWithBytesAsync(path, AppJsonContext.Default.TestRunRecord,
            SchemaDocumentTypes.TestRunRecord, SchemaVersions.TestRunRecord, cancellationToken).ConfigureAwait(false);
        if (run is null || bytes is null) return null;
        RequireExactDocumentBytes(directory, path, bytes);
        RequireOwnedRunId(run, runId, directory);
        RequireReadableEvidence(run, directory, bindEvidencePaths: true);
        ApplySchemaStatus(run, status);
        return new RunEvidenceSnapshot(run, bytes);
    }

    public async Task<IReadOnlyList<TestRunSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = Directory.CreateDirectory(_runsDirectory);
        var previous = _summaries;
        var next = ImmutableDictionary.CreateBuilder<SummaryKey, RunListEntry>();
        var results = new List<TestRunSummary>();
        foreach (var dir in Directory.EnumerateDirectories(_runsDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(dir, "run.json");
            try
            {
                RunEvidenceFiles.RequireOrdinaryDirectory(dir);
                RequireRunDocumentFiles(path);
                if (!File.Exists(path) && !File.Exists(path + ".bak")) continue;

                var key = new SummaryKey(path, _scriptedRuns, SchemaVersions.TestRunRecord, SummaryValidatorVersion);
                if (previous.TryGetValue(key, out var cached)
                    && await cached.MatchesAsync(dir, path, cancellationToken).ConfigureAwait(false))
                {
                    results.Add(cached.Summary);
                    if (next.Count < SummaryCapacity) next[key] = cached;
                    continue;
                }

                var (summary, entry) = await ReadSummaryAsync(dir, path, cancellationToken).ConfigureAwait(false);
                if (summary is not null) results.Add(summary);
                if (entry is not null && next.Count < SummaryCapacity) next[key] = entry;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or UnsupportedDocumentSchemaException or SchemaReadOnlyException)
            {
                Log.Warning(ex, "Skipping unreadable run record at {Path}", path);
            }
        }

        var ordered = results.OrderByDescending(r => r.StartedAt).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        _summaries = next.ToImmutable();
        return ordered;
    }

    private async Task<(TestRunSummary? Summary, RunListEntry? Entry)> ReadSummaryAsync(
        string directory, string path, CancellationToken token)
    {
        for (var attempt = 0; attempt < RunEvidenceFiles.DocumentValidationAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (attempt > 0) RequireRunDocumentFiles(path);
            var (run, status, bytes) = await CurrentDocumentFile.ReadWithBytesAsync(path, AppJsonContext.Default.TestRunRecord,
                SchemaDocumentTypes.TestRunRecord, SchemaVersions.TestRunRecord, token).ConfigureAwait(false);
            if (run is null || bytes is null) return default;

            var digest = await RunEvidenceFiles.TryHashRunDocumentAsync(directory, path, bytes, token).ConfigureAwait(false);
            if (digest is null) continue; // Repeat decoding too, never pair two different revisions.
            RequireOwnedRunId(run, Path.GetFileName(directory), directory);
            RequireReadableEvidence(run, directory, bindEvidencePaths: true);
            ApplySchemaStatus(run, status);
            return RunListEntry.Project(run, digest);
        }

        throw new InvalidDataException("Saved run changed repeatedly while its summary was being read.");
    }

    private static void ApplySchemaStatus(TestRunRecord run, DocumentSchemaStatus status)
    {
        run.StoredSchemaVersion = status.StoredVersion;
        run.IsSchemaReadOnly = status.IsReadOnly;
    }

    private void RequireReadableEvidence(TestRunRecord run, string runDirectory, bool bindEvidencePaths)
    {
        StationHealthEvidence.Validate(run);
        _ = CommissioningKey.Resolve(run);
        RunExecutionScopes.RequireConsistentEvidence(run);
        RequireExecutionMode(run);

        if (bindEvidencePaths) RunEvidenceFiles.BindToRunDirectory(run, runDirectory);
        else RunEvidenceFiles.Validate(run, runDirectory);
    }

    internal void RequireExecutionMode(TestRunRecord run)
    {
        if (_scriptedRuns is { } scripted) RunSimulationEvidence.RequireMode(run, scripted);
    }

    private static void RequireRunDocumentFiles(string path)
    {
        RunEvidenceFiles.RequireRunDocument(path);
        RunEvidenceFiles.RequireRunDocument(path + ".bak");
    }

    private static void RequireExactDocumentBytes(string directory, string path, byte[]? expected)
    {
        if (expected is null
            || !RunEvidenceFiles.MatchesDocument(directory, path, expected))
        {
            throw new InvalidDataException("Saved run changed while its ownership record was being read.");
        }
    }

    private static void RequireOwnedRunId(TestRunRecord run, string expectedRunId, string directory)
    {
        if (string.IsNullOrWhiteSpace(run.RunId)
            || !string.Equals(run.RunId, expectedRunId, StringComparison.Ordinal)
            || !string.Equals(Path.GetFileName(directory), Sanitize(run.RunId),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidDataException("Saved run identity does not match its independently selected directory.");
        }
    }

    private static string Sanitize(string runId) => HardwareTest.Core.IO.PortableFileNames.Sanitize(runId);
}
