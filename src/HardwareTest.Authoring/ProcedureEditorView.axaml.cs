using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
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
    private readonly HashSet<string> _collapsedBranches = new(StringComparer.Ordinal);
    private readonly HashSet<string> _completedChoices = new(StringComparer.OrdinalIgnoreCase);
    private readonly string?[] _selections = new string?[2];
    private readonly string?[] _searches = new string?[2];
    private ProcedureEditorItem? _item;
    private int _mode;
    private string _refreshedSearch = "";
    private bool _updating = true;
    private IDisposable? _pendingSearch;
    internal Func<Action, TimeSpan, IDisposable> ScheduleSearch { get; init; }
        = static (callback, delay) => DispatcherTimer.RunOnce(callback, delay);
    private readonly Dictionary<string, Func<string>> _newFields = new(StringComparer.Ordinal);
    private Dictionary<string, string>? _rowFormDefaults;
    private string? _rowFormAnchor;
    private Action? _confirmStructure;

    internal ProcedureEditorView(Action<ProgramDraft> apply, Action discard)
    {
        _apply = apply;
        _discard = discard;
        InitializeComponent();
        ProcedureEntries.AddHandler(KeyDownEvent, OnTreeKeyDown, RoutingStrategies.Tunnel);
        ProcedureEntries.SizeChanged += OnEntriesResized;
        DetachedFromVisualTree += (_, _) => CancelSearch();
    }

    private void OnEntriesResized(object? sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Height >= e.PreviousSize.Height || !IsKeyboardFocusWithin || !ProcedureEntries.IsEffectivelyVisible) return;
        var index = ProcedureEntries.SelectedIndex;
        if (index < 0 || ProcedureEntries.ContainerFromIndex(index) is not { } row) return;
        if (row.TranslatePoint(default, ProcedureEntries) is not { } position) return;

        // Keep a previously visible selection in view without undoing a deliberate scroll elsewhere.
        var bottom = position.Y + row.Bounds.Height;
        if (position.Y >= 0 && bottom <= e.PreviousSize.Height && bottom > e.NewSize.Height)
            ProcedureEntries.ScrollIntoView(index);
    }

    internal void LoadSession(ProcedureEditorSession session, RunDataset? recording, bool writable)
    {
        CancelSearch();
        _updating = true;
        _session = session;
        _recording = recording;
        _editable = writable && session.CanEdit;
        CloseStructureForm();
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
        CancelSearch(restoreText: false);
        _updating = true;
        var search = _refreshedSearch = ProcedureSearch.Text ?? "";
        var filtering = !string.IsNullOrWhiteSpace(search);
        var candidates = _session.Items(_mode == 1, search);
        var selectedId = select ?? _selections[_mode];
        var rows = candidates.Where(item => filtering || !Parents(item).Any(parent => _collapsedBranches.Contains(parent.Id)))
            .Select(item => new ProcedureTreeRow(item, !filtering && _session.FirstChild(item.Id) is not null, !_collapsedBranches.Contains(item.Id)))
            .ToArray();
        ProcedureEntries.ItemsSource = rows;
        ProcedureEntries.SelectedItem = rows.FirstOrDefault(row => row.Item.Id == selectedId) ?? rows.FirstOrDefault();
        _updating = false;
        Present(SelectedItem);
    }

    private ProcedureEditorItem? SelectedItem => (ProcedureEntries.SelectedItem as ProcedureTreeRow)?.Item;

    private IEnumerable<ProcedureEditorItem> Parents(ProcedureEditorItem item)
    {
        var id = item.ParentId;
        while (id is not null && _session.FindItem(id) is { } parent)
        {
            yield return parent;
            id = parent.ParentId;
        }
    }

    private string SelectionPath(ProcedureEditorItem item) => string.Join(" / ", Parents(item).Reverse().Select(parent => parent.Name));

    private void CommitFields()
    {
        CommitTable();
        if (_editable && _item is not null && _fields.Count > 0)
            _session.SetFields(_item, ReadFields(_fields));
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
        // Keep the typed query with its view, but never run its timer in the other view.
        CancelSearch(restoreText: false);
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

    private void OnSearchChanging(object? sender, TextChangingEventArgs e)
    {
        if (_updating) return;
        CancelSearch(restoreText: false);
        if ((ProcedureSearch.Text ?? "") == _refreshedSearch) return;

        // A cancelled tick may already be queued. Only the latest request can commit
        // the currently displayed fields and replace the selection.
        IDisposable? request = null;
        request = ScheduleSearch(() =>
        {
            if (!ReferenceEquals(request, _pendingSearch)) return;
            _pendingSearch = null;
            if (!IsEffectivelyVisible || !Attempt(CommitFields))
            {
                ProcedureSearch.Text = _refreshedSearch;
                return;
            }
            _ = Attempt(() => Refresh());
        }, TimeSpan.FromMilliseconds(175));
        _pendingSearch = request;
    }

    internal void CancelSearch(bool restoreText = true)
    {
        if (_pendingSearch is null) return;
        _pendingSearch.Dispose();
        _pendingSearch = null;
        if (restoreText) ProcedureSearch.Text = _refreshedSearch;
    }

    private void OnEntryChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updating) return;
        CancelSearch();
        var selected = SelectedItem;
        if (Attempt(() => { CommitFields(); Present(selected); })) return;
        _updating = true;
        ProcedureEntries.SelectedItem = ProcedureEntries.Items.OfType<ProcedureTreeRow>().FirstOrDefault(row => row.Item.Id == _item?.Id);
        _updating = false;
    }

    private void Present(ProcedureEditorItem? item)
    {
        var selectionChanged = _item?.Id != item?.Id;
        _item = item;
        if (selectionChanged) DetailsScroll.Offset = default;
        PresentTable(item);
        RestoreStructureForm(item);
        // Start a newly selected table at the keyboard entry row. Otherwise the list
        // realizes the previous viewport, then replaces it as focus enters the grid.
        if (selectionChanged && TablePanel.IsVisible && TableRows.ItemCount > 0) TableRows.ScrollIntoView(0);
        if (item is not null) _selections[_mode] = item.Id;
        _fields.Clear();
        _completedChoices.Clear();
        ItemFields.Children.Clear();
        RelatedItems.Children.Clear();
        PromptPreview.IsVisible = false;
        RecordingRows.Text = null;
        ItemTitle.Text = item?.Name ?? "No matching items";
        var path = item is null ? "" : SelectionPath(item);
        ItemPath.Text = item is null ? "" : string.IsNullOrEmpty(path) ? item.Kind : path;
        ItemPath.IsVisible = item is not null;
        ToolTip.SetTip(ItemPath, ItemPath.Text);
        ItemDetail.Text = item is null ? null : _session.Describe(item);
        ItemDetail.IsVisible = !string.IsNullOrWhiteSpace(ItemDetail.Text);
        StructureActions.IsVisible = _editable;
        AddItem.Content = _mode == 0 ? "Add step" : "Add row";
        AddItem.IsEnabled = FindAddTarget(item) is not null;
        ToolTip.SetTip(AddItem, AddItem.IsEnabled ? null : _mode == 0 ? "Select a group that can contain steps." : "Select a table or a row.");
        MoveEarlier.IsEnabled = CanMove(item, -1);
        MoveLater.IsEnabled = CanMove(item, 1);
        ToolTip.SetTip(MoveEarlier, MoveEarlier.IsEnabled ? "Move up" : "No allowed move above this item.");
        ToolTip.SetTip(MoveLater, MoveLater.IsEnabled ? "Move down" : "No allowed move below this item.");
        MoveTo.IsVisible = _mode == 0;
        MoveTo.IsEnabled = item is not null && _editable && _session.StepDestinations(item).Count > 0;
        ToolTip.SetTip(MoveTo, MoveTo.IsEnabled ? null : "No compatible destination group for this step.");
        RemoveItem.IsEnabled = item is not null && _editable && (_session.CanRemoveStep(item) || _session.CanRemoveData(item));
        ToolTip.SetTip(RemoveItem, RemoveItem.IsEnabled ? null : item is { IsStep: true } ? "This step or one of its children is protected." : "Select a data row.");
        DuplicateRow.IsVisible = item is not null && _editable && _session.CanDuplicateData(item);
        PreviewOperator.IsVisible = item is { IsStep: true } && _session.CanPreview(item);
        var related = item is null ? [] : _session.Related(item);
        RelatedHeading.IsVisible = related.Count > 0;
        if (item is null) return;
        foreach (var field in _session.Fields(item)) AddField(field, ItemFields, _fields);
        foreach (var target in related)
        {
            var button = new Button { Content = $"{target.Kind} · {target.Name}", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
            button.Click += (_, _) => Attempt(() =>
            {
                CommitFields();
                RevealItem(target.IsStep ? 0 : 1, target.Id);
                FocusItems();
            });
            RelatedItems.Children.Add(button);
        }
        RecordingRows.Text = _session.RecordedResults(item, _recording);
    }

    private void OnReview(object? sender, RoutedEventArgs e) => Attempt(() =>
    {
        CancelSearch();
        CommitFields();
        var pending = _session.ReviewChanges();
        var external = _session.ReviewExternalChanges();
        ProcedureStatus.Text = (pending.Count == 0 ? "No completed edits to review." : string.Join("\n", pending))
            + (HasRowFormEdits ? "\nAn unfinished row form is open." : "")
            + (external.Count == 0 ? "" : "\nChanges on disk compared with this draft\n" + string.Join("\n", external));
    });

    private void OnApply(object? sender, RoutedEventArgs e) => Attempt(() =>
    {
        CommitFields();
        if (HasRowFormEdits)
        {
            _ = ResumePendingRow();
            ShowStatus("Add the row or cancel its form before applying the draft.");
            return;
        }
        CancelSearch();
        if (!_session.HasChanges)
        {
            ShowStatus("No pending procedure edits.");
            return;
        }
        _apply(_session.Complete());
    });

    internal bool HasLocalEdits => _editable && (_tableEdits.Count > 0 || HasRowFormEdits || _session.HasChanges || (_item is { } item
        && _session.Fields(item).Any(input => _fields.TryGetValue(input.Definition.Key, out var read) && read() != input.Value)));

    private void OnDiscard(object? sender, RoutedEventArgs e) => Attempt(() =>
    {
        CancelSearch();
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
        var id = SelectedItem?.Id;
        if (ProcedureEntries.SelectedItem is { } selected) ProcedureEntries.ScrollIntoView(selected);
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsEffectivelyVisible || id != SelectedItem?.Id) return;
            if (ProcedureEntries.SelectedItem is { } row && ProcedureEntries.ContainerFromItem(row)?.Focus() == true) return;
            _ = ProcedureEntries.Focus();
        }, DispatcherPriority.Background);
    }

    internal void SwitchPane()
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Control focused &&
            (ReferenceEquals(focused, ProcedureEntries) || focused.GetVisualAncestors().Contains(ProcedureEntries)))
        {
            if (TablePanel.IsVisible && TableRows.ItemCount > 0)
            {
                FocusCell(Math.Max(0, TableRows.SelectedIndex), _firstColumn);
                return;
            }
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
        CancelSearch();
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
        {
            // The editor stays open for correction. A queued search must not commit
            // the corrected fields or replace the selection without a new action.
            CancelSearch();
            ProcedureStatus.Text = error.Message;
            return false;
        }
    }

    private sealed record StepChoice(ProcedureStepEditor Schema) { public override string ToString() => Schema.Label; }
}
