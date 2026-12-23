using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Host.Worker;

namespace HardwareTest.Features.RunTest;

public sealed partial class RunExecutionViewModel
{
    private IOpenTapAdmissionSession VerifiedSession => _runSession as IOpenTapAdmissionSession
        ?? throw new InvalidOperationException("Install matching Operator and Worker versions to verify the execution scope. Custom sessions must implement IOpenTapAdmissionSession.");

    // Passive readiness only. The Worker verifies the selection and applies
    // the actual mask before composing the run's device bindings.
    private IReadOnlySet<string> StationParticipants(SelectionTarget? target, bool includeCleanup, RunSelectionEvidence? list)
    {
        if (list?.Roots is { } roots)
            return OpenTapDiagnosticSelection.Resolve(_plan.StepTree, roots.Paths()).EnabledIds;

        var participants = new HashSet<string>(StringComparer.Ordinal);
        bool Visit(OpenTapStepNode step, bool parentEnabled, bool selected)
        {
            var enabled = parentEnabled && step.Enabled;
            selected |= step.Id == target?.Id;
            var include = enabled && selected;
            if (target is not null)
            {
                // Physical shutdown is mandatory when enabled. Mock shutdown
                // follows the cleanup request. Reference guards always run.
                include |= step.IsSafeShutdown
                    ? step.Guard == DiagnosticGuard.Required ? includeCleanup : enabled
                    : step.Guard == DiagnosticGuard.Required;
            }
            foreach (var child in step.Children) include |= Visit(child, enabled, selected);
            if (include) _ = participants.Add(step.Id);
            return include;
        }

        foreach (var root in _plan.StepTree) _ = Visit(root, true, target is null);
        return participants;
    }

    private RunSelectionEvidence CaptureDiagnosticList()
    {
        if (_host is not RunTestViewModel { IsEngineerDebugMode: true, DiagnosticList: { } roots } board)
            throw new InvalidOperationException("Add enabled steps to the diagnostic list in Engineer/Debug mode.");
        if (board.References.IsAcquisition)
            throw new InvalidOperationException("Turn off reference acquisition before running diagnostics.");
        // The load ID can change during preparation. Compare the immutable
        // evidence (including the artifact pair and mask) across that reload.
        var evidence = OpenTapRunAdmission.CaptureDiagnostic(Guid.Empty, _plan.LoadedProgramArtifactIdentity,
            _plan.StepTree, false, roots.Paths()).Evidence;
        if (evidence.Roots != roots) throw new InvalidOperationException("The diagnostic steps changed. Reload and reselect the steps.");
        return evidence;
    }

    private bool MatchesDiagnosticList(RunSelectionEvidence request)
        => _host is RunTestViewModel { IsEngineerDebugMode: true, References.IsAcquisition: false } board
            && board.DiagnosticList == request.Roots;

    private async Task<OpenTapRunAdmission> PrepareRunAsync(ProgramItemViewModel program,
        OpenTapProgramArtifactIdentity? artifacts, SelectionTarget? target,
        RunSelectionEvidence? listRequest, string requestedChanges, bool acquiring, CancellationToken token)
    {
        var request = listRequest is null
            ? await VerifiedSession.PrepareRunAsync(target?.Path, target is null || program.SelectionIncludesCleanup, token).ConfigureAwait(false)
            : await VerifiedSession.PrepareDiagnosticAsync(listRequest.Roots!.Paths(), token).ConfigureAwait(false);
        var scope = request.Evidence;
        if (scope.Roots != listRequest?.Roots || (listRequest is not null && (scope != listRequest || !MatchesDiagnosticList(listRequest)))
            || scope.ChangedStepIds != requestedChanges || scope.StepId != target?.Id || scope.StepPath != target?.Path
            || scope.IncludeCleanup != (target is null || program.SelectionIncludesCleanup)
            || scope.PlanSha256 != (artifacts?.PlanSha256 ?? "") || scope.SidecarSha256 != (artifacts?.ProgramSidecarSha256 ?? "")
            || (program.PlanSha256 is not null
                && (scope.PlanSha256 != program.PlanSha256 || scope.SidecarSha256 != (program.SidecarSha256 ?? ""))))
        {
            throw new InvalidOperationException("The selected program or step changed. Reload programs before starting again.");
        }

        var expected = acquiring ? RunExecutionScopes.ReferenceAcquisition
            : listRequest is not null || scope.ChangedStepIds.Length > 0 ? RunExecutionScopes.DiagnosticSelection
            : target is null ? RunExecutionScopes.FullSuite : RunExecutionScopes.SelectedStep;
        if (scope.ExecutionScope != expected || (acquiring && scope.ChangedStepIds.Length > 0))
            throw new InvalidOperationException("The execution scope changed. Restore the authored selection before running.");
        RequireDiagnosticMode(scope);
        return request;
    }

    private void RequireDiagnosticMode(RunSelectionEvidence scope)
    {
        if (scope.Roots is not null && !MatchesDiagnosticList(scope))
            throw new InvalidOperationException("The diagnostic list or mode changed. Review the steps before starting again.");
        if (scope.ExecutionScope == RunExecutionScopes.DiagnosticSelection && !_host.IsEngineerDebugMode)
            throw new InvalidOperationException("Diagnostic selections require Engineer/Debug mode. Reload the program to run the authored suite.");
    }

    private async Task<OpenTapRunSummary> ExecuteVerifiedAsync(OpenTapRunAdmission admission, string runId,
        RunSimulationEvidence? expectedSimulation, CancellationToken token)
    {
        RequireDiagnosticMode(admission.Evidence);
        OpenTapRunSummary summary;
        try { summary = await VerifiedSession.RunVerifiedAsync(admission, _progress, token, runId).ConfigureAwait(false); }
        catch (OpenTapWorkerRunException error) when (MatchesAttempt(error.Summary))
        {
            // The transport can fail after terminal delivery or during retirement.
            summary = error.Summary with { DeliveryFailed = true, ErrorMessage = error.Message };
        }
        catch (OpenTapProgressDeliveryException error) when (MatchesAttempt(error.Summary))
        {
            summary = error.Summary with { DeliveryFailed = true, ErrorMessage = $"{error.Summary.ErrorMessage} {error.Message} {error.InnerException?.Message}".Trim() };
        }
        if (summary.Selection != admission.Evidence || (summary.WorkerLoss is not null && !MatchesAttempt(summary)))
            throw new InvalidOperationException("The Worker returned a missing or mismatched execution scope. Check the saved request.");
        return summary;

        bool MatchesAttempt(OpenTapRunSummary candidate)
        {
            return candidate.RunId == runId && candidate.Selection == admission.Evidence
                && candidate.CompletedAt != default && Enum.IsDefined(candidate.Result)
                && (candidate.WorkerLoss is null || (candidate.WorkerLoss.RunId == runId
                    && candidate.Result is RunResult.Cancelled or RunResult.Error))
                && (expectedSimulation is null
                    || (candidate.Simulation is { Mode: "native-gpib" } simulation
                        && string.Equals(expectedSimulation.Digest, simulation.Digest, StringComparison.OrdinalIgnoreCase)
                        && (expectedSimulation.Scenario is null || simulation.Scenario == expectedSimulation.Scenario)
                        && (candidate.WorkerLoss is not null || !string.IsNullOrWhiteSpace(simulation.Scenario))));
        }
    }
}
