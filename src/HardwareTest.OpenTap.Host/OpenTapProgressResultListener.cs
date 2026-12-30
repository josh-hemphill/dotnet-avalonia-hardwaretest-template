using System.Diagnostics;
using System.Globalization;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Time;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

internal sealed partial class ProgressResultListener : ResultListener
{
    private sealed class LoopContext
    {
        public required Guid StepId { get; init; }
        public required Guid RunId { get; init; }
        public int? Total { get; init; }
        public int Index { get; set; }
    }

    private static readonly long SampleReportIntervalTicks = TimeSpan.FromMilliseconds(50).Ticks;

    private readonly IProgress<OpenTapProgress>? _progress;
    private readonly List<StoredSample> _samples;
    private readonly List<StoredEvent> _events;
    private readonly List<StepResultRecord> _steps;
    private readonly Dictionary<string, DateTimeOffset> _stepStarted;
    private readonly Action<string, string?, string, string, string?> _updateNode;
    private readonly Func<string, string?, string?> _resolvePath;
    private readonly TestPlan _plan;
    private readonly IReadOnlyDictionary<Guid, string> _authoredSlots;
    private readonly IReadOnlyDictionary<Guid, string> _ownerSlots;
    private readonly IClock _clock;
    private readonly Func<bool> _isCancellationRequested;
    private readonly OpenTapFileResultExporter? _export;
    private readonly Action<string>? _instrumentPublicationFailure;
    private readonly Action<string>? _resourceLimitFailure;
    private readonly ResultRetentionBudget _retentionBudget;
    private readonly Func<bool> _continueOrdinaryWork;
    private readonly Func<bool> _canRetainCancellationEvidence;
    private readonly Stack<LoopContext> _loops = new();
    private int _resourceLimitReported;
    private int _stepIndex;
    private int _stepCount = 1;
    private long _lastSampleReportTimestamp;
    private MeasurementSampleEvent? _coalescedSample;
    private double _coalescedPercent;
    private string? _currentStepId;
    private string? _currentStepName;

    public ProgressResultListener(
        IProgress<OpenTapProgress>? progress,
        List<StoredSample> samples,
        List<StoredEvent> events,
        List<StepResultRecord> steps,
        Dictionary<string, DateTimeOffset> stepStarted,
        Action<string, string?, string, string, string?> updateNode,
        Func<string, string?, string?> resolvePath,
        TestPlan plan,
        IClock clock,
        Func<bool>? isCancellationRequested = null,
        OpenTapFileResultExporter? export = null,
        Action<string>? instrumentPublicationFailure = null,
        IReadOnlyDictionary<Guid, string>? authoredSlots = null,
        List<CommissioningEvidence>? definitions = null,
        List<CommissioningUse>? uses = null,
        Action<string>? resourceLimitFailure = null,
        ResultRetentionBudget? retentionBudget = null,
        Func<bool>? continueOrdinaryWork = null,
        Func<bool>? canRetainCancellationEvidence = null)
    {
        _progress = HardwareObserverContext.Wrap(progress);
        _samples = samples;
        _definitions = definitions ?? [];
        _uses = uses ?? [];
        _events = events;
        _steps = steps;
        _stepStarted = stepStarted;
        _updateNode = updateNode;
        _resolvePath = resolvePath;
        _plan = plan;
        _authoredSlots = new Dictionary<Guid, string>(authoredSlots ?? new Dictionary<Guid, string>());
        _ownerSlots = _authoredSlots.Keys.ToDictionary(id => id, id =>
            (OpenTapLoopProgress.FindStepById(plan, id) as Plugins.Instruments.IRegisteredDeviceStep)?.Instrument.Name ?? string.Empty);
        _clock = clock;
        _isCancellationRequested = isCancellationRequested ?? (() => false);
        _export = export;
        _instrumentPublicationFailure = instrumentPublicationFailure;
        _resourceLimitFailure = resourceLimitFailure;
        _retentionBudget = retentionBudget ?? new ResultRetentionBudget();
        _continueOrdinaryWork = continueOrdinaryWork ?? (() => true);
        _canRetainCancellationEvidence = canRetainCancellationEvidence ?? (() => false);
        Name = "HardwareTestProgress";
    }

