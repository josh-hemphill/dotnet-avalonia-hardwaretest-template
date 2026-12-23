using System.Text.Json.Nodes;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using HardwareTest.OpenTap.Plugins.Basic;
using Xunit;

namespace HardwareTest.Authoring.UI.Tests;

public sealed partial class InlineProcedureEditorTests
{
    [AvaloniaFact]
    public void Imported_procedure_envelope_is_validated_applied_and_reopened_from_the_sidecar()
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        var producer = new PublishBandScalarStep { Name = "Carrier measurement", MetricName = "carrier.hz", Value = 150, Unit = "Hz" };
        InstallFixture(fixture.WorkspaceRoot, producer);
        var window = fixture.Show(960, 640);
        fixture.OpenRememberedWorkspace();
        Assert.True(fixture.ViewModel.HasImportedProcedure, fixture.ViewModel.Error);
        fixture.NavigateTask(1);
        fixture.Control<Expander>("Spectrum acceptance envelopes").IsExpanded = true;
        AuthoringUiFixture.Drain();
        AuthoringUiFixture.Click(fixture.Control<Button>("Add envelope"));

        fixture.Control<TextBox>("Spectrum envelope ID").Text = "fixture-spectrum";
        fixture.Control<TextBox>("Spectrum capture metric key").Text = "fixture.capture";
        fixture.Control<TextBox>("Spectrum envelope editor").Text = "Test engineer";
        fixture.Control<TextBox>("Spectrum envelope change reason").Text = "Commissioning baseline";
        fixture.Control<TextBox>("Spectrum frequency knots").Text = "100,-10,-11,-9\n200,-10,-11,-9";
        fixture.Control<TextBox>("Spectrum scoring bands").Text = "Carrier,100,300,1,50,2";
        AuthoringUiFixture.Drain();
        AuthoringUiFixture.Click(fixture.Control<Button>("Apply envelope"));
        Assert.Contains("within its knots", fixture.Control<TextBlock>("Spectrum envelope feedback").Text);
        Assert.Empty(fixture.ViewModel.SpectrumEnvelopes);

        fixture.Control<TextBox>("Spectrum scoring bands").Text = "Carrier\t100\t200\t1\t50\t2";
        AuthoringUiFixture.Drain();
        AuthoringUiFixture.Click(fixture.Control<Button>("Apply envelope"));
        Assert.Contains("Applied fixture-spectrum", fixture.ViewModel.SpectrumEnvelopeFeedback);
        var firstRevision = Assert.Single(fixture.ViewModel.SpectrumEnvelopes);
        Assert.Equal("fixture.capture", firstRevision.MetricKey);
        Assert.Equal(1, firstRevision.Revision);
        AuthoringUiFixture.Click(fixture.Control<Button>("Open envelope"));
        Assert.Equal("2", fixture.Control<TextBox>("Spectrum envelope revision").Text);
        fixture.Control<TextBox>("Spectrum envelope editor").Text = "Test engineer";
        fixture.Control<TextBox>("Spectrum envelope change reason").Text = "Adjust tolerance";
        fixture.Control<TextBox>("Spectrum scoring bands").Text = "Carrier,100,200,,50,2,0.1";
        fixture.Control<Expander>("Spectrum frequency input").IsExpanded = true;
        AuthoringUiFixture.Drain();
        fixture.Control<TextBox>("Frequency input key").Text = "carrier.hz";
        var producerField = fixture.Control<TextBox>("Frequency producer step ID");
        producerField.Text = Guid.NewGuid().ToString();
        fixture.Control<TextBox>("Minimum frequency input").Text = "100";
        fixture.Control<TextBox>("Maximum frequency input").Text = "200";
        fixture.Control<TextBox>("Frequency anchor Hz").Text = "100";
        fixture.Control<TextBox>("Frequency reference multiplier").Text = "0.8";
        fixture.Control<TextBox>("Example frequency input").Text = "250";
        AuthoringUiFixture.Drain();
        AuthoringUiFixture.Click(fixture.Control<Button>("Preview resolved bands"));
        Assert.Contains("outside its declared range", fixture.ViewModel.SpectrumEnvelopeFeedback);
        fixture.Control<TextBox>("Example frequency input").Text = "150";
        AuthoringUiFixture.Drain();
        AuthoringUiFixture.Click(fixture.Control<Button>("Preview resolved bands"));
        Assert.Contains("unique enabled frequency producer step", fixture.ViewModel.SpectrumEnvelopeFeedback);
        AuthoringUiFixture.Click(fixture.Control<Button>("Apply envelope"));
        Assert.Equal(1, Assert.Single(fixture.ViewModel.SpectrumEnvelopes).Revision);
        producerField.Text = producer.Id.ToString();
        fixture.Control<CheckBox>("Score published peak bins").IsChecked = true;
        var multiplier = fixture.Control<TextBox>("Frequency reference multiplier");
        multiplier.Text = "0";
        AuthoringUiFixture.Drain();
        AuthoringUiFixture.Click(fixture.Control<Button>("Apply envelope"));
        Assert.Contains("positive finite reference multiplier", fixture.ViewModel.SpectrumEnvelopeFeedback);
        Assert.Equal(1, Assert.Single(fixture.ViewModel.SpectrumEnvelopes).Revision);
        multiplier.Text = "0.8";
        AuthoringUiFixture.Drain();
        AuthoringUiFixture.Click(fixture.Control<Button>("Preview resolved bands"));
        Assert.Contains("Carrier: 120–220 Hz", fixture.ViewModel.SpectrumEnvelopeFeedback);
        AuthoringUiFixture.Click(fixture.Control<Button>("Apply envelope"));
        AuthoringUiFixture.Click(fixture.Control<Button>("Save all"));

