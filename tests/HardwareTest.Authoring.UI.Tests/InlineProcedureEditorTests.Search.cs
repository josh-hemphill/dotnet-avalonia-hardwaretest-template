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
    [InlineData("Mover", true)]
    [InlineData("Temporary", false)]
    public void Moving_applies_pending_search_immediately_unless_it_would_hide_the_selection(string query, bool matches)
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
            Assert.Equal(matches ? query : "", search.Text ?? "");
            Assert.Equal(matches ? 1 : session.Steps().Count, items.ItemCount);
            var rows = items.ItemsSource;
            ticks.Dispatch(cancelled: 1, active: 0);
            Assert.Same(rows, items.ItemsSource);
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
