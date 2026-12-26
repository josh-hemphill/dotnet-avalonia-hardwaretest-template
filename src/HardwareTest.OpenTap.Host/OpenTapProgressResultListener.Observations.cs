using HardwareTest.Core.Runs;

namespace HardwareTest.OpenTap.Host;

internal sealed partial class ProgressResultListener
{
    [Flags]
    private enum Observations { None = 0, Pass = 1, Skip = 2, Fail = 4, Cancel = 8, Error = 16, Pending = 32 }

    // Key by execution, never by name, authored step or "current" step. Result callbacks
    // can arrive on either side of completion, including after the next repeat starts.
    private readonly Dictionary<Guid, Observations> _observations = [];
    private readonly Dictionary<Guid, List<string>> _skipDetails = [];
    // An analysis step judges readings that another step published.
    private readonly HashSet<Guid> _analyses = [];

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
        return rows.HasFlag(Observations.Skip) && !rows.HasFlag(Observations.Pass) ? ObservationVerdict.Skipped : engine;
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
    // are merged. Container Pass and NotSet cannot qualify an all-skipped run. A completed
    // NotSet step, such as a delay, has nothing to judge and does not hold the run open.
    internal OpenTapRunSummary CompleteObservations(OpenTapRunSummary summary)
    {
        if (_skipDetails.Count == 0) return summary;
        var children = _executions.Values.ToLookup(entry => entry.StepRun.Parent);
        // A prompt, identity check or shutdown can pass without testing anything. Beside a
        // skip, a step counts as a pass only when it published or judged a reading.
        var measured = _samples.Where(ObservationVerdict.IsReading).Select(row => row.StepRunId).OfType<Guid>().ToHashSet();
        measured.UnionWith(_analyses);
        var rows = summary.SpectrumEnvelopeResults.Any(result => result.Verdict == "Pass") ? Observations.Pass : Observations.None;
        var latest = _steps.GroupBy(step => step.StepId).Select(group => group.Last()).ToHashSet();
        foreach (var root in _executions.Values.Where(entry => !_executions.ContainsKey(entry.StepRun.Parent)))
            rows |= Visit(root);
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
            ApplyObservations(id, step, evidence);
            if (latest.Contains(step) && (evidence.HasFlag(Observations.Skip) || step.Message != _completedVerdicts[id]))
            {
                var status = step.Message!;
                _updateNode(step.StepId, step.StepType, status, status, step.OutcomeDetail);
                ReportStepProgress($"{step.StepType}: {status}", step.StepType, step.StepId, status, status);
            }
            return evidence | (step.Message switch
            {
                "Error" => Observations.Error,
                "Fail" => Observations.Fail,
                "Cancelled" or "Aborted" => Observations.Cancel,
                "Pass" when !children.Contains(id) && measured.Contains(id) => Observations.Pass,
                "Inconclusive" => Observations.Pending,
                _ => Observations.None,
            });
        }
    }
}
