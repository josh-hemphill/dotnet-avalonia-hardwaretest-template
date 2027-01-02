using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Xunit;

namespace HardwareTest.Authoring.UI.Tests;

public sealed partial class InlineProcedureEditorTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Grid_text_cells_accept_the_first_click_and_scroll_to_the_caret(bool dark)
    {
        using var fixture = new AuthoringUiFixture();
        InstallLargeProcedure(fixture.WorkspaceRoot);
        fixture.ViewModel.Open(fixture.WorkspaceRoot);
        var editor = new ProcedureEditorView(_ => { }, () => { });
        editor.LoadSession(fixture.ViewModel.OpenProcedureEditor(), null, true);
        var window = new Window { Width = 1200, Height = 720, Content = editor, RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light };
        window.Show();
        try
        {
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            var tree = editor.FindControl<ListBox>("ProcedureEntries")!;
            tree.SelectedItem = tree.Items.Cast<ProcedureTreeRow>().First(row => row.Item.IsTable && row.Item.Name == "Criteria");
            AuthoringUiFixture.Drain();
            var unit = fixture.Control<TextBox>("Unit, row 1, limit-0", editor);
            var point = unit.TranslatePoint(new Point(unit.Bounds.Width / 2, unit.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            window.KeyTextInput("A");
            AuthoringUiFixture.Drain();
            Assert.True(unit.IsFocused);
            Assert.Equal("VA", unit.Text);
            var presenter = Assert.Single(unit.GetVisualDescendants().OfType<TextPresenter>());
            Assert.Equal(unit.Text, presenter.Text);
            unit.SelectAll();
            Assert.Equal("VA", unit.SelectedText);
            var text = new string('V', 60);
            window.KeyTextInput(text);
            AuthoringUiFixture.Drain();
            Assert.Equal(text, presenter.Text);
            Assert.Equal(text.Length, unit.CaretIndex);
            var scroll = Assert.Single(unit.GetVisualDescendants().OfType<ScrollViewer>());
            Assert.True(scroll.Offset.X > 0);
            Assert.True(editor.HasLocalEdits);
        }
        finally { window.Close(); }
    }
}
