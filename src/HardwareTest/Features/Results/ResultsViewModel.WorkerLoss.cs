using System.Globalization;
using System.Text;
using HardwareTest.Core.Runs;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.Results;

public partial class ResultsViewModel
{
    private const int RecoveryPageSize = 16;
    private int _firstFrame;
    [Reactive] private string _recoveryText = string.Empty;
    [Reactive] private string _recoveryRange = string.Empty;
    [Reactive] private bool _hasEarlierProgress;
    [Reactive] private bool _hasLaterProgress;

    [ReactiveCommand]
    private void EarlierProgress() => ShowRecoveryPage(_firstFrame - RecoveryPageSize);

    [ReactiveCommand]
    private void LaterProgress() => ShowRecoveryPage(_firstFrame + RecoveryPageSize);

    // Open on the last observations. Bound the number of progress frames rendered
    // even for long attempts, and keep the projection out of measurement/chart APIs.
    private void ShowRecoveryPage(int first = int.MaxValue)
    {
        var frames = OpenedRun?.WorkerLoss?.Frames ?? [];
        var lastPage = Math.Max(0, frames.Length - 1) / RecoveryPageSize * RecoveryPageSize;
        _firstFrame = Math.Clamp(first, 0, lastPage);
        var end = Math.Min(_firstFrame + RecoveryPageSize, frames.Length);
        HasEarlierProgress = _firstFrame > 0;
        HasLaterProgress = end < frames.Length;
        RecoveryRange = frames.Length == 0 ? "No retained progress" : $"Frames {_firstFrame + 1}–{end} of {frames.Length}";
        var text = new StringBuilder();
        for (var i = _firstFrame; i < end; i++)
        {
            var frame = frames[i];
            _ = text.AppendLine($"#{frame.Sequence} {frame.StepPath ?? frame.StepName} {frame.StatusText} {frame.Verdict} {frame.Message}".TrimEnd());
            if (frame.Event is { } e)
                _ = text.AppendLine(FormattableString.Invariant($"  Event {e.Name} {e.Label} {e.Value} @ {e.ElapsedMs} ms"));
            if (frame.Sample is { } sample) AppendSample(text, sample);
            if (frame.CaptureSamples is { } batch)
                foreach (var point in batch) AppendSample(text, point);
        }
        RecoveryText = text.ToString();
    }

    private static void AppendSample(StringBuilder text, RecoveredSample sample)
    {
        if (sample.Skipped)
        {
            var reason = string.IsNullOrWhiteSpace(sample.SkipReason) ? "Reason not supplied" : sample.SkipReason;
            var name = string.IsNullOrWhiteSpace(sample.MetricDisplayName) ? "" : $" · {sample.MetricDisplayName}";
            _ = text.AppendLine($"  {sample.MetricKey ?? sample.Channel}{name} — Skipped ({reason})");
            return;
        }
        var value = sample.InstrumentValueText ?? sample.Value.ToString("R", CultureInfo.InvariantCulture);
        var coordinate = sample.CaptureCoordinate is { } x
            ? $" @ {x.ToString("R", CultureInfo.InvariantCulture)} {sample.CaptureCoordinateUnit}" : "";
        _ = text.AppendLine($"  {sample.Channel} {sample.CaptureId}[{sample.SampleIndex ?? sample.Index}]{coordinate} = {value} {sample.Unit}");
    }
}