    public override void OnTestPlanRunStart(TestPlanRun planRun)
    {
        _export?.Start();
        _stepCount = OpenTapLoopProgress.CountEnabledLeaves(_plan);
        _stepIndex = 0;
        _loops.Clear();
        _executions.Clear();
        _completedVerdicts.Clear();
        _measurementOutcomes.Clear();
        _waits.Clear();
        _completedSteps.Clear();
        _observations.Clear();
        _analyses.Clear();
        _rowVerdicts.Clear();
        _incompleteRows.Clear();
        _skipDetails.Clear();
        _lastSampleReportTimestamp = 0;
        _coalescedSample = null;
        _progress?.Report(new OpenTapProgress { Message = "Plan started", OverallPercent = 0 });
    }

    public override void OnTestStepRunStart(TestStepRun stepRun)
    {
        FlushCoalescedSample();
        var id = stepRun.TestStepId.ToString();
        _currentStepId = id;
        _currentStepName = stepRun.TestStepName;
        _stepStarted[id] = _clock.UtcNow;
        var step = OpenTapLoopProgress.FindStepById(_plan, stepRun.TestStepId);
        // The outcome of an earlier round must not stand beside a new countdown. Null would keep it.
        var keyValue = step is Plugins.Basic.TimedWaitStep ? string.Empty : null;
        _updateNode(id, stepRun.TestStepName, "Running", "NotSet", keyValue);

        if (step is not null && _loops.Count > 0)
        {
            var loopStep = OpenTapLoopProgress.FindStepById(_plan, _loops.Peek().StepId);
            if (loopStep is not null && IsFirstEnabledDirectChild(step, loopStep))
            {
                var loop = _loops.Peek();
                loop.Index++;
                if (loop.Total is > 0)
                {
                    loop.Index = Math.Min(loop.Index, loop.Total.Value);
                }
            }
        }

        if (step is not null && OpenTapLoopProgress.IsLoopStep(step))
        {
            _loops.Push(new LoopContext
            {
                StepId = step.Id,
                RunId = stepRun.Id,
                Total = OpenTapLoopProgress.TryGetLoopTotal(step),
                Index = 0,
            });
        }

        RememberExecution(stepRun, step);
        ReportStepProgress(
            $"Running {stepRun.TestStepName}",
            stepRun.TestStepName,
            id,
            "Running",
            "NotSet",
            keyValue);
    }

    public override void OnTestStepRunCompleted(TestStepRun stepRun)
    {
        FlushCoalescedSample();
        if (!ReserveCompletedStep(stepRun.Id))
        {
            return;
        }

        var id = stepRun.TestStepId.ToString();
        var started = _stepStarted.TryGetValue(id, out var s) ? s : _clock.UtcNow;
        var verdict = stepRun.Verdict.ToString();
        if (_isCancellationRequested() && stepRun.Verdict is Verdict.Error or Verdict.Aborted)
            verdict = "Cancelled";
        _completedVerdicts[stepRun.Id] = verdict;
        var passed = stepRun.Verdict is Verdict.Pass or Verdict.NotSet;
        var completed = new StepResultRecord
        {
            Commissioning = RecordStepCommissioning(stepRun),
            StepId = id,
            StepType = stepRun.TestStepName,
            StepPath = _resolvePath(id, stepRun.TestStepName) ?? string.Empty,
            Passed = passed,
            Message = verdict,
            StartedAt = started,
            CompletedAt = _clock.UtcNow,
        };
        _completedSteps[stepRun.Id] = completed;
        if (_measurementOutcomes.TryGetValue(stepRun.Id, out var outcomeDetail)) completed.OutcomeDetail = outcomeDetail;
        RecordWait(stepRun.Id, completed);
        ApplyObservations(stepRun.Id, completed, _observations.GetValueOrDefault(stepRun.Id));
        verdict = completed.Message!;
        _steps.Add(completed);
        _updateNode(id, stepRun.TestStepName, verdict, verdict, null);
        if (ExecutionStep(stepRun.Id)?.ChildTestSteps.Count == 0)
        {
            _stepIndex++;
        }

        if (_loops.Count > 0 && _loops.Peek().StepId == stepRun.TestStepId)
        {
            _ = _loops.Pop();
        }

        ReportStepProgress(
            $"{stepRun.TestStepName}: {verdict}",
            stepRun.TestStepName,
            id,
            verdict,
            verdict);
    }

    private double OverallPercent => Math.Min(100, (double)_stepIndex / _stepCount * 100);

