using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Xunit;

namespace HardwareTest.Authoring.UI.Tests;

public sealed partial class InlineProcedureEditorTests
{
    [AvaloniaFact]
    public void Search_coalesces_typing_and_keeps_the_last_edit_including_invalid_input()
    {
        using var fixture = new AuthoringUiFixture();
        InstallLargeProcedure(fixture.WorkspaceRoot);
        fixture.ViewModel.Open(fixture.WorkspaceRoot);
        var session = fixture.ViewModel.OpenProcedureEditor();
        var ticks = new SearchQueue();
        var editor = new ProcedureEditorView(_ => { }, () => { }) { ScheduleSearch = ticks.Schedule };
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor };
        window.Show();
        try
        {
            var items = editor.FindControl<ListBox>("ProcedureEntries")!;
            var search = editor.FindControl<TextBox>("ProcedureSearch")!;
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            AuthoringUiFixture.Drain();
            var refreshes = 0;
            items.PropertyChanged += (_, e) =>
            {
                if (e.Property == ItemsControl.ItemsSourceProperty) refreshes++;
            };

            const string query = " limit-799";
            for (var i = 1; i <= query.Length; i++)
            {
                search.Text = query[..i];
                AuthoringUiFixture.Drain();
            }
            Assert.Equal(0, refreshes);
            ticks.Dispatch(cancelled: 9, active: 1);
            Assert.Equal(1, refreshes);
            Assert.Equal("limit-799", Assert.IsType<ProcedureTreeRow>(items.SelectedItem).Item.Name);
            Assert.Equal(1, session.IndexBuildCount);

            var high = fixture.Control<TextBox>("High", editor);
            search.Text = "Configuration";
            high.Text = "bad number";
            var status = editor.FindControl<TextBlock>("ProcedureStatus")!;
            ticks.Dispatch(cancelled: 0, active: 1);
            Assert.Contains("finite number", status.Text, StringComparison.Ordinal);
            Assert.Equal("bad number", fixture.Control<TextBox>("High", editor).Text);
            Assert.Equal(query, search.Text);
            Assert.False(session.HasChanges);
            Assert.Equal(1, refreshes);

            search.Text = "Configuration";
            high.Text = "1.82";
            ticks.Dispatch(cancelled: 0, active: 1);
            Assert.Equal("Configuration", Assert.IsType<ProcedureTreeRow>(items.SelectedItem).Item.Name);
            Assert.Equal(2, session.IndexBuildCount);
            Assert.Contains("1.82", session.Complete().ImportedData["tables/routes.json"], StringComparison.Ordinal);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Search_keeps_unfinished_rows_and_cancels_on_navigation_reload_and_detach()
    {
        using var fixture = new AuthoringUiFixture();
        InstallStructureFixture(fixture.WorkspaceRoot, "50");
        fixture.ViewModel.Open(fixture.WorkspaceRoot);
        var ticks = new SearchQueue();
        var editor = new ProcedureEditorView(_ => { }, () => { }) { ScheduleSearch = ticks.Schedule };
        editor.LoadSession(fixture.ViewModel.OpenProcedureEditor(), null, true);
        var window = new Window { Content = editor };
        window.Show();
        try
        {
            var items = editor.FindControl<ListBox>("ProcedureEntries")!;
            var search = editor.FindControl<TextBox>("ProcedureSearch")!;
            var modes = editor.FindControl<TabStrip>("ProcedureMode")!;
            modes.SelectedIndex = 1;
            AuthoringUiFixture.Drain();
            items.SelectedItem = items.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Empty table");
            AuthoringUiFixture.Click(editor.FindControl<Button>("AddItem")!);
            fixture.Control<TextBox>("Entry ID", editor).Text = "unfinished";
            search.Text = "case-a";
            var resume = editor.FindControl<Button>("ResumeRow")!;
            ticks.Dispatch(cancelled: 0, active: 1);
            Assert.True(resume.IsVisible);
            Assert.True(editor.HasLocalEdits);
            search.Text = "old query";
            AuthoringUiFixture.Click(resume);
            ticks.Dispatch(cancelled: 1, active: 0);
            Assert.Equal("unfinished", fixture.Control<TextBox>("Entry ID", editor).Text);
            Assert.True(string.IsNullOrEmpty(search.Text));
            AuthoringUiFixture.Click(editor.FindControl<Button>("CancelStructure")!);

            search.Text = "old query";
            modes.SelectedIndex = 0;
            var procedureRows = items.ItemsSource;
            ticks.Dispatch(cancelled: 1, active: 0);
            Assert.Same(procedureRows, items.ItemsSource);
            Assert.NotEmpty(items.Items);
            modes.SelectedIndex = 1;
            Assert.Equal("old query", search.Text);
            Assert.Empty(items.Items);
            modes.SelectedIndex = 0;
            search.Text = "obsolete";
            editor.LoadSession(fixture.ViewModel.OpenProcedureEditor(), null, true);
            var reloaded = items.ItemsSource;
            Assert.True(string.IsNullOrEmpty(search.Text));
            ticks.Dispatch(cancelled: 1, active: 0);
            Assert.Same(reloaded, items.ItemsSource);

            search.Text = "detached";
            window.Content = null;
            ticks.Dispatch(cancelled: 1, active: 0);
            Assert.Same(reloaded, items.ItemsSource);
            Assert.True(string.IsNullOrEmpty(search.Text));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("Suite 34")]
    [InlineData("No such suite")]
    public void Search_cancels_pending_filter_when_collapsing_the_selected_branch(string query)
    {
        using var fixture = new AuthoringUiFixture();
        InstallLargeProcedure(fixture.WorkspaceRoot);
        fixture.ViewModel.Open(fixture.WorkspaceRoot);
        var ticks = new SearchQueue();
        var editor = new ProcedureEditorView(_ => { }, () => { }) { ScheduleSearch = ticks.Schedule };
        editor.LoadSession(fixture.ViewModel.OpenProcedureEditor(), null, true);
        var window = new Window { Content = editor };
        window.Show();
        try
        {
            var items = editor.FindControl<ListBox>("ProcedureEntries")!;
            var search = editor.FindControl<TextBox>("ProcedureSearch")!;
            var root = Assert.IsType<ProcedureTreeRow>(items.SelectedItem);
            Assert.True(root.Expanded);
            search.Text = query;
            AuthoringUiFixture.Click(fixture.Control<Button>("Collapse Procedure", editor));

            AssertCollapsedRoot();
            var collapsedRows = items.ItemsSource;
            ticks.Dispatch(cancelled: 1, active: 0);
            Assert.Same(collapsedRows, items.ItemsSource);
            AssertCollapsedRoot();

            void AssertCollapsedRoot()
            {
                var selected = Assert.IsType<ProcedureTreeRow>(items.SelectedItem);
                Assert.Equal(root.Item, selected.Item);
                Assert.True(selected.CanExpand);
                Assert.False(selected.Expanded);
                _ = Assert.Single(items.Items);
                Assert.True(string.IsNullOrEmpty(search.Text));
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Rejected_mode_switch_cancels_search_and_keeps_the_invalid_edit()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        fixture.ViewModel.Open(fixture.WorkspaceRoot);
        var session = fixture.ViewModel.OpenProcedureEditor();
        var ticks = new SearchQueue();
        var editor = new ProcedureEditorView(_ => { }, () => { }) { ScheduleSearch = ticks.Schedule };
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor };
        window.Show();
        try
        {
            var modes = editor.FindControl<TabStrip>("ProcedureMode")!;
            var items = editor.FindControl<ListBox>("ProcedureEntries")!;
            var search = editor.FindControl<TextBox>("ProcedureSearch")!;
            modes.SelectedIndex = 1;
            search.Text = "rail-logic";
            ticks.Dispatch(cancelled: 0, active: 1);
            var rows = items.ItemsSource;
            var nominal = fixture.Control<TextBox>("Nominal", editor);
            nominal.Text = "invalid";
            search.Text = "Station routes";
            modes.SelectedIndex = 0;

            Assert.Equal(1, modes.SelectedIndex);
            Assert.Contains("finite number", editor.FindControl<TextBlock>("ProcedureStatus")!.Text, StringComparison.Ordinal);
            Assert.Equal("invalid", nominal.Text);
            Assert.Equal("rail-logic", search.Text);
            nominal.Text = "1.82";
            ticks.Dispatch(cancelled: 1, active: 0);
            Assert.Same(rows, items.ItemsSource);
            Assert.False(session.HasChanges);
            modes.SelectedIndex = 0;
            Assert.Equal(0, modes.SelectedIndex);
            Assert.True(session.HasChanges);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("RelatedItems")]
    [InlineData("DuplicateRow")]
    [InlineData("ReviewDraft")]
    public void Rejected_data_action_cancels_search_before_a_correction(string action)
    {
        using var fixture = new AuthoringUiFixture();
        InstallLargeProcedure(fixture.WorkspaceRoot);
        fixture.ViewModel.Open(fixture.WorkspaceRoot);
        var session = fixture.ViewModel.OpenProcedureEditor();
        var ticks = new SearchQueue();
        var editor = new ProcedureEditorView(_ => { }, () => { }) { ScheduleSearch = ticks.Schedule };
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor };
        window.Show();
        try
        {
            var modes = editor.FindControl<TabStrip>("ProcedureMode")!;
            var items = editor.FindControl<ListBox>("ProcedureEntries")!;
            var search = editor.FindControl<TextBox>("ProcedureSearch")!;
            modes.SelectedIndex = 1;
            search.Text = "limit-799";
            ticks.Dispatch(cancelled: 0, active: 1);
            var rows = items.ItemsSource;
            var selected = Assert.IsType<ProcedureTreeRow>(items.SelectedItem);
            var button = action == "RelatedItems"
                ? editor.FindControl<StackPanel>(action)!.Children.OfType<Button>().Single(b => Equals(b.Content, "Suite · Suite 34"))
                : editor.FindControl<Button>(action)!;
            var high = fixture.Control<TextBox>("High", editor);
            high.Text = "invalid";
            search.Text = "No matches";
            AuthoringUiFixture.Click(button);

            Assert.Equal(1, modes.SelectedIndex);
            Assert.Contains("finite number", editor.FindControl<TextBlock>("ProcedureStatus")!.Text, StringComparison.Ordinal);
            Assert.Equal("invalid", high.Text);
            Assert.Equal("limit-799", search.Text);
            high.Text = "1.82";
            ticks.Dispatch(cancelled: 1, active: 0);
            Assert.Same(rows, items.ItemsSource);
            Assert.Same(selected, items.SelectedItem);
            Assert.False(session.HasChanges);

            if (action == "ReviewDraft")
            {
                AuthoringUiFixture.Click(button);
                Assert.True(session.HasChanges);
                Assert.Same(selected, items.SelectedItem);
                return;
            }

            search.Text = "799";
            AuthoringUiFixture.Click(button);
            ticks.Dispatch(cancelled: 1, active: 0);
            Assert.True(session.HasChanges);
            if (action == "RelatedItems")
            {
                Assert.Equal(0, modes.SelectedIndex);
                Assert.Equal("Suite 34", Assert.IsType<ProcedureTreeRow>(items.SelectedItem).Item.Name);
                modes.SelectedIndex = 1;
                Assert.Equal("799", search.Text);
                Assert.Equal("1.82", fixture.Control<TextBox>("High", editor).Text);
            }
            else
            {
                Assert.True(editor.FindControl<StackPanel>("StructureForm")!.IsVisible);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("DiscardProcedure", "")]
    [InlineData("DiscardProcedure", "Renamed")]
    [InlineData("ReviewDraft", "Renamed")]
    [InlineData("ApplyProcedure", "Mover")]
    public void Draft_actions_keep_their_message_and_selection_after_a_cancelled_search(string action, string edit)
    {
        using var fixture = new AuthoringUiFixture();
        InstallStructureFixture(fixture.WorkspaceRoot, "50");
        fixture.ViewModel.Open(fixture.WorkspaceRoot);
        var session = fixture.ViewModel.OpenProcedureEditor();
        var ticks = new SearchQueue();
        var discarded = false;
        var editor = new ProcedureEditorView(_ => Assert.Fail("No draft to apply."), () => discarded = true)
        {
            ScheduleSearch = ticks.Schedule
        };
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor };
        window.Show();
        try
        {
            var items = editor.FindControl<ListBox>("ProcedureEntries")!;
            var search = editor.FindControl<TextBox>("ProcedureSearch")!;
            var status = editor.FindControl<TextBlock>("ProcedureStatus")!;
            var button = editor.FindControl<Button>(action)!;
            search.Text = "Mover";
            ticks.Dispatch(cancelled: 0, active: 1);
            var rows = items.ItemsSource;
            var selected = Assert.IsType<ProcedureTreeRow>(items.SelectedItem);
            var name = fixture.Control<TextBox>("Display name", editor);
            name.Text = edit;
            search.Text = "No matches";
            AuthoringUiFixture.Click(button);
            var message = status.Text;
            Assert.False(string.IsNullOrEmpty(message));
            Assert.False(discarded);
            Assert.Equal("Mover", search.Text);
            ticks.Dispatch(cancelled: 1, active: 0);
            Assert.Equal(message, status.Text);
            Assert.Same(rows, items.ItemsSource);
            Assert.Same(selected, items.SelectedItem);
            Assert.Equal(edit, name.Text);
            Assert.Equal(action == "ReviewDraft", session.HasChanges);

            if (action == "DiscardProcedure")
            {
                Assert.Equal("Confirm discard", button.Content);
                AuthoringUiFixture.Click(button);
                Assert.True(discarded);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("ResumeRow")]
    [InlineData("AddItem")]
    [InlineData("MoveTo")]
    [InlineData("RemoveItem")]
    [InlineData("ApplyProcedure")]
    public void Rejected_resume_cancels_search_and_keeps_the_unfinished_row(string action)
    {
        using var fixture = new AuthoringUiFixture();
        InstallStructureFixture(fixture.WorkspaceRoot, "50");
        fixture.ViewModel.Open(fixture.WorkspaceRoot);
        var session = fixture.ViewModel.OpenProcedureEditor();
        var ticks = new SearchQueue();
        var editor = new ProcedureEditorView(_ => { }, () => { }) { ScheduleSearch = ticks.Schedule };
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor };
        window.Show();
        try
        {
            var modes = editor.FindControl<TabStrip>("ProcedureMode")!;
            var items = editor.FindControl<ListBox>("ProcedureEntries")!;
            var search = editor.FindControl<TextBox>("ProcedureSearch")!;
            modes.SelectedIndex = 1;
            items.SelectedItem = items.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Empty table");
            AuthoringUiFixture.Click(editor.FindControl<Button>("AddItem")!);
            fixture.Control<TextBox>("Entry ID", editor).Text = "unfinished";
            modes.SelectedIndex = 0;
            search.Text = "Mover";
            ticks.Dispatch(cancelled: 0, active: 1);
            var rows = items.ItemsSource;
            var selected = Assert.IsType<ProcedureTreeRow>(items.SelectedItem);
            var name = fixture.Control<TextBox>("Display name", editor);
            var button = editor.FindControl<Button>(action)!;
            name.Text = "";
            search.Text = "No matches";
            AuthoringUiFixture.Click(button);

            Assert.Equal(0, modes.SelectedIndex);
            Assert.Contains("Enter Display name", editor.FindControl<TextBlock>("ProcedureStatus")!.Text, StringComparison.Ordinal);
            Assert.Equal("", name.Text);
            Assert.Equal("Mover", search.Text);
            name.Text = "Mover corrected";
            ticks.Dispatch(cancelled: 1, active: 0);
            Assert.Same(rows, items.ItemsSource);
            Assert.Same(selected, items.SelectedItem);
            Assert.False(session.HasChanges);

            search.Text = "corrected";
            AuthoringUiFixture.Click(button);
            ticks.Dispatch(cancelled: 1, active: 0);
            Assert.True(session.HasChanges);
            Assert.Equal(1, modes.SelectedIndex);
            Assert.Equal("unfinished", fixture.Control<TextBox>("Entry ID", editor).Text);
            modes.SelectedIndex = 0;
            Assert.Equal("corrected", search.Text);
            Assert.Equal("Mover corrected", Assert.IsType<ProcedureTreeRow>(items.SelectedItem).Item.Name);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("AddItem", "ApplyProcedure")]
    [InlineData("AddItem", "AddItem")]
    [InlineData("AddItem", "RemoveItem")]
    [InlineData("AddItem", "MoveEarlier")]
    [InlineData("AddItem", "MoveLater")]
    [InlineData("DuplicateRow", "ApplyProcedure")]
    [InlineData("DuplicateRow", "AddItem")]
    [InlineData("DuplicateRow", "RemoveItem")]
    [InlineData("DuplicateRow", "MoveEarlier")]
    [InlineData("DuplicateRow", "MoveLater")]
    public void Resuming_a_visible_row_cancels_search_and_keeps_focus_until_confirmation(string begin, string action)
    {
        using var fixture = new AuthoringUiFixture();
        InstallLargeProcedure(fixture.WorkspaceRoot);
        fixture.ViewModel.Open(fixture.WorkspaceRoot);
        var session = fixture.ViewModel.OpenProcedureEditor();
        var ticks = new SearchQueue();
        ProgramDraft? applied = null;
        var editor = new ProcedureEditorView(draft => applied = draft, () => { }) { ScheduleSearch = ticks.Schedule };
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor };
        window.Show();
        try
        {
            var items = editor.FindControl<ListBox>("ProcedureEntries")!;
            var search = editor.FindControl<TextBox>("ProcedureSearch")!;
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            search.Text = "case-17";
            ticks.Dispatch(cancelled: 0, active: 1);
            var rows = items.ItemsSource;
            var selected = Assert.IsType<ProcedureTreeRow>(items.SelectedItem);
            Assert.Equal("case-17", selected.Item.Name);
            AuthoringUiFixture.Click(editor.FindControl<Button>(begin)!);
            var fields = editor.FindControl<StackPanel>("StructureFields")!;
            var id = fixture.Control<TextBox>(begin == "AddItem" ? "Case ID" : "New row ID", fields);
            id.Text = "case-new";
            if (begin == "AddItem") fixture.Control<TextBox>("Routes", fields).Text = "rail/A";

            Assert.True(search.Focus());
            search.Text = "No matches";
            AuthoringUiFixture.Click(editor.FindControl<Button>(action)!);
            Assert.True(id.IsFocused);
            ticks.Dispatch(cancelled: 1, active: 0);
            Assert.True(id.IsEffectivelyVisible);
            Assert.True(id.IsFocused);
            Assert.Equal("case-new", id.Text);
            Assert.Equal("case-17", search.Text);
            Assert.Same(rows, items.ItemsSource);
            Assert.Same(selected, items.SelectedItem);
            Assert.False(session.HasChanges);
            Assert.Null(applied);

            AuthoringUiFixture.Click(editor.FindControl<Button>("ConfirmStructure")!);
            Assert.Equal("case-new", Assert.IsType<ProcedureTreeRow>(items.SelectedItem).Item.Name);
            Assert.True(session.HasChanges);
            Assert.Null(applied);
            AuthoringUiFixture.Click(editor.FindControl<Button>("ApplyProcedure")!);
            Assert.NotNull(applied);
            Assert.Contains("case-new", applied.ImportedData["tables/routes.json"], StringComparison.Ordinal);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("Mover")]
    [InlineData("Temporary")]
    public void Moving_without_an_applied_filter_keeps_the_whole_list_visible(string query)
    {
        using var fixture = new AuthoringUiFixture();
        InstallStructureFixture(fixture.WorkspaceRoot, "50");
        fixture.ViewModel.Open(fixture.WorkspaceRoot);
        var session = fixture.ViewModel.OpenProcedureEditor();
        var ticks = new SearchQueue();
        var editor = new ProcedureEditorView(_ => { }, () => { }) { ScheduleSearch = ticks.Schedule };
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor };
        window.Show();
        try
        {
            var items = editor.FindControl<ListBox>("ProcedureEntries")!;
            var search = editor.FindControl<TextBox>("ProcedureSearch")!;
            var mover = items.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Mover");
            items.SelectedItem = mover;
            search.Text = query;
            AuthoringUiFixture.Click(editor.FindControl<Button>("MoveEarlier")!);

            Assert.Equal(mover.Item.Id, session.FirstChild(mover.Item.ParentId!)?.Id);
            Assert.Equal(mover.Item.Id, Assert.IsType<ProcedureTreeRow>(items.SelectedItem).Item.Id);
            Assert.True(string.IsNullOrEmpty(search.Text));
            Assert.Equal(session.Steps().Count, items.ItemCount);
            var rows = items.ItemsSource;
            ticks.Dispatch(cancelled: 1, active: 0);
            Assert.Same(rows, items.ItemsSource);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(0, -1)]
    [InlineData(0, 1)]
    [InlineData(1, -1)]
    [InlineData(1, 1)]
    public void Search_cancels_pending_filter_when_moving_a_step_or_data_row(int mode, int offset)
    {
        using var fixture = new AuthoringUiFixture();
        InstallLargeProcedure(fixture.WorkspaceRoot);
        fixture.ViewModel.Open(fixture.WorkspaceRoot);
        var ticks = new SearchQueue();
        var editor = new ProcedureEditorView(_ => { }, () => { }) { ScheduleSearch = ticks.Schedule };
        editor.LoadSession(fixture.ViewModel.OpenProcedureEditor(), null, true);
        var window = new Window { Content = editor, Width = 900, Height = 400 };
        window.Show();
        try
        {
            var items = editor.FindControl<ListBox>("ProcedureEntries")!;
            var search = editor.FindControl<TextBox>("ProcedureSearch")!;
            var details = editor.FindControl<ScrollViewer>("DetailsScroll")!;
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = mode;
            var filter = mode == 0 ? "Suite" : "limit-";
            search.Text = filter;
            ticks.Dispatch(cancelled: 0, active: 1);
            const int index = 16;
            items.SelectedIndex = index;
            AuthoringUiFixture.Drain();
            var selected = Assert.IsType<ProcedureTreeRow>(items.SelectedItem).Item;
            var field = mode == 0 ? "Display name" : "High";
            var edit = mode == 0 ? selected.Name + " edited" : "1.5";
            fixture.Control<TextBox>(field, editor).Text = edit;
            details.Offset = new Avalonia.Vector(0, 24);
            AuthoringUiFixture.Drain();
            var scroll = details.Offset;
            Assert.True(scroll.Y > 0);

            // A new query could narrow the list to the moved item or hide it entirely.
            search.Text = offset < 0 ? selected.Name : "No matches";
            AuthoringUiFixture.Click(editor.FindControl<Button>(offset < 0 ? "MoveEarlier" : "MoveLater")!);
            var movedRows = items.ItemsSource;
            ticks.Dispatch(cancelled: 1, active: 0);
            Assert.Same(movedRows, items.ItemsSource);
            Assert.Equal(filter, search.Text);
            Assert.Equal(selected.Id, Assert.IsType<ProcedureTreeRow>(items.SelectedItem).Item.Id);
            Assert.Equal(index + offset, items.SelectedIndex);
            Assert.Equal(edit, fixture.Control<TextBox>(field, editor).Text);
            Assert.Equal(scroll, details.Offset);
        }
        finally { window.Close(); }
    }

    private sealed class SearchQueue
    {
        private readonly List<Tick> _queued = [];

        public IDisposable Schedule(Action action, TimeSpan delay)
        {
            Assert.Equal(TimeSpan.FromMilliseconds(175), delay);
            var tick = new Tick(action);
            _queued.Add(tick);
            return tick;
        }

        public void Dispatch(int cancelled, int active)
        {
            Assert.Equal(cancelled, _queued.Count(tick => tick.Cancelled));
            Assert.Equal(active, _queued.Count(tick => !tick.Cancelled));
            // Even a cancelled timer can already have posted its callback.
            foreach (var tick in _queued.ToArray()) tick.Run();
            _queued.Clear();
        }

        private sealed class Tick(Action action) : IDisposable
        {
            public bool Cancelled { get; private set; }
            public void Dispose() => Cancelled = true;
            public void Run() => action();
        }
    }

    private static async Task WaitForSearchAsync(Func<bool> done)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!done()) await Task.Delay(10, timeout.Token);
    }
}
