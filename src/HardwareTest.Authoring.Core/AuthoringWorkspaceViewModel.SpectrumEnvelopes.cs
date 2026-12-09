using HardwareTest.Core.Spectra;
using HardwareTest.OpenTap.Host;

namespace HardwareTest.Authoring;

public sealed partial class AuthoringWorkspaceViewModel
{
    private (Guid Session, string? PlanId) _spectrumScope;
    private SpectrumEnvelope[] _spectrumEnvelopes = [];

    public IReadOnlyList<SpectrumEnvelope> SpectrumEnvelopes => _spectrumEnvelopes;

    public SpectrumEnvelope? SelectedSpectrumEnvelope
    {
        get;
        set
        {
            if (SetField(ref field, value)) OnPropertyChanged(nameof(HasSelectedSpectrumEnvelope));
        }
    }

    public bool HasSelectedSpectrumEnvelope => SelectedSpectrumEnvelope is not null;

    public SpectrumEnvelopeDraft? SpectrumDraft
    {
        get;
        private set
        {
            if (SetField(ref field, value)) OnPropertyChanged(nameof(HasSpectrumDraft));
        }
    }

    public bool HasSpectrumDraft => SpectrumDraft is not null;
    public string SpectrumEnvelopeFeedback { get; private set => SetField(ref field, value); } = string.Empty;

    public void BeginSpectrumEnvelope(bool create)
    {
        var selected = create ? null : SelectedSpectrumEnvelope;
        if (create ? !CanEditProgramSettings : selected is null) return;

        SpectrumEnvelopeFeedback = string.Empty;
        SpectrumDraft = new(selected, CanEditProgramSettings);
    }

    public void CancelSpectrumEnvelope()
    {
        SpectrumDraft = null;
        SpectrumEnvelopeFeedback = string.Empty;
    }

    public void PreviewSpectrumFrequency()
    {
        if (SpectrumDraft is not { IsReadOnly: false } draft) return;

        try
        {
            SpectrumEnvelopeFeedback = draft.PreviewFrequency(DateTimeOffset.UtcNow);
        }
        catch (Exception error) when (error is AuthoringWorkspaceException or InvalidDataException or FormatException or OverflowException)
        {
            SpectrumEnvelopeFeedback = error.Message;
        }
    }

    public void ApplySpectrumEnvelope()
    {
        if (!CanEditProgramSettings || SpectrumDraft is not { } draft) return;
        try
        {
            var envelope = draft.ToEnvelope(DateTimeOffset.UtcNow);
            SpectrumEnvelope[] entries = draft.IsIdReadOnly
                ? [.. _spectrumEnvelopes.Select(entry => entry.Id == envelope.Id ? envelope : entry)]
                : [.. _spectrumEnvelopes, envelope];
            if (ProgramSidecar.SpectrumDeclarationError(entries, SelectedProgram?.Sidecar.SessionFields) is { } error)
            {
                SpectrumEnvelopeFeedback = error;
                return;
            }

            SetSidecar(sidecar => sidecar.SpectrumEnvelopes = entries);
            SelectedSpectrumEnvelope = _spectrumEnvelopes.FirstOrDefault(entry => entry.Id == envelope.Id);
            SpectrumEnvelopeFeedback = $"Applied {envelope.Id} revision {envelope.Revision}. Save all to persist the program changes.";
        }
        catch (AuthoringWorkspaceException error)
        {
            SpectrumEnvelopeFeedback = error.Message;
        }
    }

    public void RemoveSpectrumEnvelope(SpectrumEnvelope envelope)
    {
        if (!CanEditProgramSettings || !ReferenceEquals(SelectedSpectrumEnvelope, envelope)) return;

        SetSidecar(sidecar => sidecar.SpectrumEnvelopes = [.. _spectrumEnvelopes.Where(entry => entry.Id != envelope.Id)]);
        SpectrumEnvelopeFeedback = $"Removed {envelope.Id}. Save all to persist the program changes.";
    }

    private void RefreshSpectrumEnvelopes()
    {
        var scope = (WorkspaceSessionId, SelectedProgram?.PlanId);
        var entries = SelectedProgram?.Sidecar.SpectrumEnvelopes?.Where(entry => entry is not null).ToArray() ?? [];
        if (_spectrumScope == scope && _spectrumEnvelopes.Length == entries.Length
            && _spectrumEnvelopes.Zip(entries).All(pair => EquivalentEnvelope(pair.First, pair.Second)))
        {
            return;
        }

        var selectedId = _spectrumScope == scope ? SelectedSpectrumEnvelope?.Id : null;
        _spectrumScope = scope;
        _spectrumEnvelopes = entries;
        CancelSpectrumEnvelope();
        OnPropertyChanged(nameof(SpectrumEnvelopes));
        SelectedSpectrumEnvelope = entries.FirstOrDefault(entry => entry.Id == selectedId) ?? entries.FirstOrDefault();
    }

    private static bool EquivalentEnvelope(SpectrumEnvelope first, SpectrumEnvelope second)
        => ReferenceEquals(first, second)
            || ((first == second with { Knots = first.Knots, Bands = first.Bands })
                && (first.Knots ?? []).SequenceEqual(second.Knots ?? [])
                && (first.Bands ?? []).SequenceEqual(second.Bands ?? []));
}
