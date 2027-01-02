using System.Text.Json;
using System.Text.Json.Serialization;
using HardwareTest.Core.Serialization;

namespace HardwareTest.Core.Runs;

/// Ordered host observations only. A progress verdict, even terminal progress,
/// does not establish a result, a completed step or a valid instrument reading.
public sealed record WorkerLossDiagnostics
{
    public const int CurrentVersion = 1;
    public const int MaxFrames = 32_768;
    public const int MaxSamples = 65_536;
    public const int MaxBatch = 128;
    public const int MaxFrameBytes = 256 * 1024;
    public const int MaxBytes = 16 * 1024 * 1024;

    public required int Version { get; init; }
    public required string RunId { get; init; }
    public required long Generation { get; init; }
    public required long Attempt { get; init; }
    public required bool MissingTerminalSummary { get; init; }
    public required bool SawTerminalProgress { get; init; }
    public long ReadoutUpdates { get; init; }
    public required long ReceivedFrames { get; init; }
    public required long ReceivedSamples { get; init; }
    public required bool LimitReached { get; init; }
    public required bool SpoolFailed { get; init; }
    public required bool ProjectionFailed { get; init; }
    public required bool Truncated { get; init; }
    public required RecoveredProgress[] Frames { get; init; }

    [JsonIgnore] public int RetainedSamples => Frames.Sum(frame => frame.SampleCount);
    [JsonIgnore]
    public string Description =>
        $"Partial diagnostics only. Missing terminal summary. Retained {Frames.Length} of {ReceivedFrames} progress frames, "
        + $"{RetainedSamples} of {ReceivedSamples} delivered samples. Unsent rows and capture tails are unknown. Cannot certify."
        + (ReadoutUpdates > 0 ? $" Excluded {ReadoutUpdates} display updates." : "")
        + (Truncated ? " Truncated." : "")
        + (LimitReached ? " Recovery limit reached." : "")
        + (SpoolFailed ? " Temporary storage failed. Check disk space and permissions." : "")
        + (ProjectionFailed ? " Invalid progress data." : "");

    internal void Validate(TestRunRecord run)
    {
        if (run.SchemaVersion < SchemaVersions.WorkerLossTestRunRecord || Version != CurrentVersion
            || RunId != run.RunId || Generation <= 0 || Attempt <= 0 || !MissingTerminalSummary
            || run.IsInProgress || run.CompletedAt is null || run.Result is not (RunResult.Error or RunResult.Cancelled)
            || run.Selection is null || run.Samples is not { Count: 0 } || run.Events is not { Count: 0 }
            || run.Steps is not { Count: 0 } || run.StepAttempts is not { Count: 0 }
            || run.Commissioning is not { Count: 0 } || run.CommissioningUses is not { Count: 0 }
            || run.SpectrumEnvelopes is not { Count: 0 } || run.SpectrumEnvelopeResults is not { Count: 0 }
            || run.SuiteCommissioningScopes is not null || run.SuiteHealthVariances is not null
            || run.ReferenceEvaluations is not { Count: 0 } || run.ReferenceBackendResult is RunResult.Passed or RunResult.Failed
            || run.Attestations is not { Count: 0 } || run.Reports is not { Count: 0 }
            || ReadoutUpdates < 0 || Frames is null || Frames.Length > MaxFrames || ReceivedFrames < Frames.Length)
        {
            throw new InvalidDataException("Invalid or mixed worker-loss evidence.");
        }

        var size = 0;
        var samples = 0;
        var terminal = false;
        for (var i = 0; i < Frames.Length; i++)
        {
            var frame = Frames[i];
            if (frame is null || frame.Message is null || frame.Sample is { Channel: null } || frame.Sequence != i + 1 || frame.CaptureSamples is { Length: > MaxBatch }
                || frame.CaptureSamples?.Any(point => point?.Channel is null) == true
                || (samples += frame.SampleCount) > MaxSamples)
            {
                throw new InvalidDataException("Invalid worker-loss progress sequence or sample count.");
            }

            if (run.SchemaVersion < SchemaVersions.SkippedObservations
                && (frame.Result == RunResult.Skipped || frame.Sample?.Skipped == true
                    || frame.CaptureSamples?.Any(sample => sample.Skipped) == true))
            {
                throw new InvalidDataException("Recovered skips require run schema 9 or later.");
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(frame, AppJsonContext.Default.RecoveredProgress).Length;
            if (bytes > MaxFrameBytes || (size += bytes) > MaxBytes)
                throw new InvalidDataException("Worker-loss diagnostics exceed the recovery budget.");
            terminal |= frame.IsCompleted;
        }
        if (ReceivedSamples < samples || Truncated != (ReceivedFrames != Frames.Length)
            || (Truncated && !(SpoolFailed || LimitReached || ProjectionFailed))
            || (!Truncated && (LimitReached || ProjectionFailed))
            || (!Truncated && (ReceivedSamples != samples || terminal != SawTerminalProgress))
            || (terminal && !SawTerminalProgress))
        {
            throw new InvalidDataException("Inconsistent worker-loss delivery counts.");
        }
    }
}

public sealed record RecoveredProgress(
    long Sequence, string Message, string? StepName, string? StepPath, string? StepId,
    string? Verdict, string? StatusText, string? KeyValue, double OverallPercent,
    bool IsCompleted, RunResult? Result, int? IterationIndex, int? IterationTotal, string? IterationText,
    RecoveredSample? Sample, RecoveredSample[]? CaptureSamples, RecoveredEvent? Event)
{
    [JsonIgnore] public int SampleCount => (Sample is null ? 0 : 1) + (CaptureSamples?.Length ?? 0);
}

public sealed record RecoveredSample(
    [property: JsonRequired] string Channel, [property: JsonRequired] int Index,
    [property: JsonRequired, JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)] double Value,
    [property: JsonRequired] DateTimeOffset Timestamp, string? MetricKey, string? DisplayRole, string? Unit,
    double? LimitLow, double? LimitHigh, double? ElapsedMs, Guid? ProducerStepId, Guid? StepRunId,
    string? StepPath, string? LoopPath, int? IterationIndex, Guid? LoopRunId,
    bool IsCapture, int? SampleIndex, string? CaptureId, string? CaptureCoordinateBasis,
    double? CaptureCoordinate, string? CaptureCoordinateUnit, double? CaptureIntervalStart,
    double? CaptureCoordinateEnd, double? CaptureMaximum, bool TimestampIsHostReceipt,
    string? InstrumentValueText, WorkflowObservationProvenance? WorkflowObservation,
    string? AuthoredLogicalSlot, string? ActualOwnerSlot)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Skipped { get; init; }
    public string? SkipReason { get; init; }
    public string? MetricDisplayName { get; init; }
}

public sealed record RecoveredEvent(
    string Name, double ElapsedMs, string? Label, double? Value, string? StepPath,
    Guid? ProducerStepId, Guid? StepRunId, Guid? LoopRunId, string? LoopPath, int? IterationIndex);