    private bool ReserveResult(ResultTable result)
    {
        // A cancelled plan can still publish its final reset event. A wait keeps its planned and
        // counted time even when the run's time limit ended it. Charge both to the same retention
        // budget without reopening measurement or device work.
        var wait = string.Equals(result.Name, Plugins.Basic.TimedWaitStep.ResultName, StringComparison.OrdinalIgnoreCase);
        var closing = string.Equals(result.Name, "Event", StringComparison.OrdinalIgnoreCase);
        if (!wait && !_continueOrdinaryWork() && !(closing && _canRetainCancellationEvidence()))
        {
            return false;
        }

        if (_retentionBudget.TryReserve(result))
        {
            return true;
        }

        ReportResourceLimit();
        return false;
    }

    private bool ReserveCompletedStep(Guid stepRunId)
    {
        // An already-started step can finish after Stop. Record its terminal
        // verdict under the same deadline and retention limits as cleanup events.
        // A wait's row carries its times, so the time limit does not drop it.
        if (ExecutionStep(stepRunId) is not Plugins.Basic.TimedWaitStep && !_continueOrdinaryWork() && !_canRetainCancellationEvidence())
        {
            return false;
        }

        if (_retentionBudget.TryReserve(1, 512))
        {
            return true;
        }

        ReportResourceLimit();
        return false;
    }

    private void ReportResourceLimit()
    {
        if (Interlocked.Exchange(ref _resourceLimitReported, 1) == 0)
        {
            _resourceLimitFailure?.Invoke(
                $"Run exceeded the retained-result budget of {_retentionBudget.MaximumRows} rows or {_retentionBudget.MaximumBytes} estimated bytes.");
        }
    }

    private static bool IsFirstEnabledDirectChild(ITestStep child, ITestStep parent)
    {
        foreach (var sibling in parent.ChildTestSteps)
        {
            if (!sibling.Enabled)
            {
                continue;
            }

            return ReferenceEquals(sibling, child);
        }

        return false;
    }

    private void ReportStepProgress(
        string message,
        string? stepName,
        string stepId,
        string statusText,
        string verdict,
        string? keyValue = null)
    {
        int? iterationIndex = null;
        int? iterationTotal = null;
        string? iterationText = null;
        if (_loops.Count > 0)
        {
            var loop = _loops.Peek();
            if (loop.Index > 0)
            {
                iterationIndex = loop.Index;
                iterationTotal = loop.Total;
                iterationText = OpenTapLoopProgress.FormatIteration(loop.Index, loop.Total);
            }
        }

        _progress?.Report(new OpenTapProgress
        {
            Message = message,
            StepName = stepName,
            StepId = stepId,
            StepPath = _resolvePath(stepId, stepName),
            StatusText = statusText,
            Verdict = verdict,
            KeyValue = keyValue,
            OverallPercent = OverallPercent,
            IterationIndex = iterationIndex,
            IterationTotal = iterationTotal,
            IterationText = iterationText,
        });
    }

