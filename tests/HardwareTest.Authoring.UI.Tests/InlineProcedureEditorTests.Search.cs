using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Xunit;

namespace HardwareTest.Authoring.UI.Tests;

public sealed partial class InlineProcedureEditorTests
{
    [AvaloniaFact]
    public async Task Search_coalesces_typing_and_keeps_the_last_edit_including_invalid_input()
    {
        using var fixture = new AuthoringUiFixture();
        InstallLargeProcedure(fixture.WorkspaceRoot);
        fixture.ViewModel.Open(fixture.WorkspaceRoot);
        var session = fixture.ViewModel.OpenProcedureEditor();
        var editor = new ProcedureEditorView(_ => { }, () => { });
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
            await WaitForSearchAsync(() => refreshes > 0);
            Assert.Equal(1, refreshes);
            Assert.Equal("limit-799", Assert.IsType<ProcedureTreeRow>(items.SelectedItem).Item.Name);
            Assert.Equal(1, session.IndexBuildCount);

            var high = fixture.Control<TextBox>("High", editor);
            search.Text = "Configuration";
            high.Text = "bad number";
            var status = editor.FindControl<TextBlock>("ProcedureStatus")!;
            await WaitForSearchAsync(() => status.Text?.Contains("finite number", StringComparison.Ordinal) == true);
            Assert.Equal("bad number", fixture.Control<TextBox>("High", editor).Text);
            Assert.Equal(query, search.Text);
            Assert.False(session.HasChanges);
            Assert.Equal(1, refreshes);

            search.Text = "Configuration";
            high.Text = "1.82";
            await WaitForSearchAsync(() => refreshes > 1);
            Assert.Equal("Configuration", Assert.IsType<ProcedureTreeRow>(items.SelectedItem).Item.Name);
            Assert.Equal(2, session.IndexBuildCount);
            Assert.Contains("1.82", session.Complete().ImportedData["tables/routes.json"], StringComparison.Ordinal);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Search_keeps_unfinished_rows_and_cancels_on_navigation_reload_and_detach()
    {
        using var fixture = new AuthoringUiFixture();
        InstallStructureFixture(fixture.WorkspaceRoot, "50");
        fixture.ViewModel.Open(fixture.WorkspaceRoot);
        var editor = new ProcedureEditorView(_ => { }, () => { });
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
            await WaitForSearchAsync(() => resume.IsVisible);
            Assert.True(editor.HasLocalEdits);
            search.Text = "old query";
            AuthoringUiFixture.Click(resume);
            Assert.Equal("unfinished", fixture.Control<TextBox>("Entry ID", editor).Text);
            Assert.True(string.IsNullOrEmpty(search.Text));
            AuthoringUiFixture.Click(editor.FindControl<Button>("CancelStructure")!);

            search.Text = "old query";
            modes.SelectedIndex = 0;
            var procedureRows = items.ItemsSource;
            await Task.Delay(300);
            Assert.Same(procedureRows, items.ItemsSource);
            Assert.NotEmpty(items.Items);
            search.Text = "obsolete";
            editor.LoadSession(fixture.ViewModel.OpenProcedureEditor(), null, true);
            var reloaded = items.ItemsSource;
            Assert.True(string.IsNullOrEmpty(search.Text));
            await Task.Delay(300);
            Assert.Same(reloaded, items.ItemsSource);

            search.Text = "detached";
            window.Content = null;
            await Task.Delay(300);
            Assert.Same(reloaded, items.ItemsSource);
            Assert.True(string.IsNullOrEmpty(search.Text));
        }
        finally { window.Close(); }
    }

    private static async Task WaitForSearchAsync(Func<bool> done)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!done()) await Task.Delay(10, timeout.Token);
    }
}
