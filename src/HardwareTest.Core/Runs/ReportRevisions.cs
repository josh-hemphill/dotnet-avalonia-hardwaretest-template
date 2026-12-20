using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.IO;
using HardwareTest.Core.Serialization;
using HardwareTest.Core.Time;

namespace HardwareTest.Core.Runs;

public static class ReportRevisions
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> WriteGates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);

    // Use the same key for names that refer to one directory on Windows,
    // including when staging a station data directory on Linux.
    private static string GateKey(string directory) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)).TrimEnd('.', ' ');

    public static async Task<IDisposable> LockAsync(string runDirectory, CancellationToken cancellationToken)
    {
        var gate = Gates.GetOrAdd(GateKey(runDirectory), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Lease(gate);
    }

    public static async Task<IDisposable> LockWriteAsync(string runDirectory, CancellationToken cancellationToken)
    {
        var gate = WriteGates.GetOrAdd(GateKey(runDirectory), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Lease(gate);
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    internal static async Task<IDisposable> LockAllAsync(IEnumerable<string> directories, CancellationToken cancellationToken,
        bool writes = false)
    {
        var leases = new List<IDisposable>();
        try
        {
            foreach (var directory in directories.Select(GateKey).Distinct(StringComparer.OrdinalIgnoreCase)
                         .Order(StringComparer.OrdinalIgnoreCase))
            {
                var lease = writes ? LockWriteAsync(directory, cancellationToken) : LockAsync(directory, cancellationToken);
                leases.Add(await lease.ConfigureAwait(false));
            }

            return new CompositeLease(leases);
        }
        catch
        {
            new CompositeLease(leases).Dispose();
            throw;
        }
    }

    private sealed class CompositeLease(List<IDisposable> leases) : IDisposable
    {
        public void Dispose()
        {
            for (var index = leases.Count - 1; index >= 0; index--) leases[index].Dispose();
        }
    }

    public static TestRunRecord Clone(TestRunRecord run)
    {
        CommissioningKey.RequireCollections(run);
        RunEvidenceFiles.RequireCompleteEvidence(run);
        var copy = JsonSerializer.Deserialize(JsonSerializer.Serialize(run, AppJsonContext.Default.TestRunRecord),
            AppJsonContext.Default.TestRunRecord)!;
        copy.IsSchemaReadOnly = run.IsSchemaReadOnly;
        copy.StoredSchemaVersion = run.StoredSchemaVersion;
        copy.EvidenceDirectory = run.EvidenceDirectory;
        return copy;
    }

    internal static async Task<(TestRunRecord Run, RunEvidenceSnapshot? Baseline)> CaptureInputsAsync(
        TestRunRecord run, IRunStore store, CancellationToken cancellationToken,
        FileSuiteRunStore.Publication publication = FileSuiteRunStore.Publication.SingleRun)
    {
        // Reject aliases before a case-insensitive lookup can restore somebody else's sole backup.
        await FileSuiteRunStore.RequireCompatibleAggregateAsync(run, store, cancellationToken, publication).ConfigureAwait(false);
        var baseline = await store.LoadEvidenceSnapshotAsync(run.RunId, cancellationToken).ConfigureAwait(false);
        if (baseline is not null) RunSimulationEvidence.RequireMode(run, baseline.Run.Simulation is not null);
        var candidate = Clone(baseline?.Run ?? run);
        if (candidate.IsDiagnosticSelection != run.IsDiagnosticSelection)
            await FileSuiteRunStore.RequireCompatibleAggregateAsync(candidate, store, cancellationToken, publication).ConfigureAwait(false);
        if (baseline is null) await RefreshHistoryAsync(candidate, store, cancellationToken).ConfigureAwait(false);
        RunEvidenceFiles.BindToRunDirectory(candidate, store.GetRunDirectory(candidate.RunId));
        StationHealthEvidence.Validate(candidate, seal: true);
        return (candidate, baseline);
    }

    internal static byte[] RenderedEvidenceIdentity(TestRunRecord run)
    {
        var copy = Clone(run);
        StationHealthEvidence.Validate(copy, seal: true);
        copy.Attestations = [];
        copy.Reports = [];
        return JsonSerializer.SerializeToUtf8Bytes(copy, AppJsonContext.Default.TestRunRecord);
    }

    internal static bool SameRenderedEvidence(TestRunRecord a, TestRunRecord b)
        => RenderedEvidenceIdentity(a).AsSpan().SequenceEqual(RenderedEvidenceIdentity(b));

    public static async Task RefreshHistoryAsync(TestRunRecord run, IRunStore store, CancellationToken cancellationToken,
        IReadOnlyList<string>? publishedWorkingKinds = null)
    {
        var committed = await store.LoadAsync(run.RunId, cancellationToken).ConfigureAwait(false);
        if (committed is null) return;
        MergeHistory(run, committed, publishedWorkingKinds);
    }

    internal static void MergeHistory(TestRunRecord run, TestRunRecord committed,
        IReadOnlyList<string>? publishedWorkingKinds = null, bool publishingAggregate = false)
    {
        if (committed.IsSchemaReadOnly)
        {
            throw new SchemaReadOnlyException(DocumentSchemaGate.Evaluate(
            SchemaDocumentTypes.TestRunRecord, committed.StoredSchemaVersion, SchemaVersions.TestRunRecord, committed.AppVersion));
        }

        if (!string.Equals(run.RunId, committed.RunId, StringComparison.Ordinal))
            throw new InvalidDataException("This run directory already belongs to a different run.");
        // A store that reads both partitions can update either one, but a
        // saved attempt must stay in the mode in which it was recorded.
        RunSimulationEvidence.RequireMode(run, committed.Simulation is not null);
        // Coordinated publication may fill in a missing legacy aggregate
        // marker. A direct save must preserve the role in both directions.
        if (SuiteMembership.IsAggregate(committed) != SuiteMembership.IsAggregate(run)
            && !(publishingAggregate && SuiteMembership.IsAggregate(run)))
        {
            throw new InvalidOperationException("Reload the original run or suite aggregate before editing it.");
        }

        if (committed.HasWorkerLoss || (run.HasWorkerLoss && (!committed.IsInProgress
            || committed.SchemaVersion < SchemaVersions.WorkerLossTestRunRecord || committed.Reports.Count != 0
            || committed.Attestations.Count != 0)))
        {
            throw new InvalidOperationException("Partial worker diagnostics are immutable and can only finish their original attempt.");
        }

        if (run.InitialPlotPolicy != committed.InitialPlotPolicy)
            throw new InvalidOperationException("The saved initial plot policy cannot be changed. Reload the original run.");
        if (run.Selection != committed.Selection)
            throw new InvalidOperationException("The saved step selection cannot be changed.");
        if (run.IsDiagnosticSelection != committed.IsDiagnosticSelection)
            throw new InvalidOperationException("The saved diagnostic scope cannot be changed. Reload the original run.");

        // A regenerated aggregate or a fresh child DTO can default to the
        // current schema even when its stored ordinary run is still v5.
        run.SchemaVersion = committed.SchemaVersion;
        var issued = committed.Reports.Where(r => ReportArtifactRoles.IsIssued(r.Role)).ToList();
        issued.AddRange(run.Reports.Where(r => ReportArtifactRoles.IsIssued(r.Role)
            && !issued.Any(c => c.RevisionId == r.RevisionId && (r.RevisionId is not null || c.PdfPath == r.PdfPath)
                && string.Equals(c.Kind, r.Kind, StringComparison.OrdinalIgnoreCase))));
        var replacements = (publishedWorkingKinds ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var currentWorking = committed.Reports.Where(r => ReportArtifactRoles.IsWorking(r.Role) && !replacements.Contains(r.Kind)).ToArray();
        var currentKinds = currentWorking.Select(r => r.Kind).ToHashSet(StringComparer.OrdinalIgnoreCase);
        run.Reports =
        [
            .. run.Reports.Where(r => !ReportArtifactRoles.IsIssued(r.Role) &&
                (!ReportArtifactRoles.IsWorking(r.Role) || !currentKinds.Contains(r.Kind))),
            .. currentWorking,
            .. issued,
        ];
        var stamps = committed.Attestations.ToList();
        stamps.AddRange(run.Attestations.Where(a => !stamps.Any(c => c.RevisionId == a.RevisionId
            && string.Equals(c.ReportKind, a.ReportKind, StringComparison.OrdinalIgnoreCase)
            && (a.RevisionId is not null || c.SidecarPath == a.SidecarPath))));
        run.Attestations = stamps;
    }

    public static void PublishHistory(TestRunRecord destination, TestRunRecord source)
    {
        if (destination.RunId != source.RunId || destination.Selection != source.Selection
            || destination.IsDiagnosticSelection != source.IsDiagnosticSelection
            || (destination.Simulation is null) != (source.Simulation is null))
        {
            return;
        }

        destination.InitialPlotPolicy = source.InitialPlotPolicy;
        destination.Reports = source.Reports;
        destination.Attestations = source.Attestations;
        destination.OperatorName = source.OperatorName;
        destination.SchemaVersion = source.SchemaVersion;
        destination.StationHealthSha256 = source.StationHealthSha256;
        destination.EvidenceDirectory = source.EvidenceDirectory;
    }

    public static RunReportArtifact? Latest(TestRunRecord run, string kind) => LatestIssued(run.Reports, kind);

    public static RunReportArtifact? LatestWithPlotPolicy(TestRunRecord run, string kind)
        => LatestIssued(run.Reports.Where(report => report.PlotPolicy is not null), kind);

    private static RunReportArtifact? LatestIssued(IEnumerable<RunReportArtifact> reports, string kind) => reports
        .Select((artifact, index) => (artifact, index))
        .Where(item => ReportArtifactRoles.IsIssued(item.artifact.Role)
            && string.Equals(item.artifact.Kind, kind, StringComparison.OrdinalIgnoreCase))
        .OrderByDescending(item => item.artifact.RevisionNumber)
        .ThenByDescending(item => item.artifact.GeneratedAt)
        .ThenByDescending(item => item.index)
        .Select(item => item.artifact).FirstOrDefault();

}

public interface IReportRevisionStore
{
    Task CommitAsync(TestRunRecord run, string kind, byte[] pdf, ReportAttestationSidecar sidecar,
        CancellationToken cancellationToken = default, bool operationLockHeld = false);

    Task CommitFromEvidenceAsync(TestRunRecord run, string kind, byte[] pdf, ReportAttestationSidecar sidecar,
        RunEvidenceSnapshot? baseline, CancellationToken cancellationToken = default, bool operationLockHeld = false)
        => CommitAsync(run, kind, pdf, sidecar, cancellationToken, operationLockHeld);
}

/// Publishes a revision by saving its files first and the authoritative run record last.
/// Signing callers hold the shared per-run lock across compile/sign/commit and pass operationLockHeld.
/// Direct commit callers acquire that lock here.
public sealed class FileReportRevisionStore(IRunStore runs, IClock? clock = null) : IReportRevisionStore
{
    public Task CommitAsync(TestRunRecord run, string kind, byte[] pdf, ReportAttestationSidecar sidecar,
        CancellationToken cancellationToken = default, bool operationLockHeld = false)
        => CommitCoreAsync(run, kind, pdf, sidecar, null, true, cancellationToken, operationLockHeld);

    public Task CommitFromEvidenceAsync(TestRunRecord run, string kind, byte[] pdf, ReportAttestationSidecar sidecar,
        RunEvidenceSnapshot? baseline, CancellationToken cancellationToken = default, bool operationLockHeld = false)
        => CommitCoreAsync(run, kind, pdf, sidecar, baseline, false, cancellationToken, operationLockHeld);

    private async Task CommitCoreAsync(TestRunRecord destinationRun, string kind, byte[] pdf, ReportAttestationSidecar sidecar,
        RunEvidenceSnapshot? baseline, bool loadBaseline, CancellationToken cancellationToken, bool operationLockHeld)
    {
        var run = ReportRevisions.Clone(destinationRun);
        if (run.IsDiagnosticSelection) throw new InvalidOperationException("Diagnostic selections cannot be certified.");
        var runDirectory = await FileRunStore.PrepareReportDirectoryAsync(runs, run, cancellationToken).ConfigureAwait(false);
        using var operation = operationLockHeld ? null : await ReportRevisions.LockAsync(runDirectory, cancellationToken).ConfigureAwait(false);
        await FileSuiteRunStore.RequireCompatibleAggregateAsync(run, runs, cancellationToken).ConfigureAwait(false);
        if (loadBaseline)
        {
            baseline = await runs.LoadEvidenceSnapshotAsync(run.RunId, cancellationToken).ConfigureAwait(false);
            if (baseline is not null && !ReportRevisions.SameRenderedEvidence(run, baseline.Run))
                throw new InvalidOperationException("The saved run changed before the issued report could be published. Reload the run and retry.");
        }
        if (PortableFileNames.Sanitize(kind) != kind || kind is "." or "..")
            throw new ArgumentException("Report kind must be a portable filename.", nameof(kind));
        ReportEvidenceWriteGuard.RequireReportWritable(run, runDirectory);
        ReportEvidenceWriteGuard.RequireCompletedAttempt(run);
        if (run.Simulation is not null) throw new InvalidOperationException("Simulation reports support diagnostic use only.");
        var candidate = ReportRevisions.Clone(run);
        await ReportRevisions.RefreshHistoryAsync(candidate, runs, cancellationToken).ConfigureAwait(false);
        RunEvidenceFiles.BindToRunDirectory(candidate, runDirectory);
        var snapshot = RunEvidenceFiles.SerializeForPersistence(run, runDirectory);
        var snapshotHash = Convert.ToHexString(SHA256.HashData(snapshot));
        if (string.IsNullOrWhiteSpace(sidecar.Attestation.RunJsonSha256))
            sidecar.Attestation.RunJsonSha256 = snapshotHash;
        else if (!string.Equals(snapshotHash, sidecar.Attestation.RunJsonSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Issued report snapshot does not match the evidence that was signed.");
        var id = Guid.NewGuid().ToString("N");
        var parent = PathContainment.CombineUnderRoot(runDirectory, "issued", kind);
        var destination = Path.Combine(parent, id);
        var stage = Path.Combine(parent, ".staging-" + id);
        sidecar = JsonSerializer.Deserialize(JsonSerializer.Serialize(sidecar, AppJsonContext.Default.ReportAttestationSidecar),
            AppJsonContext.Default.ReportAttestationSidecar)!;
        var document = sidecar.Attestation;
        document.RevisionId = id;
        document.SidecarPath = Path.Combine("issued", kind, id, kind + "-" + id + ".attestation.json")
            .Replace('\\', '/');
        var artifact = new RunReportArtifact
        {
            Kind = kind,
            Title = ReportKinds.Title(kind),
            Role = ReportArtifactRoles.Issued,
            PlotPolicy = run.Reports.LastOrDefault(report => ReportArtifactRoles.IsWorking(report.Role)
                && string.Equals(report.Kind, kind, StringComparison.OrdinalIgnoreCase))?.PlotPolicy,
            RevisionId = id,
            RevisionNumber = candidate.Reports.Where(r => ReportArtifactRoles.IsIssued(r.Role)
                && string.Equals(r.Kind, kind, StringComparison.OrdinalIgnoreCase)).Select(r => r.RevisionNumber).DefaultIfEmpty().Max() + 1,
            PdfPath = Path.Combine(destination, kind + "-" + id + ".pdf"),
            GeneratedAt = (clock ?? SystemClock.Instance).UtcNow,
            RunSnapshotPath = Path.Combine(destination, "run.snapshot.json"),
        };
        candidate.Reports.Add(artifact);
        candidate.Attestations.Add(document);
        if (string.IsNullOrWhiteSpace(candidate.OperatorName)) candidate.OperatorName = document.DisplayName;
        _ = Directory.CreateDirectory(stage);
        var destinationCreated = false;
        try
        {
            await AtomicFile.WriteAllBytesAsync(Path.Combine(stage, kind + "-" + id + ".pdf"), pdf, cancellationToken).ConfigureAwait(false);
            await AtomicFile.WriteAllBytesAsync(Path.Combine(stage, "run.snapshot.json"), snapshot, cancellationToken).ConfigureAwait(false);
            await AtomicFile.WriteJsonAsync(Path.Combine(stage, kind + "-" + id + ".attestation.json"), sidecar,
                AppJsonContext.Default.ReportAttestationSidecar, cancellationToken).ConfigureAwait(false);
            artifact.SidecarSha256 = Convert.ToHexString(SHA256.HashData(
                await File.ReadAllBytesAsync(Path.Combine(stage, kind + "-" + id + ".attestation.json"), cancellationToken).ConfigureAwait(false)));
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(stage, destination);
            destinationCreated = true;
            RunEvidenceFiles.BindToRunDirectory(candidate, runDirectory);
            await runs.PublishReportEvidenceAsync(candidate, baseline, workingKinds: [], cancellationToken).ConfigureAwait(false);
            ReportRevisions.PublishHistory(destinationRun, candidate);
        }
        catch
        {
            if (destinationCreated && Directory.Exists(destination)) Directory.Delete(destination, recursive: true);
            throw;
        }
        finally
        {
            // Staging files never become visible before the authoritative run record references them.
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }
}
