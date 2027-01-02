using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using HardwareTest.OpenTap.Plugins.Basic;
using Xunit;

namespace HardwareTest.Authoring.UI.Tests;

public sealed partial class InlineProcedureEditorTests
{
    [AvaloniaFact]
    public async Task Grid_virtualizes_800_children_and_preserves_edits_through_navigation_history_and_save()
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        InstallLargeProcedure(fixture.WorkspaceRoot);
        var file = Path.Combine(fixture.WorkspaceRoot, "tables", "routes.json");
        var data = JsonNode.Parse(File.ReadAllText(file))!;
        var cases = data["cases"]!.AsArray();
        var criteria = new JsonArray();
        foreach (var test in cases)
        {
            foreach (var node in test!["criteria"]!.AsArray()) criteria.Add(node!.DeepClone());
            test["criteria"] = new JsonArray();
        }
        cases.Last()!["criteria"] = criteria;
        File.WriteAllText(file, data.ToJsonString());

        var window = fixture.Show(1120, 740);
        fixture.OpenRememberedWorkspace();
        var editor = Assert.IsType<ProcedureEditorView>(window.FindControl<ContentControl>("ProcedureEditorHost")!.Content);
        var modes = editor.FindControl<TabStrip>("ProcedureMode")!;
        var items = editor.FindControl<ListBox>("ProcedureEntries")!;
        var rows = editor.FindControl<ListBox>("TableRows")!;
        var status = editor.FindControl<TextBlock>("ProcedureStatus")!;
        var apply = editor.FindControl<Button>("ApplyProcedure")!;
        var search = editor.FindControl<TextBox>("ProcedureSearch")!;
        var workspace = fixture.ViewModel;
        var original = workspace.SelectedProgram;
        try
        {
            ClickMode(window, modes, 1);
            var table = items.Items.Cast<ProcedureTreeRow>().Last(row => row.Item.Name == "Criteria");
            items.SelectedItem = table;
            editor.FocusItems();
            AuthoringUiFixture.Drain();
            Assert.Contains("case-34", editor.FindControl<TextBlock>("ItemPath")!.Text);
            Assert.Equal(800, rows.ItemCount);
            Assert.InRange(rows.GetRealizedContainers().Count(), 1, 40);
            Assert.Null(rows.ContainerFromIndex(799));
            rows.ScrollIntoView(799);
            AuthoringUiFixture.Drain();
            Assert.NotNull(rows.ContainerFromIndex(799));
            items.SelectedIndex = 0;
            AuthoringUiFixture.Drain();
            items.SelectedItem = table;
            editor.FocusItems();
            AuthoringUiFixture.Drain();
            // Returning to the table must show the entry row before focus changes.
            Assert.Null(rows.ContainerFromIndex(799));
            Assert.Equal("limit-0", fixture.Control<SelectableTextBlock>("Criterion ID, row 1, limit-0, read-only ID", rows).Text);
            editor.SwitchPane();
            AuthoringUiFixture.Drain();
            Assert.True(Cell(0, "Low").IsFocused);
            window.KeyTextInput("1");
            Assert.True(editor.HasLocalEdits);
            Press(Key.Tab, PhysicalKey.Tab);
            Assert.True(Cell(0, "High").IsFocused);
            Press(Key.Enter, PhysicalKey.Enter);
            Assert.True(Cell(1, "High").IsFocused);
            Press(Key.Enter, PhysicalKey.Enter, RawInputModifiers.Shift);
            Assert.True(Cell(0, "High").IsFocused);
            var primary = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
            Press(Key.End, PhysicalKey.End, primary);
            var high = Cell(799, "High");
            Assert.True(high.IsFocused);
            Assert.Equal("limit-799", fixture.Control<SelectableTextBlock>("Criterion ID, row 800, limit-799, read-only ID", rows).Text);
            Assert.InRange(rows.GetRealizedContainers().Count(), 1, 40);
            Assert.Null(rows.ContainerFromIndex(0));

            await window.Clipboard!.SetTextAsync("1.5\n2.5");
            high.Paste();
            await WaitForSearchAsync(() => high.Text?.Contains("2.5", StringComparison.Ordinal) == true);
            Press(Key.Home, PhysicalKey.Home, primary);
            Assert.Equal("1", Cell(0, "Low").Text);
            Assert.Null(rows.ContainerFromIndex(799));
            AuthoringUiFixture.Click(apply);
            Assert.Contains("one cell", status.Text);
            Assert.Contains("limit-799", status.Text);
            Assert.Same(original, workspace.SelectedProgram);
            high = Cell(799, "High");
            Assert.True(high.IsFocused);
            Assert.Equal("1.5\n2.5", high.SelectedText.ReplaceLineEndings("\n"));
            var viewport = Assert.Single(high.GetVisualDescendants().OfType<ScrollViewer>());
            Assert.Contains("line breaks", status.Text);
            Assert.True(viewport.Extent.Height >= 2 * viewport.Viewport.Height);
            CheckLastRow();
            await window.Clipboard!.SetTextAsync("NaN");
            high.SelectAll();
            high.Paste();
            await WaitForSearchAsync(() => high.Text == "NaN");
            search.Text = "case-34";
            await WaitForSearchAsync(() => status.Text?.Contains("finite number", StringComparison.Ordinal) == true);
            Assert.True(string.IsNullOrEmpty(search.Text));
            Assert.Same(table, items.SelectedItem);
            Assert.Equal("NaN", Cell(799, "High").Text);
            modes.SelectedIndex = 0;
            AuthoringUiFixture.Drain();
            Assert.Equal(1, modes.SelectedIndex);

            Cell(799, "High").Text = "1.5";
            fixture.NavigateTask(8);
            fixture.NavigateTask(0);
            Assert.Same(editor, window.FindControl<ContentControl>("ProcedureEditorHost")!.Content);
            Assert.True(editor.HasLocalEdits);
            var review = editor.FindControl<Button>("ReviewDraft")!;
            AuthoringUiFixture.Click(review);
            Assert.Contains("limit-0", status.Text);
            Assert.Contains("limit-799", status.Text);
            Assert.Same(original, workspace.SelectedProgram);
            Assert.Equal(data.ToJsonString(), File.ReadAllText(file));
            CheckLastRow();
            window.Height -= 60;
            AuthoringUiFixture.Drain();
            CheckLastRow();
            Assert.Same(table, items.SelectedItem);
            Assert.Contains("case-34", editor.FindControl<TextBlock>("ItemPath")!.Text);
            var entry = Assert.IsType<ListBoxItem>(items.ContainerFromItem(table));
            Assert.InRange(entry.TranslatePoint(default, items)!.Value.Y, 0, items.Bounds.Height - entry.Bounds.Height);
            high = Cell(799, "High");
            Assert.True(high.IsFocused);
            high.SelectAll();
            window.KeyTextInput("1.55");
            AuthoringUiFixture.Drain();
            Assert.Equal("1.55", high.Text);

            // Browsing elsewhere in the tree must survive another resize.
            items.ScrollIntoView(0);
            AuthoringUiFixture.Drain();
            var treeScroll = items.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.Equal(0, treeScroll.Offset.Y);
            window.Height -= 20;
            AuthoringUiFixture.Drain();
            Assert.NotNull(items.ContainerFromIndex(0));
            Assert.Equal(0, treeScroll.Offset.Y);
            Assert.True(high.IsFocused);
            high.SelectAll();
            window.KeyTextInput("1.5");
            AuthoringUiFixture.Drain();
            Assert.Equal("1.5", high.Text);

            // Keep the first rows in view when browsing away from the selection during review.
            Assert.True(review.Focus());
            rows.ScrollIntoView(0);
            AuthoringUiFixture.Drain();
            var rowScroll = rows.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.Equal(0, rowScroll.Offset.Y);
            var height = rows.Bounds.Height;
            window.Height -= 20;
            AuthoringUiFixture.Drain();
            Assert.True(rows.Bounds.Height < height);
            Assert.True(review.IsFocused);
            Assert.Equal(799, rows.SelectedIndex);
            Assert.Equal(0, rowScroll.Offset.Y);
            Assert.NotNull(rows.ContainerFromIndex(0));
            AuthoringUiFixture.Click(apply);
            Assert.False(editor.HasLocalEdits, status.Text);
            CheckLimits(1, 1.5);
            workspace.Undo();
            AuthoringUiFixture.Drain();
            CheckLimits(0, 3);
            workspace.Redo();
            AuthoringUiFixture.Drain();
            CheckLimits(1, 1.5);
            Assert.True(workspace.SaveAll().Succeeded);
            criteria[0]!["low"] = 1;
            criteria[799]!["high"] = 1.5;
            Assert.True(JsonNode.DeepEquals(data, JsonNode.Parse(File.ReadAllText(file))));
            workspace.Open(fixture.WorkspaceRoot);
            CheckLimits(1, 1.5);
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

        void CheckLastRow()
        {
            var row = Assert.IsType<ListBoxItem>(rows.ContainerFromIndex(799));
            Assert.InRange(row.TranslatePoint(default, rows)!.Value.Y, 0, rows.Bounds.Height - row.Bounds.Height);
            Assert.InRange(rows.GetRealizedContainers().Count(), 1, 40);
        }

        void CheckLimits(double low, double high)
        {
            var saved = JsonNode.Parse(workspace.SelectedProgram!.ImportedData["tables/routes.json"])!["cases"]![34]!["criteria"]!;
            Assert.Equal(low, (double)saved[0]!["low"]!);
            Assert.Equal(high, (double)saved[799]!["high"]!);
        }

        TextBox Cell(int index, string label)
        {
            return rows.ContainerFromIndex(index)!.GetVisualDescendants().OfType<TextBox>()
                .Single(box => AutomationProperties.GetName(box)?.StartsWith($"{label}, row {index + 1}, limit-{index}", StringComparison.Ordinal) == true);
        }

        void Press(Key key, PhysicalKey physical, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            window.KeyPress(key, modifiers, physical, null);
            window.KeyRelease(key, modifiers, physical, null);
            AuthoringUiFixture.Drain();
        }
    }

