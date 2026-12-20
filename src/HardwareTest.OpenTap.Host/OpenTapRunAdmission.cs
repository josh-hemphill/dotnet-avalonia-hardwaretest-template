using System.Text;
using HardwareTest.Core.BenchReferences;
using HardwareTest.Core.Runs;

namespace HardwareTest.OpenTap.Host;

/// The same immutable request is checked before qualification, at dispatch,
/// and against the returned measurements. No mutable UI row crosses this boundary.
public sealed record OpenTapRunAdmission(Guid LoadId, RunSelectionEvidence Evidence)
{
    // Snapshot the requested change list before an approval dialog or
    // station preparation can alter the live plan.
    public static string RequestedChanges(IReadOnlyList<OpenTapStepNode> tree, string? overlayId = null, bool? overlayEnabled = null)
    {
        var changes = new List<string>();
        void Visit(IReadOnlyList<OpenTapStepNode> nodes)
        {
            foreach (var step in nodes)
            {
                var enabled = step.Id == overlayId ? overlayEnabled ?? step.Enabled : step.Enabled;
                if (step.AuthoredEnabled != enabled)
                    changes.Add((enabled ? "+" : "-") + step.Id);
                Visit(step.Children);
            }
        }
        Visit(tree);
        return string.Join(",", changes);
    }

    public static OpenTapRunAdmission Capture(Guid loadId, OpenTapProgramArtifactIdentity? artifacts,
        IReadOnlyList<OpenTapStepNode> tree, bool acquisition, string? path, bool includeCleanup)
        => Capture(loadId, artifacts, tree, acquisition, path, includeCleanup, null);

    public static OpenTapRunAdmission CaptureDiagnostic(Guid loadId, OpenTapProgramArtifactIdentity? artifacts,
        IReadOnlyList<OpenTapStepNode> tree, bool acquisition, IReadOnlyList<string> paths)
        => Capture(loadId, artifacts, tree, acquisition, null, true, OpenTapDiagnosticSelection.Resolve(tree, paths));

    internal static OpenTapRunAdmission Capture(Guid loadId, OpenTapProgramArtifactIdentity? artifacts,
        IReadOnlyList<OpenTapStepNode> tree, bool acquisition, string? path, bool includeCleanup,
        OpenTapDiagnosticSelection? diagnostic)
    {
        if (diagnostic is not null && (acquisition || path is not null || !includeCleanup))
            throw new InvalidOperationException("Diagnostic lists require cleanup and cannot be combined with a single step or reference acquisition.");
        if (path is null && !includeCleanup)
            throw new InvalidOperationException("Whole-program runs require cleanup. Only a single step can omit cleanup.");
        var selected = path is null ? null : OpenTapStepNode.Resolve(tree, path)
            ?? throw new InvalidOperationException("Selected step is missing or ambiguous. Reload and select it again.");
        var changes = RequestedChanges(tree);
        var planHash = artifacts?.PlanSha256 ?? string.Empty;
        var sidecarHash = artifacts?.ProgramSidecarSha256 ?? string.Empty;
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);
        writer.Write(diagnostic is null ? "hardwaretest.run-mask.v1" : "hardwaretest.diagnostic-union.v1");
        if (diagnostic is not null)
        {
            writer.Write(diagnostic.Roots.Items.Length);
            foreach (var root in diagnostic.Roots.Items) writer.Write(root.StepId);
        }
        writer.Write(planHash);
        writer.Write(sidecarHash);
        writer.Write(selected?.Id ?? string.Empty);
        writer.Write(includeCleanup);
        writer.Write(acquisition);
        var selectedEnabled = selected is null;
        void Visit(IReadOnlyList<OpenTapStepNode> steps, bool parentEnabled)
        {
            writer.Write(steps.Count);
            foreach (var step in steps)
            {
                var enabled = parentEnabled && step.Enabled;
                writer.Write(step.Id);
                writer.Write(step.Path);
                writer.Write(step.AuthoredEnabled);
                writer.Write(step.Enabled);
                writer.Write(enabled);
                if (diagnostic is not null) writer.Write(diagnostic.EnabledIds.Contains(step.Id));
                if (ReferenceEquals(selected, step)) selectedEnabled = enabled;
                Visit(step.Children, enabled);
            }
        }
        Visit(tree, true);
        if (!selectedEnabled) throw new InvalidOperationException($"Enabled step not found: {path}");
        if (acquisition && changes.Length != 0)
            throw new InvalidOperationException("Restore the authored step selection before acquiring a reference.");
        var scope = acquisition ? RunExecutionScopes.ReferenceAcquisition
            : diagnostic is not null || changes.Length != 0 ? RunExecutionScopes.DiagnosticSelection
            : selected is not null ? RunExecutionScopes.SelectedStep : RunExecutionScopes.FullSuite;
        return new(loadId, new RunSelectionEvidence(planHash, sidecarHash,
            BenchReferenceIdentity.Sha256(bytes.ToArray()), changes, scope, path, selected?.Id, includeCleanup)
        { Roots = diagnostic?.Roots });
    }

    public void RequireMatch(OpenTapRunAdmission? actual)
    {
        if (actual != this)
            throw new InvalidOperationException("The program, run scope or enabled steps changed. Reload the program and check the selection.");
    }
}

/// Used by Operator in addition to the ordinary plan and execution surfaces.
public interface IOpenTapAdmissionSession
{
    Task<OpenTapRunAdmission> PrepareRunAsync(string? stepPath, bool includeCleanup, CancellationToken cancellationToken);
    Task<OpenTapRunAdmission> PrepareDiagnosticAsync(IReadOnlyList<string> stepPaths, CancellationToken cancellationToken)
        => throw new NotSupportedException("Install matching Operator and Worker versions to run diagnostic lists.");
    Task<OpenTapRunSummary> RunVerifiedAsync(OpenTapRunAdmission admission, IProgress<OpenTapProgress> progress,
        CancellationToken cancellationToken, string runId);
}
