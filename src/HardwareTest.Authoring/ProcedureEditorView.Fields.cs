using Avalonia.Automation;
using Avalonia.Controls;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Authoring;

public partial class ProcedureEditorView
{
    private void AddField(ProcedureEditorField field, Panel fields, Dictionary<string, Func<string>> inputs)
    {
        var label = new TextBlock { Text = field.Definition.Label, FontWeight = Avalonia.Media.FontWeight.SemiBold };
        var row = new StackPanel { Spacing = 4 };
        row.Children.Add(label);
        var editable = _editable && !field.ReadOnly;
        if (field.Definition.Kind == ProcedureFieldKind.Boolean)
        {
            var flag = new CheckBox { Content = field.Definition.Label, IsChecked = bool.TryParse(field.Value, out var value) && value, IsEnabled = editable };
            row.Children.Clear();
            row.Children.Add(flag);
            inputs[field.Definition.Key] = () => flag.IsChecked == true ? "true" : "false";
        }
        else if (field.Definition.Kind == ProcedureFieldKind.Instrument || (field.Definition.ReferenceTable is not null && field.Definition.Kind == ProcedureFieldKind.Text))
        {
            var select = CreatePicker(field, editable);
            AutomationProperties.SetName(select, field.Definition.Label);
            row.Children.Add(select);
            inputs[field.Definition.Key] = () => (select.SelectedItem as FieldChoice)?.Value ?? field.Value;
            if (field.Definition.Kind == ProcedureFieldKind.Instrument && ReferenceEquals(fields, ItemFields))
            {
                select.SelectionChanged += (_, _) => Attempt(() =>
                {
                    if (_item is not { } item || select.SelectedItem is null) return;
                    CommitFields();
                    Present(item);
                });
            }
        }
        else if (field.Definition.Kind == ProcedureFieldKind.TextList && field.Definition.ReferenceTable is not null && field.Choices.Count > 0)
        {
            if (field.Definition.ReferenceTable == "sections")
            {
                var current = field.Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                var checks = field.Choices.Concat(current).Distinct(StringComparer.Ordinal).Select(value => (value,
                    check: new CheckBox { Content = _session.ChoiceLabel(field, value), IsChecked = current.Contains(value), IsEnabled = editable })).ToArray();
                foreach (var (_, check) in checks) row.Children.Add(check);
                inputs[field.Definition.Key] = () => string.Join(", ", checks.Where(entry => entry.check.IsChecked == true).Select(entry => entry.value));
            }
            else
            {
                AddText(); // Route order determines the measurement input order.
            }
        }
        else
        {
            AddText();
        }

        fields.Children.Add(row);
        return;

        void AddText()
        {
            var box = new TextBox { Text = field.Value, IsReadOnly = !editable, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
            AutomationProperties.SetName(box, field.Definition.Label);
            row.Children.Add(box);
            if (field.Definition.Kind is ProcedureFieldKind.TextList or ProcedureFieldKind.NumberList)
                row.Children.Add(new TextBlock { Text = field.Choices.Count == 0 ? "Separate values with commas." : ReferenceListHint(field.Choices), TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            inputs[field.Definition.Key] = () => box.Text ?? "";
        }
    }

    private ComboBox CreatePicker(ProcedureEditorField field, bool editable, bool allowClear = false)
    {
        var values = field.Choices.Append(field.Value);
        if (allowClear && field.Definition.Kind == ProcedureFieldKind.Text) values = values.Append("");
        var distinct = values.Distinct(StringComparer.Ordinal).ToArray();
        var clearLabel = allowClear ? "(Clear — none)" : "(Unset)";
        while (distinct.Contains(clearLabel, StringComparer.Ordinal))
            clearLabel = $"({clearLabel.Trim('(', ')')} · empty)";
        var options = distinct.Select(value => new FieldChoice(value,
            field.Definition.Kind == ProcedureFieldKind.Instrument ? _session.ChoiceLabel(field, value)
                : value.Length == 0 ? clearLabel
                : FormatPickerChoice(value))).ToArray();
        return new ComboBox
        {
            ItemsSource = options,
            SelectedItem = options.First(option => option.Value == field.Value),
            IsEnabled = editable,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
        };

        static string FormatPickerChoice(string value)
        {
            return value.Length != value.Trim().Length || value.Contains('\'', StringComparison.Ordinal)
                ? $"'{value.Replace("'", "''", StringComparison.Ordinal)}'"
                : value;
        }
    }

    private sealed record FieldChoice(string Value, string Label) { public override string ToString() => Label; }
}
