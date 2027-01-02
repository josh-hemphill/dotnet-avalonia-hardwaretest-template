using System.Globalization;
using System.Text.Json;
using HardwareTest.OpenTap.Host;

namespace HardwareTest.Authoring;

public sealed class SessionFieldDraft(ProgramSessionField? source)
{
    public IReadOnlyList<string> Kinds { get; } =
        [ProgramSessionField.Text, ProgramSessionField.Number, ProgramSessionField.Integer, ProgramSessionField.Boolean];

    public bool IsExisting => source is not null;
    public string Id { get; set; } = source?.Id ?? string.Empty;
    public string Label { get; set; } = source?.Label ?? string.Empty;
    public string Kind { get; set; } = source?.Kind ?? ProgramSessionField.Text;
    public bool Required { get; set; } = source?.Required ?? false;
    public string Minimum { get; set; } = source?.Minimum?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
    public string Maximum { get; set; } = source?.Maximum?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
    public string Unit { get; set; } = source?.Unit ?? string.Empty;
    public string Hint { get; set; } = source?.Hint ?? string.Empty;
    public string Pattern { get; set; } = source?.Pattern ?? string.Empty;
    public string Choices { get; set; } = string.Join(Environment.NewLine, source?.Choices ?? []);
    public string Example { get; set; } = string.Empty;

    internal ProgramSessionField Build() => new(source?.Id ?? Id.Trim(), Label.Trim(), Kind, Required)
    {
        Minimum = Bound(Minimum),
        Maximum = Bound(Maximum),
        Unit = string.IsNullOrWhiteSpace(Unit) ? null : Unit.Trim(),
        Hint = string.IsNullOrWhiteSpace(Hint) ? null : Hint.Trim(),
        Pattern = string.IsNullOrEmpty(Pattern) ? null : Pattern,
        Choices = string.IsNullOrWhiteSpace(Choices) ? null
            : Choices.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n', StringSplitOptions.TrimEntries),
    };

    private static decimal? Bound(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (ProgramSessionField.TryParseBound(text, out var number)) return number;
        throw new AuthoringWorkspaceException("Enter a numeric limit using a decimal point or leave it blank.");
    }
}

public sealed partial class AuthoringWorkspaceViewModel
{
    private (Guid Session, string? PlanId) _sessionFieldScope;
    private ProgramSessionField[] _sessionFields = [];
    public IReadOnlyList<ProgramSessionField> SessionFields => _sessionFields;

    public ProgramSessionField? SelectedSessionField
    {
        get;
        set
        {
            if (SetField(ref field, value)) OnPropertyChanged(nameof(HasSelectedSessionField));
        }
    }

    public bool HasSelectedSessionField => SelectedSessionField is not null;
    public SessionFieldDraft? SessionDraft
    {
        get;
        private set
        {
            if (SetField(ref field, value)) OnPropertyChanged(nameof(HasSessionDraft));
        }
    }

    public bool HasSessionDraft => SessionDraft is not null;
    public string SessionFieldFeedback { get; private set => SetField(ref field, value); } = string.Empty;

    public void BeginSessionField(bool create)
    {
        if (!CanEditProgramSettings || (!create && !HasSelectedSessionField)) return;
        SessionDraft = new(create ? null : SelectedSessionField);
        SessionFieldFeedback = string.Empty;
    }

    public void CancelSessionField()
    {
        SessionDraft = null;
        SessionFieldFeedback = string.Empty;
    }

    public void ApplySessionField(bool preview = false)
    {
        if (!CanEditProgramSettings || SessionDraft is not { } draft) return;
        try
        {
            var field = draft.Build();
            ProgramSessionField[] entries = draft.IsExisting
                ? [.. _sessionFields.Select(item => item.Id == field.Id ? field : item)]
                : [.. _sessionFields, field];
            if (!CheckSessionFields(entries)) return;
            if (preview)
            {
                SessionFieldFeedback = !field.TryParse(draft.Example, out var value, out var error)
                    ? error!
                    : value.ValueKind == JsonValueKind.Undefined
                        ? "Blank optional value will be omitted."
                        : $"Confirmed JSON value is {value.GetRawText()}.";
                return;
            }
            SetSidecar(sidecar => sidecar.SessionFields = entries);
            CancelSessionField();
            SelectedSessionField = _sessionFields.FirstOrDefault(item => item.Id == field.Id);
            SessionFieldFeedback = $"Applied {field.Id}. Save all to persist the program changes.";
        }
        catch (AuthoringWorkspaceException error)
        {
            SessionFieldFeedback = error.Message;
        }
    }

    public void RemoveSessionField(ProgramSessionField field)
    {
        if (!CanEditProgramSettings || HasSessionDraft || !ReferenceEquals(SelectedSessionField, field)) return;
        var entries = _sessionFields.Where(item => item.Id != field.Id).ToArray();
        if (!CheckSessionFields(entries)) return;
        SetSidecar(sidecar => sidecar.SessionFields = entries);
        SessionFieldFeedback = $"Removed {field.Id}. Save all to persist the program changes.";
    }

    private bool CheckSessionFields(ProgramSessionField[] entries)
    {
        var sidecar = SelectedProgram!.Sidecar;
        if ((ProgramSessionField.DeclarationError(entries)
            ?? ProgramSidecar.SpectrumDeclarationError(sidecar.SpectrumEnvelopes, entries)) is { } error)
        {
            SessionFieldFeedback = error;
            return false;
        }
        foreach (var previous in _sessionFields.Where(field => field.Required))
        {
            if (RequiredFieldIds.Contains(sidecar.RequiredFields ?? [], previous.Id)
                && !entries.Any(item => item.Id == previous.Id && item.Required))
            {
                SessionFieldFeedback = $"Remove {previous.Id} from requiredFields before making it optional or deleting it.";
                return false;
            }
        }
        return true;
    }

    private void RefreshSessionFields()
    {
        var scope = (WorkspaceSessionId, SelectedProgram?.PlanId);
        var entries = SelectedProgram?.Sidecar.SessionFields ?? [];
        if (scope == _sessionFieldScope && _sessionFields.SequenceEqual(entries)) return;

        var selectedId = scope == _sessionFieldScope ? SelectedSessionField?.Id : null;
        _sessionFieldScope = scope;
        _sessionFields = [.. entries];
        CancelSessionField();
        OnPropertyChanged(nameof(SessionFields));
        SelectedSessionField = entries.FirstOrDefault(item => item.Id == selectedId) ?? entries.FirstOrDefault();
    }
}
