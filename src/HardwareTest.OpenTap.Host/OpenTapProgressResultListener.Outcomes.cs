using System.Collections.Concurrent;
using System.Globalization;
using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

internal sealed partial class ProgressResultListener
{
    private readonly ConcurrentDictionary<Guid, string> _measurementOutcomes = new();
    private readonly ConcurrentDictionary<Guid, StepResultRecord> _completedSteps = new();

    private readonly ConcurrentDictionary<Guid, TimedWaitResult> _waits = new();

    /// A wait records its outcome with the planned and counted seconds. It has no sample or scalar.
    private void PublishWaitOutcome(ResultTable table, Guid runId)
    {
        object? Read(string name)
        {
            return table.Columns.Single(column => column.Name == name).Data.GetValue(0);
        }

        double Seconds(string name)
        {
            return Convert.ToDouble(Read(name), CultureInfo.InvariantCulture);
        }

        if (ExecutionStep(runId) is not TimedWaitStep) return;
        var wait = _waits[runId] = new(Seconds("PlannedSeconds"), Seconds("WaitedSeconds"), Convert.ToString(Read("Outcome")) ?? "");
        // Result delivery may precede or follow the completion callback.
        if (_completedSteps.TryGetValue(runId, out var completed)) RecordWait(runId, completed);
        if (wait.Outcome == TimedWaitResult.Skipped) Observe(runId, Observations.SkipWait);

        // The step can stay open while the operator's pause holds the program, so show its outcome now.
        var producer = ResultProducer(runId);
        var verdict = wait.Outcome switch
        {
            TimedWaitResult.Completed => "Pass",
            TimedWaitResult.Skipped => ObservationVerdict.Skipped,
            _ => "Cancelled",
        };
        var detail = wait.Describe();
        if (producer.Id is not null) _updateNode(producer.Id, producer.Name, verdict, verdict, detail);
        _progress?.Report(new OpenTapProgress
        {
            Message = detail,
            StepId = producer.Id,
            StepName = producer.Name,
            StepPath = _resolvePath(producer.Id ?? "", producer.Name),
            KeyValue = detail,
            StatusText = verdict,
            Verdict = verdict,
            OverallPercent = OverallPercent,
        });
    }

    private void RecordWait(Guid runId, StepResultRecord step)
    {
        if (!_waits.TryGetValue(runId, out var wait)) return;
        step.TimedWait = wait;
        step.OutcomeDetail = wait.Describe();
        // A stop or a Time Guard that runs out while the program is held after the wait does not change the finished wait.
        var verdict = (wait.Outcome, step.Message) switch
        {
            (TimedWaitResult.Completed, "Cancelled" or nameof(Verdict.Aborted)) => nameof(Verdict.Pass),
            (TimedWaitResult.Skipped, "Cancelled" or nameof(Verdict.Aborted) or nameof(Verdict.NotSet)) => ObservationVerdict.Skipped,
            _ => null,
        };
        if (verdict is null) return;
        step.Message = _completedVerdicts[runId] = verdict;
        step.Passed = wait.Outcome == TimedWaitResult.Completed;
    }

    /// A group or loop whose only work was waits the operator skipped did nothing, although it
    /// reports Pass to the engine. Any other step, including a legacy NotSet one, keeps the verdict.
    private OpenTapRunSummary CompleteSkippedWaits(OpenTapRunSummary summary)
    {
        if (!_waits.Values.Any(wait => wait.Outcome == TimedWaitResult.Skipped)) return summary;
        var children = _executions.Values.ToLookup(entry => entry.StepRun.Parent);
        var latest = _steps.GroupBy(step => step.StepId).Select(group => group.Last()).ToHashSet();
        var worked = false;
        var roots = _executions.Values.Where(entry => !_executions.ContainsKey(entry.StepRun.Parent)).ToArray();
        foreach (var root in roots) worked |= Visit(root) == Work.Done;
        if (worked || summary.Result is not (RunResult.Passed or RunResult.Unknown)) return summary;
        foreach (var root in roots) Skip(root);
        return summary with { Result = RunResult.Skipped, Verdict = ObservationVerdict.Skipped };

        Work Visit(Execution execution)
        {
            var id = execution.StepRun.Id;
            if (!_completedSteps.TryGetValue(id, out var step)) return Work.Done;
            var inside = Work.None;
            foreach (var child in children[id]) inside = (Work)Math.Max((int)inside, (int)Visit(child));
            if (step.Message == ObservationVerdict.Skipped && inside == Work.None) return Work.Skipped;
            // Only a group or loop is nothing but its children. Another parent step can do work of its own.
            if (!OpenTapStepKinds.IsGrouping(execution.Step) || step.Message is not (nameof(Verdict.Pass) or nameof(Verdict.NotSet)))
                return Work.Done;
            // A group in which nothing ran, because the station left its steps out, says nothing about the run.
            if (inside != Work.Skipped) return inside;
            Skip(execution);
            return Work.Skipped;
        }

        // Includes the empty groups in it. Their Pass would make the Run board show the whole group as passed.
        void Skip(Execution execution)
        {
            var id = execution.StepRun.Id;
            foreach (var child in children[id]) Skip(child);
            if (!_completedSteps.TryGetValue(id, out var step) || step.Message == ObservationVerdict.Skipped) return;
            step.Message = _completedVerdicts[id] = ObservationVerdict.Skipped;
            step.Passed = false;
            if (latest.Contains(step)) Republish(step);
        }
    }

    private enum Work { None, Skipped, Done }

    private void Republish(StepResultRecord step)
    {
        var status = step.Message!;
        _updateNode(step.StepId, step.StepType, status, status, step.OutcomeDetail);
        ReportStepProgress($"{step.StepType}: {status}", step.StepType, step.StepId, status, status);
    }

    private void PublishMeasurementOutcome(ResultTable table, Guid runId)
    {
        string Read(string name)
        {
            return Convert.ToString(table.Columns.Single(column => column.Name == name).Data.GetValue(0)) ?? "";
        }

        var status = Read("Status");
        if (status != "Overload") return;
        var producer = ResultProducer(runId);
        var detail = $"{Read("Channel")} — Overload: no valid measurement ({Read("Unit")}). {Read("Driver")} [{Read("Resource")}] / {Read("Operation")}. Check the connection, signal and configured range before retrying.";
        _measurementOutcomes[runId] = detail;
        // Result delivery may precede or follow the completion callback.
        if (_completedSteps.TryGetValue(runId, out var completed)) completed.OutcomeDetail = detail;
        if (producer.Id is not null) _updateNode(producer.Id, producer.Name, "Fail", "Fail", detail);
        _progress?.Report(new OpenTapProgress
        {
            Message = detail,
            StepId = producer.Id,
            StepName = producer.Name,
            StepPath = _resolvePath(producer.Id ?? "", producer.Name),
            KeyValue = detail,
            StatusText = "Fail",
            Verdict = "Fail"
        });
    }
}