        var path = Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan");
        var reopened = new PlanCompiler().Load(path);
        var envelope = Assert.Single(reopened.Sidecar.SpectrumEnvelopes!);
        Assert.Equal(2, envelope.Revision);
        Assert.Equal("Adjust tolerance", envelope.ChangeReason);
        Assert.Equal("publishedPeakBins", envelope.ScoringBasis);
        var band = Assert.Single(envelope.Bands);
        Assert.Null(band.MaximumDeviationDb);
        Assert.Equal(0.1, band.MaximumMeanExcursionDb);
        Assert.Equal(producer.Id, envelope.FrequencyBinding?.ProducerStepId);
        Assert.Equal(0.8, envelope.FrequencyBinding?.ReferenceMultiplier);
        Assert.Equal(fixture.ViewModel.SpectrumEnvelopes[0].EditedAt, envelope.EditedAt);

        AuthoringUiFixture.Click(fixture.Control<Button>("Open envelope"));
        fixture.Control<TextBox>("Spectrum envelope editor").Text = "Test engineer";
        fixture.Control<TextBox>("Spectrum envelope change reason").Text = "Track harmonics";
        fixture.Control<Expander>("Spectrum frequency input").IsExpanded = true;
        AuthoringUiFixture.Drain();
        var mode = fixture.Control<ComboBox>("Frequency mode");
        Assert.Equal("offset", mode.SelectedItem);
        mode.SelectedItem = "proportional";
        fixture.Control<TextBox>("Example frequency input").Text = "150";
        AuthoringUiFixture.Drain();
        AuthoringUiFixture.Click(fixture.Control<Button>("Preview resolved bands"));
        Assert.Contains("scale and reference multiplier both 1", fixture.ViewModel.SpectrumEnvelopeFeedback);
        fixture.Control<TextBox>("Frequency reference multiplier").Text = "";
        AuthoringUiFixture.Drain();
        AuthoringUiFixture.Click(fixture.Control<Button>("Preview resolved bands"));
        Assert.Contains("Carrier: 150–300 Hz · maximum gap 75 Hz", fixture.ViewModel.SpectrumEnvelopeFeedback);
        AuthoringUiFixture.Click(fixture.Control<Button>("Apply envelope"));
        AuthoringUiFixture.Click(fixture.Control<Button>("Save all"));
        var proportional = Assert.Single(new PlanCompiler().Load(path).Sidecar.SpectrumEnvelopes!);
        Assert.Equal("proportional", proportional.FrequencyBinding!.Mode);
        Assert.Equal(3, proportional.Revision);
        AuthoringUiFixture.Click(fixture.Control<Button>("Open envelope"));
        fixture.Control<Expander>("Spectrum frequency input").IsExpanded = true;
        AuthoringUiFixture.Drain();
        Assert.Equal("proportional", fixture.Control<ComboBox>("Frequency mode").SelectedItem);
        AuthoringUiFixture.Click(fixture.Control<Button>("Close editor"));

