using HardwareTest.Core.Runs;

namespace HardwareTest.OpenTap.Host.Worker;

public sealed partial class OpenTapWorkerClient : IOpenTapAdmissionSession
{
    private Guid? _planLoadId;
    private bool _acquisition;

    private void RequireEngineerMode()
    {
        if (!_settings.IsEngineerDebugMode)
            throw new InvalidOperationException("Diagnostic selections require Engineer/Debug mode. Reload the program to restore its authored steps.");
    }

    private OpenTapRunAdmission? CaptureAdmission(string? path, bool cleanup, IReadOnlyList<string>? paths = null)
    {
        lock (_interactionSync)
        {
            if (paths is not null) RequireEngineerMode();
            if (_planLoadId is not { } loadId) return null;
            var admission = OpenTapRunAdmission.Capture(loadId, LoadedProgramArtifactIdentity, _stepTree, _acquisition, path, cleanup,
                paths is null ? null : OpenTapDiagnosticSelection.Resolve(_stepTree, paths));
            if (admission.Evidence.ExecutionScope == RunExecutionScopes.DiagnosticSelection) RequireEngineerMode();
            return admission;
        }
    }

    public Task<OpenTapRunSummary> RunSelectionAsync(IReadOnlyList<string> stepPaths, IProgress<OpenTapProgress>? progress = null,
        CancellationToken cancellationToken = default, string? runId = null)
    {
        ArgumentNullException.ThrowIfNull(stepPaths);
        var admission = CaptureAdmission(null, true, stepPaths) ?? throw new InvalidOperationException("Load a plan before running.");
        return ExecuteAsync(admission, null, true, progress, cancellationToken, runId);
    }

    public Task<OpenTapRunAdmission> PrepareRunAsync(string? stepPath, bool includeCleanup, CancellationToken cancellationToken)
        => PrepareAsync(stepPath, includeCleanup, null, cancellationToken);

    public Task<OpenTapRunAdmission> PrepareDiagnosticAsync(IReadOnlyList<string> stepPaths, CancellationToken cancellationToken)
        => PrepareAsync(null, true, stepPaths ?? throw new ArgumentNullException(nameof(stepPaths)), cancellationToken);

    private async Task<OpenTapRunAdmission> PrepareAsync(string? stepPath, bool includeCleanup,
        IReadOnlyList<string>? paths, CancellationToken cancellationToken)
    {
        var expected = CaptureAdmission(stepPath, includeCleanup, paths)
            ?? throw new InvalidOperationException("Load a plan before running.");
        var response = await RequestIdleAsync((generation, stop) => _process.RequestGeneration(generation,
            WorkerProtocol.VerifyRunSelection, expected, WorkerJsonContext.Default.OpenTapRunAdmission, stop),
            null, cancellationToken).ConfigureAwait(false);
        ThrowIfFailed(response);
        expected.RequireMatch(WorkerProtocol.ReadPayload(response, WorkerJsonContext.Default.OpenTapRunAdmission));
        expected.RequireMatch(CaptureAdmission(stepPath, includeCleanup, expected.Evidence.Roots?.Paths()));
        return expected;
    }

    public Task<OpenTapRunSummary> RunVerifiedAsync(OpenTapRunAdmission admission, IProgress<OpenTapProgress> progress,
        CancellationToken cancellationToken, string runId)
    {
        ArgumentNullException.ThrowIfNull(admission);
        var selection = admission.Evidence;
        admission.RequireMatch(CaptureAdmission(selection.StepPath, selection.IncludeCleanup, selection.Roots?.Paths()));
        return ExecuteAsync(admission, selection.StepPath, selection.IncludeCleanup, progress, cancellationToken, runId);
    }

    private async Task<OpenTapRunSummary> ExecuteAsync(OpenTapRunAdmission? admission, string? stepPath, bool includeCleanup,
        IProgress<OpenTapProgress>? progress, CancellationToken cancellationToken, string? runId)
    {
        var id = string.IsNullOrWhiteSpace(runId) ? Guid.NewGuid().ToString("N") : runId;
        var paths = admission?.Evidence.Roots?.Paths();
        var summary = stepPath is null && paths is null
            ? await RunCoreAsync(WorkerProtocol.Run, new WorkerRunRequest { RunId = id, Admission = admission, TraceInstrumentIo = _settings.TraceInstrumentIo },
                WorkerJsonContext.Default.WorkerRunRequest, progress, cancellationToken, id).ConfigureAwait(false)
            : await RunCoreAsync(WorkerProtocol.RunSelection, new WorkerRunSelectionRequest
            {
                TraceInstrumentIo = _settings.TraceInstrumentIo,
                StepPath = stepPath,
                StepPaths = paths,
                IncludeCleanup = includeCleanup,
                RunId = id,
                Admission = admission,
            }, WorkerJsonContext.Default.WorkerRunSelectionRequest, progress, cancellationToken, id).ConfigureAwait(false);
        // Worker replies must already match. Locally synthesized outcomes
        // (startup cancellation or Worker loss) still belong to this request.
        return summary.Selection is null && summary.Result is RunResult.Cancelled or RunResult.Error
            ? summary with { Selection = admission?.Evidence } : summary;
    }
}
