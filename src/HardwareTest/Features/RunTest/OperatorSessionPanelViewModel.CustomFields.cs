using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using HardwareTest.OpenTap.Host;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Features.RunTest;

public partial class OperatorSessionPanelViewModel
{
    internal const string CustomFieldPrefix = "custom:";
    private string? _fieldProgram;
    private string? _fieldProgramPath;
    private IReadOnlyList<ProgramSessionField> _fieldDefinitions = [];

    public ObservableCollection<InteractionFieldViewModel> CustomSessionFields { get; } = [];

    private void RefreshCustomSessionFields(ProgramRequirements requirements)
    {
        var program = _getSelectedProgram();
        if (string.Equals(_fieldProgram, program?.Id, StringComparison.OrdinalIgnoreCase)
            && _fieldProgramPath == program?.Path
            && _fieldDefinitions.SequenceEqual(requirements.SessionFields))
        {
            return;
        }

        _fieldProgram = program?.Id;
        _fieldProgramPath = program?.Path;
        _fieldDefinitions = [.. requirements.SessionFields];
        CustomSessionFields.Clear();
        if (ProgramSessionField.DeclarationError(_fieldDefinitions) is not null) return;
        foreach (var field in _fieldDefinitions)
        {
            CustomSessionFields.Add(new(new OperatorInteractionField
            {
                Id = field.Id,
                Label = field.Label,
                Required = field.Required,
                Kind = field.IsNumeric() ? OperatorInteractionFieldKind.Number : OperatorInteractionFieldKind.String,
                Choices = field.Kind == ProgramSessionField.Boolean ? ["true", "false"] : field.Choices ?? [],
                ValidationHint = field.InputHint(),
            }));
        }
    }

    private IReadOnlyDictionary<string, string> ReadCustomSessionFields()
        => CustomSessionFields.ToDictionary(field => field.Id, field => field.ToResponseValue(), StringComparer.OrdinalIgnoreCase);

    private void ShowCustomSessionFieldError(string id, string error)
    {
        var field = CustomSessionFields.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
        if (field is null) return;
        field.ValidationError = error;
        RequestFocusSessionField?.Invoke(CustomFieldPrefix + field.Id);
    }
}
