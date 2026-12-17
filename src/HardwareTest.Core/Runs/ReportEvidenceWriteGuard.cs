using HardwareTest.Core.IO;
using HardwareTest.Core.Serialization;

namespace HardwareTest.Core.Runs;

internal static class ReportEvidenceWriteGuard
{
    public static void RequireCompletedAttempt(TestRunRecord run)
    {
        if (run.IsInProgress) throw new InvalidOperationException("Wait for the run to finish before generating, certifying, or exporting reports.");
    }

    /// Validates the run and its persisted header before touching report files or stamps.
    public static void RequireReportWritable(TestRunRecord run, string runDirectory)
    {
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
        StationHealthEvidence.Validate(run);
        _ = CommissioningKey.Resolve(run);
        DocumentSchemaGate.RequireWritable(SchemaDocumentTypes.TestRunRecord, run.SchemaVersion,
            SchemaVersions.TestRunRecord, Path.Combine(runDirectory, "run.json"), run.AppVersion);
        CurrentDocumentFile.ValidateWriteDestinationAsync(Path.Combine(runDirectory, "run.json"),
                AppJsonContext.Default.TestRunRecord, SchemaDocumentTypes.TestRunRecord, SchemaVersions.TestRunRecord)
            .GetAwaiter().GetResult();
    }
}
