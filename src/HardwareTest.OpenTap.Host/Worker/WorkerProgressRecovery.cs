using System.Text.Json;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Serialization;

namespace HardwareTest.OpenTap.Host.Worker;

/// One instance per admitted request. The worker pump waits for each acknowledgement.
/// RequestCore drains entered callbacks before allowing the owner to read or dispose this log.
internal sealed class WorkerProgressRecovery(string runId, long generation, long attempt, Func<Stream> openSpool) : IDisposable
{
    private readonly List<int> _lengths = [];
    private readonly MemoryStream _chunk = new();
    private Stream? _spool;
    private int _spooled;
    private int _bytes;
    private readonly object _receiveGate = new();
    private long _readoutUpdates;
    private long _received;
    private long _samples;
    private bool _terminal;
    private bool _limit;
    private bool _disk;
    private bool _invalid;

    internal void Receive(OpenTapProgress progress)
    {
        lock (_receiveGate) Append(progress);
    }

    private void Append(OpenTapProgress progress)
    {
        // A prompt can be open for hours. UI refreshes carry no measurement
        // evidence and would otherwise exhaust the prefix before work resumes.
        if (progress.IsInteractionUpdate && !progress.IsCompleted && progress.Result is null
            && progress.Sample is null && progress.CaptureSamples is not { Length: > 0 } && progress.Event is null)
        {
            _readoutUpdates++;
            return;
        }
        _received++;
        _samples += (progress.Sample is null ? 0L : 1L) + (progress.CaptureSamples?.Length ?? 0);
        _terminal |= progress.IsCompleted;
        // Keep a prefix. Never fill a gap with later frames or infer unobserved rows.
        if (_limit || _disk || _invalid) return;
        if (_received > WorkerLossDiagnostics.MaxFrames || _samples > WorkerLossDiagnostics.MaxSamples
            || progress.CaptureSamples is { Length: > WorkerLossDiagnostics.MaxBatch })
        {
            _limit = true;
            return;
        }

        byte[] bytes;
        try
        {
            var frame = Project(progress, _received);
            // Reject excessive text before asking the serializer to allocate an
            // escaped copy. The exact UTF-8 budget is checked below.
            if (TextLength(frame) > WorkerLossDiagnostics.MaxFrameBytes)
            {
                _limit = true;
                return;
            }
            bytes = JsonSerializer.SerializeToUtf8Bytes(frame, AppJsonContext.Default.RecoveredProgress);
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException or InvalidDataException)
        {
            _invalid = true;
            return;
        }

        if (bytes.Length > WorkerLossDiagnostics.MaxFrameBytes || bytes.Length > WorkerLossDiagnostics.MaxBytes - _bytes)
        {
            _limit = true;
            return;
        }
        _bytes += bytes.Length;
        _lengths.Add(bytes.Length);
        _chunk.Write(bytes);
        if (_chunk.Length < WorkerLossDiagnostics.MaxFrameBytes) return;
        try
        {
            _spool ??= openSpool();
            _chunk.WriteTo(_spool);
            _spool.Flush();
            _spooled = _lengths.Count;
            _chunk.SetLength(0);
        }
        catch (Exception error) when (StorageError(error))
        {
            // The last write may have been partial. Keep the whole uncommitted
            // chunk in memory and only read the confirmed prefix from disk.
            _disk = true;
        }
    }

    internal WorkerLossDiagnostics Recover()
    {
        var frames = new List<RecoveredProgress>(_lengths.Count);
        try
        {
            if (_spooled > 0) _spool!.Position = 0;
            _chunk.Position = 0;
            var buffer = new byte[_lengths.Count == 0 ? 0 : _lengths.Max()];
            for (var i = 0; i < _lengths.Count; i++)
            {
                var span = buffer.AsSpan(0, _lengths[i]);
                (i < _spooled ? _spool! : _chunk).ReadExactly(span);
                var frame = JsonSerializer.Deserialize(span, AppJsonContext.Default.RecoveredProgress);
                if (frame is null || frame.Sequence != i + 1) throw new InvalidDataException("Invalid recovery spool sequence.");
                frames.Add(frame);
            }
        }
        catch (Exception error) when (StorageError(error) || error is JsonException) { _disk = true; }
        CloseSpool();
        return new WorkerLossDiagnostics
        {
            Version = WorkerLossDiagnostics.CurrentVersion,
            RunId = runId,
            Generation = generation,
            Attempt = attempt,
            MissingTerminalSummary = true,
            SawTerminalProgress = _terminal,
            ReadoutUpdates = _readoutUpdates,
            ReceivedFrames = _received,
            ReceivedSamples = _samples,
            SpoolFailed = _disk,
            LimitReached = _limit,
            ProjectionFailed = _invalid,
            Truncated = frames.Count != _received,
            Frames = [.. frames],
        };
    }

