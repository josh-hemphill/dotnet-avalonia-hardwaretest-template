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

    private readonly ConcurrentDictionary<Guid, byte> _skippedWaits = new();

    /// A wait records only whether it happened. It has no sample, scalar or measurement detail.
    private void PublishWaitOutcome(ResultTable table, Guid runId)
    {
        object? Read(string name)
        {
            return table.Columns.Single(column => column.Name == name).Data.GetValue(0);
        }

        string Seconds(string name)
        {
            return Convert.ToDouble(Read(name), CultureInfo.InvariantCulture).ToString("0.#", CultureInfo.InvariantCulture);
        }

        if (ExecutionStep(runId) is not TimedWaitStep) return;
        var skipped = string.Equals(Convert.ToString(Read("Outcome")), TimedWaitStep.SkippedOutcome, StringComparison.Ordinal);
        if (skipped)
        {
            _skippedWaits[runId] = 0;
            // Result delivery may precede or follow the completion callback.
            if (_completedSteps.TryGetValue(runId, out var completed))
            {
                completed.Message = _completedVerdicts[runId] = ObservationVerdict.Skipped;
                completed.Passed = false;
            }
        }

        var producer = ResultProducer(runId);
        var detail = skipped
            ? $"Skipped after {Seconds("ElapsedSeconds")} of {Seconds("PlannedSeconds")} s"
            : $"Waited {Seconds("ElapsedSeconds")} s";
        if (producer.Id is not null) _updateNode(producer.Id, producer.Name, producer.Status, producer.Verdict, detail);
        _progress?.Report(new OpenTapProgress
        {
            Message = detail,
            StepId = producer.Id,
            StepName = producer.Name,
            StepPath = _resolvePath(producer.Id ?? "", producer.Name),
            KeyValue = detail,
            OverallPercent = OverallPercent,
        });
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
