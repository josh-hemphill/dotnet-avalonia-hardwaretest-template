using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;

namespace HardwareTest.Features.RunTest;

public partial class RunTestViewModel
{
    private sealed record SavedSelection((string Plan, string Sidecar)? Artifacts, Dictionary<string, bool> Changes, DiagnosticRoots? Roots);

    // A catalog refresh replaces ProgramItemViewModel instances. Keep the
    // previous mask only for that refresh and that exact program. The load
    // still has to prove the same bytes and stable step identities.
    private (ProgramItemViewModel Program, SavedSelection Selection)? _refreshSelection;

    private void OnProgramBusyChanged()
    {
        _refreshSelection = ProgramSelection.IsBusy && IsEngineerDebugMode
            && ProgramSelection.SelectedProgram is { } current && CaptureSelection(current) is { } mask
            ? (current, mask) : null;
    }

    private SavedSelection? TakeRefreshSelection(ProgramItemViewModel program)
    {
        var saved = _refreshSelection;
        _refreshSelection = null;
        return ProgramSelection.IsBusy && saved is { } prior
            && prior.Program.LoadKind == program.LoadKind
            && prior.Program.Id == program.Id && prior.Program.Path == program.Path
            ? prior.Selection : null;
    }

    private static IEnumerable<OpenTapStepNode> AllSteps(IEnumerable<OpenTapStepNode> roots)
    {
        foreach (var step in roots)
        {
            yield return step;
            foreach (var child in AllSteps(step.Children)) yield return child;
        }
    }

    private SavedSelection? CaptureSelection(ProgramItemViewModel program)
    {
        if (!ReferenceEquals(program, _readyProgram) || _programSelectionVersion != _readyProgramVersion)
            return null;
        var changed = AllSteps(_plan.StepTree).Where(step => step.Enabled != step.AuthoredEnabled)
            .ToDictionary(step => step.Id, step => step.Enabled, StringComparer.Ordinal);
        var roots = ProgramSelection.IsBusy ? DiagnosticList : null;
        return changed.Count == 0 && roots is null ? null : new(_loadedReferenceArtifacts, changed, roots);
    }

    private void RestoreSelection(SavedSelection? saved, (string Plan, string Sidecar)? artifacts, CancellationToken token)
    {
        if (saved is null) return;
        if (!IsEngineerDebugMode || saved.Artifacts != artifacts)
            throw new InvalidOperationException("The diagnostic program or Engineer/Debug mode changed. Reload and reselect the steps.");
        var steps = AllSteps(_plan.StepTree).ToLookup(step => step.Id, StringComparer.Ordinal);
        var replay = new List<(string Path, bool Enabled)>();
        foreach (var (id, enabled) in saved.Changes)
        {
            var matches = steps[id];
            if (matches.Count() != 1 || matches.First().AuthoredEnabled == enabled)
                throw new InvalidOperationException("A diagnostic step changed identity or authored state. Reload and reselect the steps.");
            var node = matches.Single();
            if (node.Enabled == enabled) continue;
            if (OpenTapStepNode.Resolve(_plan.StepTree, node.Path)?.Id != id)
                throw new InvalidOperationException("A diagnostic step path is ambiguous. Reload and reselect the steps.");
            replay.Add((node.Path, enabled));
        }
        foreach (var edit in replay)
        {
            token.ThrowIfCancellationRequested();
            if (!IsEngineerDebugMode || !_plan.TrySetStepEnabled(edit.Path, edit.Enabled))
                throw new InvalidOperationException("Cannot restore the requested diagnostic steps. Reload and check the selection.");
        }
        var confirmed = AllSteps(_plan.StepTree).Where(node => node.Enabled != node.AuthoredEnabled).ToArray();
        if (!IsEngineerDebugMode || saved.Changes.Count != confirmed.Length
            || confirmed.Any(node => !saved.Changes.TryGetValue(node.Id, out var enabled) || enabled != node.Enabled))
        {
            throw new InvalidOperationException("The effective selection changed while restoring the diagnostic steps. Reload and check the selection.");
        }
    }

    private void ClearDiagnosticSelection()
    {
        if (IsEngineerDebugMode) return;
        _refreshSelection = null;
        SetDiagnosticList(null);
        if (_readyProgram is not null
            && AllSteps(_plan.StepTree).Any(node => node.Enabled != node.AuthoredEnabled))
        {
            InvalidateSelectedProgram("Engineer/Debug mode ended. Reload programs to restore the authored step selection.");
        }
    }
}
