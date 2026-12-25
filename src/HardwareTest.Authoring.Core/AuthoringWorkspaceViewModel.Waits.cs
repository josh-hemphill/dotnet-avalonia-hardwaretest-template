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
    public IReadOnlyList<string> WaitSkipOptions { get; } = Labels<WaitSkipPolicy>();
    public IReadOnlyList<string> WaitPauseOptions { get; } = Labels<WaitPausePolicy>();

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
            OnPropertyChanged(nameof(WaitDurationError));
        }
    }

    public string WaitDurationError
        => SelectedWait is { } wait && (!BasicExecutionLimits.IsValidWait(wait.DurationSeconds)
            || SelectedProgram!.AuthoringState.IncompleteNumericText.ContainsKey(
                AuthoringDocumentState.FieldKey(SelectedSequence!.NodeId!.Value, nameof(WaitDurationSeconds))))
            ? AuthoringWaits.DurationRequirement : string.Empty;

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
