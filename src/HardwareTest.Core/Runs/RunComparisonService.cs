using HardwareTest.Core.Text;
using HardwareTest.FormulaEngine;

namespace HardwareTest.Core.Runs;

/// One metric row in a run-to-run comparison (aligned by EffectiveMetricKey).
public sealed class RunComparisonMetric
{
    public required string MetricKey { get; init; }
    public double? CurrentMean { get; init; }
    public double? PreviousMean { get; init; }
    public double? PercentDelta { get; init; }
    public string? Unit { get; init; }
    public bool Unavailable { get; init; }
    public string UnavailableReason { get; init; } = string.Empty;
}

/// Typed comparison of the opened run vs a previous same DUT+plan run.
public sealed class RunComparisonReport
{
    public string CurrentRunId { get; init; } = string.Empty;
    public string? PreviousRunId { get; init; }
    public DateTimeOffset? PreviousStartedAt { get; init; }
    public string OperatorSummary { get; init; } = string.Empty;
    public IReadOnlyList<RunComparisonMetric> Metrics { get; init; } = [];
}

public interface IRunComparisonService
{
    /// Compares <paramref name="current"/> to the latest earlier run with the same DUT serial and plan.
    Task<RunComparisonReport> CompareToPreviousAsync(
        TestRunRecord current,
        CancellationToken cancellationToken = default);

    Task<RunComparisonReport> CompareAsync(
        string currentRunId,
        string previousRunId,
        CancellationToken cancellationToken = default);
}

/// Local on-disk comparison; missing metrics are listed as unavailable (does not throw).
public sealed class RunComparisonService(IRunStore runStore) : IRunComparisonService
{
    private const string WorkerFailureMessage = "Partial worker diagnostics are unavailable for measurement comparison.";
    private readonly IRunStore _runStore = runStore;

    public async Task<RunComparisonReport> CompareToPreviousAsync(
        TestRunRecord current,
        CancellationToken cancellationToken = default)
    {
        if (current.HasWorkerLoss)
        {
            return Empty(current.RunId, WorkerFailureMessage);
        }

        if (string.IsNullOrWhiteSpace(current.DutSerial))
        {
            return Empty(current.RunId, "Compare with previous needs a DUT serial.");
        }

        if (string.IsNullOrWhiteSpace(current.PlanId) && string.IsNullOrWhiteSpace(current.PlanName))
        {
            return Empty(current.RunId, "Compare with previous needs a plan id or name.");
        }

        var summaries = await _runStore.ListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var candidate in PreviousCandidates(summaries, current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var previous = await _runStore.LoadAsync(candidate.RunId, cancellationToken).ConfigureAwait(false);
            // A listed attempt can finish with a skip or worker failure before loading.
            if (previous is { HasWorkerLoss: true } or { Result: RunResult.Skipped })
            {
                continue;
            }

            var storedCurrent = await _runStore.LoadAsync(current.RunId, cancellationToken).ConfigureAwait(false);
            return Compare(current.RunId, storedCurrent, previous);
        }

        return Empty(current.RunId, "No previous run for this DUT and plan.");
    }

    public async Task<RunComparisonReport> CompareAsync(
        string currentRunId,
        string previousRunId,
        CancellationToken cancellationToken = default)
    {
        var current = await _runStore.LoadAsync(currentRunId, cancellationToken).ConfigureAwait(false);
        var previous = await _runStore.LoadAsync(previousRunId, cancellationToken).ConfigureAwait(false);
        return Compare(currentRunId, current, previous);
    }

