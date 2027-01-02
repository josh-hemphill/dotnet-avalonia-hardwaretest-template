using HardwareTest.Core.Runs;
using HardwareTest.Core.Time;

namespace HardwareTest.Core.StationHealth;

/// Builds a station health record from a terminal stationHealth run.
public static class StationHealthRecorder
{
    public const string OffsetMetric = "cal.dc.offset";
    public const string AgeMetric = "cal.age.hours";

    public static StationHealthAttempt Begin(IStationHealthStore store, string profileId)
        => new(store, profileId);

    public static bool ShouldPersist(string? programKind, RunResult result, IReadOnlyList<StoredSample>? samples = null)
        => ProgramKinds.IsStationHealth(programKind)
           && result is RunResult.Passed or RunResult.Failed
           && HasHealthMetrics(samples);

    public static bool HasHealthMetrics(IReadOnlyList<StoredSample>? samples)
        => samples?.Any(s => IsMetric(s) && !string.Equals(s.CalibrationScalar ?? s.MetricKey, AgeMetric, StringComparison.OrdinalIgnoreCase)) == true;

    public static bool IsCalibrationName(string? name)
        => string.Equals(name, OffsetMetric, StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, AgeMetric, StringComparison.OrdinalIgnoreCase);

    private static bool IsMetric(StoredSample sample)
        => !sample.IsCapture && (sample.RowVerdict is null
            ? IsCalibrationName(sample.CalibrationScalar)
            : sample.RowVerdict is "Pass" or "Fail" && !string.IsNullOrWhiteSpace(sample.MetricKey));

    private static bool IsCached(StoredSample sample)
        => string.Equals(sample.ResultSource, SampleResultSources.Cached, StringComparison.OrdinalIgnoreCase);

    public static StationHealthRecord Create(
        string profileId,
        string? programId,
        string? runId,
        RunResult result,
        IReadOnlyList<StoredSample> samples,
        IClock clock)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(clock);
        var rows = samples.Where(IsMetric).ToArray();
        var now = clock.UtcNow;
        var measured = now;
        DateTimeOffset? expires = null;
        var verdict = result switch
        {
            // A station check cannot silently omit an explicitly skipped qualification input.
            RunResult.Passed when HasHealthMetrics(rows) && !samples.Any(sample => sample.IsSkipped) => StationHealthVerdicts.Pass,
            RunResult.Failed => StationHealthVerdicts.Fail,
            _ => StationHealthVerdicts.Error,
        };
        foreach (var row in rows)
        {
            if (row.RowVerdict == "Fail") verdict = StationHealthVerdicts.Fail;
            if (verdict != StationHealthVerdicts.Pass) continue;
            if (!double.IsFinite(row.Value) || (row.LimitLow is { } low && !double.IsFinite(low))
                || (row.LimitHigh is { } high && !double.IsFinite(high)) || row.LimitLow > row.LimitHigh)
            {
                verdict = StationHealthVerdicts.Error;
            }

            if (!IsCached(row))
            {
                if (row.ResultSource is not null && !string.Equals(row.ResultSource, SampleResultSources.Measured, StringComparison.OrdinalIgnoreCase))
                    verdict = StationHealthVerdicts.Error;
                continue;
            }

            // A mixed qualification is only as recent as its oldest input and expires at the first deadline.
            if (row.CachedMeasuredAt is not { } at || at == default || at > now
                || row.CachedExpiresAt is not { } until || until <= at)
            {
                verdict = StationHealthVerdicts.Error;
                continue;
            }
            if (at < measured) measured = at;
            if (expires is null || until < expires) expires = until;
        }

        var metrics = rows.Where(s => double.IsFinite(s.Value)).Select(s => new StationHealthMetric
        {
            Name = s.CalibrationScalar ?? s.MetricKey,
            Value = s.Value,
            Unit = string.IsNullOrWhiteSpace(s.Unit) ? null : s.Unit,
            LimitLow = s.LimitLow is { } low && double.IsFinite(low) ? low : null,
            LimitHigh = s.LimitHigh is { } high && double.IsFinite(high) ? high : null,
        }).ToList();
        var age = metrics.FirstOrDefault(m => string.Equals(m.Name, AgeMetric, StringComparison.OrdinalIgnoreCase));
        return new StationHealthRecord
        {
            ProfileId = string.IsNullOrWhiteSpace(profileId) ? FileStationHealthStore.DefaultProfileId : profileId.Trim(),
            MeasuredAt = verdict == StationHealthVerdicts.Pass ? measured : now,
            ExpiresAt = expires,
            Source = rows.Any(IsCached) ? StationHealthSources.Recalled : StationHealthSources.Queried,
            Verdict = verdict,
            ProgramId = programId,
            RunId = runId,
            Metrics = metrics,
            MaxAgeHours = age?.LimitHigh,
        };
    }

    public static async Task TryWriteAsync(
        IStationHealthStore store,
        IClock clock,
        string? programKind,
        string profileId,
        string? programId,
        string? runId,
        RunResult result,
        IReadOnlyList<StoredSample> samples,
        CancellationToken cancellationToken = default)
    {
        if (!ShouldPersist(programKind, result, samples)) return;
        ArgumentNullException.ThrowIfNull(store);
        var record = Create(profileId, programId, runId, result, samples, clock);
        await store.WriteAsync(record, cancellationToken).ConfigureAwait(false);
    }
}
