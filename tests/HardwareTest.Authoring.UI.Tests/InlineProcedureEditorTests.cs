using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using HardwareTest.OpenTap.Plugins.Basic;
using Xunit;

namespace HardwareTest.Authoring.UI.Tests;

public sealed class InlineProcedureEditorTests
{
    [AvaloniaFact]
    public void Sequence_switches_between_procedure_and_data_and_preserves_the_pending_edit()
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        InstallFixture(fixture.WorkspaceRoot);
        var window = fixture.Show(960, 640);
        AuthoringUiFixture.Click(fixture.Control<Button>("Open last workspace from welcome"));
        fixture.WaitForLoading();
        Assert.True(fixture.ViewModel.HasWorkspace, fixture.ViewModel.Error);
        fixture.NavigateTask(0);

        Assert.True(fixture.ViewModel.HasImportedProcedure, fixture.ViewModel.Error);
        var editor = Assert.IsType<ProcedureEditorView>(window.FindControl<ContentControl>("ProcedureEditorHost")!.Content);
        Assert.Same(window, TopLevel.GetTopLevel(editor));
        Assert.Empty(window.OwnedWindows);
        var modes = editor.FindControl<TabStrip>("ProcedureMode")!;
        var items = editor.FindControl<ListBox>("ProcedureEntries")!;
        var search = editor.FindControl<TextBox>("ProcedureSearch")!;
        Assert.All(items.Items.Cast<ProcedureEditorItem>(), item => Assert.True(item.IsStep));

        try
        {
            fixture.Control<TextBox>("Display name", editor).Text = "Inline fixture";
            search.Text = "Inline fixture";
            AuthoringUiFixture.Drain();
            ClickMode(window, modes, 1);
            Assert.True(string.IsNullOrEmpty(search.Text));
            Assert.NotEmpty(items.Items);
            Assert.All(items.Items.Cast<ProcedureEditorItem>(), item => Assert.False(item.IsStep));
            search.Text = "rail-logic";
            AuthoringUiFixture.Drain();
            Assert.Contains(items.Items.Cast<ProcedureEditorItem>(), item => item.Name == "rail-logic");
            fixture.Control<TextBox>("Nominal", editor).Text = "1.82";
            ClickMode(window, modes, 0);
            Assert.Equal("Inline fixture", search.Text);
            Assert.Equal("Inline fixture", Assert.IsType<ProcedureEditorItem>(items.SelectedItem).Name);
            ClickMode(window, modes, 1);
            Assert.Equal("rail-logic", search.Text);
            Assert.Equal("1.82", fixture.Control<TextBox>("Nominal", editor).Text);
            fixture.ViewModel.DisplayName = "Updated plan title";

            fixture.NavigateTask(8);
            window.Close();
            AuthoringUiFixture.Drain();
            Assert.True(window.IsVisible);
            Assert.Equal(0, window.FindControl<TabControl>("WorkspaceTabs")!.SelectedIndex);
            Assert.Same(editor, window.FindControl<ContentControl>("ProcedureEditorHost")!.Content);
            AuthoringUiFixture.Click(editor.FindControl<Button>("ApplyProcedure")!);
            var draft = fixture.ViewModel.SelectedProgram!;
            Assert.Contains("Inline fixture", draft.ImportedPlanXml, StringComparison.Ordinal);
            Assert.Contains("1.82", draft.ImportedData["tables/routes.json"], StringComparison.Ordinal);
            Assert.Equal("Updated plan title", draft.Sidecar.DisplayName);
            Assert.Same(editor, window.FindControl<ContentControl>("ProcedureEditorHost")!.Content);

            fixture.Control<TextBox>("Nominal", editor).Text = "1.83";
            var discard = editor.FindControl<Button>("DiscardProcedure")!;
            AuthoringUiFixture.Click(discard);
            Assert.Equal("Confirm discard", discard.Content);
            AuthoringUiFixture.Click(discard);
            Assert.Equal("1.82", fixture.Control<TextBox>("Nominal", editor).Text);
        }
        finally
        {
            if (editor.HasLocalEdits)
            {
                fixture.NavigateTask(0);
                var discard = editor.FindControl<Button>("DiscardProcedure")!;
                AuthoringUiFixture.Click(discard);
                AuthoringUiFixture.Click(discard);
            }
        }
    }

    private static void ClickMode(MainWindow window, TabStrip modes, int index)
    {
        var tab = Assert.IsType<TabStripItem>(modes.Items[index]);
        var point = tab.TranslatePoint(new Point(tab.Bounds.Width / 2, tab.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        AuthoringUiFixture.Drain();
        Assert.Equal(index, modes.SelectedIndex);
    }

    private static void InstallFixture(string workspace)
    {
        var plan = new global::OpenTap.TestPlan();
        var root = new InlineProcedureTestStep { Name = "Fixture root" };
        root.ChildTestSteps.Add(new InlineProcedureTestStep { Name = "Measurement" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(workspace, "inline-fixture.TapPlan"));
        _ = Directory.CreateDirectory(Path.Combine(workspace, "tables"));
        File.WriteAllText(Path.Combine(workspace, "tables", "routes.json"), """{"routes":[{"id":"rail-logic","nominal":1.8}]}""");
        File.Delete(Path.Combine(workspace, "sample.TapPlan"));
        File.Delete(Path.Combine(workspace, "sample.program.json"));
        var manifest = AuthoringWorkspaceLoader.Load(workspace).Manifest;
        manifest.ProgramAssets["inline-fixture"] = ["tables/routes.json"];
        AuthoringWorkspaceLoader.SaveManifest(workspace, manifest);
    }
}

[global::OpenTap.AllowAnyChild]
public sealed class InlineProcedureTestStep : global::OpenTap.TestStep, IProcedureAuthoring
{
    ProcedureEditorProfile IProcedureAuthoring.EditorProfile => new(1,
        [new(typeof(InlineProcedureTestStep).FullName!, "Fixture", [], [])],
        [new("tables/routes.json", "Station routes", [new("routes", "Route", ["id"], [new("nominal", "Nominal", ProcedureFieldKind.Number)])], [])]);

    public void ValidateAuthoring() { }
    public override void Run() { }
}