    private void PublishSamples(ResultTable result, Guid stepRunId, bool capture)
    {
        const int captureBatchSize = 128;
        var producer = ResultProducer(stepRunId);
        var channelCol = result.Columns.FirstOrDefault(c => c.Name == "Channel");
        var valueCol = result.Columns.FirstOrDefault(c => c.Name == "Value");
        var indexCol = result.Columns.FirstOrDefault(c => c.Name == "Index");
        var limitLowCol = result.Columns.FirstOrDefault(c => c.Name == "LimitLow");
        var limitHighCol = result.Columns.FirstOrDefault(c => c.Name == "LimitHigh");
        var elapsedCol = result.Columns.FirstOrDefault(c => c.Name == "ElapsedMs");
        var unitCol = result.Columns.FirstOrDefault(c => c.Name == "Unit");
        var timestampCol = capture ? result.Columns.FirstOrDefault(c => c.Name == "TimestampUtc") : null;
        var basisCol = capture ? result.Columns.FirstOrDefault(c => c.Name == "CoordinateBasis") : null;
        var captureIdCol = capture ? result.Columns.FirstOrDefault(c => c.Name == "CaptureId") : null;
        var coordinateCol = capture ? result.Columns.FirstOrDefault(c => c.Name == "Coordinate") : null;
        var coordinateUnitCol = capture ? result.Columns.FirstOrDefault(c => c.Name == "CoordinateUnit") : null;
        var intervalStartCol = capture ? result.Columns.FirstOrDefault(c => c.Name == "IntervalStart") : null;
        var coordinateEndCol = capture ? result.Columns.FirstOrDefault(c => c.Name == "CoordinateEnd") : null;
        var maximumCol = capture ? result.Columns.FirstOrDefault(c => c.Name == "Maximum") : null;
        // An ordinary sample without a Value column is kept as a missing number, so that a check over the recording cannot pass without it.
        if (valueCol is null)
        {
            RequireNoRows(stepRunId, result);
            if (capture) return;
        }

        var step = ExecutionStep(stepRunId);
        var hints = OpenTapPresentation.TryReadMixin(step);
        var workflow = WorkflowObservationTables.HasWorkflowFields(result);
        var markerSeries = workflow && step is Plugins.Instruments.IRegisteredDeviceTransportStep { RequiredOperations: ["SpectrumAnalyzerMarkerY"] };
        var captureBatch = capture && _progress is not null ? new List<MeasurementSampleEvent>(captureBatchSize) : null;
        for (var i = 0; i < (valueCol?.Data.Length ?? result.Rows); i++)
        {
            var rawValue = valueCol?.Data.GetValue(i);
            // Keep missing numbers in the recording. A malformed cell, Boolean or named state
            // also makes the evidence incomplete if this run includes a skip.
            if (!ResultCell.TryNumber(rawValue, out var value) || rawValue is bool or Enum)
                _ = _incompleteRows.Add(stepRunId);
            var channel = channelCol is null ? "VDC" : Convert.ToString(channelCol.Data.GetValue(i)) ?? "VDC";
            var rawIndex = indexCol is not null && i < indexCol.Data.Length ? indexCol.Data.GetValue(i) : null;
            var index = rawIndex is null or DBNull ? (int?)null : Convert.ToInt32(rawIndex);
            var ts = ReadTimestamp(timestampCol, i);
            var stepPath = _resolvePath(producer.Id ?? string.Empty, producer.Name) ?? string.Empty;
            int? iterationIndex = null;
            string? loopPath = null;
            if (_loops.Count > 0)
            {
                var loop = _loops.Peek();
                if (loop.Index > 0)
                {
                    iterationIndex = loop.Index;
                    loopPath = _resolvePath(loop.StepId.ToString(), null);
                }
            }

            var stored = new StoredSample
            {
                Channel = channel,
                Timestamp = ts,
                IsCapture = capture,
                IsUnnamed = !capture && (channelCol is null || channel.Length == 0),
                SampleIndex = indexCol is null ? capture ? i : null : index,
                CaptureId = ReadCaptureText(captureIdCol, i),
                CaptureCoordinateBasis = ReadCaptureText(basisCol, i),
                CaptureCoordinate = TryReadOptionalDouble(coordinateCol, i),
                CaptureCoordinateUnit = ReadCaptureText(coordinateUnitCol, i),
                CaptureIntervalStart = ReadCaptureExtent(intervalStartCol, i),
                CaptureCoordinateEnd = ReadCaptureExtent(coordinateEndCol, i),
                CaptureMaximum = ReadCaptureExtent(maximumCol, i),
                Value = value,
                StepPath = stepPath,
                IterationIndex = iterationIndex,
                LoopPath = loopPath,
            };
            OpenTapPresentation.ApplySample(
                stored,
                channel,
                hints,
                TryReadOptionalDouble(limitLowCol, i),
                TryReadOptionalDouble(limitHighCol, i),
                TryReadOptionalDouble(elapsedCol, i));
            stored.Unit = ReadText(unitCol, i) ?? stored.Unit;
            if (workflow)
            {
                var recipe = ReadText(result.Columns.FirstOrDefault(column => column.Name == "RecipeId"), i);
                var binding = ReadText(result.Columns.FirstOrDefault(column => column.Name == "BindingId"), i);
                var basis = ReadText(result.Columns.FirstOrDefault(column => column.Name == "TimingBasis"), i);
                var start = TryReadOptionalDouble(result.Columns.FirstOrDefault(column => column.Name == "HostStartMs"), i);
                var end = TryReadOptionalDouble(elapsedCol, i);
                if (!Guid.TryParse(recipe, out var recipeId) || recipeId == Guid.Empty || !Guid.TryParse(binding, out var bindingId) || bindingId == Guid.Empty
                    || basis != "HostMonotonicBracket" || start is null || end is null || !double.IsFinite(start.Value) || !double.IsFinite(end.Value)
                    || start < 0 || end < start || index is null or < 0 || string.IsNullOrWhiteSpace(stored.Unit))
                {
                    throw new InvalidDataException("Invalid workflow observation provenance.");
                }

                stored.WorkflowObservation = new(recipeId, bindingId, start.Value, end.Value, basis);
                stored.TimestampIsHostReceipt = true;
                if (markerSeries) stored.HistoryEnabled = false;
            }
            if (capture)
            {
                stored.MetricKey = channel;
                stored.DisplayRole = "timeseries";
                stored.Unit = ReadText(unitCol, i) ?? stored.Unit;
            }

            StampExecution(stored, stepRunId);
            _samples.Add(stored);

            var sampleEvent = MeasurementSampleEvent.FromStored(stored, index ?? i);
            if (capture)
            {
                if (captureBatch is not null)
                {
                    captureBatch.Add(sampleEvent);
                    if (captureBatch.Count == captureBatchSize) ReportCaptureBatch(captureBatch);
                }

                continue;
            }

            var percent = OverallPercent;
            var nowTicks = Stopwatch.GetTimestamp();
            var elapsed = nowTicks - _lastSampleReportTimestamp;
            var interval = SampleReportIntervalTicks * Stopwatch.Frequency / TimeSpan.TicksPerSecond;
            if (_lastSampleReportTimestamp == 0 || elapsed >= interval)
            {
                _lastSampleReportTimestamp = nowTicks;
                _coalescedSample = null;
                _progress?.Report(new OpenTapProgress
                {
                    Message = "Sample",
                    Sample = sampleEvent,
                    StepId = producer.Id,
                    StepName = producer.Name,
                    StepPath = stepPath,
                    KeyValue = FormatSampleKey(stored),
                    OverallPercent = percent,
                });
            }
            else
            {
                _coalescedSample = sampleEvent;
                _coalescedPercent = percent;
            }
        }

        if (captureBatch is { Count: > 0 }) ReportCaptureBatch(captureBatch);

        void ReportCaptureBatch(List<MeasurementSampleEvent> batch)
        {
            _progress?.Report(new OpenTapProgress
            {
                Message = "Waveform captured",
                CaptureSamples = [.. batch],
                StepId = producer.Id,
                StepName = producer.Name,
                StepPath = batch[0].StepPath,
                OverallPercent = OverallPercent,
            });
            batch.Clear();
        }
    }