    [AvaloniaFact]
    public void Grid_respects_composite_identity_references_types_and_read_only_sessions()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        var plan = new global::OpenTap.TestPlan();
        var root = new GridFixtureStep { Name = "Jobs fixture" };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Suite" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
        const string path = "tables/routes.json";
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, path), """
            {
              "routes":[{"id":"A"},{"id":"B"}],
              "jobs":[
                {"rack":"R","slot":1,"route":"A","enabled":true,"count":4,"levels":[1,2],"order":["A","B"],"other":"retained"},
                {"rack":"R","slot":2,"route":"B","enabled":false,"count":1,"levels":[0],"order":["B"]}
              ]
            }
            """);
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);
        var session = workspace.OpenProcedureEditor();
        ProgramDraft? applied = null;
        var editor = new ProcedureEditorView(draft => applied = draft, () => { });
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor, Width = 920, Height = 580 };
        window.Show();
        try
        {
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            var tree = editor.FindControl<ListBox>("ProcedureEntries")!;
            var table = tree.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Jobs");
            tree.SelectedItem = table;
            AuthoringUiFixture.Drain();
            var rows = editor.FindControl<ListBox>("TableRows")!;
            var apply = editor.FindControl<Button>("ApplyProcedure")!;
            var status = editor.FindControl<TextBlock>("ProcedureStatus")!;
            var first = session.TableRows(table.Item)[0];
            var second = session.TableRows(table.Item)[1];
            var route = session.Items(true, "").Single(row => row.Name == "A");
            Assert.Equal(2, rows.ItemCount);
            var row1Rack = fixture.Control<SelectableTextBlock>("rack, row 1, R / 1, read-only ID", rows);
            var row2Rack = fixture.Control<SelectableTextBlock>("rack, row 2, R / 2, read-only ID", rows);
            Assert.Equal("R", row1Rack.Text);
            Assert.Equal("1", fixture.Control<SelectableTextBlock>("Slot, row 1, R / 1, read-only ID", rows).Text);
            Assert.False(editor.HasLocalEdits);
            // Forward Tab from a focused composite identity cell must enter the same row's first editable column;
            // Shift+Tab must move backward to the previous row's last editable column.
            var pick = fixture.Control<ComboBox>("Route, row 1, R / 1", editor);
            var row2Pick = fixture.Control<ComboBox>("Route, row 2, R / 2", editor);
            Assert.True(row1Rack.Focus());
            AuthoringUiFixture.Drain();
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            window.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            AuthoringUiFixture.Drain();
            Assert.True(pick.IsFocused);
            Assert.True(row2Rack.Focus());
            AuthoringUiFixture.Drain();
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            window.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            AuthoringUiFixture.Drain();
            Assert.True(row2Pick.IsFocused);
            Assert.True(row2Rack.Focus());
            AuthoringUiFixture.Drain();
            window.KeyPress(Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab, null);
            window.KeyRelease(Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab, null);
            AuthoringUiFixture.Drain();
            Assert.True(Box("Order").IsFocused);
            // Shift+Tab from row 0 (identity cell or first editable cell) and Tab from the last editable cell exit the grid cleanly.
            Assert.True(row1Rack.Focus());
            AuthoringUiFixture.Drain();
            window.KeyPress(Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab, null);
            window.KeyRelease(Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab, null);
            AuthoringUiFixture.Drain();
            Assert.False(rows.IsKeyboardFocusWithin);
            Assert.True(pick.Focus());
            AuthoringUiFixture.Drain();
            window.KeyPress(Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab, null);
            window.KeyRelease(Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab, null);
            AuthoringUiFixture.Drain();
            Assert.False(rows.IsKeyboardFocusWithin);
            var row2Order = rows.ContainerFromIndex(1)!.GetVisualDescendants().OfType<TextBox>()
                .Single(box => AutomationProperties.GetName(box)?.StartsWith("Order, row 2, R / 2", StringComparison.Ordinal) == true);
            Assert.True(row2Order.Focus());
            AuthoringUiFixture.Drain();
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            window.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            AuthoringUiFixture.Drain();
            Assert.False(rows.IsKeyboardFocusWithin);

            _ = Assert.Throws<InvalidDataException>(() => session.SetTableFields(table.Item,
                new Dictionary<(string, string), string> { [(first.Id, "slot")] = "2" }));
            _ = Assert.Throws<InvalidDataException>(() => session.SetTableFields(table.Item,
                new Dictionary<(string, string), string> { [(route.Id, "count")] = "22" }));
            Assert.Equal(["A", "B"], pick.Items.Cast<object>().Select(option => option.ToString()));
            pick.SelectedIndex = 1;
            fixture.Control<CheckBox>("Enabled, row 1, R / 1", editor).IsChecked = false;
            Box("Levels").Text = "2, 3.5";
            window.Width = 1440;
            AuthoringUiFixture.Drain();
            var order = Box("Order");
            Assert.True(order.Focus());
            order.SelectAll();
            var longList = string.Join(", ", Enumerable.Repeat("B, A", 12));
            window.KeyTextInput(longList);
            AuthoringUiFixture.Drain();
            var viewport = Assert.Single(order.GetVisualDescendants().OfType<ScrollViewer>());
            Assert.Equal(longList, order.Text);
            Assert.True(viewport.Offset.X > 0);

            var strip = editor.FindControl<ScrollViewer>("TableScroll")!;
            window.Width = 920;
            AuthoringUiFixture.Drain();
            Assert.True(order.IsFocused);
            Assert.InRange(Avalonia.VisualExtensions.TranslatePoint(order, default, strip)!.Value.X, 0, strip.Bounds.Width - order.Bounds.Width);

            // Deliberately browsing the ID columns should survive a further shrink.
            strip.Offset = default;
            AuthoringUiFixture.Drain();
            window.Width = 900;
            AuthoringUiFixture.Drain();
            Assert.True(order.IsFocused);
            Assert.Equal(0, strip.Offset.X);

            window.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, null);
            window.KeyRelease(Key.Home, RawInputModifiers.None, PhysicalKey.Home, null);
            AuthoringUiFixture.Drain();
            Assert.Equal(0, order.CaretIndex);
            Assert.Equal(0, viewport.Offset.X);

            Box("Order").Text = "B, missing";
            fixture.Control<TextBox>("Count, row 2, R / 2", editor).Text = "1.5";
            Assert.True(editor.HasLocalEdits);
            AuthoringUiFixture.Click(apply);
            Assert.Contains("missing", status.Text);
            Assert.True(Box("Order").IsFocused);
            Assert.True(editor.FindControl<ScrollViewer>("TableScroll")!.Offset.X > 0);
            Box("Order").Text = "B, A";
            AuthoringUiFixture.Click(apply);
            Assert.Contains("integer", status.Text);
            Assert.Null(applied);
            Assert.False(session.HasChanges);
            Assert.Equal("A", session.Fields(first).Single(field => field.Definition.Key == "route").Value);
            Assert.Equal("1", session.Fields(second).Single(field => field.Definition.Key == "count").Value);
            Assert.Equal(1, session.IndexBuildCount);

            fixture.Control<TextBox>("Count, row 2, R / 2", editor).Text = "5";
            AuthoringUiFixture.Click(apply);
            Assert.NotNull(applied);
            var result = JsonNode.Parse(applied.ImportedData[path])!["jobs"]!;
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
                {"rack":"R","slot":1,"route":"B","enabled":false,"count":4,"levels":[2,3.5],"order":["B","A"],"other":"retained"}
                """), result[0]));
            Assert.Equal(5, (int)result[1]!["count"]!);
            Assert.Equal("B", session.Fields(first).Single(field => field.Definition.Key == "route").Value);
            Assert.Equal(2, session.IndexBuildCount);

            editor.LoadSession(workspace.OpenProcedureEditor(), null, false);
            AuthoringUiFixture.Drain();
            Assert.Equal(2, rows.ItemCount);
            Assert.Equal("A", fixture.Control<SelectableTextBlock>("Route, row 1, R / 1", rows).Text);
            Assert.Empty(rows.GetVisualDescendants().OfType<TextBox>());
            Assert.Empty(rows.GetVisualDescendants().OfType<ComboBox>());
            Assert.Empty(rows.GetVisualDescendants().OfType<CheckBox>());
            Assert.False(apply.IsVisible);
            Assert.False(editor.HasLocalEdits);

            TextBox Box(string label)
            {
                return rows.ContainerFromIndex(0)!.GetVisualDescendants().OfType<TextBox>()
                    .Single(box => AutomationProperties.GetName(box)?.StartsWith($"{label}, row 1, R / 1", StringComparison.Ordinal) == true);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("root-field", "jobs", "count")]
    [InlineData("root-identity", "jobs", "slot")]
    [InlineData("nested-field", "steps", "limit")]
    [InlineData("nested-identity", "steps", "index")]
    [InlineData("child-field", "jobs", "steps")]
    [InlineData("child-identity", "jobs", "steps")]
    [InlineData("header-duplicate", "tables/routes.json", "strict")]
    [InlineData("header-table", "tables/routes.json", "jobs")]
    public void Duplicate_table_field_or_identity_keys_fall_back_to_inspection(string kind, string expectedScope, string expectedKey)
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        var plan = new global::OpenTap.TestPlan();
        var root = new DuplicateSchemaKeyFixtureStep { Name = "Duplicate schema fixture", Variant = kind };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Suite" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
        const string path = "tables/routes.json";
        var initialJson = """{"strict":true,"jobs":[{"rack":"R","slot":1,"count":4,"steps":[{"index":1,"limit":2.5}]}]}""";
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, path), initialJson);
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);
        var originalDraft = workspace.SelectedProgram;

        var session = workspace.OpenProcedureEditor();
        Assert.False(session.CanEdit);
        Assert.NotNull(session.InspectionReason);
        Assert.Contains(expectedScope, session.InspectionReason, StringComparison.Ordinal);
        Assert.Contains(expectedKey, session.InspectionReason, StringComparison.Ordinal);
        Assert.NotEmpty(session.Steps());
        ProgramDraft? applied = null;
        var editor = new ProcedureEditorView(draft => applied = draft, () => { });
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor, Width = 920, Height = 580 };
        window.Show();
        try
        {
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            AuthoringUiFixture.Drain();
            Assert.False(editor.HasLocalEdits);
        }
        finally { window.Close(); }
        Assert.Null(applied);
        Assert.False(session.HasChanges);
        Assert.Same(originalDraft, workspace.SelectedProgram);
        Assert.Equal(initialJson, File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)));
    }

    [AvaloniaFact]
    public void Valid_disjoint_header_fields_coexist_with_root_table_grid()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        var plan = new global::OpenTap.TestPlan();
        var root = new DuplicateSchemaKeyFixtureStep { Name = "Disjoint header fixture", Variant = "header-valid" };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Suite" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
        const string path = "tables/routes.json";
        var initialJson = """{"strict":true,"jobs":[{"rack":"R","slot":1,"count":4}]}""";
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, path), initialJson);
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);

        var session = workspace.OpenProcedureEditor();
        Assert.True(session.CanEdit);
        ProgramDraft? applied = null;
        var editor = new ProcedureEditorView(draft => applied = draft, () => { });
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor, Width = 920, Height = 580 };
        window.Show();
        try
        {
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            var tree = editor.FindControl<ListBox>("ProcedureEntries")!;
            tree.SelectedItem = tree.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Configuration");
            AuthoringUiFixture.Drain();
            tree.SelectedItem = tree.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Jobs");
            AuthoringUiFixture.Drain();
            Assert.False(session.HasChanges);
            var rows = editor.FindControl<ListBox>("TableRows")!;
            Assert.Equal(1, rows.ItemCount);
            var count = rows.ContainerFromIndex(0)!.GetVisualDescendants().OfType<TextBox>()
                .Single(box => AutomationProperties.GetName(box)?.StartsWith("Count, row 1, R / 1", StringComparison.Ordinal) == true);
            count.Text = "9";
            AuthoringUiFixture.Click(editor.FindControl<Button>("ApplyProcedure")!);
            Assert.NotNull(applied);
            var parsed = JsonNode.Parse(applied.ImportedData[path])!;
            Assert.True((bool)parsed["strict"]!);
            Assert.Equal(9, (int)parsed["jobs"]![0]!["count"]!);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Grid_bounds_reference_list_help_text_for_large_reference_tables()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        var plan = new global::OpenTap.TestPlan();
        var root = new GridFixtureStep { Name = "Large reference fixture" };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Suite" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
        const string path = "tables/routes.json";
        var routeItems = string.Join(",", Enumerable.Range(0, 60).Select(i => $$"""{"id":"R{{i}}"}"""));
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, path), $$"""
            {
              "routes":[{{routeItems}}],
              "jobs":[{"rack":"R","slot":1,"route":"R0","enabled":true,"count":1,"levels":[0],"order":["R0"]}]
            }
            """);
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);
        var session = workspace.OpenProcedureEditor();
        var editor = new ProcedureEditorView(_ => { }, () => { });
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor, Width = 920, Height = 580 };
        window.Show();
        try
        {
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            var tree = editor.FindControl<ListBox>("ProcedureEntries")!;
            tree.SelectedItem = tree.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Jobs");
            AuthoringUiFixture.Drain();
            var rows = editor.FindControl<ListBox>("TableRows")!;
            var order = rows.ContainerFromIndex(0)!.GetVisualDescendants().OfType<TextBox>()
                .Single(box => AutomationProperties.GetName(box)?.StartsWith("Order, row 1, R / 1", StringComparison.Ordinal) == true);
            var help = AutomationProperties.GetHelpText(order) ?? "";
            Assert.Contains("Available (60):", help, StringComparison.Ordinal);
            Assert.Contains("+40 more", help, StringComparison.Ordinal);
            Assert.DoesNotContain("R59", help, StringComparison.Ordinal);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Grid_rejects_separator_only_input_for_required_lists()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        var plan = new global::OpenTap.TestPlan();
        var root = new GridFixtureStep { Name = "Required list fixture" };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Suite" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
        const string path = "tables/routes.json";
        var initialJson = """{"routes":[{"id":"A"},{"id":"B"}],"jobs":[{"rack":"R","slot":1,"route":"A","enabled":true,"count":4,"levels":[1],"order":["A"]}]}""";
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, path), initialJson);
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);
        var session = workspace.OpenProcedureEditor();
        ProgramDraft? applied = null;
        var editor = new ProcedureEditorView(draft => applied = draft, () => { });
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor, Width = 920, Height = 580 };
        window.Show();
        try
        {
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            var tree = editor.FindControl<ListBox>("ProcedureEntries")!;
            var table = tree.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Jobs");
            tree.SelectedItem = table;
            AuthoringUiFixture.Drain();
            var rows = editor.FindControl<ListBox>("TableRows")!;
            var apply = editor.FindControl<Button>("ApplyProcedure")!;
            var status = editor.FindControl<TextBlock>("ProcedureStatus")!;
            var first = session.TableRows(table.Item)[0];

            Box("Count").Text = "7";
            Box("Order").Text = ", ,";
            Assert.True(editor.HasLocalEdits);
            AuthoringUiFixture.Click(apply);
            Assert.Contains("Enter Order", status.Text, StringComparison.Ordinal);
            Assert.True(Box("Order").IsFocused);
            Assert.Null(applied);
            Assert.False(session.HasChanges);
            Assert.True(editor.HasLocalEdits);
            Assert.Equal("4", session.Fields(first).Single(field => field.Definition.Key == "count").Value);
            Assert.Equal("A", session.Fields(first).Single(field => field.Definition.Key == "order").Value);
            Assert.Equal(1, session.IndexBuildCount);
            Assert.Equal(initialJson, File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)));

            Box("Order").Text = "B";
            Box("Levels").Text = ", ,";
            AuthoringUiFixture.Click(apply);
            Assert.Contains("Enter Levels", status.Text, StringComparison.Ordinal);
            Assert.True(Box("Levels").IsFocused);
            Assert.Null(applied);
            Assert.False(session.HasChanges);
            Assert.True(editor.HasLocalEdits);
            Assert.Equal(1, session.IndexBuildCount);
            Assert.Equal(initialJson, File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)));

            Box("Levels").Text = "1.5, 2.5";
            AuthoringUiFixture.Click(apply);
            Assert.NotNull(applied);
            var row = JsonNode.Parse(applied.ImportedData[path])!["jobs"]![0]!;
            Assert.Equal(7, (int)row["count"]!);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[1.5, 2.5]"), row["levels"]));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""["B"]"""), row["order"]));

            TextBox Box(string label)
            {
                return rows.ContainerFromIndex(0)!.GetVisualDescendants().OfType<TextBox>()
                    .Single(box => AutomationProperties.GetName(box)?.StartsWith($"{label}, row 1, R / 1", StringComparison.Ordinal) == true);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Grid_rejects_ambiguous_reference_list_edits_while_preserving_ordinary_edits_through_review_apply_and_save()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        var plan = new global::OpenTap.TestPlan();
        var root = new GridFixtureStep { Name = "Ambiguous reference list fixture" };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Suite" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
        const string path = "tables/routes.json";
        var initialJson = """{"routes":[{"id":"A"},{"id":"A "},{"id":"B"},{"id":"C"},{"id":"D,E"}],"jobs":[{"rack":"R","slot":1,"route":"B","enabled":true,"count":4,"levels":[1],"order":["A ","B"]},{"rack":"R","slot":2,"route":"B","enabled":true,"count":2,"levels":[1],"order":["D,E","B"]},{"rack":"R","slot":3,"route":"B","enabled":true,"count":1,"levels":[1],"order":["B","C"]}]}""";
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, path), initialJson);
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);
        var session = workspace.OpenProcedureEditor();
        ProgramDraft? applied = null;
        var editor = new ProcedureEditorView(draft => applied = draft, () => { });
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor, Width = 920, Height = 580 };
        window.Show();
        try
        {
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            var tree = editor.FindControl<ListBox>("ProcedureEntries")!;
            var table = tree.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Jobs");
            tree.SelectedItem = table;
            AuthoringUiFixture.Drain();
            var rows = editor.FindControl<ListBox>("TableRows")!;
            var review = editor.FindControl<Button>("ReviewDraft")!;
            var apply = editor.FindControl<Button>("ApplyProcedure")!;
            var status = editor.FindControl<TextBlock>("ProcedureStatus")!;
            var tableRows = session.TableRows(table.Item);

            // Stage a second valid pending edit on row 3 alongside an ambiguous trailing-whitespace reference edit on row 1.
            RowBox(2, "Count").Text = "7";
            RowBox(0, "Order").Text = "A , C";
            Assert.True(editor.HasLocalEdits);
            AuthoringUiFixture.Click(review);
            Assert.Contains("leading/trailing whitespace", status.Text, StringComparison.Ordinal);
            Assert.True(RowBox(0, "Order").IsFocused);
            Assert.False(session.HasChanges);
            Assert.True(editor.HasLocalEdits);
            Assert.Equal("1", session.Fields(tableRows[2]).Single(field => field.Definition.Key == "count").Value);
            Assert.Equal(1, session.IndexBuildCount);

            AuthoringUiFixture.Click(apply);
            Assert.Contains("leading/trailing whitespace", status.Text, StringComparison.Ordinal);
            Assert.Null(applied);
            Assert.False(session.HasChanges);
            Assert.Equal(initialJson, File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)));
            RowBox(0, "Order").Text = "A , B";

            // Embedded comma in an existing reference ID must also be rejected atomically without losing row 3's pending edit.
            RowBox(1, "Order").Text = "D,E, C";
            AuthoringUiFixture.Click(apply);
            Assert.Contains("comma or leading/trailing whitespace", status.Text, StringComparison.Ordinal);
            Assert.True(RowBox(1, "Order").IsFocused);
            Assert.Null(applied);
            Assert.False(session.HasChanges);
            Assert.Equal("7", RowBox(2, "Count").Text);
            RowBox(1, "Order").Text = "D,E, B";

            // Entering a target whose trimmed form collides with a whitespace-padded ID in the reference table must also fail closed.
            RowBox(2, "Order").Text = "A, C";
            AuthoringUiFixture.Click(apply);
            Assert.Contains("'A '", status.Text, StringComparison.Ordinal);
            Assert.True(RowBox(2, "Order").IsFocused);
            Assert.Null(applied);
            Assert.False(session.HasChanges);

            // Ordinary unambiguous reference edits + the second valid pending edit succeed through Review, Apply, Save, and reopen.
            RowBox(2, "Order").Text = "C, B";
            AuthoringUiFixture.Click(review);
            Assert.True(session.HasChanges);
            AuthoringUiFixture.Click(apply);
            Assert.NotNull(applied);
            workspace.ApplyProcedureEdit(workspace.SelectedProgram!, applied);
            Assert.True(workspace.SaveAll().Succeeded);

            var savedText = File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path));
            var savedJobs = JsonNode.Parse(savedText)!["jobs"]!;
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""["A ","B"]"""), savedJobs[0]!["order"]));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""["D,E","B"]"""), savedJobs[1]!["order"]));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""["C","B"]"""), savedJobs[2]!["order"]));
            Assert.Equal(7, (int)savedJobs[2]!["count"]!);

            workspace.Open(fixture.WorkspaceRoot);
            var reopened = workspace.OpenProcedureEditor();
            var reopenedJobs = reopened.TableRows(reopened.Items(true, "").Single(item => item.Name == "Jobs"));
            Assert.Equal("A , B", reopened.Fields(reopenedJobs[0]).Single(field => field.Definition.Key == "order").Value);
            Assert.Equal("D,E, B", reopened.Fields(reopenedJobs[1]).Single(field => field.Definition.Key == "order").Value);
            Assert.Equal("C, B", reopened.Fields(reopenedJobs[2]).Single(field => field.Definition.Key == "order").Value);
            Assert.Equal("7", reopened.Fields(reopenedJobs[2]).Single(field => field.Definition.Key == "count").Value);

            TextBox RowBox(int rowIndex, string label)
            {
                return rows.ContainerFromIndex(rowIndex)!.GetVisualDescendants().OfType<TextBox>()
                    .Single(box => AutomationProperties.GetName(box)?.StartsWith($"{label}, row {rowIndex + 1}, R / {rowIndex + 1}", StringComparison.Ordinal) == true);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Grid_rejects_ambiguous_multipart_comma_choice_while_allowing_reversed_order()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        var plan = new global::OpenTap.TestPlan();
        var root = new GridFixtureStep { Name = "Multipart comma choice fixture" };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Suite" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
        const string path = "tables/routes.json";
        var initialJson = """{"routes":[{"id":"A"},{"id":"B"},{"id":"D"},{"id":"E"},{"id":"D,E"}],"jobs":[{"rack":"R","slot":1,"route":"B","enabled":true,"count":1,"levels":[1],"order":["A","B"]}]}""";
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, path), initialJson);
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);
        var session = workspace.OpenProcedureEditor();
        ProgramDraft? applied = null;
        var editor = new ProcedureEditorView(draft => applied = draft, () => { });
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor, Width = 920, Height = 580 };
        window.Show();
        try
        {
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            var tree = editor.FindControl<ListBox>("ProcedureEntries")!;
            tree.SelectedItem = tree.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Jobs");
            AuthoringUiFixture.Drain();
            var rows = editor.FindControl<ListBox>("TableRows")!;
            var apply = editor.FindControl<Button>("ApplyProcedure")!;
            var status = editor.FindControl<TextBlock>("ProcedureStatus")!;
            var order = rows.ContainerFromIndex(0)!.GetVisualDescendants().OfType<TextBox>()
                .Single(box => AutomationProperties.GetName(box)?.StartsWith("Order, row 1, R / 1", StringComparison.Ordinal) == true);

            order.Text = "D, E";
            AuthoringUiFixture.Click(apply);
            Assert.Contains("'D,E'", status.Text, StringComparison.Ordinal);
            Assert.True(order.IsFocused);
            Assert.Null(applied);
            Assert.False(session.HasChanges);
            Assert.Equal(initialJson, File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)));

            order.Text = "E, D";
            AuthoringUiFixture.Click(apply);
            Assert.NotNull(applied);
            var savedOrder = JsonNode.Parse(applied.ImportedData[path])!["jobs"]![0]!["order"]!;
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""["E","D"]"""), savedOrder));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Grid_rejects_whitespace_only_reference_choice_on_empty_segment()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        var plan = new global::OpenTap.TestPlan();
        var root = new GridFixtureStep { Name = "Whitespace choice fixture" };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Suite" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
        const string path = "tables/routes.json";
        var initialJson = """{"routes":[{"id":"A"},{"id":"B"},{"id":" "}],"jobs":[{"rack":"R","slot":1,"route":"B","enabled":true,"count":1,"levels":[1],"order":["A","B"]}]}""";
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, path), initialJson);
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);
        var session = workspace.OpenProcedureEditor();
        var table = session.Items(true, "").Single(item => item.Name == "Jobs");
        var first = session.TableRows(table)[0];

        var error = Assert.Throws<ProcedureCellException>(() => session.SetTableFields(table,
            new Dictionary<(string, string), string> { [(first.Id, "order")] = "A, , B" }));
        Assert.Contains("without empty items between commas", error.Message, StringComparison.Ordinal);
        Assert.False(session.HasChanges);
        Assert.Equal(initialJson, File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)));
    }

    [AvaloniaFact]
    public void Single_row_form_rejects_ambiguous_reference_list_edits()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        var plan = new global::OpenTap.TestPlan();
        var root = new GridFixtureStep { Name = "Single row reference list fixture" };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Suite" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
        const string path = "tables/routes.json";
        var initialJson = """{"routes":[{"id":"A"},{"id":"A "},{"id":"B"},{"id":"C"}],"jobs":[{"rack":"R","slot":1,"route":"B","enabled":true,"count":4,"levels":[1],"order":["A ","B"]}]}""";
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, path), initialJson);
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);
        var session = workspace.OpenProcedureEditor();
        var table = session.Items(true, "").Single(item => item.Name == "Jobs");
        var first = session.TableRows(table)[0];

        var error = Assert.Throws<InvalidDataException>(() => session.SetFields(first,
            new Dictionary<string, string> { ["order"] = "A , C" }));
        Assert.Contains("comma or leading/trailing whitespace", error.Message, StringComparison.Ordinal);
        Assert.False(session.HasChanges);
        Assert.Equal("A , B", session.Fields(first).Single(field => field.Definition.Key == "order").Value);
        Assert.Equal(initialJson, File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)));
    }

    [AvaloniaFact]
    public void Grid_quotes_special_ids_in_reference_list_hint()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        var plan = new global::OpenTap.TestPlan();
        var root = new GridFixtureStep { Name = "Quoted hint fixture" };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Suite" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
        const string path = "tables/routes.json";
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, path),
            """{"routes":[{"id":"A"},{"id":"A "},{"id":"D,E"}],"jobs":[{"rack":"R","slot":1,"route":"A","enabled":true,"count":1,"levels":[1],"order":["A"]}]}""");
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);
        var session = workspace.OpenProcedureEditor();
        var editor = new ProcedureEditorView(_ => { }, () => { });
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor, Width = 920, Height = 580 };
        window.Show();
        try
        {
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            var tree = editor.FindControl<ListBox>("ProcedureEntries")!;
            tree.SelectedItem = tree.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Jobs");
            AuthoringUiFixture.Drain();
            var rows = editor.FindControl<ListBox>("TableRows")!;
            var order = rows.ContainerFromIndex(0)!.GetVisualDescendants().OfType<TextBox>()
                .Single(box => AutomationProperties.GetName(box)?.StartsWith("Order, row 1, R / 1", StringComparison.Ordinal) == true);
            var help = AutomationProperties.GetHelpText(order) ?? "";
            Assert.Contains("'A '", help, StringComparison.Ordinal);
            Assert.Contains("'D,E'", help, StringComparison.Ordinal);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Add_row_rejects_ambiguous_reference_list_inputs_and_preserves_form()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        var plan = new global::OpenTap.TestPlan();
        var root = new GridFixtureStep { Name = "Add row reference list fixture" };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Suite" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
        const string path = "tables/routes.json";
        var initialJson = """{"routes":[{"id":"A"},{"id":"A "},{"id":"B"},{"id":"D"},{"id":"E"},{"id":"D,E"}],"jobs":[{"rack":"R","slot":1,"route":"B","enabled":true,"count":4,"levels":[1],"order":["B"]}]}""";
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, path), initialJson);
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);
        var originalDraft = workspace.SelectedProgram;
        var session = workspace.OpenProcedureEditor();
        ProgramDraft? applied = null;
        var editor = new ProcedureEditorView(draft => applied = draft, () => { });
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor, Width = 920, Height = 580 };
        window.Show();
        try
        {
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            var tree = editor.FindControl<ListBox>("ProcedureEntries")!;
            var table = tree.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Jobs");
            tree.SelectedItem = table;
            AuthoringUiFixture.Drain();

            AuthoringUiFixture.Click(editor.FindControl<Button>("AddItem")!);
            var form = editor.FindControl<StackPanel>("StructureForm")!;
            var formFields = editor.FindControl<StackPanel>("StructureFields")!;
            var formError = editor.FindControl<TextBlock>("StructureError")!;
            var confirm = editor.FindControl<Button>("ConfirmStructure")!;
            Assert.True(form.IsVisible);
            var formHints = string.Join(" ", formFields.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text));
            Assert.Contains("'A '", formHints, StringComparison.Ordinal);
            Assert.Contains("'D,E'", formHints, StringComparison.Ordinal);

            var routePicker = formFields.GetVisualDescendants().OfType<ComboBox>()
                .Single(box => string.Equals(AutomationProperties.GetName(box), "Route", StringComparison.Ordinal));
            routePicker.SelectedItem = routePicker.Items.Cast<object>().Single(option => option.ToString() == "B");
            FieldBox("rack").Text = "R";
            FieldBox("Slot").Text = "9";
            FieldBox("Count").Text = "3";
            FieldBox("Levels").Text = "1";
            FieldBox("Order").Text = "A , B";
            AuthoringUiFixture.Click(confirm);
            Assert.True(form.IsVisible);
            Assert.True(formError.IsVisible);
            Assert.Contains("'A '", formError.Text, StringComparison.Ordinal);
            Assert.Equal("R", FieldBox("rack").Text);
            Assert.Equal("A , B", FieldBox("Order").Text);
            Assert.False(session.HasChanges);
            Assert.Same(originalDraft, workspace.SelectedProgram);
            Assert.Equal(initialJson, File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)));

            FieldBox("Order").Text = "D, E";
            AuthoringUiFixture.Click(confirm);
            Assert.True(form.IsVisible);
            Assert.Contains("'D,E'", formError.Text, StringComparison.Ordinal);
            Assert.False(session.HasChanges);
            Assert.Equal(initialJson, File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)));

            FieldBox("Order").Text = "B";
            AuthoringUiFixture.Click(confirm);
            Assert.False(form.IsVisible);
            Assert.True(session.HasChanges);
            AuthoringUiFixture.Click(editor.FindControl<Button>("ApplyProcedure")!);
            Assert.NotNull(applied);
            workspace.ApplyProcedureEdit(workspace.SelectedProgram!, applied);
            Assert.True(workspace.SaveAll().Succeeded);

            workspace.Open(fixture.WorkspaceRoot);
            var reopened = workspace.OpenProcedureEditor();
            var reopenedJobs = reopened.TableRows(reopened.Items(true, "").Single(item => item.Name == "Jobs"));
            Assert.Equal(2, reopenedJobs.Count);
            Assert.Equal("B", reopened.Fields(reopenedJobs[1]).Single(field => field.Definition.Key == "order").Value);

            TextBox FieldBox(string name)
            {
                return formFields.GetVisualDescendants().OfType<TextBox>()
                    .Single(box => string.Equals(AutomationProperties.GetName(box), name, StringComparison.Ordinal));
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Grid_rejects_lossy_unrestricted_text_list_edits()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        var plan = new global::OpenTap.TestPlan();
        var root = new GenericListAndOptionalRefFixtureStep { Name = "Unrestricted TextList fixture" };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Suite" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
        const string path = "tables/routes.json";
        var initialJson = """{"routes":[{"id":"B"}],"jobs":[{"rack":"R","slot":1,"route":"B","count":4,"tags":["North, West","X"]},{"rack":"R","slot":2,"route":"B","count":2,"tags":["","X"]},{"rack":"R","slot":3,"route":"B","count":1,"tags":["Alpha","Beta"]}]}""";
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, path), initialJson);
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);
        var session = workspace.OpenProcedureEditor();
        ProgramDraft? applied = null;
        var editor = new ProcedureEditorView(draft => applied = draft, () => { });
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor, Width = 920, Height = 580 };
        window.Show();
        try
        {
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            var tree = editor.FindControl<ListBox>("ProcedureEntries")!;
            tree.SelectedItem = tree.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Jobs");
            AuthoringUiFixture.Drain();
            var rows = editor.FindControl<ListBox>("TableRows")!;
            var apply = editor.FindControl<Button>("ApplyProcedure")!;
            var status = editor.FindControl<TextBlock>("ProcedureStatus")!;

            RowBox(2, "Count").Text = "9";
            RowBox(0, "Tags").Text = "North, West, Y";
            AuthoringUiFixture.Click(apply);
            Assert.Contains("empty or contains a comma", status.Text, StringComparison.Ordinal);
            Assert.True(RowBox(0, "Tags").IsFocused);
            Assert.Null(applied);
            Assert.False(session.HasChanges);
            Assert.Equal(initialJson, File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)));
            RowBox(0, "Tags").Text = "North, West, X";

            RowBox(1, "Tags").Text = ", Y";
            AuthoringUiFixture.Click(apply);
            Assert.Contains("empty or contains a comma", status.Text, StringComparison.Ordinal);
            Assert.True(RowBox(1, "Tags").IsFocused);
            Assert.Null(applied);
            Assert.False(session.HasChanges);
            Assert.Equal("9", RowBox(2, "Count").Text);
            RowBox(1, "Tags").Text = ", X";

            RowBox(2, "Tags").Text = "Gamma, Beta";
            AuthoringUiFixture.Click(apply);
            Assert.NotNull(applied);
            workspace.ApplyProcedureEdit(workspace.SelectedProgram!, applied);
            Assert.True(workspace.SaveAll().Succeeded);

            var savedJobs = JsonNode.Parse(File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)))!["jobs"]!;
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""["North, West","X"]"""), savedJobs[0]!["tags"]));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""["","X"]"""), savedJobs[1]!["tags"]));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""["Gamma","Beta"]"""), savedJobs[2]!["tags"]));
            Assert.Equal(9, (int)savedJobs[2]!["count"]!);

            TextBox RowBox(int rowIndex, string label)
            {
                return rows.ContainerFromIndex(rowIndex)!.GetVisualDescendants().OfType<TextBox>()
                    .Single(box => AutomationProperties.GetName(box)?.StartsWith($"{label}, row {rowIndex + 1}, R / {rowIndex + 1}", StringComparison.Ordinal) == true);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Optional_reference_picker_distinguishes_clear_from_literal_None_id()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        var plan = new global::OpenTap.TestPlan();
        var root = new GenericListAndOptionalRefFixtureStep { Name = "Optional None reference fixture" };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Suite" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
        const string path = "tables/routes.json";
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, path),
            """{"routes":[{"id":"None"},{"id":"B"}],"jobs":[{"rack":"R","slot":1,"route":"B","count":1,"tags":["Alpha"]}]}""");
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);
        var session = workspace.OpenProcedureEditor();
        ProgramDraft? applied = null;
        var editor = new ProcedureEditorView(draft => applied = draft, () => { });
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor, Width = 920, Height = 580 };
        window.Show();
        try
        {
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            var tree = editor.FindControl<ListBox>("ProcedureEntries")!;
            tree.SelectedItem = tree.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Jobs");
            AuthoringUiFixture.Drain();
            var rows = editor.FindControl<ListBox>("TableRows")!;
            var picker = rows.ContainerFromIndex(0)!.GetVisualDescendants().OfType<ComboBox>()
                .Single(box => AutomationProperties.GetName(box)?.StartsWith("Route, row 1, R / 1", StringComparison.Ordinal) == true);
            var options = picker.Items.Cast<object>().ToArray();
            var labels = options.Select(option => option.ToString()!).ToArray();
            Assert.Equal(labels.Length, labels.Distinct(StringComparer.Ordinal).Count());
            Assert.Contains("None", labels);
            Assert.Contains("(Clear — none)", labels);

            picker.SelectedItem = options.Single(option => option.ToString() == "None");
            AuthoringUiFixture.Drain();
            AuthoringUiFixture.Click(editor.FindControl<Button>("ApplyProcedure")!);
            Assert.NotNull(applied);
            workspace.ApplyProcedureEdit(workspace.SelectedProgram!, applied);
            Assert.True(workspace.SaveAll().Succeeded);
            var afterLiteral = JsonNode.Parse(File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)))!["jobs"]![0]!["route"];
            Assert.Equal("None", afterLiteral?.GetValue<string>());

            workspace.Open(fixture.WorkspaceRoot);
            var reopened = workspace.OpenProcedureEditor();
            applied = null;
            editor.LoadSession(reopened, null, true);
            AuthoringUiFixture.Drain();
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            tree.SelectedItem = tree.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Jobs");
            AuthoringUiFixture.Drain();
            picker = rows.ContainerFromIndex(0)!.GetVisualDescendants().OfType<ComboBox>()
                .Single(box => AutomationProperties.GetName(box)?.StartsWith("Route, row 1, R / 1", StringComparison.Ordinal) == true);
            Assert.Equal("None", picker.SelectedItem?.ToString());
            options = [.. picker.Items.Cast<object>()];
            picker.SelectedItem = options.Single(option => option.ToString() == "(Clear — none)");
            AuthoringUiFixture.Drain();
            AuthoringUiFixture.Click(editor.FindControl<Button>("ApplyProcedure")!);
            Assert.NotNull(applied);
            workspace.ApplyProcedureEdit(workspace.SelectedProgram!, applied);
            Assert.True(workspace.SaveAll().Succeeded);
            var afterClear = JsonNode.Parse(File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)))!["jobs"]![0]!["route"];
            Assert.Null(afterClear);

            workspace.Open(fixture.WorkspaceRoot);
            var reopenedCleared = workspace.OpenProcedureEditor();
            var clearedRow = reopenedCleared.TableRows(reopenedCleared.Items(true, "").Single(item => item.Name == "Jobs"))[0];
            Assert.Equal("", reopenedCleared.Fields(clearedRow).Single(field => field.Definition.Key == "route").Value);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Grid_single_row_and_add_row_reject_empty_comma_segments_for_unrestricted_and_referenced_lists()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        var plan = new global::OpenTap.TestPlan();
        var root = new GenericListAndOptionalRefFixtureStep { Name = "Empty segment fixture" };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Suite" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
        const string path = "tables/routes.json";
        var initialJson = """{"routes":[{"id":"A"},{"id":"B"}],"jobs":[{"rack":"R","slot":1,"route":"B","count":4,"tags":["Alpha","Beta"],"order":["A","B"]}]}""";
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, path), initialJson);
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);
        var session = workspace.OpenProcedureEditor();
        ProgramDraft? applied = null;
        var editor = new ProcedureEditorView(draft => applied = draft, () => { });
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor, Width = 920, Height = 580 };
        window.Show();
        try
        {
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            var tree = editor.FindControl<ListBox>("ProcedureEntries")!;
            var table = tree.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Jobs");
            tree.SelectedItem = table;
            AuthoringUiFixture.Drain();
            var rows = editor.FindControl<ListBox>("TableRows")!;
            var apply = editor.FindControl<Button>("ApplyProcedure")!;
            var status = editor.FindControl<TextBlock>("ProcedureStatus")!;
            var first = session.TableRows(table.Item)[0];

            // 1. Grid unrestricted TextList rejects Alpha,,Beta while preserving pending edits and JSON.
            Box("Count").Text = "9";
            Box("Tags").Text = "Alpha,,Beta";
            AuthoringUiFixture.Click(apply);
            Assert.Contains("without empty items between commas", status.Text, StringComparison.Ordinal);
            Assert.True(Box("Tags").IsFocused);
            Assert.Null(applied);
            Assert.False(session.HasChanges);
            Assert.Equal("9", Box("Count").Text);
            Assert.Equal(initialJson, File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)));
            Box("Tags").Text = "Alpha, Beta";

            // 2. Grid ordinary referenced TextList rejects A, ,B.
            Box("Order").Text = "A, ,B";
            AuthoringUiFixture.Click(apply);
            Assert.Contains("without empty items between commas", status.Text, StringComparison.Ordinal);
            Assert.True(Box("Order").IsFocused);
            Assert.Null(applied);
            Assert.False(session.HasChanges);
            Assert.Equal(initialJson, File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)));

            // 3. Single-row SetFields rejects empty segments on unrestricted, referenced, and numeric lists.
            _ = Assert.Throws<InvalidDataException>(() => session.SetFields(first,
                new Dictionary<string, string> { ["tags"] = "Alpha,,Beta" }));
            _ = Assert.Throws<InvalidDataException>(() => session.SetFields(first,
                new Dictionary<string, string> { ["order"] = "A, ,B" }));
            _ = Assert.Throws<InvalidDataException>(() => session.SetFields(first,
                new Dictionary<string, string> { ["levels"] = "1,,2" }));
            _ = Assert.Throws<InvalidDataException>(() => session.SetFields(first,
                new Dictionary<string, string> { ["levels"] = "1, 2," }));
            Assert.False(session.HasChanges);

            // 4. AddData rejects empty segments on unrestricted, referenced, and numeric lists.
            _ = Assert.Throws<InvalidDataException>(() => session.AddData(table.Item,
                new Dictionary<string, string> { ["rack"] = "R", ["slot"] = "2", ["route"] = "B", ["count"] = "1", ["tags"] = "Alpha,,Beta", ["order"] = "A, B" }));
            _ = Assert.Throws<InvalidDataException>(() => session.AddData(table.Item,
                new Dictionary<string, string> { ["rack"] = "R", ["slot"] = "2", ["route"] = "B", ["count"] = "1", ["tags"] = "Alpha", ["order"] = "A, ,B" }));
            _ = Assert.Throws<InvalidDataException>(() => session.AddData(table.Item,
                new Dictionary<string, string> { ["rack"] = "R", ["slot"] = "2", ["route"] = "B", ["count"] = "1", ["tags"] = "Alpha", ["levels"] = "1,,2" }));
            _ = Assert.Throws<InvalidDataException>(() => session.AddData(table.Item,
                new Dictionary<string, string> { ["rack"] = "R", ["slot"] = "2", ["route"] = "B", ["count"] = "1", ["tags"] = "Alpha", ["levels"] = "1, 2," }));
            Assert.False(session.HasChanges);
            Assert.Equal(initialJson, File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)));

            // 5. Intentional blank clears an optional list, and corrected input succeeds through save.
            Box("Order").Text = "";
            Box("Tags").Text = "Gamma, Beta";
            AuthoringUiFixture.Click(apply);
            Assert.NotNull(applied);
            workspace.ApplyProcedureEdit(workspace.SelectedProgram!, applied);
            Assert.True(workspace.SaveAll().Succeeded);
            var savedRow = JsonNode.Parse(File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)))!["jobs"]![0]!;
            Assert.Equal(9, (int)savedRow["count"]!);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""["Gamma","Beta"]"""), savedRow["tags"]));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[]"), savedRow["order"]));

            TextBox Box(string label)
            {
                return rows.ContainerFromIndex(0)!.GetVisualDescendants().OfType<TextBox>()
                    .Single(box => AutomationProperties.GetName(box)?.StartsWith($"{label}, row 1, R / 1", StringComparison.Ordinal) == true);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Optional_reference_picker_preserves_whitespace_only_id_distinct_from_clear()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        var plan = new global::OpenTap.TestPlan();
        var root = new GenericListAndOptionalRefFixtureStep { Name = "Optional whitespace reference fixture" };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Suite" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
        const string path = "tables/routes.json";
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, path),
            """{"routes":[{"id":"None"},{"id":" "},{"id":"B"}],"jobs":[{"rack":"R","slot":1,"route":"B","count":1,"tags":["Alpha"],"order":["B"]}]}""");
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);
        var session = workspace.OpenProcedureEditor();
        ProgramDraft? applied = null;
        var editor = new ProcedureEditorView(draft => applied = draft, () => { });
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor, Width = 920, Height = 580 };
        window.Show();
        try
        {
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            var tree = editor.FindControl<ListBox>("ProcedureEntries")!;
            tree.SelectedItem = tree.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Jobs");
            AuthoringUiFixture.Drain();
            var rows = editor.FindControl<ListBox>("TableRows")!;
            var picker = rows.ContainerFromIndex(0)!.GetVisualDescendants().OfType<ComboBox>()
                .Single(box => AutomationProperties.GetName(box)?.StartsWith("Route, row 1, R / 1", StringComparison.Ordinal) == true);
            var options = picker.Items.Cast<object>().ToArray();
            var labels = options.Select(option => option.ToString()!).ToArray();
            Assert.Equal(labels.Length, labels.Distinct(StringComparer.Ordinal).Count());
            Assert.Contains("' '", labels);
            Assert.Contains("(Clear — none)", labels);

            picker.SelectedItem = options.Single(option => option.ToString() == "' '");
            AuthoringUiFixture.Drain();
            AuthoringUiFixture.Click(editor.FindControl<Button>("ApplyProcedure")!);
            Assert.NotNull(applied);
            workspace.ApplyProcedureEdit(workspace.SelectedProgram!, applied);
            Assert.True(workspace.SaveAll().Succeeded);
            var afterSpace = JsonNode.Parse(File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)))!["jobs"]![0]!["route"];
            Assert.Equal(" ", afterSpace?.GetValue<string>());

            workspace.Open(fixture.WorkspaceRoot);
            var reopened = workspace.OpenProcedureEditor();
            applied = null;
            editor.LoadSession(reopened, null, true);
            AuthoringUiFixture.Drain();
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            tree.SelectedItem = tree.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Jobs");
            AuthoringUiFixture.Drain();
            picker = rows.ContainerFromIndex(0)!.GetVisualDescendants().OfType<ComboBox>()
                .Single(box => AutomationProperties.GetName(box)?.StartsWith("Route, row 1, R / 1", StringComparison.Ordinal) == true);
            Assert.Equal("' '", picker.SelectedItem?.ToString());

            options = [.. picker.Items.Cast<object>()];
            picker.SelectedItem = options.Single(option => option.ToString() == "(Clear — none)");
            AuthoringUiFixture.Drain();
            AuthoringUiFixture.Click(editor.FindControl<Button>("ApplyProcedure")!);
            Assert.NotNull(applied);
            workspace.ApplyProcedureEdit(workspace.SelectedProgram!, applied);
            Assert.True(workspace.SaveAll().Succeeded);
            Assert.Null(JsonNode.Parse(File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)))!["jobs"]![0]!["route"]);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Optional_reference_session_preserves_whitespace_only_id_distinct_from_clear()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        var plan = new global::OpenTap.TestPlan();
        var root = new GenericListAndOptionalRefFixtureStep { Name = "Session whitespace reference fixture" };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Suite" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
        const string path = "tables/routes.json";
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, path),
            """{"routes":[{"id":" "},{"id":"B"}],"jobs":[{"rack":"R","slot":1,"route":"B","count":1,"tags":["Alpha"],"order":["B"]}]}""");
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);

        var session = workspace.OpenProcedureEditor();
        var table = session.Items(true, "").Single(item => item.Name == "Jobs");
        var first = session.TableRows(table)[0];
        session.SetTableFields(table, new Dictionary<(string, string), string> { [(first.Id, "route")] = " " });
        workspace.ApplyProcedureEdit(workspace.SelectedProgram!, session.Complete());
        Assert.True(workspace.SaveAll().Succeeded);
        Assert.Equal(" ", JsonNode.Parse(File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)))!["jobs"]![0]!["route"]?.GetValue<string>());

        workspace.Open(fixture.WorkspaceRoot);
        var reopened = workspace.OpenProcedureEditor();
        var reopenedTable = reopened.Items(true, "").Single(item => item.Name == "Jobs");
        var reopenedFirst = reopened.TableRows(reopenedTable)[0];
        Assert.Equal(" ", reopened.Fields(reopenedFirst).Single(field => field.Definition.Key == "route").Value);
        reopened.SetTableFields(reopenedTable, new Dictionary<(string, string), string> { [(reopenedFirst.Id, "route")] = "" });
        workspace.ApplyProcedureEdit(workspace.SelectedProgram!, reopened.Complete());
        Assert.True(workspace.SaveAll().Succeeded);
        Assert.Null(JsonNode.Parse(File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)))!["jobs"]![0]!["route"]);
    }

    [AvaloniaFact]
    public void Add_row_preserves_exact_reference_identity_for_indexed_calibrations()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        var plan = new global::OpenTap.TestPlan();
        var root = new IndexedProcedureStep { Name = "Indexed calibration identity fixture" };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Suite", CaseId = "c1" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
        const string path = "tables/routes.json";
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, path),
            """{"routes":[{"id":"A"},{"id":"A "}],"calibrations":[{"route":"A","ohms":50}],"cases":[{"id":"c1","routes":["A"],"criteria":[{"id":"k1","low":0,"high":1,"unit":"V"}]}]}""");
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);
        var session = workspace.OpenProcedureEditor();
        ProgramDraft? applied = null;
        var editor = new ProcedureEditorView(draft => applied = draft, () => { });
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor, Width = 920, Height = 580 };
        window.Show();
        try
        {
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            var tree = editor.FindControl<ListBox>("ProcedureEntries")!;
            tree.SelectedItem = tree.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Corrections");
            AuthoringUiFixture.Drain();

            // Select trailing-space route 'A ' and add calibration at unused impedance 75.
            AuthoringUiFixture.Click(editor.FindControl<Button>("AddItem")!);
            var form = editor.FindControl<StackPanel>("StructureForm")!;
            var formFields = editor.FindControl<StackPanel>("StructureFields")!;
            var formError = editor.FindControl<TextBlock>("StructureError")!;
            var confirm = editor.FindControl<Button>("ConfirmStructure")!;
            SelectRoute("'A '");
            OhmsBox().Text = "75";
            AuthoringUiFixture.Click(confirm);
            Assert.False(form.IsVisible);

            // Re-adding ('A ', 75) must be rejected as a duplicate.
            tree.SelectedItem = tree.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Corrections");
            AuthoringUiFixture.Drain();
            AuthoringUiFixture.Click(editor.FindControl<Button>("AddItem")!);
            SelectRoute("'A '");
            OhmsBox().Text = "75";
            AuthoringUiFixture.Click(confirm);
            Assert.True(form.IsVisible);
            Assert.True(formError.IsVisible);
            Assert.Contains("already contains a row with that identity", formError.Text, StringComparison.Ordinal);

            // Adding distinct route "A" at the same impedance 75 must succeed.
            SelectRoute("A");
            AuthoringUiFixture.Click(confirm);
            Assert.False(form.IsVisible);

            AuthoringUiFixture.Click(editor.FindControl<Button>("ApplyProcedure")!);
            Assert.NotNull(applied);
            workspace.ApplyProcedureEdit(workspace.SelectedProgram!, applied);
            Assert.True(workspace.SaveAll().Succeeded);

            var savedCalibrations = JsonNode.Parse(File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)))!["calibrations"]!.AsArray();
            Assert.Equal(3, savedCalibrations.Count);
            Assert.Equal("A ", savedCalibrations[1]!["route"]!.GetValue<string>());
            Assert.Equal(75, savedCalibrations[1]!["ohms"]!.GetValue<int>());
            Assert.Equal("A", savedCalibrations[2]!["route"]!.GetValue<string>());
            Assert.Equal(75, savedCalibrations[2]!["ohms"]!.GetValue<int>());

            workspace.Open(fixture.WorkspaceRoot);
            var reopened = workspace.OpenProcedureEditor();
            var routeRows = reopened.TableRows(reopened.Items(true, "").Single(item => item.Name == "Routes"));
            var routeA = routeRows.Single(row => row.Name == "A");
            var routeASpace = routeRows.Single(row => row.Name == "A ");
            var relatedA = reopened.Related(routeA).Select(item => item.Name).ToArray();
            var relatedASpace = reopened.Related(routeASpace).Select(item => item.Name).ToArray();
            Assert.Contains("A / 50", relatedA);
            Assert.Contains("A / 75", relatedA);
            Assert.DoesNotContain("A  / 75", relatedA);
            Assert.Contains("A  / 75", relatedASpace);
            Assert.DoesNotContain("A / 75", relatedASpace);

            void SelectRoute(string label)
            {
                var picker = formFields.GetVisualDescendants().OfType<ComboBox>()
                    .Single(box => string.Equals(AutomationProperties.GetName(box), "Route", StringComparison.Ordinal));
                picker.SelectedItem = picker.Items.Cast<object>().Single(option => option.ToString() == label);
            }

            TextBox OhmsBox()
            {
                return formFields.GetVisualDescendants().OfType<TextBox>()
                    .Single(box => string.Equals(AutomationProperties.GetName(box), "Ohms", StringComparison.Ordinal));
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Optional_reference_list_rejects_whitespace_only_input_across_all_entry_paths()
    {
        using var fixture = new AuthoringUiFixture();
        InstallFixture(fixture.WorkspaceRoot);
        var plan = new global::OpenTap.TestPlan();
        var root = new GenericListAndOptionalRefFixtureStep { Name = "Optional whitespace list fixture" };
        root.ChildTestSteps.Add(new IndexedSuiteStep { Name = "Suite" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
        const string path = "tables/routes.json";
        var initialJson = """{"routes":[{"id":" "},{"id":"B"}],"jobs":[{"rack":"R","slot":1,"route":"B","count":4,"tags":["Alpha"],"order":["B"]}]}""";
        File.WriteAllText(Path.Combine(fixture.WorkspaceRoot, path), initialJson);
        var workspace = fixture.ViewModel;
        workspace.Open(fixture.WorkspaceRoot);
        var session = workspace.OpenProcedureEditor();
        ProgramDraft? applied = null;
        var editor = new ProcedureEditorView(draft => applied = draft, () => { });
        editor.LoadSession(session, null, true);
        var window = new Window { Content = editor, Width = 920, Height = 580 };
        window.Show();
        try
        {
            editor.FindControl<TabStrip>("ProcedureMode")!.SelectedIndex = 1;
            var tree = editor.FindControl<ListBox>("ProcedureEntries")!;
            var table = tree.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == "Jobs");
            tree.SelectedItem = table;
            AuthoringUiFixture.Drain();
            var rows = editor.FindControl<ListBox>("TableRows")!;
            var apply = editor.FindControl<Button>("ApplyProcedure")!;
            var status = editor.FindControl<TextBlock>("ProcedureStatus")!;
            var first = session.TableRows(table.Item)[0];

            // 1. Grid rejects single-space input in optional reference list while retaining pending edits and JSON.
            Box("Count").Text = "8";
            Box("Order").Text = " ";
            AuthoringUiFixture.Click(apply);
            Assert.Contains("leave it blank to clear", status.Text, StringComparison.Ordinal);
            Assert.True(Box("Order").IsFocused);
            Assert.Null(applied);
            Assert.False(session.HasChanges);
            Assert.Equal("8", Box("Count").Text);
            Assert.Equal(initialJson, File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)));

            // 2. Single-row SetFields and AddData also reject non-empty whitespace-only input.
            _ = Assert.Throws<InvalidDataException>(() => session.SetFields(first,
                new Dictionary<string, string> { ["order"] = " " }));
            _ = Assert.Throws<InvalidDataException>(() => session.AddData(table.Item,
                new Dictionary<string, string> { ["rack"] = "R", ["slot"] = "2", ["route"] = "B", ["count"] = "1", ["tags"] = "Alpha", ["order"] = " " }));
            Assert.False(session.HasChanges);
            Assert.Equal(initialJson, File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)));

            // 3. Explicit zero-length input clears the optional reference list cleanly through Apply, Save, and reopen.
            Box("Order").Text = "";
            AuthoringUiFixture.Click(apply);
            Assert.NotNull(applied);
            workspace.ApplyProcedureEdit(workspace.SelectedProgram!, applied);
            Assert.True(workspace.SaveAll().Succeeded);
            var savedRow = JsonNode.Parse(File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, path)))!["jobs"]![0]!;
            Assert.Equal(8, (int)savedRow["count"]!);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[]"), savedRow["order"]));

            workspace.Open(fixture.WorkspaceRoot);
            var reopened = workspace.OpenProcedureEditor();
            var reopenedRow = reopened.TableRows(reopened.Items(true, "").Single(item => item.Name == "Jobs"))[0];
            Assert.Equal("", reopened.Fields(reopenedRow).Single(field => field.Definition.Key == "order").Value);
            Assert.Equal("8", reopened.Fields(reopenedRow).Single(field => field.Definition.Key == "count").Value);

            TextBox Box(string label)
            {
                return rows.ContainerFromIndex(0)!.GetVisualDescendants().OfType<TextBox>()
                    .Single(box => AutomationProperties.GetName(box)?.StartsWith($"{label}, row 1, R / 1", StringComparison.Ordinal) == true);
            }
        }
        finally { window.Close(); }
    }
}

