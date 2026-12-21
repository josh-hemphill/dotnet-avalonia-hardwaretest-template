using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Authoring;

public partial class ProcedureEditorView
{
    private sealed record TableRow(ProcedureEditorItem Item, int Index)
    {
        public override string ToString() => $"Row {Index + 1}, {Item.Name}";
    }

    private readonly Dictionary<(string RowId, string Key), string> _tableEdits = [];
    private IReadOnlyList<ProcedureEditorField> _columns = [];
    private int _firstColumn;

    private void OnTableRowsResized(object? sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Height >= e.PreviousSize.Height || !TableRows.IsEffectivelyVisible) return;
        if (!TableRows.IsKeyboardFocusWithin && !ReviewDraft.IsFocused) return;
        var index = TableRows.SelectedIndex;
        if (index < 0 || TableRows.ContainerFromIndex(index) is not { } row) return;
        if (row.TranslatePoint(default, TableRows) is not { } position) return;

        // A review can shrink the viewport. Reveal only a row displaced by the resize.
        var bottom = position.Y + row.Bounds.Height;
        if (position.Y >= 0 && bottom <= e.PreviousSize.Height && bottom > e.NewSize.Height)
            TableRows.ScrollIntoView(index);
    }

    private void UpdateTableVisibility()
    {
        TablePanel.IsVisible = _item is { IsTable: true } && !StructureForm.IsVisible;
        DetailsScroll.IsVisible = !TablePanel.IsVisible;
    }

    private void OnTableScrollResized(object? sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width >= e.PreviousSize.Width || !TableRows.IsKeyboardFocusWithin) return;
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not Control cell
            || cell.TranslatePoint(default, TableScroll) is not { } position)
        {
            return;
        }

        // Reveal a cell displaced by narrowing the pane, preserving deliberate scrolling elsewhere.
        var right = position.X + cell.Bounds.Width;
        if (position.X >= 0 && right <= e.PreviousSize.Width && right > e.NewSize.Width)
            cell.BringIntoView();
    }

    private void PresentTable(ProcedureEditorItem? table)
    {
        TableRows.ItemsSource = null;
        TableRows.ItemTemplate = null;
        TableHeader.Children.Clear();
        _tableEdits.Clear();
        _columns = [];
        if (table is not { IsTable: true }) return;

        _columns = _session.TableFields(table);
        _firstColumn = _editable ? _columns.TakeWhile(field => field.ReadOnly).Count() : 0;
        if (_firstColumn == _columns.Count) _firstColumn = 0;
        foreach (var field in _columns)
        {
            var title = field.Definition.Label;
            if (field.ReadOnly && !title.EndsWith("ID", StringComparison.OrdinalIgnoreCase)) title += " · ID";
            var label = new TextBlock
            {
                Text = title,
                Width = WidthOf(field),
                FontWeight = FontWeight.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            ToolTip.SetTip(label, title + (field.ReadOnly ? " (read-only)" : $" ({field.Definition.Kind})"));
            TableHeader.Children.Add(label);
        }
        var rows = _session.TableRows(table).Select((item, i) => new TableRow(item, i)).ToArray();
        TableSummary.Text = rows.Length == 0 ? table.Detail : table.Detail + (_editable
            ? "  ·  Tab across  ·  Enter down  ·  ID columns are read-only" : "  ·  Read-only");
        TableScroll.Offset = default;
        TableScroll.IsVisible = rows.Length > 0;
        AutomationProperties.SetName(TableRows, $"{table.Name} · {table.Detail}");
        TableRows.ItemTemplate = new FuncDataTemplate<TableRow>((row, _) => row is null ? null : BuildTableRow(table, row));
        TableRows.ItemsSource = rows;
    }

    private static double WidthOf(ProcedureEditorField field)
    {
        var minimum = field.ReadOnly ? 144 : field.Definition.Kind switch
        {
            ProcedureFieldKind.Integer or ProcedureFieldKind.Number or ProcedureFieldKind.Boolean => 96,
            ProcedureFieldKind.NumberList or ProcedureFieldKind.TextList => 216,
            _ => 140
        };
        return Math.Clamp((field.Definition.Label.Length * 8) + 24, minimum, 260);
    }

    private StackPanel BuildTableRow(ProcedureEditorItem table, TableRow row)
    {
        var cells = new StackPanel { Orientation = Orientation.Horizontal, Spacing = TableHeader.Spacing };
        AutomationProperties.SetName(cells, row.ToString());
        var fields = _session.TableFields(table, row.Item);
        for (var i = 0; i < fields.Count; i++)
        {
            var column = i;
            var field = fields[i];
            var key = (row.Item.Id, field.Definition.Key);
            var value = _tableEdits.GetValueOrDefault(key, field.Value);
            var cell = CreateCell(field with { Value = value }, Change);
            cell.Width = WidthOf(field);
            cell.VerticalAlignment = VerticalAlignment.Center;
            cell.IsTabStop = i >= _firstColumn;
            var name = $"{field.Definition.Label}, row {row.Index + 1}, {row.Item.Name}";
            AutomationProperties.SetName(cell, field.ReadOnly ? name + ", read-only ID" : name);
            cell.GotFocus += (_, _) => TableRows.SelectedIndex = row.Index;
            cell.AddHandler(KeyDownEvent, (_, e) => OnCellKeyDown(e, cell, row.Index, column), RoutingStrategies.Tunnel);
            cells.Children.Add(cell);

            void Change(string next)
            {
                if (!ReferenceEquals(TableRows.Items.ElementAtOrDefault(row.Index), row) || !_editable || field.ReadOnly) return;
                // Review can commit without replacing the realized editors.
                var current = _session.Fields(row.Item).First(input => input.Definition.Key == field.Definition.Key);
                if (next == current.Value) _ = _tableEdits.Remove(key);
                else _tableEdits[key] = next;
            }
        }
        return cells;
    }

    private Control CreateCell(ProcedureEditorField field, Action<string> change)
    {
        var definition = field.Definition;
        if (!_editable || field.ReadOnly)
        {
            var text = new SelectableTextBlock
            {
                Text = field.Value,
                Focusable = true,
                Padding = new Thickness(6, 7),
                FontWeight = field.ReadOnly ? FontWeight.SemiBold : FontWeight.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            ToolTip.SetTip(text, field.Value);
            return text;
        }
        if (definition.Kind == ProcedureFieldKind.Boolean)
        {
            var check = new CheckBox { IsChecked = bool.TryParse(field.Value, out var value) && value };
            check.IsCheckedChanged += (_, _) => change(check.IsChecked == true ? "true" : "false");
            return check;
        }
        if (definition.Kind == ProcedureFieldKind.Instrument
            || (definition.Kind == ProcedureFieldKind.Text && definition.ReferenceTable is not null))
        {
            var picker = CreatePicker(field, true, allowClear: definition.Optional);
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedItem is FieldChoice choice) change(choice.Value);
            };
            return picker;
        }

        var box = new TextBox
        {
            Template = (IControlTemplate)Resources["ProcedureCellTemplate"]!,
            Text = field.Value,
            MinHeight = 34,
            MaxLines = 1,
            Padding = new Thickness(7, 4),
            VerticalContentAlignment = VerticalAlignment.Center,
            TextAlignment = definition.Kind is ProcedureFieldKind.Number or ProcedureFieldKind.Integer ? TextAlignment.Right : TextAlignment.Left,
            // Keep the whole clipboard payload for validation instead of silently taking the first line.
            AcceptsReturn = true
        };
        var hint = definition.Kind switch
        {
            ProcedureFieldKind.Number => "Finite number, using a decimal point",
            ProcedureFieldKind.Integer => "Whole number",
            ProcedureFieldKind.NumberList => "Numbers separated by commas",
            ProcedureFieldKind.TextList when field.Choices.Count > 0 => ReferenceListHint(field.Choices),
            ProcedureFieldKind.TextList => "Values separated by commas",
            _ => definition.Label
        };
        AutomationProperties.SetHelpText(box, hint);
        ToolTip.SetTip(box, hint);
        box.TextChanging += (_, _) => change(box.Text ?? "");
        return box;
    }

    private static string ReferenceListHint(IReadOnlyList<string> choices)
    {
        const int MaxShown = 20;
        var shown = string.Join(", ", choices.Take(MaxShown).Select(FormatChoiceHint));
        var extra = choices.Count - MaxShown;
        return extra > 0
            ? $"IDs in order, separated by commas. Available ({choices.Count}): {shown}, +{extra} more"
            : "IDs in order, separated by commas. Available: " + shown;

        static string FormatChoiceHint(string choice)
        {
            return choice.Length == 0 || choice.Contains(',', StringComparison.Ordinal)
                || choice.Length != choice.Trim().Length || choice.Contains('\'', StringComparison.Ordinal)
                ? $"'{choice.Replace("'", "''", StringComparison.Ordinal)}'"
                : choice;
        }
    }

    private void CommitTable()
    {
        if (!_editable || _tableEdits.Count == 0 || _item is not { IsTable: true } table) return;
        try
        {
            _session.SetTableFields(table, _tableEdits);
            _tableEdits.Clear();
        }
        catch (ProcedureCellException error)
        {
            var row = TableRows.Items.Cast<TableRow>().First(item => item.Item.Id == error.RowId);
            FocusCell(row.Index, _columns.TakeWhile(field => field.Definition.Key != error.Key).Count());
            throw;
        }
    }

    private void OnCellKeyDown(KeyEventArgs e, Control cell, int row, int column)
    {
        if (cell is ComboBox { IsDropDownOpen: true }) return;
        var delta = e.KeyModifiers == KeyModifiers.Shift ? -1 : 1;
        if (e.KeyModifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control) && e.Key is Key.Home or Key.End)
        {
            row = e.Key == Key.Home ? 0 : TableRows.ItemCount - 1;
        }
        else if (e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift && e.Key == Key.Tab)
        {
            if (delta > 0 && column < _firstColumn)
            {
                column = _firstColumn;
            }
            else
            {
                column += delta;
            }
            if (column == _columns.Count) { column = _firstColumn; row++; }
            if (column < _firstColumn) { column = _columns.Count - 1; row--; }
            if (row < 0 || row >= TableRows.ItemCount) return;
        }
        else if (e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift && e.Key == Key.Enter)
        {
            row += delta;
        }
        else if (cell is not ComboBox && e.KeyModifiers == KeyModifiers.None && e.Key is Key.Up or Key.Down)
        {
            row += e.Key == Key.Down ? 1 : -1;
        }
        else
        {
            return;
        }

        e.Handled = true;
        if (row >= 0 && row < TableRows.ItemCount) FocusCell(row, column);
    }

    private void FocusCell(int row, int column)
    {
        var target = TableRows.Items[row];
        TableRows.ScrollIntoView(row);
        Dispatcher.UIThread.Post(() =>
        {
            if (!TableRows.IsEffectivelyVisible || !ReferenceEquals(TableRows.Items.ElementAtOrDefault(row), target)) return;
            var cells = TableRows.ContainerFromIndex(row)?.GetVisualDescendants().OfType<StackPanel>()
                .FirstOrDefault(panel => ReferenceEquals(panel.DataContext, target) && panel.Orientation == Orientation.Horizontal);
            if (cells?.Children.ElementAtOrDefault(column) is not { } cell) return;
            cell.BringIntoView();
            _ = cell.Focus(NavigationMethod.Tab);
            if (cell is TextBox box) box.SelectAll();
        }, DispatcherPriority.Loaded);
    }
}