    private void PublishScalars(ResultTable result, Guid stepRunId, bool evaluated)
    {
        var producer = ResultProducer(stepRunId);
        var nameCol = result.Columns.FirstOrDefault(c => c.Name == "Name");
        var valueCol = result.Columns.FirstOrDefault(c => c.Name == "Value");
        var unitCol = result.Columns.FirstOrDefault(c => c.Name == "Unit");
        var limitLowCol = result.Columns.FirstOrDefault(c => c.Name == "LimitLow");
        var limitHighCol = result.Columns.FirstOrDefault(c => c.Name == "LimitHigh");
        var timestampCol = result.Columns.FirstOrDefault(c => c.Name == "TimestampUtc");
        var expiresCol = result.Columns.FirstOrDefault(c => c.Name == "ExpiresAtUtc");
        var verdictCol = result.Columns.FirstOrDefault(c => c.Name == "Verdict");
        var rowVerdictCol = result.Columns.FirstOrDefault(c => c.Name == "RowVerdict");
        var reasonCol = result.Columns.FirstOrDefault(c => c.Name == "SkipReason")
            ?? result.Columns.FirstOrDefault(c => c.Name == "Reason");
        var displayNameCol = result.Columns.FirstOrDefault(c => c.Name == "DisplayName");
        var sourceCol = result.Columns.FirstOrDefault(c => string.Equals(c.Name, "ResultSource", StringComparison.OrdinalIgnoreCase));
        static bool ContainsSkip(ResultColumn? column)
        {
            return column is not null && Enumerable.Range(0, column.Data.Length)
            .Any(index => ObservationVerdict.IsSkipped(ReadText(column, index)));
        }

        var hasSkips = ContainsSkip(verdictCol) || ContainsSkip(rowVerdictCol);
        // Two verdicts for one row must not differ. Beside a skip in the same table, one of
        // them could belong to it.
        if (verdictCol is not null && rowVerdictCol is not null && (hasSkips
            || (evaluated && Enumerable.Range(0, Math.Max(verdictCol.Data.Length, rowVerdictCol.Data.Length)).Any(index =>
                !string.Equals(ReadText(verdictCol, index)?.Trim(), ReadText(rowVerdictCol, index)?.Trim(), StringComparison.OrdinalIgnoreCase)))))
        {
            Observe(stepRunId, Observations.Error);
        }

        // An evaluated sibling may publish its own table before or after a
        // skipped step. Resolve both verdict spellings on each publication.
        if (evaluated || hasSkips) verdictCol ??= rowVerdictCol;
        var rowCount = Math.Max(valueCol?.Data.Length ?? 0, verdictCol?.Data.Length ?? 0);
        // An ordinary table without readings still has rows, and they can say that something failed.
        if (!evaluated) rowCount = Math.Max(rowCount, rowVerdictCol?.Data.Length ?? 0);
        if (rowCount == 0) RequireNoRows(stepRunId, result);
        if (evaluated && ((valueCol is null && verdictCol is null) || (nameCol?.Data.Length ?? 0) > rowCount))
            Observe(stepRunId, Observations.Error);

        var step = ExecutionStep(stepRunId);
        var hints = OpenTapPresentation.TryReadMixin(step);
        var markerY = step is Plugins.Instruments.IRegisteredDeviceOperationStep { Operation: "SpectrumAnalyzerMarkerY" };
        var markerPair = step?.GetType().FullName == "InstrumentComponents.OpenTap.SpectrumAnalyzerMarkerPeakStep";
        var stepPath = _resolvePath(producer.Id ?? string.Empty, producer.Name) ?? string.Empty;
        for (var i = 0; i < rowCount; i++)
        {
            var verdict = ReadText(verdictCol, i);
            var skipped = ObservationVerdict.IsSkipped(verdict) || ObservationVerdict.IsSkipped(ReadText(rowVerdictCol, i));
            if (!skipped && (valueCol is null || i >= valueCol.Data.Length))
            {
                if (evaluated || hasSkips) Observe(stepRunId, Observations.Error);
                if (!hasSkips)
                {
                    _ = _incompleteRows.Add(stepRunId);
                    continue;
                }
            }
            // An unreadable value is kept as a missing number, so the recording shows that a reading was lost.
            var cell = valueCol is not null && i < valueCol.Data.Length ? valueCol.Data.GetValue(i) : null;
            var readable = ResultCell.TryNumber(cell, out var value);
            if ((!readable && (evaluated || hasSkips)) || (skipped && double.IsInfinity(value)))
                Observe(stepRunId, Observations.Error);
            if (!skipped && (!readable || cell is bool or Enum)) _ = _incompleteRows.Add(stepRunId);
            var name = nameCol is null || i >= nameCol.Data.Length
                ? "Scalar"
                : Convert.ToString(nameCol.Data.GetValue(i)) ?? "Scalar";
            var unit = unitCol is null || i >= unitCol.Data.Length
                ? string.Empty
                : Convert.ToString(unitCol.Data.GetValue(i)) ?? string.Empty;
            var limitLow = TryReadOptionalDouble(limitLowCol, i);
            var limitHigh = TryReadOptionalDouble(limitHighCol, i);
            var stored = new StoredSample
            {
                Timestamp = ReadTimestamp(timestampCol, i),
                Value = value,
                IsScalar = true,
                StepPath = stepPath,
                ResultSource = TryReadResultSource(sourceCol, i),
                IsTrainingMeasurement = step is Plugins.Basic.ReportStationHealthStep,
                CalibrationScalar = !evaluated && Core.StationHealth.StationHealthRecorder.IsCalibrationName(name) ? name : null,
            };
            if (stored.ResultSource == SampleResultSources.Cached)
            {
                // The ordinary display timestamp can fall back to receipt time. Qualification never can.
                stored.CachedMeasuredAt = ReadOriginalTime(timestampCol, i);
                stored.CachedExpiresAt = ReadOriginalTime(expiresCol, i);
            }
            OpenTapPresentation.ApplyScalar(stored, name, unit, hints, limitLow, limitHigh);
            if (stored.CalibrationScalar is not null && verdictCol is not null)
            {
                // Only a legacy publication lacking the column entirely can omit a verdict.
                stored.RowVerdict = ReadText(verdictCol, i) ?? string.Empty;
            }
            if (markerY)
            {
                stored.HistoryEnabled = false;
                var markerVerdict = ReadText(verdictCol, i);
                if (markerVerdict is "Pass" or "Fail")
                    stored.RowVerdict = markerVerdict;
            }
            else if (markerPair && name is "MarkerX" or "MarkerY")
            {
                // The upstream composite step publishes marker X and Y in separate legacy rows.
                stored.MetricKey = string.IsNullOrWhiteSpace(hints?.ChannelKey) ? name : $"{hints.ChannelKey} · {name}";
                stored.HistoryEnabled = false;
            }
            if (evaluated || hasSkips)
            {
                stored.MetricKey = ReadText(nameCol, i) ?? string.Empty;
                stored.DisplayRole = "passband";
                stored.RowVerdict = skipped ? ObservationVerdict.Skipped : verdict;
                stored.MetricDisplayName = ReadText(displayNameCol, i) is { Length: > 0 } title ? title : null;
            }
            if (skipped)
            {
                stored.Value = double.NaN;
                stored.LimitLow = stored.LimitHigh = null;
                stored.SkipReason = ReadText(reasonCol, i)?.Trim();
            }
            // A calibration or marker row can already show the other column.
            if (!evaluated && !hasSkips)
            {
                RememberRowVerdict(stepRunId, stored, ReadText(verdictCol, i));
                RememberRowVerdict(stepRunId, stored, ReadText(rowVerdictCol, i));
            }
            ObserveRow(stepRunId, stored, evaluated || hasSkips);
            StampExecution(stored, stepRunId);
            _samples.Add(stored);

            if (producer.Id is not null)
            {
                _updateNode(producer.Id, producer.Name, producer.Status, producer.Verdict, FormatSampleKey(stored));
            }

            _progress?.Report(new OpenTapProgress
            {
                Message = FormatSampleKey(stored),
                StepId = producer.Id,
                StepName = producer.Name,
                StepPath = stepPath,
                KeyValue = FormatSampleKey(stored),
                StatusText = stored.DisplayRole ?? "Scalar",
                Sample = MeasurementSampleEvent.FromStored(stored),
                OverallPercent = OverallPercent,
            });
        }
        if (_completedSteps.TryGetValue(stepRunId, out var stepResult))
            ApplyObservations(stepRunId, stepResult, _observations.GetValueOrDefault(stepRunId));
    }