[global::OpenTap.AllowAnyChild]
public sealed class DuplicateSchemaKeyFixtureStep : global::OpenTap.TestStep, IProcedureAuthoring
{
    public string Variant { get; set; } = "root-field";

    ProcedureEditorProfile IProcedureAuthoring.EditorProfile => Variant switch
    {
        "root-field" => new(1, [new(typeof(DuplicateSchemaKeyFixtureStep).FullName!, "Fixture", [], [])],
            [new("tables/routes.json", "Configuration", [
                new("jobs", "Jobs", ["rack", "slot"], [
                    new("count", "Count", ProcedureFieldKind.Integer),
                    new("count", "Duplicate Count", ProcedureFieldKind.Integer)
                ])], [])]),
        "root-identity" => new(1, [new(typeof(DuplicateSchemaKeyFixtureStep).FullName!, "Fixture", [], [])],
            [new("tables/routes.json", "Configuration", [
                new("jobs", "Jobs", ["slot", "slot"], [
                    new("count", "Count", ProcedureFieldKind.Integer)
                ])], [])]),
        "nested-field" => new(1, [new(typeof(DuplicateSchemaKeyFixtureStep).FullName!, "Fixture", [], [])],
            [new("tables/routes.json", "Configuration", [
                new("jobs", "Jobs", ["rack", "slot"], [new("count", "Count", ProcedureFieldKind.Integer)], [
                    new("steps", "Steps", ["index"], [
                        new("limit", "Limit", ProcedureFieldKind.Number),
                        new("limit", "Duplicate Limit", ProcedureFieldKind.Number)
                    ])
                ])], [])]),
        "child-field" => new(1, [new(typeof(DuplicateSchemaKeyFixtureStep).FullName!, "Fixture", [], [])],
            [new("tables/routes.json", "Configuration", [
                new("jobs", "Jobs", ["rack", "slot"], [
                    new("count", "Count", ProcedureFieldKind.Integer),
                    new("steps", "Steps", ProcedureFieldKind.Text)
                ], [
                    new("steps", "Steps", ["index"], [new("limit", "Limit", ProcedureFieldKind.Number)])
                ])], [])]),
        "child-identity" => new(1, [new(typeof(DuplicateSchemaKeyFixtureStep).FullName!, "Fixture", [], [])],
            [new("tables/routes.json", "Configuration", [
                new("jobs", "Jobs", ["rack", "steps"], [new("count", "Count", ProcedureFieldKind.Integer)], [
                    new("steps", "Steps", ["index"], [new("limit", "Limit", ProcedureFieldKind.Number)])
                ])], [])]),
        "header-duplicate" => new(1, [new(typeof(DuplicateSchemaKeyFixtureStep).FullName!, "Fixture", [], [])],
            [new("tables/routes.json", "Configuration", [
                new("jobs", "Jobs", ["rack", "slot"], [new("count", "Count", ProcedureFieldKind.Integer)])
            ], [
                new("strict", "Strict", ProcedureFieldKind.Boolean),
                new("strict", "Duplicate Strict", ProcedureFieldKind.Boolean)
            ])]),
        "header-table" => new(1, [new(typeof(DuplicateSchemaKeyFixtureStep).FullName!, "Fixture", [], [])],
            [new("tables/routes.json", "Configuration", [
                new("jobs", "Jobs", ["rack", "slot"], [new("count", "Count", ProcedureFieldKind.Integer)])
            ], [
                new("jobs", "Jobs Toggle", ProcedureFieldKind.Boolean)
            ])]),
        "header-valid" => new(1, [new(typeof(DuplicateSchemaKeyFixtureStep).FullName!, "Fixture", [], [])],
            [new("tables/routes.json", "Configuration", [
                new("jobs", "Jobs", ["rack", "slot"], [new("count", "Count", ProcedureFieldKind.Integer)])
            ], [
                new("strict", "Strict", ProcedureFieldKind.Boolean)
            ])]),
        _ => new(1, [new(typeof(DuplicateSchemaKeyFixtureStep).FullName!, "Fixture", [], [])],
            [new("tables/routes.json", "Configuration", [
                new("jobs", "Jobs", ["rack", "slot"], [new("count", "Count", ProcedureFieldKind.Integer)], [
                    new("steps", "Steps", ["index", "index"], [new("limit", "Limit", ProcedureFieldKind.Number)])
                ])], [])]),
    };

