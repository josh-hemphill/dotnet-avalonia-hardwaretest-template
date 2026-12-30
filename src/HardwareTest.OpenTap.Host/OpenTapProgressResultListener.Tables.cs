using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

internal sealed partial class ProgressResultListener
{
    private static readonly HashSet<string> EvidenceTables = new(StringComparer.OrdinalIgnoreCase)
        { "Scalar", "Evaluated", "MeasurementOutcome", "Sample", "Capture", "Analyze" };

    public override void OnResultPublished(Guid stepRunId, ResultTable result)
    {
        if (!ReserveResult(result))
        {
            return;
        }

        var producer = ResultProducer(stepRunId);
        try
        {
            if (InstrumentResultTables.IsTyped(result.Name))
            {
                PublishInstrumentResult(result, stepRunId);
                return;
            }

            if (WorkflowObservationTables.HasWorkflowFields(result)) result = WorkflowObservationTables.Snapshot(result);
            _export?.WriteUntyped(stepRunId, result);
            ExportLogicalSlot(stepRunId);

            var capture = string.Equals(result.Name, "Capture", StringComparison.OrdinalIgnoreCase);
            if (capture || string.Equals(result.Name, "Sample", StringComparison.OrdinalIgnoreCase))
            {
                PublishSamples(result, stepRunId, capture);
                return;
            }

            var evaluated = string.Equals(result.Name, "Evaluated", StringComparison.OrdinalIgnoreCase);
            if (evaluated || string.Equals(result.Name, "Scalar", StringComparison.OrdinalIgnoreCase))
            {
                PublishScalars(result, stepRunId, evaluated);
                return;
            }

            if (string.Equals(result.Name, "MeasurementOutcome", StringComparison.OrdinalIgnoreCase))
            {
                PublishMeasurementOutcome(result, stepRunId);
                return;
            }

            if (string.Equals(result.Name, TimedWaitStep.ResultName, StringComparison.OrdinalIgnoreCase))
            {
                PublishWaitOutcome(result, stepRunId);
                return;
            }

            if (string.Equals(result.Name, "Event", StringComparison.OrdinalIgnoreCase))
            {
                PublishEvents(result, stepRunId);
                return;
            }

            if (string.Equals(result.Name, "Identity", StringComparison.OrdinalIgnoreCase))
            {
                var idn = result.Columns.FirstOrDefault(c => c.Name == "Idn");
                var key = idn is null || idn.Data.Length == 0 ? null : Convert.ToString(idn.Data.GetValue(0));
                if (producer.Id is not null)
                {
                    _updateNode(producer.Id, producer.Name, producer.Status, producer.Verdict, key);
                }

                _progress?.Report(new OpenTapProgress
                {
                    Message = $"IDN {key}",
                    StepId = producer.Id,
                    StepName = producer.Name,
                    KeyValue = key,
                    StatusText = "Identity",
                });
                return;
            }

            if (string.Equals(result.Name, "Analyze", StringComparison.OrdinalIgnoreCase))
            {
                var meanCol = result.Columns.FirstOrDefault(c => c.Name == "Mean");
                double?[] means = meanCol is null ? [] : [.. meanCol.Data.Cast<object?>().Select(FiniteNumber)];
                if (meanCol is null || means.Contains(null))
                    RequireNoRows(stepRunId, result);
                else if (means.Length > 0)
                    _ = _analyses.Add(stepRunId);
                // Without a text, the step would go on showing the mean of its previous repeat.
                var key = meanCol is null ? null
                    : means.FirstOrDefault() is { } mean ? $"mean={mean:F4}" : "mean=unavailable";
                if (producer.Id is not null)
                {
                    _updateNode(producer.Id, producer.Name, producer.Status, producer.Verdict, key);
                }

                _progress?.Report(new OpenTapProgress
                {
                    Message = key ?? "Analyze",
                    StepId = producer.Id,
                    StepName = producer.Name,
                    KeyValue = key,
                    StatusText = "Analyze",
                });
                return;
            }

            if (string.Equals(result.Name, "OperatorPrompt", StringComparison.OrdinalIgnoreCase))
            {
                var msgCol = result.Columns.FirstOrDefault(c => c.Name == "Message");
                var msg = msgCol is null || msgCol.Data.Length == 0
                    ? "Awaiting operator"
                    : Convert.ToString(msgCol.Data.GetValue(0));
                // Do not set AwaitingOperator here — HandleInteraction already reports the
                // authoritative pause (with InteractionRequest). Emitting a second
                // AwaitingOperator=true frame without a request races Progress handlers.
                _progress?.Report(new OpenTapProgress
                {
                    Message = msg ?? "Awaiting operator",
                    StepId = producer.Id,
                    StepName = producer.Name,
                    OperatorPromptMessage = msg,
                    StatusText = "Operator prompt noted",
                    KeyValue = msg,
                });
            }
        }
        catch
        {
            if (InstrumentResultTables.IsTyped(result.Name) || WorkflowObservationTables.HasWorkflowFields(result)
                || (string.Equals(result.Name, "Capture", StringComparison.OrdinalIgnoreCase)
                    && result.Columns.Any(column => column.Name is "IntervalStart" or "CoordinateEnd" or "Maximum")))
            {
                RejectInstrumentPublication(result.Name);
            }
            // Legacy unreserved malformed rows retain their established handling, unless the
            // run also holds a skip. The rows that were lost cannot count as passing then.
            else if (EvidenceTables.Contains(result.Name))
            {
                _ = _incompleteRows.Add(stepRunId);
            }
        }
    }

    // Convert would also turn a Boolean or a named state into a number.
    private static double? FiniteNumber(object? cell)
    {
        try { return cell is not (null or DBNull or bool or Enum) && Convert.ToDouble(cell) is var number && double.IsFinite(number) ? number : null; }
        catch (Exception error) when (error is FormatException or InvalidCastException or OverflowException) { return null; }
    }
}