    private static RunComparisonReport Compare(string currentRunId, TestRunRecord? current, TestRunRecord? previous)
    {
        if (current is null)
        {
            return Empty(currentRunId, "Current run not found.");
        }

        if (previous is null)
        {
            return Empty(currentRunId, "Previous run not found.");
        }

        if (current.HasWorkerLoss || previous.HasWorkerLoss)
            return Empty(currentRunId, WorkerFailureMessage);
        if (current.IsDiagnosticSelection != previous.IsDiagnosticSelection)
            return Empty(currentRunId, "Diagnostic selections can only be compared with other diagnostic selections.");

        var currentMeans = ChannelMeans(current.Samples);
        var previousMeans = ChannelMeans(previous.Samples);
        var keys = currentMeans.Keys
            .Union(previousMeans.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var metrics = new List<RunComparisonMetric>(keys.Count);
        foreach (var key in keys)
        {
            var hasCurrent = currentMeans.TryGetValue(key, out var cur);
            var hasPrevious = previousMeans.TryGetValue(key, out var prev);
            if (!hasCurrent || !hasPrevious)
            {
                metrics.Add(new RunComparisonMetric
                {
                    MetricKey = key,
                    CurrentMean = cur.Mean,
                    PreviousMean = prev.Mean,
                    Unit = hasCurrent ? cur.Unit : prev.Unit,
                    Unavailable = true,
                    UnavailableReason = hasCurrent
                        ? "Not in previous run"
                        : "Not in current run",
                });
                continue;
            }

            if (cur.Mean is not { } currentMean || prev.Mean is not { } previousMean
                || !string.Equals(cur.Unit, prev.Unit, StringComparison.Ordinal))
            {
                metrics.Add(new RunComparisonMetric
                {
                    MetricKey = key,
                    Unavailable = true,
                    UnavailableReason = "Measurement units differ",
                });
                continue;
            }

            double? percent = null;
            if (Math.Abs(previousMean) > 1e-12)
            {
                percent = (currentMean - previousMean) / Math.Abs(previousMean) * 100.0;
            }

            metrics.Add(new RunComparisonMetric
            {
                MetricKey = key,
                CurrentMean = currentMean,
                PreviousMean = previousMean,
                PercentDelta = percent,
                Unit = cur.Unit,
            });
        }

        var shortPrev = ShortId.Display(previous.RunId);
        return new RunComparisonReport
        {
            CurrentRunId = current.RunId,
            PreviousRunId = previous.RunId,
            PreviousStartedAt = previous.StartedAt,
            Metrics = metrics,
            OperatorSummary = metrics.Count == 0
                ? $"Previous run {shortPrev} has no overlapping metrics."
                : $"Compared with previous {shortPrev} ({previous.StartedAt:u}).",
        };
    }

    private static IEnumerable<TestRunSummary> PreviousCandidates(IReadOnlyList<TestRunSummary> summaries, TestRunRecord current)
        => summaries
            .Where(s =>
                !s.HasWorkerLoss && s.Result != RunResult.Skipped
                && !string.Equals(s.RunId, current.RunId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.DutSerial, current.DutSerial, StringComparison.OrdinalIgnoreCase)
                && s.IsDiagnosticSelection == current.IsDiagnosticSelection
                && PlanMatches(s, current)
                && s.StartedAt < current.StartedAt)
            .OrderByDescending(s => s.StartedAt);

    private static bool PlanMatches(TestRunSummary summary, TestRunRecord current)
        => string.Equals(summary.PlanName, current.PlanName, StringComparison.OrdinalIgnoreCase)
           || string.Equals(summary.PlanName, current.PlanId, StringComparison.OrdinalIgnoreCase)
           || (!string.IsNullOrWhiteSpace(summary.PlanId)
               && (string.Equals(summary.PlanId, current.PlanId, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(summary.PlanId, current.PlanName, StringComparison.OrdinalIgnoreCase)));

    private static Dictionary<string, (double? Mean, string? Unit)> ChannelMeans(IEnumerable<StoredSample> samples)
        => samples
            .Where(s => !s.IsSkipped && double.IsFinite(s.Value) && !string.IsNullOrWhiteSpace(s.EffectiveMetricKey))
            .GroupBy(s => s.EffectiveMetricKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g =>
            {
                var units = g.Select(s => string.IsNullOrWhiteSpace(s.Unit) ? null : s.Unit)
                    .Distinct(StringComparer.Ordinal).Take(2).ToArray();
                return units.Length == 1 ? ((double? Mean, string? Unit))(SeriesStatistics.Mean([.. g.Select(s => s.Value)]), units[0]) : (null, null);
            }, StringComparer.OrdinalIgnoreCase);

    private static RunComparisonReport Empty(string currentRunId, string summary)
        => new()
        {
            CurrentRunId = currentRunId,
            OperatorSummary = summary,
        };
}
