using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Authoring;

public partial class ProcedureEditorView
{
    private static Dictionary<string, string> ReadFields(Dictionary<string, Func<string>> fields)
        => fields.ToDictionary(pair => pair.Key, pair => pair.Value(), StringComparer.Ordinal);

    private ProcedureEditorItem? FindAddTarget(ProcedureEditorItem? item)
    {
        if (item is null || !_editable) return null;
        if (item.IsStep)
            return Parents(item).Prepend(item).FirstOrDefault(parent => _session.AddableChildren(parent).Count > 0);
        return Parents(item).Prepend(item).FirstOrDefault(parent => parent.IsTable);
    }

    private bool CanMove(ProcedureEditorItem? item, int offset) => item is not null && _editable
        && (item.IsStep ? _session.CanMove(item, offset) : _session.CanMoveData(item, offset));

    private void OnMoveUp(object? sender, RoutedEventArgs e) => Move(-1);
    private void OnMoveDown(object? sender, RoutedEventArgs e) => Move(1);

    private void Move(int offset) => Attempt(() =>
    {
        CommitFields();
        if (ResumePendingRow()) return;
        if (_item is not { } item) return;
        if (item.IsStep) _session.Move(item, offset);
        else _session.MoveData(item, offset);
        ShowChangedItem(item.Id, $"Moved {item.Name} {(offset < 0 ? "up" : "down")}.");
        var action = offset < 0 ? MoveEarlier : MoveLater;
        if (action.IsEnabled) _ = action.Focus();
        else FocusItems();
    });

    private void OnBeginAdd(object? sender, RoutedEventArgs e) => Attempt(() =>
    {
        CommitFields();
        if (ResumePendingRow()) return;
        if (FindAddTarget(_item) is not { } parent) return;
        OpenStructureForm($"Add to {parent.Name}", parent.IsStep ? "Add step" : "Add row", () =>
        {
            var id = parent.IsStep
                ? _session.AddChild(parent, ((StepChoice)StructureChoice.SelectedItem!).Schema)
                : _session.AddData(parent, ReadFields(_newFields));
            ShowChangedItem(id, $"Added to {parent.Name}.", revealBranch: true);
            FocusItems();
        });
        if (parent.IsStep)
        {
            SetChoices(_session.AddableChildren(parent).Select(schema => new StepChoice(schema)).ToArray(), "Step type to add");
            return;
        }
        foreach (var field in _session.NewDataFields(parent)) AddField(field, StructureFields, _newFields);
        RememberRowForm(_item!);
        FocusFormField();
    });

    private void OnBeginMove(object? sender, RoutedEventArgs e) => Attempt(() =>
    {
        CommitFields();
        if (ResumePendingRow()) return;
        if (_item is not { } item) return;
        OpenStructureForm($"Move {item.Name} to another group", "Move step", () =>
        {
            if (StructureChoice.SelectedItem is not DestinationChoice target) return;
            _session.Reparent(item, target.Item);
            ShowChangedItem(item.Id, $"Moved {item.Name} to {target.Item.Name}.", revealBranch: true);
            FocusItems();
        });
        SetChoices(_session.StepDestinations(item).Select(group =>
        {
            var path = SelectionPath(group);
            return new DestinationChoice(group, path.Length == 0 ? group.Name : path + " / " + group.Name);
        }).ToArray(), "Destination group");
    });

    private void OnBeginDuplicate(object? sender, RoutedEventArgs e) => Attempt(() =>
    {
        CommitFields();
        if (ResumePendingRow()) return;
        if (_item is not { } item) return;
        var rowId = new TextBox { PlaceholderText = "New row ID" };
        AutomationProperties.SetName(rowId, "New row ID");
        OpenStructureForm($"Duplicate {item.Name}", "Duplicate row", () =>
        {
            var id = _session.DuplicateData(item, rowId.Text ?? "");
            ShowChangedItem(id, $"Duplicated {item.Name}.");
            FocusItems();
        });
        StructureFields.Children.Add(rowId);
        _newFields["id"] = () => rowId.Text ?? "";
        RememberRowForm(item);
        _ = rowId.Focus();
    });

    private void OnRemove(object? sender, RoutedEventArgs e) => Attempt(() =>
    {
        CommitFields();
        if (ResumePendingRow()) return;
        if (_item is not { } item) return;
        OpenStructureForm($"Remove {item.Name} and any items it contains?", item.IsStep ? "Remove step" : "Remove row", () =>
        {
            var id = item.IsStep ? _session.RemoveStep(item) : _session.RemoveData(item);
            ShowChangedItem(id, $"Removed {item.Name}.");
            FocusItems();
        });
        _ = CancelStructure.Focus();
    });

    private void OnConfirmStructure(object? sender, RoutedEventArgs e)
    {
        StructureError.IsVisible = false;
        if (Attempt(() => _confirmStructure?.Invoke()))
        {
            CloseStructureForm();
            return;
        }
        StructureError.Text = ProcedureStatus.Text;
        StructureError.IsVisible = true;
        DetailsScroll.Offset = default;
    }

