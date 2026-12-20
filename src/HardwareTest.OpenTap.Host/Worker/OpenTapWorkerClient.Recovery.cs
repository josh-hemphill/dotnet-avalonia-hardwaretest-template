using HardwareTest.Core.Runs;

namespace HardwareTest.OpenTap.Host.Worker;

public sealed partial class OpenTapWorkerClient
{
    private Stream OpenRecoverySpool(string runId, bool scripted)
    {
        var store = _runStore ?? new FileRunStore(RunSimulationEvidence.RunsDirectory(_settings.DataDirectory, scripted));
        var path = Path.Combine(store.GetRunDirectory(runId), $".progress-{Guid.NewGuid():N}.tmp");
        return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 1,
            FileOptions.DeleteOnClose | FileOptions.SequentialScan);
    }

    private static bool ConnectionFailed(Exception error) => error is OpenTapWorkerProcessException
        || (error is AggregateException aggregate && aggregate.Flatten().InnerExceptions.Any(e => e is OpenTapWorkerProcessException));

    // A finally block can fail after an outcome has been selected. Carry that
    // same outcome across both watchdog completion and admission release.
    private static Exception RetirementFailure(Exception retirement, OpenTapRunSummary? outcome, Exception? original)
    {
        var cause = original is null || ReferenceEquals(original, retirement) ? retirement
            : new AggregateException("Run and Worker retirement both failed.", original, retirement);
        return outcome is null ? cause : new OpenTapWorkerRunException(outcome, cause);
    }
}
