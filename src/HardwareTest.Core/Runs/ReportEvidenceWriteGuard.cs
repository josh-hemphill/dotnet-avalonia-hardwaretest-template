using HardwareTest.Core.IO;
using HardwareTest.Core.Serialization;

namespace HardwareTest.Core.Runs;

internal static class ReportEvidenceWriteGuard
{
    // Suite PDFs are also published under runs/<suite id>. Check every
    // destination before a mixed-scope save can publish its first member.
    public static void RequireDistinctRunDirectories(SuiteRunRecord suite)
    {
        if (suite.PlanRuns is null || suite.PlanRuns.Any(child => child is null))
            throw new InvalidDataException("Suite has incomplete member records.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in suite.PlanRuns.Select(child => child.RunId).Prepend(suite.SuiteRunId))
        {
            var directory = PortableFileNames.Sanitize(id).TrimEnd('.', ' ');
            if (directory.Length == 0 || !names.Add(directory))
                throw new InvalidDataException("Suite and child run IDs must resolve to distinct run directories.");
        }
    }

    public static void RequireCompletedAttempt(TestRunRecord run)
    {
        if (run.HasWorkerLoss) throw new InvalidOperationException("Partial worker diagnostics cannot be reported, signed or exported.");
        if (run.IsInProgress) throw new InvalidOperationException("Wait for the run to finish before generating, certifying, or exporting reports.");
    }

    /// Validates the run and its persisted header before touching report files or stamps.
    public static void RequireReportWritable(TestRunRecord run, string runDirectory)
    {
        if (run.HasWorkerLoss) RequireCompletedAttempt(run);
        if (run.IsSchemaReadOnly)
        {
            var storedVersion = Math.Max(run.StoredSchemaVersion, run.SchemaVersion);
            if (storedVersion > SchemaVersions.TestRunRecord)
            {
                throw new SchemaReadOnlyException(DocumentSchemaGate.Evaluate(
                    SchemaDocumentTypes.TestRunRecord, storedVersion, SchemaVersions.TestRunRecord, run.AppVersion));
            }
            throw new InvalidOperationException("This run is read-only; reports cannot be changed.");
        }
        RunExecutionScopes.RequireConsistentEvidence(run);
        var documentPath = Path.Combine(runDirectory, "run.json");
        DocumentSchemaGate.RequireWritable(SchemaDocumentTypes.TestRunRecord, run.SchemaVersion,
            SchemaVersions.TestRunRecord, documentPath, run.AppVersion);
        RunEvidenceFiles.RequireRunDocument(documentPath);
        RunEvidenceFiles.RequireRunDocument(documentPath + ".bak");
        CurrentDocumentFile.ValidateWriteDestinationAsync(documentPath,
                AppJsonContext.Default.TestRunRecord, SchemaDocumentTypes.TestRunRecord, SchemaVersions.TestRunRecord)
            .GetAwaiter().GetResult();
        StationHealthEvidence.Validate(run);
        _ = CommissioningKey.Resolve(run);
        RunEvidenceFiles.Validate(run, runDirectory);
    }
}