    private void PublishEvents(ResultTable result, Guid stepRunId)
    {
        var nameCol = result.Columns.FirstOrDefault(c => c.Name == "Name");
        var elapsedCol = result.Columns.FirstOrDefault(c => c.Name == "ElapsedMs");
        var labelCol = result.Columns.FirstOrDefault(c => c.Name == "Label");
        var valueCol = result.Columns.FirstOrDefault(c => c.Name == "Value");
        var timestampCol = result.Columns.FirstOrDefault(c => c.Name == "TimestampUtc");
        var rowCount = elapsedCol?.Data.Length
            ?? nameCol?.Data.Length
            ?? labelCol?.Data.Length
            ?? valueCol?.Data.Length
            ?? 0;
        if (rowCount == 0)
        {
            return;
        }

        var stepPath = _resolvePath(_currentStepId ?? string.Empty, _currentStepName) ?? string.Empty;
        for (var i = 0; i < rowCount; i++)
        {
            var elapsed = TryReadOptionalDouble(elapsedCol, i);
            if (elapsed is null)
            {
                continue;
            }

            var name = nameCol is null || i >= nameCol.Data.Length
                ? "event"
                : Convert.ToString(nameCol.Data.GetValue(i)) ?? "event";
            var label = labelCol is null || i >= labelCol.Data.Length
                ? null
                : Convert.ToString(labelCol.Data.GetValue(i));
            var stored = new StoredEvent
            {
                Name = name,
                ElapsedMs = elapsed.Value,
                Label = string.IsNullOrWhiteSpace(label) ? null : label,
                Value = TryReadOptionalDouble(valueCol, i),
                StepPath = stepPath,
                Timestamp = ReadTimestamp(timestampCol, i),
            };
            StampExecution(stored, stepRunId);
            _events.Add(stored);
            _progress?.Report(new OpenTapProgress
            {
                Message = string.IsNullOrWhiteSpace(stored.Label) ? stored.Name : $"{stored.Name}:{stored.Label}",
                StepId = stored.ProducerStepId?.ToString() ?? _currentStepId,
                StepName = stored.ProducerStepId is { } producer ? OpenTapLoopProgress.FindStepById(_plan, producer)?.Name : _currentStepName,
                StepPath = stored.StepPath,
                StatusText = "Event",
                KeyValue = stored.Label ?? stored.Name,
                Event = new MeasurementEventMark(
                    stored.Name,
                    stored.ElapsedMs,
                    stored.Label,
                    stored.Value,
                    stored.StepPath, stored.ProducerStepId, stored.StepRunId, stored.LoopRunId, stored.LoopPath, stored.IterationIndex),
                OverallPercent = OverallPercent,
            });
        }
    }

