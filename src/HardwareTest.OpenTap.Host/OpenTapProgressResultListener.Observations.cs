using HardwareTest.Core.Runs;

namespace HardwareTest.OpenTap.Host;

internal sealed partial class ProgressResultListener
{
    [Flags]
    private enum Observations { None = 0, Pass = 1, Skip = 2, Fail = 4, Cancel = 8, Error = 16, Pending = 32, SkipWait = 64, Work = 128 }

    // Key by execution, never by name, authored step or "current" step. Result callbacks
    // can arrive on either side of completion, including after the next repeat starts.
    private readonly Dictionary<Guid, Observations> _observations = [];
    private readonly Dictionary<Guid, List<string>> _skipDetails = [];
    // An analysis step judges readings that another step published.
    private readonly HashSet<Guid> _analyses = [];
    // An ordinary table can label its rows, and then the step's own result decides. Beside
    // a skip those labels count, wherever the skip was published.
    private readonly List<(Guid Id, StoredSample Row, string Verdict)> _rowVerdicts = [];

    private static readonly string[] NegativeVerdicts = ["Fail", "Error", "Cancelled", "Canceled", "Aborted"];

    private void RememberRowVerdict(Guid id, StoredSample row, string? verdict)
    {
        // A skip is recognized in any case, so a failure beside it must be too.
        var negative = NegativeVerdicts.FirstOrDefault(item => string.Equals(item, verdict?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (negative is not null) _rowVerdicts.Add((id, row, negative));
    }

    // An ordinary table that could not be read in full may have lost a negative row.
    private readonly HashSet<Guid> _incompleteRows = [];

    // Rows without the column that holds their result, for example under another name.
    private void RequireNoRows(Guid id, global::OpenTap.ResultTable table)
    {
        if (table.Columns.Any(column => column.Data.Length > 0)) _ = _incompleteRows.Add(id);
    }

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

    private string ResolveObservationVerdict(string engine, Observations rows)
    {
        // A skipped wait measured nothing, so by itself it changes nothing about how the other steps are judged.
        if (_skipDetails.Count == 0) rows &= Observations.SkipWait | Observations.Work;
        if (engine is "Error" or "Fail" or "Cancelled" or "Aborted") return engine;
        if (rows.HasFlag(Observations.Error)) return "Error";
        if (rows.HasFlag(Observations.Fail)) return "Fail";
        if (rows.HasFlag(Observations.Cancel)) return "Cancelled";
        if (rows.HasFlag(Observations.Pending)) return "Inconclusive";
        var skipped = rows.HasFlag(Observations.Skip) ? !rows.HasFlag(Observations.Pass)
            : (rows & (Observations.SkipWait | Observations.Work | Observations.Pass)) == Observations.SkipWait;
        return skipped ? ObservationVerdict.Skipped : engine;
    }

    private void ApplyObservations(Guid id, StepResultRecord step, Observations rows)
    {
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

    // Labels beside a skip decide, so they have to be on the rows before anything else
    // judges them. An envelope must not accept a frequency input that is a failed row.
    internal void SettleRowVerdicts()
    {
        if (_skipDetails.Count == 0) return;
        foreach (var (id, row, verdict) in _rowVerdicts)
        {
            row.RowVerdict = verdict;
            ObserveRow(id, row, evaluated: false);
        }
        _rowVerdicts.Clear();
        foreach (var id in _incompleteRows) Observe(id, Observations.Error);
    }

    // Called after the engine drains the listener, before preserved selection samples
    // are merged. Container Pass and NotSet cannot qualify an all-skipped run. A completed
    // NotSet step, such as a delay, has nothing to judge and does not hold the run open.
    // A group or run that only skipped waits did nothing either. Any other step in it is work.
    internal OpenTapRunSummary CompleteObservations(OpenTapRunSummary summary)
    {
        if (_skipDetails.Count == 0 && _waits.Values.All(wait => wait.Outcome != TimedWaitResult.Skipped)) return summary;
        SettleRowVerdicts();
        var roots = _executions.Values.Where(entry => !_executions.ContainsKey(entry.StepRun.Parent)).ToArray();
        var children = _executions.Values.ToLookup(entry => entry.StepRun.Parent);
        // A prompt, identity check or shutdown can pass without testing anything. Beside a
        // skip, a step counts as a pass only when it published or judged a reading.
        // An analysis needs a stored reading to judge, as the saved run is checked for one.
        var measured = new HashSet<Guid>();
        var hasReading = false;
        foreach (var row in _samples.Where(ObservationVerdict.IsReading))
        {
            hasReading = true;
            if (row.StepRunId is { } producer) _ = measured.Add(producer);
        }
        if (hasReading) measured.UnionWith(_analyses);
        var rows = summary.SpectrumEnvelopeResults.Any(result => result.Verdict == "Pass") ? Observations.Pass : Observations.None;
        var latest = _steps.GroupBy(step => step.StepId).Select(group => group.Last()).ToHashSet();
        var empty = new HashSet<Guid>();
        foreach (var root in roots) rows |= Visit(root);
        if (_skipDetails.Keys.Any(id => !_completedSteps.ContainsKey(id))) rows |= Observations.Error;

        summary = Qualify();
        foreach (var root in roots) SkipEmptyGroups(root, summary.Result == RunResult.Skipped);
        return summary;

        OpenTapRunSummary Qualify()
        {
            if (summary.Result is RunResult.Error or RunResult.Cancelled or RunResult.Failed) return summary;
            var overall = ResolveObservationVerdict(summary.Verdict, rows);
            return overall switch
            {
                "Error" => summary with { Result = RunResult.Error, Verdict = overall, ErrorMessage = "Invalid or incomplete observation evidence. Check verdicts, readings, names and skip reasons." },
                "Fail" => summary with { Result = RunResult.Failed, Verdict = overall, ErrorMessage = "One or more observations failed." },
                "Cancelled" => summary with { Result = RunResult.Cancelled, Verdict = overall },
                "Inconclusive" => summary with { Result = RunResult.Unknown, Verdict = overall },
                ObservationVerdict.Skipped => summary with { Result = RunResult.Skipped, Verdict = overall },
                _ => summary,
            };
        }

        Observations Visit(Execution execution)
        {
            var id = execution.StepRun.Id;
            if (!_completedSteps.TryGetValue(id, out var step)) return Observations.Pending | Observations.Work;
            var inside = Observations.None;
            foreach (var child in children[id]) inside |= Visit(child);
            var evidence = _observations.GetValueOrDefault(id) | inside;
            // Only a group or loop is nothing but its children. Another parent of a skipped wait can have done work of its own.
            var container = OpenTapStepKinds.IsGrouping(execution.Step) && step.Message is "Pass" or "NotSet";
            if (container && evidence == Observations.None) _ = empty.Add(id);
            if (!container && children.Contains(id)) evidence |= Observations.Work;
            // A step can take a reading and explain a skip in separate tables. Its Pass is its own
            // only if no child passed, because the engine hands a child's Pass to its parent.
            if (_completedVerdicts[id] == "Pass" && (inside & ~Observations.SkipWait) == 0 && measured.Contains(id)
                && !children[id].Any(child => _completedVerdicts.GetValueOrDefault(child.StepRun.Id) == "Pass"))
            {
                evidence |= Observations.Pass;
            }

            if (_measurementOutcomes.ContainsKey(id)) evidence |= Observations.Fail;
            // A negative row in another step also blocks a mixed group, even if
            // the publisher or a container reported Pass to the engine.
            ApplyObservations(id, step, evidence);
            // A row that the step judged itself counts without a verdict from the engine.
            if (_skipDetails.Count > 0 && step.Message == "NotSet" && _observations.GetValueOrDefault(id).HasFlag(Observations.Pass)) step.Message = "Pass";
            if (latest.Contains(step) && (evidence.HasFlag(Observations.Skip) || step.Message != _completedVerdicts[id]))
            {
                Republish(step);
            }
            if (!container && step.Message != ObservationVerdict.Skipped) evidence |= Observations.Work;
            return evidence | (step.Message switch
            {
                "Error" => Observations.Error,
                "Fail" => Observations.Fail,
                "Cancelled" or "Aborted" => Observations.Cancel,
                "Inconclusive" => Observations.Pending,
                _ => Observations.None,
            });
        }

        // Without this, the Pass of an empty group would be the only one in a skipped group or run.
        void SkipEmptyGroups(Execution execution, bool inSkipped)
        {
            var id = execution.StepRun.Id;
            if (_completedSteps.TryGetValue(id, out var step))
            {
                if (inSkipped && empty.Contains(id))
                {
                    step.Message = ObservationVerdict.Skipped;
                    step.Passed = false;
                    if (latest.Contains(step)) Republish(step);
                }

                inSkipped |= step.Message == ObservationVerdict.Skipped;
            }

            foreach (var child in children[id]) SkipEmptyGroups(child, inSkipped);
        }
    }
}
