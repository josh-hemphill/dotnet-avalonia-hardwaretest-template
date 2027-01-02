using HardwareTest.Core.Serialization;

namespace HardwareTest.Core.Runs;

/// An observation is skipped only by an explicit producer verdict. A missing reading is never a verdict.
public static class ObservationVerdict
{
    public const string Skipped = "Skipped";

    public static bool IsSkipped(string? verdict)
    {
        if (verdict is null) return false;
        var text = verdict.Trim();
        return string.Equals(text, "NA", StringComparison.OrdinalIgnoreCase)
            || string.Equals(text, "N/A", StringComparison.OrdinalIgnoreCase)
            || string.Equals(text, Skipped, StringComparison.OrdinalIgnoreCase);
    }

    /// An actual measurement, whether or not its publisher judged it.
    public static bool IsReading(StoredSample row)
        => !row.IsSkipped && row.RowVerdict is null or "Pass" && row.InstrumentStatus is null or "Valid"
            && (double.IsFinite(row.Value) || row.InstrumentBoolean is not null || row.InstrumentCount is not null);

    internal static void RequireConsistentEvidence(TestRunRecord run)
    {
        if (run.Samples is null) throw new InvalidDataException("Run samples are missing.");
        // Older files can contain arbitrary verdict text. Preserve their original
        // schema, but never allow the new disposition or reasons under that header.
        var legacy = run.SchemaVersion < SchemaVersions.SkippedObservations;
        if (legacy && (run.Result == RunResult.Skipped || run.ReferenceBackendResult == RunResult.Skipped))
            throw new InvalidDataException("Skipped runs require run schema 9 or later.");

        // A suite summary repeats rows from members that each passed this check under their
        // own schema. An older member can hold an "NA" verdict from before reasons existed.
        var checkedAlready = legacy || SuiteMembership.IsAggregate(run);
        var hasSkipped = false;
        foreach (var row in run.Samples)
        {
            if (row is null) throw new InvalidDataException("Run samples contain a null entry.");
            if (legacy && row.SkipReason is not null)
                throw new InvalidDataException("Skip reasons require run schema 9 or later.");
            if (!row.IsSkipped)
            {
                if (row.SkipReason is not null) throw new InvalidDataException("A skip reason requires a skipped observation.");
                continue;
            }
            hasSkipped = true;
            if (!checkedAlready && run.Result == RunResult.Passed && (string.IsNullOrWhiteSpace(row.SkipReason)
                || string.IsNullOrWhiteSpace(row.EffectiveMetricKey)))
            {
                throw new InvalidDataException("A passing run requires an identity and reason for each skipped observation.");
            }
        }

        var waits = (run.Steps ?? []).Concat((run.StepAttempts ?? []).SelectMany(ledger => ledger?.Attempts ?? []))
            .Select(step => step?.TimedWait).OfType<TimedWaitResult>().ToArray();
        if ((waits.Length > 0 || run.SuiteTimedWaits is not null) && run.SchemaVersion < SchemaVersions.TimedWaits)
            throw new InvalidDataException("Timed waits require run schema 11 or later.");
        if (waits.Any(wait => !wait.IsValid()))
            throw new InvalidDataException("A timed wait has an invalid duration or outcome.");
        if (run.SuiteTimedWaits is { } suite && (!SuiteMembership.IsAggregate(run) || suite.Any(wait => wait?.IsValid() != true)))
            throw new InvalidDataException("Suite timed waits belong to a suite and each one needs its run, duration and outcome.");
        if (checkedAlready) return;
        if (!hasSkipped && run.Result == RunResult.Skipped && !waits.Any(wait => wait.Outcome == TimedWaitResult.Skipped))
            throw new InvalidDataException("A skipped run requires an explicit skipped observation or timed wait.");
        if (hasSkipped && run.Result == RunResult.Passed
            && !run.Samples.Any(row => row.RowVerdict == "Pass" && double.IsFinite(row.Value))
            // A step can judge readings that another step took, so the two need not share an ID.
            // Prompts and cleanup pass without any reading and are not evidence.
            && !(run.Samples.Any(IsReading) && run.Steps?.Any(step => step is { Passed: true, Message: "Pass" }) == true))
        {
            throw new InvalidDataException("Skipped observations alone cannot establish a passing run.");
        }
    }
}
