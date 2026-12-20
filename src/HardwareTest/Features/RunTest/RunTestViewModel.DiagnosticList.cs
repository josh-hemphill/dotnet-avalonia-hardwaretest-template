using HardwareTest.Core.Runs;
using HardwareTest.OpenTap.Host;
using ReactiveUI;
using ReactiveUI.Primitives;

namespace HardwareTest.Features.RunTest;

public partial class RunTestViewModel
{
    // A list is a request for one diagnostic run. Editing it never changes
    // Enabled, the focused row or the ordinary Run and Run Selected commands.
    internal DiagnosticRoots? DiagnosticList { get; private set; }
    public IReadOnlyList<string> DiagnosticPaths => DiagnosticList?.Paths() ?? [];
    public string DiagnosticRunLabel => $"Run diagnostics ({DiagnosticList?.Items.Length ?? 0})";
    public string? SelectedDiagnosticPath
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public ReactiveCommand<RxVoid, RxVoid> AddDiagnosticCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> RemoveDiagnosticCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> ClearDiagnosticsCommand { get; }
    public bool CanEditDiagnostics => IsEngineerDebugMode && !IsRunning && IsSelectedProgramReady && !ProgramSelection.IsBusy;
    public bool CanStartDiagnostics => DiagnosticBlock() is null;
    public string DiagnosticRunTip => DiagnosticBlock() ?? "Run the listed tests with required guards and shutdown.";

    private string? DiagnosticBlock()
    {
        if (!IsEngineerDebugMode) return "Diagnostics require Engineer/Debug mode.";
        if (DiagnosticList is not { } roots) return "Add an enabled test or group to the list first.";
        if (!CanStartRunBase || ProgramSelection.SelectedProgram is not { } program) return CanStartRunTip;
        if (References.IsAcquisition) return "Turn off reference acquisition before running diagnostics.";
        try
        {
            if (References.HasRules && !References.IsReadyForRules(DiagnosticReferenceRules(program, roots)))
                return "Choose compatible references for the listed tests before running diagnostics.";
        }
        catch (InvalidOperationException error) { return error.Message; }
        return null;
    }

    private void SetDiagnosticList(DiagnosticRoots? roots)
    {
        DiagnosticList = roots;
        this.RaisePropertyChanged(nameof(DiagnosticPaths));
        this.RaisePropertyChanged(nameof(DiagnosticRunLabel));
        SelectedDiagnosticPath = roots?.Items[0].StepPath;
        this.RaisePropertyChanged(nameof(CanStartDiagnostics));
        this.RaisePropertyChanged(nameof(DiagnosticRunTip));
    }

    private void AddDiagnostic()
    {
        if (!CanEditDiagnostics) return;
        if (StepTree.SelectedStep is not { IsReadOnlyEvidence: false } step || !StepTree.IsSelectedStepVisible()
            || StationOverrides.ResolveLiveStep(step) is null)
        {
            SetBanner(RunBannerSeverity.Warning, "Select a visible test or group to add to diagnostics.");
            return;
        }

        try
        {
            if (DiagnosticList is { } prior) _ = ResolveDiagnosticList(prior);
            var roots = OpenTapDiagnosticSelection.Resolve(_plan.StepTree, [.. DiagnosticPaths, step.Path]).Roots;
            var covered = roots == DiagnosticList;
            SetDiagnosticList(roots);
            SelectedDiagnosticPath = roots.Items.FirstOrDefault(item => item.StepId == step.Id)?.StepPath ?? SelectedDiagnosticPath;
            Status = covered ? "This step is already covered by the diagnostic list."
                : $"Added {step.Path}. Diagnostics cannot certify a DUT or renew station health.";
        }
        catch (InvalidOperationException error)
        {
            SetBanner(RunBannerSeverity.Warning, error.Message);
        }
    }

    private void RemoveDiagnostic()
    {
        if (!CanEditDiagnostics || DiagnosticList is not { } list || SelectedDiagnosticPath is not { } path) return;
        var remaining = list.Items.RemoveAll(item => item.StepPath == path);
        SetDiagnosticList(remaining.IsEmpty ? null : new(remaining));
    }

    internal OpenTapDiagnosticSelection ResolveDiagnosticList(DiagnosticRoots expected)
    {
        var selection = OpenTapDiagnosticSelection.Resolve(_plan.StepTree, expected.Paths());
        if (!IsEngineerDebugMode || selection.Roots != expected)
            throw new InvalidOperationException("The diagnostic steps or Engineer/Debug mode changed. Reload and reselect the steps.");
        return selection;
    }
}