    public void ValidateAuthoring() { }
    public override void Run() { }
}

[global::OpenTap.AllowAnyChild]
public sealed class GridFixtureStep : global::OpenTap.TestStep, IProcedureAuthoring
{
    ProcedureEditorProfile IProcedureAuthoring.EditorProfile => new(1, [new(typeof(GridFixtureStep).FullName!, "Fixture", [], [])],
        [new("tables/routes.json", "Configuration", [
            new("routes", "Routes", ["id"], []),
            new("jobs", "Jobs", ["rack", "slot"], [
                new("slot", "Slot", ProcedureFieldKind.Integer), new("route", "Route", ReferenceTable: "routes"),
                new("enabled", "Enabled", ProcedureFieldKind.Boolean), new("count", "Count", ProcedureFieldKind.Integer),
                new("levels", "Levels", ProcedureFieldKind.NumberList), new("order", "Order", ProcedureFieldKind.TextList, "routes")
            ])], [])]);

    public void ValidateAuthoring() { }
    public override void Run() { }
}

[global::OpenTap.AllowAnyChild]
public sealed class GenericListAndOptionalRefFixtureStep : global::OpenTap.TestStep, IProcedureAuthoring
{
    ProcedureEditorProfile IProcedureAuthoring.EditorProfile => new(1, [new(typeof(GenericListAndOptionalRefFixtureStep).FullName!, "Fixture", [], [])],
        [new("tables/routes.json", "Configuration", [
            new("routes", "Routes", ["id"], []),
            new("jobs", "Jobs", ["rack", "slot"], [
                new("slot", "Slot", ProcedureFieldKind.Integer),
                new("route", "Route", ProcedureFieldKind.Text, "routes", Optional: true),
                new("count", "Count", ProcedureFieldKind.Integer),
                new("tags", "Tags", ProcedureFieldKind.TextList),
                new("order", "Order", ProcedureFieldKind.TextList, "routes", Optional: true),
                new("levels", "Levels", ProcedureFieldKind.NumberList, Optional: true)
            ])], [])]);

    public void ValidateAuthoring() { }
    public override void Run() { }
}
