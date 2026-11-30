using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Authoring;

public partial class ProcedureEditorView : UserControl
{
    private readonly Action<ProgramDraft> _apply;
    private readonly Action _discard;
    private ProcedureEditorSession _session = null!;
    private RunDataset? _recording;
    private bool _editable;
    private readonly Dictionary<string, Func<string>> _fields = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedSteps = new(StringComparer.Ordinal);
    private readonly HashSet<string> _completedChoices = new(StringComparer.OrdinalIgnoreCase);
    private readonly string?[] _selections = new string?[2];
    private readonly string?[] _searches = new string?[2];
    private ProcedureEditorItem? _item;
    private int _mode;
    private bool _updating = true;

    internal ProcedureEditorView(Action<ProgramDraft> apply, Action discard)
    {
        _apply = apply;
        _discard = discard;
        InitializeComponent();
    }

    internal void LoadSession(ProcedureEditorSession session, RunDataset? recording, bool writable)
    {
        _updating = true;
        _session = session;
        _recording = recording;
        _editable = writable && session.CanEdit;
        ApplyProcedure.IsVisible = _editable;
        DiscardProcedure.IsVisible = _editable;
        DiscardProcedure.Content = "Discard edits";
        ReviewDraft.IsVisible = session.CanEdit;
        DataMode.IsVisible = session.CanEdit;
        ShowStatus(session.InspectionReason ?? (writable ? "Apply edits to the draft, then use Save all to write them to disk." : "This workspace is read-only."));
        SwitchMode(session.CanEdit ? _mode : 0);
    }

    private void Refresh(string? select = null)
    {
        _updating = true;
        var showData = _mode == 1;
        var search = ProcedureSearch.Text ?? "";
        var items = _session.Items(showData, search);
        if (!showData && string.IsNullOrWhiteSpace(search) && _collapsedSteps.Count > 0)
        {
            var visible = new List<ProcedureEditorItem>();
            int? collapsedDepth = null;
            foreach (var item in items)
            {
                if (collapsedDepth is { } depth && item.Depth > depth) continue;
                visible.Add(item);
                collapsedDepth = _collapsedSteps.Contains(item.Id) && item.Id != select ? item.Depth : null;
            }
            items = visible;
        }
        ProcedureEntries.ItemsSource = items;
        ProcedureEntries.SelectedItem = items.FirstOrDefault(item => item.Id == (select ?? _selections[_mode])) ?? items.FirstOrDefault();
        _updating = false;
        Present(ProcedureEntries.SelectedItem as ProcedureEditorItem);
    }

    private void CommitFields()
    {
        if (_editable && _item is not null && _fields.Count > 0)
            _session.SetFields(_item, _fields.ToDictionary(pair => pair.Key, pair => pair.Value(), StringComparer.Ordinal));
    }