    private static bool StorageError(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidDataException or ArgumentException or NotSupportedException or InvalidOperationException;

    private void CloseSpool()
    {
        try { _spool?.Dispose(); }
        catch (Exception error) when (StorageError(error)) { _disk = true; }
        _spool = null;
    }

    public void Dispose()
    {
        CloseSpool();
        _chunk.Dispose();
    }

    private static long TextLength(RecoveredProgress frame)
    {
        static long Size(string? value)
        {
            return value?.Length ?? 0;
        }

        static long SampleText(RecoveredSample s)
        {
            return Size(s.Channel) + Size(s.MetricKey) + Size(s.DisplayRole) + Size(s.Unit) + Size(s.StepPath)
                    + Size(s.LoopPath) + Size(s.CaptureId) + Size(s.CaptureCoordinateBasis) + Size(s.CaptureCoordinateUnit)
                    + Size(s.InstrumentValueText) + Size(s.AuthoredLogicalSlot) + Size(s.ActualOwnerSlot)
                    + Size(s.WorkflowObservation?.TimingBasis) + Size(s.SkipReason) + Size(s.MetricDisplayName);
        }

        return Size(frame.Message) + Size(frame.StepName) + Size(frame.StepPath) + Size(frame.StepId)
            + Size(frame.Verdict) + Size(frame.StatusText) + Size(frame.KeyValue) + Size(frame.IterationText)
            + Size(frame.Event?.Name) + Size(frame.Event?.Label) + Size(frame.Event?.StepPath) + Size(frame.Event?.LoopPath)
            + (frame.Sample is null ? 0 : SampleText(frame.Sample)) + (frame.CaptureSamples?.Sum(SampleText) ?? 0);
    }

    private static RecoveredProgress Project(OpenTapProgress p, long sequence)
    {
        if (p.Message is null) throw new InvalidDataException("Missing progress message.");
        var interaction = p.AwaitingOperator || p.IsInteractionUpdate || p.InteractionRequest is not null
            || p.OperatorPromptMessage is not null || p.ClosedInteractionId is not null || p.AnsweredInteractionId is not null;
        return new(sequence, interaction ? "Operator interaction" : p.Message, p.StepName, p.StepPath, p.StepId,
            p.Verdict, p.StatusText, interaction ? null : p.KeyValue, p.OverallPercent, p.IsCompleted, p.Result,
            p.IterationIndex, p.IterationTotal, p.IterationText, p.Sample is null ? null : ProjectSample(p.Sample),
            p.CaptureSamples?.Select(ProjectSample).ToArray(),
            p.Event is not { } e ? null : new(e.Name, e.ElapsedMs, e.Label, e.Value, e.StepPath, e.ProducerStepId,
                e.StepRunId, e.LoopRunId, e.LoopPath, e.IterationIndex));
    }

    private static RecoveredSample ProjectSample(MeasurementSampleEvent s)
    {
        if (s?.Channel is null) throw new InvalidDataException("Missing capture sample or channel.");
        return new(s.Channel, s.Index, s.Value, s.Timestamp, s.MetricKey, s.DisplayRole, s.Unit, s.LimitLow,
            s.LimitHigh, s.ElapsedMs, s.ProducerStepId, s.StepRunId, s.StepPath, s.LoopPath, s.IterationIndex,
            s.LoopRunId, s.IsCapture, s.SampleIndex, s.CaptureId, s.CaptureCoordinateBasis, s.CaptureCoordinate,
            s.CaptureCoordinateUnit, s.CaptureIntervalStart, s.CaptureCoordinateEnd, s.CaptureMaximum,
            s.TimestampIsHostReceipt, s.InstrumentValueText, s.WorkflowObservation, s.AuthoredLogicalSlot, s.ActualOwnerSlot)
        {
            Skipped = s.IsSkipped,
            SkipReason = s.SkipReason,
            MetricDisplayName = s.IsSkipped ? s.MetricDisplayName : null,
        };
    }
}