        var remove = fixture.Control<Button>("Remove envelope…");
        AuthoringUiFixture.Click(remove);
        var dialog = Assert.Single(window.OwnedWindows);
        AuthoringUiFixture.Click(fixture.Control<Button>("Cancel destructive operation", dialog));
        _ = Assert.Single(fixture.ViewModel.SpectrumEnvelopes);

        AuthoringUiFixture.Click(remove);
        dialog = Assert.Single(window.OwnedWindows);
        AuthoringUiFixture.Click(fixture.Control<Button>("Remove envelope", dialog));
        Assert.Empty(fixture.ViewModel.SpectrumEnvelopes);
        AuthoringUiFixture.Click(fixture.Control<Button>("Save all"));
        Assert.Empty(new PlanCompiler().Load(path).Sidecar.SpectrumEnvelopes!);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publishing_shared_table_updates_clean_consumers_and_protects_against_stale_edits(bool peerHasSavedSource)
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        var root = fixture.WorkspaceRoot;
        InstallFixture(root);
        File.Copy(Path.Combine(root, "inline-fixture.TapPlan"), Path.Combine(root, "peer.TapPlan"));
        var manifest = AuthoringWorkspaceLoader.Load(root).Manifest;
        manifest.ProgramAssets["peer"] = ["tables/routes.json"];
        AuthoringWorkspaceLoader.SaveManifest(root, manifest);

        var owner = fixture.ViewModel;
        var stale = new AuthoringWorkspaceViewModel();
        var reopened = new AuthoringWorkspaceViewModel();
        try
        {
            owner.Open(root);
            owner.SelectProgram("inline-fixture");
            owner.SaveSidecar();
            if (peerHasSavedSource)
            {
                owner.SelectProgram("peer");
                owner.SaveSidecar();
            }

            stale.Open(root);
            stale.SelectProgram("peer");
            EditTable(stale, "1.85");
            owner.SelectProgram("inline-fixture");
            EditTable(owner, "1.82");
            owner.SaveProgram("inline-fixture");

            var table = Path.Combine(root, "tables", "routes.json");
            var published = await File.ReadAllTextAsync(table);
            Assert.Contains("1.82", published, StringComparison.Ordinal);
            owner.SelectProgram("peer");
            Assert.Equal(published, owner.SelectedProgram!.ImportedData["tables/routes.json"]);
            Assert.False(owner.HasUnsavedChanges);

            _ = Assert.Throws<AuthoringWorkspaceException>(() => stale.SaveProgram("peer"));
            Assert.True(stale.HasUnsavedChanges);
            Assert.Equal(published, await File.ReadAllTextAsync(table));
            reopened.Open(root);
            reopened.SelectProgram("peer");
            Assert.Empty(reopened.CompiledConflictProgramIds);
            Assert.Equal(published, reopened.SelectedProgram!.ImportedData["tables/routes.json"]);
        }
        finally
        {
            await reopened.StopRecoveryAsync();
            await stale.StopRecoveryAsync();
        }