    private static DateTimeOffset? ReadOriginalTime(ResultColumn? column, int index)
    {
        // The round-trip parser alone silently supplies the station's local offset.
        var text = ReadText(column, index);
        if (text is not { Length: >= 6 } || !(text.EndsWith('Z') || text[^6] is '+' or '-')) return null;
        return DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var timestamp) ? timestamp.ToUniversalTime() : null;
    }

    private DateTimeOffset ReadTimestamp(ResultColumn? column, int index)
        => DateTimeOffset.TryParseExact(ReadText(column, index), "O", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var timestamp) ? timestamp.ToUniversalTime() : _clock.UtcNow;

    private static string? ReadText(ResultColumn? column, int index)
        => column is not null && index < column.Data.Length
            ? Convert.ToString(column.Data.GetValue(index), CultureInfo.InvariantCulture)
            : null;

    private static string? ReadCaptureText(ResultColumn? column, int index)
    {
        var value = ReadText(column, index);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string? TryReadResultSource(ResultColumn? column, int index)
    {
        if (column is null) return null;
        if (index >= column.Data.Length) return SampleResultSources.Unverified;

        var raw = Convert.ToString(column.Data.GetValue(index));

        if (string.Equals(raw, SampleResultSources.Cached, StringComparison.OrdinalIgnoreCase))
        {
            return SampleResultSources.Cached;
        }

        if (string.Equals(raw, SampleResultSources.Measured, StringComparison.OrdinalIgnoreCase))
        {
            return SampleResultSources.Measured;
        }

        return SampleResultSources.Unverified;
    }

    private static double? TryReadOptionalDouble(ResultColumn? column, int index)
    {
        if (column is null || index >= column.Data.Length)
        {
            return null;
        }

        var value = ResultCell.Number(column.Data.GetValue(index));
        return double.IsFinite(value) ? value : null;
    }

    private static double? ReadCaptureExtent(ResultColumn? column, int index)
    {
        if (column is null) return null;
        if (index < column.Data.Length && column.Data.GetValue(index) is null or DBNull) return null;
        return TryReadOptionalDouble(column, index)
            ?? throw new InvalidDataException($"Capture column '{column.Name}' requires a finite number or a blank cell.");
    }

    private static string FormatSampleKey(StoredSample sample)
    {
        if (sample.IsSkipped) return sample.SkipDescription;
        var key = sample.EffectiveMetricKey;
        var role = string.IsNullOrWhiteSpace(sample.DisplayRole) ? null : sample.DisplayRole;
        var unit = string.IsNullOrWhiteSpace(sample.Unit) ? null : sample.Unit;
        var value = sample.FormatInstrumentValue() ?? sample.Value.ToString("G6", System.Globalization.CultureInfo.InvariantCulture);
        if (role is null && unit is null)
        {
            return $"{key}={value}";
        }

        if (unit is null)
        {
            return $"{key} [{role}] {value}";
        }

        if (role is null)
        {
            return $"{key}={value} {unit}";
        }

        return $"{key} [{role}] {value} {unit}";
    }

    private void FlushCoalescedSample()
    {
        if (_coalescedSample is null)
        {
            return;
        }

        var sample = _coalescedSample;
        var percent = _coalescedPercent;
        _coalescedSample = null;
        _lastSampleReportTimestamp = Stopwatch.GetTimestamp();
        _progress?.Report(new OpenTapProgress
        {
            Message = "Sample",
            Sample = sample,
            StepId = sample.ProducerStepId?.ToString(),
            StepName = sample.ProducerStepId is { } producer ? OpenTapLoopProgress.FindStepById(_plan, producer)?.Name : null,
            StepPath = sample.StepPath,
            OverallPercent = percent,
        });
    }
}
