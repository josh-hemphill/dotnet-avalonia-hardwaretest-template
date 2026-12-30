using HardwareTest.Core.Runs;

namespace HardwareTest.OpenTap.Host;

internal sealed partial class ProgressResultListener
{
    [Flags]
    private enum Observations { None = 0, Pass = 1, Skip = 2, Fail = 4, Cancel = 8, Error = 16, Pending = 32, SkipWait = 64 }

    // Key by execution, never by name, authored step or "current" step. Result callbacks
    // can arrive on either side of completion, including after the next repeat starts.
    private readonly Dictionary<Guid, Observations> _observations = [];
    private readonly Dictionary<Guid, List<string>> _skipDetails = [];

    private void Observe(Guid id, Observations outcome)
        => _observations[id] = _observations.GetValueOrDefault(id) | outcome;

    private void ObserveRow(Guid id, StoredSample row, bool evaluated)
    {
        if (row.IsSkipped)
        {
            if (!_skipDetails.TryGetValue(id, out var details)) _skipDetails.Add(id, details = []);
            details.Add(row.SkipDescription);
            Observe(id, Observations.Skip);
            if (string.IsNullOrWhiteSpace(row.SkipReason) || string.IsNullOrWhiteSpace(row.MetricKey))
                Observe(id, Observations.Error);
        }
        else if (evaluated || row.RowVerdict is not null)
        {
            Observe(id, row.RowVerdict switch
            {
                "Pass" when double.IsFinite(row.Value) && !string.IsNullOrWhiteSpace(row.MetricKey) => Observations.Pass,
                "Fail" => Observations.Fail,
                "Cancelled" or "Canceled" or "Aborted" => Observations.Cancel,
                _ => Observations.Error,
            });
        }
    }

    private static string ResolveObservationVerdict(string engine, Observations rows)
    {
        if (engine is "Error" or "Fail" or "Cancelled" or "Aborted") return engine;
        if (rows.HasFlag(Observations.Error)) return "Error";
        if (rows.HasFlag(Observations.Fail)) return "Fail";
        if (rows.HasFlag(Observations.Cancel)) return "Cancelled";
        if (rows.HasFlag(Observations.Pending)) return "Inconclusive";
        return (rows & (Observations.Skip | Observations.SkipWait)) != 0 && !rows.HasFlag(Observations.Pass)
            ? ObservationVerdict.Skipped : engine;
    }

    private void ApplyObservations(Guid id, StepResultRecord step, Observations rows)
    {
        if (_skipDetails.Count == 0) return;
        var engine = _completedVerdicts[id];
        var verdict = ResolveObservationVerdict(engine, rows);
        step.Message = verdict;
        step.Passed = verdict is "Pass" or "NotSet";
        if (_skipDetails.TryGetValue(id, out var reasons))
        {
            var detail = string.Join(Environment.NewLine, reasons);
            step.OutcomeDetail = _measurementOutcomes.TryGetValue(id, out var failure)
                ? failure + Environment.NewLine + detail : detail;
        }
    }

    // Called after the engine drains the listener, before preserved selection samples
    // are merged. Container Pass and legacy NotSet cannot qualify an all-skipped run.
    internal OpenTapRunSummary CompleteObservations(OpenTapRunSummary summary)
    {
        if (_skipDetails.Count == 0 && _waits.Values.All(wait => wait.Outcome != TimedWaitResult.Skipped)) return summary;
        var roots = _executions.Values.Where(entry => !_executions.ContainsKey(entry.StepRun.Parent)).ToArray();
        var children = _executions.Values.ToLookup(entry => entry.StepRun.Parent);
        var latest = _steps.GroupBy(step => step.StepId).Select(group => group.Last()).ToHashSet();
        summary = _skipDetails.Count > 0
            ? CompleteSkippedObservations(summary, roots, children, latest)
            : CompleteSkippedWaits(summary, roots, children, latest);
        foreach (var root in roots) SkipEmptyGroups(root, summary.Result == RunResult.Skipped);
        return summary;

        // The Run board adds up the steps by itself. The Pass of an empty group would make a skipped group or run read as passed.
        void SkipEmptyGroups(Execution execution, bool inSkipped)
        {
            var id = execution.StepRun.Id;
            if (_completedSteps.TryGetValue(id, out var step))
            {
                if (inSkipped && OpenTapStepKinds.IsGrouping(execution.Step) && step.Message is "Pass" or "NotSet")
                    MarkSkipped(id, step, latest);
                inSkipped |= step.Message == ObservationVerdict.Skipped;
            }

            foreach (var child in children[id]) SkipEmptyGroups(child, inSkipped);
        }
    }

    private OpenTapRunSummary CompleteSkippedObservations(OpenTapRunSummary summary, Execution[] roots,
        ILookup<Guid, Execution> children, HashSet<StepResultRecord> latest)
    {
        var rows = Observations.None;
        foreach (var root in roots) rows |= Visit(root);
        if (_skipDetails.Keys.Any(id => !_completedSteps.ContainsKey(id))) rows |= Observations.Error;

        if (summary.Result is RunResult.Error or RunResult.Cancelled or RunResult.Failed) return summary;
        var verdict = ResolveObservationVerdict(summary.Verdict, rows);
        return verdict switch
        {
            "Error" => summary with { Result = RunResult.Error, Verdict = verdict, ErrorMessage = "Invalid or incomplete observation evidence. Check verdicts, readings, names and skip reasons." },
            "Fail" => summary with { Result = RunResult.Failed, Verdict = verdict, ErrorMessage = "One or more observations failed." },
            "Cancelled" => summary with { Result = RunResult.Cancelled, Verdict = verdict },
            "Inconclusive" => summary with { Result = RunResult.Unknown, Verdict = verdict },
            ObservationVerdict.Skipped => summary with { Result = RunResult.Skipped, Verdict = verdict },
            _ => summary,
        };

        Observations Visit(Execution execution)
        {
            var id = execution.StepRun.Id;
            if (!_completedSteps.TryGetValue(id, out var step)) return Observations.Pending;
            var evidence = _observations.GetValueOrDefault(id);
            foreach (var child in children[id]) evidence |= Visit(child);
            if (_measurementOutcomes.ContainsKey(id)) evidence |= Observations.Fail;
            // A negative row in another step also blocks a mixed group, even if
            // the publisher or a container reported Pass to the engine.
            // As in CompleteSkippedWaits, a parent that only skipped a wait can have done work of its own.
            var ownWork = children.Contains(id) && !OpenTapStepKinds.IsGrouping(execution.Step)
                && (evidence & (Observations.Skip | Observations.SkipWait)) == Observations.SkipWait;
            ApplyObservations(id, step, ownWork ? evidence & ~Observations.SkipWait : evidence);
            if (latest.Contains(step) && (evidence.HasFlag(Observations.Skip) || step.Message != _completedVerdicts[id]))
            {
                Republish(step);
            }
            return evidence | (step.Message switch
            {
                "Error" => Observations.Error,
                "Fail" => Observations.Fail,
                "Cancelled" or "Aborted" => Observations.Cancel,
                "Pass" when ownWork || (!children.Contains(id) && !OpenTapStepKinds.IsGrouping(execution.Step)) => Observations.Pass,
                "NotSet" when ownWork || (!children.Contains(id) && !OpenTapStepKinds.IsGrouping(execution.Step) && evidence == Observations.None) => Observations.Pending,
                "Inconclusive" => Observations.Pending,
                _ => Observations.None,
            });
        }
    }
}