        static void EditTable(AuthoringWorkspaceViewModel workspace, string nominal)
        {
            var original = workspace.SelectedProgram!;
            var assets = new Dictionary<string, string>(original.ImportedData, StringComparer.Ordinal)
            {
                ["tables/routes.json"] = original.ImportedData["tables/routes.json"].Replace("1.8", nominal, StringComparison.Ordinal),
            };
            workspace.ApplyProcedureEdit(original, original with { ImportedData = assets });
        }
    }

    [AvaloniaFact]
    public void Publishing_a_shared_table_rebases_the_other_programs_pending_edits_and_history()
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        var root = fixture.WorkspaceRoot;
        InstallFixture(root);
        File.Copy(Path.Combine(root, "inline-fixture.TapPlan"), Path.Combine(root, "peer.TapPlan"));
        var manifest = AuthoringWorkspaceLoader.Load(root).Manifest;
        manifest.ProgramAssets["peer"] = ["tables/routes.json"];
        AuthoringWorkspaceLoader.SaveManifest(root, manifest);
        var workspace = fixture.ViewModel;
        workspace.Open(root);
        workspace.SelectProgram("peer");
        workspace.SaveSidecar();
        workspace.DisplayName = "First peer edit";
        workspace.DisplayName = "Second peer edit";
        workspace.SelectProgram("inline-fixture");
        var original = workspace.SelectedProgram!;
        const string asset = "tables/routes.json";
        var edited = original.ImportedData[asset].Replace("1.8", "1.82", StringComparison.Ordinal);
        workspace.ApplyProcedureEdit(original, original with { ImportedData = new Dictionary<string, string> { [asset] = edited } });
        workspace.SaveProgram("inline-fixture");

        Assert.Equal("inline-fixture", workspace.SelectedProgram?.PlanId);
        workspace.SelectProgram("peer");
        Assert.Equal("Second peer edit", workspace.DisplayName);
        Assert.Equal(edited, workspace.SelectedProgram!.ImportedData[asset]);
        Assert.True(workspace.HasUnsavedChanges);
        workspace.Undo();
        Assert.Equal("First peer edit", workspace.DisplayName);
        workspace.Undo();
        Assert.Equal(edited, workspace.SelectedProgram!.ImportedData[asset]);
        Assert.False(workspace.HasUnsavedChanges);
        workspace.Redo();
        workspace.Redo();
        workspace.SaveProgram("peer");
        Assert.False(workspace.HasUnsavedChanges);
        workspace.Open(root);
        workspace.SelectProgram("peer");
        Assert.Equal("Second peer edit", workspace.DisplayName);
        Assert.Equal(edited, workspace.SelectedProgram!.ImportedData[asset]);
    }

    [AvaloniaFact]
    public async Task Sequence_switches_between_procedure_and_data_and_preserves_the_pending_edit()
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
        Assert.All(items.Items.Cast<ProcedureTreeRow>().Select(row => row.Item), item => Assert.True(item.IsStep));

        try
        {
            fixture.Control<TextBox>("Display name", editor).Text = "Inline fixture";
            search.Text = "Inline fixture";
            AuthoringUiFixture.Drain();
            ClickMode(window, modes, 1);
            Assert.True(string.IsNullOrEmpty(search.Text));
            Assert.NotEmpty(items.Items);
            Assert.All(items.Items.Cast<ProcedureTreeRow>().Select(row => row.Item), item => Assert.False(item.IsStep));
            search.Text = "rail-logic";
            await WaitForSearchAsync(() => items.SelectedItem is ProcedureTreeRow { Item.Name: "rail-logic" });
            fixture.Control<TextBox>("Nominal", editor).Text = "1.82";
            ClickMode(window, modes, 0);
            Assert.Equal("Inline fixture", search.Text);
            Assert.Equal("Inline fixture", Assert.IsType<ProcedureTreeRow>(items.SelectedItem).Item.Name);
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

            search.Text = "no such route";
            fixture.ViewModel.Undo();
            AuthoringUiFixture.Drain();
            Assert.Equal("1.8", fixture.Control<TextBox>("Nominal", editor).Text);
            fixture.ViewModel.Redo();
            AuthoringUiFixture.Drain();
            Assert.Equal("1.82", fixture.Control<TextBox>("Nominal", editor).Text);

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

    [AvaloniaTheory]
    [InlineData(900, 600, true, "50.0")]
    [InlineData(1280, 800, false, "5e1")]
    public void Sequence_keeps_orientation_and_saves_structural_edits(int width, int height, bool dark, string importedOhms)
    {
        using var fixture = new AuthoringUiFixture(rememberWorkspace: true);
        InstallStructureFixture(fixture.WorkspaceRoot, importedOhms);
        fixture.Preferences.Current.ThemePreference = dark ? AuthoringThemePreference.Dark : AuthoringThemePreference.Light;
        var window = fixture.Show(width, height);
        window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        fixture.OpenRememberedWorkspace();
        var editor = Assert.IsType<ProcedureEditorView>(window.FindControl<ContentControl>("ProcedureEditorHost")!.Content);
        var modes = editor.FindControl<TabStrip>("ProcedureMode")!;
        var items = editor.FindControl<ListBox>("ProcedureEntries")!;
        var title = editor.FindControl<TextBlock>("ItemTitle")!;
        var path = editor.FindControl<TextBlock>("ItemPath")!;
        var status = editor.FindControl<TextBlock>("ProcedureStatus")!;
        var details = editor.FindControl<ScrollViewer>("DetailsScroll")!;
        var confirm = editor.FindControl<Button>("ConfirmStructure")!;
        var add = editor.FindControl<Button>("AddItem")!;
        var remove = editor.FindControl<Button>("RemoveItem")!;
        var up = editor.FindControl<Button>("MoveEarlier")!;
        var moveTo = editor.FindControl<Button>("MoveTo")!;
        var choice = editor.FindControl<ComboBox>("StructureChoice")!;
        var structureFields = editor.FindControl<StackPanel>("StructureFields")!;
        var search = editor.FindControl<TextBox>("ProcedureSearch")!;
        var form = editor.FindControl<StackPanel>("StructureForm")!;
        var pending = editor.FindControl<Button>("ReviewDraft")!;
        try
        {
            Select("Long detail");
            Assert.True(details.Extent.Height > details.Viewport.Height);
            details.Offset = new Vector(0, details.Extent.Height);
            AuthoringUiFixture.Drain();
            Assert.True(details.Offset.Y > 0);
            Select("Procedure root");
            Assert.Equal("Procedure root", title.Text);
            Assert.Equal(0, details.Offset.Y);
            var position = title.TranslatePoint(default, window)!.Value;
            Assert.InRange(position.Y, 0, height - title.Bounds.Height);
            Click(add);
            Click(confirm);
            Assert.Equal("Section", title.Text);
            Assert.True(items.IsKeyboardFocusWithin, $"Focusable {items.Focusable}, visible {items.IsEffectivelyVisible}, enabled {items.IsEffectivelyEnabled}, focused {window.FocusManager?.GetFocusedElement()}");
            window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
            window.KeyRelease(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
            AuthoringUiFixture.Drain();
            Assert.Equal("Procedure root", title.Text);
            Select("Section");
            Click(add);
            Click(confirm);
            Assert.Equal("Suite", title.Text);
            Assert.Equal("Procedure root / Section", path.Text);

            Select("Mover");
            Assert.True(moveTo.IsEnabled);
            Click(moveTo);
            choice.SelectedIndex = choice.Items.Cast<object>().ToList().FindIndex(item => item.ToString() == "Procedure root / Section / Suite");
            Assert.True(choice.SelectedIndex >= 0);
            Click(confirm);
            Assert.Equal("Mover", title.Text);
            Assert.EndsWith("Section / Suite", path.Text, StringComparison.Ordinal);
            Select("Section");
            Assert.True(up.IsEnabled);
            Assert.True(up.Focus());
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            AuthoringUiFixture.Drain();
            Assert.Contains("Moved Section up", status.Text, StringComparison.Ordinal);

            Select("Temporary");
            Click(remove);
            Assert.Contains("Remove Temporary", editor.FindControl<TextBlock>("StructureHeading")!.Text, StringComparison.Ordinal);
            Click(confirm);
            Assert.Equal("Other suite", title.Text);
            Assert.DoesNotContain(items.Items.Cast<ProcedureTreeRow>(), row => row.Item.Name == "Temporary");
            Select("Fixed cleanup");
            Assert.False(remove.IsEnabled);
            Assert.False(up.IsEnabled);

            ClickMode(window, modes, 1);
            Select("Empty table");
            Click(add);
            Enter("Entry ID", "new-row");
            ClickMode(window, modes, 0);
            Assert.True(editor.HasLocalEdits);
            Assert.False(form.IsVisible);
            Click(editor.FindControl<Button>("ResumeRow")!);
            Assert.Equal(1, modes.SelectedIndex);
            Assert.Equal("new-row", fixture.Control<TextBox>("Entry ID", structureFields).Text);
            Click(confirm);
            Assert.Equal("new-row", title.Text);
            Assert.EndsWith("Empty table", path.Text, StringComparison.Ordinal);
            Select("Nested entries");
            Click(add);
            Enter("Nested ID", "new-nested");
            Click(confirm);
            Assert.Equal("new-nested", title.Text);
            Assert.EndsWith("case-a / Nested entries", path.Text, StringComparison.Ordinal);

            Select("Corrections");
            Click(add);
            Enter("Route", "rail-A");
            Enter("Ohms", "50");
            Click(confirm);
            Assert.Contains("already contains", status.Text, StringComparison.Ordinal);
            Assert.True(form.IsVisible);
            Assert.True(editor.HasLocalEdits);
            Assert.Equal("50", fixture.Control<TextBox>("Ohms", structureFields).Text);
            Enter("Ohms", "200");
            Click(confirm);
            Assert.Equal("rail-A / 200", title.Text);
            Click(up);
            Select("rail-A / 100");
            Click(up);
            Click(up);
            Select("Corrections");
            Click(add);
            Enter("Route", "rail-A");
            Enter("Ohms", "300");
            Click(confirm);
            Click(remove);
            Click(confirm);
            Assert.Equal("Corrections", title.Text);

            Select("rail-A");
            Click(remove);
            Click(confirm);
            Assert.Contains("used by", status.Text, StringComparison.Ordinal);
            Assert.Equal("rail-A", title.Text);
            Click(editor.FindControl<Button>("CancelStructure")!);
            Assert.True(search.Focus());
            Click(pending);
            Assert.Contains("Moved Mover to Suite", status.Text, StringComparison.Ordinal);
            Assert.Contains("Reordered", status.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("new-row", File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, "tables", "structure.json")), StringComparison.Ordinal);

            Click(editor.FindControl<Button>("ApplyProcedure")!);
            Assert.False(editor.HasLocalEdits, status.Text);
            Assert.Contains("new-row", fixture.ViewModel.SelectedProgram!.ImportedData["tables/structure.json"], StringComparison.Ordinal);
            Click(fixture.Control<Button>("Save all"));
            var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(fixture.WorkspaceRoot, "tables", "structure.json")))!;
            Assert.Equal("new-row", (string?)saved["empty"]![0]!["id"]);
            Assert.True(saved["empty"]![0]!.AsObject().ContainsKey("optionalLabel"));
            Assert.Null(saved["empty"]![0]!["optionalLabel"]);
            Assert.Equal("new-nested", (string?)saved["cases"]![0]!["nested"]![0]!["id"]);
            Assert.Equal([100d, 50d, 200d], saved["corrections"]!.AsArray().Select(node => (double)node!["ohms"]!));
            var plan = XDocument.Load(Path.Combine(fixture.WorkspaceRoot, "inline-fixture.TapPlan"));
            var root = plan.Descendants("TestStep").First();
            Assert.Equal("Section", (string?)root.Element("ChildTestSteps")!.Elements("TestStep").First().Element("Name"));
            var mover = plan.Descendants("TestStep").Single(step => (string?)step.Element("Name") == "Mover");
            Assert.Equal("Suite", (string?)mover.Parent!.Parent!.Element("Name"));
            Assert.DoesNotContain(plan.Descendants("Name"), name => name.Value == "Temporary");
        }
        finally
        {
            if (editor.HasLocalEdits)
            {
                var discard = editor.FindControl<Button>("DiscardProcedure")!;
                Click(discard);
                Click(discard);
            }
        }

        void Select(string name)
        {
            items.SelectedItem = items.Items.Cast<ProcedureTreeRow>().Single(row => row.Item.Name == name);
            items.ScrollIntoView(items.SelectedItem);
            AuthoringUiFixture.Drain();
            Assert.Equal(name, title.Text);
        }

        void Enter(string name, string value)
        {
            fixture.Control<TextBox>(name, structureFields).Text = value;
        }

        static void Click(Button button)
        {
            AuthoringUiFixture.Click(button);
        }
    }

    private static void InstallStructureFixture(string workspace, string importedOhms)
    {
        InstallFixture(workspace);
        var plan = new global::OpenTap.TestPlan();
        var root = new StructureProcedureStep { Name = "Procedure root" };
        var firstSection = new StructureSectionStep { Name = "First section" };
        var firstSuite = new StructureSuiteStep { Name = "First suite" };
        firstSuite.ChildTestSteps.Add(new StructureMeasurementStep { Name = "Long detail", Notes = string.Join(" ", Enumerable.Repeat("A wrapped measurement note.", 180)) });
        firstSuite.ChildTestSteps.Add(new StructureMeasurementStep { Name = "Mover" });
        var otherSuite = new StructureSuiteStep { Name = "Other suite" };
        otherSuite.ChildTestSteps.Add(new StructureMeasurementStep { Name = "Temporary" });
        firstSection.ChildTestSteps.Add(firstSuite);
        firstSection.ChildTestSteps.Add(otherSuite);
        root.ChildTestSteps.Add(firstSection);
        root.ChildTestSteps.Add(new StructureCleanupStep { Name = "Fixed cleanup" });
        plan.ChildTestSteps.Add(root);
        plan.Save(Path.Combine(workspace, "inline-fixture.TapPlan"));
        File.WriteAllText(Path.Combine(workspace, "tables", "structure.json"), $$"""
            {
              "routes": [{ "id": "rail-A" }],
              "corrections": [
                { "route": "rail-A", "ohms": {{importedOhms}} },
                { "route": "rail-A", "ohms": 100 }
              ],
              "cases": [{ "id": "case-a", "route": "rail-A", "nested": [] }],
              "empty": []
            }
            """);
        var manifest = AuthoringWorkspaceLoader.Load(workspace).Manifest;
        manifest.ProgramAssets["inline-fixture"] = ["tables/structure.json"];
        AuthoringWorkspaceLoader.SaveManifest(workspace, manifest);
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

    private static void InstallFixture(string workspace, global::OpenTap.TestStep? measurement = null)
    {
        var plan = new global::OpenTap.TestPlan();
        var root = new InlineProcedureTestStep { Name = "Fixture root" };
        root.ChildTestSteps.Add(measurement ?? new InlineProcedureTestStep { Name = "Measurement" });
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

[global::OpenTap.AllowAnyChild]
public sealed class StructureProcedureStep : global::OpenTap.TestStep, IProcedureAuthoring
{
    ProcedureEditorProfile IProcedureAuthoring.EditorProfile => new(1,
        [
            new(Type<StructureProcedureStep>(), "Procedure", [], [Type<StructureSectionStep>()]),
            new(Type<StructureSectionStep>(), "Section", [], [Type<StructureSuiteStep>()], true),
            new(Type<StructureSuiteStep>(), "Suite", [], [Type<StructureMeasurementStep>()], true),
            new(Type<StructureMeasurementStep>(), "Measurement", [new("Notes", "Notes", Optional: true)], [], true),
            new(Type<StructureCleanupStep>(), "Cleanup", [], []) { IsFinalizer = true }
        ],
        [new("tables/structure.json", "Station data",
            [
                new("routes", "Routes", ["id"], [new("id", "Route ID")]),
                new("corrections", "Corrections", ["route", "ohms"], [new("route", "Route"), new("ohms", "Ohms", ProcedureFieldKind.Number)]),
                new("cases", "Cases", ["id"], [new("id", "Case ID"), new("route", "Route", ReferenceTable: "routes")],
                    [new("nested", "Nested entries", ["id"], [new("id", "Nested ID")])]),
                new("empty", "Empty table", ["id"], [new("id", "Entry ID"), new("optionalLabel", "Optional label", Optional: true)])
            ], [])]);

    private static string Type<T>() => typeof(T).FullName!;
    public void ValidateAuthoring() { }
    public override void Run() { }
}

[global::OpenTap.AllowAnyChild]
public sealed class StructureSectionStep : global::OpenTap.TestStep
{
    public override void Run() { }
}

[global::OpenTap.AllowAnyChild]
public sealed class StructureSuiteStep : global::OpenTap.TestStep
{
    public override void Run() { }
}

public sealed class StructureMeasurementStep : global::OpenTap.TestStep
{
    public string Notes { get; set; } = "";
    public override void Run() { }
}

public sealed class StructureCleanupStep : global::OpenTap.TestStep
{
    public override void Run() { }
}
