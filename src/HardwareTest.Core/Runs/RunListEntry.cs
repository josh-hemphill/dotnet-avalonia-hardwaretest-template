using System.Collections.Immutable;

namespace HardwareTest.Core.Runs;

/// A list projection and the external paths whose ownership can change independently of run.json.
internal sealed class RunListEntry
{
    private const int MaximumCharacters = 16 * 1024;
    private readonly record struct ReportPaths(string Pdf, string? Snapshot, RunEvidenceLocation Location);

    private readonly string _digest;
    private readonly ImmutableArray<ReportPaths> _reports;
    internal TestRunSummary Summary { get; }

    private RunListEntry(TestRunSummary summary, string digest, ImmutableArray<ReportPaths> reports)
        => (Summary, _digest, _reports) = (summary, digest, reports);

    internal async ValueTask<bool> MatchesAsync(string directory, string path, CancellationToken token)
    {
        if (Summary.RunId != Path.GetFileName(directory)) return false;
        var digest = await RunEvidenceFiles.TryHashRunDocumentAsync(directory, path, null, token).ConfigureAwait(false);
        if (digest is null || digest != _digest) return false;

        foreach (var report in _reports)
        {
            token.ThrowIfCancellationRequested();
            RunEvidenceFiles.RecheckReportPath(directory, report.Pdf, report.Location);
            if (!string.IsNullOrWhiteSpace(report.Snapshot))
                RunEvidenceFiles.RecheckReportPath(directory, report.Snapshot, report.Location);
        }
        return true;
    }

    internal static (TestRunSummary Summary, RunListEntry? Entry) Project(TestRunRecord run, string digest)
    {
        var summary = new TestRunSummary
        {
            RunId = run.RunId,
            PlanName = run.PlanName,
            PlanId = run.PlanId,
            ExecutionScope = run.ExecutionScope,
            Simulation = run.Simulation,
            HasWorkerLoss = run.HasWorkerLoss,
            WorkerDeliveryResult = run.WorkerDeliveryResult,
            SelectedStepPath = run.SelectedStepPath,
            StartedAt = run.StartedAt,
            Result = run.Result,
            DutSerial = run.DutSerial,
            DutPartNumber = run.DutPartNumber,
            SessionId = run.SessionId,
            OperatorName = run.OperatorName,
            IsSchemaReadOnly = run.IsSchemaReadOnly,
            SchemaVersion = run.StoredSchemaVersion,
        };

        // Limit retained strings too. Oversized headers and histories are still listed in full.
        string?[] fields = [run.RunId, run.PlanName, run.PlanId, run.ExecutionScope, run.SelectedStepPath,
            run.Simulation?.Mode, run.Simulation?.Digest, run.Simulation?.Scenario, run.DutSerial,
            run.DutPartNumber, run.SessionId, run.OperatorName];
        var characters = fields.Sum(field => (long)(field?.Length ?? 0));
        foreach (var report in run.Reports)
            characters += (long)report.PdfPath.Length + (report.RunSnapshotPath?.Length ?? 0);
        if (characters > MaximumCharacters) return (summary, null);

        var paths = run.Reports.Select(report => new ReportPaths(report.PdfPath, report.RunSnapshotPath,
            RunEvidenceFiles.LocationFor(report))).ToImmutableArray();
        return (summary, new RunListEntry(summary, digest, paths));
    }
}