    private void OnModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updating || !ReferenceEquals(e.Source, ProcedureMode) || ProcedureMode.SelectedIndex is not (0 or 1)) return;
        var next = ProcedureMode.SelectedIndex;
        if (Attempt(() => { CommitFields(); SwitchMode(next); })) return;
        _updating = true;
        ProcedureMode.SelectedIndex = _mode;
        _updating = false;
    }

    private void SwitchMode(int mode, string? target = null)
    {
        _searches[_mode] = ProcedureSearch.Text;
        _mode = mode;
        _updating = true;
        ProcedureMode.SelectedIndex = mode;
        var listName = mode == 0 ? "Procedure" : "Data tables";
        ProcedureSearch.PlaceholderText = mode == 0 ? "Search procedure" : "Search data tables";
        AutomationProperties.SetName(ProcedureEntries, listName + " items");
        ProcedureSearch.Text = target is null ? _searches[mode] : string.Empty;
        _updating = false;
        Refresh(target);
        if (ProcedureEntries.SelectedItem is { } selected) ProcedureEntries.ScrollIntoView(selected);
    }

    private void OnSearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_updating) _ = Attempt(() => { CommitFields(); Refresh(); });
    }

    private void OnEntryChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updating) return;
        var selected = ProcedureEntries.SelectedItem as ProcedureEditorItem;
        if (Attempt(() => { CommitFields(); Present(selected); })) return;
        _updating = true;
        ProcedureEntries.SelectedItem = _item;
        _updating = false;
    }

    private void Present(ProcedureEditorItem? item)
    {
        _item = item;
        if (item is not null) _selections[_mode] = item.Id;
        _fields.Clear();
        _completedChoices.Clear();
        ItemFields.Children.Clear();
        RelatedItems.Children.Clear();
        PromptPreview.IsVisible = false;
        RecordingRows.Text = null;
        ItemTitle.Text = item?.Name ?? "No matching items";
        ItemDetail.Text = item is null ? null : _session.Describe(item);
        var canMoveUp = item is not null && _editable && _session.CanMove(item, -1);
        var canMoveDown = item is not null && _editable && _session.CanMove(item, 1);
        MoveEarlier.IsVisible = canMoveUp;
        MoveLater.IsVisible = canMoveDown;
        PreviewOperator.IsVisible = item is { IsStep: true } && _session.CanPreview(item);
        ToggleChildren.IsVisible = item is { IsStep: true } && string.IsNullOrWhiteSpace(ProcedureSearch.Text) && _session.HasStepChildren(item);
        ToggleChildren.Content = item is not null && _collapsedSteps.Contains(item.Id) ? "Expand children" : "Collapse children";
        StepActions.IsVisible = canMoveUp || canMoveDown || PreviewOperator.IsVisible || ToggleChildren.IsVisible;
        var choices = item is null || !_editable ? [] : _session.AddableChildren(item).Select(schema => new StepChoice(schema)).ToArray();
        AddActions.IsVisible = choices.Length > 0;
        DuplicateActions.IsVisible = item is not null && _editable && _session.CanDuplicateData(item);
        RemoveItem.IsVisible = item is not null && _editable && (_session.CanRemoveStep(item) || _session.CanRemoveData(item));
        RemoveItem.Content = item?.IsStep == true ? "Remove step" : "Remove row";
        NewDataId.Clear();
        ChildType.ItemsSource = choices;
        ChildType.SelectedIndex = choices.Length > 0 ? 0 : -1;
        var related = item is null ? [] : _session.Related(item);
        RelatedHeading.IsVisible = related.Count > 0;
        if (item is null) return;
        foreach (var field in _session.Fields(item)) AddField(field);
        foreach (var target in related)
        {
            var button = new Button { Content = $"{target.Kind} · {target.Name}", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
            button.Click += (_, _) => Attempt(() =>
            {
                CommitFields();
                if (target.IsStep)
                {
                    foreach (var ancestor in _session.AncestorIds(target)) _ = _collapsedSteps.Remove(ancestor);
                }

                SwitchMode(target.IsStep ? 0 : 1, target.Id);
                FocusItems();
            });
            RelatedItems.Children.Add(button);
        }
        RecordingRows.Text = _session.RecordedResults(item, _recording);
    }

    private void OnToggleChildren(object? sender, RoutedEventArgs e) => Attempt(() =>
    {
        CommitFields();
        if (_item is not { } item) return;
        if (!_collapsedSteps.Remove(item.Id)) _ = _collapsedSteps.Add(item.Id);
        Refresh();
        _ = ToggleChildren.Focus();
    });

    private void OnMoveUp(object? sender, RoutedEventArgs e) => Move(-1);
    private void OnMoveDown(object? sender, RoutedEventArgs e) => Move(1);
    private void Move(int offset) => Attempt(() =>
    {
        CommitFields();
        if (_item is { } item) { _session.Move(item, offset); Refresh(item.Id); }
    });

    private void OnAddChild(object? sender, RoutedEventArgs e) => Attempt(() =>
    {
        CommitFields();
        if (_item is not { } item || ChildType.SelectedItem is not StepChoice choice) return;
        var id = _session.AddChild(item, choice.Schema);
        _ = _collapsedSteps.Remove(item.Id);
        _updating = true;
        ProcedureSearch.Clear();
        _updating = false;
        Refresh(id);
    });

    private void OnDuplicate(object? sender, RoutedEventArgs e) => Attempt(() =>
    {
        CommitFields();
        if (_item is not { } item) return;
        var id = _session.DuplicateData(item, NewDataId.Text ?? "");
        _updating = true;
        ProcedureSearch.Clear();
        _updating = false;
        Refresh(id);
    });

    private void OnRemove(object? sender, RoutedEventArgs e) => Attempt(() =>
    {
        CommitFields();
        if (_item is not { } item) return;
        if (!Equals(RemoveItem.Content, "Confirm removal"))
        {
            RemoveItem.Content = "Confirm removal";
            ProcedureStatus.Text = $"Remove {item.Name} and any items it contains?";
            return;
        }
        var id = item.IsStep ? _session.RemoveStep(item) : _session.RemoveData(item);
        Refresh(id);
    });

    private void OnReview(object? sender, RoutedEventArgs e) => Attempt(() =>
    {
        CommitFields();
        var pending = _session.ReviewChanges();
        var external = _session.ReviewExternalChanges();
        ProcedureStatus.Text = (pending.Count == 0 ? "No pending field changes." : string.Join("\n", pending))
            + (external.Count == 0 ? "" : "\nChanges on disk compared with this draft\n" + string.Join("\n", external));
    });

    private void OnApply(object? sender, RoutedEventArgs e) => Attempt(() =>
    {
        CommitFields();
        if (!_session.HasChanges)
        {
            ShowStatus("No pending procedure edits.");
            return;
        }
        _apply(_session.Complete());
    });

    internal bool HasLocalEdits => _editable && (_session.HasChanges || (_item is { } item
        && _session.Fields(item).Any(input => _fields.TryGetValue(input.Definition.Key, out var read) && read() != input.Value)));

    private void OnDiscard(object? sender, RoutedEventArgs e) => Attempt(() =>
    {
        if (HasLocalEdits && !Equals(DiscardProcedure.Content, "Confirm discard"))
        {
            DiscardProcedure.Content = "Confirm discard";
            ShowStatus("Discard the edits that have not been applied to the draft?");
            return;
        }
        _discard();
    });

    internal void ShowStatus(string text) => ProcedureStatus.Text = text;

    internal void FocusItems()
    {
        if (ProcedureEntries.SelectedItem is { } selected) ProcedureEntries.ScrollIntoView(selected);
        _ = ProcedureEntries.Focus();
    }

    internal void SwitchPane()
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Control focused &&
            (ReferenceEquals(focused, ProcedureEntries) || focused.GetVisualAncestors().Contains(ProcedureEntries)))
        {
            var field = ItemFields.GetVisualDescendants().OfType<Control>()
                .FirstOrDefault(control => control is TextBox or ComboBox or CheckBox && control.IsEffectivelyVisible && control.IsEffectivelyEnabled);
            if (field is not null)
            {
                field.BringIntoView();
                _ = field.Focus();
                return;
            }
        }
        FocusItems();
    }

    private void OnPreview(object? sender, RoutedEventArgs e) => Attempt(() =>
    {
        CommitFields();
        _completedChoices.Clear();
        RenderPrompt();
    });

    private void RenderPrompt()
    {
        if (_item is null) return;
        PromptPreview.Children.Clear();
        PromptPreview.IsVisible = true;
        var prompt = _session.OperatorPrompt(_item, _completedChoices);
        if (prompt is null) { PromptPreview.Children.Add(new TextBlock { Text = "All configurations completed in preview." }); return; }
        PromptPreview.Children.Add(new TextBlock { Text = prompt.Title, FontWeight = Avalonia.Media.FontWeight.SemiBold, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        PromptPreview.Children.Add(new TextBlock { Text = prompt.Message, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        var choices = prompt.Fields.SelectMany(field => field.Choices ?? []).ToArray();
        var pick = new ComboBox { ItemsSource = choices, PlaceholderText = "Select a configuration", IsVisible = choices.Length > 0 };
        AutomationProperties.SetName(pick, "Preview fixture configuration");
        PromptPreview.Children.Add(pick);
        var accept = new Button { Content = "Continue preview" };
        accept.Click += (_, _) => Attempt(() =>
        {
            if (choices.Length == 0) { PromptPreview.IsVisible = false; return; }
            if (pick.SelectedItem is not string choice) throw new InvalidDataException("Choose a configuration before continuing.");
            _ = _completedChoices.Add(choice);
            RenderPrompt();
        });
        var cancel = new Button { Content = "End preview" };
        cancel.Click += (_, _) => { _completedChoices.Clear(); PromptPreview.IsVisible = false; };
        var actions = new WrapPanel { ItemSpacing = 8 };
        actions.Children.Add(accept);
        actions.Children.Add(cancel);
        PromptPreview.Children.Add(actions);
        _ = pick.Focus();
    }

    private bool Attempt(Action action)
    {
        try { action(); return true; }
        catch (Exception error) when (error is InvalidDataException or AuthoringWorkspaceException or IOException or InvalidOperationException or System.Text.Json.JsonException)
        { ProcedureStatus.Text = error.Message; return false; }
    }

    private sealed record StepChoice(ProcedureStepEditor Schema) { public override string ToString() => Schema.Label; }
}
