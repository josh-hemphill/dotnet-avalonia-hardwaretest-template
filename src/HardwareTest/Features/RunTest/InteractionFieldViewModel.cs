using HardwareTest.OpenTap.Plugins.Basic;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace HardwareTest.Features.RunTest;

/// Editable field for operator interactions and plan/step parameters.
public partial class InteractionFieldViewModel : ReactiveObject
{
    public InteractionFieldViewModel(OperatorInteractionField field, bool isReadOnly = false)
    {
        Id = field.Id;
        Label = field.Label;
        Kind = field.Kind;
        Required = field.Required;
        ValidationHint = field.ValidationHint;
        IsReadOnly = isReadOnly;
        Value = field.DefaultValue ?? string.Empty;
        Choices = field.Choices;
        SelectedChoice = Choices.FirstOrDefault(choice => string.Equals(choice, field.DefaultValue, StringComparison.Ordinal));
        if (Choices.Count is 2 or 3)
        {
            var group = Guid.NewGuid().ToString("N");
            RadioChoices = [.. Choices.Select(choice => new InteractionChoiceViewModel(this, choice, group))];
        }
        if (field.Kind == OperatorInteractionFieldKind.Boolean
            && bool.TryParse(field.DefaultValue, out var b))
        {
            BoolValue = b;
        }
        PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(Value) or nameof(BoolValue) or nameof(SelectedChoice)) ValidationError = string.Empty;
            if (change.PropertyName == nameof(SelectedChoice))
                foreach (var option in RadioChoices) option.Refresh();
        };
    }

    public string Id { get; }
    public string Label { get; }
    public OperatorInteractionFieldKind Kind { get; }
    public bool Required { get; }
    public string? ValidationHint { get; }
    public bool IsReadOnly { get; }

    public bool IsBoolean => Kind == OperatorInteractionFieldKind.Boolean;
    public bool IsNumber => Kind == OperatorInteractionFieldKind.Number;
    public IReadOnlyList<string> Choices { get; }
    public bool IsChoice => Choices.Count > 0;
    public IReadOnlyList<InteractionChoiceViewModel> RadioChoices { get; } = [];
    public bool ShowRadioChoices => RadioChoices.Count > 0;
    public bool ShowChoiceSelector => IsChoice && !ShowRadioChoices;
    public bool IsTextOrNumber => !IsBoolean && !IsChoice;

    /// Label with a required marker so operators do not rely on asterisk-only placeholders.
    public string DisplayLabel => Required ? $"{Label} *" : Label;

    public string AutomationName => DisplayLabel;

    [Reactive] private string _value = string.Empty;
    [Reactive] private bool _boolValue;
    [Reactive] private string _validationError = string.Empty;
    [Reactive] private string? _selectedChoice;

    public string ToResponseValue()
    {
        if (Kind == OperatorInteractionFieldKind.Boolean)
        {
            return BoolValue ? "true" : "false";
        }

        return IsChoice ? SelectedChoice ?? string.Empty : Value.Trim();
    }
}

/// Each rendered field owns its radio group, including when two fields share the same choices.
public sealed class InteractionChoiceViewModel(InteractionFieldViewModel field, string choice, string group) : ReactiveObject
{
    public InteractionFieldViewModel Field { get; } = field;
    public string Choice { get; } = choice;
    public string Group { get; } = group;
    public string AutomationName => $"{Field.DisplayLabel} · {Choice}";
    public bool Selected
    {
        get => Field.SelectedChoice == Choice;
        set { if (value) Field.SelectedChoice = Choice; }
    }

    internal void Refresh() => this.RaisePropertyChanged(nameof(Selected));
}