    private void OnStructureChoiceChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (StructureChoice.IsVisible)
            ConfirmStructure.IsEnabled = StructureChoice.SelectedItem is not null;
    }

    private void OnCancelStructure(object? sender, RoutedEventArgs e)
    {
        CloseStructureForm();
        FocusItems();
    }

    private void OpenStructureForm(string title, string submitLabel, Action submit)
    {
        CloseStructureForm();
        DetailsScroll.Offset = default;
        _confirmStructure = submit;
        StructureHeading.Text = title;
        ConfirmStructure.Content = submitLabel;
        ConfirmStructure.IsEnabled = true;
        SelectedFields.IsVisible = false;
        StructureForm.IsVisible = true;
    }

    private void SetChoices(object[] choices, string name)
    {
        StructureChoice.IsVisible = true;
        AutomationProperties.SetName(StructureChoice, name);
        StructureChoice.PlaceholderText = "Choose " + name.ToLowerInvariant();
        StructureChoice.ItemsSource = choices;
        StructureChoice.SelectedIndex = choices.Length == 1 ? 0 : -1;
        ConfirmStructure.IsEnabled = StructureChoice.SelectedItem is not null;
        _ = StructureChoice.Focus();
    }

    private void FocusFormField()
    {
        var first = StructureFields.Children.FirstOrDefault();
        var input = first is Panel field ? field.Children.FirstOrDefault(control => control is TextBox or ComboBox or CheckBox) : first;
        _ = input?.Focus();
    }

    private void CloseStructureForm()
    {
        StructureForm.IsVisible = false;
        SelectedFields.IsVisible = true;
        ResumeRow.IsVisible = false;
        StructureError.IsVisible = false;
        StructureChoice.IsVisible = false;
        StructureChoice.ItemsSource = null;
        StructureFields.Children.Clear();
        _newFields.Clear();
        _rowFormDefaults = null;
        _rowFormAnchor = null;
        _confirmStructure = null;
    }

    private bool HasRowFormEdits => _rowFormDefaults is not null
        && _newFields.Any(pair => pair.Value() != _rowFormDefaults.GetValueOrDefault(pair.Key));

    private void RememberRowForm(ProcedureEditorItem item)
    {
        _rowFormAnchor = item.Id;
        _rowFormDefaults = ReadFields(_newFields);
    }

    private void RestoreStructureForm(ProcedureEditorItem? item)
    {
        if (!HasRowFormEdits)
        {
            CloseStructureForm();
            return;
        }
        StructureForm.IsVisible = item?.Id == _rowFormAnchor;
        SelectedFields.IsVisible = !StructureForm.IsVisible;
        ResumeRow.IsVisible = !StructureForm.IsVisible;
    }

    private void OnResumeRow(object? sender, RoutedEventArgs e) => Attempt(() =>
    {
        CommitFields();
        _ = ResumePendingRow();
    });

    private bool ResumePendingRow()
    {
        if (!HasRowFormEdits || _rowFormAnchor is not { } anchor) return false;
        if (!StructureForm.IsVisible) RevealItem(1, anchor);
        DetailsScroll.Offset = default;
        FocusFormField();
        return true;
    }

    private void RevealItem(int mode, string id)
    {
        var items = _session.Items(mode == 1, "").ToDictionary(item => item.Id, StringComparer.Ordinal);
        for (var current = items.GetValueOrDefault(id); current?.ParentId is { } parent; current = items.GetValueOrDefault(parent))
            _ = _collapsedBranches.Remove(parent);
        SwitchMode(mode, id);
    }

    private void ShowChangedItem(string id, string change, bool revealBranch = false)
    {
        _treeItems = _session.Items(_mode == 1, "").ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        if (_treeItems.TryGetValue(id, out var changed))
        {
            foreach (var parent in Parents(changed)) _ = _collapsedBranches.Remove(parent.Id);
        }
        var search = ProcedureSearch.Text;
        if (!string.IsNullOrWhiteSpace(search) && (revealBranch || !_session.Items(_mode == 1, search).Any(item => item.Id == id)))
        {
            _updating = true;
            ProcedureSearch.Clear();
            _updating = false;
        }
        Refresh(id);
        if (ProcedureEntries.SelectedItem is { } selected) ProcedureEntries.ScrollIntoView(selected);
        ShowStatus(change + " Pending until you apply to the draft.");
    }

    private void OnToggleBranch(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ProcedureTreeRow row }) ToggleBranch(row);
    }

    private void OnTreeKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right) || ProcedureEntries.SelectedItem is not ProcedureTreeRow row) return;
        e.Handled = true;
        if (row.CanExpand && row.Expanded == (e.Key == Key.Left))
        {
            ToggleBranch(row);
            return;
        }

        var targetId = e.Key == Key.Left ? row.Item.ParentId
            : _treeItems.Values.FirstOrDefault(item => item.ParentId == row.Item.Id)?.Id;
        if (ProcedureEntries.Items.OfType<ProcedureTreeRow>().FirstOrDefault(entry => entry.Item.Id == targetId) is { } target)
        {
            ProcedureEntries.SelectedItem = target;
            if (ReferenceEquals(ProcedureEntries.SelectedItem, target)) FocusItems();
        }
    }

    private void ToggleBranch(ProcedureTreeRow row) => Attempt(() =>
    {
        CommitFields();
        var selection = _item;
        if (!_collapsedBranches.Remove(row.Item.Id))
        {
            _ = _collapsedBranches.Add(row.Item.Id);
            if (selection is not null && Parents(selection).Any(parent => parent.Id == row.Item.Id)) selection = row.Item;
        }
        Refresh(selection?.Id);
        FocusItems();
    });

    private sealed record DestinationChoice(ProcedureEditorItem Item, string Label)
    {
        public override string ToString() => Label;
    }
}

public sealed record ProcedureTreeRow(ProcedureEditorItem Item, bool CanExpand, bool Expanded)
{
    public IEnumerable<int> Guides => Enumerable.Range(0, Item.Depth);
    public FontWeight Weight => Item.Depth == 0 ? FontWeight.Bold : CanExpand || Item.IsTable ? FontWeight.SemiBold : FontWeight.Normal;
    public string Disclosure => Expanded ? "▾" : "▸";
    public string DisclosureName => (Expanded ? "Collapse " : "Expand ") + Item.Name;
    public string KindLabel => Item.IsTable ? "Table" : Item.IsStep ? Item.Kind : Item.Depth == 0 ? "Data file" : "Row";
}
