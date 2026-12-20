using HardwareTest.Core.Runs;
using OpenTap;

namespace HardwareTest.OpenTap.Host;

public sealed partial class OpenTapSession : IOpenTapAdmissionSession
{
    private (ITestStep Step, Guid Id, bool Enabled, bool Protected)[] _authored = [];
    internal Guid? PlanLoadId { get; private set; }
    internal bool ReferenceAcquisition { get; private set; }

    public Task<OpenTapRunAdmission> PrepareRunAsync(string? stepPath, bool includeCleanup, CancellationToken cancellationToken)
        => PrepareAsync(stepPath, includeCleanup, null, cancellationToken);

    public Task<OpenTapRunAdmission> PrepareDiagnosticAsync(IReadOnlyList<string> stepPaths, CancellationToken cancellationToken)
        => PrepareAsync(null, true, stepPaths ?? throw new ArgumentNullException(nameof(stepPaths)), cancellationToken);

    private Task<OpenTapRunAdmission> PrepareAsync(string? stepPath, bool includeCleanup, IReadOnlyList<string>? paths,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var read = TryEnterPlanRead() ?? throw new InvalidOperationException("The plan is busy. Wait for the current operation to finish.");
        return Task.FromResult(DescribeRun(stepPath, includeCleanup, paths, out _));
    }

    public Task<OpenTapRunSummary> RunVerifiedAsync(OpenTapRunAdmission admission, IProgress<OpenTapProgress> progress,
        CancellationToken cancellationToken, string runId)
        => RunAsyncCore(progress, cancellationToken, runId, admission.Evidence.StepPath, admission.Evidence.IncludeCleanup, expected: admission,
            stepPaths: admission.Evidence.Roots?.Paths());

    private static HashSet<ITestStep> ProtectedSteps(ITestStep[] steps)
    {
        // Flatten visits parents before children, so one reverse pass handles
        // every nested guard without walking each subtree again.
        var guards = new HashSet<ITestStep>(ReferenceEqualityComparer.Instance);
        for (var i = steps.Length - 1; i >= 0; i--)
        {
            if (OpenTapStepKinds.IsRunGuard(steps[i]) || steps[i].ChildTestSteps.Any(guards.Contains))
                _ = guards.Add(steps[i]);
        }

        return guards;
    }

    private static (ITestStep Step, Guid Id, bool Enabled, bool Protected)[] AuthoredSteps(TestPlan plan)
    {
        var steps = OpenTapStepTree.Flatten(plan).ToArray();
        var guards = ProtectedSteps(steps);
        return [.. steps.Select(step => (step, step.Id, step.Enabled, guards.Contains(step)))];
    }

    private void RequireSelectionMode(RunSelectionEvidence selection)
    {
        if (selection.ExecutionScope == RunExecutionScopes.DiagnosticSelection && !_settings.IsEngineerDebugMode)
            throw new InvalidOperationException("Diagnostic step changes require Engineer/Debug mode. Restore the authored selection and reload.");
    }

    private OpenTapRunAdmission DescribeRun(string? path, bool cleanup, IReadOnlyList<string>? paths,
        out OpenTapDiagnosticSelection? diagnostic)
    {
        if (paths is not null && !_settings.IsEngineerDebugMode)
            throw new InvalidOperationException("Diagnostic lists require Engineer/Debug mode.");
        var plan = _plan ?? throw new InvalidOperationException("Load a plan before running.");
        var loadId = PlanLoadId ?? throw new InvalidOperationException("Missing program identity.");
        if (_executionAdmission?.PlanPath is { } planPath)
        {
            var (planBytes, sidecarBytes) = PlanExecutionAdmission.ReadArtifactPair(planPath);
            if (LoadedPlanSha256 != BenchProgramHandoff.Hash(planBytes)
                || LoadedProgramSidecarSha256 != (sidecarBytes is null ? null : BenchProgramHandoff.Hash(sidecarBytes)))
            {
                throw new InvalidOperationException("The compiled plan or sidecar changed. Reload the program before Run.");
            }
        }

        // Derive authority from the OpenTAP objects. StepTree is published to
        // clients for display, and a caller can change the published objects.
        var current = OpenTapStepTree.Flatten(plan).ToArray();
        if (_authored.Length != current.Length) throw UnstablePlan();
        var guards = ProtectedSteps(current);
        for (var index = 0; index < current.Length; index++)
        {
            var original = _authored[index];
            var step = current[index];
            if (!ReferenceEquals(original.Step, step) || original.Id != step.Id
                || (original.Enabled != step.Enabled && (original.Protected || guards.Contains(step))))
            {
                throw UnstablePlan();
            }
        }
        var tree = OpenTapStepTree.Build(plan, _authored.ToDictionary(item => item.Step, item => item.Enabled,
            (IEqualityComparer<ITestStep>)ReferenceEqualityComparer.Instance), _rootPaths, PlanExecutionAdmission.RequiresPhysicalAdmission(_settings));
        diagnostic = paths is null ? null : OpenTapDiagnosticSelection.Resolve(tree, paths);
        var request = OpenTapRunAdmission.Capture(loadId, LoadedProgramArtifactIdentity, tree, ReferenceAcquisition, path, cleanup, diagnostic);
        RequireSelectionMode(request.Evidence);
        return request;

        static InvalidOperationException UnstablePlan()
        {
            return new("The plan structure or a protected step changed. Reload the authored program before running.");
        }
    }
}
