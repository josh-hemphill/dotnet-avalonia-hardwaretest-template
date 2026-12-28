using System.Globalization;
using System.Reflection;
using HardwareTest.OpenTap.Plugins.Basic;
using OpenTap;

namespace HardwareTest.Authoring;

public sealed partial class AuthoringWorkspaceViewModel
{
    private TimedWaitDraft? SelectedWait => SelectedSequence?.Section switch
    {
        SequenceSection.Setup => (SelectedSetup as TimedWaitSetup)?.Wait,
        SequenceSection.Measure => (SelectedMeasure as WaitNode)?.Wait,
        _ => null,
    };

    public bool HasWaitEditor => SelectedWait is not null;

    /// Labels come from the step so Authoring and the OpenTAP editor use the same words.
    public IReadOnlyList<string> WaitSkipOptions => SkipLabels;
    public IReadOnlyList<string> WaitPauseOptions => PauseLabels;
    private static readonly string[] SkipLabels = Labels<WaitSkipPolicy>(), PauseLabels = Labels<WaitPausePolicy>();

    public string WaitMessage
    {
        get => SelectedWait?.Message ?? string.Empty;
        set => UpdateSelectedWait(wait => wait with { Message = value });
    }

    public string WaitDurationSeconds
    {
        get => SelectedWait is { } wait
            ? SelectedFieldText(nameof(WaitDurationSeconds), wait.DurationSeconds.ToString(CultureInfo.InvariantCulture)) : string.Empty;
        set
        {
            if (SelectedWait is null || SelectedSequence?.NodeId is not { } nodeId || value == WaitDurationSeconds) return;
            var valid = TryPositiveFiniteNumber(value, out var seconds) && BasicExecutionLimits.IsValidWait(seconds);
            SetNumericFieldText(nodeId, nameof(WaitDurationSeconds), value, valid,
                state => UpdateSelectedWait(wait => wait with { DurationSeconds = seconds }, state));
        }
    }

    /// The selected wait's own problem, or the total that it contributes to.
    public string WaitDurationError
    {
        get
        {
            if (SelectedWait is not { } wait || SelectedProgram is not { } program || SelectedSequence?.NodeId is not { } nodeId) return string.Empty;
            // The form reads this three times after each key, and the total walks the whole program.
            if (!ReferenceEquals(_waitError.Program, program) || _waitError.NodeId != nodeId) _waitError = (program, nodeId, Find());
            return _waitError.Text;

            string Find()
            {
                return !BasicExecutionLimits.IsValidWait(wait.DurationSeconds)
                    || program.AuthoringState.IncompleteNumericText.ContainsKey(AuthoringDocumentState.FieldKey(nodeId, nameof(WaitDurationSeconds)))
                    ? AuthoringWaits.DurationRequirement
                    : AuthoringWaits.TotalIssue(program)?.Message ?? string.Empty;
            }
        }
    }

    private (ProgramDraft? Program, Guid NodeId, string Text) _waitError;

    public string WaitDurationHelp => AuthoringWaits.DurationHelp;

    /// Says what the choice means for the program and the operator, next to the list.
    public string WaitSkipHelp => SelectedWait?.Skip switch
    {
        WaitSkipPolicy.BeforeStart => "The program stops here until the operator starts or skips the wait. Once started, it runs to the end.",
        WaitSkipPolicy.WhileWaiting => "The countdown starts by itself. The operator can end it early.",
        WaitSkipPolicy.BeforeStartOrWhileWaiting => "The program stops here until the operator starts or skips the wait. They can also end it early.",
        WaitSkipPolicy.Never => "The countdown starts by itself and runs to the end.",
        _ => string.Empty,
    };

    public string WaitPauseHelp => SelectedWait?.Pause switch
    {
        WaitPausePolicy.AfterWait => "The time still passes. The program then holds until the operator resumes it.",
        WaitPausePolicy.FreezeCountdown => "The clock stops while paused, so the wait takes longer than its set time.",
        WaitPausePolicy.Never => "The program goes on as soon as the wait ends.",
        _ => string.Empty,
    };

    public string? WaitSkip
    {
        get => SelectedWait is { } wait ? WaitSkipOptions[(int)wait.Skip] : null;
        set
        {
            if (IndexOf(WaitSkipOptions, value) is { } index)
                UpdateSelectedWait(wait => wait with { Skip = (WaitSkipPolicy)index });
        }
    }

    public string? WaitPause
    {
        get => SelectedWait is { } wait ? WaitPauseOptions[(int)wait.Pause] : null;
        set
        {
            if (IndexOf(WaitPauseOptions, value) is { } index)
                UpdateSelectedWait(wait => wait with { Pause = (WaitPausePolicy)index });
        }
    }

    private void UpdateSelectedWait(Func<TimedWaitDraft, TimedWaitDraft> mutate, AuthoringDocumentState? state = null)
    {
        if (SelectedProgram is not { } program || SelectedSequence is not { } row || SelectedWait is not { } current) return;
        var next = mutate(current);
        if (next == current && state is null) return;
        var updated = row.Section == SequenceSection.Setup
            ? program with { Setup = [.. program.Setup.Select(action => action is TimedWaitSetup wait && action.NodeId == row.NodeId ? wait with { Wait = next } : action)] }
            : program with
            {
                Measure = AuthoringSequence.MutateMeasure(program.Measure, row.IndexPath,
                    node => node is WaitNode wait ? wait with { Wait = next } : node)
            };
        ReplaceSelected(updated with { AuthoringState = state ?? program.AuthoringState }, rebuildLists: false);
    }

    private void RaiseWaitProperties()
    {
        OnPropertyChanged(nameof(HasWaitEditor));
        OnPropertyChanged(nameof(WaitMessage));
        OnPropertyChanged(nameof(WaitDurationSeconds));
        OnPropertyChanged(nameof(WaitDurationError));
        OnPropertyChanged(nameof(WaitSkip));
        OnPropertyChanged(nameof(WaitSkipHelp));
        OnPropertyChanged(nameof(WaitPauseHelp));
        OnPropertyChanged(nameof(WaitPause));
    }

    private static int? IndexOf(IReadOnlyList<string> options, string? value)
    {
        for (var index = 0; index < options.Count; index++)
            if (options[index] == value) return index;
        return null;
    }

    private static string[] Labels<T>() where T : struct, Enum
        => [.. Enum.GetNames<T>().Select(name => typeof(T).GetField(name)!.GetCustomAttribute<DisplayAttribute>()!.Name)];
}
